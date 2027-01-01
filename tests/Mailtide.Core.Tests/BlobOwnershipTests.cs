using System.Data.Common;
using Mailtide.Core.Imap;
using Mailtide.Core.Smtp;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class BlobOwnershipTests
{
    private static readonly SyntheticMailbox A = new(4098, "A");
    private static readonly SyntheticMailbox B = new(4098, "B");
    private static readonly DraftContent Body = new(["dest@example.invalid"], "synthetic", "body");
    internal sealed class LostTransfer : DbTransactionInterceptor
    {
        public bool? After { get; set; }
        public int Faults { get; private set; }

        private void Stop(bool committed)
        {
            if (After != committed) return;
            After = null;
            Faults++;
            throw new IOException("Injected transfer result.");
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Stop(false);
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Stop(true);
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task An_interrupted_transfer_keeps_the_exact_file_regardless_of_the_final_owner(bool restore, bool after)
    {
        using var f = new CoreAppFixture();
        var failure = new LostTransfer();
        var root = f.AppDataDirectory;
        await using var app = await f.OpenAppAsync(failure);
        var id = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        var (draft, file) = await AddAsync(app, id, A.Payload(3));
        var (_, other) = await AddAsync(app, b, B.Payload(3));
        if (restore)
        {
            await app.SendAsync(id, draft);
            f.Smtp.FailWith = new SmtpProtocolException("test refusal");
            await app.SendNowAsync(id);
            Assert.AreEqual(OutboxItemState.Failed, (await app.ListOutboxAsync(id)).Single().State);
        }
        // Simulate a flushed prior journal, a known abandoned candidate, a
        // foreign ID and an interrupted final entry. Do not infer the tail.
        var abandoned = Guid.NewGuid();
        var disk = Path.Combine(Folder(root, id), abandoned.ToString());
        File.WriteAllBytes(disk, [8]);
        var prior = Path.Combine(root, $".sync-{id:N}-{Guid.NewGuid():N}.journal");
        File.WriteAllBytes(prior, [.. file.ToByteArray(), .. abandoned.ToByteArray(), .. other.ToByteArray(), 1, 2, 3]);
        failure.After = after;
        try
        {
            if (restore) await app.EditFailedOutboxItemAsync(id, (await app.ListOutboxAsync(id)).Single().Id);
            else await app.SendAsync(id, draft);
            Assert.IsTrue(after, "A pre-commit failure must never be reported as a successful transfer.");
        }
        catch (IOException ex) { Assert.AreEqual("Injected transfer result.", ex.Message); }
        Assert.AreEqual(1, failure.Faults);
        await app.SetPreferenceAsync("unrelated", "save");
        bool isDraft = restore == after;
        for (int i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.IsFalse(File.Exists(prior));
            Assert.IsFalse(File.Exists(disk));
            var audit = StoreAudit.Read(root);
            audit.RequireClean();
            Assert.HasCount(2, audit.References);
            Assert.AreEqual(isDraft ? "draft" : "outbox", audit.References.Single(r => r.Account == id).Owner);
            Assert.HasCount(isDraft ? 1 : 0, await reopened.ListDraftsAsync(id));
            Assert.HasCount(isDraft ? 0 : 1, await reopened.ListOutboxAsync(id));
            CollectionAssert.AreEqual(A.Payload(3), File.ReadAllBytes(Path.Combine(Folder(root, id), file.ToString())));
            CollectionAssert.AreEqual(B.Payload(3), File.ReadAllBytes(Path.Combine(Folder(root, b), other.ToString())));
            SyntheticEvidence.Write("transfer", new { restore, after, reopen = i + 1, audit });
        }
    }

    [TestMethod]
    public async Task A_completed_account_removal_cannot_leave_an_unrecoverable_candidate_journal()
    {
        using var f = new CoreAppFixture();
        var root = f.AppDataDirectory;
        await using var app = await f.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(A.Login)).Id;
        var (_, file) = await AddAsync(app, id, A.Payload(1));
        var pending = Path.Combine(root, $".sync-{id:N}-{Guid.NewGuid():N}.journal");
        File.WriteAllBytes(pending, file.ToByteArray());
        await app.RemoveAccountAsync(id);
        for (var i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.IsFalse(File.Exists(pending));
            StoreAudit.Read(root).RequireClean();
        }
    }

    private static string Folder(string root, Guid id) => Path.Combine(root, "accounts", id.ToString(), "blobs");

    private static async Task<(Guid Draft, Guid Attachment)> AddAsync(MailtideApp app, Guid account, byte[] data)
    {
        var draft = await app.SaveDraftAsync(account, Body);
        var part = await app.AddDraftAttachmentAsync(account, draft.Id, SyntheticMailbox.FileName, "application/pdf", data);
        return (draft.Id, part.Id);
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("discard")]
    [DataRow("outbox")]
    [DataRow("accepted")]
    [DataRow("sync")]
    [DataRow("many")]
    public async Task Retiring_one_reference_never_deletes_a_blob_still_owned_by_a_draft(string action)
    {
        using var f = new CoreAppFixture();
        var root = f.AppDataDirectory;
        await using var app = await f.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        var (_, bFile) = await AddAsync(app, b, B.Payload(1));
        Guid original, source;
        if (action is "sync" or "many")
        {
            f.Imap.SeedMailboxes(A.Mailbox);
            var message = A.Messages(A.Target).Last();
            if (action == "many")
                message = message with { Attachments = Enumerable.Range(0, 257)
                    .Select(_ => new RemoteAttachment(SyntheticMailbox.FileName, "application/pdf", A.Payload(1))).ToArray() };
            f.Imap.SeedMessages("INBOX", message);
            await app.SyncNowAsync(id);
            source = (await app.ListUnifiedInboxAsync()).Single().Id;
            var files = await app.ListAttachmentsAsync(id, source);
            Assert.HasCount(action == "many" ? 257 : 1, files);
            original = files[0].Id;
        }
        else (source, original) = await AddAsync(app, id, A.Payload(1));

        // A legacy duplicate reference shares the same actual file, but
        // persists its path using the separator from the other desktop OS.
        var keeper = await app.SaveDraftAsync(id, Body with { Subject = "survivor" });
        using (var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db")))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO DraftAttachments(Id, AccountId, DraftId, FileName, ContentType, BlobRelativePath)
                VALUES ($id, $account, $draft, 'part.pdf', 'application/pdf', $path)
                """;
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("$account", id);
            cmd.Parameters.AddWithValue("$draft", keeper.Id);
            cmd.Parameters.AddWithValue("$path", string.Join(OperatingSystem.IsWindows() ? "/" : "\\",
                "accounts", id.ToString(), "blobs", original.ToString()));
            Assert.AreEqual(1, cmd.ExecuteNonQuery());
        }
        Assert.IsTrue(StoreAudit.Read(root).Issues.Any(x => x.Kind == "duplicate"));
        switch (action)
        {
            case "sync" or "many":
                f.Imap.SeedMessages("INBOX");
                await app.SyncNowAsync(id);
                Assert.IsEmpty(await app.ListUnifiedInboxAsync());
                break;
            case "discard": await app.DiscardDraftAsync(id, source); break;
            case "remove": await app.RemoveDraftAttachmentAsync(id, original); break;
            case "accepted" or "outbox":
                await app.SendAsync(id, source);
                if (action == "accepted") await app.SendNowAsync(id);
                else await app.DiscardOutboxItemAsync((await app.ListOutboxAsync(id)).Single());
                Assert.IsEmpty(await app.ListOutboxAsync(id));
                Assert.HasCount(action == "accepted" ? 1 : 0, f.Smtp.Submitted);
                break;
        }

        for (var i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.HasCount(1, await reopened.ListDraftAttachmentsAsync(id, keeper.Id));
            StoreAudit.Read(root).RequireClean();
            CollectionAssert.AreEqual(A.Payload(1), File.ReadAllBytes(Path.Combine(Folder(root, id), original.ToString())));
            CollectionAssert.AreEqual(B.Payload(1), File.ReadAllBytes(Path.Combine(Folder(root, b), bFile.ToString())));
        }
    }

    [TestMethod]
    public async Task An_accepted_row_keeps_all_referenced_bytes_until_its_own_cleanup_transaction_commits()
    {
        using var f = new CoreAppFixture();
        var root = f.AppDataDirectory;
        await using var app = await f.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(A.Login)).Id;
        var (draft, file) = await AddAsync(app, id, A.Payload(2));
        await app.SendAsync(id, draft);
        using (var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db")))
            UpgradeMatrixTests.Query(db, "CREATE TRIGGER abort_cleanup BEFORE DELETE ON OutboxItems BEGIN SELECT RAISE(ABORT,'stop'); END");
        await app.SendNowAsync(id);
        for (var i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.AreEqual(OutboxItemState.Accepted, (await reopened.ListOutboxAsync(id)).Single().State);
            StoreAudit.Read(root).RequireClean();
            CollectionAssert.AreEqual(A.Payload(2), File.ReadAllBytes(Path.Combine(Folder(root, id), file.ToString())));
        }
        using (var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db")))
            UpgradeMatrixTests.Query(db, "DROP TRIGGER abort_cleanup");
        await app.SendNowAsync(id);
        Assert.IsEmpty(await app.ListOutboxAsync(id));
        Assert.HasCount(1, f.Smtp.Submitted);
        StoreAudit.Read(root).RequireClean();
        Assert.IsEmpty(Directory.GetFiles(Folder(root, id)));
    }
}
