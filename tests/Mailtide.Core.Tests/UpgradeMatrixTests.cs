using Mailtide.Core.Store;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class UpgradeMatrixTests
{
    private const string FirstAccount = "F88A9AE2-7A17-42B4-9281-56F22039DA62";
    private const string Message = "8309C173-EF4F-4321-8961-CF34B0D4BDE4";
    private static string Database(string root) => Path.Combine(root, "mailtide.db");

    internal static SqliteConnection Inspect(string root)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Database(root), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        db.Open();
        return db;
    }

    internal static object? Query(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    internal static void CheckStore(string root, int expectedVersion)
    {
        using var db = Inspect(root);
        Assert.AreEqual("ok", Query(db, "PRAGMA integrity_check"));
        Assert.IsNull(Query(db, "PRAGMA foreign_key_check"));
        Assert.AreEqual((long)expectedVersion, Query(db, "SELECT Version FROM SchemaVersion WHERE Id=1"));
        Assert.AreEqual(1L, Query(db, "SELECT COUNT(*) FROM SchemaVersion"));
    }

    private static Task<MailtideApp> Open(string root) =>
        MailtideApp.OpenAsync(root, new FakeSecureStorage(), new FakeOAuthClient(),
            new FakeImapClientFactory(), new FakeSmtpClientFactory());

    [TestMethod]
    public async Task Future_stores_never_run_even_an_ignored_insert_or_recovery()
    {
        using var f = new CoreAppFixture();
        using (var db = ReleaseUpgradeTests.Seed(f.AppDataDirectory))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE SchemaVersion SET Version=100000;
                CREATE TABLE FutureWriteLog(Attempt TEXT NOT NULL);
                CREATE TRIGGER detect_insert BEFORE INSERT ON SchemaVersion
                BEGIN INSERT INTO FutureWriteLog VALUES('insert'); END;
                """;
            cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(Database(f.AppDataDirectory));
        var journal = Path.Combine(f.AppDataDirectory, $".sync-{Guid.NewGuid():N}-{Guid.NewGuid():N}.journal");
        File.WriteAllBytes(journal, Guid.NewGuid().ToByteArray());
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => { await using var app = await f.OpenAppAsync(); });
            Assert.IsTrue(File.Exists(journal));
            using var check = Inspect(f.AppDataDirectory);
            Assert.AreEqual(0L, Query(check, "SELECT count(*) FROM FutureWriteLog"));
            Assert.AreEqual(100000L, Query(check, "SELECT Version FROM SchemaVersion"));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Database(f.AppDataDirectory)));
        }
    }

    [TestMethod]
    [DataRow("2.25")]
    [DataRow("unknown")]
    [DataRow("4294967296")]
    public async Task A_version_must_be_a_supported_integer_before_any_step_can_run(string value)
    {
        using var f = new CoreAppFixture();
        using (var db = ReleaseUpgradeTests.Seed(f.AppDataDirectory))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "UPDATE SchemaVersion SET Version=$value";
            cmd.Parameters.AddWithValue("$value", value);
            cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(Database(f.AppDataDirectory));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => { await using var app = await f.OpenAppAsync(); });
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Database(f.AppDataDirectory)));
    }

    [TestMethod]
    public async Task An_interrupted_empty_checkpoint_table_can_be_initialized()
    {
        using var f = new CoreAppFixture();
        CreateUnversioned(f.AppDataDirectory);
        using (var db = StoreTestDatabase.Open(Database(f.AppDataDirectory)))
            Query(db, "CREATE TABLE SchemaVersion(Id INTEGER PRIMARY KEY CHECK(Id=1), Version INTEGER NOT NULL)");
        await Verify(f.AppDataDirectory, "legacy");
        await Verify(f.AppDataDirectory, "legacy");
    }

    private static void CreateUnversioned(string root)
    {
        Directory.CreateDirectory(root);
        using var db = StoreTestDatabase.Open(Database(root));
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE Accounts(Id TEXT PRIMARY KEY, DisplayName TEXT NOT NULL, EmailAddress TEXT NOT NULL,
                ImapHost TEXT NOT NULL, ImapPort INTEGER NOT NULL, SmtpHost TEXT NOT NULL, SmtpPort INTEGER NOT NULL,
                CredentialKind TEXT NOT NULL, CredentialHandle TEXT NOT NULL);
            CREATE TABLE Mailboxes(Id TEXT PRIMARY KEY, AccountId TEXT NOT NULL, Name TEXT NOT NULL,
                Path TEXT NOT NULL, Role TEXT NULL);
            CREATE TABLE Messages(Id TEXT PRIMARY KEY, AccountId TEXT NOT NULL, MailboxId TEXT NOT NULL, RemoteId TEXT NOT NULL,
                Subject TEXT NOT NULL, FromAddress TEXT NOT NULL, ReceivedAt TEXT NOT NULL, IsRead INTEGER NOT NULL, BodyText TEXT NOT NULL);
            INSERT INTO Accounts VALUES('F88A9AE2-7A17-42B4-9281-56F22039DA62','Unit','unit@example.invalid',
                '127.0.0.1',993,'127.0.0.1',465,'Password','old-handle');
            INSERT INTO Mailboxes VALUES('9317CFA1-7B58-46FE-A594-C177B29153FA','F88A9AE2-7A17-42B4-9281-56F22039DA62','INBOX','INBOX','Inbox');
            INSERT INTO Messages VALUES('8309C173-EF4F-4321-8961-CF34B0D4BDE4','F88A9AE2-7A17-42B4-9281-56F22039DA62',
                '9317CFA1-7B58-46FE-A594-C177B29153FA','1','Alpha','sender@example.invalid','2024-01-01 00:00:00+00:00',0,'testneedle');
            """;
        cmd.ExecuteNonQuery();
    }

    private static async Task Seed(string root, string version)
    {
        if (version == "empty") return;
        if (version == "legacy")
        {
            CreateUnversioned(root);
            return;
        }
        using (var db = ReleaseUpgradeTests.Seed(root))
        {
            if (version == "v9")
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    CREATE TRIGGER stop_upgrade BEFORE UPDATE ON SchemaVersion WHEN NEW.Version=10
                    BEGIN SELECT RAISE(ABORT, 'stop at V9'); END
                    """;
                cmd.ExecuteNonQuery();
                var failure = await Assert.ThrowsExactlyAsync<SqliteException>(async () => { await using var app = await Open(root); });
                Assert.AreEqual(19, failure.SqliteErrorCode);
                cmd.CommandText = "DROP TRIGGER stop_upgrade";
                cmd.ExecuteNonQuery();
                CheckStore(root, 9);
                Assert.AreEqual(0L, Query(db, "SELECT count(*) FROM pragma_table_info('Accounts') WHERE name='Signature'"));
            }
        }
        if (version == "current")
        {
            await using var app = await Open(root);
            var id = Guid.Parse(FirstAccount);
            await app.SetAccountSignatureAsync(id, "签名 Signature");
            await app.MarkReadLocallyAsync(id, Guid.Parse(Message));
        }
    }

    private static async Task Verify(string root, string version)
    {
        await using var app = await Open(root);
        var accounts = await app.ListAccountsAsync();
        var rows = await app.ListUnifiedInboxAsync();
        var count = version == "empty" ? 0 : version == "legacy" ? 1 : 2;
        Assert.HasCount(count, accounts);
        Assert.HasCount(count, rows);
        CheckStore(root, StoreMigrator.CurrentVersion);
        using var db = Inspect(root);
        foreach (var table in new[] { "MessageFts", "MessageSubstringFts", "MessageSearchKeys" })
            Assert.AreEqual((long)count, Query(db, $"SELECT COUNT(*) FROM {table}"));
        if (count == 0) return;
        var account = accounts.Single(x => x.Id == Guid.Parse(FirstAccount));
        var message = rows.Single(x => x.Id == Guid.Parse(Message));
        Assert.AreEqual(account.Id, message.AccountId);
        Assert.AreEqual("testneedle", await app.GetMessageBodyAsync(account.Id, message.Id));
        Assert.AreEqual(message.Id, (await app.SearchUnifiedInboxAsync("stnee")).Single().Id);
        Assert.AreEqual(version == "current", message.IsRead);
        Assert.AreEqual(version == "current" ? "签名 Signature" : null, account.Signature);
        Assert.AreEqual(new FlagSyncSummary(version == "current" ? 1 : 0, 0), await app.GetFlagSyncSummaryAsync(account.Id));
        if (version == "legacy")
        {
            Assert.AreEqual("old-handle", account.CredentialHandle);
            Assert.IsEmpty(await app.ListOutboxAsync(account.Id));
            return;
        }
        Assert.AreEqual("Beta", (await app.SearchUnifiedInboxAsync("mlnee")).Single().Subject);
        var file = (await app.ListAttachmentsAsync(account.Id, message.Id)).Single();
        CollectionAssert.AreEqual("in"u8.ToArray(), (await app.OpenAttachmentAsync(account.Id, file.Id))!.Content);
        Assert.AreEqual("draft", (await app.ListDraftsAsync(account.Id)).Single().Subject);
        Assert.AreEqual(OutboxItemState.Queued, (await app.ListOutboxAsync(account.Id)).Single().State);
        foreach (var (table, data) in new[] { ("DraftAttachments", "draft"), ("OutboxAttachments", "out") })
        {
            var path = (string)Query(db, $"SELECT BlobRelativePath FROM {table}")!;
            Assert.AreEqual(data, File.ReadAllText(Path.Combine(root, path)));
        }
    }

    [TestMethod]
    public async Task Two_processes_open_the_same_store_then_two_more_reopens_verify_all_rows()
    {
        const string method = nameof(Two_processes_open_the_same_store_then_two_more_reopens_verify_all_rows);
        if (ProcessJob.Current<UpgradeMatrixTests>(method) is { } job)
        {
            await job.PauseAsync();
            await Verify(job.Store, job.Action);
            return;
        }

        foreach (var version in new[] { "empty", "legacy", "v2", "v9", "current" })
        {
            using var workspace = new ProcessWorkspace();
            await Seed(workspace.Store, version);
            await using var first = workspace.Start<UpgradeMatrixTests>(method, version);
            await using var second = workspace.Start<UpgradeMatrixTests>(method, version);
            await Task.WhenAll(first.WaitAtBarrierAsync(), second.WaitAtBarrierAsync());
            await Task.WhenAll(first.FinishAsync(), second.FinishAsync());
            await Verify(workspace.Store, version);
            await Verify(workspace.Store, version);
        }
    }
}
