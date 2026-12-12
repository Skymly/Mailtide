using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class MailKitImapAdapterTests
{
    [TestMethod]
    public async Task Real_IMAP_adapter_discovers_Mailboxes_and_fetches_Messages()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 1,
                        Subject: "Hello offline",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        BodyText: "Body stays local."),
                ]),
            new SeededMailbox(
                Path: "Sent",
                Attributes: ["Sent"],
                Messages: []),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        var mailboxes = await client.ListMailboxesAsync();
        Assert.IsTrue(mailboxes.Any(m => m.Path == "INBOX" && m.Role == MailboxRole.Inbox));
        Assert.IsTrue(mailboxes.Any(m => m.Path == "Sent" && m.Role == MailboxRole.Sent));

        var messages = await client.FetchMessagesAsync("INBOX");
        Assert.HasCount(1, messages);
        Assert.AreEqual("Hello offline", messages[0].Subject);
        Assert.AreEqual("bob@example.com", messages[0].FromAddress);
        Assert.AreEqual("Body stays local.", messages[0].BodyText);
        Assert.IsFalse(messages[0].IsRead);
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_keeps_display_names_on_From_and_To()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 1,
                        Subject: "Named",
                        From: "Bob Example <bob@example.com>",
                        InternalDate: new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero),
                        IsRead: true,
                        BodyText: "hi")
                    {
                        To = "Pat Person <pat@example.com>",
                        Bcc = "Sam Secret <sam@example.com>",
                    },
                ]),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        var messages = await client.FetchMessagesAsync("INBOX");
        Assert.HasCount(1, messages);
        StringAssert.Contains(messages[0].FromAddress, "bob@example.com");
        StringAssert.Contains(messages[0].FromAddress, "Bob");
        Assert.HasCount(1, messages[0].ToAddresses);
        StringAssert.Contains(messages[0].ToAddresses[0], "pat@example.com");
        StringAssert.Contains(messages[0].ToAddresses[0], "Pat");
        Assert.HasCount(1, messages[0].BccAddresses);
        StringAssert.Contains(messages[0].BccAddresses[0], "sam@example.com");
        StringAssert.Contains(messages[0].BccAddresses[0], "Sam");
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_stores_Seen_flag()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 1,
                        Subject: "Hello offline",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        BodyText: "Body stays local."),
                ]),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        await client.SetSeenAsync("INBOX", "1");
        var messages = await client.FetchMessagesAsync("INBOX");
        Assert.HasCount(1, messages);
        Assert.IsTrue(messages[0].IsRead);
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_clears_Seen_flag()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 1,
                        Subject: "Hello offline",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        BodyText: "Body stays local."),
                ]),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        await client.SetSeenAsync("INBOX", "1");
        Assert.IsTrue((await client.FetchMessagesAsync("INBOX"))[0].IsRead);
        await client.SetUnseenAsync("INBOX", "1");
        var messages = await client.FetchMessagesAsync("INBOX");
        Assert.HasCount(1, messages);
        Assert.IsFalse(messages[0].IsRead);
    }
    [TestMethod]
    public async Task Real_IMAP_adapter_lists_summaries_and_fetches_selected_bodies()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 1,
                        Subject: "One",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        BodyText: "first body"),
                    new SeededImapMessage(
                        Uid: 2,
                        Subject: "Two",
                        From: "carol@example.com",
                        InternalDate: new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero),
                        IsRead: true,
                        BodyText: "second body"),
                ]),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        var summaries = await client.FetchMessageSummariesAsync("INBOX");
        Assert.HasCount(2, summaries);
        Assert.AreEqual("1", summaries[0].RemoteId);
        Assert.IsFalse(summaries[0].IsRead);
        Assert.IsTrue(summaries.Single(s => s.RemoteId == "2").IsRead);

        var fetched = await client.FetchMessagesAsync("INBOX", ["2"]);
        Assert.HasCount(1, fetched);
        Assert.AreEqual("2", fetched[0].RemoteId);
        Assert.AreEqual("second body", fetched[0].BodyText);
    }
    [TestMethod]
    public async Task Real_IMAP_adapter_maps_authentication_failure()
    {
        await using var server = LoopbackImapServer.Start(
            [new SeededMailbox("INBOX", ["Inbox"], [])],
            rejectAuth: true);

        await using var client = new MailKitImapClientFactory().Create();

        await Assert.ThrowsAsync<ImapAuthenticationException>(async () =>
            await client.ConnectAndAuthenticateAsync(
                "127.0.0.1",
                server.Port,
                "alice@example.com",
                "wrong-password"));
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_extracts_plain_text_from_HTML_only_Messages()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 2,
                        Subject: "HTML only",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
                        IsRead: true,
                        BodyText: string.Empty)
                    {
                        HtmlBody = "<p>Hello&nbsp;<b>world</b></p>",
                    },
                ]),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        var messages = await client.FetchMessagesAsync("INBOX");
        Assert.HasCount(1, messages);
        Assert.AreEqual("Hello world", messages[0].BodyText);
        Assert.DoesNotContain("<", messages[0].BodyText, StringComparison.Ordinal);
        Assert.AreEqual("<p>Hello&nbsp;<b>world</b></p>", messages[0].BodyHtml);
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_extracts_MessageId_and_References()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 3,
                        Subject: "Threaded",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 8, 2, 12, 0, 0, TimeSpan.Zero),
                        IsRead: true,
                        BodyText: "thread")
                    {
                        InternetMessageId = "<orig@example.com>",
                        ReferencesHeader = "<root@example.com>",
                    },
                ]),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        var messages = await client.FetchMessagesAsync("INBOX");
        Assert.HasCount(1, messages);
        Assert.AreEqual("orig@example.com", messages[0].InternetMessageId);
        CollectionAssert.AreEqual(new[] { "root@example.com" }, messages[0].References.ToArray());
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_extracts_ContentId_from_inline_parts()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 4,
                        Subject: "Has pic",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 8, 10, 12, 0, 0, TimeSpan.Zero),
                        IsRead: true,
                        BodyText: "see pic")
                    {
                        Attachments =
                        [
                            new SeededImapAttachment("pic.png", "image/png", [1, 2, 3])
                            {
                                ContentId = "pic@example.com",
                            },
                        ],
                    },
                ]),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        var messages = await client.FetchMessagesAsync("INBOX");
        Assert.HasCount(1, messages);
        Assert.HasCount(1, messages[0].Attachments);
        Assert.AreEqual("pic@example.com", messages[0].Attachments[0].ContentId);
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_moves_a_Message_between_Mailboxes()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages:
                [
                    new SeededImapMessage(
                        Uid: 1,
                        Subject: "Bye",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 8, 8, 12, 0, 0, TimeSpan.Zero),
                        IsRead: false,
                        BodyText: "gone"),
                    new SeededImapMessage(
                        Uid: 2,
                        Subject: "Later",
                        From: "bob@example.com",
                        InternalDate: new DateTimeOffset(2026, 8, 8, 13, 0, 0, TimeSpan.Zero),
                        IsRead: true,
                        BodyText: "second"),
                ]),
            new SeededMailbox(
                Path: "Trash",
                Attributes: ["Trash"],
                Messages: []),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        await Assert.ThrowsAsync<ImapProtocolException>(() =>
            client.MoveCheckedAsync("INBOX", 2, "Trash", "1"));
        await Assert.ThrowsAsync<ImapProtocolException>(() =>
            client.MoveCheckedAsync("INBOX", 1, "Trash", "99"));
        await Assert.ThrowsAsync<ImapProtocolException>(() =>
            client.MoveCheckedAsync("INBOX", 0, "Trash", "1"));
        await Assert.ThrowsAsync<ImapProtocolException>(() =>
            client.MoveCheckedAsync("INBOX", 1, "Trash", "1", destinationEpoch: 0));
        await Assert.ThrowsAsync<ImapProtocolException>(() =>
            client.MoveCheckedAsync("INBOX", 1, "Trash", "1", destinationEpoch: 7));
        Assert.AreEqual(0, server.Moves);
        await client.MoveCheckedAsync("INBOX", 1, "Trash", "1", destinationEpoch: 1);
        await client.MoveAsync("INBOX", "Trash", "2");
        Assert.HasCount(2, server.Snapshot("Trash").Messages);
    }

    [TestMethod]
    public async Task Real_IMAP_adapter_creates_a_selectable_message_folder()
    {
        await using var server = LoopbackImapServer.Start(
        [
            new SeededMailbox(
                Path: "INBOX",
                Attributes: ["Inbox"],
                Messages: []),
        ]);

        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync(
            "127.0.0.1",
            server.Port,
            "alice@example.com",
            "s3cret-password");

        var path = await client.CreateMailboxAsync("Projects");

        Assert.AreEqual("Projects", path);
        Assert.AreEqual("Projects", server.LastCreateArgument);
        Assert.IsFalse(server.LastCreateArgument!.EndsWith('/'));
        var listed = await client.ListMailboxesAsync();
        Assert.IsTrue(listed.Any(m => m.Path == "Projects"));
    }
}
