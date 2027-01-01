using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class LargeMailboxStoreTests
{
    [TestMethod]
    public async Task Large_Mailboxes_use_indexed_scopes_and_bounded_parameters_on_list_search_and_sync()
    {
        using var fixture = new CoreAppFixture();
        var inbox = new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox);
        var archive = new RemoteMailbox("Archive", "Archive", MailboxRole.Archive);
        fixture.Imap.SeedMailboxes(inbox, archive);
        var omitted = new RemoteAttachment("invoice.pdf", "application/pdf", []) { ContentOmitted = true };
        var messages = Enumerable.Range(0, 2002).Select(index =>
            new RemoteMessage(index.ToString(), "Report", "a@example.org", DateTimeOffset.UnixEpoch,
                false, "Invoice details") { Attachments = [omitted] }).ToArray();
        fixture.Imap.SeedMessages("INBOX", messages);
        fixture.Imap.SeedMessages("Archive", messages);
        var database = Path.Combine(fixture.AppDataDirectory, "mailtide.db");
        using var plans = new SqliteQueryPlans(database, listen: false);
        await using var app = await fixture.OpenAppAsync(plans);
        var account = await app.AddManualAccountAsync(new ManualAccountDraft("A", "a@example.org",
            "imap.example.org", 993, "smtp.example.org", 587, "test"));
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(account.Id));
        Assert.Contains("IX_TransferReviews_AccountId", string.Join('\n', plans.Plans.Values.SelectMany(rows => rows)));
        plans.Plans.Clear();

        var box = (await app.ListMailboxesAsync(account.Id)).Single(m => m.Role == MailboxRole.Inbox);
        Assert.AreEqual(2002, box.UnreadCount);
        Assert.HasCount(2002, await app.ListMessagesAsync(account.Id, box.Id));
        Assert.HasCount(2002, await app.ListUnifiedInboxAsync());
        Assert.HasCount(2002, await app.SearchUnifiedInboxAsync("has:attachment filename:INVOICE"));
        Assert.IsEmpty(await app.SearchMessagesAsync(account.Id, box.Id, "-filename:pdf"));
        Assert.HasCount(2002, await app.SearchMessagesAsync(account.Id, box.Id, "voice"));
        var readPlans = string.Join('\n', plans.Plans.Values.SelectMany(plan => plan));
        foreach (var index in new[] { "IX_Messages_AccountId_MailboxId_IsRead", "IX_Messages_MailboxId",
                     "IX_Mailboxes_Role", "IX_Attachments_MessageId" })
        {
            Assert.Contains(index, readPlans);
        }
        Assert.Contains("(AccountId=? AND MailboxId=? AND IsRead=?)", readPlans);
        Assert.Contains("MessageSubstringFts VIRTUAL TABLE INDEX", readPlans);
        Assert.DoesNotContain("SCAN a\n", readPlans + "\n");
        Assert.DoesNotContain("SCAN m\n", readPlans + "\n");

        // Ordinary expunge removes 2,001 Messages. The other Mailbox reuses a UID in a new epoch.
        fixture.Imap.SeedMailboxes(inbox, archive with { UidValidity = 2 });
        fixture.Imap.SeedMessages("INBOX", messages[0]);
        fixture.Imap.SeedMessages("Archive", messages[0] with { Subject = "Replacement", Attachments = [] });
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(account.Id));
        Assert.AreEqual("0", (await app.SearchUnifiedInboxAsync("filename:invoice")).Single().RemoteId);
        Assert.AreEqual("Replacement", (await app.SearchMessagesAsync(account.Id, box.Id, "in:archive")).Single().Subject);
        Assert.IsTrue(plans.MaxParameters <= 999, $"Largest command had {plans.MaxParameters} parameters.");

        using var db = StoreTestDatabase.Open(database);
        using var command = db.CreateCommand();
        foreach (var table in new[] { "Messages", "MessageSearchKeys", "MessageFts", "MessageSubstringFts" })
        {
            command.CommandText = $"SELECT count(*) FROM {table}";
            Assert.AreEqual(2L, command.ExecuteScalar(), table);
        }
        command.CommandText = "SELECT count(*) FROM Attachments";
        Assert.AreEqual(1L, command.ExecuteScalar());
    }
}
