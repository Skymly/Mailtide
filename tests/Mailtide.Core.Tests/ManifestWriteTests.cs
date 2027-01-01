using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ManifestWriteTests
{
    [TestMethod]
    [DataRow("purge", "DELETE", "Messages")]
    [DataRow("purge", "DELETE", "Attachments")]
    [DataRow("purge", "DELETE", "MessageSearchKeys")]
    [DataRow("purge", "DELETE", "PendingFlags")]
    [DataRow("epoch", "DELETE", "PendingFlags")]
    [DataRow("epoch", "UPDATE", "Messages")]
    [DataRow("append", "INSERT", "Messages")]
    [DataRow("append", "INSERT", "MessageSearchKeys")]
    [DataRow("append", "INSERT", "Attachments")]
    [DataRow("envelope", "UPDATE", "Messages")]
    public async Task A_silently_skipped_write_must_not_publish_a_false_checkpoint(
        string path, string action, string table)
    {
        using var f = new CoreAppFixture();
        string root = f.AppDataDirectory;
        var seed = Seed(1);
        await using var server = Start(seed);
        Guid account;
        MessageInfo old;
        Guid file;
        bool pending = path is "purge" or "epoch";
        var arrivals = new List<InboxArrival>();
        await using (var app = await OpenAsync(f))
        {
            account = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(account);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
            old = (await app.ListUnifiedInboxAsync()).Single();
            file = (await app.ListAttachmentsAsync(account, old.Id)).Single().Id;
            if (pending) await app.MarkReadLocallyAsync(account, old.Id);
            server.Replace(path switch
            {
                "purge" => seed with { Messages = [] },
                "epoch" => Seed(1, 52),
                "append" => Seed(2),
                "envelope" => seed with { Messages = [seed.Messages[0] with { Subject = "changed" }] },
                _ => throw new ArgumentException(path),
            });
            Sql(root, $"CREATE TRIGGER deny_row BEFORE {action} ON {table} BEGIN SELECT RAISE(IGNORE); END;");
            app.InboxMessageArrived += (_, m) => arrivals.Add(m);
            await app.SyncNowAsync(account);
            var state = app.GetAccountStatus(account).State;
            var audit = StoreAudit.Read(root);
            var rows = await app.ListUnifiedInboxAsync();
            SyntheticEvidence.Write("sync-write", new
            {
                path, action, table, State = state.ToString(), Count = rows.Count,
                Issues = audit.Issues.Select(i => i.Kind).ToArray(), Files = audit.Files.Count, New = arrivals.Count,
            });
            Assert.AreEqual(AccountSyncState.Error, state, $"{path}/{table} with {audit.Issues.Count} issues");
            Assert.IsEmpty(arrivals);
            Assert.AreEqual(0, server.Stores);
            audit.RequireClean();
            Assert.AreEqual(old.Id, rows.Single().Id);
            Assert.AreEqual(old.Subject, rows.Single().Subject);
            Assert.AreEqual(old.RemoteId, rows.Single().RemoteId);
            Assert.AreEqual(pending, rows.Single().IsRead);
            Assert.AreEqual(1, audit.Files.Count);
            Sql(root, "DROP TRIGGER deny_row;");
        }
        await using var reopened = await OpenAsync(f);
        Assert.AreEqual(old.Id, (await reopened.SearchUnifiedInboxAsync("epoch51")).Single().Id);
        var recovered = await reopened.OpenAttachmentAsync(account, file);
        Assert.IsNotNull(recovered);
        CollectionAssert.AreEqual(A.Payload(52), recovered.Content);
        Assert.AreEqual(new FlagSyncSummary(pending ? 1 : 0, 0), await reopened.GetFlagSyncSummaryAsync(account));
        reopened.InboxMessageArrived += (_, m) => arrivals.Add(m);
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(account).State);
        var current = await reopened.ListUnifiedInboxAsync();
        Assert.HasCount(path switch { "purge" => 0, "append" => 2, _ => 1 }, current);
        Assert.HasCount(path == "append" ? 1 : 0, arrivals);
        Assert.AreEqual(0, server.Stores);
        Assert.AreEqual(new FlagSyncSummary(0, 0), await reopened.GetFlagSyncSummaryAsync(account));
        if (path == "envelope")
            Assert.AreEqual(old.Id, (await reopened.SearchUnifiedInboxAsync("changed")).Single().Id);
        if (path == "epoch")
        {
            Assert.AreNotEqual(old.Id, current.Single().Id);
            Assert.IsFalse(current.Single().IsRead);
            Assert.IsEmpty(await reopened.SearchUnifiedInboxAsync("epoch51"));
            Assert.HasCount(1, await reopened.SearchUnifiedInboxAsync("epoch52"));
        }
        var final = StoreAudit.Read(root);
        final.RequireClean();
        Assert.HasCount(current.Count, final.Files);
    }

    [TestMethod]
    [DataRow("fetch", "Attachments")]
    [DataRow("copy", "Attachments")]
    [DataRow("copy", "Messages")]
    [DataRow("copy", "MessageSearchKeys")]
    public async Task Manual_and_remote_copy_writes_cannot_succeed_without_their_records(string path, string table)
    {
        using var f = new CoreAppFixture();
        var seed = Seed(1);
        bool fetch = path == "fetch";
        var empty = seed with { Messages = [seed.Messages[0] with { Attachments = [], BodyText = "" }] };
        await using var server = Start(fetch ? empty : seed, Seed(0, 91, path: "Work"));
        Guid a, id, destination;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(a);
            id = (await app.ListUnifiedInboxAsync()).Single().Id;
            destination = (await app.ListMailboxesAsync(a)).Single(b => b.Path == "Work").Id;
            if (fetch) server.Replace(seed);
            Sql(f.AppDataDirectory, $"CREATE TRIGGER deny_row BEFORE INSERT ON {table} BEGIN SELECT RAISE(IGNORE); END;");
            await Assert.ThrowsAsync<InvalidDataException>(() => fetch
                ? app.FetchMessageBodyAsync(a, id)
                : app.CopyMessageAsync(a, id, destination));
            Sql(f.AppDataDirectory, "DROP TRIGGER deny_row;");
            Assert.IsEmpty(await app.ListMessagesAsync(a, destination));
            Assert.AreEqual(fetch ? 0 : 1, server.Copies);
            var held = StoreAudit.Read(f.AppDataDirectory);
            held.RequireClean();
            Assert.HasCount(fetch ? 0 : 1, held.Files);
            if (fetch) Assert.AreEqual("", await app.GetMessageBodyAsync(a, id));
        }

        await using var reopened = await OpenAsync(f);
        if (fetch) await reopened.FetchMessageBodyAsync(a, id);
        await reopened.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(a).State);
        var item = fetch ? id : (await reopened.ListMessagesAsync(a, destination)).Single().Id;
        var blob = (await reopened.ListAttachmentsAsync(a, item)).Single();
        var file = await reopened.OpenAttachmentAsync(a, blob.Id);
        Assert.IsNotNull(file);
        CollectionAssert.AreEqual(A.Payload(52), file.Content);
        Assert.AreEqual(fetch ? 0 : 1, server.Copies);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("INSERT")]
    [DataRow("UPDATE")]
    [DataRow("DELETE")]
    public async Task An_ignored_mailbox_write_does_not_finish_the_snapshot(string verb)
    {
        using var f = new CoreAppFixture();
        var work = Seed(1, 71, path: "Work");
        await using var server = Start(Seed(1), work);
        Guid a;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            if (verb == "DELETE")
            {
                await app.SyncNowAsync(a);
                server.Replace(work with { Attributes = ["Noselect"] });
            }
            Sql(f.AppDataDirectory, $"CREATE TRIGGER deny_row BEFORE {verb} ON Mailboxes BEGIN SELECT RAISE(IGNORE); END;");
            await app.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
            Sql(f.AppDataDirectory, "DROP TRIGGER deny_row;");
            StoreAudit.Read(f.AppDataDirectory).RequireClean();
            if (verb == "INSERT") Assert.IsEmpty(await app.ListUnifiedInboxAsync());
        }
        await using var reopened = await OpenAsync(f);
        var arrivals = new List<InboxArrival>();
        reopened.InboxMessageArrived += (_, m) => arrivals.Add(m);
        await reopened.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(a).State);
        Assert.HasCount(verb == "DELETE" ? 1 : 2, await reopened.ListMailboxesAsync(a));
        Assert.HasCount(1, await reopened.ListUnifiedInboxAsync());
        Assert.IsEmpty(arrivals);
        server.Replace(Seed(2));
        await reopened.SyncNowAsync(a);
        Assert.HasCount(1, arrivals);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    internal static void Sql(string root, string sql)
    {
        using var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db"));
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
