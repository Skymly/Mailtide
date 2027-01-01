using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

public sealed partial class DraftCopyTests
{
    private static async Task<(DraftInfo Source, DraftCopyRequest Request)> CreateRequestAsync(MailtideApp app)
    {
        var account = (await app.AddManualAccountAsync(A.Login)).Id;
        var source = await app.SaveDraftAsync(account, Local with { BodyText = "original" });
        var parts = new List<DraftAttachmentInfo>();
        for (int i = 1; i <= 2; i++)
            parts.Add(await app.AddDraftAttachmentAsync(account, source.Id, SyntheticMailbox.FileName,
                "application/pdf", A.Payload(i)));
        return (source, new DraftCopyRequest(source, parts, Local));
    }

    private sealed class ReadFailure(BlobOwnershipTests.LostTransfer outcome) : DbCommandInterceptor
    {
        public bool Broken { get; set; } = true;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (outcome.Faults > 0 && Broken) throw new IOException("Cannot check result yet.");
            return ValueTask.FromResult(result);
        }
    }

    [TestMethod]
    [DataRow("committed")]
    [DataRow("aborted")]
    [DataRow("altered")]
    public async Task Even_a_second_fault_on_the_readback_never_reissues_the_insert(string state)
    {
        using var f = new CoreAppFixture();
        var fault = new BlobOwnershipTests.LostTransfer();
        var failure = new ReadFailure(fault);
        await using var app = await f.OpenAppAsync(fault, failure);
        var (source, request) = await CreateRequestAsync(app);
        fault.After = state != "aborted";
        await Assert.ThrowsAsync<DraftCopyCheckException>(() => app.SaveDraftCopyAsync(request));
        await Assert.ThrowsAsync<DraftCopyCheckException>(() => app.SaveDraftCopyAsync(request));
        await using var other = await f.OpenAppAsync();
        if (state == "altered")
        {
            var file = (await other.ListDraftAttachmentsAsync(source.AccountId, request.Id)).First();
            await other.RemoveDraftAttachmentAsync(source.AccountId, file.Id);
            await other.AddDraftAttachmentAsync(source.AccountId, request.Id, file.FileName, file.ContentType, B.Payload(4));
        }
        failure.Broken = false;
        var retry = app.SaveDraftCopyAsync(request, (_, _) => throw new AssertFailedException("Repeated file read."));
        if (state == "committed") Assert.AreEqual(request.Id, (await retry).Draft.Id);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => retry);
        Assert.AreEqual(state == "aborted" ? 1 : 2, (await other.ListDraftsAsync(source.AccountId)).Count);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task The_writer_checks_the_persisted_copy_after_losing_the_commit_result(bool after)
    {
        using var f = new CoreAppFixture();
        var fault = new BlobOwnershipTests.LostTransfer();
        await using var app = await f.OpenAppAsync(fault);
        var (source, request) = await CreateRequestAsync(app);
        fault.After = after;
        if (after)
        {
            var saved = await app.SaveDraftCopyAsync(request);
            Assert.AreEqual(request.Id, saved.Draft.Id);
            Assert.AreEqual(Local.BodyText, saved.Draft.BodyText);
            Assert.HasCount(2, saved.Attachments);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => app.SaveDraftCopyAsync(request));
        }
        Assert.AreEqual(1, fault.Faults);
        var journals = Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal");
        Assert.HasCount(1, journals);
        Assert.AreEqual(32L, new FileInfo(journals[0]).Length);
        for (int pass = 0; pass < 2; pass++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
            var current = (await reopened.ReviewDraftAsync(source.AccountId, source.Id))!;
            Assert.IsTrue(current.FilesIntact);
            Assert.AreEqual("original", current.Draft.BodyText);
            var copy = await reopened.ReviewDraftAsync(source.AccountId, request.Id);
            Assert.AreEqual(after, copy is not null);
            var audit = StoreAudit.Read(f.AppDataDirectory);
            audit.RequireClean();
            Assert.AreEqual(after ? 4 : 2, audit.Files.Count);
            if (after)
            {
                Assert.IsTrue(copy!.FilesIntact);
                CollectionAssert.AreEquivalent(current.Attachments.Select(x => x.ContentSha256).ToArray(),
                    copy.Attachments.Select(x => x.ContentSha256).ToArray());
            }
            SyntheticEvidence.Write("copy-commit", new { after, pass, JournalsBefore = journals.Length,
                Original = source.Id, Destination = request.Id, audit.References });
        }
    }

    [TestMethod]
    public async Task Simultaneous_and_delayed_repeats_may_only_adopt_an_unchanged_existing_copy()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var (source, request) = await CreateRequestAsync(app);
        await using var other = await f.OpenAppAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        async Task<Stream?> Read(DraftAttachmentInfo file, CancellationToken ct)
        {
            Interlocked.Increment(ref reads);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return null;
        }
        var first = app.SaveDraftCopyAsync(request, Read);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = other.SaveDraftCopyAsync(request, Read);
        release.TrySetResult();
        var results = await Task.WhenAll(first, second);
        Assert.AreEqual(2, reads);
        Assert.AreEqual(results[0].Draft.Id, results[1].Draft.Id);
        Assert.HasCount(2, await app.ListDraftsAsync(source.AccountId));
        await other.SaveDraftAsync(source.AccountId, Local with { BodyText = "newer" }, request.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SaveDraftCopyAsync(request));
        await other.DiscardDraftAsync(source.AccountId, request.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SaveDraftCopyAsync(request));
        Assert.HasCount(1, await app.ListDraftsAsync(source.AccountId));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("read")]
    [DataRow("remove")]
    public async Task Failure_on_the_second_part_cannot_publish_a_partial_copy_or_recreate_an_account(string stage)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var (source, request) = await CreateRequestAsync(app);
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        var peer = await app.SaveDraftAsync(b, Local);
        await app.AddDraftAttachmentAsync(b, peer.Id, SyntheticMailbox.FileName, "application/pdf", B.Payload(1));
        await using var other = await f.OpenAppAsync();
        using var stop = new CancellationTokenSource();
        var first = new MemoryStream(A.Payload(1));
        int reads = 0;
        async Task<Stream?> Read(DraftAttachmentInfo file, CancellationToken ct)
        {
            if (++reads == 1) return first;
            Assert.IsFalse(first.CanRead);
            Assert.HasCount(1, await other.ListDraftsAsync(source.AccountId));
            Assert.HasCount(1, Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
            if (stage == "cancel")
            {
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            if (stage == "read") throw new IOException("synthetic failure");
            await other.RemoveAccountAsync(source.AccountId);
            return new MemoryStream(A.Payload(2));
        }
        var pending = app.SaveDraftCopyAsync(request, Read, stop.Token);
        if (stage == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.AreEqual(2, reads);
        for (int pass = 0; pass < 2; pass++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
            Assert.IsTrue((await reopened.ReviewDraftAsync(b, peer.Id))!.FilesIntact);
            Assert.IsNull(await reopened.ReviewDraftAsync(source.AccountId, request.Id));
            if (stage == "remove")
            {
                Assert.HasCount(1, await reopened.ListAccountsAsync());
                Assert.IsFalse(Directory.Exists(Path.Combine(f.AppDataDirectory, "accounts", source.AccountId.ToString())));
            }
            else Assert.IsTrue((await reopened.ReviewDraftAsync(source.AccountId, source.Id))!.FilesIntact);
            StoreAudit.Read(f.AppDataDirectory).RequireClean();
        }
    }
}
