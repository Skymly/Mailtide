using Android.Content;
using Android.Util;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mailtide.Android.Host;
using Mailtide.Core;
using Mailtide.UI;
using Microsoft.Data.Sqlite;

namespace Mailtide.Android;

// Linked only into the dedicated smoke package. The production composition,
// database and Avalonia activity lifecycle all run before success is reported.
internal static class AndroidLaunchProbe
{
    private const string Tag = "MailtideSmoke";
    private static MailShellView? _shell;
    private static int _resumes;

    internal static void Install(Context context)
    {
        if (context.PackageName != "com.skymly.mailtide.smoke")
            throw new InvalidOperationException("Smoke tests require a dedicated package.");

        Control.LoadedEvent.AddClassHandler<MailShellView>((shell, _) => _shell = shell);
        var open = HostBootstrap.OpenCoreAsync!;
        HostBootstrap.OpenCoreAsync = async ct =>
        {
            var core = await open(ct).ConfigureAwait(false);
            if ((await core.ListAccountsAsync(ct).ConfigureAwait(false)).Count != 0
                || (await core.SearchUnifiedInboxAsync("probe", ct).ConfigureAwait(false)).Count != 0)
                throw new InvalidOperationException("Expected an empty store.");

            const string marker = "smoke.opened";
            var previous = await core.GetPreferenceAsync(marker, ct).ConfigureAwait(false);
            await core.SetPreferenceAsync(marker, "yes", ct).ConfigureAwait(false);

            var directory = context.FilesDir!.AbsolutePath;
            var version = VerifyIndexes(directory);
            await VerifyLocalAccountAsync(core, directory, ct).ConfigureAwait(false);
            var state = previous == "yes" ? "reopened" : "created";
            Log.Info(Tag, $"store={state} SQLite={version} FTS5=ok trigram=ok Keystore=ok attachment=ok");
            return core;
        };
    }

    // This Account exists only while composition is in progress, before any
    // foreground workers start. No IMAP or SMTP endpoints are contacted.
    private static async Task VerifyLocalAccountAsync(MailtideApp core, string directory, CancellationToken ct)
    {
        var storage = AndroidSecureStorageFactory.Create(directory);
        var value = Guid.NewGuid().ToString("N");
        var account = await core.AddManualAccountAsync(
            new("Smoke", "probe@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, value), ct)
            .ConfigureAwait(false);
        string path;
        try
        {
            if (await storage.RetrieveSecretAsync(account.CredentialHandle, ct).ConfigureAwait(false) != value)
                throw new InvalidOperationException("Keystore read failed.");
            var draft = await core.SaveDraftAsync(account.Id, new DraftContent([], "probe", "local"),
                cancellationToken: ct).ConfigureAwait(false);
            byte[] bytes = [0, 1, 2, 127, 254, 255];
            var attachment = await core.AddDraftAttachmentAsync(account.Id, draft.Id,
                "probe.bin", "application/octet-stream", bytes, ct).ConfigureAwait(false);
            path = Path.Combine(directory, "accounts", account.Id.ToString("D"), "blobs", attachment.Id.ToString("D"));
            var stored = await core.ListDraftAttachmentsAsync(account.Id, draft.Id, ct).ConfigureAwait(false);
            if (stored.Single() != attachment || !File.ReadAllBytes(path).SequenceEqual(bytes))
                throw new InvalidOperationException("Draft attachment failed.");
        }
        finally
        {
            await core.RemoveAccountAsync(account.Id, CancellationToken.None).ConfigureAwait(false);
        }
        if (File.Exists(path) ||
            await storage.RetrieveSecretAsync(account.CredentialHandle, ct).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("Account removal did not clear the attachment and Credential.");
    }

    private static string VerifyIndexes(string directory)
    {
        var path = Path.Combine(directory, "mailtide.db");
        using var db = new SqliteConnection($"Data Source={path};Mode=ReadWrite;Pooling=False");
        db.Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO MessageFts(rowid, Subject) VALUES (1, 'android probe');
            INSERT INTO MessageSubstringFts(rowid, Subject) VALUES (1, 'android probe');
            SELECT sqlite_version() WHERE
                EXISTS(SELECT 1 FROM MessageFts WHERE MessageFts MATCH 'probe') AND
                EXISTS(SELECT 1 FROM MessageSubstringFts WHERE MessageSubstringFts MATCH 'dro');
            """;
        var version = command.ExecuteScalar() as string;
        tx.Rollback();
        return version ?? throw new InvalidOperationException("Search index check failed.");
    }

    internal static void Paused() => Log.Info(Tag, "paused");

    internal static void Resumed()
    {
        var resume = ++_resumes;
        DispatcherTimer.Run(() =>
        {
            if (resume != _resumes)
                return false;

            var button = _shell?.FindControl<Avalonia.Controls.Button>("AddAccountEmptyButton");
            if (HostBootstrap.SetAppForeground is null ||
                button is not { IsEffectivelyVisible: true, IsEffectivelyEnabled: true,
                    Bounds.Width: > 0, Bounds.Height: > 0 })
                return true;

            Log.Info(Tag, $"empty-ui=ok resume={resume}");
            return false;
        }, TimeSpan.FromMilliseconds(100));
    }
}
