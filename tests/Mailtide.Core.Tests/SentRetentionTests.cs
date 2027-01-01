using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Imap;
using Mailtide.Core.Smtp;
using Mailtide.Core.Tests.Protocol;
using MimeKit;
using static Mailtide.Core.Tests.DeliveryMimeTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SentRetentionTests
{
    private const string Visible = "recipient@example.invalid";
    private const string Private = "copy@example.invalid";
    private const string Subject = "Sent copy";
    private const string Body = "Private body";

    [TestMethod]
    [DataRow("none", 0, false)]
    [DataRow("immediate", 1, false)]
    [DataRow("late", 1, false)]
    [DataRow("duplicate", 2, false)]
    [DataRow("envelope", 1, false)]
    [DataRow("lost-no-copy", 0, true)]
    [DataRow("lost-with-copy", 1, true)]
    public async Task Only_remote_Sent_copies_sync_and_never_decide_an_unknown_submission(
        string policy, int copies, bool unknown)
    {
        using var home = new CoreAppFixture();
        using var other = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        await using var imap = LoopbackImapServer.Start(
            [new("INBOX", ["Inbox"], []), new("Sent", ["Sent"], [])], A.Address, A.Login.Password);
        smtp.DropAcknowledgement = unknown;
        var login = A.Login with { ImapPort = imap.Port, SmtpPort = smtp.Port };

        Guid owner;
        await using (var sender = await OpenBothAsync(home))
        {
            owner = (await sender.AddManualAccountAsync(login)).Id;
            var draft = await sender.SaveDraftAsync(owner, new([Visible], Subject, Body) { BccAddresses = [Private] });
            await sender.AddDraftAttachmentAsync(owner, draft.Id, "letter.bin", "application/octet-stream", A.Payload(7));
            await sender.SendAsync(owner, draft.Id);
            await sender.SendNowAsync(owner);
            Assert.IsEmpty(await sender.ListDraftsAsync(owner));
            Assert.HasCount(unknown ? 1 : 0, await sender.ListOutboxAsync(owner));
        }
        CheckFiles(home, unknown ? 1 : 0);
        var envelope = smtp.AcceptedRecipients.Single();
        CollectionAssert.AreEquivalent(new[] { Visible, Private }, envelope);
        var raw = smtp.AcceptedMessages.Single();
        Assert.IsFalse(raw.Contains(Private, StringComparison.OrdinalIgnoreCase));
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        using var mime = MimeMessage.Load(payload);
        Assert.IsEmpty(mime.Bcc);
        Assert.IsFalse(string.IsNullOrWhiteSpace(mime.MessageId));
        using var file = new MemoryStream();
        var part = (MimePart)mime.Attachments.Single();
        Assert.IsNotNull(part.FileName);
        Assert.IsNotNull(mime.Subject);
        Assert.AreEqual(Subject, mime.Subject);
        Assert.AreEqual("letter.bin", part.FileName);
        part.Content!.DecodeTo(file);
        CollectionAssert.AreEqual(A.Payload(7), file.ToArray());

        // Model the provider after SMTP accepts. Deliberately use the delivered parts,
        // and use envelope metadata only for a provider retaining a private copy.
        bool includeEnvelope = policy == "envelope";
        var retained = Enumerable.Range(1, copies).Select(uid => new SeededImapMessage(
            (uint)uid, mime.Subject, mime.From.Mailboxes.Single().Address, mime.Date, true, mime.TextBody!.TrimEnd(),
            [new(part.FileName, part.ContentType.MimeType, file.ToArray())])
        {
            InternetMessageId = $"<{mime.MessageId}>", To = mime.To.Mailboxes.Single().Address,
            Bcc = includeEnvelope ? envelope.Single(x => x != Visible) : null,
        }).ToArray();
        await using var reopened = await OpenBothAsync(home);
        await using var peer = await OpenBothAsync(other);
        Guid second = (await peer.AddManualAccountAsync(login)).Id;
        Assert.AreNotEqual(owner, second);
        if (policy == "late")
        {
            await InspectAsync(reopened, owner, mime.MessageId, 0, false);
            await InspectAsync(peer, second, mime.MessageId, 0, false);
            Assert.AreEqual(0, imap.Bodies);
        }
        imap.Replace(new("Sent", ["Sent"], retained));
        var senderUids = await InspectAsync(reopened, owner, mime.MessageId, copies, includeEnvelope);
        var peerUids = await InspectAsync(peer, second, mime.MessageId, copies, includeEnvelope);
        CollectionAssert.AreEqual(senderUids, peerUids);
        Assert.AreEqual(copies * 2, imap.Bodies);
        await reopened.SendNowAsync(owner);
        await peer.SendNowAsync(second);
        Assert.IsEmpty(await peer.ListOutboxAsync(second));
        var queue = await reopened.ListOutboxAsync(owner);
        Assert.HasCount(unknown ? 1 : 0, queue);
        if (unknown)
        {
            var item = queue.Single();
            Assert.AreEqual(OutboxItemState.Unconfirmed, item.State);
            Assert.AreEqual(Private, item.BccAddresses.Single());
            Assert.AreEqual(1, item.Attempts.Count(a => a.Kind == OutboxAttemptKind.Attempted));
            CheckFiles(home, copies + 1);
            await reopened.ResolveOutboxItemAsync(item, OutboxResolution.ConfirmReceived);
        }
        await reopened.SyncNowAsync(owner);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(owner).State);
        Assert.IsEmpty(await reopened.ListOutboxAsync(owner));
        Assert.AreEqual(copies * 2, imap.Bodies);
        CheckFiles(home, copies);
        CheckFiles(other, copies);
        Assert.AreEqual(0, imap.AppendCommands);
        Assert.AreEqual(1, smtp.CompleteData);
        Assert.HasCount(1, smtp.AcceptedMessages);
        SyntheticEvidence.Write("sent-retention", new
        {
            policy, copies, unknown, includeEnvelope, senderUids, peerUids,
            imap.AppendCommands, imap.Bodies, smtp.CompleteData, Accepted = smtp.AcceptedMessages.Count,
            Held = queue.Count, Digest = Convert.ToHexString(SHA256.HashData(file.ToArray())),
        });
    }

    private static Task<MailtideApp> OpenBothAsync(CoreAppFixture f) =>
        MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
            new MailKitImapClientFactory(), new MailKitSmtpClientFactory());

    private static void CheckFiles(CoreAppFixture fixture, int count)
    {
        var audit = StoreAudit.Read(fixture.AppDataDirectory);
        audit.RequireClean();
        Assert.HasCount(count, audit.References);
        Assert.HasCount(count, audit.Files);
    }

    private static async Task<string[]> InspectAsync(MailtideApp app, Guid account, string messageId,
        int copies, bool includeEnvelope)
    {
        await app.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
        var sent = (await app.ListMailboxesAsync(account)).Single(m => m.Role == MailboxRole.Sent);
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
        var messages = await app.ListMessagesAsync(account, sent.Id);
        Assert.HasCount(copies, messages);
        foreach (var message in messages)
        {
            Assert.AreEqual(Subject, message.Subject);
            Assert.AreEqual(A.Address, message.FromAddress);
            Assert.AreEqual(Visible, message.ToAddresses.Single());
            if (includeEnvelope)
                Assert.AreEqual(Private, message.BccAddresses.Single());
            else
                Assert.IsEmpty(message.BccAddresses);
            Assert.AreEqual(messageId, message.InternetMessageId);
            Assert.IsTrue(message.IsRead);
            Assert.AreEqual(Body, (await app.GetMessageBodyAsync(account, message.Id))?.TrimEnd());
            var attachment = (await app.ListAttachmentsAsync(account, message.Id)).Single();
            var bytes = await app.OpenAttachmentAsync(account, attachment.Id);
            Assert.IsNotNull(bytes);
            CollectionAssert.AreEqual(A.Payload(7), bytes.Content);
        }
        var ids = messages.Select(m => m.RemoteId).Order().ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(1, copies).Select(i => i.ToString()).ToArray(), ids);
        return ids;
    }
}
