using System.Collections;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;

namespace Mailtide.Core.Tests;

// This is a wire-volume test. The server shares the process, so its CPU, memory
// and wall time are deliberately excluded from client performance comparisons.
[TestClass, DoNotParallelize]
public sealed class LoopbackImapBenchmark
{
    [TestMethod]
    public async Task Measure_real_IMAP_octets_and_body_requests()
    {
        string? report = Environment.GetEnvironmentVariable("MAILTIDE_IMAP_REPORT");
        int size = string.IsNullOrEmpty(report)
            ? 32 : int.Parse(Environment.GetEnvironmentVariable("MAILTIDE_IMAP_SIZE") ?? "10000");
        Assert.IsTrue(size >= 32 && size % 4 == 0);
        if (!string.IsNullOrEmpty(report))
            File.WriteAllText(report, "size,phase,commands,summary_fetches,body_requests,to_server_bytes,to_client_bytes,rows\n");

        using var fixture = new CoreAppFixture();
        int last = size / 4;
        int first = 1;
        uint epoch = 81;

        SeededMailbox Box(string path, uint validity) => new(path, [path],
            new Messages(path, first, last, validity)) { UidValidity = validity };

        SeededMailbox[] Boxes() => [Box("INBOX", epoch), Box("Archive", 71)];
        string password = Guid.NewGuid().ToString("N");
        await using var a = LoopbackImapServer.Start(Boxes(), "a@example.invalid", password);
        await using var b = LoopbackImapServer.Start(Boxes(), "b@example.invalid", password);
        LoopbackImapServer[] servers = [a, b];
        var accounts = new List<Guid>();
        Task<MailtideApp> Open() => MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage,
            fixture.OAuth, new MailKitImapClientFactory(), fixture.Smtp);
        await using (var setup = await Open())
        {
            foreach (var server in servers)
            {
                string address = (server == a ? "a" : "b") + "@example.invalid";
                var account = await setup.AddManualAccountAsync(
                    new("Probe", address, "127.0.0.1", server.Port, "127.0.0.1", 465, password));
                accounts.Add(account.Id);
            }
        }

        async Task Measure(string phase, int? expectedBodies = null)
        {
            foreach (var server in servers)
                foreach (var box in Boxes())
                    server.Replace(box);
            var before = Traffic();
            int rows;
            await using (var app = await Open())
            {
                await Task.WhenAll(accounts.Select(id => app.SyncNowAsync(id)));
                foreach (var id in accounts)
                    Assert.AreEqual(phase == "interrupt" ? AccountSyncState.Error : AccountSyncState.Idle,
                        app.GetAccountStatus(id).State, phase);
                rows = 0;
                foreach (var id in accounts)
                    foreach (var box in await app.ListMailboxesAsync(id))
                        rows += (await app.ListMessagesAsync(id, box.Id)).Count;
            }

            var after = Traffic();
            int commands = after.Commands - before.Commands;
            int summaries = after.Summaries - before.Summaries;
            int bodies = after.Bodies - before.Bodies;
            long received = after.Received - before.Received;
            long sent = after.Sent - before.Sent;
            if (!string.IsNullOrEmpty(report))
                File.AppendAllText(report, $"{size},{phase},{commands},{summaries},{bodies},{received},{sent},{rows}\n");
            Assert.IsTrue(commands > 0 && summaries > 0 && received > 0 && sent > 0);
            if (expectedBodies.HasValue)
                Assert.AreEqual(expectedBodies.Value, bodies, phase);
            if (phase != "interrupt")
                Assert.AreEqual(4 * (last - first + 1), rows);
        }

        (int Commands, int Summaries, int Bodies, long Received, long Sent) Traffic() =>
            (servers.Sum(s => s.Commands), servers.Sum(s => s.Summaries), servers.Sum(s => s.Bodies),
                servers.Sum(s => s.ReceivedBytes), servers.Sum(s => s.SentBytes));

        await Measure("first", size);
        await Measure("unchanged", 0);
        last += 5;
        await Measure("append", 20);
        first++;
        await Measure("flags_and_delete", 0);
        if (!string.IsNullOrEmpty(report))
        {
            last += 512;
            foreach (var server in servers)
                server.DropDuringBodyNumber = server.Bodies + 257;
            await Measure("interrupt", 514);
            await Measure("reopen");
        }
        epoch++;
        await Measure("epoch", 2 * (last - first + 1));
    }

    private sealed class Messages(string path, int first, int last, uint epoch) : IReadOnlyList<SeededImapMessage>
    {
        public int Count => last - first + 1;

        public SeededImapMessage this[int index]
        {
            get
            {
                int uid = first + index;
                bool html = uid % 4 == 0 && uid % 32 != 0;
                string body = $"body {path} {uid} epoch {epoch} " + new string('x', 384);
                return new((uint)uid, $"Subject {uid}", "sender@example.invalid",
                    DateTimeOffset.UnixEpoch.AddMinutes(uid / 3), uid % 2 == 0 ^ (first == 2 && uid == 5),
                    html ? "" : body, uid % 32 == 0
                        ? [new("probe.bin", "application/octet-stream", BitConverter.GetBytes(uid))] : null)
                {
                    IsFlagged = first == 2 && uid == 7,
                    HtmlBody = html ? $"<p>{body}</p>" : null,
                    InternetMessageId = $"<{uid}@example.invalid>",
                    ReferencesHeader = uid % 40 == 1 ? null : $"<{uid - (uid - 1) % 40}@example.invalid>",
                };
            }
        }

        public IEnumerator<SeededImapMessage> GetEnumerator() =>
            Enumerable.Range(0, Count).Select(index => this[index]).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
