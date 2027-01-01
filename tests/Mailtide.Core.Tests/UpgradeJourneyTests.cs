using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Imap;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class UpgradeJourneyTests
{
    private static readonly Guid UnitId = Guid.Parse("F88A9AE2-7A17-42B4-9281-56F22039DA62");
    private static readonly Guid OtherId = Guid.Parse("F99A9AE2-7A17-42B4-9281-56F22039DA62");

    private sealed record Entry(Guid Account, string Kind, Guid Id, string Subject, string Text, string? Html);
    private sealed record Part(Guid Account, string Kind, Guid Id, Guid Owner, string Path, string Hash);
    private sealed record Snapshot(Entry[] Rows, Part[] Files);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string HashText(string text) => Hash(Encoding.UTF8.GetBytes(text));

    private static Snapshot Inspect(string root, string step, bool queued = false, bool synced = false)
    {
        var initial = step == "v2";
        UpgradeMatrixTests.CheckStore(root, initial ? 2 : Store.StoreMigrator.CurrentVersion);
        using var db = UpgradeMatrixTests.Inspect(root);
        List<Entry> rows = [];
        List<Part> files = [];
        object? Query(string sql) => UpgradeMatrixTests.Query(db, sql);
        Assert.AreEqual(2L, Query("SELECT COUNT(*) FROM Accounts"));
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT AccountId,'message',Id,Subject,BodyText,BodyHtml FROM Messages
            UNION ALL SELECT AccountId,'draft',Id,Subject,BodyText,BodyHtml FROM Drafts
            UNION ALL SELECT AccountId,'outbox',Id,Subject,BodyText,BodyHtml FROM OutboxItems
            ORDER BY 1,2,3
            """;
        using (var reader = command.ExecuteReader())
        while (reader.Read())
            rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3),
                HashText(reader.GetString(4)), reader.IsDBNull(5) ? null : HashText(reader.GetString(5))));
        command.CommandText = """
            SELECT AccountId,'message',Id,MessageId,BlobRelativePath FROM Attachments
            UNION ALL SELECT AccountId,'draft',Id,DraftId,BlobRelativePath FROM DraftAttachments
            UNION ALL SELECT AccountId,'outbox',Id,OutboxItemId,BlobRelativePath FROM OutboxAttachments
            ORDER BY 1,2,3
            """;
        using (var reader = command.ExecuteReader())
        while (reader.Read())
        {
            var account = reader.GetGuid(0);
            var path = reader.GetString(4).Replace('\\', '/');
            var file = Guid.ParseExact(Path.GetFileName(path), "D");
            Assert.AreEqual($"accounts/{account:D}/blobs/{file:D}", path);
            files.Add(new(account, reader.GetString(1), reader.GetGuid(2), reader.GetGuid(3), path,
                Hash(File.ReadAllBytes(Path.Combine(root, path)))));
        }

        var totals = new List<object>();
        foreach (var account in new[] { UnitId, OtherId })
        {
            bool a = account == UnitId;
            string id = account.ToString().ToUpperInvariant();
            long Count(string table) =>
                (long)Query($"SELECT COUNT(*) FROM {table} WHERE AccountId='{id}'")!;
            long Hits(string token) => (long)Query($"""
                SELECT COUNT(*) FROM MessageFts f JOIN Messages m ON f.MessageId=lower(m.Id)
                WHERE MessageFts MATCH '{token}' AND m.AccountId='{id}'
                """)!;
            var numbers = new
            {
                account, mailboxes = Count("Mailboxes"), messages = Count("Messages"), drafts = Count("Drafts"),
                queuedItems = Count("OutboxItems"), attachments = Count("Attachments"),
                draftAttachments = Count("DraftAttachments"), queuedAttachments = Count("OutboxAttachments"),
                pending = initial ? 0 : Count("PendingFlags"), alpha = Hits("testneedle"), beta = Hits("htmlneedle"),
                first = Hits("afteralpha"), second = Hits("afterbeta"),
            };
            totals.Add(numbers);
            Assert.AreEqual(a || synced ? 1L : 0L, numbers.mailboxes);
            Assert.AreEqual((a ? 2L : 0) + (synced ? 1 : 0), numbers.messages);
            Assert.AreEqual(a != queued ? 1L : 0, numbers.drafts);
            Assert.AreEqual(a ? (queued ? 2L : 1) : 0, numbers.queuedItems);
            Assert.AreEqual((a ? 1L : 0) + (synced ? 1 : 0), numbers.attachments);
            Assert.AreEqual(numbers.drafts, numbers.draftAttachments);
            Assert.AreEqual(numbers.queuedItems, numbers.queuedAttachments);
            Assert.AreEqual(0L, numbers.pending);
            Assert.AreEqual(a ? 1L : 0, numbers.alpha);
            Assert.AreEqual(a ? 1L : 0, numbers.beta);
            Assert.AreEqual(a && synced ? 1L : 0, numbers.first);
            Assert.AreEqual(!a && synced ? 1L : 0, numbers.second);
        }
        Assert.AreEqual(0L, Query("SELECT COUNT(*) FROM OutboxItems WHERE State<>'Queued'"));
        Assert.AreEqual((long)rows.Count(r => r.Kind == "message"), Query("SELECT COUNT(*) FROM MessageFts"));
        if (!initial) StoreAudit.Read(root).RequireClean();
        SyntheticEvidence.Write("upgrade-journey", new { step, totals, rows, files });
        return new([.. rows], [.. files]);
    }

    private static void Same(Snapshot before, Snapshot after)
    {
        CollectionAssert.AreEqual(before.Rows, after.Rows);
        CollectionAssert.AreEqual(before.Files, after.Files);
    }

    [TestMethod]
    public async Task Released_store_preserves_each_account_through_offline_edit_queue_restart_and_two_incremental_syncs()
    {
        using var f = new CoreAppFixture();
        var root = f.AppDataDirectory;
        using (ReleaseUpgradeTests.Seed(root)) { }
        var before = Inspect(root, "v2");
        Assert.AreEqual(HashText("testneedle"), before.Rows.Single(x => x.Subject == "Alpha").Text);
        Assert.AreEqual(HashText("<b>htmlneedle</b>"), before.Rows.Single(x => x.Subject == "Beta").Html);
        CollectionAssert.AreEquivalent(new[] { "in", "draft", "out" }.Select(HashText).ToArray(),
            before.Files.Select(x => x.Hash).ToArray());
        Snapshot offline;
        await using (var app = await f.OpenAppAsync())
        {
            Same(before, Inspect(root, "migrated"));
            var draft = (await app.ListDraftsAsync(UnitId)).Single();
            var parts = (await app.ListDraftAttachmentsAsync(UnitId, draft.Id)).Select(x => x.Id).ToArray();
            var edited = await app.SaveDraftIfUnchangedAsync(draft, parts,
                new(["dest@example.invalid"], "edited", "offline α") { BodyHtml = "<b>offline α</b>" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendAsync(draft, parts));
            await app.SendAsync(edited, parts);
            var b = await app.SaveDraftAsync(OtherId, new([], "other", "offline β"));
            await app.AddDraftAttachmentAsync(OtherId, b.Id, "test.txt", "text/plain", Other.Payload(1));
            await app.SetPreferenceAsync(Key, "offline");
            Assert.IsEmpty(f.Smtp.Submitted);
            Assert.AreEqual(0, f.Imap.CreateCount);
            offline = Inspect(root, "queued", queued: true);
            var retained = before.Rows.Where(r => r.Kind != "draft").ToArray();
            CollectionAssert.IsSubsetOf(retained, offline.Rows);
            CollectionAssert.IsSubsetOf(before.Files.Where(p => p.Kind != "draft").ToArray(), offline.Files);
            var old = before.Files.Single(p => p.Kind == "draft");
            var moved = offline.Files.Single(p => p.Path == old.Path);
            var queued = offline.Rows.Single(r => r.Subject == "edited");
            Assert.AreEqual(UnitId, moved.Account);
            Assert.AreEqual("outbox", moved.Kind);
            Assert.AreEqual(queued.Id, moved.Owner);
            Assert.AreEqual(old.Hash, moved.Hash);
            Assert.AreEqual(HashText("offline α"), queued.Text);
            Assert.AreEqual(HashText("<b>offline α</b>"), queued.Html);
            Assert.AreEqual(HashText("offline β"), offline.Rows.Single(r => r.Account == OtherId).Text);
            Assert.AreEqual(Hash(Other.Payload(1)), offline.Files.Single(p => p.Account == OtherId).Hash);
        }

        Snapshot? after = null;
        for (var pass = 0; pass < 2; pass++)
        {
            await using var app = await f.OpenAppAsync();
            Same(after ?? offline, Inspect(root, $"reopen-{pass}", queued: true, synced: pass > 0));
            Assert.AreEqual("offline", await app.GetPreferenceAsync(Key));
            Assert.HasCount(2, await app.ListOutboxAsync(UnitId));
            Assert.IsEmpty(await app.ListDraftsAsync(UnitId));
            Assert.IsEmpty(await app.ListOutboxAsync(OtherId));
            Assert.HasCount(1, await app.ListDraftsAsync(OtherId));
            foreach (var account in await app.ListAccountsAsync())
            {
                bool first = account.Id == UnitId;
                var text = first ? "afteralpha" : "afterbeta";
                await f.SecureStorage.StoreSecretAsync(account.CredentialHandle, "synthetic");
                f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 42 });
                var update = new RemoteMessage("3", "new", "same@example.invalid", DateTimeOffset.UnixEpoch, false, text)
                {
                    Attachments = [new RemoteAttachment("test.txt", "text/plain", Other.Payload(first ? 2 : 3))],
                };
                if (first)
                    f.Imap.SeedMessages("INBOX",
                        new("1", "Alpha", "stub@example.invalid", DateTimeOffset.UnixEpoch, false, "testneedle"),
                        new RemoteMessage("2", "Beta", "stub@example.invalid", DateTimeOffset.UnixEpoch, true, "")
                            { BodyHtml = "<b>htmlneedle</b>" }, update);
                else f.Imap.SeedMessages("INBOX", update);
                await app.SyncNowAsync(account.Id);
                Assert.IsNull(app.GetAccountStatus(account.Id).ErrorMessage);
                var hit = (await app.SearchUnifiedInboxAsync(text)).Single();
                Assert.AreEqual(account.Id, hit.AccountId);
                Assert.AreEqual(text, await app.GetMessageBodyAsync(account.Id, hit.Id));
                var part = (await app.ListAttachmentsAsync(account.Id, hit.Id)).Single();
                CollectionAssert.AreEqual(Other.Payload(first ? 2 : 3),
                    (await app.OpenAttachmentAsync(account.Id, part.Id))!.Content);
            }
            var synced = Inspect(root, $"synced-{pass}", true, true);
            CollectionAssert.IsSubsetOf(offline.Rows, synced.Rows);
            CollectionAssert.IsSubsetOf(offline.Files, synced.Files);
            if (after is not null) Same(after, synced);
            after = synced;
        }

        await using var check = await f.OpenAppAsync();
        Same(after!, Inspect(root, "verified", true, true));
        Assert.AreEqual(UnitId, (await check.SearchUnifiedInboxAsync("htmlneedle")).Single().AccountId);
        Assert.IsEmpty(f.Smtp.Submitted);
    }

    private const string Key = "reading.progress'多账户";
    private static readonly SyntheticMailbox Other = new(1229, "B");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task An_aborted_preference_must_never_be_replayed_by_an_unrelated_save(bool updating)
    {
        using var f = new CoreAppFixture();
        string root = f.AppDataDirectory;
        using (ReleaseUpgradeTests.Seed(root)) { }
        await using var app = await f.OpenAppAsync();
        if (updating) await app.SetPreferenceAsync(Key, "previous");
        using (var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db")))
        {
            UpgradeMatrixTests.Query(db, $"""
                CREATE TRIGGER stop_preference BEFORE {(updating ? "UPDATE" : "INSERT")} ON Preferences
                BEGIN SELECT RAISE(ABORT, 'synthetic stop'); END;
                """);
            try
            {
                await app.SetPreferenceAsync(Key, "uncommitted");
                Assert.Fail("No failure observed.");
            }
            catch (Exception e) when (e is SqliteException or DbUpdateException)
            {
                Assert.AreEqual(1811, ((SqliteException)e.GetBaseException()).SqliteExtendedErrorCode);
            }
            UpgradeMatrixTests.Query(db, "DROP TRIGGER stop_preference");
        }

        var before = updating ? "previous" : null;
        Assert.AreEqual(before, await app.GetPreferenceAsync(Key));
        await app.AddManualAccountAsync(Other.Login);
        for (var i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.HasCount(3, await reopened.ListAccountsAsync());
            Assert.AreEqual(before, await reopened.GetPreferenceAsync(Key));
            StoreAudit.Read(root).RequireClean();
        }
    }

    [TestMethod]
    public async Task Saving_a_value_seen_in_an_older_window_after_a_concurrent_change_is_an_explicit_write()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        await using var other = await f.OpenAppAsync();
        await app.SetPreferenceAsync(Key, "original");
        await other.SetPreferenceAsync(Key, "changed");
        Assert.AreEqual("changed", await app.GetPreferenceAsync(Key));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => app.SetPreferenceAsync(Key, "cancelled", stop.Token));
        Assert.AreEqual("changed", await other.GetPreferenceAsync(Key));
        await app.SetPreferenceAsync(Key, "original");
        await using var reopened = await f.OpenAppAsync();
        Assert.AreEqual("original", await reopened.GetPreferenceAsync(Key));
    }
}
