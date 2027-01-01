using Mailtide.Core;
using Mailtide.Core.Sync;
using Mailtide.Core.Imap;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class DraftAttachmentTests
{
    [TestMethod]
    public async Task Add_list_and_remove_Draft_attachments()
    {
        using var fixture = new CoreAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        var draft = await app.SaveDraftAsync(
            account.Id,
            new DraftContent(["bob@example.com"], "Hello", "Body"));

        var added = await app.AddDraftAttachmentAsync(
            account.Id,
            draft.Id,
            "notes.txt",
            "text/plain",
            "hello"u8.ToArray());
        var listed = await app.ListDraftAttachmentsAsync(account.Id, draft.Id);
        Assert.AreEqual("notes.txt", listed.Single().FileName);
        Assert.AreEqual(added.Id, listed.Single().Id);

        await app.RemoveDraftAttachmentAsync(account.Id, added.Id);
        Assert.IsEmpty(await app.ListDraftAttachmentsAsync(account.Id, draft.Id));
    }

    [TestMethod]
    public async Task AddDraftAttachment_infers_ContentType_from_file_name()
    {
        using var fixture = new CoreAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        var draft = await app.SaveDraftAsync(
            account.Id,
            new DraftContent(["bob@example.com"], "Hello", "Body"));

        var added = await app.AddDraftAttachmentAsync(
            account.Id,
            draft.Id,
            "photo.PNG",
            "application/octet-stream",
            [1, 2, 3]);
        Assert.AreEqual("image/png", added.ContentType);
        Assert.AreEqual("image/png", (await app.ListDraftAttachmentsAsync(account.Id, draft.Id)).Single().ContentType);
    }

    [TestMethod]
    public async Task DiscardDraft_removes_attachments()
    {
        using var fixture = new CoreAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        var draft = await app.SaveDraftAsync(
            account.Id,
            new DraftContent(["bob@example.com"], "Hello", "Body"));
        await app.AddDraftAttachmentAsync(
            account.Id,
            draft.Id,
            "notes.txt",
            "text/plain",
            "hello"u8.ToArray());

        await app.DiscardDraftAsync(account.Id, draft.Id);

        Assert.IsEmpty(await app.ListDraftAttachmentsAsync(account.Id, draft.Id));
        Assert.IsEmpty(await app.ListDraftsAsync(account.Id));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Draft_file_deletion_follows_the_database_commit(bool discard, bool abort)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(ValidDraft())).Id;
        var draft = await app.SaveDraftAsync(id, new DraftContent(["to@example.invalid"], "s", "body"));
        var part = await app.AddDraftAttachmentAsync(id, draft.Id, "part.bin", "application/octet-stream", [1, 3, 5]);
        var path = Path.Combine(f.AppDataDirectory, "accounts", id.ToString(), "blobs", part.Id.ToString());
        Task Delete() => discard ? app.DiscardDraftAsync(id, draft.Id) : app.RemoveDraftAttachmentAsync(id, part.Id);
        if (abort)
        {
            using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER FailDelete BEFORE DELETE ON DraftAttachments BEGIN SELECT RAISE(ABORT, 'write failure'); END;";
            cmd.ExecuteNonQuery();
            var error = await Assert.ThrowsAsync<DbUpdateException>(Delete);
            StringAssert.Contains(error.InnerException!.Message, "write failure");
            cmd.CommandText = "DROP TRIGGER FailDelete";
            cmd.ExecuteNonQuery();
            // An unrelated SaveChanges must not replay a rolled-back delete.
            await app.SaveDraftAsync(id, new DraftContent([], "unrelated", ""));
        }
        else await Delete();

        await using var reopened = await f.OpenAppAsync();
        var files = await reopened.ListDraftAttachmentsAsync(id, draft.Id);
        Assert.AreEqual(!discard || abort, (await reopened.ListDraftsAsync(id)).Any(d => d.Id == draft.Id));
        Assert.AreEqual(abort, files.Any());
        Assert.AreEqual(abort, File.Exists(path));
        if (abort)
        {
            await reopened.SendAsync(id, draft.Id);
            await reopened.SendNowAsync(id);
            CollectionAssert.AreEqual(new byte[] { 1, 3, 5 }, f.Smtp.Submitted.Single().Attachments.Single().Content);
        }
        Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("discard")]
    [DataRow("outbox")]
    public async Task Deferred_cleanup_survives_reopen_and_preserves_transferred_files(string operation)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(ValidDraft())).Id;
        var content = new DraftContent(["to@example.invalid"], "s", "body");
        var first = await app.SaveDraftAsync(id, content);
        var removed = await app.AddDraftAttachmentAsync(id, first.Id, "remove", "text/plain", [1]);
        if (operation == "outbox") await app.SendAsync(id, first.Id);
        var queued = (await app.ListOutboxAsync(id)).SingleOrDefault();
        var second = await app.SaveDraftAsync(id, content);
        var retained = await app.AddDraftAttachmentAsync(id, second.Id, "keep", "text/plain", [2]);
        string FilePath(Guid part) => Path.Combine(f.AppDataDirectory, "accounts", id.ToString(), "blobs", part.ToString());
        // Simulate an interrupted journal while the second file changes owners.
        using (var journal = new SyncBlobJournal(f.AppDataDirectory, id))
        {
            journal.Retire([Path.GetRelativePath(f.AppDataDirectory, FilePath(retained.Id))]);
            journal.Flush();
        }
        await app.SendAsync(id, second.Id);
        using (var locked = File.Open(FilePath(removed.Id), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (queued is not null) await app.DiscardOutboxItemAsync(queued);
            else if (operation == "discard") await app.DiscardDraftAsync(id, first.Id);
            else await app.RemoveDraftAttachmentAsync(id, removed.Id);
            Assert.IsEmpty(await app.ListDraftAttachmentsAsync(id, first.Id));
            if (OperatingSystem.IsWindows()) Assert.IsTrue(File.Exists(FilePath(removed.Id)));
        }
        await using var reopened = await f.OpenAppAsync();
        Assert.IsFalse(File.Exists(FilePath(removed.Id)));
        Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
        await reopened.SendNowAsync(id);
        CollectionAssert.AreEqual(new byte[] { 2 }, f.Smtp.Submitted.Single().Attachments.Single().Content);
    }

    private sealed class LostCommitResult : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            Armed ? Task.FromException(new IOException("lost commit result")) : Task.CompletedTask;
    }

    [TestMethod]
    [DataRow("add")]
    [DataRow("forward")]
    [DataRow("remove")]
    [DataRow("discard")]
    [DataRow("outbox")]
    public async Task Ambiguous_commit_reconciles_files_with_durable_draft_state(string action)
    {
        using var f = new CoreAppFixture();
        var fault = new LostCommitResult();
        await using var app = await f.OpenAppAsync(fault);
        var id = (await app.AddManualAccountAsync(ValidDraft())).Id;
        var content = new DraftContent(["to@example.invalid"], "subject", "body");
        Guid draftId = default, messageId = default;
        if (action == "forward")
        {
            f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 11 });
            f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "s", "a@example.invalid", DateTimeOffset.UnixEpoch, true, "b")
                { Attachments = [new RemoteAttachment("part.bin", "application/octet-stream", [7, 8])] });
            await app.SyncNowAsync(id);
            messageId = (await app.ListUnifiedInboxAsync()).Single().Id;
        }
        else draftId = (await app.SaveDraftAsync(id, content)).Id;
        Task<DraftAttachmentInfo> Add() => app.AddDraftAttachmentAsync(id, draftId, "part.bin", "application/octet-stream", [7, 8]);
        var file = action is "remove" or "discard" or "outbox" ? await Add() : null;
        if (action == "outbox") await app.SendAsync(id, draftId);
        var queued = (await app.ListOutboxAsync(id)).SingleOrDefault();
        fault.Armed = true;
        var failure = await Assert.ThrowsAsync<IOException>(() => action switch
        {
            "add" => Add(),
            "outbox" => app.DiscardOutboxItemAsync(queued!),
            "forward" => app.StartForwardAsync(id, messageId),
            "remove" => app.RemoveDraftAttachmentAsync(id, file!.Id),
            _ => app.DiscardDraftAsync(id, draftId),
        });
        Assert.AreEqual("lost commit result", failure.Message);
        await using var reopened = await f.OpenAppAsync();
        Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
        if (file is not null)
        {
            Assert.IsFalse(File.Exists(Path.Combine(f.AppDataDirectory, "accounts", id.ToString(), "blobs", file.Id.ToString())));
            Assert.IsEmpty(await reopened.ListDraftAttachmentsAsync(id, draftId));
            return;
        }
        var saved = (await reopened.ListDraftsAsync(id)).Single();
        await reopened.SaveDraftIfUnchangedAsync(saved, content);
        await reopened.SendAsync(id, saved.Id);
        await reopened.SendNowAsync(id);
        Assert.HasCount(1, f.Smtp.Submitted);
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, f.Smtp.Submitted.Single().Attachments.Single().Content);
    }

    private static ManualAccountDraft ValidDraft() =>
        new(
            DisplayName: "Personal",
            EmailAddress: "alice@example.com",
            ImapHost: "imap.example.com",
            ImapPort: 993,
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            Password: "s3cret-password");
}
