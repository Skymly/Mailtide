using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.FlagGenerationTests;
using static Mailtide.Core.Tests.ImapScheduleTests;
using static Mailtide.Core.Tests.UpgradeMatrixTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class FlagRetryTests
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(15);

    private static async Task<MessageInfo> SetupAsync(MailtideApp app, int port)
    {
        var a = await app.AddManualAccountAsync(A.Login with { ImapPort = port });
        await app.SyncNowAsync(a.Id);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a.Id).State);
        return (await app.ListUnifiedInboxAsync()).Single();
    }

    [TestMethod]
    [DataRow("Refuse")]
    [DataRow("Unavailable")]
    [DataRow("LoginExpired")]
    public async Task STORE_uses_the_server_status_code_and_does_not_publish_response_text(string name)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        server.Schedule.At(Op.Store, 1, Enum.Parse<Reply>(name));
        await using var app = await OpenAsync(f);
        var m = await SetupAsync(app, server.Port);
        await app.MarkReadAsync(m.AccountId, m.Id);
        var status = app.GetAccountStatus(m.AccountId);
        Assert.AreEqual(AccountSyncState.Error, status.State);
        Assert.IsFalse(status.ErrorMessage?.Contains("Request refused", StringComparison.OrdinalIgnoreCase) == true);
        Assert.AreEqual(name == "LoginExpired", status.RequiresSignIn);
        bool rejected = name == "Refuse";
        var id = ReadIntent(f, m, false, true, rejected);
        Assert.AreEqual(name == "Unavailable", Deadline(f) > 0);
        Assert.AreEqual(rejected ? new FlagSyncSummary(0, 1) : new FlagSyncSummary(1, 0),
            await app.GetFlagSyncSummaryAsync(m.AccountId));
        await app.MarkReadLocallyAsync(m.AccountId, m.Id);
        Assert.AreEqual(id, ReadIntent(f, m, false, true, rejected));
        await app.SyncNowAsync(m.AccountId);
        await CheckFlagsAsync(app, m, true, false, 0);
        Assert.AreEqual(1, server.Stores);
        Assert.AreEqual(2, server.Schedule.Trace.Count(x => x.Operation == Op.Store));
    }

    [TestMethod]
    public void Only_a_matching_STORE_tag_can_classify_a_negative_reply()
    {
        using var observer = new StoreResponse();
        byte[] request = "Z00000024 UID STORE 1 +FLAGS.SILENT (\\Seen)\r\n"u8.ToArray();
        byte[] response = System.Text.Encoding.ASCII.GetBytes("* NO [UNAVAILABLE] text\r\nZ00000023 NO [EXPIRED] text\r\n" +
            "Z00000024 no [unavailable] text\r\n");
        observer.LogClient(request, 0, request.Length);
        observer.LogServer(response, 0, response.Length);
        Assert.AreEqual(StoreResponse.Failure.Other, observer.Result);
        foreach (var cut in Enumerable.Range(0, response.Length + 1))
        {
            observer.Begin();
            for (int i = 0; i < request.Length; ++i) observer.LogClient(request, i, 1);
            observer.LogServer(response, 0, cut);
            observer.LogServer(response, cut, response.Length - cut);
            Assert.AreEqual(StoreResponse.Failure.Temporary, observer.Result);
            observer.End();
            Assert.AreEqual(StoreResponse.Failure.Other, observer.Result);
        }
        foreach (var scenario in new[] { "Z00000025 NO [EXPIRED] text", "Z00000024 NO text [EXPIRED]",
                     "Z000000240 NO [EXPIRED] text", "* NO [EXPIRED] text", "Z00000024 NO [EXPIREDLY] text" })
        {
            observer.Begin();
            observer.LogClient(request, 0, request.Length);
            var data = System.Text.Encoding.ASCII.GetBytes(scenario);
            observer.LogServer(data, 0, data.Length);
            Assert.AreEqual(StoreResponse.Failure.Other, observer.Result);
        }
    }

    [TestMethod]
    [DataRow("epoch")]
    [DataRow("permission")]
    [DataRow("sign-in")]
    [DataRow("transient")]
    public async Task A_failed_selection_does_not_retry_the_wrong_identity_or_permission(string failure)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        await using var app = await OpenAsync(f);
        var m = await SetupAsync(app, server.Port);
        if (failure == "epoch")
            server.Replace(Seed(1, 52));
        else
            server.Schedule.At(Op.Select, 1, failure switch
            {
                "permission" => Reply.Refuse, "sign-in" => Reply.LoginExpired, _ => Reply.Unavailable,
            });
        await app.MarkReadAsync(m.AccountId, m.Id);
        Assert.AreEqual(0, server.Stores);
        Assert.AreEqual(failure == "sign-in", app.GetAccountStatus(m.AccountId).RequiresSignIn);
        Assert.AreEqual(failure == "transient", Deadline(f) > 0);
        ReadIntent(f, m, false, true, failure is "permission" or "epoch");
        await app.SyncNowAsync(m.AccountId);
        await app.SyncNowAsync(m.AccountId);
        Assert.AreEqual(failure == "epoch" ? 0 : 1, server.Stores);
        if (failure != "epoch") await CheckFlagsAsync(app, m, true, false, 0);
        else
        {
            var latest = (await app.ListUnifiedInboxAsync()).Single();
            Assert.AreNotEqual(m.Id, latest.Id);
            Assert.IsFalse(latest.IsRead);
            Assert.IsEmpty(await app.GetPendingFlagIdsAsync(m.AccountId));
        }
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    public async Task Automatic_reads_do_not_activate_refused_flags_or_poll_the_store_queue()
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(2));
        var idle = server.Schedule.At(Op.Idle, 1, hold: true);
        server.Schedule.At(Op.Store, 1, Reply.Refuse);
        await using var app = await OpenAsync(f);
        var a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
        await app.SyncNowAsync(a);
        var messages = await app.ListUnifiedInboxAsync();
        var original = messages[0];
        var sentinel = messages[1];
        await app.MarkReadAsync(a, original.Id);
        var blocked = ReadIntent(f, original, false, true, rejected: true);
        var completions = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
        app.AccountWorkCompleted += (_, id) => completions.Writer.TryWrite(id);
        async Task Wait() => Assert.AreEqual(a, await completions.Reader.ReadAsync().AsTask().WaitAsync(Hang));
        app.StartForegroundSync(TimeSpan.FromHours(1));
        try
        {
            await Task.WhenAll(Wait(), idle.Arrived.WaitAsync(Hang));
            for (int i = 0; i < 8; ++i)
            {
                await app.MarkReadLocallyAsync(a, original.Id);
                await EditAsync(app, sentinel, false, i % 2 == 0);
                await Wait();
                Assert.AreEqual(i + 1, server.Stores);
                Assert.AreEqual(blocked, ReadIntent(f, original, false, true, rejected: true));
                Assert.AreEqual(new FlagSyncSummary(0, 1), await app.GetFlagSyncSummaryAsync(a));
            }
        }
        finally
        {
            try { await app.StopForegroundSyncAsync().WaitAsync(Hang); }
            finally { idle.Release(); }
        }
        Assert.IsFalse(completions.Reader.TryRead(out _));
        var attempts = server.Schedule.Trace.Count(h => h.Operation == Op.Store);
        Assert.AreEqual(9, attempts);
        Assert.AreEqual(2, server.Schedule.Trace.Count(h => h.Operation == Op.Search));
        Assert.IsFalse(server.Snapshot("INBOX").Messages.Single(m => m.Uid.ToString() == original.RemoteId).IsRead);
        await app.SyncNowAsync(a);
        Assert.AreEqual(9, server.Stores);
        Assert.AreEqual(new FlagSyncSummary(0, 0), await app.GetFlagSyncSummaryAsync(a));
        SyntheticEvidence.Write("flag-worker", new { attempts, iterations = 8, server.Stores, server.Bodies });
    }

    private static long Deadline(CoreAppFixture f)
    {
        using var db = Inspect(f.AppDataDirectory);
        return (long)Query(db, "SELECT RetryAfter FROM PendingFlags")!;
    }

    [TestMethod]
    [DataRow("refused")]
    [DataRow("offline")]
    [DataRow("cancel")]
    [DataRow("authentication")]
    [DataRow("missing")]
    [DataRow("timeout")]
    public async Task Only_transient_failures_delay_an_automatic_STORE(string failure)
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(A.Mailbox with { UidValidity = 51 });
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "flag", SyntheticMailbox.Sender,
            DateTimeOffset.UnixEpoch, false, "body"));
        MessageInfo m;
        bool rejected = failure == "refused";
        bool signIn = failure is "authentication" or "missing";
        await using (var app = await f.OpenAppAsync())
        {
            m = await SetupAsync(app, 993);
            using var stop = new CancellationTokenSource();
            var handle = (await app.ListAccountsAsync()).Single().CredentialHandle;
            switch (failure)
            {
                case "refused": f.Imap.StoreError = new FlagRejectedException(); break;
                case "offline": f.Imap.FailWith = new IOException("Synthetic timeout."); break;
                case "timeout": f.Imap.StoreError = new TaskCanceledException(); break;
                case "authentication": f.Imap.FailWith = new ImapAuthenticationException("Synthetic login failure."); break;
                case "missing": await f.SecureStorage.DeleteSecretAsync(handle); break;
                case "cancel":
                    f.Imap.SeenStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    f.Imap.ReleaseSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    break;
            }
            long start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var sending = app.MarkReadAsync(m.AccountId, m.Id, stop.Token);
            if (failure == "cancel")
            {
                await f.Imap.SeenStarted!.Task.WaitAsync(Hang);
                stop.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => sending.WaitAsync(Hang));
                f.Imap.ReleaseSeen!.SetResult();
            }
            else await sending;
            var status = app.GetAccountStatus(m.AccountId);
            Assert.AreEqual(failure == "cancel" ? AccountSyncState.Idle : AccountSyncState.Error, status.State);
            Assert.AreEqual(signIn, status.RequiresSignIn);
            Assert.AreEqual(rejected ? new FlagSyncSummary(0, 1) : new FlagSyncSummary(1, 0),
                await app.GetFlagSyncSummaryAsync(m.AccountId));
            var id = ReadIntent(f, m, false, true, rejected);
            long due = Deadline(f);
            if (failure is "offline" or "timeout")
                Assert.IsTrue(due >= start + 30 && due <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30);
            else
                Assert.AreEqual(0L, due, failure);
            await app.MarkReadLocallyAsync(m.AccountId, m.Id);
            Assert.AreEqual(id, ReadIntent(f, m, false, true, rejected));
            Assert.AreEqual(due, Deadline(f));
            if (failure == "missing") await f.SecureStorage.StoreSecretAsync(handle, A.Login.Password);
            SyntheticEvidence.Write("flag-policy", new { failure, signIn, rejected, due, start });
        }

        f.Imap.StoreError = f.Imap.FailWith = null;
        await using var recovered = await f.OpenAppAsync();
        await recovered.SyncNowAsync(m.AccountId);
        await recovered.SyncNowAsync(m.AccountId);
        await CheckFlagsAsync(recovered, m, true, false, 0);
        Assert.AreEqual("1", f.Imap.LastSetSeenRemoteId);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Retrying_one_rejected_kind_does_not_resend_the_other(bool retryStar)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        await using var app = await OpenAsync(f);
        var m = await SetupAsync(app, server.Port);
        server.RejectStore = true;
        await app.MarkReadAsync(m.AccountId, m.Id);
        await app.MarkFlaggedAsync(m.AccountId, m.Id, true);
        var untouched = ReadIntent(f, m, !retryStar, true, rejected: true);
        Assert.AreEqual(new FlagSyncSummary(0, 2), await app.GetFlagSyncSummaryAsync(m.AccountId));
        int previous = server.Stores;
        server.RejectStore = false;
        Task Retry(bool star) =>
            app.MarkInMailboxAsync(m.AccountId, m.MailboxId, m.Id, star, true, rejectedOnly: true);
        await Retry(retryStar);
        await Retry(retryStar);
        Assert.AreEqual(previous + 1, server.Stores);
        Assert.AreEqual(new FlagSyncSummary(0, 1), await app.GetFlagSyncSummaryAsync(m.AccountId));
        Assert.AreEqual(untouched, ReadIntent(f, m, !retryStar, true, rejected: true));
        var after = server.Snapshot("INBOX").Messages.Single();
        Assert.AreEqual(retryStar, after.IsFlagged);
        Assert.AreEqual(!retryStar, after.IsRead);
        Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(m.AccountId).State);
        await Retry(!retryStar);
        Assert.AreEqual(previous + 2, server.Stores);
        Assert.AreEqual(2, previous);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(m.AccountId).State);
        await CheckFlagsAsync(app, m, true, true, 0);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_paused_retry_cannot_resolve_an_edit_in_a_peer_window(bool denied)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        await using var app = await OpenAsync(f);
        var m = await SetupAsync(app, server.Port);
        var hold = server.Schedule.At(Op.Store, 2, denied ? Reply.Refuse : Reply.Normal, hold: true);
        server.RejectStore = true;
        await app.MarkReadAsync(m.AccountId, m.Id);
        var old = ReadIntent(f, m, false, true, rejected: true);
        server.RejectStore = false;
        var pending = app.MarkInMailboxAsync(m.AccountId, m.MailboxId, m.Id, false, true, rejectedOnly: true);
        Guid replacement;
        try
        {
            await hold.Arrived.WaitAsync(Hang);
            Assert.AreNotEqual(old, ReadIntent(f, m, false, true));
            await using var peer = await OpenAsync(f);
            await EditAsync(peer, m, false, false);
            replacement = ReadIntent(f, m, false, false);
            await peer.MarkInMailboxAsync(m.AccountId, m.MailboxId, m.Id, false, true, rejectedOnly: true);
            Assert.IsFalse(pending.IsCompleted);
        }
        finally { hold.Release(); }
        await pending.WaitAsync(Hang);
        Assert.AreEqual(replacement, ReadIntent(f, m, false, false));
        await CheckFlagsAsync(app, m, false, false, 1);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(m.AccountId).State);
        await app.SyncNowAsync(m.AccountId);
        await app.SyncNowAsync(m.AccountId);
        await CheckFlagsAsync(app, m, false, false, 0);
        Assert.AreEqual(3, server.Schedule.Trace.Count(t => t.Operation == Op.Store));
    }
}
