using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Smtp;
using Mailtide.Desktop.Host;

namespace Mailtide.Desktop;

internal static class DesktopComposition
{
    public static async Task<MailtideApp> OpenCoreAsync(CancellationToken cancellationToken = default)
    {
#if MAILTIDE_DESKTOP_SMOKE
        var appData = DesktopLaunchProbe.StoreDirectory;
#else
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Mailtide");
#endif

        return await MailtideApp
            .OpenAsync(
                appData,
                DesktopSecureStorageFactory.Create(appData),
                new DesktopOidcOAuthClient(DesktopOAuthOptions.FromEnvironment()),
                new MailKitImapClientFactory(),
                new MailKitSmtpClientFactory(),
                cancellationToken)
            .ConfigureAwait(false);
    }
}
