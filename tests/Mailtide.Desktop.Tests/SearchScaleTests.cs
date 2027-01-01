using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class SearchScaleTests
{
    private const string Query = "is:unread";

    // Set MAILTIDE_SEARCH_REPORT to an absolute CSV filename for the full two-round benchmark.
    // PeakWorkingSet64 is process lifetime high water, not incremental operation allocation.
    [TestMethod]
    public async Task SearchScale()
    {
        var path = Environment.GetEnvironmentVariable("MAILTIDE_SEARCH_REPORT");
        var measure = !string.IsNullOrWhiteSpace(path);
        using var report = measure ? new StreamWriter(path!) { AutoFlush = true } : null;
        report?.WriteLine("messages,accounts,length,round,sample,layer,hits,ms,allocatedBytes,peakWorkingSetBytes");
        for (var round = 1; round <= (measure ? 2 : 1); ++round)
        {
            foreach (var size in measure ? new[] { 1000, 5000, 10000 } : [1000])
            {
                await RunAsync(size, 1, 1, round, report);
            }

            await ShellHost.RunAsync(() => RunAsync(measure ? 10000 : 200, 2, 50, round, report));
        }
    }

    private static async Task RunAsync(int count, int accounts, int length, int round, StreamWriter? report)
    {
        using var f = new DesktopAppFixture();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 77 });
        await using var app = await f.OpenAppAsync();
        for (var a = 0; a < accounts; ++a)
        {
            f.Imap.SeedMessages("INBOX", Enumerable.Range(1, count / accounts).Select(i =>
            {
                var root = (i - 1) / length * length + 1;
                return new RemoteMessage(i.ToString(), $"Update {root}", "stub@example.org",
                    DateTimeOffset.UnixEpoch.AddMinutes(i * accounts + a), i % 2 == 0, $"Inbox preview {i}")
                {
                    InternetMessageId = $"<{a}-{i}@example.org>",
                    References = root == i ? [] : [$"<{a}-{root}@example.org>"],
                };
            }).ToArray());
            var account = await app.AddManualAccountAsync(
                new($"A{a}", $"me{a}@example.org", "imap.example.org", 993, "smtp.example.org", 587, "stub"));
            await app.SyncNowAsync(account.Id);
        }

        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.ShowUnifiedInboxAsync();
        Assert.HasCount(count / length, shell.Threads);
        var hitThreads = length == 1 ? count / 2 : count / length;
        for (var sample = 0; sample <= (report is null ? 1 : 3); sample++)
        {
            await MeasureAsync("Core", sample, async () =>
                (await app.SearchUnifiedInboxAsync(Query)).Count, count / 2);

            var bytes = await MeasureAsync("BrowseShell", sample, async () =>
            {
                await shell.SearchAsync(Query);
                return shell.Threads.Count;
            }, hitThreads);
            Assert.HasCount(count / 2, shell.Messages);
            Assert.IsTrue(shell.Messages.All(m => !m.IsRead));
            Assert.AreEqual($"Inbox preview {count / accounts - 1}", shell.MatchingSearchMessage(shell.Threads[0])?.Preview);
            if (report is null && sample > 0)
            {
                Assert.IsLessThanOrEqualTo(16L * 1024 * 1024, bytes, "Search must not allocate per-thread copies of the hit list.");
            }
        }

        if (length > 1)
        {
            var ui = new BrowseShell(app);
            var view = new MailShellView(ui, new ComposeOutboxShell(app));
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var input = view.FindControl<TextBox>("MessageSearchBox")!;
                var list = view.FindControl<ListBox>("ThreadsList")!;
                for (var sample = 0; sample <= (report is null ? 0 : 3); sample++)
                {
                    input.Focus();
                    await MeasureAsync("UI", sample, async () =>
                    {
                        await ShellHost.WaitForRowsAsync(list, () => window.KeyTextInput(Query));
                        Assert.AreEqual(Query, ui.SearchQuery);
                        using var frame = window.CaptureRenderedFrame();
                        Assert.IsNotNull(frame);
                        Assert.IsTrue(list.ContainerFromIndex(0)?.IsEffectivelyVisible);
                        return list.Items.OfType<ThreadRow>().Count(row => !row.IsGroupHeader);
                    }, hitThreads);
                    Assert.AreEqual($"Inbox preview {count / accounts - 1}", ui.MatchingSearchMessage(ui.Threads[0])?.Preview);
                    await ShellHost.WaitForRowsAsync(list, () => input.Text = "");
                    Assert.AreEqual("", ui.SearchQuery);
                }
            }
            finally
            {
                window.Close();
            }
        }

        async Task<long> MeasureAsync(string layer, int sample, Func<Task<int>> operation, int expected)
        {
            var allocated = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            var hits = await operation();
            var time = Stopwatch.GetElapsedTime(start);
            var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
            Assert.AreEqual(expected, hits, layer);
            using var process = Process.GetCurrentProcess();
            report?.WriteLine(FormattableString.Invariant(
                $"{count},{accounts},{length},{round},{sample},{layer},{hits},{time.TotalMilliseconds:F2},{bytes},{process.PeakWorkingSet64}"));
            return bytes;
        }
    }
}
