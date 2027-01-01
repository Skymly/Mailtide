using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Tests.Protocol;
using MimeKit;

namespace Mailtide.Desktop.Tests;

public sealed partial class ComposeJourneyTests
{
    private static async Task<byte[]> DecodeAsync(MimePart part)
    {
        using var stream = new MemoryStream();
        await part.Content!.DecodeToAsync(stream);
        return stream.ToArray();
    }

    private static async Task VerifyMimeAsync(LoopbackSmtpServer server, JourneyEvidence evidence, string path)
    {
        string raw = server.AcceptedMessages.Single();
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        using var mime = await MimeMessage.LoadAsync(bytes);
        string[] to = path switch
        {
            "reply-all" => [Sender, Peer],
            "conflict" => [Sender],
            _ => [Dest],
        };
        CollectionAssert.AreEquivalent(to.Concat([CopyTo, Hidden]).ToArray(), server.AcceptedRecipients.Single());
        Assert.AreEqual(Author, mime.From.Mailboxes.Single().Address);
        CollectionAssert.AreEqual(to, mime.To.Mailboxes.Select(x => x.Address).ToArray());
        Assert.AreEqual(CopyTo, mime.Cc.Mailboxes.Single().Address);
        Assert.IsEmpty(mime.Bcc);
        Assert.IsFalse(raw.Contains(Hidden, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(raw.Contains(Other, StringComparison.OrdinalIgnoreCase));
        var text = mime.TextBody!.ReplaceLineEndings("\n");
        StringAssert.Contains(text, Local);
        if (path == "failed") StringAssert.Contains(text, "Edited after rejection");
        if (path == "conflict")
        {
            StringAssert.StartsWith(text, "First window");
            Assert.IsFalse(text.Contains("Second window", StringComparison.Ordinal));
        }
        Assert.AreEqual(1, text.Split(Sign).Length - 1);
        Assert.IsFalse(text.Contains("Signature B", StringComparison.Ordinal));
        if (path is "new" or "conflict") Assert.AreEqual(Html, mime.HtmlBody!.TrimEnd());
        if (path is "reply-all" or "forward" or "conflict") StringAssert.Contains(text, SourceText);
        if (path is "reply-all" or "conflict")
        {
            Assert.AreEqual("source@example.invalid", mime.InReplyTo);
            CollectionAssert.AreEqual(new[] { "root@example.invalid", "source@example.invalid" }, mime.References.ToArray());
        }
        else
        {
            Assert.IsNull(mime.InReplyTo);
            Assert.IsEmpty(mime.References);
        }
        var files = mime.Attachments.ToArray();
        Assert.AreEqual(path is "eml" or "forward" ? 2 : 1, files.Length);
        var local = files.OfType<MimePart>().Single(p => p.FileName == "same.bin");
        CollectionAssert.AreEqual(Attached, await DecodeAsync(local));
        Assert.AreEqual("application/octet-stream", local.ContentType.MimeType);
        if (path == "forward")
        {
            var original = files.OfType<MimePart>().Single(p => p.FileName == "report.bin");
            CollectionAssert.AreEqual(Received, await DecodeAsync(original));
        }
        if (path == "eml")
        {
            var message = files.Single(x => x.ContentType.IsMimeType("message", "rfc822"));
            Assert.AreEqual(Title + ".eml", message.ContentDisposition!.FileName);
            using var nested = message is MessagePart attached ? attached.Message!
                : await MimeMessage.LoadAsync(new MemoryStream(await DecodeAsync((MimePart)message)));
            Assert.AreEqual(Title, nested.Subject);
            Assert.AreEqual(Sender, nested.From.Mailboxes.Single().Address);
            Assert.AreEqual(SourceText, nested.TextBody!.TrimEnd());
            Assert.AreEqual("source@example.invalid", nested.MessageId);
            var file = (MimePart)nested.Attachments.Single();
            Assert.AreEqual("report.bin", file.FileName);
            CollectionAssert.AreEqual(Received, await DecodeAsync(file));
        }
        evidence.Write("smtp", new
        {
            path, Attempts = server.EnvelopeSenders.Count, server.CompleteData, Accepted = server.AcceptedMessages.Count,
            QueueAfterRestart = 0, From = Author, To = to, BccVisible = false, mime.InReplyTo, References = mime.References.ToArray(),
            Parts = files.Select(f => new { f.ContentDisposition?.FileName, f.ContentType.MimeType }).ToArray(),
            WireSha256 = Convert.ToHexString(SHA256.HashData(bytes.ToArray())),
        });
    }
}
