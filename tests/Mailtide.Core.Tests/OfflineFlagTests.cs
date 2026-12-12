using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class OfflineFlagTests
{
    private static async Task<MessageInfo> SeedAsync(CoreAppFixture f, MailtideApp app, uint epoch = 8)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = epoch });
        f.Imap.SeedMessages("INBOX", new RemoteMessage("7", "offline", "a@example.org", DateTimeOffset.UnixEpoch, false, "body"));
        var a = await app.AddManualAccountAsync(new("A", "a@example.org", "imap.example.org", 993,
            "smtp.example.org", 587, Guid.NewGuid().ToString()));
        await app.SyncNowAsync(a.Id);
        return (await app.ListUnifiedInboxAsync()).Single();
    }

    [TestMethod]
    public async Task Offline_read_and_star_survive_reopen_and_reconnect()
    {
        using var f = new CoreAppFixture();
        MessageInfo m;
        await using (var app = await f.OpenAppAsync())
        {
            m = await SeedAsync(f, app);
            f.Imap.FailWith = new IOException();
            await app.MarkReadAsync(m.AccountId, m.Id);
            await app.MarkFlaggedAsync(m.AccountId, m.Id, true);
            await app.MarkUnreadAsync(m.AccountId, m.Id);
            await app.MarkReadAsync(m.AccountId, m.Id);
            Assert.IsTrue((await app.ListUnifiedInboxAsync()).Single().IsRead);
        }
        f.Imap.FailWith = null;
        await using var reopened = await f.OpenAppAsync();
        Assert.IsEmpty(await reopened.SearchUnifiedInboxAsync("is:unread"));
        await reopened.SyncNowAsync(m.AccountId);
        var after = (await reopened.ListUnifiedInboxThreadsAsync()).Single().Latest;
        Assert.IsTrue(after.IsRead);
        Assert.IsTrue(after.IsFlagged);
        Assert.AreEqual(0, (await reopened.ListAccountsAsync()).Single().UnreadCount);
        Assert.AreEqual("7", f.Imap.LastSetSeenRemoteId);
        Assert.IsTrue(f.Imap.LastSetFlaggedValue);
    }

    [TestMethod]
    public async Task Late_STORE_cannot_acknowledge_a_newer_opposite_intent()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var m = await SeedAsync(f, app);
        f.Imap.SeenStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Imap.ReleaseSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var mark = app.MarkReadAsync(m.AccountId, m.Id);
        await f.Imap.SeenStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        var undo = app.MarkUnreadAsync(m.AccountId, m.Id, cancellation.Token);
        Assert.IsFalse((await app.ListUnifiedInboxAsync()).Single().IsRead);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => undo);
        f.Imap.ReleaseSeen.SetResult();
        await mark;
        Assert.AreEqual(new FlagSyncSummary(1, 0), await app.GetFlagSyncSummaryAsync(m.AccountId));
        await app.SyncNowAsync(m.AccountId);
        Assert.AreEqual("7", f.Imap.LastSetUnseenRemoteId);
        Assert.IsEmpty(await app.GetPendingFlagIdsAsync(m.AccountId));
        await app.SyncNowAsync(m.AccountId);
        Assert.IsFalse((await app.ListUnifiedInboxAsync()).Single().IsRead);
        f.Imap.SeedMessages("INBOX", new RemoteMessage("7", "offline", "a@example.org", DateTimeOffset.UnixEpoch, true, "body"));
        await app.SyncNowAsync(m.AccountId);
        Assert.IsTrue((await app.ListUnifiedInboxAsync()).Single().IsRead);
    }

    [TestMethod]
    [DataRow("removed")]
    [DataRow("deleted")]
    [DataRow("reused")]
    [DataRow("unknown")]
    public async Task Pending_flags_never_replay_on_invalid_identity(string scenario)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var m = await SeedAsync(f, app, scenario == "unknown" ? 0U : 8U);
        await app.MarkReadLocallyAsync(m.AccountId, m.Id);
        Assert.HasCount(1, await app.GetPendingFlagIdsAsync(m.AccountId));
        if (scenario == "removed")
            await app.RemoveAccountAsync(m.AccountId);
        else
        {
            if (scenario == "deleted") f.Imap.ClearMessages();
            else f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 99 });
            await app.SyncNowAsync(m.AccountId);
        }
        Assert.IsEmpty(await app.GetPendingFlagIdsAsync(m.AccountId));
        Assert.IsNull(f.Imap.LastSetSeenRemoteId);
        Assert.IsTrue((await app.ListUnifiedInboxAsync()).All(x => !x.IsRead && x.Id != m.Id));
    }

    [TestMethod]
    public async Task Refusal_is_visible_and_manual_sync_retries_after_permissions_change()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var m = await SeedAsync(f, app);
        f.Imap.StoreError = new FlagRejectedException();
        await app.MarkReadAsync(m.AccountId, m.Id);
        Assert.AreEqual(new FlagSyncSummary(0, 1), await app.GetFlagSyncSummaryAsync(m.AccountId));
        Assert.IsTrue((await app.ListUnifiedInboxAsync()).Single().IsRead);
        f.Imap.StoreError = null;
        await app.SyncNowAsync(m.AccountId);
        Assert.IsEmpty(await app.GetPendingFlagIdsAsync(m.AccountId));
        await app.SyncNowAsync(m.AccountId);
        Assert.IsTrue((await app.ListUnifiedInboxAsync()).Single().IsRead);
    }

    [TestMethod]
    public async Task Local_edit_rolls_back_with_its_pending_row()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var m = await SeedAsync(f, app);
        using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail BEFORE INSERT ON PendingFlags BEGIN SELECT RAISE(ABORT,'full'); END";
        command.ExecuteNonQuery();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => app.MarkReadAsync(m.AccountId, m.Id));
        Assert.IsFalse((await app.ListUnifiedInboxAsync()).Single().IsRead);
        Assert.IsEmpty(await app.GetPendingFlagIdsAsync(m.AccountId));
    }

    [TestMethod]
    public async Task Repeated_offline_edits_do_not_multiply_background_connections()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var m = await SeedAsync(f, app);
        for (var i = 0; i < 100; i++)
            await app.MarkInMailboxAsync(m.AccountId, m.MailboxId, m.Id, false, i % 2 == 0, default, localOnly: true);
        var sentinel = new FakeImapClientFactory { SeenStarted = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        f.Imap.Servers["second@example.org"] = sentinel;
        sentinel.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        sentinel.SeedMessages("INBOX", new RemoteMessage("7", "second", "b@example.org", DateTimeOffset.UnixEpoch, false, "test"));
        var other = await app.AddManualAccountAsync(new("Second", "second@example.org", "imap.example.org", 993,
            "smtp.example.org", 587, Guid.NewGuid().ToString()));
        await app.SyncNowAsync(other.Id);
        var second = (await app.ListUnifiedInboxAsync()).Single(x => x.AccountId == other.Id);
        await app.MarkReadLocallyAsync(other.Id, second.Id);
        var attempts = f.Imap.CreateCount;
        f.Imap.FailWith = new IOException();
        app.StartForegroundSync(TimeSpan.FromHours(1));
        await sentinel.SeenStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await app.StopForegroundSyncAsync();
        Assert.IsTrue(f.Imap.CreateCount - attempts <= 6, $"Connections: {f.Imap.CreateCount - attempts}");
        Assert.AreEqual(1, (await app.GetFlagSyncSummaryAsync(m.AccountId)).Pending);
    }

    [TestMethod]
    public async Task Local_read_while_MOVE_is_in_flight_cannot_silently_disappear()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var m = await SeedAsync(f, app);
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 8 },
            new RemoteMailbox("Archive", "Archive", MailboxRole.Archive) { UidValidity = 9 });
        await app.SyncNowAsync(m.AccountId);
        var target = (await app.ListMailboxesAsync(m.AccountId)).Single(x => x.Role == MailboxRole.Archive);
        f.Imap.MoveStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Imap.ResumeMove = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var move = app.MoveMessageAsync(m.AccountId, m.Id, target.Id);
        await f.Imap.MoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var edit = app.MarkReadLocallyAsync(m.AccountId, m.Id);
        f.Imap.ResumeMove.SetResult();
        await Task.WhenAll(edit, move);
        await app.SyncNowAsync(m.AccountId);
        await app.SyncNowAsync(m.AccountId);
        Assert.IsTrue((await app.ListMessagesAsync(m.AccountId, target.Id)).Single().IsRead);
        Assert.IsEmpty(await app.GetPendingFlagIdsAsync(m.AccountId));
    }
}
