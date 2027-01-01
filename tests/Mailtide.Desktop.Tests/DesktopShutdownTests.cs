using System.Reflection;
using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.UI;
using Microsoft.Data.Sqlite;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class DesktopShutdownTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    // Bind the real closing handler without initializing OS services or starting another lifetime.
    private static Action BindClosing(MailtideApp app, MailShellView view, Window window)
    {
        var owner = new App();
        typeof(App).GetField("_core", PrivateInstance)!.SetValue(owner, app);
        typeof(App).GetField("_shell", PrivateInstance)!.SetValue(owner, view);
        window.Closing += typeof(App).GetMethod("OnMainWindowClosing", PrivateInstance)!
            .CreateDelegate<EventHandler<WindowClosingEventArgs>>(owner);
        return typeof(App).GetMethod("DisposeCore", PrivateInstance)!.CreateDelegate<Action>(owner);
    }

    private static SemaphoreSlim DatabaseGate(MailtideApp app) =>
        (SemaphoreSlim)typeof(MailtideApp).GetField("_dbGate", PrivateInstance)!.GetValue(app)!;

    [TestMethod]
    [DataRow("add")]
    [DataRow("remove")]
    public async Task Closing_before_autosave_preserves_local_text_after_an_attachment_only_change(string edit) =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            await using var other = await fixture.OpenAppAsync();
            var account = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var draft = await app.SaveDraftAsync(account, new(["to@example.invalid"], "title", "original"));
            if (edit == "remove")
                await app.AddDraftAttachmentAsync(account, draft.Id, "old.bin", "application/octet-stream", [1]);
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            var exit = BindClosing(app, view, window);
            try
            {
                await compose.RememberLastFromAsync(account);
                await view.InitializeBrowseAsync();
                view.FindControl<ComboBox>("DraftsCombo")!.SelectedIndex = 0;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => body.Text == "original");
                if (edit == "add")
                    await other.AddDraftAttachmentAsync(account, draft.Id, "new.bin", "application/octet-stream", [2]);
                else
                    await other.RemoveDraftAttachmentAsync(account, compose.DraftAttachments.Single().Id);

                var conflict = view.FindControl<Control>("DraftConflictBar")!;
                Assert.IsFalse(conflict.IsVisible);
                body.Text = "last keystroke";
                window.Close();
                if (window.IsVisible) window.Close();
                await ShellHost.UntilAsync(() => !window.IsVisible || conflict.IsEffectivelyVisible);
                if (!window.IsVisible) exit();

                await using var reopened = await fixture.OpenAppAsync();
                var drafts = await reopened.ListDraftsAsync(account);
                Assert.AreEqual("original", drafts.Single().BodyText);
                Assert.HasCount(edit == "add" ? 1 : 0, await reopened.ListDraftAttachmentsAsync(account, draft.Id));
                Assert.IsEmpty(await reopened.ListOutboxAsync(account));
                Assert.IsTrue(window.IsVisible, $"Window closed; the only saved body is '{drafts.Single().BodyText}'.");
                Assert.IsTrue(conflict.IsEffectivelyVisible);
                Assert.IsTrue(body.IsEffectivelyEnabled);
                Assert.AreEqual("last keystroke", body.Text);
                Assert.IsFalse(view.FindControl<Button>("SendDraftButton")!.IsEnabled);
                if (edit == "add")
                {
                    Click(view.FindControl<Button>("SaveDraftCopyButton")!);
                    await ShellHost.UntilAsync(() => !conflict.IsVisible);
                    window.Close();
                    await ShellHost.UntilAsync(() => !window.IsVisible);
                    exit();
                    var copy = (await reopened.ListDraftsAsync(account)).Single(d => d.Id != draft.Id);
                    Assert.AreEqual("last keystroke", copy.BodyText);
                    Assert.IsEmpty(await reopened.ListDraftAttachmentsAsync(account, copy.Id));
                    Assert.HasCount(1, await reopened.ListDraftAttachmentsAsync(account, draft.Id));
                }
            }
            finally
            {
                if (window.IsVisible)
                {
                    exit();
                    window.Close();
                }
            }
        });

    [TestMethod]
    public async Task A_timed_out_close_keeps_the_existing_draft_editable_and_allows_a_retry() =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var account = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            var exit = BindClosing(app, view, window);
            try
            {
                await view.InitializeBrowseAsync();
                await compose.SelectAccountAsync(account);
                await compose.SaveDraftAsync("", "", "original");
                view.FindControl<Control>("ComposeSurface")!.IsVisible = true;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                var status = view.FindControl<TextBlock>("AccountActionStatus")!;
                var gate = DatabaseGate(app);
                await gate.WaitAsync();
                try
                {
                    body.Text = "first edit";
                    window.Close();
                    Assert.IsTrue(window.IsVisible);
                    await ShellHost.UntilAsync(() => body.IsEffectivelyEnabled && status.Text?.Contains("retry closing") == true);
                    Assert.AreEqual("first edit", body.Text);
                }
                finally { gate.Release(); }

                body.Text = "after timeout";
                window.Close();
                await ShellHost.UntilAsync(() => !window.IsVisible);
                exit();
                await using var reopened = await fixture.OpenAppAsync();
                Assert.AreEqual("after timeout", (await reopened.ListDraftsAsync(account)).Single().BodyText);
                Assert.IsEmpty(await reopened.ListOutboxAsync(account));
            }
            finally { if (window.IsVisible) window.Close(); }
        });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_failed_refresh_after_queueing_cannot_resend_or_restore_the_editor(bool retry) =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var account = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(account);
                await view.InitializeBrowseAsync();
                Click(view.FindControl<Button>("ComposeButton")!);
                var pane = view.FindControl<Control>("ComposeSurface")!;
                await ShellHost.UntilAsync(() => pane.IsVisible && pane.IsEnabled);
                view.FindControl<TextBox>("ComposeToBox")!.Text = "to@example.invalid";
                view.FindControl<TextBox>("ComposeSubjectBox")!.Text = "title";
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                body.Text = "queue once";
                var send = view.FindControl<Button>("SendDraftButton")!;
                var exit = BindClosing(app, view, window);

                // Let the insert commit, but make the subsequent list read fail enum conversion.
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(fixture.AppDataDirectory, "mailtide.db"), Pooling = false,
                }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER fail_refresh AFTER INSERT ON OutboxItems BEGIN
                        UPDATE OutboxItems SET State='Unreadable' WHERE Id=NEW.Id;
                    END;
                    """;
                command.ExecuteNonQuery();
                Click(send);
                await ShellHost.UntilAsync(() => pane.IsEnabled);
                var status = view.FindControl<TextBlock>("AccountActionStatus")!.Text;
                command.CommandText = "DROP TRIGGER fail_refresh; UPDATE OutboxItems SET State='Queued' WHERE State='Unreadable';";
                Assert.AreEqual(1, command.ExecuteNonQuery());
                Assert.IsEmpty(await app.ListDraftsAsync(account));
                Assert.HasCount(1, await app.ListOutboxAsync(account));
                var couldResend = send.IsEffectivelyVisible && send.IsEffectivelyEnabled;
                if (retry && couldResend)
                {
                    Click(send);
                    await ShellHost.UntilAsync(() => pane.IsEnabled);
                }
                window.Close();
                await ShellHost.UntilAsync(() => !window.IsVisible);
                exit();
                await using var reopened = await fixture.OpenAppAsync();
                Assert.HasCount(1, await reopened.ListOutboxAsync(account), status);
                Assert.IsEmpty(await reopened.ListDraftsAsync(account), status);
                Assert.IsEmpty(fixture.Smtp.Submitted);
                Assert.IsFalse(couldResend);
                Assert.IsTrue(string.IsNullOrEmpty(body.Text));
                StringAssert.Contains(status!, "Queued in Outbox");
                StringAssert.Contains(status!, "refresh");
            }
            finally { if (window.IsVisible) window.Close(); }
        });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Closing_after_undo_while_an_older_autosave_is_pending_keeps_the_visible_text(bool existing) =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var account = await app.AddManualAccountAsync(
                new("Test", "test@example.invalid", "imap.example.invalid", 993, "smtp.example.invalid", 465, "stub"));
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                await compose.SelectAccountAsync(account.Id);
                var original = existing ? "Original" : "";
                if (existing)
                    await compose.SaveDraftAsync("", "", original);
                var exit = BindClosing(app, view, window);
                view.FindControl<Control>("ComposeSurface")!.IsVisible = true;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                body.Text = "Temporary edit";
                var gate = DatabaseGate(app);
                Task saving;
                await gate.WaitAsync();
                try
                {
                    // Closing must not assume the previously stored text will
                    // still match the controls after the pending write commits.
                    saving = compose.SaveDraftAsync("", "", body.Text);
                    Assert.IsFalse(saving.IsCompleted);
                    body.Text = original;
                    window.Close();
                }
                finally
                {
                    gate.Release();
                }
                await saving;
                await ShellHost.UntilAsync(() => !window.IsVisible);
                exit();
                await app.DisposeAsync();
                await using var reopened = await fixture.OpenAppAsync();
                var stored = (await reopened.ListDraftsAsync(account.Id)).Single();
                Assert.AreEqual(original, stored.BodyText);
                Assert.IsEmpty(await reopened.ListOutboxAsync(account.Id));
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Closing_before_the_autosave_tick_keeps_the_latest_fields_without_queuing(bool existing) =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var account = await app.AddManualAccountAsync(
                new("Test", "test@example.invalid", "imap.example.invalid", 993, "smtp.example.invalid", 465, "stub"));
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                await compose.SelectAccountAsync(account.Id);
                if (existing)
                    await compose.SaveDraftAsync("previous@example.com", "Old", "Previous");
                var exit = BindClosing(app, view, window);
                view.FindControl<Control>("ComposeSurface")!.IsVisible = true;
                view.FindControl<TextBox>("ComposeToBox")!.Text = "latest@example.com";
                view.FindControl<TextBox>("ComposeBccBox")!.Text = "hidden@example.com";
                view.FindControl<TextBox>("ComposeSubjectBox")!.Text = "Latest";
                view.FindControl<TextBox>("ComposeBodyBox")!.Text = "The last keystroke";
                window.Close();
                await ShellHost.UntilAsync(() => !window.IsVisible);
                exit();
                await app.DisposeAsync();
                await using var reopened = await fixture.OpenAppAsync();
                var stored = (await reopened.ListDraftsAsync(account.Id)).Single();
                Assert.AreEqual("latest@example.com", stored.ToAddresses.Single());
                Assert.AreEqual("hidden@example.com", stored.BccAddresses.Single());
                Assert.AreEqual("Latest", stored.Subject);
                Assert.AreEqual("The last keystroke", stored.BodyText);
                Assert.IsEmpty(await reopened.ListOutboxAsync(account.Id));
                Assert.IsTrue(PaneLayout.TryParse(await reopened.GetPreferenceAsync(PaneLayout.PreferenceKey), out _, out _));
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });

    [TestMethod]
    public async Task Closing_does_not_wait_for_the_database_and_saves_the_captured_layout_before_exit() =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var view = new MailShellView(new BrowseShell(app), new ComposeOutboxShell(app));
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var exit = BindClosing(app, view, window);
                var shell = view.FindControl<Grid>("DailyShell")!;
                var panes = PaneLayout.Encode(shell.ColumnDefinitions[0].Width.Value, shell.ColumnDefinitions[2].Width.Value);
                var bounds = WindowLayout.Encode(window.Position.X, window.Position.Y, window.Width, window.Height, false);

                var gate = DatabaseGate(app);
                await gate.WaitAsync();
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                var unblock = Task.Run(async () =>
                {
                    try
                    {
                        // The timeout only rescues the test process on a regression.
                        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

                window.Close();
                await unblock;
                shell.ColumnDefinitions[0].Width = new GridLength(PaneLayout.MaxNav);
                exit();
                await app.DisposeAsync();

                await using var reopened = await fixture.OpenAppAsync();
                Assert.AreEqual(panes, await reopened.GetPreferenceAsync(PaneLayout.PreferenceKey));
                Assert.AreEqual(bounds, await reopened.GetPreferenceAsync(WindowLayout.PreferenceKey));
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });

    [TestMethod]
    public async Task Busy_store_cannot_prevent_shutdown_from_cancelling_the_operation_holding_it() =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var view = new MailShellView(new BrowseShell(app), new ComposeOutboxShell(app));
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var exit = BindClosing(app, view, window);
                window.Close();

                var shutdown = (CancellationTokenSource)typeof(MailtideApp)
                    .GetField("_shutdown", PrivateInstance)!.GetValue(app)!;
                var gate = DatabaseGate(app);
                await gate.WaitAsync();
                var held = 1;
                void Release()
                {
                    if (Interlocked.Exchange(ref held, 0) != 0) gate.Release();
                }

                // Simulate an outstanding request which will only finish when Core cancels it.
                using var registration = shutdown.Token.Register(Release);
                try
                {
                    exit();
                    Assert.IsTrue(shutdown.IsCancellationRequested);
                }
                finally
                {
                    Release();
                }
                await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                await using var reopened = await fixture.OpenAppAsync();
                Assert.IsNull(await reopened.GetPreferenceAsync(WindowLayout.PreferenceKey));
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });

    [TestMethod]
    public async Task Closing_persists_the_panes_without_needing_the_window_thread_after_contention() =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var view = new MailShellView(new BrowseShell(app), new ComposeOutboxShell(app));
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var gate = DatabaseGate(app);
                var dispatcher = SynchronizationContext.Current;
                var context = new CountingContext();
                Task pending;
                await gate.WaitAsync();
                try
                {
                    // Callers may be closing a dispatcher. A preference write must not need it.
                    SynchronizationContext.SetSynchronizationContext(context);
                    pending = view.PersistChromeAsync();
                    Assert.IsFalse(pending.IsCompleted);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(dispatcher);
                    gate.Release();
                }

                await pending.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.AreEqual(0, context.Posts);
                Assert.IsTrue(PaneLayout.TryParse(await app.GetPreferenceAsync(PaneLayout.PreferenceKey), out _, out _));
            }
            finally
            {
                window.Close();
            }
        });

    private sealed class CountingContext : SynchronizationContext
    {
        private int _posts;
        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            base.Post(d, state);
        }
    }
}
