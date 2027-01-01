using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;
using Microsoft.Data.Sqlite;

namespace Mailtide.Desktop.Tests;

[TestClass]
public sealed class SearchExpectationTests
{
    // Each digit is a synthetic UID in INBOX, except 7 which is Lab/1.
    // Columns specify Message order, thread representative order and the actual
    // reading targets. The parent's newer reply is 6 and may not itself match.
    private static readonly (string Query, string Messages, string Threads, string Open)[] Cases =
    [
        ("郵", "3", "3", "3"),
        ("中文", "31", "63", "13"),
        ("都中文", "1", "6", "1"),
        ("v7", "1", "6", "1"),
        ("V7A", "1", "6", "1"),
        ("_%'", "1", "6", "1"),
        ("%'", "1", "6", "1"),
        ("👍🏽", "5", "5", "5"),
        ("cafe", "31", "63", "13"),
        ("fé", "31", "63", "13"),
        ("AFÉ", "31", "63", "13"),
        ("-afé", "6542", "6542", "6542"),
        ("afe\u0301", "31", "63", "13"),
        ("cafe\u0301", "31", "63", "13"),
        ("subject:café", "31", "63", "13"),
        ("subject:\"CAFÉ 星河\"", "31", "63", "13"),
        ("subject:\"Cafe\u0301 星河\"", "31", "63", "13"),
        ("-subject:café", "6542", "6542", "6542"),
        ("-中文", "6542", "6542", "6542"),
        ("has:attachment", "41", "64", "14"),
        ("-has:attachment", "6532", "6532", "6532"),
        ("has:attachment -filename:note", "1", "6", "1"),
        ("filename:\"résumé 中文.pdf\"", "1", "6", "1"),
        ("file:TXT", "4", "4", "4"),
        ("résumé", "1", "6", "1"),
        ("has:attachment from:ada 中文", "1", "6", "1"),
        ("is:unread -has:attachment", "5", "5", "5"),
        ("-is:read", "51", "65", "15"),
        ("is:starred", "1", "6", "1"),
        ("-is:flagged is:read", "6432", "6432", "6432"),
        ("is:unread is:read", "", "", ""),
        ("after:2026-04-01 before:2026-04-02", "431", "643", "143"),
        ("on:2026-04-01", "431", "643", "143"),
        ("before:2026-04-01", "2", "2", "2"),
        ("after:2026-04-02", "65", "65", "65"),
        ("on:2026-04-02 is:unread", "5", "5", "5"),
        ("-on:2026-04-01", "652", "652", "652"),
        ("-before:2026-04-02", "65", "65", "65"),
        ("-after:2026-04-01", "2", "2", "2"),
        ("larger:1k", "543", "543", "543"),
        ("smaller:1024", "62", "62", "62"),
        ("-larger:1k", "612", "62", "62"),
        ("-smaller:1k", "5431", "6543", "1543"),
        ("msgid:<SHARED@host.invalid>", "1", "6", "1"),
        ("-msgid:shared@host.invalid", "65432", "65432", "65432"),
        ("rfc822msgid:unknown", "", "", ""),
        ("from:me", "3", "3", "3"),
        ("to:me", "431", "643", "143"),
        ("cc:me", "3", "3", "3"),
        ("bcc:me", "4", "4", "4"),
        ("-from:me", "65412", "6542", "6542"),
        ("-to:me", "652", "652", "652"),
        ("-cc:me", "65412", "6542", "6542"),
        ("-bcc:me", "65312", "6532", "6532"),
        ("to:初雪", "1", "6", "1"),
        ("cc:冬日", "3", "3", "3"),
        ("bcc:江南", "4", "4", "4"),
        ("-to:初雪 -cc:冬日 -bcc:江南", "652", "652", "652"),
        ("to:helper", "53", "53", "53"),
        ("cc:anna", "3", "3", "3"),
        ("bcc:guest", "5", "5", "5"),
        ("-from:ada -from:joanna", "6543", "6543", "6543"),
        ("from:ada from:joanna", "", "", ""),
        ("subject:星河 subject:CAFE\u0301", "31", "63", "13"),
        ("after:2026-04-02 after:2026-04-01", "65", "65", "65"),
        ("before:2026-04-01 before:2026-04-02", "2", "2", "2"),
        ("-from:ada -to:joanna", "543", "543", "543"),
        ("中文 OR from:ada OR is:unread", "531", "653", "153"),
        ("has:attachment OR is:read", "64312", "6432", "6432"),
        ("in:anywhere -in:inbox", "7", "7", "7"),
        ("in:anywhere -label:Lab", "654312", "65432", "65432"),
        ("-in:inbox", "", "", ""),
        ("-in:anywhere", "", "", ""),
        ("in:inbox msgid:shared", "1", "6", "1"),
        ("label:Lab msgid:shared", "7", "7", "7"),
        ("in:anywhere msgid:shared", "71", "76", "71"),
        ("in:Lab has:attachment OR subject:星河", "731", "763", "713"),
        ("attributeonly", "", "", ""),
        ("unrepresented", "", "", ""),
    ];

    private const string Me = "anna@example.invalid";
    private const string Root = "<shared@host.invalid>";

    private static RemoteMessage[] Input(DateTimeOffset day, byte seed) =>
    [
        new("1", "CAFE\u0301 星河", "Ada <ada@sender.invalid>", day, false, $"到达 京都中文 _%' rv7a Alpha {seed}")
        {
            InternetMessageId = Root, IsFlagged = true, SizeBytes = 1024,
            ToAddresses = [$"初雪 <{Me}>"],
            Attachments = [new("RE\u0301SUME\u0301 中文.pdf", "application/pdf", [seed, 1])],
        },
        new("2", "Early", "joanna@example.invalid", day.AddTicks(-1), true, $"Before coffee wx {seed}")
        {
            SizeBytes = 512, ToAddresses = ["joanna@example.invalid"],
        },
        new("3", "café 星河", "ANNA@example.invalid", day.AddHours(12), true, $"visible flat {seed}")
        {
            BodyHtml = "<p title='attributeonly'>郵 中文</p>", SizeBytes = 1025,
            ToAddresses = ["helper@example.invalid"], CcAddresses = ["other@host.invalid", $"冬日 <{Me}>"],
        },
        new("4", "Quiet", "\"anna@example.invalid\" <sender@host.invalid>", day.AddDays(1).AddTicks(-1),
            true, $"Quiet {seed}")
        {
            SizeBytes = 1536, BccAddresses = [$"江南 <{Me}>"], Attachments = [new("note.txt", "text/plain", [seed, 4])],
        },
        new("5", "新日", "megan@host.invalid", day.AddDays(1), false, $"👍🏽 welcome {seed}")
        {
            SizeBytes = 2048, ToAddresses = ["helper@example.invalid"], BccAddresses = ["guest@host.invalid"],
        },
        new("6", "Re: 不匹配", "other@host.invalid", day.AddDays(1).AddSeconds(1), true, $"Reply {seed}")
        {
            SizeBytes = 256, References = [Root], InternetMessageId = "<reply@host.invalid>",
            ToAddresses = ["joanna@example.invalid"],
        },
    ];

    private static async Task<Guid> SeedAsync(
        DesktopAppFixture f, MailtideApp app, byte seed)
    {
        var date = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero).AddDays((seed - 1) * 7);
        var messages = Input(date, seed);
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Lab", "Lab", null));
        f.Imap.SeedMessages("INBOX", messages);
        f.Imap.SeedMessages("Lab", messages[0] with
        {
            ReceivedAt = date.AddDays(2), BodyText = $"Lab {seed}",
            Attachments = [new("RE\u0301SUME\u0301 中文.pdf", "application/pdf", [seed, 7])],
        });
        var a = await app.AddManualAccountAsync(new("Same", Me, "imap.example.invalid", 993,
            "smtp.example.invalid", 465, "synthetic"));
        await app.SyncNowAsync(a.Id);
        return a.Id;
    }

    private static Dictionary<Guid, char> Ids(string directory, Guid a, Guid b)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "mailtide.db"), Pooling = false, Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.Id, m.AccountId, m.RemoteId, b.Path, m.BodyText
            FROM Messages m JOIN Mailboxes b ON b.Id=m.MailboxId AND b.AccountId=m.AccountId
            """;
        using var r = cmd.ExecuteReader();
        var keys = new Dictionary<Guid, char>();
        while (r.Read())
        {
            var owner = r.GetGuid(1);
            Assert.IsTrue(owner == a || owner == b);
            Assert.EndsWith(owner == a ? " 1" : " 2", r.GetString(4));
            var digit = r.GetString(3) switch
            {
                "INBOX" => r.GetString(2).Single(),
                "Lab" when r.GetString(2) == "1" => '7',
                _ => throw new AssertFailedException("Unexpected Mailbox."),
            };
            keys.Add(r.GetGuid(0), owner == a ? digit : (char)('A' + digit - '1'));
        }
        Assert.AreEqual("1234567ABCDEFG", new string(keys.Values.Order().ToArray()));
        return keys;
    }

    [TestMethod]
    public async Task Stored_and_listed_hits_follow_the_hand_written_table_even_when_identity_fields_collide()
    {
        using var f = new DesktopAppFixture();
        Guid a, b;
        await using (var first = await f.OpenAppAsync())
        {
            a = await SeedAsync(f, first, 1);
            b = await SeedAsync(f, first, 2);
        }
        var ids = Ids(f.AppDataDirectory, a, b);
        var connects = f.Imap.ConnectAttempts;
        f.Imap.FailWith = new IOException("Offline.");
        await using var app = await f.OpenAppAsync();
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        var inbox = shell.Mailboxes.Single(m => m.Role == MailboxRole.Inbox).Id;
        await shell.SelectMailboxAsync(inbox);
        var failures = new List<string>();
        var rows = new List<object>();
        string Keys(IEnumerable<MessageInfo> items) => new(items.Select(m => ids[m.Id]).ToArray());
        foreach (var (query, messages, threads, open) in Cases)
        {
            var found = Keys(await app.SearchMessagesAsync(a, inbox, query));
            await shell.SearchAsync(query);
            var listed = Keys(shell.Messages);
            var latest = Keys(shell.Threads.Select(t => t.Latest));
            var target = new string(shell.Threads.Select(t => ids[shell.SearchOpenMessageId(t)]).ToArray());
            var members = string.Join("/", shell.Threads.Select(t => Keys(t.Messages)));
            var expectedMembers = string.Join("/", threads.Select(c => c == '6' ? "61" : c.ToString()));
            rows.Add(new { query, messages, threads, open, found, listed, latest, target, members });
            if ((messages, messages, threads, open, expectedMembers) != (found, listed, latest, target, members))
                failures.Add($"{query} wanted {messages}:{threads}:{open}:{expectedMembers}, got " +
                    $"{found}/{listed}:{latest}:{target}:{members}");
        }
        await shell.ShowUnifiedInboxAsync();
        await shell.SearchAsync("msgid:shared");
        Assert.AreEqual("A1", Keys(shell.Messages));
        Assert.AreEqual("F6", Keys(shell.Threads.Select(t => t.Latest)));
        Assert.AreEqual("FA/61", string.Join("/", shell.Threads.Select(t => Keys(t.Messages))));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => shell.SearchAsync("in:anywhere", cancelled.Token));
        Assert.AreEqual("A1", Keys(shell.Messages));
        await shell.SelectAccountAsync(b);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(m => m.Name == "Lab").Id);
        await shell.SearchAsync("msgid:shared");
        Assert.AreEqual("G", Keys(shell.Messages));
        Assert.AreEqual(connects, f.Imap.ConnectAttempts);
        new JourneyEvidence("search-table").Write("offline", new { ids, rows, failures, connects });
        Assert.IsEmpty(failures, string.Join(Environment.NewLine, failures));
    }


    [TestMethod]
    public async Task Swapping_or_clauses_preserves_the_order_of_identical_headers()
    {
        using var f = new DesktopAppFixture();
        var date = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX",
            new RemoteMessage("1", "Shared", Me, date, true, "leftmark"),
            new RemoteMessage("2", "Shared", Me, date, true, "rightmark"),
            new RemoteMessage("3", "Shared", Me, date, true, "midmark"));
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(new("Same", Me, "imap.example.invalid", 993,
            "smtp.example.invalid", 465, "synthetic"))).Id;
        await app.SyncNowAsync(a);
        var inbox = (await app.ListMailboxesAsync(a)).Single(m => m.Role == MailboxRole.Inbox);
        var ids = (await app.ListMessagesAsync(a, inbox.Id)).Select(m => m.Id).Order().ToArray();
        Assert.HasCount(3, ids);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        await shell.SelectMailboxAsync(inbox.Id);
        foreach (var query in new[] { "leftmark OR rightmark OR midmark", "midmark OR rightmark OR leftmark", "mark" })
        {
            await shell.SearchAsync(query);
            CollectionAssert.AreEqual(ids, shell.Messages.Select(m => m.Id).ToArray(), query);
            CollectionAssert.AreEqual(ids, shell.Threads.Select(t => t.Latest.Id).ToArray(), query);
            CollectionAssert.AreEqual(ids, (await app.SearchUnifiedInboxAsync(query)).Select(m => m.Id).ToArray(), query);
        }
        await shell.SearchAsync("");
        CollectionAssert.AreEqual(ids, shell.Threads.Select(t => t.Latest.Id).ToArray());
    }
}
