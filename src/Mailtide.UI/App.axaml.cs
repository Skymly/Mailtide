using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Mailtide.Core;

namespace Mailtide.UI;

public partial class App : Application
{
    private MailtideApp? _core;
    private MailShellView? _shell;
    private sealed record ExitState(string Window, string? Panes, Func<CancellationToken, Task>? SaveDraft);
    private ExitState? _exitState;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var openCore = HostBootstrap.OpenCoreAsync
            ?? throw new InvalidOperationException("HostBootstrap.OpenCoreAsync was not set by the Host.");

        try
        {
            _core = openCore(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException
            or InvalidDataException or UnauthorizedAccessException)
        {
            // Never reset or re-create a store after a failed upgrade.
            static TextBlock Recovery() => new()
            {
                Margin = new Thickness(32),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Text = "Mailtide could not open local storage. Close other instances, check disk space, "
                    + "permissions and app version, then restart. Keep your data directory intact. "
                    + "If the problem persists, back it up before requesting support.",
            };
            switch (ApplicationLifetime)
            {
                case IClassicDesktopStyleApplicationLifetime host:
                    host.MainWindow = new Window { Title = "Mailtide", Width = 520, Height = 240, Content = Recovery() };
                    break;
                case IActivityApplicationLifetime activity:
                    activity.MainViewFactory = Recovery;
                    break;
                case ISingleViewApplicationLifetime view:
                    view.MainView = Recovery();
                    break;
                default:
                    throw;
            }

            base.OnFrameworkInitializationCompleted();
            return;
        }
        var browse = new BrowseShell(_core);
        var compose = new ComposeOutboxShell(_core);
        _shell = new MailShellView(browse, compose);

        browse.AccountRemovalConfirmation = new AvaloniaConfirmAccountRemoval(() => _shell);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow(_shell);
            RestoreWindowLayout(mainWindow);
            desktop.MainWindow = mainWindow;
            mainWindow.Closing += OnMainWindowClosing;

            mainWindow.Opened += async (_, _) =>
            {
                await _shell.InitializeBrowseAsync().ConfigureAwait(true);
                StartForegroundSync();
                await _shell.CheckDesktopUpdateAsync().ConfigureAwait(true);
            };
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
        {
            activityLifetime.MainViewFactory = () =>
            {
                _ = InitializeShellWhenAttachedAsync(_shell);
                return _shell;
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = _shell;
            _ = InitializeShellWhenAttachedAsync(_shell);
        }

        if (ApplicationLifetime is IControlledApplicationLifetime controlled)
        {
            controlled.Exit += OnExit;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task InitializeShellWhenAttachedAsync(MailShellView shell)
    {
        // Defer until the control is in a visual tree so bindings/layout settle.
        await Task.Yield();
        await shell.InitializeBrowseAsync().ConfigureAwait(true);
        StartForegroundSync();
    }

    private void RestoreWindowLayout(Window window)
    {
        if (_core is null)
        {
            return;
        }

        try
        {
            var raw = _core.GetPreferenceAsync(WindowLayout.PreferenceKey).GetAwaiter().GetResult();
            if (!WindowLayout.TryParse(raw, out var x, out var y, out var width, out var height, out var maximized))
            {
                return;
            }

            window.Position = new PixelPoint(x, y);
            window.Width = width;
            window.Height = height;
            if (maximized)
            {
                window.WindowState = WindowState.Maximized;
            }
        }
        catch
        {
            // Layout restore is best-effort.
        }
    }

    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel || _core is null || sender is not Window window)
        {
            return;
        }

        if (_shell?.ProtectConflictingDraft(window) == true)
        {
            e.Cancel = true;
            return;
        }

        // Never wait for a database or credential operation on the window thread.
        _exitState = new ExitState(WindowLayout.Encode(window.Position.X, window.Position.Y, window.Width,
            window.Height, window.WindowState == WindowState.Maximized), _shell?.CapturePaneLayout(),
            _shell?.CaptureUnsavedDraft());
    }

    private void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e) => DisposeCore();

    private void StartForegroundSync()
    {
        if (_core is null)
        {
            return;
        }

        _core.AccountWorkCompleted -= OnAccountWorkCompleted;
        _core.AccountWorkCompleted += OnAccountWorkCompleted;
        _core.SyncProgress -= OnSyncProgress;
        _core.SyncProgress += OnSyncProgress;
        _core.InboxMessageArrived -= OnInboxMessageArrived;
        _core.InboxMessageArrived += OnInboxMessageArrived;
        HostBootstrap.SetAppForeground = OnHostForegroundChanged;
        HostBootstrap.InboxArrivalActivated = OnInboxArrivalActivated;
        _core.StartForegroundSync();
    }

    private void OnHostForegroundChanged(bool isForeground)
    {
        if (_core is null)
        {
            return;
        }

        if (isForeground)
        {
            _core.StartForegroundSync();
            return;
        }

        _ = _core.StopForegroundSyncAsync();
    }

    private void OnInboxMessageArrived(object? sender, InboxArrival arrival)
    {
        var notify = HostBootstrap.NotifyInboxArrival;
        if (notify is null)
        {
            return;
        }

        var notification = ToNotification(arrival);
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                await notify.ShowAsync(notification).ConfigureAwait(true);
            }
            catch
            {
                // OS notification is best-effort.
            }
        });
    }

    private void OnInboxArrivalActivated(InboxArrivalNotification notification)
    {
        var shell = _shell;
        if (shell is null)
        {
            return;
        }

        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.MainWindow?.Show();
                desktop.MainWindow?.Activate();
            }

            await shell
                .OpenArrivedMessageAsync(
                    notification.AccountId,
                    notification.MailboxId,
                    notification.MessageId)
                .ConfigureAwait(true);
        });
    }

    private static InboxArrivalNotification ToNotification(InboxArrival arrival) =>
        new(
            arrival.MessageId,
            arrival.AccountId,
            arrival.MailboxId,
            string.IsNullOrWhiteSpace(arrival.Subject) ? "(no subject)" : arrival.Subject,
            arrival.FromAddress,
            arrival.AccountDisplayName);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> _lastProgress = new();

    private void OnSyncProgress(object? sender, MailboxProgress progress)
    {
        // Render the first committed page immediately, then at most once every
        // two seconds per Account. Normal completion refreshes the final state.
        if (progress.Complete)
        {
            _lastProgress.TryRemove(progress.AccountId, out _);
            return;
        }
        var now = Environment.TickCount64;
        if (_lastProgress.TryGetValue(progress.AccountId, out var last) && now - last < 2000)
            return;
        _lastProgress[progress.AccountId] = now;
        OnAccountWorkCompleted(sender, progress.AccountId);
    }

    private void OnAccountWorkCompleted(object? sender, Guid accountId)
    {
        _ = accountId;
        var shell = _shell;
        if (shell is null)
        {
            return;
        }

        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await shell.RefreshAfterAccountWorkAsync().ConfigureAwait(true);
        });
    }

    private void DisposeCore()
    {
        if (_core is null)
        {
            return;
        }

        _core.AccountWorkCompleted -= OnAccountWorkCompleted;
        _core.InboxMessageArrived -= OnInboxMessageArrived;
        _core.SyncProgress -= OnSyncProgress;
        HostBootstrap.SetAppForeground = null;
        HostBootstrap.InboxArrivalActivated = null;
        var core = _core;
        _core = null;
        var disposing = FinishShutdownAsync(core, _exitState);
        if (!disposing.Wait(TimeSpan.FromSeconds(3)))
            Trace.TraceWarning("Mailtide shutdown exceeded the desktop exit budget.");
    }

    private static async Task FinishShutdownAsync(MailtideApp core, ExitState? state)
    {
        if (state is { } captured)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(captured.SaveDraft is null ? 1 : 2));
            var token = deadline.Token;
            // SQLite may complete synchronously or block in a native call. Bound
            // the wait separately and observe any late failure on the worker.
            var save = Task.Run(async () =>
            {
                try
                {
                    if (captured.SaveDraft is { } saveDraft)
                        await saveDraft(token).ConfigureAwait(false);
                    await core.SetPreferenceAsync(WindowLayout.PreferenceKey, captured.Window, token).ConfigureAwait(false);
                    if (captured.Panes is { } panes)
                        await core.SetPreferenceAsync(PaneLayout.PreferenceKey, panes, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"Mailtide could not finish saving local changes during exit ({ex.GetType().Name}).");
                }
            });
            try { await save.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Trace.TraceWarning("Mailtide reached the time limit for saving local changes during exit.");
            }
        }

        try
        {
            await core.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Mailtide could not finish closing local storage ({ex.GetType().Name}).");
        }
    }
}
