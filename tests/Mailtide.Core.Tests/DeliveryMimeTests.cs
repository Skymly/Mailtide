using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Imap;
using Mailtide.Core.Smtp;
using Mailtide.Core.Tests.Protocol;
using MimeKit;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class DeliveryMimeTests
{
    internal static readonly SyntheticMailbox A = new(1229, "alpha");
    private const string Hidden = "hidden@example.invalid";
    private const string Name = "合同 №七 résumé 📩.bin";
    private const string Subject = "中文 – Καλημέρα الموضوع 📨";
    private const string Text = "保留空格  \n.\n..dot\n最後一行 café";
    private const string Cid = "stamp-5@example.invalid";
    private const string Html = "<p>最后一行 café</p><img src=\"cid:" + Cid + "\">";
    private static readonly byte[] Pixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    internal static Task<MailtideApp> OpenAsync(CoreAppFixture f) =>
        MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth, f.Imap, new MailKitSmtpClientFactory());

    private static async Task<(Guid Account, Guid Message)> SeedAsync(CoreAppFixture f, MailtideApp app, int port)
    {
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", Subject, A.Address, DateTimeOffset.UnixEpoch, true, Text)
        {
            InternetMessageId = "<previous@example.invalid>",
            ToAddresses = ["小林 <one@example.invalid>", "two@example.invalid"],
            CcAddresses = ["抄送 <copy@example.invalid>"],
            BccAddresses = [Hidden, "hidden2@example.invalid"],
            BodyHtml = Html,
            Attachments =
            [
                new RemoteAttachment("图标.png", "image/png", Pixel) { ContentId = Cid },
                new RemoteAttachment(Name, "application/octet-stream", A.Payload(1)),
                new RemoteAttachment(Name, "application/pdf", A.Payload(2)),
                new RemoteAttachment(Name, "application/octet-stream", [0, 255, 13, 10, 46, 128]),
            ],
        });
        var account = await app.AddManualAccountAsync(A.Login with { SmtpPort = port });
        await app.SyncNowAsync(account.Id);
        return (account.Id, (await app.ListUnifiedInboxAsync()).Single().Id);
    }

    [TestMethod]
    [DataRow("edit-new")]
    [DataRow("copy")]
    [DataRow("rejected")]
    public async Task Queued_html_survives_reopen_with_private_envelope_and_every_mime_part(string path)
    {
        using var f = new CoreAppFixture();
        await using var server = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        Guid a;
        await using (var app = await OpenAsync(f))
        {
            (a, var source) = await SeedAsync(f, app, server.Port);
            var draft = await app.StartEditAsNewAsync(a, source);
            if (path == "copy")
            {
                var review = (await app.ReviewDraftAsync(a, draft.Id))!;
                var content = new DraftContent(draft.ToAddresses, draft.Subject, draft.BodyText)
                {
                    BodyHtml = draft.BodyHtml, CcAddresses = draft.CcAddresses, BccAddresses = draft.BccAddresses,
                };
                var separate = await app.SaveDraftCopyAsync(new(draft, review.Attachments, content));
                await app.DiscardDraftAsync(a, draft.Id);
                draft = separate.Draft;
            }
            await app.SendAsync(a, draft.Id);
            if (path == "rejected")
            {
                server.RejectMessage = true;
                await app.SendNowAsync(a);
                Assert.IsEmpty(server.AcceptedMessages);
                var failure = (await app.ListOutboxAsync(a)).Single();
                var edited = await app.EditFailedOutboxItemAsync(failure);
                await app.SendAsync(a, edited);
                server.RejectMessage = false;
            }
        }

        await using var sender = await OpenAsync(f);
        await sender.SendNowAsync(a);
        await sender.SendNowAsync(a);
        Assert.IsEmpty(await sender.ListOutboxAsync(a));
        Assert.AreEqual(path == "rejected" ? 2 : 1, server.CompleteData);
        CollectionAssert.AreEqual(Enumerable.Repeat(A.Address, server.CompleteData).ToArray(), server.EnvelopeSenders.ToArray());
        var envelope = server.AcceptedRecipients.Single();
        CollectionAssert.AreEquivalent(new[] { "one@example.invalid", "two@example.invalid", "copy@example.invalid",
            Hidden, "hidden2@example.invalid" }, envelope);
        string data = server.AcceptedMessages.Single();
        using var mime = Parse(data);
        Assert.AreEqual(A.Address, mime.From.Mailboxes.Single().Address);
        CollectionAssert.AreEqual(new[] { "one@example.invalid", "two@example.invalid" },
            mime.To.Mailboxes.Select(m => m.Address).ToArray());
        Assert.AreEqual("小林", mime.To.Mailboxes.First().Name);
        Assert.AreEqual("copy@example.invalid", mime.Cc.Mailboxes.Single().Address);
        Assert.AreEqual("抄送", mime.Cc.Mailboxes.Single().Name);
        Assert.IsEmpty(mime.Bcc);
        Assert.IsFalse(data.Contains("hidden", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(mime.Headers.Contains(HeaderId.Bcc));
        Assert.IsNull(mime.InReplyTo);
        Assert.AreNotEqual("previous@example.invalid", mime.MessageId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(mime.MessageId));
        await VerifyContentAsync(mime, path, server);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("cc", true)]
    [DataRow("bcc", true)]
    [DataRow("cc", false)]
    [DataRow("bcc", false)]
    public async Task A_single_international_recipient_must_never_be_silently_rewritten(string field, bool utf8)
    {
        using var f = new CoreAppFixture();
        await using var server = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        server.SupportsUtf8 = utf8;
        await using var app = await OpenAsync(f);
        var a = (await app.AddManualAccountAsync(A.Login with { SmtpPort = server.Port })).Id;
        const string address = "张三@example.invalid";
        var draft = await app.SaveDraftAsync(a, new([], Subject, Text)
        {
            CcAddresses = field == "cc" ? [address] : [],
            BccAddresses = field == "bcc" ? [address] : [],
        });
        await app.SendAsync(a, draft.Id);
        await app.SendNowAsync(a);
        SyntheticEvidence.Write("envelopes", new
        {
            field, utf8, server.InternationalEnvelopes, server.EnvelopeSenders,
            server.AcceptedRecipients, server.CompleteData,
        });
        if (!utf8)
        {
            Assert.IsEmpty(server.EnvelopeSenders);
            Assert.IsEmpty(server.AcceptedMessages);
            Assert.AreEqual(0, server.CompleteData);
            var failed = (await app.ListOutboxAsync(a)).Single();
            Assert.AreEqual(OutboxItemState.Failed, failed.State);
            StringAssert.Contains(failed.ErrorMessage!, "SMTPUTF8");
            return;
        }
        Assert.IsEmpty(await app.ListOutboxAsync(a));
        Assert.AreEqual(1, server.InternationalEnvelopes);
        Assert.AreEqual(address, server.AcceptedRecipients.Single().Single());
        using var message = Parse(server.AcceptedMessages.Single());
        Assert.IsEmpty(message.To);
        Assert.IsEmpty(message.Bcc);
        if (field == "cc")
            Assert.AreEqual(address, message.Cc.Mailboxes.Single().Address);
        else
        {
            Assert.IsEmpty(message.Cc);
            Assert.IsFalse(server.AcceptedMessages.Single().Contains(address, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task An_international_domain_without_an_international_local_part_can_still_use_idna()
    {
        using var f = new CoreAppFixture();
        await using var server = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        await using var app = await OpenAsync(f);
        var a = (await app.AddManualAccountAsync(A.Login with { SmtpPort = server.Port })).Id;
        const string domain = "例子.invalid";
        var draft = await app.SaveDraftAsync(a, new(["名 <user@" + domain + ">"], Subject, Text));
        await app.SendAsync(a, draft.Id);
        await app.SendNowAsync(a);
        Assert.AreEqual("user@" + new System.Globalization.IdnMapping().GetAscii(domain),
            server.AcceptedRecipients.Single().Single());
        Assert.AreEqual(0, server.InternationalEnvelopes);
    }

    [TestMethod]
    public async Task Unreferenced_images_and_cid_prefixes_remain_downloadable()
    {
        using var f = new CoreAppFixture();
        await using var server = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        await using var app = await OpenAsync(f);
        var (a, source) = await SeedAsync(f, app, server.Port);
        var draft = await app.StartEditAsNewAsync(a, source);
        await app.SaveDraftIfUnchangedAsync(draft, new(draft.ToAddresses, Subject, Text)
        {
            BodyHtml = "<img src='cid:" + Cid + "-extra'>",
        });
        await app.SendAsync(a, draft.Id);
        await app.SendNowAsync(a);
        using var mime = Parse(server.AcceptedMessages.Single());
        Assert.HasCount(4, mime.Attachments.ToList());
        CollectionAssert.AreEqual(Pixel, await DecodeAsync(mime.Attachments.OfType<MimePart>().Single(x => x.FileName == "图标.png")));
    }

    private static MimeMessage Parse(string data) => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(data)));

    private static async Task VerifyContentAsync(MimeMessage mime, string path, LoopbackSmtpServer server)
    {
        Assert.AreEqual(Subject, mime.Subject);
        Assert.AreEqual(Text, mime.TextBody!.ReplaceLineEndings("\n").TrimEnd('\n'));
        Assert.AreEqual(Html, mime.HtmlBody!.TrimEnd('\r', '\n'));
        var files = mime.BodyParts.OfType<MimePart>().Where(x => x.FileName is not null).ToList();
        Assert.HasCount(4, files);
        var parts = new List<(string Type, string Digest)>();
        foreach (var file in files.Where(x => x.FileName == Name))
        {
            Assert.IsTrue(file.IsAttachment);
            parts.Add((file.ContentType.MimeType, Hash(await DecodeAsync(file))));
        }
        CollectionAssert.AreEquivalent(new[]
        {
            ("application/octet-stream", Hash(A.Payload(1))), ("application/pdf", Hash(A.Payload(2))),
            ("application/octet-stream", Hash([0, 255, 13, 10, 46, 128])),
        }, parts);
        var image = files.Single(x => x.FileName == "图标.png");
        Assert.AreEqual("image/png", image.ContentType.MimeType);
        CollectionAssert.AreEqual(Pixel, await DecodeAsync(image));
        Assert.AreEqual(Cid, image.ContentId);
        Assert.IsFalse(image.IsAttachment);
        Assert.IsTrue(mime.Body!.ToString().Contains("multipart/related", StringComparison.OrdinalIgnoreCase));
        SyntheticEvidence.Write("wire-mime", new
        {
            Raw = Encoding.UTF8.GetBytes(server.AcceptedMessages.Single()),
            path, server.EnvelopeSenders, server.AcceptedRecipients, server.CompleteData,
            Accepted = server.AcceptedMessages.Count, mime.Subject, image.ContentId, Bcc = mime.Bcc.Count,
            Pixel = Hash(Pixel), Files = parts.Select(p => new { p.Type, p.Digest }),
        });
        static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static async Task<byte[]> DecodeAsync(MimePart file)
    {
        using var buffer = new MemoryStream();
        await file.Content!.DecodeToAsync(buffer);
        return buffer.ToArray();
    }

    [TestMethod]
    public async Task Forward_as_message_never_discloses_original_blind_recipients_and_preserves_embedded_images()
    {
        using var f = new CoreAppFixture();
        await using var server = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        await using var app = await OpenAsync(f);
        var (a, source) = await SeedAsync(f, app, server.Port);
        using var local = new MemoryStream();
        await app.WriteMessageRfc822Async(a, source, local);
        local.Position = 0;
        using var original = await MimeMessage.LoadAsync(local);
        Assert.HasCount(2, original.Bcc);
        var draft = await app.StartForwardAsAttachmentAsync(a, source);
        var generated = (await app.ListDraftAttachmentsAsync(a, draft.Id)).Single();
        var file = Path.Combine(f.AppDataDirectory, "accounts", a.ToString(), "blobs", generated.Id.ToString());
        using (var queued = await MimeMessage.LoadAsync(file))
        {
            Assert.IsEmpty(queued.Bcc, "Forwarded copies must be safe before serialization by a transport.");
            Assert.IsFalse(queued.Headers.Contains(HeaderId.Bcc));
        }
        const string destination = "recipient@example.invalid";
        await app.SaveDraftIfUnchangedAsync(draft, new([destination], "forward", "review"));
        await app.SendAsync(a, draft.Id);
        await app.SendNowAsync(a);
        Assert.AreEqual(destination, server.AcceptedRecipients.Single().Single());
        using var received = Parse(server.AcceptedMessages.Single());
        var part = received.Attachments.Single();
        using var nested = part is MessagePart message ? message.Message!
            : MimeMessage.Load(new MemoryStream(await DecodeAsync((MimePart)part)));
        Assert.IsEmpty(nested.Bcc);
        Assert.IsFalse(nested.Headers.Contains(HeaderId.Bcc));
        Assert.IsFalse(nested.ToString().Contains("hidden", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual("previous@example.invalid", nested.MessageId);
        await VerifyContentAsync(nested, "forward-eml", server);
        Assert.AreEqual(Cid, original.BodyParts.OfType<MimePart>().Single(x => x.FileName == "图标.png").ContentId);
    }

    [TestMethod]
    [DataRow("removed")]
    [DataRow("tampered")]
    [DataRow("locked")]
    public async Task Attachment_damage_prevents_all_smtp_commands_even_after_restart(string fault)
    {
        using var f = new CoreAppFixture();
        await using var server = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        await using var app = await OpenAsync(f);
        var (a, source) = await SeedAsync(f, app, server.Port);
        var draft = await app.StartEditAsNewAsync(a, source);
        var image = (await app.ListDraftAttachmentsAsync(a, draft.Id)).Single(x => x.FileName == "图标.png");
        string blob = Path.Combine(f.AppDataDirectory, "accounts", a.ToString(), "blobs", image.Id.ToString());
        await app.SendAsync(a, draft.Id);
        CollectionAssert.AreEqual(Pixel, await File.ReadAllBytesAsync(blob));
        if (fault == "removed") File.Delete(blob);
        if (fault == "tampered") await File.WriteAllBytesAsync(blob, new byte[Pixel.Length]);
        await using (var locked = fault == "locked" ? File.Open(blob, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        await using (var sender = await OpenAsync(f))
        {
            await sender.SendNowAsync(a);
            Assert.AreEqual(OutboxItemState.Failed, (await sender.ListOutboxAsync(a)).Single().State);
            Assert.IsEmpty(server.EnvelopeSenders);
            Assert.IsEmpty(server.AcceptedMessages);
            Assert.AreEqual(0, server.CompleteData);
        }
        await File.WriteAllBytesAsync(blob, Pixel);
        await app.SendNowAsync(a);
        Assert.IsEmpty(server.EnvelopeSenders);
        await app.RetryOutboxItemAsync((await app.ListOutboxAsync(a)).Single());
        await app.SendNowAsync(a);
        Assert.HasCount(1, server.AcceptedMessages);
        Assert.IsEmpty(await app.ListOutboxAsync(a));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }
}
