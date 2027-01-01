using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class DraftReviewTests
{
    [TestMethod]
    public async Task Replacing_an_upgraded_attachment_after_queueing_cannot_send_unreviewed_bytes()
    {
        using var f = new CoreAppFixture();
        using (ReleaseUpgradeTests.Seed(f.AppDataDirectory)) { }
        await using var app = await f.OpenAppAsync();
        var account = (await app.ListAccountsAsync()).Single(a => a.DisplayName == "Unit");
        var id = account.Id;
        await f.SecureStorage.StoreSecretAsync(account.CredentialHandle, Guid.NewGuid().ToString());
        await app.DiscardOutboxItemAsync((await app.ListOutboxAsync(id)).Single());
        var draft = (await app.ListDraftsAsync(id)).Single();
        Assert.IsNull((await app.ListDraftAttachmentsAsync(id, draft.Id)).Single().ContentSha256);

        var reviewed = await app.ReviewDraftAsync(id, draft.Id);
        Assert.IsNotNull(reviewed);
        Assert.IsTrue(reviewed.FilesIntact);
        var file = reviewed.Attachments.Single();
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData("draft"u8)), file.ContentSha256);
        await app.SendAsync(reviewed.Draft, [file.Id]);
        var path = Path.Combine(f.AppDataDirectory, "accounts", id.ToString(), "blobs", file.Id.ToString());
        File.WriteAllText(path, "other");

        await using var sender = await f.OpenAppAsync();
        await sender.SendNowAsync(id);
        Assert.IsEmpty(f.Smtp.Submitted, "Fake SMTP received: " + string.Join(", ",
            f.Smtp.Submitted.Select(m => System.Text.Encoding.UTF8.GetString(m.Attachments.Single().Content))));
        var failed = (await sender.ListOutboxAsync(id)).Single();
        Assert.AreEqual(OutboxItemState.Failed, failed.State);

        File.WriteAllText(path, "draft");
        await sender.RetryOutboxItemAsync(failed);
        await sender.SendNowAsync(id);
        CollectionAssert.AreEqual("draft"u8.ToArray(), f.Smtp.Submitted.Single().Attachments.Single().Content);
        Assert.IsEmpty(await sender.ListOutboxAsync(id));
    }

    [TestMethod]
    public async Task Only_the_first_complete_review_establishes_the_legacy_baseline()
    {
        using var f = new CoreAppFixture();
        using (ReleaseUpgradeTests.Seed(f.AppDataDirectory)) { }
        await using var app = await f.OpenAppAsync();
        var id = (await app.ListAccountsAsync()).Single(a => a.DisplayName == "Unit").Id;
        var draft = (await app.ListDraftsAsync(id)).Single();
        var file = (await app.ListDraftAttachmentsAsync(id, draft.Id)).Single();
        var added = await app.AddDraftAttachmentAsync(id, draft.Id, "extra.txt", "text/plain", [7]);
        string Blob(Guid part) => Path.Combine(f.AppDataDirectory, "accounts", id.ToString(), "blobs", part.ToString());
        File.WriteAllBytes(Blob(added.Id), [8]);
        Assert.IsFalse((await app.ReviewDraftAsync(id, draft.Id))!.FilesIntact);
        Assert.IsNull((await app.ListDraftAttachmentsAsync(id, draft.Id)).Single(a => a.Id == file.Id).ContentSha256);

        // No historical digest can distinguish the initial bytes from a pre-review replacement.
        File.WriteAllText(Blob(file.Id), "other");
        File.WriteAllBytes(Blob(added.Id), [7]);
        var first = (await app.ReviewDraftAsync(id, draft.Id))!;
        Assert.IsTrue(first.FilesIntact);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData("other"u8)),
            first.Attachments.Single(a => a.Id == file.Id).ContentSha256);
        File.WriteAllText(Blob(file.Id), "draft");
        await using var reopened = await f.OpenAppAsync();
        Assert.IsFalse((await reopened.ReviewDraftAsync(id, draft.Id))!.FilesIntact);
    }

    [TestMethod]
    public async Task A_skipped_digest_update_rolls_back_the_entire_review()
    {
        using var f = new CoreAppFixture();
        using var db = ReleaseUpgradeTests.Seed(f.AppDataDirectory);
        await using var app = await f.OpenAppAsync();
        var id = (await app.ListAccountsAsync()).Single(a => a.DisplayName == "Unit").Id;
        var draft = (await app.ListDraftsAsync(id)).Single();
        await app.AddDraftAttachmentAsync(id, draft.Id, "second.txt", "text/plain", [7]);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE DraftAttachments SET ContentSha256=NULL;
            CREATE TRIGGER skip_second BEFORE UPDATE OF ContentSha256 ON DraftAttachments
            WHEN EXISTS (SELECT 1 FROM DraftAttachments WHERE ContentSha256 IS NOT NULL)
            BEGIN SELECT RAISE(IGNORE); END;
            """;
        cmd.ExecuteNonQuery();
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.ReviewDraftAsync(id, draft.Id));
        var files = await app.ListDraftAttachmentsAsync(id, draft.Id);
        Assert.HasCount(2, files);
        Assert.IsTrue(files.All(a => a.ContentSha256 is null));
    }

    [TestMethod]
    [DataRow("UPDATE Drafts SET Subject='edited'", null)]
    [DataRow("UPDATE DraftAttachments SET ContentId='changed'", null)]
    [DataRow("UPDATE DraftAttachments SET BlobRelativePath=BlobRelativePath || '.changed'", null)]
    [DataRow("UPDATE DraftAttachments SET ContentSha256='different'", "different")]
    public async Task A_stale_review_cannot_write_over_a_concurrent_change(string edit, string? expectedDigest)
    {
        using var f = new CoreAppFixture();
        using var db = ReleaseUpgradeTests.Seed(f.AppDataDirectory);
        var peer = new BeforeReviewWrite();
        await using var app = await f.OpenAppAsync(peer);
        var id = (await app.ListAccountsAsync()).Single(a => a.DisplayName == "Unit").Id;
        var draft = (await app.ListDraftsAsync(id)).Single();
        peer.Edit = () =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = edit;
            Assert.AreEqual(1, cmd.ExecuteNonQuery());
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.ReviewDraftAsync(id, draft.Id));
        Assert.IsNull(peer.Edit);
        Assert.AreEqual(expectedDigest, (await app.ListDraftAttachmentsAsync(id, draft.Id)).Single().ContentSha256);
    }

    private sealed class BeforeReviewWrite : DbTransactionInterceptor
    {
        public Action? Edit { get; set; }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Edit?.Invoke();
            Edit = null;
            return ValueTask.FromResult(result);
        }
    }

    [TestMethod]
    public async Task The_review_manifest_is_account_scoped_and_keeps_the_digest_of_the_bytes_actually_reviewed()
    {
        using var f = new CoreAppFixture();
        using (ReleaseUpgradeTests.Seed(f.AppDataDirectory)) { }
        await using var app = await f.OpenAppAsync();
        var accounts = await app.ListAccountsAsync();
        var id = accounts.Single(a => a.DisplayName == "Unit").Id;
        var second = accounts.Single(a => a.Id != id).Id;
        var draft = (await app.ListDraftsAsync(id)).Single();
        var first = await app.ReviewDraftAsync(id, draft.Id);
        Assert.IsNotNull(first);
        Assert.IsTrue(first.FilesIntact);
        var part = first.Attachments.Single();
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData("draft"u8)), part.ContentSha256);
        Assert.IsNull(await app.ReviewDraftAsync(second, draft.Id));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => app.ReviewDraftAsync(id, draft.Id, stop.Token));

        await using var other = await f.OpenAppAsync();
        var added = await other.AddDraftAttachmentAsync(id, draft.Id, part.FileName, part.ContentType, [7, 1, 9]);
        var path = Path.Combine(f.AppDataDirectory, "accounts", id.ToString(), "blobs", added.Id.ToString());
        Assert.HasCount(1, first.Attachments);
        var current = await app.ReviewDraftAsync(id, draft.Id);
        Assert.IsNotNull(current);
        Assert.IsTrue(current.FilesIntact);
        Assert.HasCount(2, current.Attachments);
        File.WriteAllBytes(path, [0, 0, 9]);
        var changed = await app.ReviewDraftAsync(id, draft.Id);
        Assert.IsNotNull(changed);
        Assert.IsFalse(changed.FilesIntact);
        Assert.AreEqual(added, changed.Attachments.Single(x => x.Id == added.Id));
        await other.RemoveDraftAttachmentAsync(id, added.Id);
        await using var reopened = await f.OpenAppAsync();
        CollectionAssert.AreEqual(first.Attachments.ToArray(), (await reopened.ReviewDraftAsync(id, draft.Id))!.Attachments.ToArray());
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }
}
