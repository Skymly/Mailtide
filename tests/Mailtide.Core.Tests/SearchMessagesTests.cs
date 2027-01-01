using Mailtide.Core;
using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SearchMessagesTests
{
    [TestMethod]
    public async Task SearchMessages_matches_Subject_From_and_body()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        fixture.Imap.SeedMessages(
            "INBOX",
            Message("1", "Invoice March", "billing@example.com", "please pay"),
            Message("2", "Hello", "bob@example.com", "see you tomorrow"),
            Message("3", "Photos", "carol@example.com", "album", html: "<p>vacation pics</p>"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var mailboxId = (await app.ListMailboxesAsync(account.Id)).Single().Id;

        var bySubject = await app.SearchMessagesAsync(account.Id, mailboxId, "invoice");
        Assert.AreEqual("Invoice March", bySubject.Single().Subject);

        var byFrom = await app.SearchMessagesAsync(account.Id, mailboxId, "BOB@EXAMPLE.COM");
        Assert.AreEqual("Hello", byFrom.Single().Subject);

        var byText = await app.SearchMessagesAsync(account.Id, mailboxId, "tomorrow");
        Assert.AreEqual("Hello", byText.Single().Subject);

        var byHtml = await app.SearchMessagesAsync(account.Id, mailboxId, "vacation");
        Assert.AreEqual("Photos", byHtml.Single().Subject);
    }

    [TestMethod]
    public async Task SearchMessages_blank_query_returns_full_Mailbox_list()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        fixture.Imap.SeedMessages(
            "INBOX",
            Message("1", "A", "a@example.com", "one"),
            Message("2", "B", "b@example.com", "two"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var mailboxId = (await app.ListMailboxesAsync(account.Id)).Single().Id;

        var listed = await app.ListMessagesAsync(account.Id, mailboxId);
        var searched = await app.SearchMessagesAsync(account.Id, mailboxId, "  ");
        CollectionAssert.AreEqual(listed.Select(m => m.Id).ToArray(), searched.Select(m => m.Id).ToArray());
    }

    [TestMethod]
    public async Task SearchUnifiedInbox_matches_across_Accounts()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        fixture.Imap.SeedMessages("INBOX", Message("1", "Alpha", "a@example.com", "first"));

        await using var app = await fixture.OpenAppAsync();
        var alice = await app.AddManualAccountAsync(ValidDraft("Alice", "alice@example.com"));
        await app.SyncNowAsync(alice.Id);

        fixture.Imap.SeedMessages("INBOX", Message("2", "Beta", "b@example.com", "second unique"));
        var bob = await app.AddManualAccountAsync(ValidDraft("Bob", "bob@example.com"));
        await app.SyncNowAsync(bob.Id);

        var hits = await app.SearchUnifiedInboxAsync("unique");
        Assert.AreEqual("Beta", hits.Single().Subject);
        Assert.AreEqual(bob.Id, hits.Single().AccountId);
    }

    [TestMethod]
    public async Task Search_negation_and_substrings_cover_visible_HTML_and_attachment_names()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 8 });
        var html = Message("1", "Newsletter", "a@example.org", "Plain alternative",
            "<p class='hiddenattr'>htmlneedle 東京中文郵件 Café</p>") with
        {
            Attachments = [new RemoteAttachment("agenda.pdf", "application/pdf", [1])],
        };
        var other = Message("2", "Reminder", "b@example.org", "Other");
        fixture.Imap.SeedMessages("INBOX", html, other);
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var box = (await app.ListMailboxesAsync(account.Id)).Single().Id;
        foreach (var query in new[] { "mlnee", "京中文", "中文", "郵", "cafe", "agenda" })
        {
            var hit = (await app.SearchMessagesAsync(account.Id, box, query)).Single();
            Assert.AreEqual("1", hit.RemoteId, query);
            Assert.AreEqual("2", (await app.SearchUnifiedInboxAsync("-" + query)).Single().RemoteId, query);
        }

        Assert.IsEmpty(await app.SearchUnifiedInboxAsync("hiddenattr"));
        Assert.Contains("中文", (await app.SearchUnifiedInboxAsync("中文")).Single().Preview);
        fixture.Imap.SeedMessages("INBOX", html with { Subject = "Updated" }, other);
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual("Updated", (await app.SearchUnifiedInboxAsync("mlnee")).Single().Subject);
    }

    [TestMethod]
    public async Task Search_preserves_prefix_and_literal_substrings_and_centers_HTML_only_snippets()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var newsletter = "Newsletter " + new string('x', 120) + " keyword " + new string('z', 100);
        fixture.Imap.SeedMessages("INBOX",
            Message("1", "Newsletter", "a@example.org", " \t", "<p>" + newsletter + "</p>"),
            Message("2", "Reminder", "b@example.org", "UnbrokenPAYment, 東京中文郵件 and abc_%'xyz. Café résumé"),
            Message("3", "Tomorrow", "c@example.org", "abcX%Yxyz"));
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var box = (await app.ListMailboxesAsync(account.Id)).Single().Id;

        var preview = MessagePreview.FromBodyText(newsletter, "keyword");
        Assert.StartsWith("…", preview);
        Assert.Contains("keyword", preview);
        Assert.AreEqual(preview, (await app.SearchUnifiedInboxAsync("keyword")).Single().Preview);
        Assert.AreEqual(preview, (await app.SearchMessagesAsync(account.Id, box, "keyword")).Single().Preview);
        foreach (var query in new[] { "npaym", "ay", "京中文", "中文", "郵", "_%'", "cafe resu", "Café" })
        {
            Assert.AreEqual("2", (await app.SearchUnifiedInboxAsync(query)).Single().RemoteId, query);
        }

        foreach (var query in new[] { "-npaym", "-中文", "-_%'" })
        {
            CollectionAssert.AreEquivalent(new[] { "1", "3" },
                (await app.SearchUnifiedInboxAsync(query)).Select(m => m.RemoteId).ToArray(), query);
        }
    }

    private static RemoteMessage Message(
        string remoteId,
        string subject,
        string from,
        string body,
        string? html = null) =>
        new(
            RemoteId: remoteId,
            Subject: subject,
            FromAddress: from,
            ReceivedAt: new DateTimeOffset(2026, 8, 3, 9, 0, 0, TimeSpan.Zero),
            IsRead: true,
            BodyText: body)
        {
            BodyHtml = html,
        };

    private static ManualAccountDraft ValidDraft(
        string displayName = "Personal",
        string email = "alice@example.com") =>
        new(
            DisplayName: displayName,
            EmailAddress: email,
            ImapHost: "imap.example.com",
            ImapPort: 993,
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            Password: "s3cret-password");
}
