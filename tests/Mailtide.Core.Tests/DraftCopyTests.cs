using System.Security.Cryptography;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed partial class DraftCopyTests
{
    private static readonly SyntheticMailbox A = new(1229, "A");
    private static readonly SyntheticMailbox B = new(1229, "B");
    private static readonly DraftContent Local = new(["to@example.invalid"], "本地", "local")
    {
        CcAddresses = ["cc@example.invalid"], BccAddresses = ["bcc@example.invalid"], BodyHtml = "<p>local</p>",
    };

    [TestMethod]
    public async Task A_reply_keeps_the_reviewed_headers_signature_and_files_while_the_other_account_waits()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages(SyntheticMailbox.Inbox, A.Messages(2));
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        await app.SetAccountSignatureAsync(a, "signature A");
        await app.SetAccountSignatureAsync(b, "signature B");
        await app.SyncNowAsync(a);
        var message = (await app.ListUnifiedInboxAsync()).OrderByDescending(m => m.ReceivedAt).First();
        var reply = await app.StartReplyAsync(a, message.Id);
        StringAssert.Contains(reply.BodyText, "signature A");
        var file = await app.AddDraftAttachmentAsync(a, reply.Id, SyntheticMailbox.FileName, "application/pdf", A.Payload(1));
        var original = await app.ReviewDraftAsync(a, reply.Id);
        Assert.IsNotNull(original);
        string[] to = ["first@example.invalid", "second@example.invalid"];
        var local = Local with { ToAddresses = to, BodyText = "Greetings\n" + reply.BodyText };
        var request = new DraftCopyRequest(original.Draft, original.Attachments, local);
        to[1] = "changed@example.invalid";
        await using var other = await f.OpenAppAsync();
        await other.SaveDraftAsync(a, Local with { BodyText = "other" }, reply.Id);
        await other.AddDraftAttachmentAsync(a, reply.Id, file.FileName, file.ContentType, A.Payload(2));
        f.Imap.SeedMessages(SyntheticMailbox.Inbox, B.Messages(2));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.SecureStorage.BeforeRead = (_, ct) =>
        {
            waiting.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        var sync = app.SyncNowAsync(b);
        DraftSnapshot saved;
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            saved = await app.SaveDraftCopyAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(sync.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await sync;
        }

        Assert.AreNotEqual(reply.Id, saved.Draft.Id);
        for (int i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.IsEmpty(await reopened.ListDraftsAsync(b));
            Assert.HasCount(2, await reopened.ListDraftsAsync(a));
            var source = (await reopened.ReviewDraftAsync(a, reply.Id))!;
            Assert.AreEqual("other", source.Draft.BodyText);
            Assert.HasCount(2, source.Attachments);
            var copy = (await reopened.ReviewDraftAsync(a, saved.Draft.Id))!;
            Assert.IsTrue(source.FilesIntact && copy.FilesIntact);
            Assert.AreEqual(local.BodyText, copy.Draft.BodyText);
            Assert.AreEqual(local.BodyHtml, copy.Draft.BodyHtml);
            Assert.AreEqual(local.Subject, copy.Draft.Subject);
            Assert.AreEqual("<common-2@example.invalid>", copy.Draft.InReplyTo);
            CollectionAssert.AreEqual(new[] { "<common-1@example.invalid>", "<common-2@example.invalid>" },
                copy.Draft.References.ToArray());
            CollectionAssert.AreEqual(new[] { "first@example.invalid", "second@example.invalid" },
                copy.Draft.ToAddresses.ToArray());
            Assert.AreEqual(Local.CcAddresses.Single(), copy.Draft.CcAddresses.Single());
            Assert.AreEqual(Local.BccAddresses.Single(), copy.Draft.BccAddresses.Single());
            var part = copy.Attachments.Single();
            Assert.AreEqual(a, part.AccountId);
            Assert.AreEqual(copy.Draft.Id, part.DraftId);
            Assert.IsFalse(source.Attachments.Any(x => x.Id == part.Id));
            var audit = StoreAudit.Read(f.AppDataDirectory);
            audit.RequireClean();
            var stored = audit.References.Single(r => r.Id == part.Id);
            Assert.AreEqual(copy.Draft.Id, stored.Parent);
            Assert.AreEqual(a, stored.Account);
            Assert.AreEqual(Convert.ToHexString(SHA256.HashData(A.Payload(1))), stored.Digest);
            SyntheticEvidence.Write("copy", new { Reopen = i, Source = reply.Id, Copy = saved.Draft.Id, stored });
        }
    }

    [TestMethod]
    public async Task A_foreign_duplicate_unverifiable_or_corrupt_file_cannot_be_implicitly_adopted()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        var source = await app.SaveDraftAsync(a, Local);
        var other = await app.SaveDraftAsync(b, Local);
        var file = await app.AddDraftAttachmentAsync(a, source.Id, SyntheticMailbox.FileName, "application/pdf", A.Payload(1));
        var foreign = await app.AddDraftAttachmentAsync(b, other.Id, file.FileName, file.ContentType, B.Payload(1));
        Assert.Throws<ArgumentException>(() => new DraftCopyRequest(source, [foreign], Local));
        Assert.Throws<ArgumentException>(() => new DraftCopyRequest(source, [file, file], Local));
        Assert.Throws<ArgumentException>(() => new DraftCopyRequest(source, [file with { DraftId = other.Id }], Local));
        var unknown = new DraftCopyRequest(source, [file with { ContentSha256 = null }], Local);
        var error = await Assert.ThrowsAsync<DraftCopyFileException>(() => app.SaveDraftCopyAsync(unknown,
            (_, _) => throw new AssertFailedException("An unchecked replacement was requested.")));
        Assert.IsFalse(error.CanReselect);
        var path = Path.Combine(f.AppDataDirectory, "accounts", a.ToString(), "blobs", file.Id.ToString());
        File.WriteAllBytes(path, A.Payload(2));
        await Assert.ThrowsAsync<DraftCopyFileException>(() => app.SaveDraftCopyAsync(new(source, [file], Local)));
        Assert.HasCount(1, await app.ListDraftsAsync(a));
        Assert.HasCount(1, await app.ListDraftsAsync(b));
        File.WriteAllBytes(path, A.Payload(1));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }
}
