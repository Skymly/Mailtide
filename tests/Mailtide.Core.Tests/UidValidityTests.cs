using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class UidValidityTests
{
    [TestMethod]
    public async Task Sync_refetches_Mailbox_when_UIDVALIDITY_changes()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 1 });
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "1",
                Subject: "Old UID space",
                FromAddress: "bob@example.com",
                ReceivedAt: new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "first"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single();
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();
        Assert.AreEqual("Old UID space", original.Subject);

        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 2 });
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "1",
                Subject: "New UID space",
                FromAddress: "carol@example.com",
                ReceivedAt: new DateTimeOffset(2026, 8, 2, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "second"));

        await app.SyncNowAsync(account.Id);
        var replaced = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();
        Assert.AreEqual("New UID space", replaced.Subject);
        Assert.AreEqual("carol@example.com", replaced.FromAddress);
        Assert.AreNotEqual(original.Id, replaced.Id);
        Assert.IsEmpty(await app.SearchUnifiedInboxAsync("first"));
        using var db = StoreTestDatabase.Open(Path.Combine(fixture.AppDataDirectory, "mailtide.db"));
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM MessageFts WHERE MessageFts MATCH 'first'";
        Assert.AreEqual(0L, command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM MessageSubstringFts WHERE MessageSubstringFts MATCH 'irs'";
        Assert.AreEqual(0L, command.ExecuteScalar());
        Assert.AreEqual(2, fixture.Imap.FetchedRemoteIds.Count);
    }

    [TestMethod]
    public async Task Search_index_failure_rolls_back_epoch_Messages_and_attachment_files_and_allows_retry()
    {
        using var fixture = new CoreAppFixture();
        var inbox = new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox);
        var original = new RemoteMessage("1", "Original", "a@example.org", DateTimeOffset.UnixEpoch, false, "oldbody")
        {
            Attachments = [new RemoteAttachment("old.txt", "text/plain", [1])],
        };
        fixture.Imap.SeedMailboxes(inbox);
        fixture.Imap.SeedMessages("INBOX", original);
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var stored = (await app.ListUnifiedInboxAsync()).Single();
        var file = (await app.ListAttachmentsAsync(account.Id, stored.Id)).Single();

        using var db = StoreTestDatabase.Open(Path.Combine(fixture.AppDataDirectory, "mailtide.db"));
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_index BEFORE INSERT ON MessageSearchKeys
            BEGIN SELECT RAISE(ABORT, 'injected index failure'); END
            """;
        command.ExecuteNonQuery();
        fixture.Imap.SeedMailboxes(inbox with { UidValidity = 2 });
        fixture.Imap.SeedMessages("INBOX", original with { BodyText = "replacement" });
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account.Id).State);
        Assert.AreEqual(stored.Id, (await app.SearchUnifiedInboxAsync("oldbody")).Single().Id);
        Assert.AreEqual(stored.Preview, (await app.ListUnifiedInboxAsync()).Single().Preview);
        Assert.IsEmpty(await app.SearchUnifiedInboxAsync("replacement"));
        CollectionAssert.AreEqual(new byte[] { 1 }, (await app.OpenAttachmentAsync(account.Id, file.Id))!.Content);
        Assert.HasCount(1, Directory.GetFiles(Path.Combine(fixture.AppDataDirectory, "accounts"), "*", SearchOption.AllDirectories));

        command.CommandText = "DROP TRIGGER fail_index";
        command.ExecuteNonQuery();
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(account.Id));
        Assert.AreNotEqual(stored.Id, (await app.SearchUnifiedInboxAsync("replacement")).Single().Id);
        Assert.IsEmpty(await app.SearchUnifiedInboxAsync("oldbody"));
    }

    [TestMethod]
    public async Task Sync_reuses_command_IMAP_session()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var created = fixture.Imap.CreateCount;
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(created, fixture.Imap.CreateCount);
        Assert.AreEqual(1, created);
    }

    [TestMethod]
    public async Task Sync_unknown_UIDVALIDITY_does_not_keep_old_bodies_on_same_RemoteId()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 0 });
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "1",
                Subject: "First envelope",
                FromAddress: "bob@example.com",
                ReceivedAt: new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "first body"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single();
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();
        Assert.AreEqual("first body", await app.GetMessageBodyAsync(account.Id, original.Id));

        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 0 });
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "1",
                Subject: "Rebuilt envelope",
                FromAddress: "carol@example.com",
                ReceivedAt: new DateTimeOffset(2026, 8, 2, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "second body"));

        await app.SyncNowAsync(account.Id);
        var listed = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();
        Assert.AreEqual("Rebuilt envelope", listed.Subject);
        Assert.AreEqual("second body", await app.GetMessageBodyAsync(account.Id, listed.Id));
    }

    [TestMethod]
    public async Task Sync_unknown_then_real_UIDVALIDITY_invalidates_local_mapping()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 0 });
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "1",
                Subject: "Unknown epoch",
                FromAddress: "bob@example.com",
                ReceivedAt: new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "old mapping"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single();
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();

        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 7 });
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "1",
                Subject: "New epoch",
                FromAddress: "carol@example.com",
                ReceivedAt: new DateTimeOffset(2026, 8, 2, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "new mapping"));

        await app.SyncNowAsync(account.Id);
        var replaced = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();
        Assert.AreEqual("New epoch", replaced.Subject);
        Assert.AreNotEqual(original.Id, replaced.Id);
        Assert.AreEqual("new mapping", await app.GetMessageBodyAsync(account.Id, replaced.Id));
    }

    private static ManualAccountDraft ValidDraft() =>
        new(
            DisplayName: "Personal",
            EmailAddress: "alice@example.com",
            ImapHost: "imap.example.com",
            ImapPort: 993,
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            Password: "s3cret-password");
}
