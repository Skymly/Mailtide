using System.Security.Cryptography;
using Mailtide.Core.Imap;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class StoreAuditTests
{
    [TestMethod]
    [DataRow("clean")]
    [DataRow("missing")]
    [DataRow("duplicate")]
    [DataRow("omitted-file")]
    [DataRow("wrong-account")]
    [DataRow("detached")]
    [DataRow("tampered")]
    [DataRow("unreferenced")]
    [DataRow("journal")]
    [DataRow("index")]
    [DataRow("invalid-path")]
    [DataRow("attachment-count")]
    [DataRow("unreadable")]
    public async Task Auditing_a_closed_synthetic_store_reads_all_three_owners_without_fixing_anything(string fault)
    {
        using var f = new CoreAppFixture();
        var a = new SyntheticMailbox(1229, "A");
        var b = new SyntheticMailbox(1229, "B");
        var root = f.AppDataDirectory;
        Guid id;
        Guid attachment;
        await using (var app = await f.OpenAppAsync())
        {
            id = (await app.AddManualAccountAsync(a.Login)).Id;
            var other = (await app.AddManualAccountAsync(b.Login)).Id;
            f.Imap.SeedMailboxes(a.Mailbox);
            foreach (var sample in new[] { a, b })
            {
                var message = sample.Messages(sample.Target).Last();
                if (sample == a)
                    message = message with { Attachments = [.. message.Attachments,
                        new RemoteAttachment("omitted.bin", "application/octet-stream", []) { ContentOmitted = true }] };
                f.Imap.SeedMessages("INBOX", message);
                await app.SyncNowAsync(sample == a ? id : other);
            }
            var draft = await app.SaveDraftAsync(id, new(["local@example.invalid"], "hold", "A"));
            attachment = (await app.AddDraftAttachmentAsync(id, draft.Id, SyntheticMailbox.FileName,
                "application/pdf", a.Payload(2))).Id;
            var queued = await app.SaveDraftAsync(id, new(["local@example.invalid"], "post", "B"));
            await app.AddDraftAttachmentAsync(id, queued.Id, SyntheticMailbox.FileName, "application/pdf", a.Payload(3));
            await app.SendAsync(id, queued.Id);
        }

        var directory = Path.Combine(root, "accounts", id.ToString(), "blobs");
        var target = Path.Combine(directory, attachment.ToString());
        using (var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db")))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = fault switch
            {
                "duplicate" => "UPDATE DraftAttachments SET BlobRelativePath=(SELECT BlobRelativePath FROM OutboxAttachments)",
                "wrong-account" => """
                    UPDATE DraftAttachments SET BlobRelativePath=(SELECT BlobRelativePath FROM Attachments
                        WHERE AccountId<>DraftAttachments.AccountId LIMIT 1)
                    """,
                "detached" => "UPDATE OutboxAttachments SET OutboxItemId='00000000-0000-0000-0000-000000000000'",
                "index" => "DELETE FROM MessageSubstringFts WHERE rowid=(SELECT min(SearchId) FROM MessageSearchKeys)",
                "invalid-path" => "UPDATE DraftAttachments SET BlobRelativePath='../outside.bin'",
                "attachment-count" => "UPDATE OutboxItems SET AttachmentCount=2",
                _ => "",
            };
            if (cmd.CommandText.Length > 0) Assert.AreEqual(1, cmd.ExecuteNonQuery());
            switch (fault)
            {
                case "missing": File.Delete(target); break;
                case "tampered": File.WriteAllBytes(target, b.Payload(2)); break;
                case "unreferenced": File.WriteAllBytes(Path.Combine(directory, "unknown.bin"), [1]); break;
                case "journal":
                    File.WriteAllBytes(Path.Combine(root, $".sync-{id:N}-{Guid.NewGuid():N}.journal"), [1, 2]);
                    break;
                case "omitted-file":
                    cmd.CommandText = "SELECT BlobRelativePath FROM Attachments WHERE ContentOmitted=1";
                    File.WriteAllBytes(Path.Combine(root, (string)cmd.ExecuteScalar()!), [3, 4]);
                    break;
            }
        }

        var before = Fingerprints(root);
        StoreAudit audit;
        using (var held = fault == "unreadable" ? File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            audit = StoreAudit.Read(root);
        SyntheticEvidence.Write("file-audit", new { seed = 1229, fault, audit });
        Assert.HasCount(5, audit.References);
        Assert.AreEqual(3, audit.References.Count(x => x.Owner == "message"));
        Assert.AreEqual(1, audit.References.Count(x => x.Owner == "draft"));
        Assert.AreEqual(1, audit.References.Count(x => x.Owner == "outbox"));
        Assert.AreEqual(1, audit.References.Count(x => x.Omitted));
        if (fault == "clean")
        {
            audit.RequireClean();
            Assert.HasCount(4, audit.Files);
            Assert.AreEqual(Convert.ToHexString(SHA256.HashData(a.Payload(2))),
                audit.Files[audit.References.Single(r => r.Owner == "draft").Path]);
        }
        else
        {
            Assert.IsTrue(audit.Issues.Any(x => x.Kind == fault), string.Join(", ", audit.Issues));
            if (fault == "unreadable") Assert.IsFalse(audit.Issues.Any(x => x.Kind is "missing" or "tampered"));
            Assert.ThrowsExactly<InvalidDataException>(audit.RequireClean);
        }
        CollectionAssert.AreEqual(before, Fingerprints(root));
    }

    [TestMethod]
    public void A_read_only_audit_cannot_initialize_a_missing_database()
    {
        using var f = new CoreAppFixture();
        Directory.CreateDirectory(f.AppDataDirectory);
        var error = Assert.ThrowsExactly<SqliteException>(() => StoreAudit.Read(f.AppDataDirectory));
        Assert.AreEqual(14, error.SqliteErrorCode);
        Assert.IsEmpty(Directory.GetFileSystemEntries(f.AppDataDirectory));
    }

    private static string[] Fingerprints(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Where(path => !path.EndsWith("-shm", StringComparison.Ordinal) && !path.EndsWith("-wal", StringComparison.Ordinal))
        .Select(path => $"{Path.GetRelativePath(root, path)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}")
        .Order(StringComparer.Ordinal).ToArray();
}
