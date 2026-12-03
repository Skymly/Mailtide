using Mailtide.Core;
using Mailtide.Core.Imap;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class KnownMessageBodyColumnTests
{
    [TestMethod]
    public async Task Incremental_sync_of_known_Message_does_not_depend_on_body_columns()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 4 });
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "uid-known",
                Subject: "Old subject",
                FromAddress: "bob@example.com",
                ReceivedAt: new DateTimeOffset(2026, 8, 20, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "column-proof-body")
            {
                BodyHtml = "<p>column-proof-html</p>",
            });

        Guid accountId;
        Guid messageId;
        await using (var app = await fixture.OpenAppAsync())
        {
            var account = await app.AddManualAccountAsync(Draft());
            accountId = account.Id;
            await app.SyncNowAsync(accountId);
            var mailboxId = (await app.ListMailboxesAsync(accountId)).Single().Id;
            messageId = (await app.ListMessagesAsync(accountId, mailboxId)).Single().Id;
            Assert.AreEqual("column-proof-body", await app.GetMessageBodyAsync(accountId, messageId));
            Assert.AreEqual("<p>column-proof-html</p>", await app.GetMessageHtmlAsync(accountId, messageId));
        }

        RenameBodyColumns(fixture.AppDataDirectory, hide: true);
        try
        {
            fixture.Imap.SeedMessages(
                "INBOX",
                new RemoteMessage(
                    RemoteId: "uid-known",
                    Subject: "New subject",
                    FromAddress: "carol@example.com",
                    ReceivedAt: new DateTimeOffset(2026, 8, 21, 9, 0, 0, TimeSpan.Zero),
                    IsRead: true,
                    BodyText: "replacement-body-must-not-be-required")
                {
                    BodyHtml = "<p>replacement-html</p>",
                });
            fixture.Imap.FetchedRemoteIds.Clear();

            await using var app = await fixture.OpenAppAsync();
            await app.SyncNowAsync(accountId);
            Assert.HasCount(0, fixture.Imap.FetchedRemoteIds);
        }
        finally
        {
            RenameBodyColumns(fixture.AppDataDirectory, hide: false);
        }

        await using (var app = await fixture.OpenAppAsync())
        {
            var mailboxId = (await app.ListMailboxesAsync(accountId)).Single().Id;
            var message = (await app.ListMessagesAsync(accountId, mailboxId)).Single();
            Assert.AreEqual(messageId, message.Id);
            Assert.AreEqual("New subject", message.Subject);
            Assert.AreEqual("carol@example.com", message.FromAddress);
            Assert.IsTrue(message.IsRead);
            Assert.AreEqual("column-proof-body", await app.GetMessageBodyAsync(accountId, messageId));
            Assert.AreEqual("<p>column-proof-html</p>", await app.GetMessageHtmlAsync(accountId, messageId));
        }
    }

    [TestMethod]
    public async Task Lists_threads_and_filter_only_search_return_stored_previews_with_both_body_columns_hidden()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var plain = new RemoteMessage("1", "First", "bob@example.com", DateTimeOffset.UnixEpoch,
            false, "Visible   line\nOn Monday Bob wrote:\n> quoted")
        {
            InternetMessageId = "<root>", IsFlagged = true, SizeBytes = 200,
            ToAddresses = ["alice@example.com"],
        };
        fixture.Imap.SeedMessages("INBOX", plain, plain with
        {
            RemoteId = "2", Subject = "Second", BodyText = "\t", BodyHtml = "<b>HTML</b> &amp; more",
            InternetMessageId = "<reply>", References = ["<root>"],
            Attachments = [new RemoteAttachment("report.pdf", "application/pdf", [])],
        });
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Draft());
        await app.SyncNowAsync(account.Id);
        var mailbox = (await app.ListMailboxesAsync(account.Id)).Single().Id;

        static void Check(IEnumerable<MessageInfo> messages, params string[] expected) =>
            CollectionAssert.AreEquivalent(expected, messages.Select(m => m.Preview).ToArray());

        RenameBodyColumns(fixture.AppDataDirectory, hide: true);
        try
        {
            const string first = "Visible line";
            const string second = "HTML & more";
            Check(await app.ListMessagesAsync(account.Id, mailbox), first, second);
            Check(await app.ListUnifiedInboxAsync(), first, second);
            Check((await app.ListMailboxThreadsAsync(account.Id, mailbox)).Single().Messages, first, second);
            Check((await app.ListUnifiedInboxThreadsAsync()).Single().Messages, first, second);
            foreach (var (query, previews) in new (string, string[])[]
            {
                ("is:unread is:flagged from:bob to:me larger:10 in:inbox after:1960-01-01", [first, second]),
                ("has:attachment filename:PDF", [second]),
                ("-has:attachment -filename:pdf", [first]),
                ("subject:Second before:1999-01-01", [second]),
                ("-isible", [second]),
                ("absent-middle-term", []),
            })
            {
                Check(await app.SearchMessagesAsync(account.Id, mailbox, query), previews);
                Check(await app.SearchUnifiedInboxAsync(query), previews);
            }
        }
        finally
        {
            RenameBodyColumns(fixture.AppDataDirectory, hide: false);
        }
    }

    private static void RenameBodyColumns(string appDataDirectory, bool hide)
    {
        var path = Path.Combine(appDataDirectory, "mailtide.db");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = hide
            ? """
              ALTER TABLE "Messages" RENAME COLUMN "BodyText" TO "BodyTextHidden";
              ALTER TABLE "Messages" RENAME COLUMN "BodyHtml" TO "BodyHtmlHidden";
              """
            : """
              ALTER TABLE "Messages" RENAME COLUMN "BodyTextHidden" TO "BodyText";
              ALTER TABLE "Messages" RENAME COLUMN "BodyHtmlHidden" TO "BodyHtml";
              """;
        command.ExecuteNonQuery();
    }

    private static ManualAccountDraft Draft() =>
        new(
            DisplayName: "Personal",
            EmailAddress: "alice@example.com",
            ImapHost: "imap.example.com",
            ImapPort: 993,
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            Password: "s3cret-password");
}
