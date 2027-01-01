using Avalonia;
using Mailtide.Desktop.Host;
using Mailtide.UI;
using System;

namespace Mailtide.Desktop;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and things might break.
    [STAThread]
    public static void Main(string[] args)
    {
#if MAILTIDE_DESKTOP_SMOKE
        // The dedicated probe build never opens the real profile or checks for updates.
        DesktopLaunchProbe.Install();
#else
        // Release packs may bake public OAuth client IDs into assembly metadata.
        // Copy them into process env (without overriding Person-exported values)
        // before DesktopOAuthOptions.FromEnvironment runs.
        BakedOAuthEnvironment.ApplyToProcessEnvironment();

        HostBootstrap.OpenCoreAsync = DesktopComposition.OpenCoreAsync;
        HostBootstrap.OpenDownloadedAttachment = new DesktopOpenDownloadedAttachment();
        HostBootstrap.OpenExternalUri = new DesktopOpenExternalUri();
        HostBootstrap.NotifyInboxArrival = new DesktopNotifyInboxArrival(
            onActivated: n => HostBootstrap.InboxArrivalActivated?.Invoke(n));

        var updateSource = new GitHubReleasesUpdateSource(
            GitHubReleasesUpdateSource.DetectPlatform(),
            githubToken: Environment.GetEnvironmentVariable(
                GitHubReleasesUpdateSource.TokenEnvironmentVariable));
        var updateCoordinator = new DesktopUpdateCoordinator(updateSource);
        var updateLauncher = new DesktopUpdateLauncher();
        HostBootstrap.CheckForDesktopUpdateAsync = updateCoordinator.CheckAsync;
        HostBootstrap.OpenDesktopUpdateAsync = updateLauncher.OpenAsync;
#endif

        using var webViewContext = OperatingSystem.IsLinux() ? new LinuxWebViewContext() : null;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // WebKitGTK finalizes its default context from the main thread at
            // process exit. Use that same GLib loop for creation and teardown.
            .With(new X11PlatformOptions { UseGLibMainLoop = true })
#if DEBUG
            .WithDeveloperTools()
#endif
            .LogToTrace();
}
