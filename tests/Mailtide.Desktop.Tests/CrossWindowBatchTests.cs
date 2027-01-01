using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.BatchScopeTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class CrossWindowBatchTests
{
    private static void SelectAll(JourneyWindow ui)
    {
        ui.Rows.Focus();
        ui.Window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
        ui.Window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control);
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(7)]
    public Task A_cancelled_batch_keeps_the_reader_and_does_not_survive_restart(int stopAt) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var server = Start(12);
            var inbox = server.Snapshot("INBOX");
            server.Replace(inbox with { Messages = inbox.Messages.Take(12).Select(m => m with { IsRead = true }).ToArray() });
            var evidence = new JourneyEvidence("batch-window-" + stopAt);
            Guid a, reading, moved;
            int[] committed;
            await using (var first = await OpenAsync(f))
            {
                a = await AddAsync(first, server);
                await using var peer = await OpenAsync(f);
                using var ui = new JourneyWindow(first);
                await ui.OpenAsync(a);
                var rows = ui.Rows.Items.OfType<ThreadRow>().Where(row => row.Thread != null).ToArray();
                Assert.HasCount(12, rows);
                var current = rows.Single(row => row.Thread!.Latest.RemoteId == "11");
                reading = current.Id;
                moved = rows.Single(row => row.Thread!.Latest.RemoteId == "5").Id;
                ui.Rows.SelectedItem = current;
                await ui.WaitAsync(() => ui.Browse.SelectedMessageId == reading && ui.Browse.BodyText?.Contains("Message 11") == true, "open");
                SelectAll(ui);
                await ui.WaitAsync(() => ui.Browse.BatchMessageCount == 12, "select");
                var archive = ui.Browse.Mailboxes.Single(b => b.Role == MailboxRole.Archive);
                await peer.MoveMessageAsync(a, moved, archive.Id);
                var live = server.Snapshot("INBOX");
                server.Replace(live with { Messages = live.Messages.Where(m => m.Uid != 6).ToArray() });
                await peer.SyncNowAsync(a);
                await ui.View.RefreshAfterAccountWorkAsync();
                Assert.AreEqual(10, ui.Browse.BatchMessageCount);
                Assert.AreEqual(reading, ui.Browse.SelectedMessageId);
                var selected = ui.Rows.Items.OfType<ThreadRow>()
                    .Where(row => row.Thread != null).Select(row => row.Thread!.Latest).ToArray();
                var stop = server.Schedule.At(Op.Store, stopAt, Reply.Disconnect, hold: true);
                ui.Press("BatchStar");
                try
                {
                    await stop.Arrived.WaitAsync(TimeSpan.FromSeconds(15));
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        peer.MoveMessageAsync(a, selected.Last().Id, archive.Id));
                    ui.Press("BatchCancel");
                    await ui.WaitAsync(() => !ui.Browse.BatchRunning, "cancel");
                }
                finally { stop.Release(); }
                Assert.AreEqual(new BatchResult(stopAt - 1, 0, 1, 10 - stopAt, 0), ui.Browse.LastBatchResult);
                Assert.AreEqual(10 - stopAt, ui.Browse.BatchMessageCount);
                Assert.AreEqual(1, server.Moves);
                Assert.AreEqual(stopAt - 1, server.Stores);
                var ids = (await first.ListUnifiedInboxAsync()).Where(m => m.IsFlagged).ToArray();
                Assert.HasCount(stopAt, ids);
                committed = ids.Select(m => int.Parse(m.RemoteId)).Order().ToArray();
                CollectionAssert.AreEqual(selected.Take(stopAt).Select(m => int.Parse(m.RemoteId)).Order().ToArray(), committed);
                evidence.Frame(ui, "cancelled");
                if (stopAt == 3) ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                else ui.Press("BatchModeButton");
                await ui.WaitAsync(() => !ui.Browse.BatchActive, "normal mode");
                Assert.AreEqual(reading, ui.Browse.SelectedMessageId);
                Assert.AreEqual(reading, (ui.Rows.SelectedItem as ThreadRow)?.Id);
                Assert.IsTrue(ui.Rows.IsKeyboardFocusWithin, "Exit returns focus to the list.");
                StringAssert.Contains(ui.Browse.BodyText, "Message 11");
                evidence.Frame(ui, "reading");
                SelectAll(ui);
                Assert.AreEqual(10, ui.Browse.BatchMessageCount);
                await ui.CloseAndPersistAsync();
            }
            await using var reopened = await OpenAsync(f);
            var shell = new BrowseShell(reopened);
            await shell.LoadAccountsAsync();
            await shell.RestoreBrowseAsync();
            Assert.IsFalse(shell.BatchActive);
            Assert.AreEqual(reading, shell.SelectedMessageId);
            Assert.AreEqual(1, (await reopened.GetPendingFlagIdsAsync(a)).Count);
            await reopened.SyncNowAsync(a);
            await shell.RefreshAfterAccountWorkAsync();
            Assert.AreEqual(0, (await reopened.GetPendingFlagIdsAsync(a)).Count);
            Assert.AreEqual(reading, shell.SelectedMessageId);
            var actual = server.Snapshot("INBOX").Messages.Where(m => m.IsFlagged).Select(m => (int)m.Uid).Order().ToArray();
            CollectionAssert.AreEqual(committed, actual);
            Assert.AreEqual(1, server.Moves);
            Assert.AreEqual(stopAt, server.Stores);
            var destination = (await reopened.ListMailboxesAsync(a)).Single(b => b.Role == MailboxRole.Archive);
            Assert.AreEqual(moved, (await reopened.ListMessagesAsync(a, destination.Id)).Single().Id);
            Assert.HasCount(10, await reopened.ListUnifiedInboxAsync());
            evidence.Write("result", new { stopAt, committed, actual, server.Stores, server.Moves, reading });
        });

    private static LoopbackImapServer Pair(bool flagNeighbor = false)
    {
        var server = Start(1);
        var inbox = server.Snapshot("INBOX");
        server.Replace(inbox with
        {
            Messages = inbox.Messages.Select(m => m with { IsRead = true, IsFlagged = flagNeighbor && m.Uid == 101 }).ToArray(),
        });
        return server;
    }

    private static async Task<Guid> ReadHitAsync(JourneyWindow ui, Guid account)
    {
        await ui.OpenAsync(account);
        var box = ui.Get<TextBox>("MessageSearchBox");
        box.Focus();
        box.Text = "subject:Needle";
        await ui.WaitAsync(() => ui.Browse.SearchQuery == "subject:Needle" && ui.Browse.CanBeginBatch, "hit");
        var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
        var id = row.Thread!.Messages.Single(m => m.RemoteId == "1").Id;
        ui.Rows.Focus();
        ui.Rows.SelectedItem = row;
        await ui.WaitAsync(() => ui.Browse.SelectedMessageId == id && ui.Browse.Conversation.Count == 2, "reader");
        return id;
    }

    [TestMethod]
    [DataRow("keyboard")]
    [DataRow("menu")]
    [DataRow("card")]
    [DataRow("neighbor")]
    public Task Commands_apply_only_to_the_messages_named_by_the_filter(string route) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var server = Pair(route == "neighbor");
            await using var app = await OpenAsync(f);
            var a = await AddAsync(app, server);
            using var ui = new JourneyWindow(app);
            var selected = await ReadHitAsync(ui, a);
            var evidence = new JourneyEvidence("batch-command-" + route);
            if (route == "keyboard")
            {
                ui.Rows.Focus();
                ui.Window.KeyPressQwerty(PhysicalKey.G, RawInputModifiers.Control | RawInputModifiers.Shift);
            }
            else
            {
                Control control = route == "card"
                    ? ui.Get<ContentControl>("SelectedConversationHost").GetVisualDescendants()
                        .OfType<Border>().Single(c => c.ContextMenu != null)
                    : ui.Rows;
                var menu = control.ContextMenu!;
                control.RaiseEvent(new ContextRequestedEventArgs());
                Assert.IsTrue(menu.IsOpen, "Context menu for " + route);
                var flag = menu.Items.OfType<MenuItem>().Single(i => i.Tag is ObjectMenuVerb.ToggleFlag);
                Assert.AreEqual("Flag", flag.Header);
                flag.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
            }
            await ui.WaitAsync(() => ui.Browse.Threads.Single().Messages.Single(m => m.Id == selected).IsFlagged, "star");
            var messages = server.Snapshot("INBOX").Messages;
            Assert.IsTrue(messages[0].IsFlagged);
            Assert.AreEqual(route == "neighbor", messages[1].IsFlagged);
            Assert.AreEqual(1, server.Stores);
            Assert.AreEqual(selected, ui.Browse.SelectedMessageId);
            evidence.Write("route", new { route, selected, server.Stores, neighbor = messages[1].IsFlagged });
        });

    [TestMethod]
    [DataRow("archive")]
    [DataRow("copy")]
    [DataRow("unread")]
    [DataRow("delete")]
    public async Task A_partial_match_cannot_expand_to_a_nonmatching_neighbor(string command)
    {
        using var f = new DesktopAppFixture();
        await using var server = Pair();
        await using var app = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(b => b.Role == MailboxRole.Inbox).Id);
        await shell.SearchAsync("subject:Needle");
        await shell.OpenListedThreadAsync(shell.Threads.Single().Latest.Id);
        var archive = shell.Mailboxes.Single(b => b.Role == MailboxRole.Archive);
        await (command switch
        {
            "archive" => shell.MoveSelectedToArchiveAsync(),
            "copy" => shell.CopySelectedToMailboxAsync(archive.Id),
            "unread" => shell.MarkSelectedUnreadAsync(),
            "delete" => shell.PermanentlyDeleteSelectedAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        });
        Assert.AreEqual(1, server.Stores + server.Moves + server.Copies);
        var left = server.Snapshot("INBOX").Messages;
        Assert.IsTrue(left.Single(m => m.Uid == 101).IsRead);
        Assert.HasCount(command is "archive" or "delete" ? 1 : 2, left);
        Assert.HasCount(command is "archive" or "copy" ? 1 : 0, server.Snapshot("Archive").Messages);
    }

    [TestMethod]
    [DataRow("star")]
    [DataRow("unread")]
    public async Task The_old_window_does_not_follow_flags_out_of_the_listed_scope(string command)
    {
        using var f = new DesktopAppFixture();
        await using var server = Pair();
        await using var app = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(b => b.Role == MailboxRole.Inbox).Id);
        await shell.SearchAsync("subject:Needle");
        await shell.OpenListedThreadAsync(shell.Threads.Single().Latest.Id);
        await using var peer = await OpenAsync(f);
        var message = shell.SelectedMessageId!.Value;
        await peer.MoveToArchiveAsync(a, message);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => command == "star"
            ? shell.ToggleSelectedFlagAsync() : shell.MarkSelectedUnreadAsync());
        StringAssert.Contains(error.Message, "Sync");
        Assert.AreEqual(0, server.Stores);
        Assert.IsTrue(server.Snapshot("Archive").Messages.Single().IsRead);
        Assert.IsFalse(server.Snapshot("Archive").Messages.Single().IsFlagged);
    }

    [TestMethod]
    [DataRow("hit")]
    [DataRow("thread")]
    public async Task Opening_the_only_unread_hit_does_not_mark_its_newer_neighbor_read(string route)
    {
        using var f = new DesktopAppFixture();
        await using var server = Start(1);
        await using var app = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(b => b.Role == MailboxRole.Inbox).Id);
        await shell.SearchAsync("is:unread subject:Needle");
        var row = shell.Threads.Single();
        var root = row.Messages.Single(m => m.RemoteId == "1").Id;
        if (route == "hit") await shell.OpenSearchHitAsync(root);
        else await shell.OpenListedThreadAsync(row.Latest.Id);
        Assert.AreEqual(root, shell.SelectedMessageId);
        Assert.IsEmpty(shell.Threads);
        Assert.AreEqual("Message 1", shell.BodyText?.Trim());
        var pending = await app.GetPendingFlagIdsAsync(a);
        CollectionAssert.AreEqual(new[] { root }, pending.ToArray());
        await app.SyncNowAsync(a);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.IsFalse(server.Snapshot("INBOX").Messages[1].IsRead);
        Assert.AreEqual(1, server.Stores);
        await shell.MarkSelectedUnreadAsync();
        Assert.AreEqual(2, server.Stores);
        Assert.IsTrue(server.Snapshot("INBOX").Messages.All(m => !m.IsRead));
        Assert.AreEqual(root, shell.SearchOpenMessageId(shell.Threads.Single()));
    }

    [TestMethod]
    public Task Batch_focus_outside_the_list_cannot_activate_a_destructive_single_thread_shortcut() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var server = Pair();
            await using var app = await OpenAsync(f);
            var a = await AddAsync(app, server);
            using var ui = new JourneyWindow(app);
            var id = await ReadHitAsync(ui, a);
            SelectAll(ui);
            Assert.AreEqual(1, ui.Browse.BatchMessageCount);
            var button = ui.Get<Button>("BatchRead");
            Assert.IsTrue(button.Focus());
            ui.Window.KeyPressQwerty(PhysicalKey.G, RawInputModifiers.Control | RawInputModifiers.Shift);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(ui.Window.UpdateLayout,
                Avalonia.Threading.DispatcherPriority.Background);
            Assert.IsEmpty(await app.GetPendingFlagIdsAsync(a));
            Assert.IsFalse((await app.ListUnifiedInboxAsync()).Any(m => m.IsFlagged));
            Assert.AreEqual(0, server.Stores);
            Assert.AreEqual(id, ui.Browse.SelectedMessageId);
            Assert.IsTrue(ui.Browse.BatchActive);
        });
}
