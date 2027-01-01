using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class PartitionRecoveryTests
{
    private static readonly SyntheticMailbox A = new(4098, "A");
    private static readonly SyntheticMailbox B = new(4098, "B");
    private static readonly DraftContent Body = new(["dest@example.invalid"], "synthetic", "body");

    private static string Folder(string root, Guid account) =>
        Path.Combine(root, "accounts", account.ToString(), "blobs");

    private static string Blob(string root, Guid account, Guid file) =>
        Path.Combine(Folder(root, account), file.ToString());

    [TestMethod]
    public async Task Recovery_respects_an_active_writer_then_two_openers_reconcile_only_the_abandoned_candidate()
    {
        const string test = nameof(Recovery_respects_an_active_writer_then_two_openers_reconcile_only_the_abandoned_candidate);
        static Task<MailtideApp> OpenAsync(string store) =>
            MailtideApp.OpenAsync(store, new FakeSecureStorage(), new FakeOAuthClient(),
                new FakeImapClientFactory(), new FakeSmtpClientFactory());

        if (ProcessJob.Current<PartitionRecoveryTests>(test) is { } job)
        {
            if (job.Action == "owner")
            {
                var ids = File.ReadAllLines(Path.Combine(job.Root, "ids")).Select(Guid.Parse).ToArray();
                using var journal = new SyncBlobJournal(job.Store, ids[0]);
                var candidate = journal.Allocate();
                journal.Retire([AttachmentBlob.RelativePath(ids[0], ids[1]), AttachmentBlob.RelativePath(ids[1], ids[2])]);
                journal.Flush();
                File.WriteAllBytes(Blob(job.Store, ids[0], candidate), [88]);
                File.WriteAllText(Path.Combine(job.Root, "candidate"), candidate.ToString());
                await job.PauseAsync();
                return;
            }

            await job.PauseAsync();
            await using var opened = await OpenAsync(job.Store);
            Assert.HasCount(2, await opened.ListAccountsAsync());
            return;
        }

        using var ws = new ProcessWorkspace();
        await using var app = await OpenAsync(ws.Store);
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        var draft = await app.SaveDraftAsync(a, Body);
        var live = (await app.AddDraftAttachmentAsync(a, draft.Id, "t", "text/plain", A.Payload(4))).Id;
        var fileB = (await app.AddDraftAttachmentAsync(b, (await app.SaveDraftAsync(b, Body)).Id,
            "t", "text/plain", B.Payload(4))).Id;
        File.WriteAllLines(Path.Combine(ws.Root, "ids"), [a.ToString(), live.ToString(), fileB.ToString()]);
        var sentinel = Path.Combine(Folder(ws.Store, a), "unrelated.txt");
        File.WriteAllText(sentinel, "unregistered");

        await using var owner = ws.Start<PartitionRecoveryTests>(test, "owner");
        await owner.WaitAtBarrierAsync();
        string abandoned = Blob(ws.Store, a, Guid.Parse(File.ReadAllText(Path.Combine(ws.Root, "candidate"))));
        var log = Directory.EnumerateFiles(ws.Store, ".sync-*.journal").Single();
        await using (var other = await OpenAsync(ws.Store))
        {
            Assert.IsTrue(File.Exists(abandoned));
            Assert.IsTrue(File.Exists(log));
            await other.SendAsync(a, draft.Id);
        }
        Assert.IsFalse(owner.HasExited);
        await owner.FinishAsync(interrupt: true);
        using (var reader = File.Open(abandoned, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await using var contended = await OpenAsync(ws.Store);
            if (OperatingSystem.IsWindows())
            {
                Assert.IsTrue(File.Exists(log));
                Assert.IsTrue(File.Exists(abandoned));
            }
            Assert.AreEqual(88, reader.ReadByte());
        }

        await using var first = ws.Start<PartitionRecoveryTests>(test, "first");
        await using var second = ws.Start<PartitionRecoveryTests>(test, "second");
        await Task.WhenAll(first.WaitAtBarrierAsync(), second.WaitAtBarrierAsync());
        await Task.WhenAll(first.FinishAsync(), second.FinishAsync());
        Assert.IsFalse(File.Exists(log));
        Assert.IsFalse(File.Exists(abandoned));
        for (var i = 0; i < 2; i++)
        {
            await using var check = await OpenAsync(ws.Store);
            Assert.HasCount(1, await check.ListOutboxAsync(a));
            Assert.HasCount(1, await check.ListDraftsAsync(b));
            CollectionAssert.AreEqual(A.Payload(4), File.ReadAllBytes(Blob(ws.Store, a, live)));
            CollectionAssert.AreEqual(B.Payload(4), File.ReadAllBytes(Blob(ws.Store, b, fileB)));
            Assert.AreEqual("unregistered", File.ReadAllText(sentinel));
            var audit = StoreAudit.Read(ws.Store);
            Assert.HasCount(2, audit.References);
            Assert.AreEqual(new StoreAudit.Issue("unreferenced", $"accounts/{a:D}/blobs/unrelated.txt"),
                audit.Issues.Single(), "The deliberately unregistered sentinel must survive and be reported.");
            SyntheticEvidence.Write("recovery", new { reopen = i + 1, audit });
        }
    }

    [TestMethod]
    public async Task A_file_open_in_an_external_reader_survives_its_last_reference_until_the_handle_is_closed()
    {
        const string test = nameof(A_file_open_in_an_external_reader_survives_its_last_reference_until_the_handle_is_closed);
        if (ProcessJob.Current<PartitionRecoveryTests>(test) is { } job)
        {
            var ids = File.ReadAllLines(Path.Combine(job.Root, "ids")).Select(Guid.Parse).ToArray();
            using var input = File.Open(Blob(job.Store, ids[0], ids[1]), FileMode.Open, FileAccess.Read, FileShare.Read);
            await job.PauseAsync();
            var content = new byte[input.Length];
            input.ReadExactly(content);
            CollectionAssert.AreEqual(A.Payload(2), content);
            return;
        }

        using var ws = new ProcessWorkspace();
        var storage = new FakeSecureStorage();
        Task<MailtideApp> OpenAsync() => MailtideApp.OpenAsync(ws.Store, storage, new FakeOAuthClient(),
            new FakeImapClientFactory(), new FakeSmtpClientFactory());
        await using var app = await OpenAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        var draft = await app.SaveDraftAsync(a, Body);
        var file = (await app.AddDraftAttachmentAsync(a, draft.Id, "t", "text/plain", A.Payload(2))).Id;
        File.WriteAllLines(Path.Combine(ws.Root, "ids"), [a.ToString(), file.ToString()]);
        await using var reader = ws.Start<PartitionRecoveryTests>(test, "reader");
        await reader.WaitAtBarrierAsync();
        await app.DiscardDraftAsync(a, draft.Id);
        await using (var before = await OpenAsync())
        {
            Assert.IsEmpty(await before.ListDraftsAsync(a));
            if (OperatingSystem.IsWindows())
            {
                Assert.HasCount(1, Directory.EnumerateFiles(ws.Store, ".sync-*.journal").ToArray());
                Assert.IsTrue(File.Exists(Blob(ws.Store, a, file)));
            }
        }
        await reader.FinishAsync();
        for (var i = 0; i < 2; i++)
        {
            await using var check = await OpenAsync();
            Assert.IsFalse(File.Exists(Blob(ws.Store, a, file)));
            StoreAudit.Read(ws.Store).RequireClean();
        }
    }

    [TestMethod]
    public async Task Discard_never_uses_a_corrupt_row_as_a_deletion_path()
    {
        using var f = new CoreAppFixture();
        string root = f.AppDataDirectory;
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        var fileB = (await app.AddDraftAttachmentAsync(b, (await app.SaveDraftAsync(b, Body)).Id,
            "t", "text/plain", B.Payload(5))).Id;
        var draft = await app.SaveDraftAsync(a, Body);
        var unknown = Path.Combine(root, "unrelated.txt");
        File.WriteAllBytes(unknown, [3]);
        var foreign = AttachmentBlob.RelativePath(b, fileB);
        string[] invalid = [foreign, foreign.Replace('\\', '/'), Blob(root, b, fileB),
            Path.Combine("accounts", a.ToString(), "..", "..", foreign), "unrelated.txt",
            $"accounts/{a:D}\\blobs/{fileB:D}", "accounts/../unrelated.txt"];
        using (var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db")))
        foreach (var path in invalid)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DraftAttachments(Id, AccountId, DraftId, FileName, ContentType, BlobRelativePath)
                VALUES ($id, $account, $draft, 't', 'text/plain', $path)
                """;
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("$account", a);
            cmd.Parameters.AddWithValue("$draft", draft.Id);
            cmd.Parameters.AddWithValue("$path", path);
            Assert.AreEqual(1, cmd.ExecuteNonQuery());
        }
        Assert.HasCount(invalid.Length, await app.ListDraftAttachmentsAsync(a, draft.Id));
        await app.DiscardDraftAsync(a, draft.Id);
        for (var i = 0; i < 2; i++)
        {
            await using var check = await f.OpenAppAsync();
            Assert.IsEmpty(await check.ListDraftsAsync(a));
            StoreAudit.Read(root).RequireClean();
            CollectionAssert.AreEqual(B.Payload(5), File.ReadAllBytes(Blob(root, b, fileB)));
            CollectionAssert.AreEqual(new byte[] { 3 }, File.ReadAllBytes(unknown));
        }
    }

    [TestMethod]
    [DataRow("read")]
    [DataRow("recover")]
    [DataRow("write")]
    [DataRow("journal")]
    [DataRow("marker")]
    [DataRow("draft-reservation")]
    [DataRow("account")]
    [DataRow("database")]
    public async Task Attachment_operations_cannot_follow_a_redirected_partition(string operation)
    {
        using var f = new CoreAppFixture();
        string root = f.AppDataDirectory;
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(B.Login)).Id;
        var fileB = (await app.AddDraftAttachmentAsync(b, (await app.SaveDraftAsync(b, Body)).Id,
            "t", "text/plain", B.Payload(5))).Id;
        string pathB = Blob(root, b, fileB);
        var foreign = AttachmentBlob.RelativePath(b, fileB);
        Assert.Throws<InvalidDataException>(() => AttachmentBlob.ResolvePath(root, a, foreign));
        Assert.Throws<InvalidDataException>(() => AttachmentBlob.ResolvePath(root, a,
            Path.Combine("accounts", a.ToString(), "..", "..", foreign)));
        Directory.CreateDirectory(Path.GetDirectoryName(Folder(root, a))!);

        // Link creation may be restricted on Windows build agents. In that case
        // the canonical and cross-account path checks above still run.
        bool Link(string link, string destination, bool directory)
        {
            try
            {
                if (directory) Directory.CreateSymbolicLink(link, destination);
                else File.CreateSymbolicLink(link, destination);
                SyntheticEvidence.Write("links", new { operation, supported = true });
                return true;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 5 or 1314
                && Environment.GetEnvironmentVariable("MAILTIDE_DAILY_LINKS") != "1")
            {
                SyntheticEvidence.Write("links", new { operation, supported = false });
                return false;
            }
        }

        if (operation == "read")
        {
            f.Imap.SeedMailboxes(new RemoteMailbox("Inbox", "INBOX", MailboxRole.Inbox));
            f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "same", "a@example.invalid",
                DateTimeOffset.UnixEpoch, false, "body")
            {
                Attachments = [new("t", "text/plain", A.Payload(5))],
            });
            await app.SyncNowAsync(a);
            var message = (await app.ListUnifiedInboxAsync()).Single();
            var attachment = (await app.ListAttachmentsAsync(a, message.Id)).Single();
            var pathA = Blob(root, a, attachment.Id);
            File.Delete(pathA);
            if (!Link(pathA, pathB, false)) return;
            await Assert.ThrowsAsync<IOException>(() => app.OpenAttachmentAsync(a, attachment.Id));
        }
        else if (operation is "account" or "database")
        {
            using var other = new CoreAppFixture();
            Directory.CreateDirectory(other.AppDataDirectory);
            if (operation == "database")
            {
                if (!Link(Path.Combine(other.AppDataDirectory, "mailtide.db"), Path.Combine(root, "mailtide.db"), false))
                    return;
                await Assert.ThrowsAsync<IOException>(async () => { await using var opened = await other.OpenAppAsync(); });
            }
            else
            {
                await using var opened = await other.OpenAppAsync();
                if (!Link(Path.Combine(other.AppDataDirectory, "accounts"), Folder(root, b), true)) return;
                await Assert.ThrowsAsync<IOException>(() => opened.AddManualAccountAsync(A.Login));
                Assert.IsEmpty(await opened.ListAccountsAsync());
                Assert.IsEmpty(Directory.EnumerateDirectories(Folder(root, b)));
            }
        }
        else if (operation == "draft-reservation")
        {
            var draft = await app.SaveDraftAsync(a, Body);
            var reservation = Path.Combine(root, $".attach-{a:N}-{draft.Id:N}.lock");
            if (!Link(reservation, pathB, false)) return;
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendAsync(a, draft.Id));
            Assert.HasCount(1, await app.ListDraftsAsync(a));
            Assert.IsEmpty(await app.ListOutboxAsync(a));
            Assert.IsTrue(File.Exists(reservation));
            File.Delete(reservation);
            await app.SendAsync(a, draft.Id);
            Assert.HasCount(1, await app.ListOutboxAsync(a));
        }
        else if (operation == "marker")
        {
            var marker = Path.Combine(root, $".partition-{a:N}.lock");
            if (!Link(marker, pathB, false)) return;
            await Assert.ThrowsAsync<IOException>(() => app.RemoveAccountAsync(a));
            Assert.HasCount(2, await app.ListAccountsAsync());
            var handle = (await app.ListAccountsAsync()).Single(x => x.Id == a).CredentialHandle;
            Assert.AreEqual(A.Login.Password, await f.SecureStorage.RetrieveSecretAsync(handle));
            File.Delete(marker);
            await app.RemoveAccountAsync(a);
        }
        else if (operation == "journal")
        {
            Directory.CreateDirectory(Folder(root, a));
            var retained = Blob(root, a, fileB);
            File.WriteAllBytes(retained, [7]);
            var unrelated = Path.Combine(root, "unrelated");
            File.WriteAllBytes(unrelated, fileB.ToByteArray());
            var journal = Path.Combine(root, $".sync-{a:N}-{Guid.NewGuid():N}.journal");
            if (!Link(journal, unrelated, false)) return;
            await using var reopened = await f.OpenAppAsync();
            Assert.IsTrue(File.Exists(retained));
            Assert.IsTrue(File.Exists(journal));
        }
        else
        {
            if (!Link(Folder(root, a), Folder(root, b), true)) return;
            if (operation == "write")
            {
                var draft = await app.SaveDraftAsync(a, Body);
                await Assert.ThrowsAsync<IOException>(() =>
                    app.AddDraftAttachmentAsync(a, draft.Id, "t", "text/plain", A.Payload(5)));
                Assert.IsEmpty(await app.ListDraftAttachmentsAsync(a, draft.Id));
            }
            else
            {
                var journal = Path.Combine(root, $".sync-{a:N}-{Guid.NewGuid():N}.journal");
                File.WriteAllBytes(journal, fileB.ToByteArray());
                await using var reopened = await f.OpenAppAsync();
                Assert.IsTrue(File.Exists(journal));
            }
            Directory.Delete(Folder(root, a));
            await using var retry = await f.OpenAppAsync();
            Assert.IsEmpty(Directory.EnumerateFiles(root, ".sync-*.journal"));
        }
        Assert.HasCount(1, Directory.EnumerateFiles(Folder(root, b)).ToArray());
        CollectionAssert.AreEqual(B.Payload(5), File.ReadAllBytes(pathB));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task An_existing_file_cannot_be_replaced_or_cleaned_up_as_a_failed_allocation(bool stream)
    {
        using var f = new CoreAppFixture();
        var account = Guid.NewGuid();
        var existing = Guid.NewGuid();
        Directory.CreateDirectory(Folder(f.AppDataDirectory, account));
        var path = Blob(f.AppDataDirectory, account, existing);
        File.WriteAllBytes(path, A.Payload(7));
        var remote = new RemoteAttachment("same", "text/plain", B.Payload(7));
        if (stream)
            remote = remote with { WriteContentAsync = (s, ct) => s.WriteAsync(B.Payload(7), ct).AsTask() };
        await Assert.ThrowsAsync<IOException>(() => AttachmentBlob.StoreAsync(
            account, Guid.NewGuid(), remote, f.AppDataDirectory, CancellationToken.None, existing));
        CollectionAssert.AreEqual(A.Payload(7), File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task An_ordinary_store_path_with_punctuation_remains_a_single_path()
    {
        using var f = new CoreAppFixture();
        var root = Path.Combine(f.AppDataDirectory, "a; b=本地");
        for (var i = 0; i < 2; i++)
        {
            await using var app = await MailtideApp.OpenAsync(root, f.SecureStorage, f.OAuth, f.Imap, f.Smtp);
            if (i == 0) await app.AddManualAccountAsync(A.Login);
            Assert.HasCount(1, await app.ListAccountsAsync());
            Assert.IsTrue(File.Exists(Path.Combine(root, "mailtide.db")));
        }
    }
}
