using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Mailtide.UI;

/// <summary>Attaches a native reader only when a Message actually needs HTML.</summary>
public sealed class MessageHtmlHost : Panel
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
    private NativeWebView? _view;
    private bool _ready;
    private bool _refreshOnAttach;
    private IDisposable? _timeout;

    public bool Failed { get; private set; }
    public event EventHandler? ReaderChanged;

    public MessageHtmlHost()
    {
        IsVisible = false;
        AttachedToVisualTree += (_, _) =>
        {
            if (_refreshOnAttach) NotifyAfterLayout();
            _refreshOnAttach = false;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _refreshOnAttach = _view is not null;
            Release();
        };
    }

    public bool TryShow(string html, bool showQuoted)
    {
        if (Failed || string.IsNullOrWhiteSpace(html)) return false;
        if (!this.IsAttachedToVisualTree())
        {
            _refreshOnAttach = true;
            return false;
        }

        try
        {
            if (_view is null)
            {
                _view = new NativeWebView();
                _view.NavigationStarted += OnNavigationStarted;
                _view.NewWindowRequested += OnNewWindowRequested;
                _view.AdapterCreated += OnAdapterCreated;
                if (OperatingSystem.IsWindows())
                    Dispatcher.UIThread.UnhandledException += OnStartupError;
                _timeout = DispatcherTimer.RunOnce(() => ReportFailure(new TimeoutException()), StartupTimeout);
                Children.Add(_view);
            }

            // NavigateToString queues HTML before AdapterCreated. Never queue a Message
            // that may already have been deselected when the controller becomes ready.
            if (!_ready) return false;
            _view.NavigateToString(HtmlRemoteContentPolicy.WrapForOfflineRender(html, showQuoted));
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            ReportFailure(ex);
            return false;
        }
    }

    public void Retry()
    {
        if (!Failed) return;
        Failed = false;
        ReaderChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (sender != _view) return;
        StopWaiting();
        _ready = true;
        NotifyAfterLayout();
    }

    // In Avalonia.Controls.WebView 12.1 the HWND host awaits the controller in
    // async void CompleteAdapter. Its failure bypasses the caller of Children.Add.
    // Only observe this startup path while this reader is awaiting its adapter.
    private void OnStartupError(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Handled || _view is null || _ready || !IsWebViewStartupError(e.Exception)) return;
        e.Handled = true;
        ReportFailure(e.Exception);
    }

    internal static bool IsWebViewStartupError(Exception error)
    {
        if (error is not (COMException or InvalidOperationException or UnauthorizedAccessException)
            || error.StackTrace is not { } trace
            || !trace.Contains("Avalonia.Controls.Win.WebView2.WebView2HwndAdapter.", StringComparison.Ordinal))
            return false;

        return (trace.Contains("InitializeAsync", StringComparison.Ordinal)
                && trace.Contains("Avalonia.Controls.NativeWebViewControlHost.", StringComparison.Ordinal)
                && trace.Contains("CompleteAdapter", StringComparison.Ordinal))
            || (trace.Contains("CreateBuilder", StringComparison.Ordinal)
                && trace.Contains("Avalonia.Controls.WebViewAdapter.CreateFactory", StringComparison.Ordinal));
    }

    internal void ReportFailure(Exception error)
    {
        Trace.TraceWarning("HTML reader initialization or navigation failed ({0}, 0x{1:X8}).",
            _view?.AdapterInfo?.Version ?? "unknown", error.HResult);
        Failed = true;
        Release();
        NotifyAfterLayout();
    }

    private void NotifyAfterLayout() => Dispatcher.UIThread.Post(() =>
    {
        if (this.IsAttachedToVisualTree())
            ReaderChanged?.Invoke(this, EventArgs.Empty);
    }, DispatcherPriority.Loaded);

    private void StopWaiting()
    {
        _timeout?.Dispose();
        _timeout = null;
        if (OperatingSystem.IsWindows())
            Dispatcher.UIThread.UnhandledException -= OnStartupError;
    }

    private void Release()
    {
        StopWaiting();
        if (_view is not { } view) return;
        if (!_ready && OperatingSystem.IsWindows())
            ObservePendingCancellation();
        _view = null;
        _ready = false;
        IsVisible = false;
        view.AdapterCreated -= OnAdapterCreated;
        view.NavigationStarted -= OnNavigationStarted;
        view.NewWindowRequested -= OnNewWindowRequested;
        Children.Remove(view);
    }

    // Destroying the HWND during controller creation can itself post E_ABORT.
    // The observer owns no window, cannot fail a replacement reader, and expires
    // even when the old controller has already finished.
    private static void ObservePendingCancellation()
    {
        var dispatcher = Dispatcher.UIThread;
        IDisposable? expiry = null;
        expiry = DispatcherTimer.RunOnce(Expire, StartupTimeout);
        dispatcher.UnhandledException += OnCancelled;

        void Expire() => dispatcher.UnhandledException -= OnCancelled;

        void OnCancelled(object? sender, DispatcherUnhandledExceptionEventArgs e)
        {
            if (e.Handled || e.Exception is not COMException { HResult: unchecked((int)0x80004004) }
                || !IsWebViewStartupError(e.Exception)) return;
            e.Handled = true;
            Expire();
            expiry?.Dispose();
        }
    }

    // A redirect is not permission to open a link outside the reader.
    private static void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (!HtmlRemoteContentPolicy.IsAllowed(e.Request)) e.Cancel = true;
    }

    private static void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e) =>
        e.Handled = true;
}
