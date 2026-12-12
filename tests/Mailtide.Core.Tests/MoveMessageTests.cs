using Mailtide.Core;
using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class MoveMessageTests
{
    [TestMethod]
    public async Task Archive_revalidates_mailbox_and_UIDVALIDITY_before_sending_MOVE()
    {
        using var fixture = new CoreAppFixture();
        var inbox = new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 17 };
        var archive = new RemoteMailbox("Archive", "Archive", MailboxRole.Archive);
        fixture.Imap.SeedMailboxes(inbox, archive);
        fixture.Imap.SeedMessages("INBOX", Message("1", "Keep"));
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var original = (await app.ListUnifiedInboxAsync()).Single();
        var dest = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Archive);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.ArchiveMessageFromMailboxAsync(account.Id, Guid.NewGuid(), original.Id, dest.Id));
        fixture.Imap.SeedMailboxes(inbox with { UidValidity = 18 }, archive);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.ArchiveMessageFromMailboxAsync(account.Id, original.MailboxId, original.Id, dest.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.MoveMessageAsync(account.Id, original.Id, dest.Id));
        fixture.Imap.SeedMailboxes(inbox, archive with { UidValidity = 2 });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.ArchiveMessageFromMailboxAsync(account.Id, original.MailboxId, original.Id, dest.Id));
        Assert.IsNull(fixture.Imap.LastMoveRemoteId);
        Assert.AreEqual(original.Id, (await app.ListUnifiedInboxAsync()).Single().Id);
    }

    [TestMethod]
    public async Task MoveMessage_refiles_to_destination_Mailbox_and_keeps_Id()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", Role: null));
        fixture.Imap.SeedMessages("INBOX", Message("uid-1", "File me"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Inbox);
        var archive = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Name == "Archive");
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();

        await app.MoveMessageAsync(account.Id, original.Id, archive.Id);

        Assert.AreEqual("INBOX", fixture.Imap.LastMoveSourcePath);
        Assert.AreEqual("Archive", fixture.Imap.LastMoveDestinationPath);
        Assert.AreEqual("uid-1", fixture.Imap.LastMoveRemoteId);
        Assert.IsEmpty(await app.ListMessagesAsync(account.Id, inbox.Id));
        var moved = (await app.ListMessagesAsync(account.Id, archive.Id)).Single();
        Assert.AreEqual(original.Id, moved.Id);
        Assert.AreEqual("File me", moved.Subject);
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
    }

    [TestMethod]
    public async Task MoveMessage_same_Mailbox_is_a_no_op()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        fixture.Imap.SeedMessages("INBOX", Message("uid-1", "Stay"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single();
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();

        await app.MoveMessageAsync(account.Id, original.Id, inbox.Id);

        Assert.IsNull(fixture.Imap.LastMoveRemoteId);
        Assert.HasCount(1, await app.ListMessagesAsync(account.Id, inbox.Id));
    }

    [TestMethod]
    public async Task MoveMessage_missing_or_other_Account_Mailbox_is_an_error()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", Role: null));
        fixture.Imap.SeedMessages("INBOX", Message("uid-1", "Nope"));

        await using var app = await fixture.OpenAppAsync();
        var accountA = await app.AddManualAccountAsync(ValidDraft("A", "a@example.com"));
        await app.SyncNowAsync(accountA.Id);
        var inboxA = (await app.ListMailboxesAsync(accountA.Id)).Single(m => m.Role == MailboxRole.Inbox);
        var message = (await app.ListMessagesAsync(accountA.Id, inboxA.Id)).Single();

        var accountB = await app.AddManualAccountAsync(ValidDraft("B", "b@example.com"));
        await app.SyncNowAsync(accountB.Id);
        var archiveB = (await app.ListMailboxesAsync(accountB.Id)).Single(m => m.Name == "Archive");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => app.MoveMessageAsync(accountA.Id, message.Id, Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => app.MoveMessageAsync(accountA.Id, message.Id, archiveB.Id));
        Assert.HasCount(1, await app.ListMessagesAsync(accountA.Id, inboxA.Id));
    }

    [TestMethod]
    public async Task MoveMessage_when_destination_already_has_same_RemoteId_keeps_both_Messages()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", Role: null));
        fixture.Imap.SeedMessages("INBOX", Message("1", "From inbox"));
        fixture.Imap.SeedMessages("Archive", Message("1", "Already archived"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Inbox);
        var archive = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Name == "Archive");
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();
        var existingId = (await app.ListMessagesAsync(account.Id, archive.Id)).Single().Id;

        await app.MoveMessageAsync(account.Id, original.Id, archive.Id);

        Assert.IsEmpty(await app.ListMessagesAsync(account.Id, inbox.Id));
        var archived = await app.ListMessagesAsync(account.Id, archive.Id);
        Assert.HasCount(2, archived);
        Assert.AreEqual(original.Id, archived.Single(m => m.Subject == "From inbox").Id);
        Assert.AreEqual(existingId, archived.Single(m => m.Subject == "Already archived").Id);
        Assert.AreEqual("2", archived.Single(m => m.Subject == "From inbox").RemoteId);
        Assert.AreEqual("1", archived.Single(m => m.Subject == "Already archived").RemoteId);
    }

    [TestMethod]
    public async Task MoveMessage_without_COPYUID_uses_local_sentinel_and_skips_later_IMAP_flags()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.OmitMoveCopyUid = true;
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", Role: null));
        fixture.Imap.SeedMessages("INBOX", Message("1", "From inbox"));
        fixture.Imap.SeedMessages("Archive", Message("1", "Already archived"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Inbox);
        var archive = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Name == "Archive");
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();

        await app.MoveMessageAsync(account.Id, original.Id, archive.Id);

        var moved = (await app.ListMessagesAsync(account.Id, archive.Id))
            .Single(m => m.Subject == "From inbox");
        Assert.IsTrue(
            moved.RemoteId.StartsWith("moved:", StringComparison.Ordinal),
            moved.RemoteId);
        Assert.AreEqual("1", fixture.Imap.LastMoveRemoteId);

        await app.MarkReadAsync(account.Id, moved.Id);

        var reread = (await app.ListMessagesAsync(account.Id, archive.Id))
            .Single(m => m.Id == moved.Id);
        Assert.IsTrue(reread.IsRead);
        Assert.IsNull(fixture.Imap.LastSetSeenRemoteId);
    }

    [TestMethod]
    public async Task MoveMessage_without_COPYUID_does_not_keep_source_UID()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.OmitMoveCopyUid = true;
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", Role: null));
        fixture.Imap.SeedMessages("INBOX", Message("1", "From inbox"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Inbox);
        var archive = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Name == "Archive");
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();

        await app.MoveMessageAsync(account.Id, original.Id, archive.Id);

        var moved = (await app.ListMessagesAsync(account.Id, archive.Id)).Single();
        Assert.AreNotEqual("1", moved.RemoteId);
        Assert.IsTrue(moved.RemoteId.StartsWith("moved:", StringComparison.Ordinal), moved.RemoteId);
    }

    [TestMethod]
    public async Task MoveMessage_when_COPYUID_collides_uses_local_sentinel()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.MoveCopyUidOverride = "1";
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", Role: null));
        fixture.Imap.SeedMessages("INBOX", Message("9", "From inbox"));
        fixture.Imap.SeedMessages("Archive", Message("1", "Already archived"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Inbox);
        var archive = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Name == "Archive");
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();

        await app.MoveMessageAsync(account.Id, original.Id, archive.Id);

        var archived = await app.ListMessagesAsync(account.Id, archive.Id);
        Assert.HasCount(2, archived);
        Assert.IsTrue(
            archived.Single(m => m.Subject == "From inbox").RemoteId
                .StartsWith("moved:", StringComparison.Ordinal));
        Assert.AreEqual("1", archived.Single(m => m.Subject == "Already archived").RemoteId);
    }

    [TestMethod]
    public async Task MoveMessage_IMAP_failure_leaves_Message_in_place()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", Role: null));
        fixture.Imap.SeedMessages("INBOX", Message("uid-1", "Keep"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var inbox = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Inbox);
        var archive = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Name == "Archive");
        var original = (await app.ListMessagesAsync(account.Id, inbox.Id)).Single();

        fixture.Imap.FailWith = new ImapProtocolException("NO MOVE");

        await Assert.ThrowsAsync<ImapProtocolException>(
            () => app.MoveMessageAsync(account.Id, original.Id, archive.Id));
        Assert.HasCount(1, await app.ListMessagesAsync(account.Id, inbox.Id));
        Assert.IsEmpty(await app.ListMessagesAsync(account.Id, archive.Id));
    }

    private static RemoteMessage Message(string remoteId, string subject) =>
        new(
            RemoteId: remoteId,
            Subject: subject,
            FromAddress: "bob@example.com",
            ReceivedAt: new DateTimeOffset(2026, 8, 8, 9, 0, 0, TimeSpan.Zero),
            IsRead: false,
            BodyText: "body");

    private static ManualAccountDraft ValidDraft(string displayName = "Personal", string email = "alice@example.com") =>
        new(
            DisplayName: displayName,
            EmailAddress: email,
            ImapHost: "imap.example.com",
            ImapPort: 993,
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            Password: "s3cret-password");
}
