namespace Mailtide.Core.Tests;

[TestClass]
public sealed class AttachmentSelectionTests
{
    private static readonly SyntheticMailbox Mailbox = new(1229, "A");
    private static readonly DraftContent Body = new(["to@example.invalid"], "files", "body");

    [TestMethod]
    [DataRow("release")]
    [DataRow("cancel")]
    [DataRow("shutdown")]
    [DataRow("remove")]
    public async Task A_selection_holds_its_lease_through_the_last_stream_even_if_the_owner_leaves(string command)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(Mailbox.Login)).Id;
        var b = (await app.AddManualAccountAsync(new SyntheticMailbox(1229, "B").Login)).Id;
        var draft = await app.SaveDraftAsync(a, Body);
        await using var other = await f.OpenAppAsync();
        var peer = await other.SaveDraftAsync(b, Body);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        using var first = new MemoryStream(Mailbox.Payload(1));
        using var second = new MemoryStream(Mailbox.Payload(2));
        using var group = app.BeginDraftAttachmentSelection(a, draft.Id);
        var pending = group.AddAsync(
        [
            new("same.pdf", "application/pdf", _ => Task.FromResult<Stream>(first)),
            new("same.pdf", "application/pdf", async _ =>
            {
                reached.TrySetResult();
                await resume.Task;
                return second;
            }),
        ], cancellationToken: stop.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.IsFalse(first.CanRead);
            await Assert.ThrowsAsync<InvalidOperationException>(() => group.AddAsync([]));
            group.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => group.AddAsync([]));
            Assert.IsEmpty(await other.ListDraftAttachmentsAsync(a, draft.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.SendAsync(a, draft.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.DiscardDraftAsync(a, draft.Id));
            await other.SendAsync(b, peer.Id);
            Assert.HasCount(1, await other.ListOutboxAsync(b));
            if (command == "cancel") stop.Cancel();
            if (command == "shutdown") await app.DisposeAsync();
            if (command == "remove") await other.RemoveAccountAsync(a);
        }
        finally { resume.TrySetResult(); }
        if (command is "shutdown" or "cancel")
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        else if (command == "remove")
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        else Assert.HasCount(2, await pending);
        Assert.IsFalse(second.CanRead);
        await using var check = await f.OpenAppAsync();
        Assert.HasCount(1, await check.ListOutboxAsync(b));
        var current = await check.ReviewDraftAsync(a, draft.Id);
        if (command == "remove") Assert.IsNull(current);
        else
        {
            Assert.IsTrue(current!.FilesIntact);
            Assert.AreEqual(command == "release" ? 2 : 0, current.Attachments.Count);
            using var lease = check.ReserveDraftAttachments(a, draft.Id);
        }
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task The_whole_same_name_selection_commits_or_rolls_back_together(bool committed)
    {
        using var f = new CoreAppFixture();
        var fault = new BlobOwnershipTests.LostTransfer();
        await using var app = await f.OpenAppAsync(fault);
        var a = (await app.AddManualAccountAsync(Mailbox.Login)).Id;
        var draft = await app.SaveDraftAsync(a, Body);
        using (var group = app.BeginDraftAttachmentSelection(a, draft.Id))
        {
            fault.After = committed;
            var files = Enumerable.Range(1, 3).Select(i => new DraftAttachmentSource(
                SyntheticMailbox.FileName, "application/pdf", _ => Task.FromResult<Stream>(new MemoryStream(Mailbox.Payload(i))))).ToArray();
            await Assert.ThrowsAsync<IOException>(() => group.AddAsync(files));
        }
        Assert.AreEqual(1, fault.Faults);
        Assert.HasCount(1, Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
        for (int i = 0; i < 2; i++)
        {
            await using var check = await f.OpenAppAsync();
            var current = (await check.ReviewDraftAsync(a, draft.Id))!;
            Assert.AreEqual(committed ? 3 : 0, current.Attachments.Count);
            Assert.IsTrue(current.FilesIntact);
            StoreAudit.Read(f.AppDataDirectory).RequireClean();
            Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
        }
    }
}
