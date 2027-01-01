using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ManifestProtocolTests
{
    [TestMethod]
    [DataRow("search")]
    [DataRow("summary")]
    [DataRow("disconnect")]
    [DataRow("empty-wire")]
    [DataRow("listing")]
    [DataRow("listing-twice")]
    public async Task A_short_response_never_authorizes_an_unobserved_removal(string partial)
    {
        using var f = new CoreAppFixture();
        var seed = Seed(3);
        var work = Seed(1, 88, path: "Work");
        await using var server = Start(seed, work);
        Guid a;
        string original;
        Guid lost;
        await using (var app = await OpenAsync(f))
        {
            _ = server.Schedule;
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
            var extra = (await app.ListMailboxesAsync(a)).Single(b => b.Path == "Work");
            lost = (await app.ListMessagesAsync(a, extra.Id)).Single().Id;
            await app.MarkReadLocallyAsync(a, lost);
            original = Digest(f.AppDataDirectory);
            var listing = partial is "listing" or "listing-twice";
            var op = listing ? Op.List : partial == "summary" ? Op.Summary : Op.Search;
            int ordinal = server.Schedule.Trace.Count(h => h.Operation == op) + 1;
            var reply = partial is "disconnect" or "empty-wire" ? Reply.Disconnect : Reply.OmitLast;
            var scheduled = server.Schedule.At(op, ordinal, reply);
            if (partial == "listing-twice") server.Schedule.At(op, ordinal + 1, reply);
            if (!listing)
            {
                server.Replace(seed with { Messages = partial == "empty-wire" ? [] : seed.Messages.Take(2).ToArray() });
                server.RemoveMailbox("Work");
            }
            await app.SyncNowAsync(a);
            Assert.IsTrue(scheduled.Arrived.IsCompleted);
            SyntheticEvidence.Write("manifest-failures", new
            {
                partial, original, Current = Digest(f.AppDataDirectory), Status = app.GetAccountStatus(a).State.ToString(),
                Mailboxes = (await app.ListMailboxesAsync(a)).Count,
                server.Stores, RemoteExists = listing && server.Snapshot("Work").Messages.Count == 1,
                Replies = server.Schedule.Trace.Select(h => $"{h.Operation}/{h.Number}/{h.Reply}").ToArray(),
            });
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
            Assert.AreEqual(original, Digest(f.AppDataDirectory));
            Assert.AreEqual(0, server.Stores);
        }
        await using var recovered = await OpenAsync(f);
        Assert.AreEqual(original, Digest(f.AppDataDirectory));
        Assert.AreEqual("epoch88 token1 end", await recovered.GetMessageBodyAsync(a, lost));
        server.Replace(seed with { Messages = [] });
        server.RemoveMailbox("Work");
        await recovered.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, recovered.GetAccountStatus(a).State);
        Assert.IsEmpty(await recovered.ListUnifiedInboxAsync());
        Assert.AreEqual(0, (await recovered.ListMailboxesAsync(a)).Single().UnreadCount);
        Assert.IsEmpty(await recovered.SearchUnifiedInboxAsync("epoch51"));
        Assert.AreEqual(new FlagSyncSummary(0, 0), await recovered.GetFlagSyncSummaryAsync(a));
        Assert.AreEqual(0, server.Stores);
        var after = Digest(f.AppDataDirectory);
        Assert.AreNotEqual(original, after);
        Assert.IsEmpty(StoreAudit.Read(f.AppDataDirectory).Files);
        await using var reader = await OpenAsync(f);
        Assert.AreEqual(after, Digest(f.AppDataDirectory));
        SyntheticEvidence.Write("manifest", new { partial, original, after, server.Commands, server.Bodies, server.Stores });
    }

    [TestMethod]
    [DataRow("summary")]
    [DataRow("search")]
    public async Task An_unordered_manifest_still_commits_newest_UIDs_first(string reversed)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(193));
        var target = reversed == "summary" ? Op.Summary : Op.Search;
        server.Schedule.At(target, 1, Reply.Reverse);
        server.Schedule.At(Op.Summary, 2, Reply.Disconnect);
        await using var app = await OpenAsync(f);
        var a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
        var rows = await app.ListUnifiedInboxAsync();
        Assert.HasCount(192, rows);
        Assert.AreEqual("193", rows[0].RemoteId);
        Assert.AreEqual("2", rows[^1].RemoteId);
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
        Assert.AreEqual(193, server.Bodies);
        Assert.HasCount(193, await app.ListUnifiedInboxAsync());
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_negative_status_is_not_an_authoritative_absence(bool refuse)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(2), Seed(1, 91, path: "Work"));
        _ = server.Schedule;
        await using var app = await OpenAsync(f);
        Guid a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
        string original = Digest(f.AppDataDirectory);
        if (refuse)
        {
            var trace = server.Schedule.Trace;
            int listed = trace.Count(t => t.Operation == Op.List);
            server.Schedule.At(Op.List, listed + 1, Reply.OmitLast);
            server.Schedule.At(Op.List, listed + 2, Reply.OmitLast);
            var denied = server.Schedule.At(Op.Status, trace.Count(t => t.Operation == Op.Status) + 3, Reply.Refuse);
            await app.SyncNowAsync(a);
            Assert.IsTrue(denied.Arrived.IsCompleted);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
            Assert.AreEqual(original, Digest(f.AppDataDirectory));
            await app.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
            Assert.AreEqual(original, Digest(f.AppDataDirectory));
        }
        server.RemoveMailbox("Work");
        await app.SyncNowAsync(a);
        if (app.GetAccountStatus(a).State == AccountSyncState.Error)
        {
            // A stale cached folder may fail STATUS. Only a fresh lookup can
            // settle this on a subsequent sync, with no data loss in between.
            Assert.AreEqual(original, Digest(f.AppDataDirectory));
            await app.SyncNowAsync(a);
        }
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
        Assert.AreEqual("INBOX", (await app.ListMailboxesAsync(a)).Single().Path);
        Assert.HasCount(2, await app.ListUnifiedInboxAsync());
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("repeat")]
    [DataRow("cancel")]
    [DataRow("change-during-body")]
    [DataRow("change-during-page")]
    public async Task Reused_UIDs_never_inherit_the_previous_epoch_when_an_import_is_interrupted(string point)
    {
        using var f = new CoreAppFixture();
        var original = Seed(1, 51, 193);
        original = original with { Messages = [original.Messages[0] with { IsFlagged = true }] };
        await using var server = Start(original);
        _ = server.Schedule;
        Guid a, previous, attachment;
        var arrivals = new List<InboxArrival>();
        bool changes = point.StartsWith("change-", StringComparison.Ordinal);
        bool firstPageCommitted = point != "change-during-body";
        string checkpoint;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            app.InboxMessageArrived += (_, m) => arrivals.Add(m);
            await app.SyncNowAsync(a);
            previous = (await app.ListUnifiedInboxAsync()).Single().Id;
            attachment = (await app.ListAttachmentsAsync(a, previous)).Single().Id;
            await app.MarkReadLocallyAsync(a, previous);
            server.Replace(Seed(193, 52));
            var op = firstPageCommitted ? Op.Summary : Op.Body;
            int ordinal = server.Schedule.Trace.Count(h => h.Operation == op) + (firstPageCommitted ? 2 : 1);
            var reply = changes ? Reply.ReportEpoch : point == "repeat" ? Reply.ReplayPage : Reply.Normal;
            var halt = server.Schedule.At(op, ordinal, reply, hold: true);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var transfer = app.SyncNowAsync(a, cancel.Token);
            try
            {
                await halt.Arrived.WaitAsync(cancel.Token);
                if (changes) server.Replace(Seed(193, 53));
                if (point == "cancel")
                {
                    cancel.Cancel();
                    await Assert.ThrowsAsync<OperationCanceledException>(() => transfer.WaitAsync(TimeSpan.FromSeconds(10)));
                }
            }
            finally { halt.Release(); }
            if (point != "cancel")
            {
                await transfer;
                Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
            }
            var old = (await app.SearchUnifiedInboxAsync("epoch51")).Single();
            Assert.AreEqual(previous, old.Id);
            Assert.IsTrue(old.IsRead && old.IsFlagged);
            var prior = await app.OpenAttachmentAsync(a, attachment);
            Assert.IsNotNull(prior);
            CollectionAssert.AreEqual(A.Payload(244), prior.Content);
            Assert.HasCount(firstPageCommitted ? 192 : 0, await app.SearchUnifiedInboxAsync("epoch52"));
            Assert.IsEmpty(await app.SearchUnifiedInboxAsync("epoch53"));
            Assert.AreEqual(firstPageCommitted ? 192 : 0, (await app.ListMailboxesAsync(a)).Single().UnreadCount);
            if (firstPageCommitted)
            {
                StringAssert.StartsWith(old.RemoteId, "moved:");
                var replacement = (await app.ListUnifiedInboxAsync()).Single(m => m.RemoteId == "193");
                Assert.AreNotEqual(previous, replacement.Id);
                Assert.IsFalse(replacement.IsRead || replacement.IsFlagged);
                var blob = (await app.ListAttachmentsAsync(a, replacement.Id)).Single();
                Assert.AreNotEqual(attachment, blob.Id);
                CollectionAssert.AreEqual(A.Payload(245), (await app.OpenAttachmentAsync(a, blob.Id))!.Content);
            }
            Assert.AreEqual(new FlagSyncSummary(firstPageCommitted ? 0 : 1, 0), await app.GetFlagSyncSummaryAsync(a));
            Assert.IsEmpty(arrivals);
            Assert.AreEqual(0, server.Stores);
            checkpoint = Digest(f.AppDataDirectory);
        }
        int before = server.Bodies;
        string final;
        await using (var recovered = await OpenAsync(f))
        {
            Assert.AreEqual(checkpoint, Digest(f.AppDataDirectory));
            recovered.InboxMessageArrived += (_, m) => arrivals.Add(m);
            await recovered.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Idle, recovered.GetAccountStatus(a).State);
            Assert.AreEqual(changes ? 193 : 1, server.Bodies - before);
            Assert.IsEmpty(await recovered.SearchUnifiedInboxAsync("epoch51"));
            Assert.HasCount(changes ? 0 : 193, await recovered.SearchUnifiedInboxAsync("epoch52"));
            Assert.HasCount(changes ? 193 : 0, await recovered.SearchUnifiedInboxAsync("epoch53"));
            Assert.AreEqual(193, (await recovered.ListMailboxesAsync(a)).Single().UnreadCount);
            Assert.AreEqual(193, (await recovered.ListAccountsAsync()).Single().UnreadCount);
            Assert.AreEqual(new FlagSyncSummary(0, 0), await recovered.GetFlagSyncSummaryAsync(a));
            var current = await recovered.ListUnifiedInboxAsync();
            Assert.HasCount(193, current);
            Assert.IsTrue(current.All(m => m.Id != previous && !m.IsRead && !m.IsFlagged));
            var blob = (await recovered.ListAttachmentsAsync(a, current[0].Id)).Single();
            Assert.AreNotEqual(attachment, blob.Id);
            CollectionAssert.AreEqual(A.Payload(changes ? 246 : 245),
                (await recovered.OpenAttachmentAsync(a, blob.Id))!.Content);
            var audit = StoreAudit.Read(f.AppDataDirectory);
            audit.RequireClean();
            Assert.HasCount(2, audit.Files);
            final = Digest(f.AppDataDirectory);
        }
        await using var reader = await OpenAsync(f);
        reader.InboxMessageArrived += (_, m) => arrivals.Add(m);
        var end = server.Bodies;
        await reader.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reader.GetAccountStatus(a).State);
        Assert.AreEqual(final, Digest(f.AppDataDirectory));
        Assert.AreEqual(end, server.Bodies);
        Assert.AreEqual(0, server.Stores);
        Assert.IsEmpty(arrivals);
        SyntheticEvidence.Write("uid-reuse", new { point, checkpoint, final, before, end,
            server.Stores, server.Bodies, server.Commands, server.BodyRequests, New = arrivals.Count });
    }

    internal static string Digest(string root)
    {
        var report = StoreAudit.Read(root);
        report.RequireClean();
        using var db = UpgradeMatrixTests.Inspect(root);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string item) => hash.AppendData(Encoding.UTF8.GetBytes(item + "\n"));
        foreach (var table in new[] { "Mailboxes", "Messages", "PendingFlags", "Attachments", "MessageSearchKeys", "MessageFts" })
        {
            Add(table);
            using var sql = db.CreateCommand();
            sql.CommandText = $"SELECT * FROM {table} ORDER BY rowid";
            using var rows = sql.ExecuteReader();
            while (rows.Read())
                for (int i = 0; i < rows.FieldCount; ++i)
                    Add(System.Text.Json.JsonSerializer.Serialize(rows.GetValue(i)));
        }
        foreach (var pair in report.Files.OrderBy(p => p.Key, StringComparer.Ordinal))
            Add(pair.Key + "/" + pair.Value);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
