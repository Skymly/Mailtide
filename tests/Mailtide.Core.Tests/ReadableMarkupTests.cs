using System.Text;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Microsoft.Data.Sqlite;
using static Mailtide.Core.Tests.ImapScheduleTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ReadableMarkupTests
{
    private const string Markup = """
        <html><head><style>.noisy{display:none}</style><title>internal</title></head><body>
        <p title="1 > 0">日<b>用</b>邮件 co<i>oper</i>ate &amp; café。</p><div>UniqueParagraph</div>
        <script>scriptmarker</script><blockquote>OneQuote</blockquote></body></html>
        """;
    private const string Plain = "日用邮件 cooperate & café。 UniqueParagraph OneQuote";

    [TestMethod]
    public void Tags_are_not_words_and_highlighting_does_not_edit_entities_or_attributes()
    {
        Assert.AreEqual(Plain, HtmlText.Strip(Markup));
        const string source = "<p title='1 > amp'>A &amp; B and amp</p>";
        foreach (var term in new[] { "amp", "&", "B" })
        {
            var highlighted = HtmlText.Highlight(source, term, 0);
            Assert.AreEqual("A & B and amp", HtmlText.Strip(highlighted));
            Assert.AreEqual(1, highlighted.Split("<mark").Length - 1, highlighted);
            Assert.Contains("<mark class=\"mailtide-current\">", highlighted);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Complete_html_only_and_multipart_mail_keeps_one_copy_of_each_visible_passage(bool dual)
    {
        const string first = "From: Ada <ada@example.invalid>\r\nTo: User <alpha@example.invalid>\r\n"
            + "Subject: Sample\r\nMIME-Version: 1.0\r\nMessage-ID: <markup@example.invalid>\r\n";
        var htmlPart = "Content-Type: text/html; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"
            + Convert.ToBase64String(Encoding.UTF8.GetBytes(Markup.ReplaceLineEndings("\r\n")));
        var bytes = Encoding.ASCII.GetBytes(first + (dual
            ? "Content-Type: multipart/alternative; boundary=choice\r\n\r\n--choice\r\n"
                + "Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"
                + Convert.ToBase64String(Encoding.UTF8.GetBytes(Plain)) + "\r\n--choice\r\n"
                + htmlPart + "\r\n--choice--\r\n"
            : htmlPart + "\r\n"));
        var box = Seed(1);
        await using var server = Start(box with { Messages = [box.Messages.Single() with { MimeBytes = bytes }] });
        using var f = new CoreAppFixture();
        Guid a;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(a);
        }

        f.SecureStorage.BeforeRead = (_, _) => throw new IOException("offline");
        await using var offline = await OpenAsync(f);
        var message = (await offline.ListUnifiedInboxAsync()).Single();
        Assert.AreEqual(Plain, await offline.GetMessageBodyAsync(a, message.Id));
        // MIME uses CRLF on the wire. MimeKit decodes text with the platform line ending.
        Assert.AreEqual(Markup.ReplaceLineEndings(Environment.NewLine), await offline.GetMessageHtmlAsync(a, message.Id));
        var reply = await offline.StartReplyAsync(a, message.Id);
        var forward = await offline.StartForwardAsync(a, message.Id);
        foreach (var term in new[] { "日用邮件", "cooperate", "UniqueParagraph", "OneQuote" })
        {
            Assert.AreEqual(message.Id, (await offline.SearchUnifiedInboxAsync(term)).Single().Id);
            Assert.AreEqual(1, reply.BodyText.Split(term).Length - 1);
            Assert.AreEqual(1, forward.BodyText.Split(term).Length - 1);
        }
        Assert.IsEmpty(await offline.SearchUnifiedInboxAsync("scriptmarker"));
        Assert.IsEmpty(await offline.SearchUnifiedInboxAsync("noisy"));
        using var eml = new MemoryStream();
        await offline.WriteMessageRfc822Async(a, message.Id, eml);
        Assert.AreEqual(1, server.BodyRequests);
        SyntheticEvidence.Write("readable", new
        {
            dual, plain = Plain, html = Markup, export = Convert.ToBase64String(eml.ToArray()),
            reply = reply.BodyText, forward = forward.BodyText, server.BodyRequests
        });
    }

    [TestMethod]
    public async Task Upgrading_the_html_search_projection_is_atomic_and_keeps_message_search_keys()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages("INBOX", A.Messages(1).Single() with { BodyText = "", BodyHtml = Markup });
        Guid message;
        await using (var seed = await f.OpenAppAsync())
        {
            var a = (await seed.AddManualAccountAsync(A.Login)).Id;
            await seed.SyncNowAsync(a);
            message = (await seed.ListUnifiedInboxAsync()).Single().Id;
        }

        using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
        using var cmd = db.CreateCommand();
        object Read(string sql) { cmd.CommandText = sql; return cmd.ExecuteScalar()!; }
        // Historical V17 shape with a pre-tokenizer projection. Everything
        // after setup is checked through normal opens and read-only queries.
        cmd.CommandText = """
            UPDATE SchemaVersion SET Version=17;
            UPDATE Messages SET PreviewText='co oper ate';
            UPDATE MessageFts SET HtmlText='co oper ate';
            INSERT OR REPLACE INTO MessageSubstringFts(rowid,Subject,FromAddress,BodyText)
                SELECT rowid,lower(Subject),lower(FromAddress),lower(HtmlText) FROM MessageFts;
            CREATE TRIGGER no_html_commit BEFORE UPDATE ON SchemaVersion WHEN NEW.Version=18
                BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """;
        cmd.ExecuteNonQuery();
        var key = Read("SELECT SearchId FROM MessageSearchKeys");
        await Assert.ThrowsExactlyAsync<SqliteException>(async () => { await using var app = await f.OpenAppAsync(); });
        Assert.AreEqual(17L, Read("SELECT Version FROM SchemaVersion"));
        Assert.AreEqual("co oper ate", Read("SELECT HtmlText FROM MessageFts"));
        Assert.AreEqual("co oper ate", Read("SELECT PreviewText FROM Messages"));
        Assert.AreEqual(0L, Read("SELECT count(*) FROM MessageSubstringFts WHERE MessageSubstringFts MATCH 'operate'"));
        cmd.CommandText = "DROP TRIGGER no_html_commit";
        cmd.ExecuteNonQuery();

        for (var i = 0; i < 2; i++)
        {
            await using var app = await f.OpenAppAsync();
            Assert.AreEqual(key, Read("SELECT SearchId FROM MessageSearchKeys"));
            Assert.AreEqual(Plain, Read("SELECT HtmlText FROM MessageFts"));
            Assert.AreEqual(Plain, (await app.ListUnifiedInboxAsync()).Single().Preview);
            Assert.AreEqual(message, (await app.SearchUnifiedInboxAsync("operate")).Single().Id);
            Assert.AreEqual(1L, Read("SELECT count(*) FROM MessageSubstringFts WHERE MessageSubstringFts MATCH 'operate'"));
            Assert.AreEqual(Markup, Read("SELECT BodyHtml FROM Messages"));
            Assert.AreEqual("", Read("SELECT BodyText FROM Messages"));
        }
    }
}
