using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Desktop.Tests;

[TestClass]
public sealed class BatchScopeTests
{
    private const string Login = "batch@example.invalid";
    private const string Query = "subject:Needle is:unread";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static SeededImapMessage Item(uint uid, uint? root = null, bool hit = true) =>
        new(uid, (hit ? "Needle " : "Neighbor ") + uid, Login, DateTimeOffset.UnixEpoch.AddMinutes(uid),
            false, $"Message {uid}")
        {
            InternetMessageId = $"<id-{uid}@example.invalid>",
            ReferencesHeader = root == null ? null : $"<id-{root}@example.invalid>",
        };

    internal static LoopbackImapServer Start(int count = 100, string login = Login)
    {
        var roots = Enumerable.Range(1, count).Select(i => Item((uint)i));
        var replies = Enumerable.Range(1, count).Select(i => Item((uint)(i + 100), (uint)i, false));
        return LoopbackImapServer.Start([new("INBOX", ["Inbox"], roots.Concat(replies).ToArray()) { UidValidity = 11 },
            new("Archive", ["Archive"], []) { UidValidity = 22 },
            new("Other", [], [Item(1)]) { UidValidity = 33 }], login, "synthetic");
    }

    internal static Task<MailtideApp> OpenAsync(DesktopAppFixture f) =>
        MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth, new MailKitImapClientFactory(), f.Smtp);

    internal static async Task<Guid> AddAsync(MailtideApp app, LoopbackImapServer server, string login = Login)
    {
        var a = (await app.AddManualAccountAsync(new("Work", login, "127.0.0.1", server.Port,
            "127.0.0.1", 465, "synthetic"))).Id;
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(a));
        return a;
    }

    private static async Task<BrowseShell> SelectAsync(MailtideApp app, Guid a, int count = 100)
    {
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(b => b.Role == MailboxRole.Inbox).Id);
        await shell.SearchAsync(Query);
        Assert.HasCount(count, shell.Threads);
        Assert.IsTrue(shell.Threads.All(t => t.Messages.Count == 2 && t.Latest.Subject.StartsWith("Neighbor ")));
        Assert.IsTrue(shell.BeginBatch());
        shell.SelectBatchThreads(shell.Threads.Select(t => t.Latest.Id));
        Assert.AreEqual(count, shell.BatchThreadCount);
        Assert.AreEqual(count, shell.BatchMessageCount);
        return shell;
    }

    private static void Change(LoopbackImapServer server, uint remove)
    {
        var previous = server.Snapshot("INBOX");
        var remaining = previous.Messages.Where(m => m.Uid != remove).ToArray();
        Assert.AreEqual(previous.Messages.Count - 1, remaining.Length);
        server.Replace(previous with { Messages = [.. remaining, Item(201, 3), Item(202)], UidNext = 203 });
    }

    // Keep the timed, real protocol exchange separate from unrelated load
    // tests. Its two concurrent windows and STORE/MOVE barriers are intentional.
    [TestMethod, DoNotParallelize]
    [DataRow("star")]
    [DataRow("archive")]
    public async Task One_hundred_filtered_conversations_recheck_scope_before_each_mutation(string operation)
    {
        using var f = new DesktopAppFixture();
        await using var server = Start();
        const string otherLogin = "other@example.invalid";
        await using var other = Start(2, otherLogin);
        await using var app = await OpenAsync(f);
        var account = await AddAsync(app, server);
        var b = await AddAsync(app, other, otherLogin);
        await using var peer = await OpenAsync(f);
        var shell = await SelectAsync(app, account);
        var box = shell.SelectedMailboxId!.Value;
        var before = (await app.ListMessagesAsync(account, box)).ToDictionary(m => uint.Parse(m.RemoteId), m => m.Id);
        Change(server, 90);
        await app.SyncNowAsync(account);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.AreEqual(99, shell.BatchMessageCount);
        Assert.AreEqual(99, shell.BatchThreadCount);
        Assert.HasCount(100, shell.Threads);
        await peer.MarkReadAsync(account, before[21]);
        bool archive = operation == "archive";
        var stop = server.Schedule.At(archive ? Op.Move : Op.Store, 1, hold: true);
        var command = shell.ApplyBatchAsync(archive ? BatchAction.Archive : BatchAction.Star);
        try
        {
            await stop.Arrived.WaitAsync(Limit);
            await peer.MarkReadLocallyAsync(account, before[44]);
        }
        finally { stop.Release(); }
        await command.WaitAsync(Limit);
        var expected = Enumerable.Range(1, 100).Except([21, 44, 90]).ToArray();
        int[] modified = archive
            ? server.Snapshot("Archive").Messages.Select(m => int.Parse(m.Subject.Split(' ')[1])).Order().ToArray()
            : server.Snapshot("INBOX").Messages.Where(m => m.IsFlagged).Select(m => (int)m.Uid).Order().ToArray();
        CollectionAssert.AreEqual(expected, modified);
        Assert.AreEqual(new BatchResult(97, 0, 0, 0, 0) { Skipped = 2 }, shell.LastBatchResult);
        Assert.AreEqual(0, shell.BatchRetryCount);
        Assert.AreEqual(0, shell.BatchMessageCount);
        Assert.IsFalse(server.Snapshot("Other").Messages.Single().IsFlagged);
        Assert.AreEqual(0, other.Moves + other.Stores);
        Assert.HasCount(4, (await app.ListUnifiedInboxAsync()).Where(m => m.AccountId == b && !m.IsFlagged).ToArray());
        await shell.ShowUnifiedInboxAsync();
        Assert.IsFalse(shell.BatchActive);
        Assert.IsFalse(shell.BeginBatch());
        await shell.RetryBatchAsync();
        Assert.AreEqual(97, archive ? server.Moves : server.Snapshot("INBOX").Messages.Count(m => m.IsFlagged));
        new JourneyEvidence("batch-live-" + operation).Write("result", new { operation, modified, server.Moves });
    }

    [TestMethod]
    public async Task Retry_surviving_partial_hits_after_refusal_lost_reply_cancellation_and_refresh()
    {
        using var f = new DesktopAppFixture();
        await using var server = Start();
        await using var app = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var shell = await SelectAsync(app, a);
        server.Schedule.At(Op.Move, 2, Reply.Refuse);
        server.Schedule.At(Op.Move, 4, Reply.LoseReply);
        var stop = server.Schedule.At(Op.Select, 8, hold: true);
        var command = shell.ApplyBatchAsync(BatchAction.Archive);
        try
        {
            await stop.Arrived.WaitAsync(Limit);
            shell.CancelBatch();
            await command.WaitAsync(Limit);
        }
        finally { stop.Release(); }
        var initial = shell.LastBatchResult;
        Assert.AreEqual(new BatchResult(5, 1, 0, 93, 1), initial);
        Assert.AreEqual(94, shell.BatchRetryCount);
        Assert.AreEqual(6, server.Moves);
        var removed = server.Snapshot("INBOX").Messages.First(m => m.Uid <= 100 && m.Uid != 3).Uid;
        Change(server, removed);
        await app.SyncNowAsync(a);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.AreEqual(93, shell.BatchRetryCount);
        await shell.RetryBatchAsync();
        var final = shell.LastBatchResult;
        Assert.AreEqual(new BatchResult(93, 0, 0, 0, 0), final);
        Assert.AreEqual(0, shell.BatchRetryCount);
        Assert.AreEqual(99, server.Moves);
        var transferred = server.Snapshot("Archive").Messages.Select(m => m.Subject).Order().ToArray();
        var expected = Enumerable.Range(1, 100).Where(i => i != removed).Select(i => $"Needle {i}").Order().ToArray();
        CollectionAssert.AreEqual(expected, transferred);
        var remaining = server.Snapshot("INBOX").Messages.Select(m => (int)m.Uid).Order().ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(101, 102).ToArray(), remaining);
        await app.SyncNowAsync(a);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.HasCount(2, shell.Threads);
        Assert.AreEqual(0, shell.BatchMessageCount);
        await shell.RetryBatchAsync();
        Assert.AreEqual(99, server.Moves);
        new JourneyEvidence("batch-archive-recovery").Write("result", new { initial, final, transferred, removed, remaining });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Retrying_a_rejected_edit_does_not_adopt_a_newer_equal_generation(bool refresh)
    {
        using var f = new DesktopAppFixture();
        await using var server = Start(1);
        await using var app = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var shell = await SelectAsync(app, a, 1);
        var id = shell.Threads.Single().Messages.Single(m => m.RemoteId == "1").Id;
        server.RejectStore = true;
        await shell.ApplyBatchAsync(BatchAction.Read);
        Assert.AreEqual(new BatchResult(0, 1, 0, 0, 0), shell.LastBatchResult);
        Assert.AreEqual(1, shell.BatchRetryCount);
        Assert.AreEqual(0, shell.BatchMessageCount);
        await using var peer = await OpenAsync(f);
        server.RejectStore = false;
        await peer.MarkUnreadAsync(a, id);
        server.RejectStore = true;
        await peer.MarkReadAsync(a, id);
        Assert.AreEqual(3, server.Stores);
        Assert.IsTrue((await peer.GetFailedFlagIdsAsync(a)).Contains(id));
        server.RejectStore = false;
        if (refresh) await shell.RefreshAfterAccountWorkAsync();
        await shell.RetryBatchAsync();
        Assert.AreEqual(3, server.Stores, "Retry belongs to the original edit only.");
        Assert.AreEqual(0, shell.BatchRetryCount);
        Assert.IsTrue((await peer.GetFailedFlagIdsAsync(a)).Contains(id));
        await peer.MarkReadAsync(a, id);
        Assert.AreEqual(4, server.Stores);
        Assert.IsEmpty(await peer.GetFailedFlagIdsAsync(a));
    }

    [TestMethod]
    public async Task An_archive_retry_does_not_adopt_a_replacement_target_after_refresh()
    {
        using var f = new DesktopAppFixture();
        await using var server = Start(1);
        await using var app = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var shell = await SelectAsync(app, a, 1);
        server.Schedule.At(Op.Move, 1, Reply.Refuse);
        await shell.ApplyBatchAsync(BatchAction.Archive);
        Assert.AreEqual(1, shell.BatchRetryCount);
        server.Replace(server.Snapshot("Archive") with { UidValidity = 75 });
        await app.SyncNowAsync(a);
        await shell.RefreshAfterAccountWorkAsync();
        await shell.RetryBatchAsync();
        Assert.AreEqual(0, server.Moves);
        Assert.AreEqual(0, shell.BatchRetryCount);
        Assert.AreEqual(0, shell.BatchMessageCount);
        shell.SelectBatchThreads(shell.Threads.Select(t => t.Latest.Id));
        await shell.ApplyBatchAsync(BatchAction.Archive);
        Assert.AreEqual(1, server.Moves);
        Assert.IsEmpty(shell.Threads);
    }

    [TestMethod]
    [DoNotParallelize]
    public Task Filtered_select_all_shows_the_actual_scope_and_hidden_rejection_before_retry() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var server = Start();
            await using var app = await OpenAsync(f);
            var a = await AddAsync(app, server);
            using var ui = new JourneyWindow(app);
            var evidence = new JourneyEvidence("batch-summary");
            await ui.OpenAsync(a);
            var box = ui.Get<TextBox>("MessageSearchBox");
            box.Focus();
            box.Text = Query;
            await ui.WaitAsync(() => ui.Browse.SearchQuery == Query && ui.Browse.CanBeginBatch, "filter");
            ui.Rows.Focus();
            ui.Window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            await ui.WaitAsync(() => ui.Browse.BatchThreadCount == 100, "select all");
            var summary = ui.Get<TextBlock>("BatchCountText");
            var initial = summary.Text!;
            Assert.IsTrue(summary.IsEffectivelyVisible);
            StringAssert.Contains(initial, "100 conversations");
            StringAssert.Contains(initial, "100 messages");
            StringAssert.Contains(initial, "Matching messages only");
            evidence.Frame(ui, "scope");
            Change(server, 90);
            await app.SyncNowAsync(a);
            await ui.View.RefreshAfterAccountWorkAsync();
            await ui.WaitAsync(() => ui.Browse.BatchMessageCount == 99, "intersection");
            StringAssert.Contains(summary.Text!, "99 messages");
            server.RejectStore = true;
            ui.Press("BatchRead");
            var retry = ui.Get<Button>("BatchRetry");
            await ui.WaitAsync(() => retry.IsEffectivelyVisible && !ui.Browse.BatchRunning, "rejected");
            var status = ui.Get<TextBlock>("BatchStatus");
            var failed = status.Text!;
            var caption = retry.Content!.ToString()!;
            StringAssert.Contains(failed, "1 failed");
            StringAssert.Contains(failed, "98 pending");
            StringAssert.Contains(summary.Text!, "1 hidden");
            StringAssert.Contains(caption, "Retry Read (1)");
            Assert.AreEqual(1, server.Stores);
            evidence.Frame(ui, "failed");
            server.RejectStore = false;
            ui.Press("BatchRetry");
            await ui.WaitAsync(() => !retry.IsVisible && !ui.Browse.BatchRunning && server.Stores == 2, "retry once");
            StringAssert.Contains(status.Text!, "1 succeeded");
            Assert.AreEqual(0, ui.Browse.BatchRetryCount);
            await app.SyncNowAsync(a);
            await ui.View.RefreshAfterAccountWorkAsync();
            var received = server.Snapshot("INBOX").Messages.Where(m => m.IsRead).Select(m => m.Uid).ToArray();
            CollectionAssert.AreEqual(Enumerable.Range(1, 100).Where(i => i != 90).Select(i => (uint)i).ToArray(), received);
            Assert.AreEqual(100, server.Stores);
            Assert.AreEqual(0, ui.Browse.BatchMessageCount);
            Assert.HasCount(2, ui.Browse.Threads);
            evidence.Frame(ui, "synced");
            evidence.Write("summary", new { initial, failed, caption, server.Stores, received });
        });
}
