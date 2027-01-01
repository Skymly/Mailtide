using Mailtide.Core.Store;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ReleaseUpgradeTests
{
    private static SqliteConnection Seed(CoreAppFixture fixture) => Seed(fixture.AppDataDirectory);

    internal static SqliteConnection Seed(string root)
    {
        Directory.CreateDirectory(root);
        var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db"));
        using var cmd = db.CreateCommand();
        cmd.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ReleaseV2.sql"));
        cmd.ExecuteNonQuery();
        foreach (var (table, content) in new[] { ("Attachments", "in"), ("DraftAttachments", "draft"), ("OutboxAttachments", "out") })
        {
            cmd.CommandText = $"SELECT BlobRelativePath FROM {table}";
            var path = Path.Combine(root, (string)cmd.ExecuteScalar()!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        return db;
    }

    [TestMethod]
    public async Task Release_V2_preserves_user_data_indexes_and_queued_bytes_across_reopens()
    {
        using var f = new CoreAppFixture();
        using var db = Seed(f);
        for (var i = 0; i < 2; i++)
        {
            await using var app = await f.OpenAppAsync();
            var accounts = await app.ListAccountsAsync();
            Assert.AreEqual(2, accounts.Count);
            var a = accounts.Single(x => x.DisplayName == "Unit");
            Assert.AreEqual(Guid.Parse("F88A9AE2-7A17-42B4-9281-56F22039DA62"), a.Id);
            Assert.AreEqual(i == 0 ? null : "preserve", a.Signature);
            var rows = await app.ListUnifiedInboxAsync();
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual(2, (await app.ListUnifiedInboxThreadsAsync()).Count);
            var alpha = rows.Single(x => x.Subject == "Alpha");
            Assert.AreEqual("testneedle", alpha.Preview);
            Assert.AreEqual("testneedle", await app.GetMessageBodyAsync(a.Id, alpha.Id));
            Assert.AreEqual("htmlneedle", rows.Single(x => x.Subject == "Beta").Preview);
            Assert.AreEqual(alpha.Id, (await app.SearchUnifiedInboxAsync("testneedle")).Single().Id);
            Assert.AreEqual("Beta", (await app.SearchUnifiedInboxAsync("htmlneedle")).Single().Subject);
            Assert.AreEqual("Beta", (await app.SearchUnifiedInboxAsync("mlnee")).Single().Subject);
            Assert.AreEqual(alpha.Id, (await app.SearchUnifiedInboxAsync("stnee")).Single().Id);
            var file = (await app.ListAttachmentsAsync(a.Id, alpha.Id)).Single();
            CollectionAssert.AreEqual("in"u8.ToArray(), (await app.OpenAttachmentAsync(a.Id, file.Id))!.Content);
            var draft = (await app.ListDraftsAsync(a.Id)).Single();
            Assert.AreEqual("draft", draft.Subject);
            var draftFile = (await app.ListDraftAttachmentsAsync(a.Id, draft.Id)).Single();
            using var check = db.CreateCommand();
            check.CommandText = "SELECT BlobRelativePath FROM DraftAttachments WHERE Id=$id";
            check.Parameters.AddWithValue("$id", draftFile.Id);
            var draftPath = Path.Combine(f.AppDataDirectory, (string)check.ExecuteScalar()!);
            CollectionAssert.AreEqual("draft"u8.ToArray(), File.ReadAllBytes(draftPath));
            foreach (var table in new[] { "MessageSearchKeys", "MessageFts", "MessageSubstringFts" })
            {
                check.CommandText = $"SELECT count(*) FROM {table}";
                Assert.AreEqual(2L, check.ExecuteScalar());
            }
            var queued = (await app.ListOutboxAsync(a.Id)).Single();
            Assert.AreEqual(Guid.Parse("D4359AA9-A329-4A63-99C2-375094459D88"), queued.Id);
            if (i == 0)
            {
                await app.SetAccountSignatureAsync(a.Id, "preserve");
                continue;
            }
            await f.SecureStorage.StoreSecretAsync(a.CredentialHandle, Guid.NewGuid().ToString());
            await app.SendNowAsync(a.Id);
            CollectionAssert.AreEqual("out"u8.ToArray(), f.Smtp.Submitted.Single().Attachments.Single().Content);
            Assert.IsEmpty(await app.ListOutboxAsync(a.Id));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task V9_repair_is_atomic_and_preserves_signatures(bool broken)
    {
        using var f = new CoreAppFixture();
        using var db = Seed(f);
        using var command = db.CreateCommand();
        // Stop a genuine V2 at the historical V9 boundary. In particular, none
        // of the V11+ columns or indexes should exist at this point.
        command.CommandText = """
            CREATE TRIGGER interrupted BEFORE UPDATE ON SchemaVersion WHEN NEW.Version=10
            BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """;
        command.ExecuteNonQuery();
        await Assert.ThrowsExactlyAsync<SqliteException>(async () => { await using var app = await f.OpenAppAsync(); });
        db.Close();
        db.Open();
        if (!broken)
        {
            command.CommandText = "ALTER TABLE Accounts ADD COLUMN Signature TEXT NULL; UPDATE Accounts SET Signature='kept'";
            command.ExecuteNonQuery();
        }
        command.CommandText = "CREATE TRIGGER no_rebuild BEFORE UPDATE OF PreviewText ON Messages BEGIN SELECT RAISE(ABORT,'repeat'); END;";
        command.ExecuteNonQuery();
        await Assert.ThrowsExactlyAsync<SqliteException>(async () => { await using var app = await f.OpenAppAsync(); });
        command.CommandText = "SELECT Version FROM SchemaVersion";
        Assert.AreEqual(9L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Accounts') WHERE name='Signature'";
        Assert.AreEqual(broken ? 0L : 1L, command.ExecuteScalar());
        command.CommandText = "DROP TRIGGER interrupted";
        command.ExecuteNonQuery();
        for (var i = 0; i < 2; i++)
        {
            await using var app = await f.OpenAppAsync();
            var accounts = await app.ListAccountsAsync();
            Assert.AreEqual(2, accounts.Count);
            Assert.IsTrue(accounts.All(a => a.Signature == (broken ? null : "kept")));
            command.CommandText = "SELECT Version FROM SchemaVersion";
            Assert.AreEqual((long)StoreMigrator.CurrentVersion, command.ExecuteScalar());
        }
    }

    [TestMethod]
    [DataRow(11, "SELECT count(*) FROM pragma_table_info('OutboxItems') WHERE name='AttachmentCount'", 1L)]
    [DataRow(12, "SELECT count(*) FROM sqlite_master WHERE name='PendingFlags'", 1L)]
    [DataRow(13, "SELECT count(*) FROM MessageSubstringFts WHERE MessageSubstringFts MATCH 'mlnee'", 1L)]
    [DataRow(14, "SELECT count(*) FROM pragma_table_info('Mailboxes') WHERE name='InitialSyncPending'", 1L)]
    [DataRow(15, "SELECT (SELECT count(*) FROM pragma_table_info('DraftAttachments') WHERE name='ContentId')"
        + "+(SELECT count(*) FROM pragma_table_info('OutboxAttachments') WHERE name='ContentId')", 2L)]
    [DataRow(16, "SELECT count(*) FROM sqlite_master WHERE name='TransferReviews'", 1L)]
    [DataRow(17, "SELECT count(*) FROM pragma_table_info('Messages') WHERE name='BodyFetched'", 1L)]
    public async Task Each_new_checkpoint_can_resume_from_the_prior_release_step(int version, string probe, long expected)
    {
        using var f = new CoreAppFixture();
        using var db = Seed(f);
        using var command = db.CreateCommand();
        command.CommandText = $"""
            CREATE TRIGGER interrupted BEFORE UPDATE ON SchemaVersion WHEN NEW.Version={version}
            BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """;
        command.ExecuteNonQuery();
        await Assert.ThrowsExactlyAsync<SqliteException>(async () => { await using var app = await f.OpenAppAsync(); });
        command.CommandText = "SELECT Version FROM SchemaVersion";
        Assert.AreEqual(version - 1L, command.ExecuteScalar());
        command.CommandText = probe;
        Assert.AreEqual(0L, command.ExecuteScalar());
        command.CommandText = "DROP TRIGGER interrupted";
        command.ExecuteNonQuery();
        await using var reopened = await f.OpenAppAsync();
        Assert.HasCount(2, await reopened.ListAccountsAsync());
        Assert.HasCount(2, await reopened.ListUnifiedInboxAsync());
        command.CommandText = probe;
        Assert.AreEqual(expected, command.ExecuteScalar());
        command.CommandText = "SELECT AttachmentCount FROM OutboxItems";
        Assert.AreEqual(1L, command.ExecuteScalar());
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(100000)]
    public async Task Never_reinterpret_or_rewrite_an_unknown_version(int version)
    {
        using var f = new CoreAppFixture();
        using var db = Seed(f);
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"UPDATE SchemaVersion SET Version={version}";
        cmd.ExecuteNonQuery();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => { await using var app = await f.OpenAppAsync(); });
        cmd.CommandText = "SELECT Version FROM SchemaVersion";
        Assert.AreEqual((long)version, cmd.ExecuteScalar());
        cmd.CommandText = "SELECT count(*) FROM Accounts";
        Assert.AreEqual(2L, cmd.ExecuteScalar());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Simultaneous_first_open_reaches_a_single_complete_store(bool existing)
    {
        using var f = new CoreAppFixture();
        if (existing) Seed(f).Dispose();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 5).Select(async _ =>
        {
            await release.Task;
            await using var app = await f.OpenAppAsync();
            Assert.HasCount(existing ? 2 : 0, await app.ListAccountsAsync());
            Assert.HasCount(existing ? 2 : 0, await app.ListUnifiedInboxAsync());
        }).ToArray();
        release.SetResult();
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(45));
        using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Version FROM SchemaVersion";
        Assert.AreEqual((long)StoreMigrator.CurrentVersion, cmd.ExecuteScalar());
        cmd.CommandText = "PRAGMA integrity_check";
        Assert.AreEqual("ok", cmd.ExecuteScalar());
    }
}
