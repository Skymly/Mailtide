using System.Security.Cryptography;
using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;
using static Mailtide.Core.Tests.Protocol.SyntheticMime;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass, DoNotParallelize]
public sealed class DecodedAttachmentTests
{
    private const int Limit = 25 * 1024 * 1024;
    private const string Body = "正文 Résumé / e\u0301";
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static SeededMailbox WithLiteral(byte[] bytes)
    {
        var box = Seed(1);
        return box with { Messages = [box.Messages.Single() with { MimeBytes = bytes }] };
    }

    [TestMethod]
    [DataRow(-1, true, false)]
    [DataRow(0, false, false)]
    [DataRow(0, true, true)]
    [DataRow(1, true, false)]
    [DataRow(1, false, true)]
    public async Task Received_files_are_bounded_by_decoded_bytes_including_padding_and_wrapping(
        int delta, bool wrapped, bool missingSummarySize)
    {
        var payload = Data(Limit + delta, 73);
        long? declared = delta > 0 && !wrapped ? 3 : null;
        var literal = Envelope(Body, new Part("boundary.dat", payload, declared, wrapped),
            new Part("empty.dat", []), new Part("报价附件.txt", [1, 2, 3]));
        using var f = new CoreAppFixture();
        await using var server = Start(WithLiteral(literal));
        if (missingSummarySize) server.Schedule.At(Op.Summary, 1, Reply.OmitSize);
        Guid account, message, target;
        await using (var app = await OpenAsync(f))
        {
            account = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(account);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
            var box = (await app.ListMailboxesAsync(account)).Single();
            var row = (await app.ListMessagesAsync(account, box.Id)).Single();
            message = row.Id;
            Assert.AreEqual(Body, await app.GetMessageBodyAsync(account, row.Id));
            var files = await app.ListAttachmentsAsync(account, row.Id);
            Assert.HasCount(3, files);
            var big = files.Single(x => x.FileName == "boundary.dat");
            var empty = files.Single(x => x.FileName == "empty.dat");
            var small = files.Single(x => x.FileName == "报价附件.txt");
            target = big.Id;
            var bytes = await app.OpenAttachmentAsync(account, target);
            var zero = await app.OpenAttachmentAsync(account, empty.Id);
            var sibling = await app.OpenAttachmentAsync(account, small.Id);
            SyntheticEvidence.Write("decoded", new
            {
                delta, wrapped, missingSummarySize, declared, seed = 73, bound = Limit,
                wire = literal.Length, decoded = payload.Length, expected = Hash(payload),
                stored = bytes == null ? null : Hash(bytes.Content), big.ContentOmitted, big.ListLabel,
                zero = zero?.Content.Length, sibling = sibling == null ? null : Hash(sibling.Content),
                server.BodyRequests, server.BodyCommands
            });
            Assert.IsNotNull(zero);
            Assert.IsEmpty(zero.Content);
            Assert.IsFalse(empty.ContentOmitted);
            Assert.IsNotNull(sibling);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, sibling.Content);
            Assert.AreEqual(delta > 0, big.ContentOmitted);
            if (delta > 0)
            {
                Assert.Contains("omitted", big.ListLabel);
                Assert.IsNull(bytes);
                using var export = new MemoryStream();
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => app.WriteMessageRfc822Async(account, row.Id, export));
                Assert.AreEqual(0L, export.Length);
            }
            else
            {
                Assert.IsNotNull(bytes);
                Assert.AreEqual(payload.Length, bytes.Content.Length);
                Assert.AreEqual(Hash(payload), Hash(bytes.Content));
                Assert.AreEqual("boundary.dat", big.ListLabel);
            }
            Assert.AreEqual(1, server.BodyRequests);
            Assert.AreEqual(1, server.BodyCommands);
        }

        await using var reopen = await OpenAsync(f);
        await reopen.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopen.GetAccountStatus(account).State);
        Assert.AreEqual(1, server.BodyRequests);
        var reloaded = (await reopen.ListAttachmentsAsync(account, message)).Single(x => x.Id == target);
        Assert.AreEqual(delta > 0, reloaded.ContentOmitted);
        Assert.IsNull(await reopen.OpenAttachmentAsync(Guid.NewGuid(), target));
        var report = StoreAudit.Read(f.AppDataDirectory);
        report.RequireClean();
        Assert.HasCount(3, report.References);
        Assert.HasCount(delta > 0 ? 2 : 3, report.Files);
        if (delta <= 0) Assert.Contains(Hash(payload), report.Files.Values);
    }

    [TestMethod]
    public async Task Repeated_and_canonically_equivalent_filenames_keep_distinct_ids_and_bytes()
    {
        using var f = new CoreAppFixture();
        Part[] parts =
        [
            new("报价单.txt", [1]), new("报价单.txt", [2]),
            new("é.dat", [3]), new("e\u0301.dat", [4]), new("📩.bin", [])
        ];
        await using var server = Start(WithLiteral(Envelope(Body, parts)));
        Guid a, id;
        Dictionary<Guid, string> initial;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(a);
            var inbox = (await app.ListMailboxesAsync(a)).Single();
            var row = (await app.ListMessagesAsync(a, inbox.Id)).Single();
            id = row.Id;
            initial = (await app.ListAttachmentsAsync(a, id)).ToDictionary(file => file.Id, file => file.FileName);
            CollectionAssert.AreEquivalent(parts.Select(x => x.Name).ToArray(), initial.Values.ToArray());
            Assert.IsTrue(row.HasAttachments);
        }
        await using var again = await OpenAsync(f);
        var files = await again.ListAttachmentsAsync(a, id);
        var result = new List<(string Name, string Hash)>();
        foreach (var file in files)
        {
            Assert.IsFalse(file.ContentOmitted);
            Assert.AreEqual(initial[file.Id], file.FileName);
            var bytes = await again.OpenAttachmentAsync(a, file.Id);
            Assert.IsNotNull(bytes);
            result.Add((file.FileName, Hash(bytes.Content)));
        }
        CollectionAssert.AreEquivalent(parts.Select(p => (p.Name, Hash(p.Bytes))).ToArray(), result.ToArray());
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    public async Task An_omission_never_reads_a_file_present_at_the_reserved_but_unowned_path()
    {
        using var f = new CoreAppFixture();
        var sample = A.Messages(1).Single() with
        {
            Attachments = [new RemoteAttachment("omitted.bin", "application/octet-stream", []) { ContentOmitted = true }]
        };
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages("INBOX", sample);
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        await app.SyncNowAsync(a);
        var inbox = (await app.ListMailboxesAsync(a)).Single();
        var row = (await app.ListMessagesAsync(a, inbox.Id)).Single();
        var info = (await app.ListAttachmentsAsync(a, row.Id)).Single();
        Assert.IsTrue(info.ContentOmitted);
        var path = Path.Combine(f.AppDataDirectory, "accounts", a.ToString("D"), "blobs", info.Id.ToString("D"));
        Assert.IsFalse(File.Exists(path));
        await File.WriteAllBytesAsync(path, [17, 19]);
        var audit = StoreAudit.Read(f.AppDataDirectory);
        Assert.IsTrue(audit.Issues.Any(issue => issue.Kind == "omitted-file"));
        Assert.IsNull(await app.OpenAttachmentAsync(a, info.Id));
        await app.SyncNowAsync(a);
        CollectionAssert.AreEqual(new byte[] { 17, 19 }, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    public async Task A_partial_decode_is_cleaned_and_the_same_path_accepts_a_complete_retry()
    {
        using var f = new CoreAppFixture();
        var path = Path.Combine(f.AppDataDirectory, "owned.bin");
        Directory.CreateDirectory(f.AppDataDirectory);
        using var source = new CancellationTokenSource();
        var partial = new RemoteAttachment("part", "application/octet-stream", [])
        {
            WriteContentAsync = async (stream, cancellation) =>
            {
                await stream.WriteAsync(new byte[] { 6, 7, 8 }, cancellation);
                source.Cancel();
                cancellation.ThrowIfCancellationRequested();
            }
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => AttachmentBlob.TryWriteAsync(partial, path, source.Token));
        Assert.IsFalse(File.Exists(path));
        var valid = new RemoteAttachment("part", "application/octet-stream", [3, 1, 4, 1, 5]);
        Assert.IsTrue(await AttachmentBlob.TryWriteAsync(valid, path, default));
        CollectionAssert.AreEqual(valid.Content, await File.ReadAllBytesAsync(path));
        await Assert.ThrowsAsync<IOException>(() => AttachmentBlob.TryWriteAsync(valid, path, default));
        CollectionAssert.AreEqual(valid.Content, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    public async Task Local_outgoing_attachment_is_not_subject_to_the_incoming_decode_cap()
    {
        using var f = new CoreAppFixture();
        var payload = Data(Limit + 1, 23);
        Guid a;
        await using (var app = await f.OpenAppAsync())
        {
            a = (await app.AddManualAccountAsync(A.Login)).Id;
            var draft = await app.SaveDraftAsync(a, new(["dest@example.invalid"], "payload", "outgoing"));
            await app.AddDraftAttachmentAsync(a, draft.Id, "large.bin", "application/octet-stream", payload);
            await app.SendAsync(a, draft.Id);
            Assert.AreEqual(1, (await app.ListOutboxAsync(a)).Single().AttachmentCount);
        }
        var audit = StoreAudit.Read(f.AppDataDirectory);
        audit.RequireClean();
        Assert.AreEqual(Hash(payload), audit.Files.Single().Value);
        await using var reopened = await f.OpenAppAsync();
        await reopened.SendNowAsync(a);
        var sent = f.Smtp.Submitted.Single().Attachments.Single();
        Assert.AreEqual("large.bin", sent.FileName);
        Assert.AreEqual(Hash(payload), Hash(sent.Content));
        Assert.IsEmpty(await reopened.ListOutboxAsync(a));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("decoded-outgoing", new
        {
            bound = Limit, length = sent.Content.Length, seed = 23, digest = Hash(sent.Content)
        });
    }

    [TestMethod]
    public async Task Quoted_printable_wire_size_above_the_limit_still_decodes_to_a_small_file()
    {
        // Every 25 equal signs occupy a 76-column soft-wrapped line on the wire.
        const int lines = 360_000;
        byte[] line = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("=3D", 25)) + "=\r\n");
        using var literal = new MemoryStream(line.Length * lines + 512);
        literal.Write("From: Ada <shared@example.invalid>\r\nSubject: Printable\r\nMIME-Version: 1.0\r\n"u8);
        literal.Write("Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=math.dat\r\n"u8);
        literal.Write("Content-Transfer-Encoding: quoted-printable\r\n\r\n"u8);
        for (var i = 0; i < lines; i++) literal.Write(line);
        literal.Write("=3D"u8);
        Assert.IsGreaterThan(Limit, literal.Length);

        await using var server = Start(WithLiteral(literal.ToArray()));
        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync("127.0.0.1", server.Port, A.Address, A.Login.Password);
        var part = (await client.FetchMessagesAsync("INBOX")).Single().Attachments.Single();
        Assert.IsFalse(part.ContentOmitted);
        Assert.IsNotNull(part.WriteContentAsync);
        using var decoded = new MemoryStream();
        await part.WriteContentAsync(decoded, CancellationToken.None);
        Assert.AreEqual(25L * lines + 1, decoded.Length);
        Assert.IsFalse(decoded.GetBuffer().AsSpan(0, (int)decoded.Length).ContainsAnyExcept((byte)'='));
        SyntheticEvidence.Write("printable", new { lines, wire = literal.Length, size = decoded.Length, sha = Hash(decoded.ToArray()) });
    }
}
