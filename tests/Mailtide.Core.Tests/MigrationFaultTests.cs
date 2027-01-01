using System.Data.Common;
using Mailtide.Core.Store;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Mailtide.Core.Tests.UpgradeMatrixTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class MigrationFaultTests
{
    private sealed class Boundary(string fault, CancellationTokenSource stop) : DbCommandInterceptor
    {
        public int Checkpoints { get; private set; }
        public bool Rebuilt { get; private set; }
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("CREATE VIRTUAL TABLE MessageSubstringFts", StringComparison.Ordinal))
            {
                Rebuilt = true;
                if (fault == "cancel-index") stop.Cancel();
            }
            if (command.CommandText.StartsWith("UPDATE SchemaVersion SET Version = 9 ", StringComparison.Ordinal))
            {
                // Keep a defective migrator from looping forever on an ignored UPDATE.
                if (++Checkpoints > 1) throw new IOException("Repeated the same migration without advancing.");
                if (fault == "cancel-version") stop.Cancel();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class LostReply : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) => throw new IOException("Lost a committed migration response.");
    }

    private static async Task StopAfterV8(CoreAppFixture f)
    {
        using var db = ReleaseUpgradeTests.Seed(f.AppDataDirectory);
        Query(db, """
            CREATE TRIGGER halt BEFORE UPDATE ON SchemaVersion WHEN NEW.Version=9
            BEGIN SELECT RAISE(ABORT, 'stop V9'); END
            """);
        var ex = await Assert.ThrowsExactlyAsync<SqliteException>(async () => { await using var app = await f.OpenAppAsync(); });
        Assert.AreEqual(19, ex.SqliteErrorCode);
        Query(db, "DROP TRIGGER halt");
        CheckStore(f.AppDataDirectory, 8);
    }

    [TestMethod]
    [DataRow("full")]
    [DataRow("index-name")]
    [DataRow("cancel-index")]
    [DataRow("cancel-version")]
    [DataRow("ignored")]
    [DataRow("jump")]
    [DataRow("committed")]
    public async Task Failure_at_a_real_migration_boundary_keeps_the_last_complete_checkpoint(string fault)
    {
        using var fixture = new CoreAppFixture();
        await StopAfterV8(fixture);
        var root = fixture.AppDataDirectory;
        var path = Path.Combine(root, "mailtide.db");
        using var stop = new CancellationTokenSource();
        var boundary = new Boundary(fault, stop);
        using (var sql = StoreTestDatabase.Open(path))
        {
            switch (fault)
            {
                case "full":
                    // Bound this connection to its existing pages. The system disk
                    // and other databases are unaffected.
                    Query(sql, "VACUUM");
                    var pages = (long)Query(sql, "PRAGMA page_count")!;
                    Assert.AreEqual(pages, Query(sql, $"PRAGMA max_page_count={pages}"));
                    break;
                case "index-name":
                    Query(sql, "CREATE TABLE IX_Messages_MailboxId(Reserved TEXT PRIMARY KEY)");
                    break;
                case "ignored":
                    Query(sql, "CREATE TRIGGER skip BEFORE UPDATE ON SchemaVersion BEGIN SELECT RAISE(IGNORE); END");
                    break;
                case "jump":
                    Query(sql, """
                        CREATE TRIGGER skip AFTER UPDATE ON SchemaVersion WHEN NEW.Version=9
                        BEGIN UPDATE SchemaVersion SET Version=14; END
                        """);
                    break;
            }

            var options = new DbContextOptionsBuilder<MailtideDbContext>().UseSqlite(sql).AddInterceptors(boundary);
            if (fault == "committed") options.AddInterceptors(new LostReply());
            await using var db = new MailtideDbContext(options.Options);
            Task Open() => StoreMigrator.ApplyAsync(db, stop.Token);
            switch (fault)
            {
                case "full" or "index-name":
                    var error = await Assert.ThrowsExactlyAsync<SqliteException>(Open);
                    Assert.AreEqual(fault == "full" ? 13 : 1, error.SqliteErrorCode);
                    if (fault == "index-name") StringAssert.Contains(error.Message, "IX_Messages_MailboxId");
                    break;
                case "cancel-index" or "cancel-version":
                    await Assert.ThrowsAsync<OperationCanceledException>(Open);
                    Assert.IsTrue(stop.IsCancellationRequested);
                    break;
                case "ignored" or "jump":
                    var invalid = await Assert.ThrowsExactlyAsync<InvalidDataException>(Open);
                    StringAssert.Contains(invalid.Message, "checkpoint");
                    break;
                case "committed":
                    await Assert.ThrowsExactlyAsync<IOException>(Open);
                    break;
                default: Assert.Fail(); break;
            }
            if (fault is not ("full" or "index-name")) Assert.IsTrue(boundary.Rebuilt);
            Assert.AreEqual(fault is "full" or "index-name" or "cancel-index" ? 0 : 1, boundary.Checkpoints);
        }

        bool committed = fault == "committed";
        CheckStore(root, committed ? 9 : 8);
        using (var inspect = Inspect(root))
        {
            Assert.AreEqual("testneedle", Query(inspect, "SELECT BodyText FROM Messages WHERE Subject='Alpha'"));
            Assert.AreEqual("payload", Query(inspect, "SELECT BodyText FROM Drafts"));
            Assert.AreEqual(1L, Query(inspect, "SELECT COUNT(*) FROM OutboxItems WHERE State='Queued'"));
            Assert.AreEqual(committed ? 1L : 0L, Query(inspect,
                "SELECT count(*) FROM pragma_table_info('Messages') WHERE name='PreviewText'"));
            Assert.AreEqual(committed ? 1L : 0L, Query(inspect,
                "SELECT count(*) FROM sqlite_schema WHERE name='MessageSearchKeys'"));
        }
        using (var clean = StoreTestDatabase.Open(path))
        {
            if (fault == "index-name") Query(clean, "DROP TABLE IX_Messages_MailboxId");
            if (fault is "ignored" or "jump") Query(clean, "DROP TRIGGER skip");
        }
        for (int i = 0; i < 2; i++)
        {
            await using var app = await fixture.OpenAppAsync();
            Assert.AreEqual("Alpha", (await app.SearchUnifiedInboxAsync("stnee")).Single().Subject);
            Assert.AreEqual("Beta", (await app.SearchUnifiedInboxAsync("mlnee")).Single().Subject);
            var id = (await app.ListAccountsAsync()).Single(a => a.DisplayName == "Unit").Id;
            Assert.AreEqual("payload", (await app.ListDraftsAsync(id)).Single().BodyText);
            Assert.AreEqual(OutboxItemState.Queued, (await app.ListOutboxAsync(id)).Single().State);
            CheckStore(root, StoreMigrator.CurrentVersion);
        }
    }
}
