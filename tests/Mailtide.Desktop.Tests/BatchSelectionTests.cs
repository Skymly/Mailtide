using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class BatchSelectionTests
{
    [TestMethod]
    public async Task Archive_offline_does_not_reconnect_for_each_row_or_move_anything_before_manual_retry()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var shell = await StartAsync(fixture, app);
        Assert.IsTrue(shell.BeginBatch());
        SelectAll(shell);
        var moved = new HashSet<string>();
        fixture.Imap.MoveHook = (id, _) =>
        {
            Assert.IsTrue(moved.Add(id));
            return Task.FromResult<string?>(id);
        };
        var before = fixture.Imap.ConnectAttempts;
        fixture.Imap.FailWith = new IOException("Network down");
        await shell.ApplyBatchAsync(BatchAction.Archive);
        Assert.AreEqual(new BatchResult(0, 101, 0, 0, 0), shell.LastBatchResult);
        Assert.AreEqual(101, shell.BatchRetryCount);
        Assert.HasCount(101, await app.ListUnifiedInboxAsync());
        Assert.IsEmpty(moved);
        Assert.IsTrue(fixture.Imap.ConnectAttempts - before <= 1);
        fixture.Imap.FailWith = null;
        await shell.SyncAccountAsync(shell.SelectedAccountId!.Value);
        Assert.IsEmpty(moved);
        await shell.RetryBatchAsync();
        Assert.AreEqual(new BatchResult(101, 0, 0, 0, 0), shell.LastBatchResult);
        Assert.HasCount(101, moved);
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
    }

    [TestMethod]
    public async Task Clear_after_mark_unread_keeps_explicit_unread_on_presearch_thread()
    {
        using var fixture = new DesktopAppFixture();
        Guid messageId;
        await using (var app = await fixture.OpenAppAsync())
        {
            var shell = await StartAsync(fixture, app);
            messageId = shell.Threads.Single(t => t.Latest.RemoteId == "101").Latest.Id;
            await shell.OpenListedThreadAsync(messageId);
            await shell.SearchAsync("subject:Reply");
            Assert.IsTrue(shell.BeginBatch());
            SelectAll(shell);
            Assert.AreEqual(1, shell.BatchMessageCount);
            await shell.ApplyBatchAsync(BatchAction.Unread);
            Assert.IsFalse((await app.ListUnifiedInboxAsync()).Single(m => m.Id == messageId).IsRead);
            await shell.SearchAsync("");
            Assert.AreEqual(messageId, shell.SelectedMessageId);
            Assert.AreEqual("Body 101", shell.BodyText);
            Assert.IsFalse((await app.ListUnifiedInboxAsync()).Single(m => m.Id == messageId).IsRead);
            Assert.IsFalse(shell.Conversation.Single(c => c.IsSelected).Message.IsRead);
        }

        await using var reopened = await fixture.OpenAppAsync();
        var restored = new BrowseShell(reopened);
        await restored.LoadAccountsAsync();
        await restored.RestoreBrowseAsync();
        Assert.AreEqual(messageId, restored.SelectedMessageId);
        Assert.IsFalse((await reopened.ListUnifiedInboxAsync()).Single(m => m.Id == messageId).IsRead);
    }

    [TestMethod]
    public async Task Reselect_while_loading_should_not_expand_from_search_hit_to_whole_thread()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var shell = await StartAsync(fixture, app);
        await shell.SearchAsync("subject:Reply");
        // Hold the same gate as a database writer, without relying on wall-clock delays.
        var gate = (SemaphoreSlim)typeof(MailtideApp).GetField("_dbGate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(app)!;
        await gate.WaitAsync();
        var pending = shell.SelectMailboxAsync(shell.SelectedMailboxId!.Value);
        try
        {
            Assert.IsFalse(pending.IsCompleted);
            Assert.IsFalse(shell.BeginBatch());
            SelectAll(shell);
            Assert.AreEqual(0, shell.BatchMessageCount);
        }
        finally
        {
            gate.Release();
            await pending;
        }
        Assert.IsTrue(shell.BeginBatch());
        SelectAll(shell);
        Assert.AreEqual(101, shell.BatchMessageCount);
    }

    [TestMethod]
    public async Task Rejected_read_removed_by_the_unread_filter_can_be_retried_without_undoing_newer_edits()
    {
        using var fixture = new DesktopAppFixture();
        const string address = "batch@example.invalid";
        var secret = Guid.NewGuid().ToString("N");
        var inbox = new SeededMailbox("INBOX", ["Inbox"], [
            new(1, "Read", address, DateTimeOffset.UnixEpoch, false, "cached")]) { UidValidity = 75 };
        await using var server = LoopbackImapServer.Start([inbox], address, secret);
        await using var app = await MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage,
            fixture.OAuth, new MailKitImapClientFactory(), fixture.Smtp);
        var account = await app.AddManualAccountAsync(
            new("Batch", address, "127.0.0.1", server.Port, "127.0.0.1", 465, secret));
        await app.SyncNowAsync(account.Id);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(account.Id);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(m => m.Role == MailboxRole.Inbox).Id);
        await shell.SearchAsync("is:unread");
        var id = shell.Threads.Single().Latest.Id;
        Assert.IsTrue(shell.BeginBatch());
        SelectAll(shell);
        server.RejectStore = true;
        await shell.ApplyBatchAsync(BatchAction.Read);
        Assert.AreEqual(new BatchResult(0, 1, 0, 0, 0), shell.LastBatchResult);
        Assert.IsEmpty(shell.Threads);
        Assert.AreEqual(0, shell.BatchMessageCount);
        Assert.AreEqual(BatchAction.Read, shell.RetryAction);
        Assert.IsFalse(server.Snapshot("INBOX").Messages.Single().IsRead);
        server.RejectStore = false;
        await shell.RetryBatchAsync();
        Assert.AreEqual(new BatchResult(1, 0, 0, 0, 0), shell.LastBatchResult);
        Assert.IsNull(shell.RetryAction);
        Assert.IsTrue(server.Snapshot("INBOX").Messages.Single().IsRead);

        await app.MarkUnreadAsync(account.Id, id);
        await shell.RefreshAfterAccountWorkAsync();
        SelectAll(shell);
        server.RejectStore = true;
        await shell.ApplyBatchAsync(BatchAction.Read);
        Assert.AreEqual(BatchAction.Read, shell.RetryAction);
        server.RejectStore = false;
        await app.MarkUnreadAsync(account.Id, id);
        var requests = server.Stores;
        await shell.RetryBatchAsync();
        Assert.AreEqual(requests, server.Stores);
        Assert.IsFalse(server.Snapshot("INBOX").Messages.Single().IsRead);
        Assert.IsNull(shell.RetryAction);
        Assert.AreEqual(id, shell.Threads.Single().Latest.Id);
    }

    [TestMethod]
    public async Task Reading_and_batching_are_independent_and_selected_cards_follow_local_flags()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var shell = await StartAsync(fixture, app);
        var open = shell.Threads.Single(t => t.Messages.Count == 2);
        var other = shell.Threads.Single(t => t.Latest.RemoteId == "3");
        await shell.OpenListedThreadAsync(open.Latest.Id);
        Assert.IsTrue(shell.BeginBatch());
        shell.SelectBatchThreads([other.Latest.Id]);
        Assert.AreEqual(open.Latest.Id, shell.SelectedMessageId);
        Assert.AreEqual("Body 101", shell.BodyText);
        Assert.IsFalse(shell.Threads.Single(t => t.Latest.Id == other.Latest.Id).Latest.IsRead);
        await shell.ApplyBatchAsync(BatchAction.Star);
        Assert.IsTrue(shell.Conversation.All(c => !c.Message.IsFlagged));
        shell.SelectBatchThreads([open.Latest.Id]);
        await shell.ApplyBatchAsync(BatchAction.Unread);
        Assert.HasCount(2, shell.Conversation);
        Assert.IsTrue(shell.Conversation.All(c => !c.Message.IsRead));
        Assert.AreEqual(open.Latest.Id, shell.SelectedMessageId);
        Assert.AreEqual("Body 101", shell.BodyText);
    }

    [TestMethod]
    public async Task Batch_cancel_during_STORE_reports_the_committed_local_change_as_pending()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var shell = await StartAsync(fixture, app);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Imap.SeenHook = (_, ct) =>
        {
            reached.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        Assert.IsTrue(shell.BeginBatch());
        SelectAll(shell);
        var command = shell.ApplyBatchAsync(BatchAction.Read);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        shell.CancelBatch();
        await command;
        Assert.AreEqual(1, (await app.GetFlagSyncSummaryAsync(shell.SelectedAccountId!.Value)).Pending);
        Assert.AreEqual(1, (await app.ListUnifiedInboxAsync()).Count(m => m.IsRead));
        Assert.AreEqual(new BatchResult(0, 0, 1, 100, 0), shell.LastBatchResult);
        Assert.AreEqual(100, shell.BatchMessageCount);
    }

    [TestMethod]
    public async Task Batch_100_conversations_flag_actions_filter_scope_refresh_and_reopen()
    {
        using var fixture = new DesktopAppFixture();
        Guid accountId;
        await using (var app = await fixture.OpenAppAsync())
        {
            var shell = await StartAsync(fixture, app);
            accountId = shell.SelectedAccountId!.Value;
            Assert.IsTrue(shell.BeginBatch());
            SelectAll(shell);
            Assert.AreEqual(100, shell.BatchThreadCount);
            Assert.AreEqual(101, shell.BatchMessageCount);
            Assert.AreEqual(101, (await app.ListUnifiedInboxAsync()).Count(m => !m.IsRead));
            Assert.IsNull(shell.SelectedMessageId);
            foreach (var action in new[] { BatchAction.Read, BatchAction.Unread, BatchAction.Star, BatchAction.Unstar })
            {
                SelectAll(shell);
                await shell.ApplyBatchAsync(action);
                Assert.AreEqual(new BatchResult(101, 0, 0, 0, 0), shell.LastBatchResult);
                Assert.AreEqual(0, shell.BatchMessageCount);
                var rows = await app.ListUnifiedInboxAsync();
                Assert.AreEqual(101, rows.Count);
                Assert.IsTrue(rows.All(m => m.IsRead == (action == BatchAction.Read)));
                Assert.IsTrue(rows.All(m => m.IsFlagged == (action == BatchAction.Star)));
            }

            SelectAll(shell);
            await shell.SearchAsync("subject:Reply");
            Assert.IsFalse(shell.BatchActive);
            Assert.IsTrue(shell.BeginBatch());
            SelectAll(shell);
            Assert.AreEqual(1, shell.BatchThreadCount);
            Assert.AreEqual(1, shell.BatchMessageCount);
            await shell.ApplyBatchAsync(BatchAction.Star);
            Assert.AreEqual("101", (await app.SearchUnifiedInboxAsync("is:starred")).Single().RemoteId);
            await shell.SearchAsync("");
            Assert.IsTrue(shell.BeginBatch());
            SelectAll(shell);
            // One removed thread, one newly arrived reply must not expand the frozen target set.
            fixture.Imap.SeedMessages("INBOX", Messages().Where(m => m.RemoteId != "10")
                .Append(Message(102, "Another reply", 1)).ToArray());
            await app.SyncNowAsync(accountId);
            await shell.RefreshAfterAccountWorkAsync();
            Assert.AreEqual(99, shell.BatchThreadCount);
            Assert.AreEqual(100, shell.BatchMessageCount);
            await shell.ApplyBatchAsync(BatchAction.Read);
            Assert.AreEqual("102", (await app.SearchUnifiedInboxAsync("is:unread")).Single().RemoteId);
            await shell.ShowUnifiedInboxAsync();
            Assert.IsFalse(shell.BatchActive);
            Assert.IsFalse(shell.BeginBatch());
        }

        await using var reopened = await fixture.OpenAppAsync();
        var restored = new BrowseShell(reopened);
        await restored.LoadAccountsAsync();
        await restored.SelectAccountAsync(accountId);
        await restored.SelectMailboxAsync(restored.Mailboxes.Single(m => m.Role == MailboxRole.Inbox).Id);
        Assert.IsFalse(restored.BatchActive);
        Assert.AreEqual("102", (await reopened.SearchUnifiedInboxAsync("is:unread")).Single().RemoteId);
    }

    [TestMethod]
    public async Task Batch_archive_retries_only_failed_messages_even_when_threads_partially_succeed()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var shell = await StartAsync(fixture, app);
        var moved = new List<string>();
        var fail = true;
        fixture.Imap.MoveHook = (id, _) =>
        {
            if (fail && id is "1" or "44") throw new ImapProtocolException();
            if (id == "77") throw new MoveUnconfirmedException(new IOException());
            moved.Add(id);
            return Task.FromResult<string?>(id);
        };
        Assert.IsTrue(shell.BeginBatch());
        SelectAll(shell);
        await shell.ApplyBatchAsync(BatchAction.Archive);
        Assert.AreEqual(new BatchResult(98, 2, 0, 0, 1), shell.LastBatchResult);
        Assert.AreEqual(2, shell.BatchMessageCount);
        Assert.AreEqual(BatchAction.Archive, shell.RetryAction);
        fail = false;
        await shell.RetryBatchAsync();
        Assert.AreEqual(new BatchResult(2, 0, 0, 0, 0), shell.LastBatchResult);
        Assert.AreEqual(100, moved.Count);
        Assert.AreEqual(100, moved.Distinct().Count());
        Assert.AreEqual("77", (await app.ListUnifiedInboxAsync()).Single().RemoteId);
        Assert.IsNull(shell.RetryAction);
    }

    [TestMethod]
    public async Task Batch_cancellation_after_remote_success_does_not_replay_a_move()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var shell = await StartAsync(fixture, app);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moved = new List<string>();
        fixture.Imap.MoveHook = async (id, _) =>
        {
            moved.Add(id);
            if (moved.Count == 10)
            {
                reached.TrySetResult();
                await resume.Task;
            }
            return id;
        };
        Assert.IsTrue(shell.BeginBatch());
        SelectAll(shell);
        var command = shell.ApplyBatchAsync(BatchAction.Archive);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            await shell.ApplyBatchAsync(BatchAction.Archive);
            shell.CancelBatch();
        }
        finally
        {
            resume.TrySetResult();
        }
        await command;
        Assert.AreEqual(new BatchResult(10, 0, 0, 91, 0), shell.LastBatchResult);
        await shell.RetryBatchAsync();
        Assert.AreEqual(101, moved.Count);
        Assert.AreEqual(101, moved.Distinct().Count());
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
    }

    [TestMethod]
    public async Task Batch_disabled_archive_and_offline_read_survive_account_switch()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var shell = await StartAsync(fixture, app, archive: false);
        Assert.IsTrue(shell.BeginBatch());
        SelectAll(shell);
        Assert.Contains("no Archive", shell.ArchiveUnavailableReason!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => shell.ApplyBatchAsync(BatchAction.Archive));
        fixture.Imap.FailWith = new IOException("Offline");
        await shell.ApplyBatchAsync(BatchAction.Read);
        Assert.AreEqual(new BatchResult(0, 0, 101, 0, 0), shell.LastBatchResult);
        Assert.IsEmpty(await app.SearchUnifiedInboxAsync("is:unread"));
        await shell.SelectAccountAsync(shell.Accounts.Single().Id);
        Assert.IsFalse(shell.BatchActive);
    }

    [TestMethod]
    public Task Batch_at_tablet_width_supports_pointer_range_keyboard_retry_and_return_to_reading() =>
        ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var shell = await StartAsync(fixture, app);
            var view = new MailShellView(shell, new ComposeOutboxShell(app));
            var window = ShellHost.Show(view, scale: 1.5);
            try
            {
                await view.InitializeBrowseAsync();
                var rows = view.FindControl<ListBox>("ThreadsList")!;
                var button = view.FindControl<Button>("BatchModeButton")!;
                var moved = new List<string>();
                fixture.Imap.MoveHook = (id, _) =>
                {
                    moved.Add(id);
                    if (moved.Count == 1) throw new ImapProtocolException();
                    return Task.FromResult<string?>(id);
                };
                using var before = window.CaptureRenderedFrame();
                Assert.IsNotNull(before);
                Assert.AreEqual(1.5, window.RenderScaling);
                Assert.AreEqual(new PixelSize(1920, 1200), before.PixelSize);
                Assert.IsTrue(button.IsEffectivelyVisible);
                Touch(button);
                Assert.IsTrue(shell.BatchActive);
                var firstRows = rows.Items.OfType<ThreadRow>().Where(r => r.Thread is not null).Take(4).ToArray();
                Touch(rows.ContainerFromItem(firstRows[0])!);
                Touch(rows.ContainerFromItem(firstRows[1])!);
                Assert.AreEqual(2, shell.BatchThreadCount);
                Assert.AreEqual(3, shell.BatchMessageCount);
                Assert.IsNull(shell.SelectedMessageId);
                Capture("selected");
                Click(view.FindControl<Button>("BatchArchive")!);
                await ShellHost.UntilAsync(() => view.FindControl<Button>("BatchRetry")!.IsEffectivelyVisible);
                Assert.AreEqual(1, shell.BatchMessageCount);
                Capture("retry");
                Click(view.FindControl<Button>("BatchRetry")!);
                await ShellHost.UntilAsync(() => !shell.BatchRunning && shell.BatchMessageCount == 0);
                Assert.AreEqual(4, moved.Count);
                Assert.AreEqual(moved[0], moved[^1]);
                Assert.IsTrue(rows.IsKeyboardFocusWithin);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Assert.IsFalse(shell.BatchActive);
                using var after = window.CaptureRenderedFrame();
                Assert.IsNotNull(after);
                var visible = rows.Items.OfType<ThreadRow>().Where(r => r.Thread is not null).Take(4).ToArray();
                Click(rows.ContainerFromItem(visible[0])!, RawInputModifiers.Control);
                Click(rows.ContainerFromItem(visible[2])!, RawInputModifiers.Shift);
                Assert.AreEqual(3, shell.BatchThreadCount);
                Assert.IsNull(shell.SelectedMessageId);
                Assert.AreEqual(98, (await app.ListUnifiedInboxAsync()).Count(m => !m.IsRead));
                window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
                Assert.AreEqual(98, shell.BatchThreadCount);
                Touch(button);
                Assert.IsFalse(shell.BatchActive);
                Click(rows.ContainerFromItem(visible[0])!);
                await ShellHost.UntilAsync(() => shell.Conversation.Count > 0);
                Assert.AreEqual(visible[0].Id, shell.SelectedMessageId);
                Assert.IsFalse(shell.BatchActive);
                Capture("reading");

                void Capture(string name)
                {
                    if (Environment.GetEnvironmentVariable("MAILTIDE_BATCH_FRAMES") is not { Length: > 0 } path) return;
                    using var frame = window.CaptureRenderedFrame();
                    Assert.IsNotNull(frame);
                    frame.Save(Path.Combine(path, name + ".png"), PngBitmapEncoderOptions.Default);
                }

                void Click(Control control, RawInputModifiers modifiers = RawInputModifiers.None)
                {
                    window.UpdateLayout();
                    var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
                    Assert.IsNotNull(point);
                    window.MouseMove(point.Value);
                    window.MouseDown(point.Value, MouseButton.Left, modifiers);
                    window.MouseUp(point.Value, MouseButton.Left, modifiers);
                }

                // Headless provides mouse helpers only. Route a touch press and release
                // through the actual controls, including any pointer capture on press.
                void Touch(Control control)
                {
                    window.UpdateLayout();
                    var position = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
                    Assert.IsNotNull(position);
                    using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, true);
                    var now = (ulong)Environment.TickCount64;
                    control.RaiseEvent(new PointerPressedEventArgs(control, pointer, window, position.Value, now,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                        KeyModifiers.None, 1));
                    var target = pointer.Captured ?? control;
                    target.RaiseEvent(new PointerReleasedEventArgs(target, pointer, window, position.Value, now + 50,
                        new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                        KeyModifiers.None, MouseButton.Left));
                }
            }
            finally
            {
                window.Close();
            }
        });

    private static void SelectAll(BrowseShell shell) =>
        shell.SelectBatchThreads(shell.Threads.Select(t => t.Latest.Id));

    private static async Task<BrowseShell> StartAsync(DesktopAppFixture fixture, MailtideApp app, bool archive = true)
    {
        var inbox = new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox);
        fixture.Imap.SeedMailboxes(archive
            ? [inbox, new RemoteMailbox("Archive", "Archive", MailboxRole.Archive)]
            : [inbox]);
        fixture.Imap.SeedMessages("INBOX", Messages());
        var account = await app.AddManualAccountAsync(
            new("A", "a@example.org", "imap.example.org", 993, "smtp.example.org", 587, "stub"));
        await app.SyncNowAsync(account.Id);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(account.Id);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(m => m.Role == MailboxRole.Inbox).Id);
        return shell;
    }

    private static RemoteMessage[] Messages() =>
        Enumerable.Range(1, 100).Select(i => Message(i, new string('T', 240) + i))
            .Append(Message(101, "Reply", 1)).ToArray();

    private static RemoteMessage Message(int uid, string subject, int? root = null) =>
        new(uid.ToString(), subject, "sender@example.org", DateTimeOffset.UnixEpoch.AddMinutes(uid), false, $"Body {uid}")
        {
            InternetMessageId = $"<{uid}@example.org>",
            References = root is null ? [] : [$"<{root}@example.org>"],
        };
}
