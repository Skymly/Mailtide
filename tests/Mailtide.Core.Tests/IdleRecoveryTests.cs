using System.Diagnostics;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass, DoNotParallelize]
public sealed class IdleRecoveryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cancellation_does_not_wait_for_a_silent_IDLE_peer(bool duringDone)
    {
        await using var server = Start(Seed(1));
        var stop = server.Schedule.At(duringDone ? Op.Done : Op.Idle, 1, hold: true);
        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync("127.0.0.1", server.Port, A.Address, A.Login.Password);
        using var cancel = new CancellationTokenSource();
        var pending = client.WaitForMailboxChangeAsync("INBOX", cancel.Token);
        try
        {
            await stop.Arrived.WaitAsync(Timeout);
            Assert.IsFalse(pending.IsCompleted);
            var elapsed = Stopwatch.StartNew();
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            SyntheticEvidence.Write("silent-idle", new { duringDone, elapsed.ElapsedMilliseconds, server.Commands });
        }
        finally
        {
            stop.Release();
            try { await pending.WaitAsync(Timeout); }
            catch (OperationCanceledException) { }
            catch (ImapProtocolException) { }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reapplying_a_credential_retires_the_authenticated_session_even_after_an_ABA_change(bool peer)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        _ = server.Schedule;
        var login = A.Login with { ImapPort = server.Port };
        await using var owner = await OpenAsync(f);
        await using var other = await OpenAsync(f);
        var writer = peer ? other : owner;
        Guid a = (await owner.AddManualAccountAsync(login)).Id;
        await owner.SyncNowAsync(a);
        await owner.SyncNowAsync(a);
        int Logins() => server.Schedule.Trace.Count(h => h.Operation == Op.Authenticate);
        Assert.AreEqual(1, Logins());
        Assert.IsNotNull(await writer.UpdateManualAccountAsync(a, login with { Password = "synthetic-second" }));
        Assert.IsNotNull(await writer.UpdateManualAccountAsync(a, login));
        await owner.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, owner.GetAccountStatus(a).State);
        Assert.AreEqual(2, Logins());
        Assert.AreEqual(1, server.Bodies);
        Assert.IsNotNull(await writer.UpdateManualAccountAsync(a, login with { Password = "", DisplayName = "Changed" }));
        await owner.SyncNowAsync(a);
        Assert.AreEqual(2, Logins());
        Assert.AreEqual(1, server.Bodies);
        await owner.RemoveAccountAsync(a);
        await server.LogoutReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(2, server.Schedule.Trace.Count(h => h.Operation == Op.Logout));
        Assert.IsEmpty(await owner.ListAccountsAsync());
    }

    [TestMethod]
    public async Task Removal_closes_only_the_removed_accounts_pooled_connection()
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        _ = server.Schedule;
        await using var app = await OpenAsync(f);
        var login = A.Login with { ImapPort = server.Port };
        Guid a = (await app.AddManualAccountAsync(login)).Id;
        Guid b = (await app.AddManualAccountAsync(login)).Id;
        await app.SyncNowAsync(a);
        await app.SyncNowAsync(b);
        Assert.AreEqual(2, server.ActiveSessions);
        await app.RemoveAccountAsync(a);
        await server.LogoutReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await app.SyncNowAsync(b);
        var trace = server.Schedule.Trace;
        Assert.AreEqual(1, trace.Single(h => h.Operation == Op.Logout).Session);
        Assert.AreEqual(2, trace.Count(h => h.Operation == Op.Authenticate));
        Assert.AreEqual(2, trace.Last(h => h.Operation == Op.Search).Session);
        Assert.AreEqual(b, (await app.ListUnifiedInboxAsync()).Single().AccountId);
    }

    [TestMethod]
    [DataRow("disconnect")]
    [DataRow("tagged-ok")]
    [DataRow("sign-in")]
    public async Task Idle_termination_backs_off_while_manual_work_and_resume_remain_available(string cause)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        var initial = server.Schedule.At(Op.Idle, 1, cause switch
        {
            "disconnect" => Reply.Disconnect,
            "tagged-ok" => Reply.EndIdle,
            _ => Reply.Normal,
        }, hold: true);
        var next = server.Schedule.At(Op.Idle, 2, hold: true);
        var resumed = server.Schedule.At(Op.Idle, 3, hold: true);
        await using var app = await OpenAsync(f);
        var login = A.Login with { ImapPort = server.Port };
        var a = (await app.AddManualAccountAsync(login)).Id;
        await app.SyncNowAsync(a);
        var firstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int completed = 0;
        app.AccountWorkCompleted += (_, id) =>
        {
            if (id != a) return;
            if (Interlocked.Increment(ref completed) == 1) firstPass.TrySetResult();
            else lastPass.TrySetResult();
        };
        void StartTwice()
        {
            app.StartForegroundSync(TimeSpan.FromHours(1));
            app.StartForegroundSync(TimeSpan.FromHours(1));
        }
        try
        {
            StartTwice();
            await Task.WhenAll(firstPass.Task, initial.Arrived).WaitAsync(Timeout);
            Assert.AreEqual(2, server.Schedule.Trace.Count(t => t.Operation == Op.Search));
            var watch = Stopwatch.StartNew();
            if (cause == "sign-in") Assert.IsNotNull(await app.UpdateManualAccountAsync(a, login));
            else initial.Release();

            server.Replace(Seed(2));
            await app.SyncNowAsync(a).WaitAsync(Timeout);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
            Assert.HasCount(2, await app.ListUnifiedInboxAsync());
            await next.Arrived.WaitAsync(Timeout);
            watch.Stop();
            Assert.IsGreaterThanOrEqualTo(800L, watch.ElapsedMilliseconds);
            Assert.AreEqual(1, Volatile.Read(ref completed));
            Assert.AreEqual(3, server.Schedule.Trace.Count(t => t.Operation == Op.Search));
            Assert.AreEqual(2, server.Bodies);

            var leaving = app.StopForegroundSyncAsync();
            StartTwice();
            await Task.WhenAll(leaving, resumed.Arrived, lastPass.Task).WaitAsync(Timeout);
            await app.StopForegroundSyncAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(2, Volatile.Read(ref completed));
            Assert.AreEqual(2, server.Bodies);
            var sessions = server.Schedule.Trace.Where(t => t.Operation == Op.Idle).Select(t => t.Session).ToArray();
            Assert.HasCount(3, sessions);
            Assert.AreEqual(3, sessions.Distinct().Count());
            var reads = server.Schedule.Trace.Where(t => t.Operation == Op.Search).Select(t => t.Session).ToArray();
            Assert.HasCount(4, reads);
            Assert.AreEqual(cause == "sign-in" ? 2 : 1, reads.Distinct().Count());
            Assert.IsFalse(reads.Intersect(sessions).Any());
            SyntheticEvidence.Write("foreground", new
            {
                cause, watch.ElapsedMilliseconds, sessions, reads, completed, server.BodyRequests, server.Bodies,
            });
        }
        finally
        {
            initial.Release();
            next.Release();
            resumed.Release();
            await app.StopForegroundSyncAsync().WaitAsync(Timeout);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_foreground_window_drops_sessions_outdated_by_another_window(bool removed)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        var one = server.Schedule.At(Op.Idle, 1, hold: true);
        var two = server.Schedule.At(Op.Idle, 2, hold: true);
        var firstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await OpenAsync(f);
        await using var peer = await OpenAsync(f);
        var login = A.Login with { ImapPort = server.Port };
        var a = (await app.AddManualAccountAsync(login)).Id;
        await app.SyncNowAsync(a);
        app.AccountWorkCompleted += (_, id) => { if (id == a) firstPass.TrySetResult(); };
        app.StartForegroundSync(TimeSpan.FromHours(1));
        try
        {
            await Task.WhenAll(one.Arrived, firstPass.Task).WaitAsync(Timeout);
            var first = server.Schedule.Trace.Single(h => h.Operation == Op.Idle).Session;
            if (removed)
            {
                await peer.RemoveAccountAsync(a);
                Assert.IsEmpty(await app.ListAccountsAsync());
            }
            else
            {
                await peer.UpdateManualAccountAsync(a, login);
                await app.SyncNowAsync(a);
                Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
                await two.Arrived.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.AreNotEqual(first, server.Schedule.Trace.Last(h => h.Operation == Op.Idle).Session);
            }
            await server.LogoutReceived.Task.WaitAsync(TimeSpan.FromSeconds(4));
            var trace = server.Schedule.Trace;
            Assert.IsTrue(trace.Any(h => h.Operation == Op.Logout && h.Session != first));
            Assert.AreEqual(removed ? 1 : 2, trace.Count(h => h.Operation == Op.Idle));
            Assert.AreEqual(removed ? 2 : 4, trace.Count(h => h.Operation == Op.Authenticate));
        }
        finally
        {
            try { await app.StopForegroundSyncAsync().WaitAsync(Timeout); }
            finally { one.Release(); two.Release(); }
        }
    }

    [TestMethod]
    public async Task Retiring_a_slow_native_prompt_does_not_block_foreground_discovery_of_new_accounts()
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        _ = server.Schedule;
        await using var app = await OpenAsync(f);
        await using var peer = await OpenAsync(f);
        var login = A.Login with { ImapPort = server.Port };
        var old = (await app.AddManualAccountAsync(login)).Id;
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.SecureStorage.BeforeRead = async (_, ct) =>
        {
            if (!read.TrySetResult()) return;
            using var notify = ct.Register(() => cancelled.TrySetResult());
            await release.Task; // Simulate a native prompt that cannot return until dismissed.
        };
        app.AccountWorkCompleted += (_, id) => completed.TrySetResult(id);
        var idle = server.Schedule.At(Op.Idle, 1, hold: true);
        app.StartForegroundSync(TimeSpan.FromHours(1));
        try
        {
            await read.Task.WaitAsync(Timeout);
            await peer.RemoveAccountAsync(old);
            await cancelled.Task.WaitAsync(Timeout);
            var other = (await peer.AddManualAccountAsync(login)).Id;
            Assert.AreNotEqual(old, other);
            Assert.AreEqual(other, await completed.Task.WaitAsync(TimeSpan.FromSeconds(4)));
            await idle.Arrived.WaitAsync(Timeout);
            Assert.AreEqual(other, (await app.ListUnifiedInboxAsync()).Single().AccountId);
            Assert.AreEqual(1, server.Bodies);
            Assert.IsFalse(release.Task.IsCompleted);
            var stopping = app.StopForegroundSyncAsync();
            Assert.IsFalse(stopping.IsCompleted);
            release.TrySetResult();
            await stopping.WaitAsync(Timeout);
            Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(old));
            Assert.AreEqual(2, server.Schedule.Trace.Count(t => t.Operation == Op.Authenticate));
        }
        finally
        {
            release.TrySetResult();
            try { await app.StopForegroundSyncAsync().WaitAsync(Timeout); }
            finally { idle.Release(); }
        }
    }

    [TestMethod]
    public async Task Reauthorization_cancels_an_old_IDLE_authentication_stalled_before_the_first_reply()
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        var authenticating = server.Schedule.At(Op.Authenticate, 2, hold: true);
        var idle = server.Schedule.At(Op.Idle, 1, hold: true);
        await using var app = await OpenAsync(f);
        var login = A.Login with { ImapPort = server.Port };
        var a = (await app.AddManualAccountAsync(login)).Id;
        await app.SyncNowAsync(a);
        var firstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.AccountWorkCompleted += (_, _) => firstPass.TrySetResult();
        app.StartForegroundSync(TimeSpan.FromHours(1));
        try
        {
            await Task.WhenAll(authenticating.Arrived, firstPass.Task).WaitAsync(Timeout);
            await app.UpdateManualAccountAsync(a, login).WaitAsync(Timeout);
            await idle.Arrived.WaitAsync(TimeSpan.FromSeconds(4));
            var steps = server.Schedule.Trace;
            var auth = steps.Where(t => t.Operation == Op.Authenticate).ToArray();
            Assert.HasCount(3, auth);
            Assert.AreNotEqual(auth[1].Session, auth[2].Session);
            Assert.AreEqual(auth[2].Session, steps.Single(t => t.Operation == Op.Idle).Session);
            Assert.AreEqual(1, server.Bodies);
        }
        finally
        {
            authenticating.Release();
            try { await app.StopForegroundSyncAsync().WaitAsync(Timeout); }
            finally { idle.Release(); }
        }
    }

    [TestMethod]
    public async Task Two_accounts_at_the_same_login_do_not_share_a_busy_session()
    {
        using var fixture = new CoreAppFixture();
        await using var server = Start(Seed(1));
        await using var app = await OpenAsync(fixture);
        var login = A.Login with { ImapPort = server.Port };
        Guid a = (await app.AddManualAccountAsync(login)).Id;
        Guid b = (await app.AddManualAccountAsync(login with { DisplayName = "Second" })).Id;
        Assert.AreNotEqual(a, b);
        var hold = server.Schedule.At(Op.Search, 1, hold: true);
        var blocked = app.SyncNowAsync(a);
        try
        {
            await hold.Arrived.WaitAsync(Timeout);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.SyncNowAsync(b, deadline.Token);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(b).State);
            Assert.AreEqual(b, (await app.ListUnifiedInboxAsync()).Single().AccountId);
            Assert.IsFalse(blocked.IsCompleted);
            Assert.AreEqual(2, server.Schedule.Trace.Count(t => t.Operation == Op.Authenticate));
        }
        finally
        {
            hold.Release();
            await blocked.WaitAsync(Timeout);
        }
        Assert.HasCount(2, await app.ListUnifiedInboxAsync());
        StoreAudit.Read(fixture.AppDataDirectory).RequireClean();
    }
}
