using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.UpgradeMatrixTests;

namespace Mailtide.Core.Tests;

[TestClass, DoNotParallelize]
public sealed class LargeRecoveryTests
{
    private static readonly SyntheticMailbox A = new(1229, "large");
    private static readonly SyntheticMailbox B = new(4098, "reader");
    private const int Page = 192;
    private const int Drop = Page + 17;
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(40);

    // Small public-path regression by default. Use a fresh process per large run.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Interrupted_pages_resume_without_replacing_committed_messages(bool wire)
    {
        int size = Environment.GetEnvironmentVariable("MAILTIDE_DAILY_RECOVERY_SIZE") switch
        {
            null => 577, "10000" => 10_000, "50000" => 50_000,
            _ => throw new InvalidOperationException("Invalid recovery sample."),
        };
        using var store = new CoreAppFixture();
        var calls = new ConcurrentQueue<uint[]>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int invocation = 0;
        var seed = Box(A, size);
        var peer = Box(B, 1);
        await using var server = wire ? LoopbackImapServer.Start([seed], A.Address, A.Login.Password) : null;
        await using var other = wire ? LoopbackImapServer.Start([peer], B.Address, B.Login.Password) : null;
        var pause = server?.Schedule.At(ImapOperation.Body, 4, hold: true);
        if (server is not null)
        {
            server.ObserveBodyRequest = ids => calls.Enqueue(ids.ToArray());
            server.DropDuringBodyNumber = Drop;
        }
        else
        {
            var fake = Supply(store, A, seed);
            Supply(store, B, peer);
            int skip = 0;
            fake.BeforeFetchReturns = async ct =>
            {
                calls.Enqueue(fake.RequestedRemoteIds.Skip(skip).Select(uint.Parse).ToArray());
                skip = fake.RequestedRemoteIds.Count;
                switch (++invocation)
                {
                    case 2: throw new IOException("Response lost.");
                    case 4:
                        waiting.SetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                        break;
                }
            };
        }

        Task<MailtideApp> Open() => MailtideApp.OpenAsync(store.AppDataDirectory, store.SecureStorage, store.OAuth,
            wire ? new MailKitImapClientFactory() : store.Imap, store.Smtp);
        Guid a, b, reader;
        int arrivals = 0;
        var stamps = new Dictionary<int, Guid>();
        var history = new List<object>();
        var watch = new Stopwatch();
        await using (var app = await Open())
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server?.Port ?? 993 })).Id;
            b = (await app.AddManualAccountAsync(B.Login with { ImapPort = other?.Port ?? 993 })).Id;
            await app.SyncNowAsync(b);
            reader = (await app.ListUnifiedInboxAsync()).Single().Id;
            app.InboxMessageArrived += (_, _) => arrivals++;
            watch.Restart();
            await app.SyncNowAsync(a);
            watch.Stop();
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
            Record("disconnect", Page, 0, 2 * Page, size);
            if (server is not null) Assert.AreEqual(Drop, server.Bodies);
        }

        await using (var second = await Open())
        {
            second.InboxMessageArrived += (_, _) => arrivals++;
            using var cancel = new CancellationTokenSource();
            watch.Restart();
            var pending = second.SyncNowAsync(a, cancel.Token);
            try
            {
                await (pause?.Arrived ?? waiting.Task).WaitAsync(Hang);
                await CheckReaderAsync(second).WaitAsync(Hang);
                await using (var parallel = await Open())
                {
                    await CheckReaderAsync(parallel).WaitAsync(Hang);
                    await CheckHitsAsync(parallel, a, size, 2 * Page).WaitAsync(Hang);
                }
                Assert.IsFalse(pending.IsCompleted);
                cancel.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(Hang));
                watch.Stop();
                Assert.AreEqual(AccountSyncState.Idle, second.GetAccountStatus(a).State);
            }
            finally
            {
                cancel.Cancel();
                pause?.Release();
            }
            Record("cancel", 2 * Page, Page, 2 * Page, size - Page);
        }

        StoreAudit.Read(store.AppDataDirectory).RequireClean();
        await using (var finish = await Open())
        {
            finish.InboxMessageArrived += (_, _) => arrivals++;
            watch.Restart();
            await finish.SyncNowAsync(a);
            watch.Stop();
            Assert.AreEqual(AccountSyncState.Idle, finish.GetAccountStatus(a).State);
            Record("resume", size, 2 * Page, size - 2 * Page, size - 2 * Page);
        }
        await using (var stable = await Open())
        {
            stable.InboxMessageArrived += (_, _) => arrivals++;
            watch.Restart();
            await stable.SyncNowAsync(a);
            watch.Stop();
            Assert.AreEqual(AccountSyncState.Idle, stable.GetAccountStatus(a).State);
            Record("stable", size, size, 0, 0);
            await CheckHitsAsync(stable, a, size, size);
            await CheckReaderAsync(stable);
            Assert.HasCount(size + 1, await stable.ListUnifiedInboxAsync());
            Assert.AreEqual(1, other?.BodyRequests ?? store.Imap.Servers[B.Address].RequestedRemoteIds.Count);
        }
        Assert.AreEqual(0, arrivals);
        StoreAudit.Read(store.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("large-recovery", new
        {
            wire, size, arrivals, history, Requests = server?.BodyRequests ?? store.Imap.Servers[A.Address].RequestedRemoteIds.Count,
            ResponsesStarted = server?.Bodies, Commands = server?.Commands, Up = server?.ReceivedBytes, Down = server?.SentBytes,
        });

        async Task CheckReaderAsync(MailtideApp app)
        {
            var found = (await app.SearchUnifiedInboxAsync("peeronly")).Single();
            Assert.AreEqual(reader, found.Id);
            Assert.AreEqual(b, found.AccountId);
            Assert.AreEqual(Text(B, 1), await app.GetMessageBodyAsync(b, reader));
            var file = (await app.ListAttachmentsAsync(b, reader)).Single();
            var data = await app.OpenAttachmentAsync(b, file.Id);
            Assert.IsNotNull(data);
            CollectionAssert.AreEqual(B.Payload(1), data.Content);
        }

        void Record(string phase, int stored, int reused, int requested, int highest)
        {
            var batches = calls.ToArray();
            calls.Clear();
            Assert.IsTrue(batches.All(p => p.Length is > 0 and <= Page));
            var ids = batches.SelectMany(p => p).Order().ToArray();
            CollectionAssert.AreEqual(Enumerable.Range(highest + 1 - requested, requested).Select(i => (uint)i).ToArray(), ids);
            var digest = CheckRows(store.AppDataDirectory, a, size, stored, stamps);
            history.Add(new
            {
                phase, stored, reused, requested, highest, digest,
                count = batches.Length, elapsedMs = watch.Elapsed.TotalMilliseconds,
                attempts = server?.BodyRequests ?? store.Imap.Servers[A.Address].RequestedRemoteIds.Count,
                returned = server?.Bodies, positions = stamps.Count,
            });
        }
    }

    private static string Text(SyntheticMailbox owner, int i) =>
        $"{(owner == A ? "largeonly" : "peeronly")} key{i:D6} " + new string('x', 96);

    private static SeededMailbox Box(SyntheticMailbox owner, int size) =>
        new("INBOX", ["Inbox"], Enumerable.Range(1, size).Select(i =>
            new SeededImapMessage((uint)i, $"subject {i}", SyntheticMailbox.Sender, DateTimeOffset.UnixEpoch.AddMinutes(i),
                i % 2 == 0, Text(owner, i),
                i == 1 || i % 257 == 0 ? [new("same.bin", "application/octet-stream", owner.Payload(i))] : null)
            {
                InternetMessageId = $"<same-{i}@example.invalid>", IsFlagged = i % 3 == 0,
            }).ToArray()) { UidValidity = 97 };

    private static FakeImapClientFactory Supply(CoreAppFixture f, SyntheticMailbox owner, SeededMailbox box)
    {
        var fake = new FakeImapClientFactory();
        f.Imap.Servers[owner.Address] = fake;
        fake.SeedMailboxes(owner.Mailbox);
        fake.SeedMessages(box.Path, box.Messages.Select(m =>
            new RemoteMessage(m.Uid.ToString(CultureInfo.InvariantCulture), m.Subject, m.From, m.InternalDate,
                m.IsRead, m.BodyText)
            {
                IsFlagged = m.IsFlagged, SizeBytes = 512,
                InternetMessageId = m.InternetMessageId?.Trim('<', '>'),
                Attachments = m.Attachments is null ? [] : [new("same.bin", "application/octet-stream", owner.Payload((int)m.Uid))],
            }).ToArray());
        return fake;
    }

    private static async Task CheckHitsAsync(MailtideApp app, Guid a, int size, int stored)
    {
        var found = await app.SearchUnifiedInboxAsync("largeonly");
        Assert.HasCount(stored, found);
        Assert.IsTrue(found.All(m => m.AccountId == a));
        foreach (int uid in new[] { size, size + 1 - stored, size + 1 - stored / 2 })
        {
            var match = (await app.SearchUnifiedInboxAsync($"key{uid:D6}"))
                .Single(m => m.AccountId == a);
            Assert.AreEqual(uid.ToString(CultureInfo.InvariantCulture), match.RemoteId);
            Assert.AreEqual(Text(A, uid), await app.GetMessageBodyAsync(a, match.Id));
        }
    }

    private static string CheckRows(string root, Guid account, int size, int stored, Dictionary<int, Guid> stamps)
    {
        using var db = Inspect(root);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT m.Id, m.RemoteId, m.Subject, m.BodyText, m.IsRead, m.IsFlagged, m.InternetMessageId,
                   b.UidValidity, t.BlobRelativePath, b.InitialSyncPending
            FROM Messages m JOIN Mailboxes b ON m.MailboxId=b.Id AND m.AccountId=b.AccountId
            LEFT JOIN Attachments t ON m.Id=t.MessageId AND m.AccountId=t.AccountId
            WHERE m.AccountId=$a AND b.Path='INBOX' ORDER BY CAST(m.RemoteId AS INTEGER)
            """;
        command.Parameters.AddWithValue("$a", account);
        using var rows = command.ExecuteReader();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int uid = size - stored;
        while (rows.Read())
        {
            uid++;
            if (!stamps.TryAdd(uid, rows.GetGuid(0))) Assert.AreEqual(stamps[uid], rows.GetGuid(0));
            Assert.AreEqual(uid.ToString(CultureInfo.InvariantCulture), rows.GetString(1));
            Assert.AreEqual($"subject {uid}", rows.GetString(2));
            Assert.AreEqual(Text(A, uid), rows.GetString(3));
            Assert.AreEqual(uid % 2 == 0, rows.GetBoolean(4));
            Assert.AreEqual(uid % 3 == 0, rows.GetBoolean(5));
            Assert.AreEqual($"same-{uid}@example.invalid", rows.GetString(6));
            Assert.AreEqual(97L, rows.GetInt64(7));
            Assert.AreEqual(stored < size, rows.GetBoolean(9));
            for (var col = 1; col <= 7; ++col)
                digest.AppendData(Encoding.UTF8.GetBytes(rows.GetString(col) + "\n"));
            Assert.AreEqual(uid != 1 && uid % 257 != 0, rows.IsDBNull(8));
            if (rows.IsDBNull(8)) continue;
            var bytes = File.ReadAllBytes(Path.Combine(root, rows.GetString(8)));
            CollectionAssert.AreEqual(A.Payload(uid), bytes);
            digest.AppendData(bytes);
        }
        Assert.AreEqual(size, uid);
        rows.Close();
        Assert.AreEqual(stored + 1L, Query(db, "SELECT COUNT(*) FROM Messages"));
        foreach (string name in new[] { "MessageSearchKeys", "MessageFts", "MessageSubstringFts" })
            Assert.AreEqual(stored + 1L, Query(db, $"SELECT COUNT(*) FROM {name}"));
        return Convert.ToHexString(digest.GetHashAndReset());
    }
}
