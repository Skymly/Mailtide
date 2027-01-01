using System.Security.Cryptography;
using System.Text;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class FileDeliveryTests
{
    [TestMethod]
    [DataRow(@"C:\other\CON.txt")]
    [DataRow("../../aux.jpg")]
    [DataRow("Lpt1.multi.part")]
    [DataRow("com².PDF")]
    [DataRow("file:*?\"<>|\r\n.txt")]
    [DataRow("confusing\u202Efdp.txt")]
    [DataRow("tail.txt. ")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("../document.txt")]
    public void Portable_names_never_choose_directories_devices_or_ambiguous_suffixes(string input)
    {
        foreach (var name in new[]
        {
            MailShellFormatting.UniqueFileName(input, _ => false),
            AttachmentTempFileNames.BuildUniqueFileName(input, "text/plain"),
            MessageRfc822.FileName(input)
        })
        {
            Assert.AreEqual(name, Path.GetFileName(name));
            Assert.IsTrue(name.Length > 0 && !name.EndsWith('.') && name.Trim() == name);
            Assert.IsFalse(name.Any(c => char.IsControl(c) || "/\\:*?\"<>|\u202E".Contains(c)), name);
            Assert.IsFalse(new[] { "CON", "AUX", "LPT1", "COM²" }.Contains(name.Split('.')[0].Trim(),
                StringComparer.OrdinalIgnoreCase), name);
        }
    }

    [TestMethod]
    public void Bounded_suggestions_keep_the_extension_and_whole_unicode_scalars()
    {
        var longName = new string('a', 79) + string.Concat(Enumerable.Repeat("😃数据", 100)) + ".pdf";
        var direct = MailShellFormatting.UniqueFileName(longName, _ => false);
        var dup = MailShellFormatting.UniqueFileName(longName, s => s == direct);
        var viewer = AttachmentTempFileNames.BuildUniqueFileName(longName, "application/pdf");
        var mail = MessageRfc822.FileName(longName);
        foreach (var name in new[] { mail, direct, dup, viewer })
        {
            var strict = new UTF8Encoding(false, true);
            Assert.IsLessThanOrEqualTo(240, strict.GetByteCount(name));
        }
        Assert.IsLessThanOrEqualTo(84, mail.Length);
        Assert.EndsWith(".eml", mail);
        Assert.EndsWith(".pdf", direct);
        Assert.EndsWith(".pdf", viewer);
        Assert.EndsWith(" (1).pdf", dup);
    }

    [TestMethod]
    [DataRow("document.EXE. ")]
    [DataRow("foo.lnk .")]
    [DataRow("link.url")]
    [DataRow("program.desktop")]
    public async Task Block_unsafe_hand_off_even_after_normalizing_the_name(string name)
    {
        using var f = new DesktopAppFixture();
        var folder = Path.Combine(f.AppDataDirectory, "viewer");
        var launched = false;
        var viewer = new DesktopOpenDownloadedAttachment(folder, _ => launched = true, _ => Task.CompletedTask);
        await Assert.ThrowsExactlyAsync<OpenAttachmentException>(() =>
            viewer.OpenAsync(name, "application/octet-stream", "test"u8.ToArray()));
        Assert.IsFalse(launched);
        Assert.IsFalse(Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any());
    }

    internal static async Task<(Guid Id, BrowseShell Shell)> SelectedAsync(
        DesktopAppFixture f, MailtideApp app, params RemoteAttachment[] files)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "Receipt", "from@example.invalid",
            DateTimeOffset.UnixEpoch, true, "Hello") { Attachments = files });
        var owner = (await app.AddManualAccountAsync(new("A", "alpha@example.invalid", "127.0.0.1", 993,
            "127.0.0.1", 465, "synthetic"))).Id;
        await app.SyncNowAsync(owner);
        var inbox = (await app.ListMailboxesAsync(owner)).Single();
        var shell = new BrowseShell(app);
        await shell.SelectAccountAsync(owner);
        await shell.SelectMailboxAsync(inbox.Id);
        await shell.SelectMessageAsync(shell.Messages.Single().Id);
        return (owner, shell);
    }

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    [TestMethod]
    [DataRow("removed")]
    [DataRow("busy")]
    [DataRow("omitted")]
    public async Task Report_partial_saves_and_keep_successful_empty_and_nonempty_files(string fault)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (owner, shell) = await SelectedAsync(f, app,
            new("a.txt", "text/plain", [1]), new("b.txt", "text/plain", fault == "omitted"
                ? new byte[25 * 1024 * 1024 + 1] : [2]), new("zero.dat", "application/octet-stream", []));
        var problem = shell.Attachments.Single(a => a.FileName == "b.txt");
        var blob = Path.Combine(f.AppDataDirectory, "accounts", owner.ToString("D"), "blobs", problem.Id.ToString("D"));
        Assert.AreEqual(fault == "omitted", problem.ContentOmitted);
        if (fault == "removed") File.Move(blob, blob + ".held");
        var folder = Path.Combine(f.AppDataDirectory, "output");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "a.txt"), [99]);
        using (var locked = fault == "busy" ? new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var saved = await shell.SaveAllAttachmentsAsync(folder);
            Assert.AreEqual(2, saved);
            Assert.IsNotNull(shell.AttachmentOpenError);
            Assert.Contains("2 of 3", shell.AttachmentOpenError);
            Assert.IsFalse(shell.AttachmentOpenError.Contains(f.AppDataDirectory, StringComparison.Ordinal));
            Assert.IsFalse(File.Exists(Path.Combine(folder, "b.txt")));
            Assert.HasCount(3, Directory.GetFiles(folder));
            var hashes = Directory.GetFiles(folder).ToDictionary(p => Path.GetFileName(p), p => Hash(File.ReadAllBytes(p)));
            Assert.AreEqual(Hash([99]), hashes["a.txt"]);
            Assert.AreEqual(Hash([1]), hashes["a (1).txt"]);
            Assert.AreEqual(Hash([]), hashes["zero.dat"]);
            new JourneyEvidence("file-partial-" + fault).Write("saved", new { fault, saved, hashes });
        }
        if (fault == "omitted") return;
        if (fault == "removed") File.Move(blob + ".held", blob);
        using var restored = new MemoryStream();
        await shell.SaveAttachmentAsync(problem.Id, restored);
        Assert.IsNull(shell.AttachmentOpenError);
        CollectionAssert.AreEqual(new byte[] { 2 }, restored.ToArray());
    }

    [TestMethod]
    public async Task All_uses_safe_names_keeps_existing_files_and_skips_directory_collisions()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (_, shell) = await SelectedAsync(f, app,
            new("same.txt", "text/plain", [1]), new("same.txt", "text/plain", [2]),
            new(@"..\bad?:name.dat", "text/plain", [3]), new("CON.txt", "text/plain", [4]));
        var folder = Path.Combine(f.AppDataDirectory, "output");
        Directory.CreateDirectory(Path.Combine(folder, "same.txt"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "same (1).txt"), [99]);
        Assert.AreEqual(4, await shell.SaveAllAttachmentsAsync(folder));
        Assert.IsNull(shell.AttachmentOpenError);
        Assert.AreEqual(Hash([99]), Hash(await File.ReadAllBytesAsync(Path.Combine(folder, "same (1).txt"))));
        Assert.IsTrue(Directory.Exists(Path.Combine(folder, "same.txt")));
        var hashes = Directory.GetFiles(folder).ToDictionary(p => Path.GetFileName(p), p => Hash(File.ReadAllBytes(p)));
        Assert.HasCount(5, hashes);
        CollectionAssert.AreEquivalent(new[] { Hash([99]), Hash([1]), Hash([2]), Hash([3]), Hash([4]) },
            hashes.Values.ToArray());
        new JourneyEvidence("file-collisions").Write("saved", hashes);
    }

    [TestMethod]
    public async Task Already_cancelled_batch_does_not_create_a_directory()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (_, shell) = await SelectedAsync(f, app, new RemoteAttachment("a.txt", "text/plain", [1]));
        var folder = Path.Combine(f.AppDataDirectory, "output");
        await Assert.ThrowsAsync<OperationCanceledException>(() => shell.SaveAllAttachmentsAsync(folder, new(true)));
        Assert.IsFalse(Directory.Exists(folder));
    }

    [TestMethod]
    [DataRow("throw")]
    [DataRow("cancel")]
    [DataRow("raced")]
    [DataRow("success")]
    public async Task A_single_file_is_never_exposed_partially_or_over_an_existing_file(string mode)
    {
        using var f = new DesktopAppFixture();
        var root = Directory.CreateDirectory(Path.Combine(f.AppDataDirectory, "private")).FullName;
        var target = Path.Combine(root, "result.bin");
        using var cancellation = new CancellationTokenSource();
        var visited = false;
        async Task WriteAsync(Stream file, CancellationToken token)
        {
            visited = true;
            await file.WriteAsync(new byte[] { 1, 2 }, token);
            Assert.IsFalse(File.Exists(target));
            if (mode == "throw") throw new IOException("injected");
            if (mode == "cancel") cancellation.Cancel();
            if (mode == "raced") await File.WriteAllBytesAsync(target, [88]);
            await file.WriteAsync(new byte[] { 3, 4 });
        }
        Task Attempt() => FileOutput.WriteNewAsync(target, WriteAsync, cancellation.Token);
        if (mode == "success") await Attempt();
        else if (mode == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(Attempt);
        else await Assert.ThrowsAsync<IOException>(Attempt);
        Assert.IsTrue(visited);
        byte[] expected = mode == "success" ? [1, 2, 3, 4] : mode == "raced" ? [88] : [];
        Assert.HasCount(expected.Length == 0 ? 0 : 1, Directory.GetFileSystemEntries(root));
        if (expected.Length != 0) CollectionAssert.AreEqual(expected, await File.ReadAllBytesAsync(target));
        new JourneyEvidence("file-commit-" + mode).Write("final", new
        {
            mode, visited, count = Directory.GetFileSystemEntries(root).Length,
            hash = File.Exists(target) ? Hash(await File.ReadAllBytesAsync(target)) : null
        });
    }

    [TestMethod]
    public async Task Concurrent_saves_of_the_same_name_publish_all_bytes_once()
    {
        using var f = new DesktopAppFixture();
        var root = Directory.CreateDirectory(Path.Combine(f.AppDataDirectory, "collision")).FullName;
        const int n = 8;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var attempts = Enumerable.Range(1, n).Select(index => FileOutput.SaveUniqueAsync(root, "same.txt",
            async (file, token) =>
            {
                await file.WriteAsync(new byte[] { (byte)index }, token);
                if (Interlocked.Increment(ref entered) == n) start.TrySetResult();
                await start.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            })).ToArray();
        var paths = await Task.WhenAll(attempts);
        Assert.AreEqual(n, entered);
        Assert.AreEqual(n, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.HasCount(n, Directory.GetFileSystemEntries(root));
        for (var i = 0; i < n; i++)
            CollectionAssert.AreEqual(new byte[] { (byte)(i + 1) }, await File.ReadAllBytesAsync(paths[i]));
        new JourneyEvidence("file-race").Write("final", paths.Select(p => new
            { name = Path.GetFileName(p), hash = Hash(File.ReadAllBytes(p)) }).ToArray());
    }

    [TestMethod]
    public async Task Concurrent_writers_to_one_explicit_path_have_a_single_winner()
    {
        using var f = new DesktopAppFixture();
        var root = Directory.CreateDirectory(Path.Combine(f.AppDataDirectory, "fixed")).FullName;
        var target = Path.Combine(root, "résumé.txt");
        const int count = 8;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        async Task<int> AttemptAsync(int index)
        {
            try
            {
                await FileOutput.WriteNewAsync(target, async (file, token) =>
                {
                    await file.WriteAsync(new byte[] { (byte)index }, token);
                    if (Interlocked.Increment(ref entered) == count) ready.TrySetResult();
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                });
                return index;
            }
            catch (IOException) when (File.Exists(target))
            {
                return 0;
            }
        }

        var results = await Task.WhenAll(Enumerable.Range(1, count).Select(AttemptAsync));
        Assert.AreEqual(count, entered);
        var winners = results.Where(index => index != 0).ToArray();
        Assert.HasCount(1, winners);
        CollectionAssert.AreEqual(new byte[] { (byte)winners[0] }, await File.ReadAllBytesAsync(target));
        Assert.HasCount(1, Directory.GetFileSystemEntries(root));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Cancelled_or_failed_drag_removes_its_own_staging_area(bool cancel)
    {
        string? folder = null;
        using var cancellation = new CancellationTokenSource();
        Task Attempt() => FileOutput.CreateDragAsync("../report.eml", async (file, token) =>
        {
            folder = Path.GetDirectoryName(((FileStream)file).Name)!;
            await file.WriteAsync("half"u8.ToArray(), token);
            if (cancel) cancellation.Cancel();
            else throw new IOException("failed");
        }, cancellation.Token);
        if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(Attempt);
        else await Assert.ThrowsAsync<IOException>(Attempt);
        Assert.IsNotNull(folder);
        Assert.IsFalse(Directory.Exists(folder));
    }
}
