using System.Text;
using Mailtide.Core.Imap;
using static Mailtide.Core.Tests.ImapScheduleTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class InlineResourceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Only_complete_image_references_are_expanded_independently_of_part_order(bool reverse)
    {
        const string html = """
            <p>Keep cid:p in the body. 中文 &amp; résumé.</p>
            <img src="cid:pic" alt="cid:p">
            <IMG SRC='CID:p'>
            <img src=cid:p%40test>
            <img src="cid:picture">
            <blockquote>cid:p</blockquote>
            """;
        (string, string, byte[])[] parts =
        [
            ("p", "image/png", [1]), ("pic", "image/png", [2]), ("<p@test>", "image/png", [3])
        ];
        var display = HtmlCidInliner.Inline(html, reverse ? parts.Reverse() : parts);
        Assert.Contains("Keep cid:p in the body.", display);
        Assert.Contains("cid:p</blockquote>", display);
        Assert.Contains("cid:picture", display);
        Assert.Contains("alt=\"cid:p\"", display);
        foreach (var suffix in new[] { "AQ==", "Ag==", "Aw==" })
        {
            var url = "data:image/png;base64," + suffix;
            Assert.AreEqual(1, display.Split(url, StringSplitOptions.None).Length - 1, display);
        }
        Assert.AreEqual(3, display.Split("data:image/", StringSplitOptions.None).Length - 1);
    }

    [TestMethod]
    public void Duplicate_or_non_image_content_ids_are_never_inlined_into_the_reader()
    {
        const string html = "<img src=\"cid:same\"><img src=\"cid:other\">";
        var display = HtmlCidInliner.Inline(html, [("same", "image/png", [1]), ("<same>", "image/png", [2]),
            ("other", "application/octet-stream", [3])]);
        Assert.DoesNotContain("data:", display);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_locked_or_unrelated_part_cannot_hide_the_rest_of_the_message(bool needed)
    {
        using var f = new CoreAppFixture();
        var html = "<p>Visible 中文</p><img src=\"cid:good\">" + (needed ? "<img src=\"cid:busy\">" : "");
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages("INBOX", A.Messages(1).Single() with
        {
            BodyHtml = html, BodyText = "Visible 中文",
            Attachments = [
                new RemoteAttachment("busy.png", "image/png", [9]) { ContentId = "busy" },
                new RemoteAttachment("good.png", "image/png", [1]) { ContentId = "good" }
            ]
        });
        Guid a;
        await using (var first = await f.OpenAppAsync())
        {
            a = (await first.AddManualAccountAsync(A.Login)).Id;
            await first.SyncNowAsync(a);
        }
        f.SecureStorage.BeforeRead = (_, _) => throw new IOException("offline");
        await using var app = await f.OpenAppAsync();
        var row = (await app.ListUnifiedInboxAsync()).Single();
        var file = (await app.ListAttachmentsAsync(a, row.Id)).Single(x => x.FileName == "busy.png");
        var path = Path.Combine(f.AppDataDirectory, "accounts", a.ToString("D"), "blobs", file.Id.ToString("D"));
        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var single = await app.GetMessageHtmlForDisplayAsync(a, row.Id);
            Assert.IsNotNull(single);
            Assert.Contains("Visible", single);
            Assert.Contains("data:image/png;base64,AQ==", single);
            Assert.DoesNotContain("base64,CQ==", single);
            var group = (await app.ReadConversationAsync([row])).Single().Value;
            Assert.AreEqual(single, group.Html);
            Assert.HasCount(2, group.Attachments);
            Assert.AreEqual("Visible 中文", group.Text);
            using var original = new MemoryStream();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => app.WriteMessageRfc822Async(a, row.Id, original));
            Assert.AreEqual(0L, original.Length);
        }
        var restored = await app.GetMessageHtmlForDisplayAsync(a, row.Id);
        Assert.AreEqual(needed, restored!.Contains("data:image/png;base64,CQ=="));
        Assert.AreEqual(html, await app.GetMessageHtmlAsync(a, row.Id));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("<img src='cid:pic%40host.invalid'>", true)]
    [DataRow("<img src='CID:pic@host.invalid'>", true)]
    [DataRow("<img src='cid:pic@host.invalid-long'>", false)]
    [DataRow("<p>Write \"cid:pic@host.invalid\" in quotes.</p>", false)]
    [DataRow("<!-- <img src='cid:pic@host.invalid'> -->", false)]
    [DataRow("<span title='cid:pic@host.invalid'>info</span>", false)]
    public async Task Reconstructed_email_assigns_inline_identity_only_to_real_references(string html, bool expected)
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages("INBOX", A.Messages(1).Single() with
        {
            BodyHtml = html, BodyText = "plain",
            Attachments = [new RemoteAttachment("logo.png", "image/png", [9]) { ContentId = "pic@host.invalid" }]
        });
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        await app.SyncNowAsync(a);
        var row = (await app.ListUnifiedInboxAsync()).Single();
        var display = await app.GetMessageHtmlForDisplayAsync(a, row.Id);
        Assert.AreEqual(expected, display!.Contains("base64,CQ==", StringComparison.Ordinal));
        using var original = new MemoryStream();
        await app.WriteMessageRfc822Async(a, row.Id, original);
        original.Position = 0;
        using var parsed = await MimeKit.MimeMessage.LoadAsync(original);
        var part = parsed.BodyParts.OfType<MimeKit.MimePart>().Single(a => a.FileName == "logo.png");
        Assert.AreEqual(expected ? "pic@host.invalid" : null, part.ContentId);
        Assert.AreEqual(!expected, part.IsAttachment);
        using var payload = new MemoryStream();
        await part.Content!.DecodeToAsync(payload);
        CollectionAssert.AreEqual(new byte[] { 9 }, payload.ToArray());
        SyntheticEvidence.Write("cid-roles", new
        {
            html, export = Convert.ToBase64String(original.ToArray())
        });
    }
}
