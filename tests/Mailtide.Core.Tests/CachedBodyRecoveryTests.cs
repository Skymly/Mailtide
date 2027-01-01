using Mailtide.Core.Imap;
using Microsoft.Data.Sqlite;
using static Mailtide.Core.Tests.ImapScheduleTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class CachedBodyRecoveryTests
{
    [TestMethod]
    [DataRow("empty")]
    [DataRow("html")]
    [DataRow("text")]
    public async Task A_confirmed_response_is_durable_but_a_failed_index_write_never_confirms_it(string kind)
    {
        using var f = new CoreAppFixture();
        var remote = A.Messages(1).Single() with { BodyText = "", BodyHtml = null, Attachments = [] };
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages("INBOX", remote);
        Guid owner;
        MessageInfo row;
        await using (var app = await f.OpenAppAsync())
        {
            owner = (await app.AddManualAccountAsync(A.Login)).Id;
            await app.SyncNowAsync(owner);
            row = (await app.ListUnifiedInboxAsync()).Single();
            f.Imap.SeedMessages("INBOX", remote with
            {
                BodyText = kind == "text" ? "recovered" : "",
                BodyHtml = kind == "html" ? "<p>recovered</p>" : null
            });

            using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER body_rollback BEFORE INSERT ON MessageSearchKeys
                BEGIN SELECT RAISE(ABORT,'index not available'); END
                """;
            command.ExecuteNonQuery();
            await Assert.ThrowsExactlyAsync<SqliteException>(() => app.FetchMessageBodyAsync(owner, row.Id));
            Assert.AreEqual("", await app.GetMessageBodyAsync(owner, row.Id));
            command.CommandText = "DROP TRIGGER body_rollback";
            command.ExecuteNonQuery();
        }

        static long State(CoreAppFixture f)
        {
            using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var query = db.CreateCommand();
            query.CommandText = "SELECT BodyFetched FROM Messages";
            return (long)query.ExecuteScalar()!;
        }
        var rolledBack = State(f);
        Assert.AreEqual(0L, rolledBack);
        await using (var retry = await f.OpenAppAsync())
        {
            await retry.FetchMessageBodyAsync(owner, row.Id);
        }
        f.SecureStorage.BeforeRead = (_, _) => throw new IOException("offline");
        await using var reopened = await f.OpenAppAsync();
        var saved = State(f);
        Assert.AreEqual(1L, saved);
        var current = (await reopened.ListUnifiedInboxAsync()).Single();
        var member = (await reopened.ReadConversationAsync([current])).Single();
        Assert.AreEqual((owner, row.Id), member.Key);
        var body = await reopened.GetMessageBodyAsync(owner, row.Id);
        Assert.AreEqual(kind == "empty" ? "" : "recovered", body);
        Assert.AreEqual(body, member.Value.Text);
        Assert.AreEqual(body, current.Preview);
        var indexed = (await reopened.SearchUnifiedInboxAsync("recovered")).Select(r => r.Id).ToArray();
        CollectionAssert.AreEqual(kind == "empty" ? Array.Empty<Guid>() : new[] { row.Id }, indexed);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("body-recovery", new { kind, rolledBack, saved, body, row.Id, indexed });
    }
}
