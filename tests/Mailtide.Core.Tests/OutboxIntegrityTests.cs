using System.Data.Common;
using Mailtide.Core.Smtp;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Mailtide.Core.Tests.Protocol;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class OutboxIntegrityTests
{
    [TestMethod]
    public async Task Confirmed_submission_checks_each_reviewed_field_and_the_entire_attachment_set()
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        await using var app = await OpenAsync(fixture);
        var account = (await app.AddManualAccountAsync(Account(smtp))).Id;
        var saved = await app.SaveDraftAsync(account, new DraftContent(["bob@example.com"], "Ok", "Body")
        {
            CcAddresses = ["cc@example.com"],
            BccAddresses = ["bcc@example.com"],
            BodyHtml = "<p>Body</p>",
        });
        var part = await app.AddDraftAttachmentAsync(account, saved.Id, "part.bin", "application/octet-stream", [1]);
        var mismatches = new[]
        {
            saved with { ToAddresses = ["other@example.com"] },
            saved with { CcAddresses = [] },
            saved with { BccAddresses = [] },
            saved with { Subject = "Wrong" },
            saved with { BodyText = "Wrong" },
            saved with { BodyHtml = "<p>Wrong</p>" },
            saved with { InReplyTo = "<wrong@example.com>" },
            saved with { References = ["<wrong@example.com>"] },
            saved with { UpdatedAt = saved.UpdatedAt.AddSeconds(-1) },
        };
        foreach (var mismatch in mismatches)
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendAsync(mismatch, [part.Id]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendAsync(saved, []));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendAsync(saved, [Guid.NewGuid()]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendAsync(saved, [part.Id, Guid.NewGuid()]));
        Assert.IsEmpty(await app.ListOutboxAsync(account));
        Assert.HasCount(1, await app.ListDraftsAsync(account));
        Assert.IsEmpty(smtp.AcceptedMessages);
        await app.SendAsync(saved, [part.Id]);
        await app.SendNowAsync(account);
        Assert.HasCount(1, smtp.AcceptedMessages);
    }

    [TestMethod]
    public async Task Recovery_cannot_delete_a_live_blob_when_another_window_restores_a_failed_draft()
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        await using var app = await OpenAsync(fixture);
        var account = (await app.AddManualAccountAsync(Account(smtp))).Id;
        var queued = await QueueAsync(app, account);
        smtp.RejectMessage = true;
        await app.SendNowAsync(account);
        Assert.AreEqual(OutboxItemState.Failed, (await app.ListOutboxAsync(account)).Single().State);
        var root = fixture.AppDataDirectory;
        var blob = Directory.GetFiles(Path.Combine(root, "accounts", account.ToString(), "blobs")).Single();
        using (var journal = new SyncBlobJournal(root, account))
        {
            journal.Retire([Path.GetRelativePath(root, blob)]);
            journal.Flush();
        }

        // Change which table owns the file exactly as recovery is about to read
        // OutboxAttachments. Independent SELECTs can both observe an absent row.
        var restore = new RestoreBeforeOutboxQuery(() => app.EditFailedOutboxItemAsync(account, queued.Id));
        var options = new DbContextOptionsBuilder<MailtideDbContext>()
            .UseSqlite($"Data Source={Path.Combine(root, "mailtide.db")};Pooling=False")
            .AddInterceptors(restore).Options;
        await using var other = new MailtideDbContext(options);
        await SyncBlobJournal.RecoverAsync(other, root, CancellationToken.None);
        Assert.IsNotNull(restore.DraftId);
        Assert.IsTrue(File.Exists(blob));
        smtp.RejectMessage = false;
        await app.SendAsync(account, restore.DraftId.Value);
        await app.SendNowAsync(account);
        Assert.HasCount(1, smtp.AcceptedMessages);
        Assert.IsFalse(File.Exists(blob));
    }

    private sealed class RestoreBeforeOutboxQuery(Func<Task<Guid>> restore) : DbCommandInterceptor
    {
        public Guid? DraftId { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (DraftId is null && command.CommandText.Contains("OutboxAttachments", StringComparison.Ordinal))
                DraftId = await restore();
            return result;
        }
    }

    [TestMethod]
    public async Task Restart_removes_only_orphans_and_preserves_both_draft_and_queued_attachments()
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        Guid account;
        Guid draftId;
        var root = fixture.AppDataDirectory;
        await using (var app = await OpenAsync(fixture))
        {
            account = (await app.AddManualAccountAsync(Account(smtp))).Id;
            await QueueAsync(app, account);
            draftId = (await app.SaveDraftAsync(account, new DraftContent(["bob@example.com"], "Draft", "Body"))).Id;
            await app.AddDraftAttachmentAsync(account, draftId, "draft.bin", "application/octet-stream", [3, 4]);
        }

        var folder = Path.Combine(root, "accounts", account.ToString(), "blobs");
        var files = Directory.GetFiles(folder);
        Assert.HasCount(2, files);
        await ExecuteAsync(fixture, """
            UPDATE DraftAttachments SET BlobRelativePath=replace(BlobRelativePath,'\','/');
            UPDATE OutboxAttachments SET BlobRelativePath=replace(BlobRelativePath,'/','\');
            """);
        using (var journal = new SyncBlobJournal(root, account))
        {
            var orphan = Path.Combine(folder, journal.Allocate().ToString());
            journal.Retire(files.Select(file => Path.GetRelativePath(root, file)));
            journal.Flush();
            await File.WriteAllBytesAsync(orphan, [9]);
        }

        await using var reopened = await OpenAsync(fixture);
        CollectionAssert.AreEquivalent(files, Directory.GetFiles(folder));
        Assert.IsEmpty(Directory.GetFiles(root, ".sync-*.journal"));
        await reopened.SendAsync(account, draftId);
        await reopened.SendNowAsync(account);
        Assert.IsEmpty(await reopened.ListOutboxAsync(account));
        Assert.IsEmpty(Directory.GetFiles(folder));
        Assert.HasCount(2, smtp.AcceptedMessages);
        var sent = new Dictionary<string, byte[]>();
        foreach (var raw in smtp.AcceptedMessages)
        {
            using var mime = MimeKit.MimeMessage.Load(new MemoryStream(System.Text.Encoding.ASCII.GetBytes(raw)));
            var file = mime.Attachments.Cast<MimeKit.MimePart>().Single();
            using var decoded = new MemoryStream();
            file.Content!.DecodeTo(decoded);
            sent.Add(file.FileName!, decoded.ToArray());
        }
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, sent["photo.bin"]);
        CollectionAssert.AreEqual(new byte[] { 3, 4 }, sent["draft.bin"]);
    }

    [TestMethod]
    [DataRow("/")]
    [DataRow("\\")]
    public async Task Earlier_attachment_path_is_read_and_cleaned_on_either_platform(string separator)
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        await using var app = await OpenAsync(fixture);
        var id = (await app.AddManualAccountAsync(Account(smtp))).Id;
        await QueueAsync(app, id);
        var folder = Path.Combine(fixture.AppDataDirectory, "accounts", id.ToString(), "blobs");
        var name = Path.GetFileName(Directory.GetFiles(folder).Single());
        var stored = string.Join(separator, "accounts", id.ToString("D"), "blobs", name);
        await ExecuteAsync(fixture, $"UPDATE OutboxAttachments SET BlobRelativePath = '{stored}', ContentSha256 = NULL");
        await app.SendNowAsync(id);
        Assert.HasCount(1, smtp.AcceptedMessages);
        Assert.IsEmpty(await app.ListOutboxAsync(id));
        Assert.IsEmpty(Directory.GetFiles(folder));
    }

    [TestMethod]
    public void Stored_attachment_paths_must_belong_to_the_account()
    {
        var owner = Guid.NewGuid();
        var blob = Guid.NewGuid();
        var canonical = $"accounts/{owner:D}/blobs/{blob:D}";
        foreach (var path in new[]
        {
            "/" + canonical, "../" + canonical, canonical + "/..", "./" + canonical,
            $"accounts/{owner:D}/../blobs/{blob:D}", $"accounts/{owner:D}/blobs\\{blob:D}",
            $"accounts/{Guid.NewGuid():D}/blobs/{blob:D}", $"accounts/{owner:D}/blobs/{blob:N}",
        })
        {
            Assert.IsFalse(AttachmentBlob.TryParsePath(owner, path, out _));
            Assert.Throws<InvalidDataException>(() => AttachmentBlob.ResolvePath("sample-store", owner, path));
        }
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("locked")]
    [DataRow("tampered")]
    [DataRow("truncated")]
    public async Task Broken_attachment_retains_whole_message_and_allows_other_mail_and_repair(string fault)
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        Guid accountId;
        Guid itemId;
        string blob;
        var bytes = new byte[] { 0, 1, 255, 34 };
        await using (var app = await OpenAsync(fixture))
        {
            accountId = (await app.AddManualAccountAsync(Account(smtp))).Id;
            var draft = await app.SaveDraftAsync(accountId, new DraftContent(["bob@example.com"], "Fault", "Keep me"));
            await app.AddDraftAttachmentAsync(accountId, draft.Id, "empty.bin", "application/octet-stream", []);
            var attachment = await app.AddDraftAttachmentAsync(accountId, draft.Id, "binary.bin", "application/octet-stream", bytes);
            await app.SendAsync(accountId, draft.Id);
            itemId = (await app.ListOutboxAsync(accountId)).Single().Id;
            blob = Path.Combine(fixture.AppDataDirectory, "accounts", accountId.ToString("D"), "blobs", attachment.Id.ToString("D"));
            Assert.IsTrue(File.Exists(blob));
            if (fault == "missing")
                File.Delete(blob);
            if (fault == "tampered")
                await File.WriteAllBytesAsync(blob, [0, 1, 254, 34]);
            if (fault == "truncated")
                await File.WriteAllBytesAsync(blob, []);
            var next = await app.SaveDraftAsync(accountId, new DraftContent(["carol@example.com"], "Healthy", "Send me"));
            await app.SendAsync(accountId, next.Id);
            using (fault == "locked" ? new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                await app.SendNowAsync(accountId);
            Assert.HasCount(1, smtp.AcceptedMessages);
            StringAssert.Contains(smtp.AcceptedMessages.Single(), "Subject: Healthy");
            var failed = (await app.ListOutboxAsync(accountId)).Single();
            Assert.AreEqual(itemId, failed.Id);
            Assert.AreEqual("Keep me", failed.BodyText);
            Assert.AreEqual(OutboxItemState.Failed, failed.State);
            StringAssert.Contains(failed.ErrorMessage!, "attachment");
            Assert.DoesNotContain(blob, failed.ErrorMessage!, StringComparison.Ordinal);
        }

        await using var reopened = await OpenAsync(fixture);
        await File.WriteAllBytesAsync(blob, bytes);
        await reopened.RetryOutboxItemAsync(accountId, itemId);
        await reopened.SendNowAsync(accountId);
        Assert.IsEmpty(await reopened.ListOutboxAsync(accountId));
        Assert.HasCount(2, smtp.AcceptedMessages);
        Assert.IsFalse(File.Exists(blob));
        using var mime = MimeKit.MimeMessage.Load(new MemoryStream(System.Text.Encoding.ASCII.GetBytes(smtp.AcceptedMessages[1])));
        Assert.AreEqual("bob@example.com", mime.To.Mailboxes.Single().Address);
        var parts = mime.Attachments.Cast<MimeKit.MimePart>().ToDictionary(part => part.FileName!);
        Assert.HasCount(2, parts);
        using var content = new MemoryStream();
        parts["empty.bin"].Content!.DecodeTo(content);
        Assert.AreEqual(0, content.Length);
        parts["binary.bin"].Content!.DecodeTo(content);
        CollectionAssert.AreEqual(bytes, content.ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Explicit_rejection_or_disconnect_before_first_recipient_allows_safe_retry(bool reject)
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        smtp.RejectMessage = reject;
        smtp.DisconnectBeforeRecipient = !reject;
        await using var app = await OpenAsync(fixture);
        var id = (await app.AddManualAccountAsync(Account(smtp))).Id;
        var item = await QueueAsync(app, id);
        await app.SendNowAsync(id);
        var failed = (await app.ListOutboxAsync(id)).Single();
        Assert.AreEqual(OutboxItemState.Failed, failed.State);
        Assert.AreEqual(item.Id, failed.Id);
        Assert.IsEmpty(smtp.AcceptedMessages);
        smtp.RejectMessage = smtp.DisconnectBeforeRecipient = false;
        Assert.AreEqual(1, await app.RetryFailedOutboxAsync(id));
        await app.SendNowAsync(id);
        Assert.IsEmpty(await app.ListOutboxAsync(id));
        Assert.HasCount(1, smtp.AcceptedMessages);
        CollectionAssert.AreEquivalent(new[] { "bob@example.com", "hidden@example.com" }, smtp.AcceptedRecipients.Single());
        Assert.DoesNotContain("hidden@example.com", smtp.AcceptedMessages.Single(), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("confirm")]
    [DataRow("resend")]
    [DataRow("discard")]
    public async Task Lost_acknowledgement_survives_restart_and_requires_explicit_reconciliation(string action)
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        smtp.DropAcknowledgement = true;
        Guid id;
        await using (var app = await OpenAsync(fixture))
        {
            id = (await app.AddManualAccountAsync(Account(smtp))).Id;
            await QueueAsync(app, id);
            await app.SendNowAsync(id);
        }
        var blob = Directory.GetFiles(Path.Combine(fixture.AppDataDirectory, "accounts", id.ToString(), "blobs")).Single();
        await using var reopened = await OpenAsync(fixture);
        var uncertain = (await reopened.ListOutboxAsync(id)).Single();
        Assert.AreEqual(OutboxItemState.Unconfirmed, uncertain.State);
        Assert.AreEqual(OutboxAttemptKind.Unconfirmed, uncertain.Attempts.Last().Kind);
        StringAssert.Contains(uncertain.ErrorMessage!, "duplicate");
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RetryOutboxItemAsync(id, uncertain.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.EditFailedOutboxItemAsync(id, uncertain.Id));
        Assert.AreEqual(0, await reopened.RetryFailedOutboxAsync(id));
        await reopened.SendNowAsync(id);
        Assert.HasCount(1, smtp.AcceptedMessages);
        Assert.IsTrue(File.Exists(blob));
        if (action == "discard")
            await reopened.DiscardOutboxItemAsync(id, uncertain.Id);
        else if (action == "confirm")
            await reopened.ResolveOutboxItemAsync(uncertain, OutboxResolution.ConfirmReceived);
        else
        {
            await reopened.ResolveOutboxItemAsync(uncertain, OutboxResolution.RequeueAfterChecking);
            await reopened.SendNowAsync(id);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.ResolveOutboxItemAsync(uncertain, OutboxResolution.RequeueAfterChecking));
            var next = (await reopened.ListOutboxAsync(id)).Single();
            Assert.AreEqual(OutboxItemState.Unconfirmed, next.State);
            await reopened.ResolveOutboxItemAsync(next, OutboxResolution.ConfirmReceived);
        }
        await reopened.SendNowAsync(id);
        Assert.IsEmpty(await reopened.ListOutboxAsync(id));
        Assert.IsFalse(File.Exists(blob));
        Assert.HasCount(action == "resend" ? 2 : 1, smtp.AcceptedMessages);
    }

    [TestMethod]
    [DataRow("Sending")]
    [DataRow("Accepted")]
    public async Task Db_fault_after_server_acceptance_never_submits_twice(string lastDurableState)
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        Guid id;
        await using (var app = await OpenAsync(fixture))
        {
            id = (await app.AddManualAccountAsync(Account(smtp))).Id;
            await QueueAsync(app, id);
            var when = lastDurableState == "Sending"
                ? "BEFORE UPDATE ON OutboxItems WHEN NEW.State='Accepted'"
                : "BEFORE DELETE ON OutboxItems";
            await ExecuteAsync(fixture, $"CREATE TRIGGER fault {when} BEGIN SELECT RAISE(ABORT,'fault'); END");
            if (lastDurableState == "Sending")
                await Assert.ThrowsAsync<SqliteException>(() => app.SendNowAsync(id));
            else
            {
                await app.SendNowAsync(id);
                Assert.AreEqual(OutboxItemState.Accepted, (await app.ListOutboxAsync(id)).Single().State);
            }
            Assert.HasCount(1, smtp.AcceptedMessages);
        }
        await ExecuteAsync(fixture, "DROP TRIGGER fault");
        await using var reopened = await OpenAsync(fixture);
        await reopened.SendNowAsync(id);
        Assert.HasCount(1, smtp.AcceptedMessages);
        if (lastDurableState == "Sending")
        {
            var uncertain = (await reopened.ListOutboxAsync(id)).Single();
            Assert.AreEqual(OutboxItemState.Unconfirmed, uncertain.State);
            await reopened.ResolveOutboxItemAsync(uncertain, OutboxResolution.ConfirmReceived);
        }
        Assert.IsEmpty(await reopened.ListOutboxAsync(id));
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(fixture.AppDataDirectory, "accounts", id.ToString(), "blobs")));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Competing_sends_and_discard_while_waiting_for_ack_do_not_resubmit(bool cancel)
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        smtp.ReleaseAcknowledgement = release;
        await using var app = await OpenAsync(fixture);
        var id = (await app.AddManualAccountAsync(Account(smtp))).Id;
        var item = await QueueAsync(app, id);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var first = app.SendNowAsync(id, cts.Token);
        await smtp.Accepted.Task.WaitAsync(cts.Token);
        var click = app.SendNowAsync(id);
        await using var second = await OpenAsync(fixture);
        try
        {
            Assert.AreEqual(OutboxItemState.Sending, (await second.ListOutboxAsync(id)).Single().State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.DiscardOutboxItemAsync(id, item.Id));
            await second.SendNowAsync(id, cts.Token);
            if (cancel)
            {
                await cts.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => first);
            }
        }
        finally
        {
            release.TrySetResult();
        }
        if (!cancel)
            await first;
        await click;
        Assert.HasCount(1, smtp.AcceptedMessages);
        if (cancel)
            Assert.AreEqual(OutboxItemState.Unconfirmed, (await app.ListOutboxAsync(id)).Single().State);
        else
            Assert.IsEmpty(await app.ListOutboxAsync(id));
    }

    [TestMethod]
    public async Task Unanswered_quit_after_acceptance_does_not_block_shutdown_or_cause_a_duplicate()
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        smtp.ReleaseQuit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await OpenAsync(fixture);
        var id = (await app.AddManualAccountAsync(Account(smtp))).Id;
        await QueueAsync(app, id);
        var sending = app.SendNowAsync(id);
        try
        {
            await smtp.QuitReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsEmpty(await app.ListOutboxAsync(id));
            await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            smtp.ReleaseQuit.TrySetResult();
            await sending;
        }
        await using var reopened = await OpenAsync(fixture);
        await reopened.SendNowAsync(id);
        Assert.IsEmpty(await reopened.ListOutboxAsync(id));
        Assert.HasCount(1, smtp.AcceptedMessages);
    }

    [TestMethod]
    public async Task Missing_attachment_row_blocks_delivery_and_retains_correct_count()
    {
        using var fixture = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start();
        await using var app = await OpenAsync(fixture);
        var id = (await app.AddManualAccountAsync(Account(smtp))).Id;
        await QueueAsync(app, id);
        await ExecuteAsync(fixture, "DELETE FROM OutboxAttachments");
        await app.SendNowAsync(id);
        var failed = (await app.ListOutboxAsync(id)).Single();
        Assert.AreEqual(1, failed.AttachmentCount);
        Assert.AreEqual(OutboxItemState.Failed, failed.State);
        Assert.IsEmpty(smtp.AcceptedMessages);
    }

    private static async Task ExecuteAsync(CoreAppFixture fixture, string sql)
    {
        await using var db = new SqliteConnection($"Data Source={Path.Combine(fixture.AppDataDirectory, "mailtide.db")};Pooling=False");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<OutboxItemInfo> QueueAsync(MailtideApp app, Guid id)
    {
        var draft = await app.SaveDraftAsync(id,
            new DraftContent(["bob@example.com"], "Receipt", "Keep") { BccAddresses = ["hidden@example.com"] });
        await app.AddDraftAttachmentAsync(id, draft.Id, "photo.bin", "application/octet-stream", [1, 2]);
        await app.SendAsync(id, draft.Id);
        return (await app.ListOutboxAsync(id)).Single();
    }

    private static Task<MailtideApp> OpenAsync(CoreAppFixture fixture) =>
        MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage, fixture.OAuth, fixture.Imap, new MailKitSmtpClientFactory());

    private static ManualAccountDraft Account(LoopbackSmtpServer smtp) =>
        new("Synthetic", "alice@example.com", "127.0.0.1", 993, "127.0.0.1", smtp.Port, "s3cret-password");
}
