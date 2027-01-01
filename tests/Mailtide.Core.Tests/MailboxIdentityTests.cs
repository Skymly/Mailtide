using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class MailboxIdentityTests
{
    private static SeededMailbox Box(string path, uint epoch = 51) => new(path, [path],
        [new(1, $"Epoch {epoch}", "sender@example.invalid", DateTimeOffset.UnixEpoch, false, $"body {epoch}",
            [new("payload.bin", "application/octet-stream", [0, 2, 254])])]) { UidValidity = epoch };

    private const string User = "bound@example.invalid";
    private readonly string _secret = Guid.NewGuid().ToString("N");
    private ManualAccountDraft Login(int port) => new("Synthetic", User, "127.0.0.1", port, "127.0.0.1", 465, _secret);

    private static Task<MailtideApp> OpenAsync(CoreAppFixture fixture) =>
        MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage, fixture.OAuth,
            new MailKitImapClientFactory(), fixture.Smtp);

    [TestMethod]
    [DataRow("delete")]
    [DataRow("empty")]
    [DataRow("copy-source")]
    [DataRow("copy-destination")]
    [DataRow("fetch-body")]
    public async Task A_recycled_UID_or_destination_cannot_be_used_by_a_stale_command(string command)
    {
        using var fixture = new CoreAppFixture();
        await using var server = LoopbackImapServer.Start([Box("INBOX"), Box("Trash")], User, _secret);
        await using var app = await OpenAsync(fixture);
        var account = await app.AddManualAccountAsync(Login(server.Port));
        await app.SyncNowAsync(account.Id);
        var message = (await app.ListUnifiedInboxAsync()).Single();
        var trash = (await app.ListMailboxesAsync(account.Id)).Single(b => b.Role == MailboxRole.Trash);
        var bodies = server.Bodies;
        var replaced = command is "empty" or "copy-destination" ? "Trash" : "INBOX";
        server.Replace(Box(replaced, epoch: 52));

        await Assert.ThrowsAsync<ImapProtocolException>(() => command switch
        {
            "delete" => app.PermanentlyDeleteMessageAsync(account.Id, message.Id),
            "empty" => app.EmptyTrashAsync(account.Id),
            "fetch-body" => app.FetchMessageBodyAsync(account.Id, message.Id),
            _ => app.CopyMessageAsync(account.Id, message.Id, trash.Id),
        });

        Assert.AreEqual(0, server.Stores);
        Assert.AreEqual(0, server.Expunges);
        Assert.AreEqual(0, server.Copies);
        Assert.AreEqual(bodies, server.Bodies);
        Assert.AreEqual("Epoch 52", server.Snapshot(replaced).Messages.Single().Subject);
        Assert.AreEqual(message.Id, (await app.ListUnifiedInboxAsync()).Single().Id);
        Assert.AreEqual("body 51", (await app.GetMessageBodyAsync(account.Id, message.Id))?.Trim());
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account.Id).State);
        var box = (await app.ListMailboxesAsync(account.Id)).Single(b => b.Path == replaced);
        Assert.AreEqual("Epoch 52", (await app.ListMessagesAsync(account.Id, box.Id)).Single().Subject);
    }

    [TestMethod]
    public async Task Copy_and_targeted_expunge_preserve_an_unrelated_deleted_UID_and_the_copied_attachment()
    {
        using var fixture = new CoreAppFixture();
        var inbox = Box("INBOX");
        var first = inbox.Messages.Single();
        inbox = inbox with { Messages = [first, first with { Uid = 2, Deleted = true }], UidNext = 3 };
        await using var server = LoopbackImapServer.Start([inbox, Box("Trash")], User, _secret);
        await using var app = await OpenAsync(fixture);
        var account = await app.AddManualAccountAsync(Login(server.Port));
        await app.SyncNowAsync(account.Id);
        var message = (await app.ListUnifiedInboxAsync()).Single(m => m.RemoteId == "1");
        var trash = (await app.ListMailboxesAsync(account.Id)).Single(b => b.Role == MailboxRole.Trash);
        var copy = await app.CopyMessageAsync(account.Id, message.Id, trash.Id);
        await app.PermanentlyDeleteMessageAsync(account.Id, message.Id);
        Assert.AreEqual(1, server.Copies);
        Assert.AreEqual(1, server.Expunges);
        Assert.AreEqual(2u, server.Snapshot("INBOX").Messages.Single().Uid);
        Assert.HasCount(2, server.Snapshot("Trash").Messages);
        var copied = (await app.ListAttachmentsAsync(account.Id, copy)).Single();
        CollectionAssert.AreEqual(new byte[] { 0, 2, 254 }, (await app.OpenAttachmentAsync(account.Id, copied.Id))!.Content);
        await app.EmptyTrashAsync(account.Id);
        Assert.IsEmpty(server.Snapshot("Trash").Messages);
        Assert.IsEmpty(await app.ListMessagesAsync(account.Id, trash.Id));
        Assert.IsNull(await app.OpenAttachmentAsync(account.Id, copied.Id));
        Assert.IsEmpty(Directory.GetFiles(fixture.AppDataDirectory, ".sync-*.journal"));
    }

    [TestMethod]
    public async Task Single_message_deletion_does_not_fall_back_to_a_blanket_expunge()
    {
        using var fixture = new CoreAppFixture();
        await using var server = LoopbackImapServer.Start([Box("INBOX")], User, _secret);
        server.DisableUidPlus = true;
        await using var app = await OpenAsync(fixture);
        var account = await app.AddManualAccountAsync(Login(server.Port));
        await app.SyncNowAsync(account.Id);
        var message = (await app.ListUnifiedInboxAsync()).Single();
        await Assert.ThrowsAsync<ImapProtocolException>(() => app.PermanentlyDeleteMessageAsync(account.Id, message.Id));
        Assert.AreEqual(0, server.Stores);
        Assert.AreEqual(0, server.Expunges);
        Assert.AreEqual(1u, server.Snapshot("INBOX").Messages.Single().Uid);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Replaced_Mailbox_cannot_be_renamed_or_deleted(bool rename)
    {
        using var fixture = new CoreAppFixture();
        var box = new RemoteMailbox("Project", "Project", null) { UidValidity = 23 };
        fixture.Imap.SeedMailboxes(box);
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Login(993));
        await app.SyncNowAsync(account.Id);
        var cached = (await app.ListMailboxesAsync(account.Id)).Single();
        fixture.Imap.SeedMailboxes(box with { UidValidity = 24 });
        await Assert.ThrowsAsync<ImapProtocolException>(() => rename
            ? app.RenameMailboxAsync(account.Id, cached.Id, "Replacement")
            : app.DeleteMailboxAsync(account.Id, cached.Id));
        Assert.IsNull(fixture.Imap.LastRenamedMailboxPath);
        Assert.IsNull(fixture.Imap.LastDeletedMailboxPath);
        Assert.AreEqual(cached, (await app.ListMailboxesAsync(account.Id)).Single());
    }

    [TestMethod]
    public async Task Failed_local_delete_retains_the_original_attachment_until_sync_confirms_removal()
    {
        using var fixture = new CoreAppFixture();
        await using var server = LoopbackImapServer.Start([Box("INBOX")], User, _secret);
        await using var app = await OpenAsync(fixture);
        var account = await app.AddManualAccountAsync(Login(server.Port));
        await app.SyncNowAsync(account.Id);
        var message = (await app.ListUnifiedInboxAsync()).Single();
        var file = (await app.ListAttachmentsAsync(account.Id, message.Id)).Single();
        using var db = StoreTestDatabase.Open(Path.Combine(fixture.AppDataDirectory, "mailtide.db"));
        using var sql = db.CreateCommand();
        sql.CommandText = "CREATE TRIGGER block_delete BEFORE DELETE ON Messages BEGIN SELECT RAISE(ABORT, 'injected'); END";
        sql.ExecuteNonQuery();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
            () => app.PermanentlyDeleteMessageAsync(account.Id, message.Id));
        Assert.AreEqual(1, server.Expunges);
        Assert.IsEmpty(server.Snapshot("INBOX").Messages);
        Assert.AreEqual(message.Id, (await app.ListUnifiedInboxAsync()).Single().Id);
        CollectionAssert.AreEqual(new byte[] { 0, 2, 254 }, (await app.OpenAttachmentAsync(account.Id, file.Id))!.Content);
        sql.CommandText = "DROP TRIGGER block_delete";
        sql.ExecuteNonQuery();
        await app.SyncNowAsync(account.Id);
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
        Assert.IsNull(await app.OpenAttachmentAsync(account.Id, file.Id));
        Assert.IsEmpty(Directory.GetFiles(fixture.AppDataDirectory, ".sync-*.journal"));
    }

    [TestMethod]
    public async Task Truncated_search_with_success_response_neither_clears_Trash_nor_deletes_cached_mail()
    {
        using var fixture = new CoreAppFixture();
        await using var server = LoopbackImapServer.Start([Box("INBOX"), Box("Trash")], User, _secret);
        await using var app = await OpenAsync(fixture);
        var account = await app.AddManualAccountAsync(Login(server.Port));
        await app.SyncNowAsync(account.Id);
        var trash = (await app.ListMailboxesAsync(account.Id)).Single(b => b.Role == MailboxRole.Trash);
        var cached = (await app.ListMessagesAsync(account.Id, trash.Id)).Single();
        server.IncompleteSearchPath = "Trash";
        await Assert.ThrowsAsync<ImapProtocolException>(() => app.EmptyTrashAsync(account.Id));
        Assert.AreEqual(0, server.Stores);
        Assert.AreEqual(0, server.Expunges);
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account.Id).State);
        Assert.AreEqual(cached.Id, (await app.ListMessagesAsync(account.Id, trash.Id)).Single().Id);
        Assert.HasCount(1, server.Snapshot("Trash").Messages);
        server.IncompleteSearchPath = null;
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account.Id).State);
        Assert.AreEqual(2, server.Bodies);
    }

    [TestMethod]
    public async Task Acknowledged_COPY_with_failed_index_write_recovers_from_server_without_an_orphan_blob()
    {
        using var fixture = new CoreAppFixture();
        await using var server = LoopbackImapServer.Start([Box("INBOX"), Box("Trash")], User, _secret);
        await using var app = await OpenAsync(fixture);
        var account = await app.AddManualAccountAsync(Login(server.Port));
        await app.SyncNowAsync(account.Id);
        var source = (await app.ListUnifiedInboxAsync()).Single();
        var trash = (await app.ListMailboxesAsync(account.Id)).Single(b => b.Role == MailboxRole.Trash);
        string[] Files() => Directory.GetFiles(Path.Combine(fixture.AppDataDirectory, "accounts"), "*", SearchOption.AllDirectories);
        using var db = StoreTestDatabase.Open(Path.Combine(fixture.AppDataDirectory, "mailtide.db"));
        using var sql = db.CreateCommand();
        sql.CommandText = "CREATE TRIGGER block_copy BEFORE INSERT ON MessageSearchKeys BEGIN SELECT RAISE(ABORT, 'injected'); END";
        sql.ExecuteNonQuery();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => app.CopyMessageAsync(account.Id, source.Id, trash.Id));
        Assert.HasCount(2, server.Snapshot("Trash").Messages);
        Assert.HasCount(1, await app.ListMessagesAsync(account.Id, trash.Id));
        Assert.HasCount(2, Files());
        Assert.IsEmpty(Directory.GetFiles(fixture.AppDataDirectory, ".sync-*.journal"));
        sql.CommandText = "DROP TRIGGER block_copy";
        sql.ExecuteNonQuery();
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(1, server.Copies);
        Assert.HasCount(3, Files());
        var copy = (await app.ListMessagesAsync(account.Id, trash.Id)).Single(m => m.RemoteId == "2");
        var file = (await app.ListAttachmentsAsync(account.Id, copy.Id)).Single();
        CollectionAssert.AreEqual(new byte[] { 0, 2, 254 }, (await app.OpenAttachmentAsync(account.Id, file.Id))!.Content);
    }

    [TestMethod]
    public async Task Failed_second_part_of_a_manual_fetch_preserves_the_old_message_and_removes_partial_files()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var first = new RemoteMessage("1", "cached", User, DateTimeOffset.UnixEpoch, false, "original");
        fixture.Imap.SeedMessages("INBOX", first);
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Login(993));
        await app.SyncNowAsync(account.Id);
        var message = (await app.ListUnifiedInboxAsync()).Single();
        fixture.Imap.SeedMessages("INBOX", first with
        {
            BodyText = "replacement",
            Attachments =
            [
                new("a.bin", "application/octet-stream", [1]),
                new("b.bin", "application/octet-stream", [])
                {
                    WriteContentAsync = (stream, _) =>
                    {
                        stream.WriteByte(2);
                        throw new IOException("Injected part failure.");
                    },
                },
            ],
        });
        await Assert.ThrowsAsync<IOException>(() => app.FetchMessageBodyAsync(account.Id, message.Id));
        Assert.AreEqual("original", await app.GetMessageBodyAsync(account.Id, message.Id));
        Assert.IsEmpty(await app.ListAttachmentsAsync(account.Id, message.Id));
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(fixture.AppDataDirectory, "accounts"), "*", SearchOption.AllDirectories));
        Assert.IsEmpty(Directory.GetFiles(fixture.AppDataDirectory, ".sync-*.journal"));
    }
}
