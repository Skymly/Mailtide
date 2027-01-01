using Mailtide.Core.Imap;
using Mailtide.Core.Sync;
using Mailtide.Core.Tests.Protocol;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class LoopbackSyncTests
{
    private readonly string _password = Guid.NewGuid().ToString("N");
    private const string Address = "wire@example.invalid";

    private static SeededMailbox Inbox(int count, uint epoch = 51) => new(
        "INBOX", ["Inbox"], Enumerable.Range(1, count).Select(i =>
            new SeededImapMessage((uint)i, $"Epoch {epoch} number {i}", "sender@example.invalid",
                DateTimeOffset.UnixEpoch.AddDays(i), false, $"epoch{epoch} uid{i}",
                i == count ? [new("payload.bin", "application/octet-stream", [0, 124, 255])] : null))
            .ToArray()) { UidValidity = epoch };

    private Task<AccountInfo> AddAsync(MailtideApp app, LoopbackImapServer server) =>
        app.AddManualAccountAsync(new("Wire", Address, "127.0.0.1", server.Port, "127.0.0.1", 465, _password));

    private static Task<MailtideApp> OpenAsync(CoreAppFixture fixture) =>
        MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage, fixture.OAuth,
            new MailKitImapClientFactory(), fixture.Smtp);

    [TestMethod]
    public async Task Disconnect_inside_a_literal_reuses_committed_newest_page_without_partial_rows()
    {
        using var fixture = new CoreAppFixture();
        const int page = RemoteSnapshotSync.BatchSize;
        const int total = page + 4;
        await using var server = LoopbackImapServer.Start([Inbox(total)], Address, _password);
        server.DropDuringBodyNumber = page + 2;
        Guid account;
        Guid attachment;
        await using (var app = await OpenAsync(fixture))
        {
            account = (await AddAsync(app, server)).Id;
            await app.SyncNowAsync(account);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account).State);
            Assert.AreEqual(server.DropDuringBodyNumber, server.Bodies);
            var partial = await app.ListUnifiedInboxAsync();
            Assert.HasCount(page, partial);
            Assert.AreEqual(total.ToString(), partial[0].RemoteId);
            Assert.AreEqual("5", partial[^1].RemoteId);
            attachment = (await app.ListAttachmentsAsync(account, partial[0].Id)).Single().Id;
            Assert.HasCount(page, await app.SearchUnifiedInboxAsync("epoch51"));
        }

        await using var reopened = await OpenAsync(fixture);
        var before = server.Bodies;
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(account).State);
        Assert.AreEqual(total - page, server.Bodies - before);
        Assert.HasCount(total, await reopened.SearchUnifiedInboxAsync("epoch51"));
        var content = await reopened.OpenAttachmentAsync(account, attachment);
        Assert.IsNotNull(content);
        CollectionAssert.AreEqual(new byte[] { 0, 124, 255 }, content.Content);
        before = server.Bodies;
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(account).State);
        Assert.AreEqual(before, server.Bodies);
    }

    [TestMethod]
    public async Task Lost_STORE_reply_then_reject_retry_and_archive_keep_both_flags_and_destination_UID()
    {
        using var fixture = new CoreAppFixture();
        var archive = new SeededMailbox("Archive", ["Archive"], []) { UidValidity = 100, UidNext = 32 };
        await using var server = LoopbackImapServer.Start([Inbox(1), archive], Address, _password);
        Guid account, message;
        await using (var app = await OpenAsync(fixture))
        {
            account = (await AddAsync(app, server)).Id;
            await app.SyncNowAsync(account);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
            message = (await app.ListUnifiedInboxAsync()).Single().Id;
            server.DropAfterStoreNumber = 1;
            await app.MarkReadAsync(account, message);
            Assert.IsTrue(server.Snapshot("INBOX").Messages.Single().IsRead);
            Assert.AreEqual(new FlagSyncSummary(1, 0), await app.GetFlagSyncSummaryAsync(account));
        }

        await using var reopened = await OpenAsync(fixture);
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(new FlagSyncSummary(0, 0), await reopened.GetFlagSyncSummaryAsync(account));
        server.RejectStore = true;
        await reopened.MarkFlaggedAsync(account, message, true);
        Assert.AreEqual(new FlagSyncSummary(0, 1), await reopened.GetFlagSyncSummaryAsync(account));
        Assert.IsFalse(server.Snapshot("INBOX").Messages.Single().IsFlagged);
        server.RejectStore = false;
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(new FlagSyncSummary(0, 0), await reopened.GetFlagSyncSummaryAsync(account));
        Assert.IsTrue(server.Snapshot("INBOX").Messages.Single().IsFlagged);
        var destination = (await reopened.ListMailboxesAsync(account)).Single(b => b.Role == MailboxRole.Archive);
        await reopened.MoveMessageAsync(account, message, destination.Id);
        Assert.AreEqual(1, server.Moves);
        Assert.IsEmpty(server.Snapshot("INBOX").Messages);
        var actual = server.Snapshot("Archive").Messages.Single();
        Assert.IsTrue(actual.IsRead && actual.IsFlagged);
        Assert.AreEqual(32u, actual.Uid);
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(account).State);
        var local = (await reopened.ListMessagesAsync(account, destination.Id)).Single();
        Assert.AreEqual(message, local.Id);
        Assert.AreEqual("32", local.RemoteId);
        Assert.IsTrue(local.IsRead && local.IsFlagged);
        Assert.AreEqual(1, server.Bodies);
    }

    [TestMethod]
    public async Task Reused_session_does_not_write_old_intent_to_recycled_UID()
    {
        using var fixture = new CoreAppFixture();
        await using var server = LoopbackImapServer.Start([Inbox(1)], Address, _password);
        await using var app = await OpenAsync(fixture);
        var account = (await AddAsync(app, server)).Id;
        await app.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
        var original = (await app.ListUnifiedInboxAsync()).Single();
        await app.MarkReadLocallyAsync(account, original.Id);

        server.Replace(Inbox(1, epoch: 52));
        await app.SyncNowAsync(account);
        Assert.AreEqual(0, server.Stores);
        Assert.IsFalse(server.Snapshot("INBOX").Messages.Single().IsRead);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
        var current = (await app.ListUnifiedInboxAsync()).Single();
        Assert.AreNotEqual(original.Id, current.Id);
        Assert.IsFalse(current.IsRead);
        Assert.AreEqual("Epoch 52 number 1", current.Subject);
        Assert.HasCount(1, await app.SearchUnifiedInboxAsync("epoch52"));
        Assert.IsEmpty(await app.SearchUnifiedInboxAsync("epoch51"));
        Assert.AreEqual(new FlagSyncSummary(0, 0), await app.GetFlagSyncSummaryAsync(account));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Already_writable_session_reselects_before_a_second_uid_command(bool move)
    {
        using var fixture = new CoreAppFixture();
        var archive = new SeededMailbox("Archive", ["Archive"], []) { UidValidity = 100, UidNext = 32 };
        await using var server = LoopbackImapServer.Start([Inbox(1), archive], Address, _password);
        await using var app = await OpenAsync(fixture);
        var account = (await AddAsync(app, server)).Id;
        await app.SyncNowAsync(account);
        var message = (await app.ListUnifiedInboxAsync()).Single();
        await app.MarkReadAsync(account, message.Id);
        Assert.AreEqual(1, server.Stores);
        server.Replace(Inbox(1, epoch: 52));
        if (move)
        {
            var destination = (await app.ListMailboxesAsync(account)).Single(b => b.Role == MailboxRole.Archive);
            await Assert.ThrowsAsync<ImapProtocolException>(() => app.MoveMessageAsync(account, message.Id, destination.Id));
        }
        else
        {
            await app.MarkFlaggedAsync(account, message.Id, true);
        }
        Assert.AreEqual(0, server.Moves);
        Assert.AreEqual(1, server.Stores);
        Assert.IsFalse(server.Snapshot("INBOX").Messages.Single().IsFlagged);
        await app.SyncNowAsync(account);
        Assert.AreEqual("Epoch 52 number 1", (await app.ListUnifiedInboxAsync()).Single().Subject);
        Assert.AreEqual(new FlagSyncSummary(0, 0), await app.GetFlagSyncSummaryAsync(account));
    }
}
