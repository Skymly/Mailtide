using Mailtide.Core.Smtp;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SyntheticMailboxTests
{
    [TestMethod]
    [DataRow(1229)]
    [DataRow(4098)]
    public async Task Both_windows_read_the_matching_message_and_submit_only_its_selected_copy(int seed)
    {
        var a = new SyntheticMailbox(seed, "alpha");
        var b = new SyntheticMailbox(seed, "beta");
        using var f = new CoreAppFixture();
        await using var writer = await f.OpenAppAsync();
        await using var reader = await f.OpenAppAsync();
        foreach (var source in new[] { a, b })
        {
            var server = f.Imap.Servers[source.Address] = new();
            server.SeedMailboxes(source.Mailbox);
            server.SeedMessages(SyntheticMailbox.Inbox, source.Messages());
            var id = (await writer.AddManualAccountAsync(source.Login)).Id;
            await writer.SyncNowAsync(id);
        }

        var accounts = await reader.ListAccountsAsync();
        Assert.HasCount(2, accounts);
        var all = await reader.ListUnifiedInboxAsync();
        Assert.HasCount(128, all);
        Assert.HasCount(128, all.Select(m => m.Id).Distinct().ToList());
        foreach (var source in new[] { a, b })
        {
            var account = accounts.Single(x => x.EmailAddress == source.Address).Id;
            var inbox = (await reader.ListMailboxesAsync(account)).Single().Id;
            var thread = (await reader.ListMailboxThreadsAsync(account, inbox)).Single();
            Assert.HasCount(64, thread.Messages);
            Assert.IsTrue(thread.Messages.All(x => x.AccountId == account && x.MailboxId == inbox));
            var target = thread.Messages.Single(x => x.RemoteId == source.Target.ToString());
            var match = (await reader.SearchUnifiedInboxAsync(source.Needle)).Single();
            Assert.AreEqual(target.Id, match.Id);
            Assert.Contains(source.Needle, (await reader.GetMessageBodyAsync(account, target.Id))!);
            var attachment = (await reader.ListAttachmentsAsync(account, target.Id)).Single();
            Assert.AreEqual(SyntheticMailbox.FileName, attachment.FileName);
            var payload = (await reader.OpenAttachmentAsync(account, attachment.Id))!;
            CollectionAssert.AreEqual(source.Payload(1), payload.Content);
            var otherAccount = accounts.Single(x => x.Id != account).Id;
            Assert.IsNull(await reader.OpenAttachmentAsync(otherAccount, attachment.Id));
            Assert.IsNull(await reader.GetMessageBodyAsync(otherAccount, target.Id));
        }

        var from = accounts.Single(x => x.EmailAddress == a.Address).Id;
        var draft = await writer.SaveDraftAsync(from, new([SyntheticMailbox.Sender], "转发", a.Needle));
        var file = await writer.AddDraftAttachmentAsync(from, draft.Id, SyntheticMailbox.FileName, "application/pdf", a.Payload(2));
        await reader.SendAsync(draft, [file.Id]);
        await Task.WhenAll(reader.SendNowAsync(from), writer.SendNowAsync(from));
        await using var reopened = await f.OpenAppAsync();
        Assert.IsEmpty(await reopened.ListOutboxAsync(from));
        Assert.HasCount(128, await reopened.ListUnifiedInboxAsync());
        var submitted = f.Smtp.Submitted;
        Assert.IsTrue(Complete(a, submitted, Indexed(f)));
        var selected = submitted.Single();
        Assert.IsFalse(Complete(b, submitted, 128)); // Same visible names, wrong identity.
        Assert.IsFalse(Complete(a, [selected with { Attachments = [] }], 128));
        Assert.IsFalse(Complete(a, [selected with
        {
            Attachments = [selected.Attachments.Single() with { Content = a.Payload(1) }]
        }], 128));
        Assert.IsFalse(Complete(a, [selected, selected], 128));
        Assert.IsFalse(Complete(a, submitted, 127));
    }

    private static bool Complete(SyntheticMailbox source, IReadOnlyList<OutboundMessage> sent, long indexed) =>
        indexed == 128 && sent is [var item] && item.FromAddress == source.Address
        && item.BodyText == source.Needle && item.ToAddresses is [SyntheticMailbox.Sender]
        && item.Attachments is [var file] && file.FileName == SyntheticMailbox.FileName
        && file.Content.SequenceEqual(source.Payload(2));

    private static long Indexed(CoreAppFixture f)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(f.AppDataDirectory, "mailtide.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT count(*) FROM Messages m
            JOIN MessageSearchKeys k ON k.MessageId=m.Id
            JOIN MessageFts f ON f.rowid=k.SearchId AND f.MessageId=lower(m.Id)
            JOIN MessageSubstringFts t ON t.rowid=k.SearchId
            """;
        return (long)query.ExecuteScalar()!;
    }
}
