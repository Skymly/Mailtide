using Mailtide.Core.Auth;
using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass, DoNotParallelize]
public sealed class DeliveryStressTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [TestMethod]
    [DataRow(1103)]
    [DataRow(71237)]
    [DataRow(95531)]
    public async Task Foreground_IDLE_failure_manual_sync_and_shutdown(int seed)
    {
        var random = new Random(seed);
        using var f = new CoreAppFixture();
        var a = new FakeImapClientFactory();
        var b = new FakeImapClientFactory();
        f.Imap.Servers["a@example.org"] = a;
        f.Imap.Servers["b@example.org"] = b;
        foreach (var server in new[] { a, b })
        {
            server.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 7 });
            server.SeedMessages("INBOX", Enumerable.Range(1, 24).Select(i =>
                new RemoteMessage(i.ToString(), $"Thread {i}", "sender@example.org",
                    DateTimeOffset.UnixEpoch.AddDays(i), false, "cached")).ToArray());
        }
        f.OAuth.AuthorizeResult = new("b@example.org", Guid.NewGuid().ToString(),
            new OAuthTokenMetadata(OAuthProvider.Google, GoogleMailPreset.Authority, "synthetic-client"));
        f.OAuth.RefreshResult = new(Guid.NewGuid().ToString(), null);

        Guid first, second;
        var expected = new HashSet<Guid>();
        await using (var app = await f.OpenAppAsync())
        {
            first = (await app.AddManualAccountAsync(new("A", "a@example.org", "imap.example.org", 993,
                "smtp.example.org", 587, Guid.NewGuid().ToString()))).Id;
            second = (await app.AddGoogleAccountAsync("B")).Id;
            await Task.WhenAll(app.SyncNowAsync(first), app.SyncNowAsync(second));
            var inbox = (await app.ListUnifiedInboxAsync()).Where(x => x.AccountId == first).ToArray();
            Assert.HasCount(24, inbox);

            for (var cycle = 0; cycle < 4; cycle++)
            {
                a.IdleStarted = Signal();
                b.IdleStarted = Signal();
                app.StartForegroundSync(TimeSpan.FromHours(1));
                await Task.WhenAll(a.IdleStarted.Task, b.IdleStarted.Task).WaitAsync(Timeout);
                a.SeenStarted = Signal();
                a.ReleaseSeen = Signal();
                var sample = inbox.Where(m => !expected.Contains(m.Id)).OrderBy(_ => random.Next()).Take(4).ToList();
                var mark = app.MarkReadAsync(first, sample[0].Id);
                try
                {
                    await a.SeenStarted.Task.WaitAsync(Timeout);
                    a.SignalMailboxChange();
                    b.SignalMailboxChange();
                    using var cancel = new CancellationTokenSource();
                    var waiting = app.SyncNowAsync(first, cancel.Token);
                    var manual = app.SyncNowAsync(second);
                    await cancel.CancelAsync();
                    await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
                    await manual.WaitAsync(Timeout);
                    f.OAuth.AuthorizeFailWith = new OAuthAuthenticationException("simulated refusal");
                    await Assert.ThrowsAsync<OAuthAuthenticationException>(() => app.ReauthorizeAccountAsync(second));
                    f.OAuth.AuthorizeFailWith = null;
                    Assert.HasCount(48, await app.ListUnifiedInboxAsync());
                    foreach (var message in sample)
                    {
                        expected.Add(message.Id);
                        if (message != sample[0])
                            await app.MarkReadLocallyAsync(first, message.Id);
                    }
                    Assert.AreEqual(24, (await app.ListAccountsAsync()).Single(x => x.Id == second).UnreadCount);
                }
                finally { a.ReleaseSeen.SetResult(); }
                await mark.WaitAsync(Timeout);
                var stopping = app.StopForegroundSyncAsync();
                if (random.Next(2) == 0) app.StartForegroundSync(TimeSpan.FromHours(1));
                await Task.WhenAll(stopping, app.StopForegroundSyncAsync()).WaitAsync(Timeout);
                Assert.AreEqual(0, a.IdleWaiters, $"Seed {seed} cycle {cycle}");
                Assert.AreEqual(0, b.IdleWaiters, $"Seed {seed} cycle {cycle}");
                await app.SyncNowAsync(first);
                Assert.IsEmpty(await app.GetPendingFlagIdsAsync(first));
            }
            a.IdleStarted = Signal();
            app.StartForegroundSync(TimeSpan.FromHours(1));
            await a.IdleStarted.Task.WaitAsync(Timeout);
        }
        Assert.AreEqual(0, a.IdleWaiters);
        await using var reopened = await f.OpenAppAsync();
        await Task.WhenAll(reopened.SyncNowAsync(first), reopened.SyncNowAsync(second));
        var rows = await reopened.ListUnifiedInboxAsync();
        Assert.HasCount(48, rows);
        CollectionAssert.AreEquivalent(expected.ToList(), rows.Where(m => m.IsRead).Select(m => m.Id).ToList());
        Assert.IsEmpty(await reopened.GetPendingFlagIdsAsync(first));
    }

    [TestMethod]
    public async Task Close_cancels_manual_sync_and_drains_prior_background_transition()
    {
        using var f = new CoreAppFixture();
        var app = await f.OpenAppAsync();
        var a = await app.AddManualAccountAsync(new("A", "a@example.org", "imap.example.org",
            993, "smtp.example.org", 587, Guid.NewGuid().ToString()));
        f.Imap.ConnectStarted = Signal();
        f.Imap.BlockConnectUntil = Signal();
        var sync = app.SyncNowAsync(a.Id);
        await f.Imap.ConnectStarted.Task.WaitAsync(Timeout);
        app.StartForegroundSync();
        var stop = app.StopForegroundSyncAsync();
        try
        {
            await app.DisposeAsync().AsTask().WaitAsync(Timeout);
            Assert.IsTrue(sync.IsCanceled);
            await stop;
        }
        finally
        {
            f.Imap.BlockConnectUntil.TrySetResult();
            try { await sync; }
            catch (OperationCanceledException) { }
        }
        await using var reopened = await f.OpenAppAsync();
        await reopened.SyncNowAsync(a.Id);
        Assert.AreEqual(AccountStatus.Idle(), reopened.GetAccountStatus(a.Id));
    }

    [TestMethod]
    public async Task Removal_during_foreground_sync_does_not_terminate_the_scheduler()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = await AddAsync(app, "a");
        f.Imap.ConnectStarted = Signal();
        f.Imap.BlockConnectUntil = Signal();
        var finished = Signal();
        app.AccountWorkCompleted += (_, id) => { if (id != a) finished.TrySetResult(); };
        app.StartForegroundSync(TimeSpan.FromMilliseconds(100));
        try
        {
            await f.Imap.ConnectStarted.Task.WaitAsync(Timeout);
            await app.RemoveAccountAsync(a);
            await AddAsync(app, "b");
            f.Imap.BlockConnectUntil.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            f.Imap.BlockConnectUntil.TrySetResult();
            await app.StopForegroundSyncAsync();
        }
    }

    [TestMethod]
    public async Task Removing_account_ends_its_idle_session_while_other_accounts_stay_active()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = await AddAsync(app, "a");
        var b = await AddAsync(app, "b");
        var other = new FakeImapClientFactory();
        f.Imap.Servers["b@example.org"] = other;
        foreach (var server in new[] { f.Imap, other })
        {
            server.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 5 });
            server.IdleStarted = Signal();
            server.IdleStopped = Signal();
        }
        await Task.WhenAll(app.SyncNowAsync(a), app.SyncNowAsync(b));
        app.StartForegroundSync();
        await Task.WhenAll(f.Imap.IdleStarted!.Task, other.IdleStarted!.Task).WaitAsync(Timeout);
        await app.RemoveAccountAsync(a);
        await f.Imap.IdleStopped!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, f.Imap.IdleWaiters);
        Assert.AreEqual(1, other.IdleWaiters);
    }

    [TestMethod]
    public async Task Removal_cannot_destroy_the_only_record_of_an_active_submission()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = await AddAsync(app, "a");
        var draft = await app.SaveDraftAsync(a, new DraftContent(["x@example.org"], "Test", "Body"));
        await app.SendAsync(a, draft.Id);
        f.Smtp.BlockSubmitUntil = Signal();
        f.Smtp.SubmitStarted = Signal();
        var work = app.SendNowAsync(a);
        try
        {
            await f.Smtp.SubmitStarted.Task.WaitAsync(Timeout);
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.RemoveAccountAsync(a));
            Assert.AreEqual(OutboxItemState.Sending, (await app.ListOutboxAsync(a)).Single().State);
        }
        finally
        {
            f.Smtp.BlockSubmitUntil.TrySetResult();
            await work;
        }
        Assert.HasCount(1, f.Smtp.Submitted);
        await app.RemoveAccountAsync(a);
        Assert.IsEmpty(await app.ListAccountsAsync());
    }

    private static async Task<Guid> AddAsync(MailtideApp app, string name) =>
        (await app.AddManualAccountAsync(new(name, name + "@example.org", "imap.example.org", 993,
            "smtp.example.org", 587, Guid.NewGuid().ToString()))).Id;

    [TestMethod]
    public async Task An_unresponsive_STORE_cannot_block_offline_reads_on_another_account()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = await AddAsync(app, "a");
        var b = await AddAsync(app, "b");
        var other = new FakeImapClientFactory();
        f.Imap.Servers["b@example.org"] = other;
        foreach (var server in new[] { f.Imap, other })
        {
            server.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 7 });
            server.SeedMessages("INBOX", new RemoteMessage("1", "Subject", "s@example.org",
                DateTimeOffset.UnixEpoch, false, "body"));
            server.SeenStarted = Signal();
        }
        var readyA = Signal();
        var readyB = Signal();
        app.AccountWorkCompleted += (_, id) => (id == a ? readyA : readyB).TrySetResult();
        app.StartForegroundSync(TimeSpan.FromHours(1));
        await Task.WhenAll(readyA.Task, readyB.Task).WaitAsync(Timeout);
        var rows = await app.ListUnifiedInboxAsync();
        f.Imap.ReleaseSeen = Signal();
        try
        {
            await app.MarkReadLocallyAsync(a, rows.Single(m => m.AccountId == a).Id);
            await f.Imap.SeenStarted!.Task.WaitAsync(Timeout);
            await app.MarkReadLocallyAsync(b, rows.Single(m => m.AccountId == b).Id);
            await other.SeenStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, (await app.GetFlagSyncSummaryAsync(a)).Pending);
        }
        finally { f.Imap.ReleaseSeen.TrySetResult(); }
    }

    [TestMethod]
    public async Task Locked_keyring_during_background_sync_cannot_hold_the_offline_store()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = await AddAsync(app, "a");
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "Test", "s@example.org", DateTimeOffset.UnixEpoch, false, "body"));
        await app.SyncNowAsync(account);
        f.SecureStorage.RetrievalStarted = Signal();
        f.SecureStorage.AllowRetrieval = Signal();
        var work = app.SyncNowAsync(account);
        try
        {
            await f.SecureStorage.RetrievalStarted.Task.WaitAsync(Timeout);
            var message = (await app.ListUnifiedInboxAsync().WaitAsync(TimeSpan.FromSeconds(4))).Single();
            Assert.AreEqual("body", await app.GetMessageBodyAsync(account, message.Id));
        }
        finally
        {
            f.SecureStorage.AllowRetrieval.TrySetResult();
            await work;
        }
    }

    [TestMethod]
    public async Task Newly_added_account_syncs_before_next_period_even_if_first_account_is_stalled()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        await AddAsync(app, "a");
        var stalled = new FakeImapClientFactory { ConnectStarted = Signal(), BlockConnectUntil = Signal() };
        f.Imap.Servers["a@example.org"] = stalled;
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "Welcome", "s@example.org", DateTimeOffset.UnixEpoch, false, "body"));
        var arrived = Signal();
        app.SyncProgress += (_, p) => { if (!p.Complete) arrived.TrySetResult(); };
        app.StartForegroundSync(TimeSpan.FromHours(1));
        try
        {
            await stalled.ConnectStarted.Task.WaitAsync(Timeout);
            var b = await AddAsync(app, "b");
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var message = (await app.ListUnifiedInboxAsync()).Single();
            Assert.AreEqual(b, message.AccountId);
            Assert.AreEqual("body", await app.GetMessageBodyAsync(b, message.Id));
        }
        finally
        {
            await app.StopForegroundSyncAsync().WaitAsync(Timeout);
            stalled.BlockConnectUntil.TrySetResult();
        }
    }
}
