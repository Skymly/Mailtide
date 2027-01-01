using System.Diagnostics;
using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class SearchReadTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private sealed class Reads : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        public readonly TaskCompletionSource<Guid> Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new();
        public readonly Dictionary<Guid, int> Headers = [];
        public readonly HashSet<Guid> Cancelled = [];
        private readonly List<IDisposable> _subscriptions = [];
        public bool Watch { get; set; }
        public bool Hold { get; set; }
        public int Statements { get; private set; }
        public Reads() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.EntityFrameworkCore")
                _subscriptions.Add(value.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name
                    || name == RelationalEventId.CommandCanceled.Name || name == RelationalEventId.DataReaderDisposing.Name));
        }
        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;

        public void OnNext(KeyValuePair<string, object?> pair)
        {
            if (!Watch) return;
            if (pair.Key == RelationalEventId.CommandExecuting.Name && pair.Value is CommandEventData data)
            {
                ++Statements;
                if (!data.Command.CommandText.Contains("PreviewText")) return;
                Headers.Add(data.CommandId, -1);
                if (Hold && Blocked.TrySetResult(data.CommandId))
                    Assert.IsTrue(Release.Wait(Limit));
            }
            else if (pair.Key == RelationalEventId.CommandCanceled.Name && pair.Value is CommandEndEventData stop)
                Cancelled.Add(stop.CommandId);
            else if (pair.Value is DataReaderDisposingEventData end && Headers.ContainsKey(end.CommandId))
                Headers[end.CommandId] = end.ReadCount;
        }

        public void Dispose()
        {
            foreach (var subscription in _subscriptions) subscription.Dispose();
            Release.Dispose();
        }
    }

    private const int Count = 240;

    private static async Task<Guid> AddAsync(DesktopAppFixture f, MailtideApp app, string name, int offset = 0)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 71 },
            new RemoteMailbox("Lab", "Lab", null));
        foreach (var path in new[] { "INBOX", "Lab" })
            f.Imap.SeedMessages(path, Enumerable.Range(1, Count).Select(i =>
            {
                var root = (i - 1) / 12 * 12 + 1;
                return new RemoteMessage(i.ToString(), $"{name} letter {i}", "ada@host.invalid",
                    DateTimeOffset.UnixEpoch.AddMinutes(i * 2 + offset), i % 2 == 0, $"body {name} {i}")
                {
                    InternetMessageId = $"<{i}@host.invalid>",
                    References = i == root ? [] : [$"<{root}@host.invalid>"],
                    Attachments = i % 5 == 0 ? [new("a.bin", "application/octet-stream", [(byte)i])] : [],
                    IsFlagged = i % 3 == 0,
                };
            }).ToArray());
        var owner = (await app.AddManualAccountAsync(Login(name))).Id;
        await app.SyncNowAsync(owner);
        return owner;
    }

    [TestMethod]
    [DataRow("normal")]
    [DataRow("user")]
    [DataRow("edit")]
    [DataRow("switch")]
    [DataRow("new")]
    public Task Superseding_input_or_navigation_stops_the_old_reader(string action) =>
        ShellHost.RunAsync(async () =>
        {
            using var meter = new Reads();
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = await AddAsync(f, app, "alpha");
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            var box = ui.Browse.Mailboxes.Single(m => m.Name == "Lab");
            using var cancel = new CancellationTokenSource();
            meter.Hold = meter.Watch = true;
            var old = ui.Browse.SearchAsync("subject:letter", cancel.Token);
            var id = await meter.Blocked.Task.WaitAsync(Limit);
            Task? other = null;
            try
            {
                switch (action)
                {
                    case "edit": ui.Get<TextBox>("MessageSearchBox").Text = "subject:absent"; break;
                    case "new": other = ui.Browse.SearchAsync("subject:absent"); break;
                    case "switch": other = ui.Browse.SelectMailboxAsync(box.Id); break;
                    case "user": cancel.Cancel(); break;
                }
            }
            finally { meter.Release.Set(); }
            if (action == "user") await Assert.ThrowsAsync<OperationCanceledException>(() => old);
            else await old.WaitAsync(Limit);
            if (other is not null) await other.WaitAsync(Limit);
            if (action == "edit") await ui.WaitAsync(() => ui.Browse.SearchQuery == "subject:absent", "replace");
            meter.Watch = false;
            var rows = meter.Headers[id];
            var cancelled = meter.Cancelled.Contains(id);
            new JourneyEvidence("search-abort-" + action).Write("reads",
                new { action, rows, cancelled, meter.Statements, ui.Browse.SearchQuery, count = ui.Browse.Messages.Count });
            if (action == "normal") Assert.IsTrue(rows >= Count);
            else Assert.IsTrue(rows == 0 || (rows < 0 && cancelled), $"Redundant reads after {action}: {rows}");
            Assert.AreEqual(action switch
            {
                "edit" or "new" => "subject:absent", "normal" => "subject:letter", _ => "",
            }, ui.Browse.SearchQuery);
            if (action == "switch") Assert.AreEqual(box.Id, ui.Browse.SelectedMailboxId);
            await ui.Browse.SearchAsync("subject:letter");
            Assert.HasCount(Count, ui.Browse.Messages);
        });

    [TestMethod]
    [DataRow("is:unread", true)]
    [DataRow("is:read", false)]
    [DataRow("has:attachment", true)]
    [DataRow("-is:starred has:attachment", false)]
    [DataRow("is:flagged is:unread", true)]
    [DataRow("is:read is:unread", false)]
    public async Task Chip_search_reads_each_header_once_and_preserves_all_thread_members(string query, bool unified)
    {
        using var meter = new Reads();
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = await AddAsync(f, app, "alpha");
        await AddAsync(f, app, "bravo", 1);
        var browse = new BrowseShell(app);
        await browse.LoadAccountsAsync();
        var box = browse.AllMailboxes.Single(m => m.AccountId == a && m.Name == "Lab");
        if (unified) await browse.ShowUnifiedInboxAsync();
        else
        {
            await browse.SelectAccountAsync(a);
            await browse.SelectMailboxAsync(box.Id);
        }
        var expected = unified ? await app.SearchUnifiedInboxAsync(query)
            : await app.SearchMessagesAsync(a, box.Id, query);
        meter.Watch = true;
        await browse.SearchAsync(query);
        meter.Watch = false;
        CollectionAssert.AreEqual(expected.Select(m => m.Id).ToArray(), browse.Messages.Select(m => m.Id).ToArray());
        Assert.IsTrue(browse.Threads.All(t => t.Messages.Count == 12 &&
            t.Messages.All(m => m.AccountId == t.Latest.AccountId && m.MailboxId == t.Latest.MailboxId)));
        var all = browse.Threads.SelectMany(t => t.Messages).Select(m => m.Id).ToHashSet();
        Assert.IsTrue(expected.All(m => all.Contains(m.Id)));
        var reads = meter.Headers.Values.Sum();
        if (expected.Count > 0) Assert.IsTrue(reads >= expected.Count);
        var budget = (Count + 1) * (unified ? 2 : 1);
        Assert.IsTrue(reads <= budget, $"{query} materialized {reads} header rows, above {budget}.");
        await browse.SearchAsync("");
        Assert.IsEmpty(browse.SearchQuery);
    }

    [TestMethod]
    public async Task The_reader_does_not_requery_each_card_for_bodies_files_and_inline_content()
    {
        using var meter = new Reads();
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = await AddAsync(f, app, "alpha");
        var browse = new BrowseShell(app);
        await browse.LoadAccountsAsync();
        await browse.SelectAccountAsync(a);
        await browse.SelectMailboxAsync(browse.Mailboxes.First().Id);
        await browse.SearchAsync("is:read");
        var thread = browse.Threads.First();
        meter.Watch = true;
        await browse.OpenListedThreadAsync(thread.Latest.Id);
        meter.Watch = false;
        Assert.HasCount(12, browse.Conversation);
        CollectionAssert.AreEquivalent(thread.Messages.Select(m => m.Id).ToArray(),
            browse.Conversation.Select(c => c.Message.Id).ToArray());
        Assert.AreEqual(thread.Messages.Count(m => m.HasAttachments), browse.ThreadAttachments.Count);
        Assert.AreEqual(thread.Latest.Id, browse.SelectedMessageId);
        Assert.AreEqual("body alpha 240", browse.BodyText);
        new JourneyEvidence("conversation-reads").Write("count", new
        {
            meter.Statements, members = browse.Conversation.Count, files = browse.ThreadAttachments.Count,
            message = browse.SelectedMessageId, expected = thread.Latest.Id,
        });
        Assert.IsTrue(meter.Statements > 0 && meter.Statements < thread.Messages.Count,
            $"Opening 12 cached messages executed {meter.Statements} statements.");
    }

    [TestMethod]
    public async Task Multi_account_conversation_keeps_text_cids_and_attachments_partitioned_across_chunks()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var expected = new Dictionary<Guid, (string Plain, string Html, AttachmentInfo File)>();
        foreach (var name in new[] { "alpha", "bravo" })
        {
            f.Imap.SeedMessages("INBOX", Enumerable.Range(1, 67).Select(i =>
                new RemoteMessage(i.ToString(), $"Same {i}", "ada@host.invalid",
                    DateTimeOffset.UnixEpoch.AddMinutes(i * 2 + (name == "bravo" ? 1 : 0)), true, "")
                {
                    InternetMessageId = $"<{i}@host.invalid>",
                    References = i > 1 ? ["<1@host.invalid>"] : [],
                    BodyHtml = $"<p>{name} {i}</p><img src=\"cid:logo\">",
                    Attachments = [new("same.png", "image/png", [(byte)name[0], (byte)i]) { ContentId = "logo" }],
                }).ToArray());
            var owner = (await app.AddManualAccountAsync(Login(name))).Id;
            await app.SyncNowAsync(owner);
            var box = (await app.ListMailboxesAsync(owner)).Single();
            foreach (var item in await app.ListMessagesAsync(owner, box.Id))
            {
                var encoded = Convert.ToBase64String([(byte)name[0], byte.Parse(item.RemoteId)]);
                var html = $"<p>{name} {item.RemoteId}</p><img src=\"data:image/png;base64,{encoded}\">";
                expected.Add(item.Id, ((await app.GetMessageBodyAsync(owner, item.Id))!, html,
                    (await app.ListAttachmentsAsync(owner, item.Id)).Single()));
            }
        }

        var browse = new BrowseShell(app);
        await browse.LoadAccountsAsync();
        await browse.ShowUnifiedInboxAsync();
        await browse.OpenListedThreadAsync(browse.Threads.Single().Latest.Id);
        Assert.HasCount(134, browse.Conversation);
        Assert.HasCount(134, browse.ThreadAttachments);
        foreach (var card in browse.Conversation)
        {
            var item = expected[card.Message.Id];
            Assert.AreEqual(item.Plain, card.BodyText);
            Assert.AreEqual(item.Html, card.BodyHtml);
            Assert.AreEqual(item.File, card.Attachments.Single());
            Assert.AreEqual(card.Message.AccountId, card.Attachments.Single().AccountId);
        }
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => browse.RefreshConversationAsync(stop.Token));
        Assert.HasCount(134, browse.Conversation);
        await browse.RefreshConversationAsync();
        Assert.HasCount(134, browse.Conversation);
    }
}
