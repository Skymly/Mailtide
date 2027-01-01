using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Desktop.Host;
using Mailtide.UI;
using Microsoft.Data.Sqlite;

namespace Mailtide.Desktop;

// Compiled only into a local, non-distributable -p:MailtideDesktopSmoke=true build.
internal static class DesktopLaunchProbe
{
    private static string _root = null!;
    private static string _phase = null!;
    private static string _result = null!;

    internal static string StoreDirectory => Path.Combine(_root, "data");

    internal static void Install()
    {
        _root = Environment.GetEnvironmentVariable("MAILTIDE_PROBE_DIRECTORY") ?? "";
        _phase = Environment.GetEnvironmentVariable("MAILTIDE_PROBE_PHASE") ?? "";
        if (!Path.IsPathFullyQualified(_root)
            || !Path.GetFileName(_root).StartsWith("mailtide-smoke-", StringComparison.Ordinal)
            || !File.Exists(Path.Combine(_root, "probe-only"))
            || _phase is not ("created" or "reopened")
            || (_phase == "created") == Directory.Exists(StoreDirectory))
            throw new InvalidOperationException("Expected an isolated desktop smoke directory.");

        AppDomain.CurrentDomain.UnhandledException += (_, e) => RecordFailure(e.ExceptionObject as Exception);
        HostBootstrap.OpenCoreAsync = OpenAsync;
        Stage("bootstrap");
    }

    private static void Stage(string stage) =>
        File.WriteAllText(Path.Combine(_root, "stage"), $"{_phase} {stage}");

    private static void ObserveWindow()
    {
        Control.LoadedEvent.AddClassHandler<MailShellView>((shell, args) =>
        {
            Stage("shell loaded");
            DispatcherTimer.Run(() =>
            {
                var button = shell.FindControl<Button>("AddAccountEmptyButton");
                if (HostBootstrap.SetAppForeground is null
                    || button is not { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Bounds.Width: > 0, Bounds.Height: > 0 }
                    || TopLevel.GetTopLevel(shell) is not Window { IsVisible: true } window)
                    return true;

                _ = FinishAsync(shell, window);
                return false;
            }, TimeSpan.FromSeconds(1));
        });
    }

    private static async Task FinishAsync(MailShellView shell, Window window)
    {
        try
        {
            if (shell.GetVisualDescendants().OfType<NativeWebView>().Any())
                throw new InvalidOperationException("The empty shell attached a native reader.");
            var result = $"{_result} empty-ui=ok lazy-reader=ok width={window.Bounds.Width} height={window.Bounds.Height}";
            if (Environment.GetEnvironmentVariable("MAILTIDE_PROBE_HTML") == "1")
                result += await CheckHtmlAsync(window);
            File.WriteAllText(Path.Combine(_root, _phase + ".ok"), result);
            Stage("closing window");
            window.Close();
            Stage("window closed");
        }
        catch (Exception e) { RecordFailure(e); }
    }

    private static async Task<string> CheckHtmlAsync(Window owner)
    {
        Stage("starting HTML reader");
        var host = new MessageHtmlHost();
        var window = new Window { Content = host, Width = 420, Height = 260 };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ReaderChanged += (_, _) => ready.TrySetResult();
        window.Show(owner);
        try
        {
            const string html = "<p>Mailtide offline</p>";
            host.TryShow(html, false);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(35));
            if (host.Failed || host.Children.SingleOrDefault() is not NativeWebView web)
                throw new InvalidOperationException("Native reader failed to start.");
            var runtime = web.AdapterInfo;
            Stage($"navigating {runtime?.Type} {runtime?.Version}");
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            web.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
            host.IsVisible = true;
            if (!host.TryShow(html, false) || !await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20)))
                throw new InvalidOperationException("Offline navigation failed.");
            var text = await web.InvokeScript("document.body.textContent");
            if (text?.Trim('"') != "Mailtide offline")
                throw new InvalidOperationException("Unexpected offline document.");
            return $" html=ok engine={runtime?.Type} version={runtime?.Version}";
        }
        finally { window.Close(); }
    }

    private static void RecordFailure(Exception? ex)
    {
        // Keep the exception type, HRESULT and call site only. Never include wire data, secrets or content.
        var failure = Path.Combine(_root, "failed");
        var details = new List<string>();
        for (; ex is not null; ex = ex.InnerException)
            details.Add($"{ex.GetType().FullName} 0x{ex.HResult:X8}\n{ex.StackTrace}");
        File.WriteAllLines(failure + ".tmp", details);
        File.Move(failure + ".tmp", failure, overwrite: true);
    }

    private static async Task<MailtideApp> OpenAsync(CancellationToken token)
    {
        try
        {
            Stage("opening store");
            ObserveWindow();
            var core = await DesktopComposition.OpenCoreAsync(token).ConfigureAwait(false);
            Stage("store opened");
            const string marker = "probe.open";
            var previous = await core.GetPreferenceAsync(marker, token).ConfigureAwait(false);
            if ((previous == "yes") != (_phase == "reopened")
                || (await core.ListAccountsAsync(token).ConfigureAwait(false)).Count != 0
                || (await core.SearchUnifiedInboxAsync("probe", token).ConfigureAwait(false)).Count != 0)
                throw new InvalidOperationException("Unexpected local store.");
            if (_phase == "reopened")
            {
                var bounds = await core.GetPreferenceAsync(WindowLayout.PreferenceKey, token).ConfigureAwait(false);
                var panes = await core.GetPreferenceAsync(PaneLayout.PreferenceKey, token).ConfigureAwait(false);
                if (!WindowLayout.TryParse(bounds, out _, out _, out _, out _, out _)
                    || !PaneLayout.TryParse(panes, out _, out _))
                    throw new InvalidOperationException("The previous window layout was not saved.");
            }
            await core.SetPreferenceAsync(marker, "yes", token).ConfigureAwait(false);
            var version = VerifyIndexes();
            Stage("search verified");
            await VerifyAccountAsync(core, token).ConfigureAwait(false);
            Stage("account verified");
            var backend = OperatingSystem.IsWindows() ? "DPAPI" : "libsecret";
            _result = $"store={_phase} sqlite={version} FTS5=ok trigram=ok {backend}=ok attachment=ok outbox=ok";
            if (_phase == "reopened") _result += " layout=ok";
            return core;
        }
        catch (Exception ex)
        {
            RecordFailure(ex);
            throw;
        }
    }

    private static string VerifyIndexes()
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(StoreDirectory, "mailtide.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        db.Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO MessageFts(rowid, Subject) VALUES (1, 'desktop probe');
            INSERT INTO MessageSubstringFts(rowid, Subject) VALUES (1, 'desktop probe');
            SELECT sqlite_version() WHERE
                EXISTS(SELECT 1 FROM MessageFts WHERE MessageFts MATCH 'probe') AND
                EXISTS(SELECT 1 FROM MessageSubstringFts WHERE MessageSubstringFts MATCH 'esk');
            """;
        var version = command.ExecuteScalar() as string;
        tx.Rollback();
        return version ?? throw new InvalidOperationException("Search index check failed.");
    }

    // The temporary Account is removed before UI startup starts any sync workers.
    private static async Task VerifyAccountAsync(MailtideApp core, CancellationToken token)
    {
        var storage = DesktopSecureStorageFactory.Create(StoreDirectory);
        using var storageLifetime = storage as IDisposable;
        var value = Guid.NewGuid().ToString("N");
        var account = await core.AddManualAccountAsync(
            new("Smoke", "probe@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, value), token)
            .ConfigureAwait(false);
        string path;
        try
        {
            if (await storage.RetrieveSecretAsync(account.CredentialHandle, token).ConfigureAwait(false) != value)
                throw new InvalidOperationException("Credential read failed.");
            var draft = await core.SaveDraftAsync(account.Id,
                new DraftContent(["probe@example.invalid"], "probe", "local"), cancellationToken: token).ConfigureAwait(false);
            byte[] bytes = [0, 1, 2, 127, 254, 255];
            var attachment = await core.AddDraftAttachmentAsync(account.Id, draft.Id,
                "probe.bin", "application/octet-stream", bytes, token).ConfigureAwait(false);
            path = Path.Combine(StoreDirectory, "accounts", account.Id.ToString("D"), "blobs", attachment.Id.ToString("D"));
            if ((await core.ListDraftAttachmentsAsync(account.Id, draft.Id, token).ConfigureAwait(false)).Single() != attachment
                || !File.ReadAllBytes(path).SequenceEqual(bytes))
                throw new InvalidOperationException("Draft attachment failed.");
            await core.SendAsync(account.Id, draft.Id, token).ConfigureAwait(false);
            var queued = (await core.ListOutboxAsync(account.Id, token).ConfigureAwait(false)).Single();
            if (queued.AttachmentCount != 1 || queued.Attempts.Single().Kind != OutboxAttemptKind.Queued)
                throw new InvalidOperationException("Outbox transfer failed.");
        }
        finally
        {
            await core.RemoveAccountAsync(account.Id, CancellationToken.None).ConfigureAwait(false);
        }
        if (File.Exists(path) || await storage.RetrieveSecretAsync(account.CredentialHandle, token).ConfigureAwait(false) is not null
            || (await core.ListAccountsAsync(token).ConfigureAwait(false)).Count > 0)
            throw new InvalidOperationException("Account cleanup failed.");
    }
}
