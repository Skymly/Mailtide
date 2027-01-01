using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

// Explicit Release probe. The loopback server shares this process. CPU,
// allocation and working-set numbers include both endpoints and the observer.
[TestClass, DoNotParallelize]
public sealed class ImapTransferMeasurements
{
    private const string Login = "pages@example.invalid";
    private const string Password = "synthetic";
    private const int Initial = 193;
    private const int Total = 210;
    private const int Page = 192;

    [TestMethod]
    public async Task Measure_incremental_transfer_and_recovery()
    {
        if (Environment.GetEnvironmentVariable("MAILTIDE_DAILY_IMAP_TRANSFER") != "1") return;
        await TrialAsync(0, warmup: true);
        foreach (int delay in new[] { 0, 5 })
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await TrialAsync(delay, warmup: false);
        }
    }

    private static SeededMailbox Mailbox(int count, uint epoch) =>
        new("INBOX", ["Inbox"], Enumerable.Range(1, count)
            .Select(uid => new SeededImapMessage((uint)uid, $"subject{epoch} uid{uid}", "sender@example.invalid",
                DateTimeOffset.UnixEpoch.AddMinutes(uid), uid % 2 == 0, $"epoch{epoch} item{uid} end",
                uid % 31 == 0 ? [new("wire.bin", "application/octet-stream", Bytes(epoch, uid))] : null)
            {
                InternetMessageId = $"<same-{uid}@example.invalid>",
                IsFlagged = uid % 3 == 0, To = Login,
            }).ToArray()) { UidValidity = epoch };

    private static byte[] Bytes(uint epoch, int uid) =>
        SHA256.HashData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"seed1229/{epoch}/{uid}")));

    private static async Task TrialAsync(int delay, bool warmup)
    {
        using var f = new CoreAppFixture();
        await using var server = LoopbackImapServer.Start([Mailbox(Initial, 81)], Login, Password);
        server.ResponseDelay = TimeSpan.FromMilliseconds(delay);
        Task<MailtideApp> Open() => MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
            new MailKitImapClientFactory(), f.Smtp);
        Guid account;
        int arrivals = 0;
        using var process = Process.GetCurrentProcess();
        await using (var app = await Open())
        {
            account = (await app.AddManualAccountAsync(new("Probe", Login, "127.0.0.1", server.Port,
                "127.0.0.1", 465, Password))).Id;
            app.InboxMessageArrived += (_, _) => arrivals++;
            await Measure(app, "first", Initial, 81, Initial);
            await Measure(app, "unchanged", Initial, 81, 0);
            await Measure(app, "increment", Total, 81, Total - Initial);
            await Measure(app, "epoch", Total, 82, Total);
            server.DropDuringBodyNumber = server.Bodies + Page + 3;
            await Measure(app, "interrupted", Total, 83, Page + 3);
        }

        var open = Stopwatch.StartNew();
        await using var recovered = await Open();
        open.Stop();
        recovered.InboxMessageArrived += (_, _) => arrivals++;
        await Measure(recovered, "reopen", Total, 83, Total - Page, open.Elapsed.TotalMilliseconds);
        await Measure(recovered, "stable", Total, 83, 0);

        async Task Measure(MailtideApp app, string phase, int count, uint epoch, int bodies, double openMs = 0)
        {
            var box = Mailbox(count, epoch);
            server.Replace(box);
            var traffic = (server.Commands, server.Bodies, server.BodyRequests, server.BodyCommands,
                server.ReceivedBytes, server.SentBytes, server.MeasuredDelay, server.Summaries);
            int signals = arrivals;
            int firstCount = 0;
            double? firstMs = null;
            long startWorking = Environment.WorkingSet;
            long high = startWorking;
            using var audit = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(f.AppDataDirectory, "mailtide.db"), Pooling = false, Mode = SqliteOpenMode.ReadOnly,
            }.ToString());
            audit.Open();
            var clock = new Stopwatch();
            void Progress(object? _, MailboxProgress p)
            {
                high = Math.Max(high, Environment.WorkingSet);
                if (p.Complete || firstMs.HasValue) return;
                using var command = audit.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM Messages WHERE AccountId=$a AND BodyText LIKE $e";
                command.Parameters.AddWithValue("$a", account);
                command.Parameters.AddWithValue("$e", $"epoch{epoch} %");
                firstCount = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                firstMs = clock.Elapsed.TotalMilliseconds;
            }
            app.SyncProgress += Progress;
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            clock.Start();
            await app.SyncNowAsync(account);
            clock.Stop();
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            process.Refresh();
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            high = Math.Max(high, Environment.WorkingSet);
            long peak = process.PeakWorkingSet64;
            app.SyncProgress -= Progress;
            bool interrupted = phase == "interrupted";
            Assert.AreEqual(interrupted ? AccountSyncState.Error : AccountSyncState.Idle, app.GetAccountStatus(account).State, phase);
            Assert.AreEqual(bodies, server.Bodies - traffic.Bodies, phase);
            Assert.AreEqual(phase == "increment" ? 8 : 0, arrivals - signals, phase);
            Assert.AreEqual(phase switch
            {
                "first" or "epoch" or "interrupted" => Page, "increment" or "reopen" => Total, _ => 0,
            }, firstCount, phase);
            var rows = await app.ListUnifiedInboxAsync();
            var live = rows.Where(m => !m.RemoteId.StartsWith("moved:", StringComparison.Ordinal))
                .OrderBy(m => int.Parse(m.RemoteId, CultureInfo.InvariantCulture)).ToArray();
            Assert.HasCount(interrupted ? count + Page : count, rows);
            Assert.HasCount(interrupted ? Page : count, live);
            Assert.HasCount(live.Length, await app.SearchUnifiedInboxAsync($"epoch{epoch}"));
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int next = count - live.Length + 1;
            foreach (var row in live)
            {
                var expected = box.Messages[next - 1];
                Assert.AreEqual(next.ToString(CultureInfo.InvariantCulture), row.RemoteId);
                Assert.AreEqual(expected.Subject, row.Subject);
                Assert.AreEqual(expected.IsRead, row.IsRead);
                Assert.AreEqual(expected.IsFlagged, row.IsFlagged);
                Assert.AreEqual($"same-{next}@example.invalid", row.InternetMessageId);
                var text = await app.GetMessageBodyAsync(account, row.Id);
                Assert.AreEqual(expected.BodyText, text);
                digest.AppendData(Encoding.UTF8.GetBytes($"{next}|{row.Subject}|{text}|{row.IsRead}|{row.IsFlagged}\n"));
                if (next % 31 == 0)
                {
                    var part = (await app.ListAttachmentsAsync(account, row.Id)).Single();
                    var content = await app.OpenAttachmentAsync(account, part.Id);
                    Assert.IsNotNull(content);
                    CollectionAssert.AreEqual(Bytes(epoch, next), content.Content);
                    digest.AppendData(content.Content);
                }
                next++;
            }
            if (!warmup)
                SyntheticEvidence.Write("transfer", new
                {
                    delay, phase, epoch, count, openMs, ElapsedMs = clock.Elapsed.TotalMilliseconds, cpuMs,
                    firstMs, firstCount, startWorking, high, peak, allocated, New = arrivals - signals,
                    Commands = server.Commands - traffic.Commands, Bodies = server.Bodies - traffic.Bodies,
                    BodyRequests = server.BodyRequests - traffic.BodyRequests,
                    BodyCommands = server.BodyCommands - traffic.BodyCommands,
                    Summaries = server.Summaries - traffic.Summaries, Up = server.ReceivedBytes - traffic.ReceivedBytes,
                    Down = server.SentBytes - traffic.SentBytes, WaitMs = (server.MeasuredDelay - traffic.MeasuredDelay).TotalMilliseconds,
                    Visible = rows.Count, Live = live.Length, Digest = Convert.ToHexString(digest.GetHashAndReset()),
                });
        }
    }
}
