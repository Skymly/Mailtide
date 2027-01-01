using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Desktop.Tests;

// Portable probe: also compiled against the starting tree. Its observations do
// not need product hooks, database writes outside public APIs or a real host.
[TestClass, DoNotParallelize]
public sealed class SearchPhaseMeasurements
{
    private sealed record Sample(string Phase, double Milliseconds, long Bytes, int Commands, double ReadMs, long ReadBytes);

    // Accumulated reader lifetimes include SQLite work and EF materialization.
    // They are nested in, and must not be added to, each phase's totals.
    private sealed class Readers : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> _subscriptions = [];
        private long _start, _before, _ticks, _bytes;
        private int _commands;
        public Readers() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.EntityFrameworkCore")
                _subscriptions.Add(value.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name
                    || name == RelationalEventId.DataReaderDisposing.Name));
        }

        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;

        public void OnNext(KeyValuePair<string, object?> pair)
        {
            if (pair.Value is CommandEventData command && command.ExecuteMethod == DbCommandMethod.ExecuteReader)
            {
                _start = Stopwatch.GetTimestamp();
                _before = GC.GetTotalAllocatedBytes(true);
            }
            else if (pair.Value is DataReaderDisposingEventData && _start != 0)
            {
                _commands++;
                _ticks += Stopwatch.GetTimestamp() - _start;
                _bytes += GC.GetTotalAllocatedBytes(true) - _before;
                _start = 0;
            }
        }

        public async Task<Sample> MeasureAsync(string phase, Func<Task> run)
        {
            _commands = 0;
            _ticks = _start = _bytes = 0;
            var before = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            await run();
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return new(phase, ms, GC.GetTotalAllocatedBytes(true) - before,
                _commands, _ticks * 1000d / Stopwatch.Frequency, _bytes);
        }

        public void Dispose()
        {
            foreach (var token in _subscriptions) token.Dispose();
        }
    }

    [TestMethod]
    public async Task Measure_local_stages_and_the_first_selectable_hit()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MAILTIDE_DAILY_SEARCH_SIZE"), out var size)) return;
        if (size <= 0 || size % 100 != 0) throw new ArgumentOutOfRangeException(nameof(size));
        var folder = Directory.CreateDirectory(Path.Combine(
            Environment.GetEnvironmentVariable("MAILTIDE_DAILY_EVIDENCE")!, "search-phases")).FullName;
        var seed = int.TryParse(Environment.GetEnvironmentVariable("MAILTIDE_DAILY_SEARCH_SEED"), out var s) ? s : 17;
        await ShellHost.RunAsync(async () =>
        {
            using var readers = new Readers();
            await RunAsync(readers, folder, size, 1, 1, seed, ["is:unread", "票", "subject:Absent"]);
            await RunAsync(readers, folder, size, 2, 50, seed, ["is:unread"]);
        });
    }

    private sealed record Expected(int Owner, int Uid, int Root, int Order, bool Read, string Body);
    private static string Digest(IEnumerable<string> ids) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", ids))));

    private static async Task RunAsync(Readers readers, string folder, int count, int accounts, int length, int seed, string[] queries)
    {
        using var fixture = new DesktopAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 77 });
        await using var app = await fixture.OpenAppAsync();
        var owners = new List<Guid>();
        var boxes = new List<MailboxInfo>();
        var expected = new List<Expected>();
        var ids = new Dictionary<(int Owner, int Uid), Guid>();
        for (var a = 0; a < accounts; ++a)
        {
            fixture.Imap.SeedMessages("INBOX", Enumerable.Range(1, count / accounts).Select(i =>
            {
                var root = (i - 1) / length * length + 1;
                var body = $"Inbox preview {a} {i}" + ((i + seed) % 5 == 0 ? " 票" : "");
                var letter = new Expected(a, i, root, i * accounts + a, i % 2 == 0, body);
                expected.Add(letter);
                return new RemoteMessage(i.ToString(), $"Update {root}", "stub@host.invalid",
                    DateTimeOffset.UnixEpoch.AddMinutes(letter.Order), letter.Read, body)
                {
                    InternetMessageId = $"<{a}-{i}@host.invalid>",
                    References = root == i ? [] : [$"<{a}-{root}@host.invalid>"],
                };
            }).ToArray());
            var owner = await app.AddManualAccountAsync(
                new($"A{a}", $"me{a}@host.invalid", "127.0.0.1", 993, "127.0.0.1", 465, "stub"));
            owners.Add(owner.Id);
            await app.SyncNowAsync(owner.Id);
            var box = (await app.ListMailboxesAsync(owner.Id)).Single();
            boxes.Add(box);
            foreach (var row in await app.ListMessagesAsync(owner.Id, box.Id))
                ids.Add((a, int.Parse(row.RemoteId)), row.Id);
        }
        Assert.AreEqual(count, ids.Count);
        Assert.HasCount(count, ids.Values.Distinct().ToArray());
        Guid Id(Expected e) => ids[(e.Owner, e.Uid)];
        var model = new BrowseShell(app);
        await model.LoadAccountsAsync();
        await model.ShowUnifiedInboxAsync();
        var browse = new BrowseShell(app);
        var compose = new ComposeOutboxShell(app);
        var view = new MailShellView(browse, compose);
        var window = ShellHost.Show(view);
        try
        {
            await view.InitializeBrowseAsync();
            var input = view.FindControl<TextBox>("MessageSearchBox")!;
            var list = view.FindControl<ListBox>("ThreadsList")!;
            var card = view.FindControl<ContentControl>("SelectedConversationHost")!;
            var rows = typeof(MailShellView).GetMethod("BuildThreadRows", BindingFlags.NonPublic | BindingFlags.Static)!
                .CreateDelegate<Func<BrowseShell, ComposeOutboxShell, IReadOnlyList<ThreadRow>>>();
            var bind = typeof(MailShellView).GetMethod("BindLists", BindingFlags.NonPublic | BindingFlags.Instance)!
                .CreateDelegate<Action<bool>>(view);
            foreach (var query in queries)
            {
                var answers = expected.Where(e => query switch
                {
                    "is:unread" => !e.Read,
                    "票" => e.Body.Contains('票'),
                    _ => false,
                }).OrderByDescending(e => e.Order).ToArray();
                var matches = answers.Select(Id).ToArray();
                var hitGroups = answers.GroupBy(e => (e.Owner, e.Root)).ToList();
                var heads = hitGroups.Select(g => ids[(g.Key.Owner, g.Key.Root + length - 1)]).ToArray();
                var first = answers.FirstOrDefault();
                string Key(Expected e) => $"{e.Owner}/{e.Uid}";
                var expectedHash = Digest(answers.Select(Key));
                var idHash = Digest(matches.Select(id => id.ToString("N")));
                var headHash = Digest(heads.Select(id => id.ToString("N")));
                var lookup = ids.ToDictionary(p => p.Value, p => $"{p.Key.Owner}/{p.Key.Uid}");
                for (var sample = 0; sample <= 3; ++sample)
                {
                    await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                    var phases = new List<Sample>();
                    async Task Time(string phase, Func<Task> run) => phases.Add(await readers.MeasureAsync(phase, run));
                    IReadOnlyList<MessageInfo>? found = null;
                    await Time("query", async () => found = await app.SearchUnifiedInboxAsync(query));
                    CollectionAssert.AreEqual(matches, found!.Select(m => m.Id).ToArray());
                    Assert.IsGreaterThan(0, phases[0].Commands);
                    var groups = 0;
                    await Time("allHeadersAndThreads", async () =>
                    {
                        foreach (var box in boxes)
                            groups += (await app.ListMailboxThreadsAsync(box.AccountId, box.Id)).Count;
                    });
                    Assert.AreEqual(count / length, groups);
                    await Time("browse", () => model.SearchAsync(query));
                    CollectionAssert.AreEqual(matches, model.Messages.Select(m => m.Id).ToArray());
                    CollectionAssert.AreEqual(heads, model.Threads.Select(t => t.Latest.Id).ToArray());
                    IReadOnlyList<ThreadRow>? rendered = null;
                    await Time("mapRows", () =>
                    {
                        rendered = rows(model, compose);
                        return Task.CompletedTask;
                    });
                    CollectionAssert.AreEqual(heads, rendered!.Where(r => !r.IsGroupHeader).Select(r => r.Id).ToArray());
                    input.Focus();
                    await Time("inputToRows", () => ShellHost.WaitForRowsAsync(list, () => window.KeyTextInput(query)));
                    await Time("firstFrame", () =>
                    {
                        window.UpdateLayout();
                        using var image = window.CaptureRenderedFrame();
                        Assert.IsNotNull(image);
                        if (first is not null)
                        {
                            var item = list.Items.OfType<ThreadRow>().First(r => !r.IsGroupHeader);
                            Assert.AreEqual(Id(first), item.SearchHit?.Id);
                            var container = list.ContainerFromIndex(list.Items.IndexOf(item));
                            Assert.IsTrue(container is { IsEffectivelyEnabled: true, IsEffectivelyVisible: true }
                                && container.Bounds.Height > 0);
                        }
                        return Task.CompletedTask;
                    });
                    Assert.AreEqual(query, browse.SearchQuery);
                    var actual = browse.Messages.Select(m => m.Id).ToArray();
                    CollectionAssert.AreEqual(matches, actual);
                    var displayed = list.Items.OfType<ThreadRow>().Where(r => !r.IsGroupHeader).ToList();
                    CollectionAssert.AreEqual(heads, displayed.Select(r => r.Id).ToArray());
                    var actualHash = Digest(actual.Select(id => lookup[id]));
                    Assert.AreEqual(expectedHash, actualHash);
                    await Time("bindIncludingMap", () =>
                    {
                        bind(true);
                        window.UpdateLayout();
                        return Task.CompletedTask;
                    });
                    var selectable = false;
                    if (first is not null)
                    {
                        var firstRow = list.Items.OfType<ThreadRow>().First(r => !r.IsGroupHeader);
                        Assert.AreEqual(Id(first), firstRow.SearchHit?.Id);
                        var element = list.ContainerFromIndex(list.Items.IndexOf(firstRow));
                        Assert.IsNotNull(element);
                        selectable = element.IsEffectivelyEnabled && element.IsEffectivelyVisible && element.Bounds.Height > 0;
                        Assert.IsTrue(selectable);
                        await Time("select", async () =>
                        {
                            list.SelectedItem = firstRow;
                            await ShellHost.UntilAsync(() => browse.SelectedMessageId == Id(first)
                                && browse.BodyText == first.Body && card.Content is not null);
                            window.UpdateLayout();
                        });
                        Assert.AreEqual(owners[first.Owner], compose.SelectedAccountId);
                    }
                    input.Focus();
                    await Time("clear", async () =>
                    {
                        await ShellHost.WaitForRowsAsync(list, () => input.Text = "");
                        window.UpdateLayout();
                        using var image = window.CaptureRenderedFrame();
                        Assert.IsNotNull(image);
                    });
                    Assert.AreEqual("", browse.SearchQuery);
                    Assert.HasCount(count / length, browse.Threads);
                    // Opening a conversation marks every matching unread
                    // member, not only the card displayed first. Verify and
                    // restore exactly that set outside the measured interval.
                    var touched = first is null ? [] : hitGroups[0].Where(e => !e.Read).ToArray();
                    var after = await app.ListUnifiedInboxAsync();
                    var unreadBefore = expected.Where(e => !e.Read).Select(Id).ToHashSet();
                    var unreadAfter = after.Where(m => !m.IsRead).Select(m => m.Id).ToHashSet();
                    CollectionAssert.AreEquivalent(touched.Select(Id).ToArray(), unreadBefore.Except(unreadAfter).ToArray());
                    Assert.IsEmpty(unreadAfter.Except(unreadBefore).ToList());
                    foreach (var member in touched) await app.MarkUnreadAsync(owners[member.Owner], Id(member));
                    CollectionAssert.AreEquivalent(unreadBefore.ToArray(),
                        (await app.ListUnifiedInboxAsync()).Where(m => !m.IsRead).Select(m => m.Id).ToArray());
                    var output = new
                    {
                        count, accounts, length, seed, query, sample, phases,
                        hits = matches.Length, threads = heads.Length, touched = touched.Length,
                        expectedHash, actualHash, idHash, headHash,
                        firstKey = first is null ? null : Key(first), selectable,
                        inputToDisplayMs = phases.Where(p => p.Phase is "inputToRows" or "firstFrame").Sum(p => p.Milliseconds),
                        inputToDisplayBytes = phases.Where(p => p.Phase is "inputToRows" or "firstFrame").Sum(p => p.Bytes),
                    };
                    File.WriteAllText(Path.Combine(folder, $"{accounts}-{Array.IndexOf(queries, query)}-{sample}.json"),
                        JsonSerializer.Serialize(output));
                }
            }
        }
        finally { window.Close(); }
    }
}
