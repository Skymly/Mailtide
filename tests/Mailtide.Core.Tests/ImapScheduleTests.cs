using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ImapScheduleTests
{
    internal static readonly SyntheticMailbox A = new(1229, "alpha");
    internal static SeededMailbox Seed(int count, uint epoch = 51, int start = 1, string path = "INBOX") =>
        new(path, path == "INBOX" ? ["Inbox"] : [], Enumerable.Range(start, count)
            .Select(i => new SeededImapMessage((uint)i, $"Message {epoch} uid{i}", SyntheticMailbox.Sender,
                DateTimeOffset.UnixEpoch.AddMinutes(i), false, $"epoch{epoch} token{i} end",
                i == start || i == start + count - 1
                    ? [new("file.bin", "application/octet-stream", A.Payload(checked((int)epoch + i)))] : null)
            {
                InternetMessageId = $"<common-{i}@example.invalid>",
            }).ToArray()) { UidValidity = epoch };

    internal static LoopbackImapServer Start(params SeededMailbox[] mailboxes) =>
        LoopbackImapServer.Start(mailboxes, A.Address, A.Login.Password);

    internal static Task<MailtideApp> OpenAsync(CoreAppFixture f) =>
        MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth, new MailKitImapClientFactory(), f.Smtp);

    private static async Task<RemoteMailbox> ConnectAsync(IImapClient client, int port)
    {
        await client.ConnectAndAuthenticateAsync("127.0.0.1", port, A.Address, A.Login.Password);
        return (await client.ListMailboxesAsync()).Single();
    }

    [TestMethod]
    [DataRow(nameof(Reply.Normal))]
    [DataRow(nameof(Reply.OmitLast))]
    [DataRow(nameof(Reply.ReplayPage))]
    [DataRow(nameof(Reply.Disconnect))]
    [DataRow(nameof(Reply.Reverse))]
    [DataRow(nameof(Reply.ReportEpoch))]
    public async Task Delayed_second_page_is_replayable(string mode)
    {
        var reply = Enum.Parse<Reply>(mode);
        var first = await ReplayAsync(reply);
        var second = await ReplayAsync(reply);
        CollectionAssert.AreEqual(first, second);
    }

    private static async Task<ImapHop[]> ReplayAsync(Reply reply)
    {
        await using var server = Start(Seed(5));
        if (reply == Reply.Normal) server.ResponseDelay = TimeSpan.FromMilliseconds(2);
        var stop = server.Schedule.At(Op.Summary, 2, reply, hold: true);
        await using var client = new MailKitImapClientFactory().Create();
        var box = await ConnectAsync(client, server.Port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pages = client.ReadSummaryBatchesAsync(box, 2, timeout.Token).GetAsyncEnumerator();
        Assert.IsTrue(await pages.MoveNextAsync());
        CollectionAssert.AreEqual(new[] { "5", "4" }, pages.Current.Select(x => x.RemoteId).ToArray());
        var bodies = await client.FetchBodiesAsync(box, pages.Current, timeout.Token);
        Assert.HasCount(2, bodies);
        var next = pages.MoveNextAsync().AsTask();
        try
        {
            await stop.Arrived.WaitAsync(timeout.Token);
            Assert.IsFalse(next.IsCompleted);
            Assert.AreEqual(2, server.BodyRequests);
            Assert.AreEqual(2, server.Bodies);
            Assert.AreEqual(1, server.Summaries);
            if (reply == Reply.ReportEpoch) server.Replace(Seed(5, 52));
        }
        finally { stop.Release(); }

        if (reply is Reply.Normal or Reply.Reverse)
        {
            Assert.IsTrue(await next);
            CollectionAssert.AreEqual(new[] { "3", "2" }, pages.Current.Select(x => x.RemoteId).ToArray());
            Assert.IsTrue(await pages.MoveNextAsync());
            Assert.AreEqual("1", pages.Current.Single().RemoteId);
            Assert.IsFalse(await pages.MoveNextAsync());
        }
        else if (reply == Reply.Disconnect)
            await Assert.ThrowsExactlyAsync<MailKit.Net.Imap.ImapProtocolException>(() => next);
        else
            await Assert.ThrowsAsync<ImapProtocolException>(() => next);

        var trace = server.Schedule.Trace;
        Assert.HasCount(server.Commands, trace);
        Assert.AreEqual(reply == Reply.Normal, server.MeasuredDelay > TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => server.Schedule.At(Op.Summary, 1));
        Assert.AreEqual(1, trace.Single(x => x.Operation == Op.Search).Number);
        var page = trace.Single(x => x.Operation == Op.Summary && x.Number == 2);
        Assert.AreEqual(reply, page.Reply);
        Assert.AreEqual(2, server.BodyRequests);
        Assert.AreEqual(2, server.Bodies);
        Assert.IsTrue(server.SentBytes > server.ReceivedBytes && server.ReceivedBytes > 0);
        Assert.AreEqual(reply == Reply.ReportEpoch ? 52u : 51u, server.Snapshot("INBOX").UidValidity);
        SyntheticEvidence.Write("imap-pages", new
        {
            Mode = reply.ToString(), Delay = server.MeasuredDelay.TotalMilliseconds, server.Commands, server.BodyCommands, server.BodyRequests, server.Bodies, server.Summaries,
            server.ReceivedBytes, server.SentBytes,
            Steps = trace.Select(h => $"{h.Session}/{h.Operation}/{h.Number}/{h.Reply}").ToArray(),
        });
        return trace;
    }

    [TestMethod]
    public async Task Cancellation_releases_the_reader_and_disposal_drains_paused_sessions()
    {
        var server = Start(Seed(2));
        var hold = server.Schedule.At(Op.Body, 1, hold: true);
        await using var client = new MailKitImapClientFactory().Create();
        using var cancel = new CancellationTokenSource();
        try
        {
            var box = await ConnectAsync(client, server.Port);
            await using var pages = client.ReadSummaryBatchesAsync(box, 2, cancel.Token).GetAsyncEnumerator();
            Assert.IsTrue(await pages.MoveNextAsync());
            var read = client.FetchBodiesAsync(box, pages.Current, cancel.Token);
            await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(read.IsCompleted);
            Assert.AreEqual(1, server.BodyCommands);
            Assert.AreEqual(2, server.BodyRequests);
            Assert.AreEqual(0, server.Bodies);
            Assert.AreEqual(1, server.ActiveSessions);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
        Assert.AreEqual(0, server.ActiveSessions);
    }
}
