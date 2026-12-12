using System.Reflection;
using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.UI;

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
