using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Themes.Fluent;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

// Explicitly avoid App / HostBootstrap. Tests supply isolated instances of the real shell.
internal static class ShellHost
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public static async Task RunAsync(Func<Task> test, Type? appBuilder = null)
    {
        await RunSessionAsync(HeadlessUnitTestSession.StartNew(appBuilder ?? typeof(ShellHost)), test);
    }

    internal static async Task RunSessionAsync(HeadlessUnitTestSession session, Func<Task> test)
    {
        try
        {
            await session.Dispatch(async () =>
            {
                BindDispatchWorker(session);
                Application.Current!.Styles.Add(new FluentTheme { DensityStyle = DensityStyle.Compact });
                await test();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            // Dispatch can complete inline on the session thread. Dispose joins that thread.
            await Task.Run(session.Dispose);
        }
    }

    // In Avalonia.Headless 12.1.1 StartNew passes a captured Task.Run result
    // into the session from inside that same task. If the worker runs first,
    // Dispose tries to join null. Restore the actual worker before the first
    // await, never suppress disposal errors or substitute an already-done task.
    private static void BindDispatchWorker(HeadlessUnitTestSession session)
    {
        var field = typeof(HeadlessUnitTestSession).GetField("_dispatchTask",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (field is null || field.GetValue(session) is not null) return;
        var current = typeof(Task).GetProperty("InternalCurrent", BindingFlags.NonPublic | BindingFlags.Static);
        if (current?.GetValue(null) is not Task worker || worker.Id != Task.CurrentId)
            throw new InvalidOperationException("Cannot identify the Headless dispatch worker.");
        field.SetValue(session, worker);
    }

    public static Window Show(MailShellView view, double scale = 1.0)
    {
        // No native handle is available on Headless. Exclude only the embedded platform web view.
        var web = view.FindControl<Control>("MessageHtmlView")!;
        ((Panel)web.Parent!).Children.Remove(web);
        var window = new Window
        {
            Width = 1280,
            Height = 800,
            Content = view,
        };
        window.Show();
        if (scale != 1) window.SetRenderScaling(scale);
        return window;
    }

    public static async Task UntilAsync(Func<bool> result)
    {
        var timeout = TimeProvider.System.GetTimestamp();
        while (!result())
        {
            if (TimeProvider.System.GetElapsedTime(timeout) > TimeSpan.FromSeconds(30))
            {
                Assert.Fail("The shell did not reach the expected state.");
            }

            await Task.Delay(10);
        }
    }

    public static async Task WaitForRowsAsync(ListBox list, Action input)
    {
        var rebound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == ItemsControl.ItemsSourceProperty) rebound.TrySetResult();
        }

        list.PropertyChanged += Observe;
        try
        {
            input();
            await rebound.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            list.PropertyChanged -= Observe;
        }
    }
}
