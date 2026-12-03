using System.Diagnostics;
using Mailtide.Core.Imap;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

// Run alone in Release with MAILTIDE_SCALE_REPORT set to an output file.
// Each sample starts with an independently seeded V8 database.
[TestClass]
[DoNotParallelize]
public sealed class LargeStoreBenchmark
{
    [TestMethod]
    public async Task Measure_populated_store()
    {
        var report = Environment.GetEnvironmentVariable("MAILTIDE_SCALE_REPORT");
        if (string.IsNullOrWhiteSpace(report))
        {
            return;
        }

        File.WriteAllText(report, "operation,sample,milliseconds,allocated_bytes\n");
        for (var sample = 0; sample < 4; sample++)
        {
            using var fixture = new CoreAppFixture();
            var path = Path.Combine(fixture.AppDataDirectory, "mailtide.db");
            using var plans = sample == 0 ? new SqliteQueryPlans(path) : null;
            var accounts = new List<Guid>();
            await using (var setup = await fixture.OpenAppAsync())
            {
                fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
                for (var index = 0; index < 3; index++)
                {
                    var account = await setup.AddManualAccountAsync(new ManualAccountDraft(
                        $"Account {index}", $"person{index}@example.org", "imap.example.org", 993,
                        "smtp.example.org", 587, "test"));
                    accounts.Add(account.Id);
                    await setup.SyncNowAsync(account.Id);
                }
            }

            using (var seed = StoreTestDatabase.Open(path))
            {
                SeedVersionEight(seed);
            }

            async Task Measure(string name, Func<Task> action)
            {
                plans?.Plans.Clear();
                var allocated = GC.GetTotalAllocatedBytes(true);
                var start = Stopwatch.GetTimestamp();
                await action();
                var elapsed = Stopwatch.GetElapsedTime(start);
                var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
                File.AppendAllText(report, FormattableString.Invariant(
                    $"{name},{sample},{elapsed.TotalMilliseconds:F3},{bytes}\n"));
                if (plans is not null)
                {
                    foreach (var plan in plans.Plans.Where(p => p.Value.Length > 0))
                    {
                        File.AppendAllText(report, $"# {name}: {string.Join(" | ", plan.Value)}\n");
                    }
                }
            }

            MailtideApp? opened = null;
            await Measure("Open V8", async () => opened = await fixture.OpenAppAsync());
            await using var app = opened!;
            var mailbox = (await app.ListMailboxesAsync(accounts[0])).Single().Id;
            if (sample == 0)
            {
                using var connection = StoreTestDatabase.Open(path);
                using var size = connection.CreateCommand();
                size.CommandText = "SELECT page_size * page_count FROM pragma_page_size(), pragma_page_count()";
                File.AppendAllText(report, $"# Store bytes after open: {size.ExecuteScalar()}\n");
                foreach (var sql in PlanProbes)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
                    using var rows = command.ExecuteReader();
                    while (rows.Read())
                    {
                        File.AppendAllText(report, $"# {sql} | {rows.GetString(3)}\n");
                    }
                }
            }

            await Measure("Mailboxes", () => app.ListMailboxesAsync(accounts[0]));
            await Measure("Mailbox list", () => app.ListMessagesAsync(accounts[0], mailbox));
            await Measure("Mailbox threads", () => app.ListMailboxThreadsAsync(accounts[0], mailbox));
            await Measure("Unified list", () => app.ListUnifiedInboxAsync());
            await Measure("Unified threads", () => app.ListUnifiedInboxThreadsAsync());
            foreach (var query in new[] { "is:unread", "has:attachment", "from:billing", "needle" })
            {
                await Measure("Mailbox " + query, () => app.SearchMessagesAsync(accounts[0], mailbox, query));
                await Measure("Unified " + query, () => app.SearchUnifiedInboxAsync(query));
            }

            Assert.HasCount(6000, await app.ListMessagesAsync(accounts[0], mailbox));
            Assert.HasCount(10000, await app.ListUnifiedInboxAsync());
            Assert.HasCount(2000, await app.SearchUnifiedInboxAsync("has:attachment"));

            var last = accounts[2];
            fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 2 });
            async Task Sync()
            {
                await app.SyncNowAsync(last);
                var status = app.GetAccountStatus(last);
                Assert.AreEqual(AccountSyncState.Idle, status.State, status.ErrorMessage);
            }

            await Measure("Invalidate 2000", Sync);
            fixture.Imap.SeedMessages("INBOX", Enumerable.Range(1, 1000).Select(index =>
                new RemoteMessage(index.ToString(), $"New {index}", "person@example.org",
                    DateTimeOffset.UnixEpoch.AddMinutes(index), false, "New body")).ToArray());
            await Measure("Insert 1000", Sync);
            fixture.Imap.FetchedRemoteIds.Clear();
            await Measure("Unchanged 1000", Sync);
            Assert.IsEmpty(fixture.Imap.FetchedRemoteIds);
            Assert.HasCount(1000, await app.ListMessagesAsync(last, (await app.ListMailboxesAsync(last)).Single().Id));
        }
    }

    private static readonly string[] PlanProbes =
    [
        "SELECT MailboxId, count(*) FROM Messages WHERE AccountId='A' AND NOT IsRead GROUP BY MailboxId",
        "SELECT Id FROM Messages WHERE MailboxId IN (SELECT Id FROM Mailboxes WHERE Role='Inbox')",
        "SELECT EXISTS (SELECT 1 FROM Attachments WHERE MessageId='M' AND instr(lower(FileName),'pdf') > 0)",
        "SELECT MessageId FROM MessageFts WHERE MessageFts MATCH 'needle*'",
    ];

    private static void SeedVersionEight(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        StoreTestDatabase.RestoreV8Schema(command);

        command.Parameters.AddWithValue("$html", "<p>" + string.Concat(Enumerable.Repeat("Newsletter issue. ", 6000)) + "</p>");
        command.Parameters.AddWithValue("$body", string.Concat(Enumerable.Repeat("Project progress this week. ", 18)));
        command.CommandText = """
            WITH RECURSIVE seq(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM seq WHERE n<10000),
            boxes AS (SELECT *, row_number() OVER (ORDER BY rowid) AS ordinal FROM Mailboxes)
            INSERT INTO Messages (Id, AccountId, MailboxId, RemoteId, Subject, FromAddress, ReceivedAt, IsRead,
                BodyText, BodyHtml, IsFlagged, ReferencesJson, InternetMessageId, ToAddresses, CcAddresses,
                BccAddresses, ReplyToAddresses, SizeBytes)
            SELECT printf('00000000-0000-0000-0000-%012d',n), AccountId, Id, cast(n AS text), 'Update '||n,
                CASE WHEN n%8=0 THEN 'billing@example.org' ELSE 'person@example.org' END,
                '2026-01-01 00:00:00+00:00', n%2,
                CASE WHEN n%100=0 THEN '' ELSE $body || CASE WHEN n%37=0 THEN 'needle' ELSE '' END END,
                CASE WHEN n%100=0 THEN $html END, 0,
                CASE WHEN n%3=1 THEN '["<msg'||(n-1)||'>"]' ELSE '[]' END, '<msg'||n||'>',
                '["person@example.org"]','[]','[]','[]',512
            FROM seq JOIN boxes ON ordinal=CASE WHEN n<=6000 THEN 1 WHEN n<=8000 THEN 2 ELSE 3 END;
            INSERT INTO Attachments (Id,AccountId,MessageId,FileName,ContentType,BlobRelativePath,ContentOmitted)
            SELECT Id,AccountId,Id,'invoice.pdf','application/pdf','omitted/'||RemoteId,1
            FROM Messages WHERE rowid%5=0;
            INSERT INTO MessageFts (MessageId,Subject,FromAddress,BodyText,HtmlText)
            SELECT lower(Id),Subject,FromAddress,BodyText,coalesce(substr(BodyHtml,4,length(BodyHtml)-7),'') FROM Messages;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
