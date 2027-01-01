using System.Data.Common;
using Mailtide.Core.Imap;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class CheckpointBoundaryTests
{
    private static readonly ManualAccountDraft Login =
        new("A", "a@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, "initial");

    private static RemoteMessage Message(string uid, string body) =>
        new(uid, body, "sender@example.invalid", DateTimeOffset.UnixEpoch, false, body);

    [TestMethod]
    public async Task A_second_epoch_change_retires_rejected_edits_on_already_detached_rows()
    {
        using var f = new CoreAppFixture();
        var box = new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 41 };
        f.Imap.SeedMailboxes(box);
        f.Imap.SeedMessages(box.Path, Message("1", "first"));
        Guid account;
        await using (var app = await f.OpenAppAsync())
        {
            account = (await app.AddManualAccountAsync(Login)).Id;
            await app.SyncNowAsync(account);
            var old = (await app.ListUnifiedInboxAsync()).Single().Id;
            f.Imap.SeedMailboxes(box with { UidValidity = 42 });
            f.Imap.SeedMessages(box.Path, Message("1", "second"));
            using var stop = new CancellationTokenSource();
            app.SyncProgress += (_, p) => { if (!p.Complete) stop.Cancel(); };
            await Assert.ThrowsAsync<OperationCanceledException>(() => app.SyncNowAsync(account, stop.Token));
            Assert.HasCount(2, await app.ListUnifiedInboxAsync());
            await app.MarkReadLocallyAsync(account, old);
            Assert.IsTrue((await app.GetFailedFlagIdsAsync(account)).Contains(old));
        }
        f.Imap.SeedMailboxes(box with { UidValidity = 43 });
        f.Imap.SeedMessages(box.Path, Message("1", "third"));
        await using var reopened = await f.OpenAppAsync();
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(account).State);
        var survivor = (await reopened.ListUnifiedInboxAsync()).Single();
        Assert.AreEqual("third", survivor.Subject);
        Assert.IsFalse(survivor.IsRead);
        Assert.IsNull(f.Imap.LastSetSeenRemoteId);
        Assert.IsEmpty(await reopened.GetPendingFlagIdsAsync(account));
    }

    [TestMethod]
    public async Task A_contradicted_summary_manifest_cannot_delete_a_cached_message()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var old = Message("1", "retained");
        var recent = Message("2", "new");
        f.Imap.SeedMessages("INBOX", old);
        await using var app = await f.OpenAppAsync();
        var account = (await app.AddManualAccountAsync(Login)).Id;
        await app.SyncNowAsync(account);
        var id = (await app.ListUnifiedInboxAsync()).Single().Id;
        f.Imap.SeedMessages("INBOX", recent);
        f.Imap.BeforeFetchReturns = _ =>
        {
            f.Imap.SeedMessages("INBOX", old, recent);
            return Task.CompletedTask;
        };
        await app.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account).State);
        Assert.AreEqual("retained", await app.GetMessageBodyAsync(account, id));
        f.Imap.BeforeFetchReturns = null;
        await app.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
        Assert.HasCount(2, await app.ListUnifiedInboxAsync());
        Assert.HasCount(2, f.Imap.RequestedRemoteIds);
        f.Imap.SeedMessages("INBOX", recent);
        await app.SyncNowAsync(account);
        Assert.AreEqual("new", (await app.ListUnifiedInboxAsync()).Single().Subject);
    }

    private sealed class LostCommit : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!Armed) return Task.CompletedTask;
            Armed = false;
            throw new IOException("Lost reply after commit.");
        }
    }

    private sealed class BeforeAttachments : DbCommandInterceptor
    {
        public Func<Task>? Between { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Between is { } hook && command.CommandText.Contains("FROM \"Attachments\""))
            {
                Between = null;
                await hook();
            }
            return result;
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Removing_an_origin_between_reads_cannot_silently_drop_its_attachments(bool export)
    {
        var box = new SyntheticMailbox(0, "a");
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(box.Mailbox);
        f.Imap.SeedMessages(SyntheticMailbox.Inbox, box.Messages(2).Last());
        var cut = new BeforeAttachments();
        await using var first = await f.OpenAppAsync(cut);
        var id = (await first.AddManualAccountAsync(box.Login)).Id;
        await first.SyncNowAsync(id);
        var message = (await first.ListUnifiedInboxAsync()).Single().Id;
        Assert.HasCount(1, await first.ListAttachmentsAsync(id, message));
        await using var second = await f.OpenAppAsync();
        cut.Between = async () =>
        {
            f.Imap.SeedMessages(SyntheticMailbox.Inbox);
            await second.SyncNowAsync(id);
            Assert.AreEqual(AccountSyncState.Idle, second.GetAccountStatus(id).State);
            Assert.IsEmpty(await second.ListUnifiedInboxAsync());
        };
        using var bytes = new MemoryStream();
        await Assert.ThrowsAsync<InvalidOperationException>(() => export
            ? first.WriteMessageRfc822Async(id, message, bytes) : first.StartForwardAsync(id, message));
        Assert.IsNull(cut.Between);
        Assert.AreEqual(0L, bytes.Length);
        Assert.IsEmpty(await second.ListDraftsAsync(id));
    }

    [TestMethod]
    public async Task Removal_before_the_role_reply_must_not_start_a_new_expunge()
    {
        var box = new SyntheticMailbox(0, "a");
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(box.Mailbox);
        f.Imap.SeedMessages(SyntheticMailbox.Inbox, box.Messages(1));
        await using var app = await f.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(box.Login)).Id;
        await app.SyncNowAsync(id);
        var row = (await app.ListUnifiedInboxAsync()).Single();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Imap.AfterRoleRequest = () => { entered.TrySetResult(); return release.Task; };
        var command = app.PermanentlyDeleteMessageAsync(id, row.Id);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await app.RemoveAccountAsync(id).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsEmpty(await app.ListAccountsAsync());
            Assert.IsNull(f.Imap.LastExpungeRemoteId);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<OperationCanceledException>(() => command);
        Assert.IsNull(f.Imap.LastExpungeRemoteId);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task An_unfinished_epoch_import_is_silent_even_after_the_last_old_row_is_gone(bool interrupted)
    {
        using var f = new CoreAppFixture();
        var box = new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 41 };
        var fault = new LostCommit();
        Guid account;
        await using (var app = await f.OpenAppAsync(fault))
        {
            f.Imap.SeedMailboxes(box);
            if (interrupted) f.Imap.SeedMessages(box.Path, Message("1", "old"));
            account = (await app.AddManualAccountAsync(Login)).Id;
            await app.SyncNowAsync(account);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
            f.Imap.SeedMailboxes(box with { UidValidity = 42 });
            if (interrupted)
            {
                Assert.HasCount(1, await app.ListUnifiedInboxAsync());
                f.Imap.SeedMessages(box.Path);
                fault.Armed = true;
                await app.SyncNowAsync(account);
                Assert.IsFalse(fault.Armed);
                Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account).State);
            }
        }

        await using var reopened = await f.OpenAppAsync();
        Assert.IsEmpty(await reopened.ListUnifiedInboxAsync());
        var arrivals = new List<InboxArrival>();
        reopened.InboxMessageArrived += (_, m) => arrivals.Add(m);
        var historical = Message("1", "imported");
        f.Imap.SeedMessages(box.Path, historical);
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(account).State);
        Assert.AreEqual("imported", (await reopened.ListUnifiedInboxAsync()).Single().Subject);
        Assert.IsEmpty(arrivals);
        f.Imap.SeedMessages(box.Path, historical, Message("2", "incremental"));
        await reopened.SyncNowAsync(account);
        await reopened.SyncNowAsync(account);
        Assert.AreEqual("incremental", arrivals.Single().Subject);
    }

    [TestMethod]
    public async Task A_committed_increment_is_readable_but_not_reannounced_after_a_lost_reply()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var fault = new LostCommit();
        var arrivals = new List<InboxArrival>();
        Guid account;
        await using (var app = await f.OpenAppAsync(fault))
        {
            account = (await app.AddManualAccountAsync(Login)).Id;
            await app.SyncNowAsync(account);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
            app.InboxMessageArrived += (_, m) => arrivals.Add(m);
            f.Imap.SeedMessages("INBOX", Message("1", "saved"));
            fault.Armed = true;
            await app.SyncNowAsync(account);
            Assert.IsFalse(fault.Armed);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account).State);
        }
        await using var reopened = await f.OpenAppAsync();
        reopened.InboxMessageArrived += (_, m) => arrivals.Add(m);
        Assert.AreEqual("saved", (await reopened.ListUnifiedInboxAsync()).Single().Subject);
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(account).State);
        Assert.IsEmpty(arrivals);
        Assert.HasCount(1, f.Imap.RequestedRemoteIds);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Another_account_syncs_reads_and_composes_before_a_lost_keyring_reply(bool removing)
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var cached = Message("1", "cached B");
        f.Imap.SeedMessages("INBOX", cached);
        await using var app = await f.OpenAppAsync();
        var a = await app.AddManualAccountAsync(Login);
        var b = (await app.AddManualAccountAsync(Login with { EmailAddress = "b@example.invalid" })).Id;
        await app.SyncNowAsync(b);
        var row = (await app.ListUnifiedInboxAsync()).Single();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task LoseReply(string key, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            throw new IOException("Lost keyring reply.");
        }
        if (removing) f.SecureStorage.AfterDelete = LoseReply;
        else f.SecureStorage.AfterStore = LoseReply;
        Task pending = removing ? app.RemoveAccountAsync(a.Id) :
            app.UpdateManualAccountAsync(a.Id, Login with { SmtpPort = 587, Password = "staged" });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ct = timeout.Token;
            Assert.AreEqual("cached B", await app.GetMessageBodyAsync(b, row.Id, ct));
            await app.SaveDraftAsync(b, new([], "B", "persisted"), cancellationToken: ct);
            f.Imap.SeedMessages("INBOX", cached, Message("2", "new B"));
            await app.SyncNowAsync(b, ct);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(b).State);
            var fresh = (await app.ListUnifiedInboxAsync()).Single(m => m.Subject == "new B");
            Assert.AreEqual("new B", await app.GetMessageBodyAsync(b, fresh.Id, ct));
            Assert.IsFalse(pending.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => pending);
        }
        f.SecureStorage.AfterDelete = f.SecureStorage.AfterStore = null;
        await using var reopened = await f.OpenAppAsync();
        Assert.AreEqual("persisted", (await reopened.ListDraftsAsync(b)).Single().BodyText);
        Assert.AreEqual(a, (await reopened.ListAccountsAsync()).Single(x => x.Id == a.Id));
        Assert.AreEqual(removing ? 1 : 2, f.SecureStorage.StoredCount);
        Assert.AreEqual(removing, app.GetAccountStatus(a.Id).RequiresSignIn);
        if (removing) await reopened.RemoveAccountAsync(a.Id);
        else Assert.AreEqual("initial", await f.SecureStorage.RetrieveSecretAsync(a.CredentialHandle));
        Assert.HasCount(removing ? 1 : 2, await reopened.ListAccountsAsync());
    }
}
