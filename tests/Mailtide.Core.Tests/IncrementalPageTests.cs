using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class IncrementalPageTests
{
    [TestMethod]
    [DataRow(191, 0)]
    [DataRow(192, 0)]
    [DataRow(193, 1)]
    [DataRow(384, 0)]
    [DataRow(385, 2)]
    [DataRow(577, 1)]
    public async Task Reopen_only_fetches_the_uncommitted_suffix_and_announces_a_later_arrival(int count, int stop)
    {
        using var f = new CoreAppFixture();
        var box = Seed(count);
        await using var server = Start(box);
        var deliveries = new List<InboxArrival>();
        var progress = new List<int>();
        Guid a;
        var kept = stop == 0 ? count : stop * 192;
        Guid last;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            app.InboxMessageArrived += (_, arrival) => deliveries.Add(arrival);
            app.SyncProgress += (_, p) => { if (!p.Complete) progress.Add(p.Processed); };
            if (stop == 0)
            {
                await app.SyncNowAsync(a, timeout.Token);
                Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
            }
            else
            {
                var hold = server.Schedule.At(ImapOperation.Summary, stop + 1, hold: true);
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var pending = app.SyncNowAsync(a, cancel.Token);
                try
                {
                    await hold.Arrived.WaitAsync(timeout.Token);
                    await using var peer = await OpenAsync(f);
                    await CheckPrefixAsync(peer, a, count, kept);
                    Assert.IsFalse(pending.IsCompleted);
                    cancel.Cancel();
                    await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));
                    Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
                }
                finally { hold.Release(); }
            }
            last = await CheckPrefixAsync(app, a, count, kept);
            CollectionAssert.AreEqual(Enumerable.Range(1, (kept + 191) / 192)
                .Select(i => Math.Min(i * 192, kept)).ToArray(), progress);
            Assert.AreEqual(kept, server.Bodies);
            Assert.AreEqual(kept, server.BodyRequests);
            Assert.IsEmpty(deliveries);
        }

        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        await using var reopened = await OpenAsync(f);
        reopened.InboxMessageArrived += (_, arrival) => deliveries.Add(arrival);
        var before = server.Bodies;
        await reopened.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(a).State);
        Assert.AreEqual(count - kept, server.Bodies - before);
        Assert.AreEqual(last, await CheckPrefixAsync(reopened, a, count, count));
        await reopened.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(a).State);
        Assert.AreEqual(count, server.BodyRequests);
        Assert.AreEqual(count, server.Bodies);
        Assert.IsEmpty(deliveries);
        var extra = Seed(1, start: count + 1).Messages.Single();
        server.Replace(box with { Messages = [.. box.Messages, extra], UidNext = extra.Uid + 1 });
        await reopened.SyncNowAsync(a);
        await reopened.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(a).State);
        var arrival = deliveries.Single();
        var first = (await reopened.ListUnifiedInboxAsync()).First();
        Assert.AreEqual(first.Id, arrival.MessageId);
        Assert.AreEqual(a, arrival.AccountId);
        Assert.AreEqual(extra.Subject, arrival.Subject);
        Assert.AreEqual(count + 1, server.BodyRequests);
        Assert.AreEqual(count + 1, server.Bodies);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("page-reuse", new { count, stop, kept, progress, before,
            server.Bodies, server.BodyRequests, server.BodyCommands, server.Commands, New = deliveries.Count });
    }

    private static async Task<Guid> CheckPrefixAsync(MailtideApp app, Guid account, int count, int kept)
    {
        var rows = await app.ListUnifiedInboxAsync();
        CollectionAssert.AreEqual(Enumerable.Range(count - kept + 1, kept).Reverse().Select(i => i.ToString()).ToArray(),
            rows.Select(m => m.RemoteId).ToArray());
        Assert.HasCount(kept, await app.SearchUnifiedInboxAsync("epoch51"));
        var first = rows[0];
        Assert.AreEqual($"epoch51 token{count} end", (await app.GetMessageBodyAsync(account, first.Id))?.TrimEnd());
        var file = (await app.ListAttachmentsAsync(account, first.Id)).Single();
        var content = await app.OpenAttachmentAsync(account, file.Id);
        Assert.IsNotNull(content);
        CollectionAssert.AreEqual(A.Payload(51 + count), content.Content);
        return first.Id;
    }

    [TestMethod]
    public async Task Unknown_lengths_use_bounded_batches_and_empty_content_can_be_requested_explicitly()
    {
        using var f = new CoreAppFixture();
        var sample = Seed(129);
        var messages = sample.Messages.ToArray();
        messages[55] = messages[55] with { BodyText = "" };
        await using var server = Start(sample with { Messages = messages });
        server.Schedule.At(ImapOperation.Summary, 1, ImapReply.OmitSize);
        Guid a;
        Guid id;
        var counts = new List<int>();
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            app.SyncProgress += (_, p) => { if (!p.Complete) counts.Add(p.Processed); };
            await app.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
            CollectionAssert.AreEqual(new[] { 128, 129 }, counts);
            var rows = await app.ListUnifiedInboxAsync();
            Assert.HasCount(129, rows);
            Assert.IsTrue(rows.All(m => m.SizeBytes == 0));
            id = rows.Single(m => m.RemoteId == "56").Id;
            Assert.AreEqual("", await app.GetMessageBodyAsync(a, id));
            Assert.AreEqual(129, server.Bodies);
        }
        await using var reopened = await OpenAsync(f);
        await reopened.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(a).State);
        Assert.IsTrue((await reopened.ListUnifiedInboxAsync()).All(m => m.SizeBytes > 0));
        Assert.AreEqual(129, server.BodyRequests);
        messages[55] = messages[55] with { BodyText = "refetched exclusive" };
        server.Replace(sample with { Messages = messages });
        await reopened.FetchMessageBodyAsync(a, id);
        Assert.AreEqual("refetched exclusive", await reopened.GetMessageBodyAsync(a, id));
        Assert.AreEqual(id, (await reopened.SearchUnifiedInboxAsync("refetched")).Single().Id);
        Assert.AreEqual(130, server.BodyRequests);
        Assert.AreEqual(130, server.Bodies);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("page-sizes", new { Mode = "unknown", counts, server.BodyRequests, server.Bodies });
    }

    [TestMethod, DoNotParallelize]
    public async Task A_real_body_over_the_batch_budget_is_complete_and_isolated()
    {
        using var f = new CoreAppFixture();
        var box = Seed(3);
        var messages = box.Messages.ToArray();
        const int budget = 8 * 1024 * 1024;
        var large = "longbegin " + string.Concat(Enumerable.Repeat(new string(' ', 510) + "\r\n", budget / 512))
            + "longend";
        messages[1] = messages[1] with { BodyText = large };
        await using var server = Start(box with { Messages = messages });
        var counts = new List<int>();
        Guid a;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            app.SyncProgress += (_, p) => { if (!p.Complete) counts.Add(p.Processed); };
            await app.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, counts);
            Assert.AreEqual(3, server.Bodies);
            Assert.IsGreaterThan((long)budget, server.SentBytes);
        }

        await using var reopened = await OpenAsync(f);
        await reopened.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(a).State);
        var row = (await reopened.SearchUnifiedInboxAsync("longend")).Single();
        Assert.AreEqual("2", row.RemoteId);
        Assert.IsGreaterThan((long)budget, row.SizeBytes);
        Assert.AreEqual((long)messages[1].Rfc822.Length, row.SizeBytes);
        var restored = await reopened.GetMessageBodyAsync(a, row.Id);
        Assert.IsNotNull(restored);
        Assert.IsTrue(large.ReplaceLineEndings("\n") == restored.ReplaceLineEndings("\n"));
        Assert.AreEqual(3, server.BodyRequests);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("page-sizes", new { Mode = "oversize", counts, server.BodyRequests,
            server.Bodies, row.SizeBytes, server.SentBytes });
    }

    [TestMethod]
    public async Task A_missing_literal_cannot_be_checkpointed_as_an_empty_message()
    {
        using var f = new CoreAppFixture();
        var box = Seed(1);
        await using var server = Start(box);
        server.Schedule.At(ImapOperation.Body, 1, ImapReply.OmitLast);
        Guid a;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
            Assert.AreEqual(1, server.BodyRequests);
            Assert.AreEqual(0, server.Bodies);
            Assert.IsEmpty(await app.ListUnifiedInboxAsync());
        }
        var notices = new List<InboxArrival>();
        await using var reopened = await OpenAsync(f);
        reopened.InboxMessageArrived += (_, m) => notices.Add(m);
        await reopened.SyncNowAsync(a);
        await CheckPrefixAsync(reopened, a, 1, 1);
        Assert.AreEqual(2, server.BodyRequests);
        Assert.AreEqual(1, server.Bodies);
        Assert.IsEmpty(notices);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }
}
