using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

// Opt in with MAILTIDE_SYNC_REPORT. Run one process per size for comparable working sets.
// A generated server retains no messages. Counts are calls to the IMAP port, not wire commands.
[TestClass, DoNotParallelize]
public sealed class SyncScaleBenchmark
{
    [TestMethod]
    public async Task Large_mailboxes()
    {
        var report = Environment.GetEnvironmentVariable("MAILTIDE_SYNC_REPORT");
        if (string.IsNullOrWhiteSpace(report)) return;
        int size = int.Parse(Environment.GetEnvironmentVariable("MAILTIDE_SYNC_SIZE") ?? "10000");
        File.WriteAllText(report, "size,phase,ms,first_visible_ms,allocated_bytes,max_working_set,calls,bodies,rows,cancel_ms\n");
        using var fixture = new CoreAppFixture();
        var source = new GeneratedServer(size / 4);
        var ids = new List<Guid>();
        Task<MailtideApp> Open() => MailtideApp.OpenAsync(fixture.AppDataDirectory,
            fixture.SecureStorage, fixture.OAuth, source, fixture.Smtp);
        await using (var setup = await Open())
        {
            for (int i = 0; i < 2; i++)
            {
                var account = await setup.AddManualAccountAsync(new($"A{i}", $"a{i}@example.org",
                    "imap.example.org", 993, "smtp.example.org", 587, Guid.NewGuid().ToString()));
                ids.Add(account.Id);
            }
        }

        async Task Measure(string phase, bool first = false)
        {
            await using var app = await Open();
            using var db = StoreTestDatabase.Open(Path.Combine(fixture.AppDataDirectory, "mailtide.db"));
            using var query = db.CreateCommand();
            query.CommandText = "SELECT BodyText FROM Messages LIMIT 1";
            using var process = Process.GetCurrentProcess();
            using var cancel = new CancellationTokenSource();
            source.Calls = source.Bodies = 0;
            source.OnCancel = phase == "cancel" ? cancel : null;
            long visible = -1, peak = 0;
            var initial = GC.GetTotalAllocatedBytes(true);
            var watch = Stopwatch.StartNew();
            var work = Task.Run(() => Task.WhenAll(ids.Select(id => app.SyncNowAsync(id, cancel.Token))));
            do
            {
                process.Refresh();
                peak = Math.Max(peak, process.WorkingSet64);
                if (first && visible < 0 && query.ExecuteScalar() is string) visible = watch.ElapsedMilliseconds;
                if (!work.IsCompleted) await Task.WhenAny(work, Task.Delay(40));
            } while (!work.IsCompleted);
            long cancellation = -1;
            try { await work; }
            catch (OperationCanceledException) when (source.OnCancel is not null)
            {
                cancellation = (long)Stopwatch.GetElapsedTime(source.CancelAt).TotalMilliseconds;
            }
            watch.Stop();
            long bytes = GC.GetTotalAllocatedBytes(true) - initial;
            if (first && visible < 0 && query.ExecuteScalar() is string) visible = watch.ElapsedMilliseconds;
            query.CommandText = "SELECT count(*) FROM Messages";
            var rows = (long)query.ExecuteScalar()!;
            File.AppendAllText(report, $"{size},{phase},{watch.ElapsedMilliseconds},{visible},{bytes},{peak},{source.Calls},{source.Bodies},{rows},{cancellation}\n");
            if (phase == "interrupt")
                Assert.IsTrue(ids.All(id => app.GetAccountStatus(id).State == AccountSyncState.Error));
            else if (phase == "cancel")
                Assert.IsTrue(cancellation >= 0);
            else
            {
                Assert.IsTrue(ids.All(id => app.GetAccountStatus(id).State == AccountSyncState.Idle));
                Assert.AreEqual(4L * (source.Count - (source.Changed ? 1 : 0)), rows);
                if (phase is "unchanged" or "changes") Assert.AreEqual(0, source.Bodies);
            }
        }

        await Measure("first", true);
        await Measure("unchanged");
        source.Count += 5;
        await Measure("append");
        source.Changed = true;
        await Measure("changes");
        source.Count += 1024;
        source.FailAfter = 512;
        await Measure("interrupt");
        source.FailAfter = int.MaxValue;
        await Measure("reopen");
        source.Epoch++;
        await Measure("cancel");
        await Measure("epoch");
        VerifyFinalStore(fixture.AppDataDirectory, report, source);
    }

    // Outside the measured intervals. The digest deliberately omits generated
    // primary keys and physical paths, which differ across clean/recovered runs.
    private static void VerifyFinalStore(string directory, string report, GeneratedServer source)
    {
        using var db = StoreTestDatabase.Open(Path.Combine(directory, "mailtide.db"));
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT a.DisplayName,b.Path,b.UidValidity,m.RemoteId,m.BodyText,coalesce(m.BodyHtml,''),
                   m.IsRead,m.IsFlagged,t.BlobRelativePath
            FROM Messages m JOIN Accounts a ON m.AccountId=a.Id JOIN Mailboxes b ON b.Id=m.MailboxId
            LEFT JOIN Attachments t ON t.MessageId=m.Id
            ORDER BY a.DisplayName,b.Path,CAST(m.RemoteId AS INTEGER)
            """;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var rows = query.ExecuteReader();
        int total = 0;
        while (rows.Read())
        {
            string path = rows.GetString(1);
            var epoch = path == "INBOX" ? source.Epoch : 42u;
            int i = int.Parse(rows.GetString(3));
            Assert.AreEqual(2 + total % (source.Count - 1), i);
            Assert.AreEqual((long)epoch, rows.GetInt64(2));
            Assert.AreEqual($"body {path} {i} {epoch} " + new string('x', 384), rows.GetString(4));
            Assert.AreEqual(i % 4 == 0 ? $"<p>html {i}</p>" : "", rows.GetString(5));
            Assert.AreEqual(i % 2 == 0 ^ (i == 5), rows.GetBoolean(6));
            Assert.AreEqual(i == 7, rows.GetBoolean(7));
            Assert.AreEqual(i % 64 != 0, rows.IsDBNull(8));
            for (var field = 0; field < 8; ++field)
                digest.AppendData(Encoding.UTF8.GetBytes(rows.GetString(field) + "\n"));
            if (!rows.IsDBNull(8))
            {
                var part = File.ReadAllBytes(Path.Combine(directory, rows.GetString(8)));
                CollectionAssert.AreEqual(BitConverter.GetBytes(i), part);
                digest.AppendData(part);
            }
            total++;
        }
        Assert.AreEqual(4 * (source.Count - 1), total);
        rows.Close();
        foreach (var table in new[] { "MessageFts", "MessageSearchKeys", "MessageSubstringFts" })
        {
            query.CommandText = $"SELECT count(*) FROM {table}";
            Assert.AreEqual((long)total, query.ExecuteScalar());
        }
        File.WriteAllText(report + ".sha256", Convert.ToHexString(digest.GetHashAndReset()));
    }

    internal sealed class GeneratedServer(int count) : IImapClientFactory, IImapClient
    {
        public int Count = count, Calls, Bodies, FailAfter = int.MaxValue;
        public bool Changed;
        public uint Epoch = 23;
        public CancellationTokenSource? OnCancel;
        public long CancelAt;
        public IImapClient Create() => this;
        public ValueTask DisposeAsync() => default;
        public Task ConnectAndAuthenticateAsync(string h, int p, string u, string s, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<RemoteMailbox>> ListMailboxesAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IReadOnlyList<RemoteMailbox>>([
                new("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = Epoch },
                new("Archive", "Archive", MailboxRole.Archive) { UidValidity = 42 }]);
        }

        private RemoteMessageSummary Summary(int i) => new(i.ToString(), i % 2 == 0 ^ (Changed && i == 5),
            $"Subject {i}", "sender@example.org", DateTimeOffset.UnixEpoch.AddMinutes(i / 3), Changed && i == 7)
            { SizeBytes = 1024 };

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(string path, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            int start = Changed ? 2 : 1;
            return Task.FromResult<IReadOnlyList<RemoteMessageSummary>>(
                Enumerable.Range(start, Count + 1 - start).Select(Summary).ToArray());
        }

        public Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(string path, IReadOnlyList<string> ids, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var list = new List<RemoteMessage>(ids.Count);
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                int i = int.Parse(id);
                var n = Interlocked.Increment(ref Bodies);
                if (n > FailAfter) throw new IOException("simulated disconnect");
                if (OnCancel is not null && n == 513)
                {
                    CancelAt = Stopwatch.GetTimestamp();
                    OnCancel.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                var s = Summary(i);
                list.Add(new(id, s.Subject, s.FromAddress, s.ReceivedAt, s.IsRead,
                    $"body {path} {id} {(path == "INBOX" ? Epoch : 42)} " + new string('x', 384))
                {
                    InternetMessageId = $"<{id}@example.org>",
                    References = i % 40 == 1 ? [] : [$"<{i - (i - 1) % 40}@example.org>"],
                    BodyHtml = i % 4 == 0 ? $"<p>html {i}</p>" : null,
                    Attachments = i % 64 == 0 ? [new("a.bin", "application/octet-stream", BitConverter.GetBytes(i))] : [],
                    IsFlagged = s.IsFlagged,
                    SizeBytes = s.SizeBytes,
                });
            }
            return Task.FromResult<IReadOnlyList<RemoteMessage>>(list);
        }

        public Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task SetSeenAsync(string p, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task SetUnseenAsync(string p, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task SetFlaggedAsync(string p, string id, bool value, CancellationToken ct) => throw new NotSupportedException();
        public Task WaitForMailboxChangeAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> MoveAsync(string p, string dest, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CopyAsync(string p, string dest, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreateMailboxAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> RenameMailboxAsync(string p, string dest, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteMailboxAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task ExpungeAllAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task ExpungeAsync(string p, string id, CancellationToken ct) => throw new NotSupportedException();
    }
}
