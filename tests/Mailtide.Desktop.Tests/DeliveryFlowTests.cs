using System.Diagnostics;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Smtp;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace Mailtide.Desktop.Tests;

[TestClass]
public sealed class DeliveryFlowTests
{
    [TestMethod]
    public async Task V2_to_offline_read_restart_flag_replay_filtered_archive_and_lost_smtp_reply()
    {
        // Re-enter exactly this test in a new process with an empty keyring.
        // The child knows only a synthetic fixture ID, never a profile path.
        if (Environment.GetEnvironmentVariable(RestartVariable) is { } fixtureId)
        {
            await VerifyOfflineRestartAsync(fixtureId);
            return;
        }

        using var fixture = new DesktopAppFixture();
        var secret = Guid.NewGuid().ToString("N");
        var inbox = new SeededMailbox("INBOX", ["Inbox"], [
            new(1, "Alpha", "stub@example.org", DateTimeOffset.UnixEpoch, false, "testneedle"),
            new(2, "Beta", "stub@example.org", DateTimeOffset.UnixEpoch, true, "htmlneedle"),
            new(3, "New", "stub@example.org", DateTimeOffset.UnixEpoch, false, "only move this")])
            { UidValidity = 42 };
        await using var imap = LoopbackImapServer.Start([inbox, new("Archive", ["Archive"], [])], "me@example.org", secret);
        await using var smtp = LoopbackSmtpServer.Start("me@example.org", secret);
        smtp.DropAcknowledgement = true;
        var root = fixture.AppDataDirectory;
        Directory.CreateDirectory(root);
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "mailtide.db")};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ReleaseV2.sql"));
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            UPDATE Accounts SET ImapHost='127.0.0.1', ImapPort=$imap, SmtpHost='127.0.0.1', SmtpPort=$smtp
            """;
        cmd.Parameters.AddWithValue("$imap", imap.Port);
        cmd.Parameters.AddWithValue("$smtp", smtp.Port);
        cmd.ExecuteNonQuery();
        foreach (var table in new[] { "Attachments", "DraftAttachments", "OutboxAttachments" })
        {
            cmd.CommandText = $"SELECT BlobRelativePath FROM {table}";
            var path = Path.Combine(root, (string)cmd.ExecuteScalar()!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, table == "Attachments" ? "in" : "out");
        }

        Task<MailtideApp> Open() => MailtideApp.OpenAsync(root, fixture.SecureStorage, fixture.OAuth,
            new MailKitImapClientFactory(), new MailKitSmtpClientFactory());
        AccountInfo account;
        await using (var app = await Open())
        {
            var browse = new BrowseShell(app);
            await browse.LoadAccountsAsync();
            await browse.RestoreBrowseAsync();
            account = browse.Accounts.Single(x => x.DisplayName == "Unit");
            await browse.ShowUnifiedInboxAsync();
            var alpha = browse.Threads.Single(t => t.Latest.Subject == "Alpha").Latest;
            await browse.OpenListedThreadAsync(alpha.Id);
            Assert.AreEqual("testneedle", browse.BodyText);
            Assert.AreEqual(1, (await app.GetFlagSyncSummaryAsync(account.Id)).Pending);
            await app.MarkUnreadAsync(account.Id, alpha.Id);
            await app.MarkReadAsync(account.Id, alpha.Id);
            await app.MarkFlaggedAsync(account.Id, alpha.Id, true);
            Assert.AreEqual(2, (await app.GetFlagSyncSummaryAsync(account.Id)).Pending);
            Assert.AreEqual(0, imap.Commands);
        }

        await RestartOfflineAsync(root);
        Assert.AreEqual(0, imap.Commands);
        await fixture.SecureStorage.StoreSecretAsync(account.CredentialHandle, secret);
        await using (var app = await Open())
        {
            var pending = (await app.ListUnifiedInboxAsync()).Single(m => m.Subject == "Alpha");
            Assert.IsFalse(pending.IsRead);
            Assert.IsTrue(pending.IsFlagged);
            Assert.AreEqual(1, (await app.SearchUnifiedInboxAsync("is:unread")).Count);
            Assert.AreEqual(new FlagSyncSummary(2, 0), await app.GetFlagSyncSummaryAsync(account.Id));
            await app.MarkReadLocallyAsync(account.Id, pending.Id);
            await app.SyncNowAsync(account.Id);
            Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(account.Id));
            Assert.IsEmpty(await app.GetPendingFlagIdsAsync(account.Id));
            var alpha = imap.Snapshot("INBOX").Messages.Single(m => m.Uid == 1);
            Assert.IsTrue(alpha.IsRead && alpha.IsFlagged);
            var browse = new BrowseShell(app);
            await browse.LoadAccountsAsync();
            await browse.SelectAccountAsync(account.Id);
            await browse.SelectMailboxAsync(browse.Mailboxes.Single(b => b.Role == MailboxRole.Inbox).Id, false);
            await browse.SearchAsync("is:unread");
            Assert.AreEqual("New", browse.Threads.Single().Latest.Subject);
            Assert.IsTrue(browse.BeginBatch());
            browse.SelectBatchThreads(browse.Threads.Select(t => t.Latest.Id));
            Assert.AreEqual(1, browse.BatchMessageCount);
            await browse.ApplyBatchAsync(BatchAction.Archive);
            Assert.AreEqual(1, browse.LastBatchResult?.Succeeded);
            Assert.AreEqual("New", imap.Snapshot("Archive").Messages.Single().Subject);
            await app.SendNowAsync(account.Id);
            Assert.AreEqual(OutboxItemState.Unconfirmed, (await app.ListOutboxAsync(account.Id)).Single().State);
        }
        await using (var app = await Open())
        {
            await app.SyncNowAsync(account.Id);
            await app.SendNowAsync(account.Id);
            Assert.AreEqual(1, imap.Moves);
            Assert.HasCount(2, imap.Snapshot("INBOX").Messages);
            Assert.HasCount(2, await app.ListUnifiedInboxAsync());
            Assert.IsEmpty(await app.SearchUnifiedInboxAsync("is:unread"));
            var raw = smtp.AcceptedMessages.Single();
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw));
            using var mime = await MimeMessage.LoadAsync(stream);
            using var content = new MemoryStream();
            await ((MimePart)mime.Attachments.Single()).Content!.DecodeToAsync(content);
            CollectionAssert.AreEqual("out"u8.ToArray(), content.ToArray());
            var item = (await app.ListOutboxAsync(account.Id)).Single();
            await app.ResolveOutboxItemAsync(item, OutboxResolution.ConfirmReceived);
            Assert.IsEmpty(await app.ListOutboxAsync(account.Id));
            Assert.HasCount(1, await app.ListDraftsAsync(account.Id));
        }

        cmd.CommandText = "SELECT (SELECT count(*) FROM Messages), (SELECT count(*) FROM MessageFts), "
            + "(SELECT count(*) FROM MessageSearchKeys), (SELECT count(*) FROM PendingFlags), (SELECT count(*) FROM OutboxItems)";
        using var reader = cmd.ExecuteReader();
        Assert.IsTrue(reader.Read());
        CollectionAssert.AreEqual(new[] { 3, 3, 3, 0, 0 }, Enumerable.Range(0, 5).Select(reader.GetInt32).ToArray());
    }

    private const string RestartVariable = "MAILTIDE_TEST_RESTART_ID";

    private static async Task RestartOfflineAsync(string root)
    {
        var id = Path.GetFileName(root);
        File.WriteAllText(Path.Combine(root, "offline-restart"), id);
        var assembly = typeof(DeliveryFlowTests);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList =
            {
                assembly.Assembly.Location,
                "--filter", $"FullyQualifiedName={assembly.FullName}.{nameof(V2_to_offline_read_restart_flag_replay_filtered_archive_and_lost_smtp_reply)}",
                "--results-directory", Path.Combine(root, "child-results"),
            },
        };
        start.Environment[RestartVariable] = id;
        using var worker = Process.Start(start)!;
        var stdout = worker.StandardOutput.ReadToEndAsync();
        var stderr = worker.StandardError.ReadToEndAsync();
        try
        {
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
        }
        Assert.AreEqual(0, worker.ExitCode, await stdout + await stderr);
        Assert.IsFalse(File.Exists(Path.Combine(root, "offline-restart")), "No child test ran.");
    }

    private static async Task VerifyOfflineRestartAsync(string id)
    {
        Assert.IsTrue(Guid.TryParseExact(id, "N", out _));
        var root = Path.Combine(Path.GetTempPath(), "mailtide-desktop-tests", id);
        var marker = Path.Combine(root, "offline-restart");
        Assert.AreEqual(id, File.ReadAllText(marker));
        using var fixture = new DesktopAppFixture();
        await using var app = await MailtideApp.OpenAsync(
            root, fixture.SecureStorage, fixture.OAuth, fixture.Imap, fixture.Smtp);
        var browse = new BrowseShell(app);
        await browse.LoadAccountsAsync();
        await browse.ShowUnifiedInboxAsync();
        var account = browse.Accounts.Single(x => x.DisplayName == "Unit");
        var alpha = browse.Threads.Single(t => t.Latest.Subject == "Alpha").Latest;
        Assert.IsTrue(alpha.IsRead && alpha.IsFlagged);
        Assert.AreEqual(0, account.UnreadCount);
        Assert.AreEqual(new FlagSyncSummary(2, 0), await app.GetFlagSyncSummaryAsync(account.Id));
        Assert.IsEmpty(await app.SearchUnifiedInboxAsync("is:unread"));
        Assert.AreEqual(alpha.Id, (await app.SearchUnifiedInboxAsync("is:flagged")).Single().Id);
        await app.MarkUnreadAsync(account.Id, alpha.Id);
        Assert.AreEqual(1, (await app.ListAccountsAsync()).Single(a => a.Id == account.Id).UnreadCount);
        File.Delete(marker);
    }
}
