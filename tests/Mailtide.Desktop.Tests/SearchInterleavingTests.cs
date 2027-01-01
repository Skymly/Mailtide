using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class SearchInterleavingTests
{
    private static RemoteMessage Letter(int uid, string subject = "Needle", int? parent = null) =>
        new(uid.ToString(), subject, "agent@host.invalid", DateTimeOffset.UnixEpoch.AddMinutes(uid),
            true, $"Body {uid}")
        {
            InternetMessageId = $"<{uid}@host.invalid>",
            References = parent.HasValue ? [$"<{parent}@host.invalid>"] : [],
            Attachments = [new($"file{uid}.txt", "text/plain", [(byte)uid])],
        };

    private static async Task<(Guid Account, BrowseShell Shell)> StartAsync(
        DesktopAppFixture f, MailtideApp app, params RemoteMessage[] input)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Archive", "Archive", MailboxRole.Archive));
        f.Imap.SeedMessages("INBOX", input);
        f.Imap.SeedMessages("Archive", Letter(50, "Archived"));
        var a = (await app.AddManualAccountAsync(Login("reading"))).Id;
        await app.SyncNowAsync(a);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(m => m.Role == MailboxRole.Inbox).Id);
        return (a, shell);
    }

    private sealed class HoldPublication : SynchronizationContext
    {
        public TaskCompletionSource<Action> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!Ready.TrySetResult(() => d(state))) base.Post(d, state);
        }

        public Task Start(Func<Task> start)
        {
            var prior = Current;
            SetSynchronizationContext(this);
            try { return start(); }
            finally { SetSynchronizationContext(prior); }
        }
    }

    [TestMethod]
    [DataRow("arrive")]
    [DataRow("delete")]
    [DataRow("switch")]
    [DataRow("replace")]
    [DataRow("cancel")]
    public async Task Background_changes_while_a_result_is_waiting_to_publish_are_never_lost(string action)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (a, shell) = await StartAsync(f, app, Letter(1), Letter(2, "Other"));
        using var stop = new CancellationTokenSource();
        var held = new HoldPublication();
        var pending = held.Start(() => shell.SearchAsync("subject:Needle", stop.Token));
        var publish = await held.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            f.Imap.SeedMessages("INBOX", action == "delete"
                ? [Letter(2, "Other")]
                : [Letter(1), Letter(2, "Other"), Letter(3)]);
            await app.SyncNowAsync(a);
            await shell.RefreshAfterAccountWorkAsync();
            if (action == "switch")
                await shell.SelectMailboxAsync(shell.Mailboxes.Single(m => m.Role == MailboxRole.Archive).Id);
            if (action == "replace") await shell.SearchAsync("Other");
            if (action == "cancel") stop.Cancel();
        }
        finally { publish(); }
        if (action == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        else await pending;

        string[] expected = action switch
        {
            "switch" => ["50"],
            "replace" => ["2"],
            "delete" => [],
            "cancel" => ["3", "2", "1"],
            _ => ["3", "1"],
        };
        var query = action switch { "switch" or "cancel" => "", "replace" => "Other", _ => "subject:Needle" };
        Assert.AreEqual(query, shell.SearchQuery);
        var actual = shell.Threads.Select(t => t.Latest.RemoteId).ToArray();
        new JourneyEvidence("publication-" + action).Write("result", new { action, expected, actual, shell.SearchQuery });
        CollectionAssert.AreEqual(expected, actual);
        CollectionAssert.AreEqual(expected, shell.Messages.Select(m => m.RemoteId).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_new_sibling_refreshes_cards_and_files_without_replacing_the_open_message(bool search)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (a, shell) = await StartAsync(f, app, Letter(1));
        if (search) await shell.SearchAsync("subject:Needle");
        var root = shell.Threads.Single().Latest;
        await shell.OpenListedThreadAsync(root.Id);
        f.Imap.SeedMessages("INBOX", Letter(1), Letter(2, "Other", 1));
        await app.SyncNowAsync(a);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.AreEqual(root.Id, shell.SelectedMessageId);
        Assert.AreEqual("Body 1", shell.BodyText);
        Assert.AreEqual("file1.txt", shell.Attachments.Single().FileName);
        Assert.AreEqual(shell.Threads.Single().Latest.Id, shell.SelectedThreadId);
        Assert.AreEqual(root.Id, shell.Conversation.Single(card => card.IsSelected).Message.Id);
        CollectionAssert.AreEquivalent(new[] { "1", "2" }, shell.Conversation.Select(c => c.Message.RemoteId).ToArray());
        CollectionAssert.AreEquivalent(new[] { "file1.txt", "file2.txt" },
            shell.ThreadAttachments.Select(x => x.FileName).ToArray());
    }

    [TestMethod]
    public async Task Clearing_a_search_tracks_the_previous_message_when_the_thread_representative_has_disappeared()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (a, shell) = await StartAsync(f, app, Letter(1), Letter(2, "Reply", 1), Letter(3, "Different"));
        var original = shell.Threads.Single(t => t.Latest.RemoteId == "2");
        var root = original.Messages.Single(m => m.RemoteId == "1");
        await shell.OpenListedThreadAsync(original.Latest.Id);
        await shell.SelectMessageAsync(root.Id);
        await shell.SearchAsync("Different");
        await shell.OpenListedThreadAsync(shell.Threads.Single().Latest.Id);
        f.Imap.SeedMessages("INBOX", Letter(1), Letter(3, "Different"), Letter(4, "New reply", 1));
        await app.SyncNowAsync(a);
        await shell.RefreshAfterAccountWorkAsync();
        await shell.SearchAsync("");
        Assert.AreEqual(root.Id, shell.SelectedMessageId);
        Assert.AreEqual("Body 1", shell.BodyText);
        Assert.AreEqual("4", shell.Threads.Single(t => t.Latest.Id == shell.SelectedThreadId).Latest.RemoteId);
    }

    [TestMethod]
    public async Task Cancelling_a_sibling_read_does_not_pair_its_id_with_the_previous_body_or_files()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (_, shell) = await StartAsync(f, app, Letter(1), Letter(2, "Other", 1));
        await shell.SearchAsync("subject:Needle");
        var row = shell.Threads.Single();
        await shell.OpenListedThreadAsync(row.Latest.Id);
        var reading = shell.SelectedMessageId;
        var gate = Writer(app);
        await gate.WaitAsync();
        try
        {
            using var stop = new CancellationTokenSource();
            var pending = shell.SelectMessageAsync(row.Latest.Id, stop.Token);
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
            Assert.AreEqual(reading, shell.SelectedMessageId);
            Assert.AreEqual("Body 1", shell.BodyText);
            Assert.AreEqual("file1.txt", shell.Attachments.Single().FileName);
        }
        finally { gate.Release(); }
        await shell.SelectMessageAsync(row.Latest.Id);
        Assert.AreEqual("Body 2", shell.BodyText);
        Assert.AreEqual("file2.txt", shell.Attachments.Single().FileName);
    }

    [TestMethod]
    public async Task Archiving_a_result_opens_the_neighbor_hit_instead_of_an_unrelated_latest_reply()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (_, shell) = await StartAsync(f, app, Letter(1), Letter(2, "Other", 1), Letter(3));
        await shell.SearchAsync("subject:Needle");
        var expected = shell.Messages.Single(m => m.RemoteId == "1");
        await shell.OpenListedThreadAsync(shell.Threads[0].Latest.Id);
        await shell.MoveSelectedToArchiveAsync();
        Assert.AreEqual(expected.Id, shell.SelectedMessageId);
        Assert.AreEqual("Body 1", shell.BodyText);
        Assert.AreEqual("file1.txt", shell.Attachments.Single().FileName);
    }


    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task A_sync_that_changes_the_row_id_keeps_the_same_line_in_the_rendered_reader(bool newest) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var first = Letter(1) with
            {
                BodyText = string.Join("\n", Enumerable.Range(1, 150).Select(i => $"Reading line {i:D3}")),
            };
            var (a, _) = await StartAsync(f, app, first, Letter(2, "Not a match", 1));
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            ui.Browse.ConversationNewestFirst = newest;
            var box = ui.Get<TextBox>("MessageSearchBox");
            box.Focus();
            box.Text = "subject:Needle";
            await ui.WaitAsync(() => ui.Browse.SearchQuery == box.Text && ui.Browse.CanBeginBatch, "query");
            var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
            var root = row.Thread!.Messages.Single(m => m.RemoteId == "1");
            ui.Rows.Focus();
            ui.Rows.SelectedItem = row;
            var scroll = ui.Get<ScrollViewer>("ReadingScroll");
            var text = ui.Get<TextBox>("MessageBodyBox");
            await ui.WaitAsync(() => ui.Browse.SelectedMessageId == root.Id &&
                text.Text!.Contains("Reading line 150") && scroll.Extent.Height > scroll.Viewport.Height + 600, "long body");
            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y + 460);
            await Dispatcher.UIThread.InvokeAsync(ui.Window.UpdateLayout, DispatcherPriority.Background);
            var evidence = new JourneyEvidence($"reader-{newest}");
            double Line() => text.TranslatePoint(default, scroll)!.Value.Y;
            var before = Line();
            Assert.IsLessThan(-100.0, before);
            evidence.Frame(ui, "before");
            f.Imap.SeedMessages("INBOX", first, Letter(2, "Not a match", 1), Letter(3, "Reply", 1));
            await app.SyncNowAsync(a);
            await ui.View.RefreshAfterAccountWorkAsync();
            await ui.WaitAsync(() => ui.Browse.Conversation.Count == 3 &&
                ui.Rows.SelectedItem is ThreadRow { Thread.Latest.RemoteId: "3" }, "new reply");
            await Dispatcher.UIThread.InvokeAsync(ui.Window.UpdateLayout, DispatcherPriority.Background);
            var after = Line();
            evidence.Frame(ui, "after");
            evidence.Write("anchor", new { newest, root.Id, ui.Browse.SelectedMessageId, before, after });
            Assert.AreEqual(root.Id, ui.Browse.SelectedMessageId);
            Assert.AreEqual(before, after, 1);
        });

    [TestMethod]
    [DataRow("other")]
    [DataRow("navigate")]
    public async Task Reading_results_waiting_for_the_database_cannot_reopen_an_old_selection(string next)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (_, shell) = await StartAsync(f, app, Letter(1), Letter(2, "Reply", 1));
        await shell.SearchAsync("subject:Needle");
        var row = shell.Threads.Single();
        await shell.OpenListedThreadAsync(row.Latest.Id);
        var root = shell.SelectedMessageId!.Value;
        var gate = Writer(app);
        await gate.WaitAsync();
        Task old, fresh;
        try
        {
            old = shell.SelectMessageAsync(row.Latest.Id);
            fresh = next == "other" ? shell.SelectMessageAsync(root) :
                shell.SelectMailboxAsync(shell.Mailboxes.Single(m => m.Role == MailboxRole.Archive).Id);
        }
        finally { gate.Release(); }
        await Task.WhenAll(fresh, old);
        if (next == "other")
        {
            Assert.AreEqual(root, shell.SelectedMessageId);
            Assert.AreEqual("Body 1", shell.BodyText);
            Assert.AreEqual("file1.txt", shell.Attachments.Single().FileName);
        }
        else
        {
            Assert.AreEqual("50", shell.Messages.Single().RemoteId);
            Assert.IsNull(shell.SelectedMessageId);
            Assert.IsNull(shell.BodyText);
            Assert.IsEmpty(shell.ThreadAttachments);
        }
    }


    [TestMethod]
    public Task Escape_restores_the_exact_line_after_reading_another_result() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var original = Letter(1, "Original") with
            {
                BodyText = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"Original line {i:D3}")),
            };
            var (account, _) = await StartAsync(f, app, original, Letter(2));
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(account);
            var scroll = ui.Get<ScrollViewer>("ReadingScroll");
            var text = ui.Get<TextBox>("MessageBodyBox");
            var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread?.Latest.RemoteId == "1");
            ui.Rows.SelectedItem = row;
            await ui.WaitAsync(() => ui.Browse.SelectedMessageId == row.Id &&
                scroll.Extent.Height > scroll.Viewport.Height + 600, "original");
            scroll.Offset = scroll.Offset.WithY(545);
            await Dispatcher.UIThread.InvokeAsync(ui.Window.UpdateLayout, DispatcherPriority.Background);
            double Line() => text.TranslatePoint(default, scroll)!.Value.Y;
            var before = Line();
            Assert.IsLessThan(-100.0, before);
            var box = ui.Get<TextBox>("MessageSearchBox");
            box.Focus();
            box.Text = "subject:Needle";
            await ui.WaitAsync(() => ui.Browse.SearchQuery == box.Text && ui.Browse.CanBeginBatch, "matches");
            ui.Rows.Focus();
            ui.Rows.SelectedItem = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
            await ui.WaitAsync(() => text.Text == "Body 2", "other result");
            box.Focus();
            await ShellHost.WaitForRowsAsync(ui.Rows,
                () => ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null));
            await ui.WaitAsync(() => ui.Browse.SelectedMessageId == row.Id && text.Text!.Contains("Original line 120"),
                "escape");
            await Dispatcher.UIThread.InvokeAsync(ui.Window.UpdateLayout, DispatcherPriority.Background);
            var after = Line();
            new JourneyEvidence("reader-return").Write("anchor", new { row.Id, ui.Browse.SelectedMessageId, before, after });
            Assert.AreEqual(before, after, 1);
        });


    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_delayed_thread_open_must_not_reverse_a_later_card_selection(bool newerLast)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (_, shell) = await StartAsync(f, app, Letter(1), Letter(2, "Reply", 1), Letter(3, "Latest", 1));
        await shell.SearchAsync("subject:Needle");
        var row = shell.Threads.Single();
        var desired = row.Messages.Single(m => m.RemoteId == (newerLast ? "3" : "2"));
        var gate = Writer(app);
        await gate.WaitAsync();
        Task old, fresh;
        try
        {
            old = shell.OpenListedThreadAsync(row.Latest.Id);
            Assert.IsFalse(old.IsCompleted);
            Assert.AreEqual(row.Latest.Id, shell.SelectedThreadId);
            fresh = shell.SelectMessageAsync(desired.Id);
        }
        finally { gate.Release(); }
        await Task.WhenAll(old, fresh);
        await shell.RefreshConversationAsync();
        Assert.AreEqual(desired.Id, shell.SelectedMessageId);
        Assert.AreEqual($"Body {desired.RemoteId}", shell.BodyText);
        Assert.AreEqual($"file{desired.RemoteId}.txt", shell.Attachments.Single().FileName);
        Assert.AreEqual(desired.Id, shell.Conversation.Single(c => c.IsSelected).Message.Id);
    }


    [TestMethod]
    [DataRow("subject:Needle")]
    [DataRow("is:starred")]
    public async Task Reveal_keeps_the_hit_and_does_not_mark_other_replies_read(string query)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var (a, shell) = await StartAsync(f, app, Letter(1) with { IsFlagged = true },
            Letter(2, "Reply", 1) with { IsRead = false }, Letter(3, "Other"));
        var inbox = shell.SelectedMailboxId!.Value;
        await shell.ShowUnifiedInboxAsync();
        await shell.SearchAsync(query);
        var row = shell.Threads.Single();
        var root = shell.SearchOpenMessageId(row);
        await shell.OpenListedThreadAsync(row.Latest.Id);
        await shell.RevealInMailboxAsync();
        Assert.AreEqual(a, shell.SelectedAccountId);
        Assert.AreEqual(inbox, shell.SelectedMailboxId);
        Assert.AreEqual(root, shell.SelectedMessageId);
        Assert.AreEqual("Body 1", shell.BodyText);
        Assert.AreEqual("file1.txt", shell.Attachments.Single().FileName);
        Assert.AreEqual("", shell.SearchQuery);
        Assert.HasCount(2, shell.Threads);
        Assert.IsFalse((await app.ListMessagesAsync(a, inbox)).Single(m => m.RemoteId == "2").IsRead);
    }


    [TestMethod]
    public Task Reverting_unpublished_input_does_not_cancel_a_background_refresh() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var (a, _) = await StartAsync(f, app, Letter(1));
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            var held = new HoldPublication();
            var pending = held.Start(() => ui.Browse.SearchAsync("subject:Needle"));
            var publish = await held.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var box = ui.Get<TextBox>("MessageSearchBox");
            try
            {
                f.Imap.SeedMessages("INBOX", Letter(1), Letter(2, "Additional"));
                await app.SyncNowAsync(a);
                await ui.View.RefreshAfterAccountWorkAsync();
                box.Focus();
                box.Text = "changed again";
                box.Text = "";
            }
            finally { publish(); }
            await pending;
            var select = ui.Get<Button>("BatchModeButton");
            await ui.WaitAsync(() => select.IsEffectivelyVisible && select.IsEffectivelyEnabled, "settled input");
            Assert.AreEqual("", ui.Browse.SearchQuery);
            CollectionAssert.AreEqual(new[] { "2", "1" }, ui.Rows.Items.OfType<ThreadRow>().Where(r => r.Thread != null)
                .Select(r => r.Thread!.Latest.RemoteId).ToArray());
        });


    [TestMethod]
    [DataRow("row")]
    [DataRow("reader")]
    [DataRow("move")]
    [DataRow("stale")]
    [DataRow("detached")]
    public Task A_partial_search_row_never_delegates_to_a_non_matching_reply(string scenario) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var first = Letter(1) with { FromAddress = "actual@host.invalid", Attachments = [] };
            var newer = Letter(2, "Different", 1) with { IsFlagged = true, IsRead = false };
            var (a, _) = await StartAsync(f, app, first, newer, Letter(3, "Keep"));
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            var box = ui.Get<TextBox>("MessageSearchBox");
            box.Focus();
            box.Text = "subject:Needle";
            await ui.WaitAsync(() => ui.Browse.SearchQuery == box.Text && ui.Browse.CanBeginBatch, "hit");
            var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
            var root = row.Thread!.Messages.Single(m => m.RemoteId == "1");
            var inbox = root.MailboxId;
            var archive = ui.Browse.Mailboxes.Single(m => m.Role == MailboxRole.Archive).Id;
            ui.Rows.Focus();
            ui.Rows.SelectedItem = row;
            await ui.WaitAsync(() => ui.Get<TextBox>("MessageBodyBox").Text == "Body 1", "reader");
            if (scenario == "row")
            {
                var shown = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
                Assert.AreEqual(root.Id, shown.SearchHit?.Id);
                Assert.IsFalse(shown.IsFlagged || shown.IsUnread || shown.HasAttachments);
                Assert.AreEqual(first.FromAddress, shown.FromAddress);
                var title = ui.Rows.GetVisualDescendants().OfType<TextBlock>()
                    .Single(b => b.DataContext == shown && b.Text == "Needle");
                Assert.IsTrue(title.IsEffectivelyVisible);
                return;
            }
            if (scenario == "reader")
            {
                Assert.AreEqual("Needle", ui.Get<TextBlock>("ThreadSubjectText").Text);
                await using var eml = new MemoryStream();
                await ui.Browse.ExportSelectedMessageAsync(eml);
                eml.Position = 0;
                var saved = await MimeKit.MimeMessage.LoadAsync(eml);
                Assert.AreEqual("Needle", saved.Subject);
                Assert.IsNotNull(saved.TextBody);
                Assert.AreEqual("Body 1", saved.TextBody.Trim());
                return;
            }

            var format = (DataFormat<ThreadRow>)typeof(MailShellView)
                .GetField("ThreadDragFormat", System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(format, row));
            if (scenario != "move")
            {
                box.Text = scenario == "stale" ? "" : "Keep";
                await ui.WaitAsync(() => ui.Browse.SearchQuery == box.Text && ui.Browse.CanBeginBatch, "changed input");
                if (scenario == "detached")
                {
                    ui.Rows.SelectedItem = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
                    await ui.WaitAsync(() => ui.Get<TextBox>("MessageBodyBox").Text == "Body 3", "new selection");
                }
            }

            var tree = ui.Get<TreeView>("NavTree");
            var accountItem = tree.GetVisualDescendants().OfType<TreeViewItem>()
                .Single(n => n.DataContext is ShellNavItem { Kind: ShellNavKind.Account });
            accountItem.IsExpanded = true;
            ui.Window.UpdateLayout();
            var target = tree.GetVisualDescendants().OfType<TreeViewItem>()
                .Single(n => n.DataContext is ShellNavItem item && item.MailboxId == archive);
            target.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, target, default, KeyModifiers.None));
            await ui.WaitAsync(() => !string.IsNullOrEmpty(ui.Status)
                || ui.Browse.Threads.Count < (scenario == "stale" ? 2 : 1), "drop result");
            var remaining = (await app.ListMessagesAsync(a, inbox)).Select(m => m.Subject).Order().ToArray();
            var destination = (await app.ListMessagesAsync(a, archive)).Select(m => m.Subject).Order().ToArray();
            new JourneyEvidence("hit-drag-" + scenario).Write("result", new { scenario, ui.Status, remaining, destination });
            CollectionAssert.AreEqual(scenario == "move" ? new[] { "Different", "Keep" } :
                new[] { "Different", "Keep", "Needle" }, remaining);
            CollectionAssert.AreEqual(scenario == "move" ? new[] { "Archived", "Needle" } :
                new[] { "Archived" }, destination);
            Assert.IsFalse((await app.ListMessagesAsync(a, inbox)).Single(m => m.RemoteId == "2").IsRead);
        });
}
