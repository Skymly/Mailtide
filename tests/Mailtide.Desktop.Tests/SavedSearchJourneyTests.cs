using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.BatchScopeTests;
using static Mailtide.Desktop.Tests.SavedSearchViewTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class SavedSearchJourneyTests
{
    private const string A = "alpha@example.invalid", B = "bravo@example.invalid";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static SeededImapMessage Letter(string owner, uint uid, bool hit = true, uint? root = null) =>
        new(uid, $"{(hit ? "Report" : "Different")} {uid}", "Ada <ada@example.invalid>",
            DateTimeOffset.UnixEpoch.AddMinutes(uid), hit, $"{(hit ? "中文" : "Reply")} {owner} {uid}",
            [new("same.txt", "text/plain", [(byte)owner[0], (byte)uid])])
        {
            InternetMessageId = $"<shared-{uid}@host.invalid>",
            ReferencesHeader = root is null ? null : $"<shared-{root}@host.invalid>",
        };

    private static LoopbackImapServer Server(string owner) => LoopbackImapServer.Start(
        [new("INBOX", ["Inbox"], [Letter(owner, 20)]) { UidValidity = 11 },
            new("Lab", [], [Letter(owner, 1), Letter(owner, 2, false, 1)]) { UidValidity = 21 },
            new("Archive", ["Archive"], []) { UidValidity = 31 }], owner, "synthetic");

    [TestMethod]
    public async Task Local_IMAP_MIME_fixture_preserves_Chinese_and_each_attachment()
    {
        using var f = new DesktopAppFixture();
        await using var server = Server(A);
        await using var app = await OpenAsync(f);
        var owner = await AddAsync(app, server, A);
        var lab = (await app.ListMailboxesAsync(owner)).Single(m => m.Path == "Lab");
        var hit = (await app.ListMessagesAsync(owner, lab.Id)).Single(m => m.RemoteId == "1");
        Assert.AreEqual($"中文 {A} 1", (await app.GetMessageBodyAsync(owner, hit.Id))!.Trim());
        Assert.AreEqual(hit.Id, (await app.SearchMessagesAsync(owner, lab.Id, Query)).Single().Id);
        var file = (await app.ListAttachmentsAsync(owner, hit.Id)).Single();
        var bytes = await app.OpenAttachmentAsync(owner, file.Id);
        Assert.IsNotNull(bytes);
        CollectionAssert.AreEqual(new byte[] { (byte)'a', 1 }, bytes.Content);
    }

    [TestMethod]
    [DataRow(false, "remove")]
    [DataRow(true, "replace")]
    [DataRow(false, "during")]
    [DataRow(true, "during")]
    public async Task A_saved_search_changed_by_a_peer_revokes_pending_batch_authority(bool archive, string change)
    {
        using var f = new DesktopAppFixture();
        await using var server = Start(3);
        await using var app = await OpenAsync(f);
        await using var peer = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var inbox = (await app.ListMailboxesAsync(a)).Single(m => m.Role == MailboxRole.Inbox);
        var saved = await app.SaveSearchAsync(a, inbox.Id, Name, "subject:Needle");
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.ShowUnifiedInboxAsync();
        await shell.RunSavedSearchAsync(saved);
        Assert.IsTrue(shell.BeginBatch());
        shell.SelectBatchThreads(shell.Threads.Select(t => t.Latest.Id));
        Assert.AreEqual(3, shell.BatchMessageCount);
        var which = archive ? BatchAction.Archive : BatchAction.Star;
        if (change == "during")
        {
            var stop = server.Schedule.At(archive ? Op.Move : Op.Store, 1, hold: true);
            var running = shell.ApplyBatchAsync(which);
            try
            {
                await stop.Arrived.WaitAsync(Limit);
                await peer.UpdateSavedSearchAsync(saved, "subject:Neighbor").WaitAsync(Limit);
            }
            finally { stop.Release(); }
            await running.WaitAsync(Limit);
        }
        else
        {
            if (change == "remove") await peer.DeleteSavedSearchAsync(saved);
            else await peer.UpdateSavedSearchAsync(saved, "subject:Neighbor");
            await shell.ApplyBatchAsync(which);
        }
        int expected = change == "during" ? 1 : 0;
        int flags = server.Snapshot("INBOX").Messages.Count(m => m.IsFlagged);
        int moved = server.Snapshot("Archive").Messages.Count;
        new JourneyEvidence($"revoked-{archive}-{change}").Write("server",
            new { archive, change, server.Stores, server.Moves, flags, moved, shell.BatchActive, shell.SavedSearchNotice });
        Assert.AreEqual(expected, server.Stores + server.Moves);
        Assert.AreEqual(archive ? expected : 0, moved);
        Assert.AreEqual(archive ? 0 : expected, flags);
        Assert.IsTrue(server.Snapshot("INBOX").Messages.Where(m => m.Uid > 100).All(m => !m.IsFlagged));
        Assert.IsFalse(shell.BatchActive);
        Assert.IsFalse(shell.CanBeginBatch);
        Assert.Contains($"{expected} succeeded", shell.SavedSearchNotice!);
        Assert.Contains($"{3 - expected} skipped", shell.SavedSearchNotice!);
        Assert.IsEmpty(shell.Messages);
        Assert.Contains("unavailable", shell.SavedSearchNotice!);
    }

    [TestMethod]
    public async Task Revocation_during_the_archive_preflight_prevents_the_first_move()
    {
        using var f = new DesktopAppFixture();
        await using var server = Start(1);
        await using var app = await OpenAsync(f);
        var a = await AddAsync(app, server);
        var inbox = (await app.ListMailboxesAsync(a)).Single(m => m.Role == MailboxRole.Inbox);
        var item = await app.SaveSearchAsync(a, inbox.Id, Name, "subject:Needle");
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.RunSavedSearchAsync(item);
        Assert.IsTrue(shell.BeginBatch());
        shell.SelectBatchThreads(shell.Threads.Select(t => t.Latest.Id));
        await using var peer = await OpenAsync(f);
        var check = server.Schedule.At(Op.List, 1, hold: true);
        var work = shell.ApplyBatchAsync(BatchAction.Archive);
        try
        {
            await check.Arrived.WaitAsync(Limit);
            await peer.DeleteSavedSearchAsync(item).WaitAsync(Limit);
        }
        finally { check.Release(); }
        await work.WaitAsync(Limit);
        Assert.AreEqual(0, server.Moves);
        Assert.IsEmpty(server.Snapshot("Archive").Messages);
        Assert.IsFalse(shell.BatchActive);
        Assert.IsFalse(shell.CanBeginBatch);
        Assert.Contains("unavailable", shell.SavedSearchNotice!);
    }

    private static bool CanPointTo(Control element)
    {
        if (TopLevel.GetTopLevel(element) is not { } surface || !element.IsEffectivelyVisible) return false;
        surface.UpdateLayout();
        var center = new Point(element.Bounds.Width / 2, element.Bounds.Height / 2);
        if (element.TranslatePoint(center, surface) is not { } pos) return false;
        var hit = surface.InputHitTest(pos) as Control;
        return hit == element || hit?.GetVisualAncestors().Contains(element) == true;
    }

    private static void Click(Control element)
    {
        var surface = TopLevel.GetTopLevel(element)!;
        Assert.IsTrue(element.IsEffectivelyEnabled && element.IsEffectivelyVisible, element.Name);
        element.BringIntoView();
        surface.UpdateLayout();
        var pos = element.TranslatePoint(new Point(element.Bounds.Width / 2, element.Bounds.Height / 2), surface)!.Value;
        var hit = surface.InputHitTest(pos) as Control;
        Assert.IsTrue(hit == element || hit?.GetVisualAncestors().Contains(element) == true,
            $"Expected {element.Name} {element.GetType().Name}, hit {hit?.Name} {hit?.GetType().Name}");
        surface.MouseMove(pos);
        surface.MouseDown(pos, MouseButton.Left);
        surface.MouseUp(pos, MouseButton.Left);
    }

    private static void KeyStroke(JourneyWindow ui, Key key, PhysicalKey physical)
        => ui.Window.KeyPress(key, RawInputModifiers.None, physical, null);

    private static void TabTo(JourneyWindow ui, Control target)
    {
        var path = new List<string>();
        while (!target.IsFocused)
        {
            var focused = ui.Window.FocusManager?.GetFocusedElement() as Control;
            string entry = $"{focused?.Name}({focused?.GetType().Name})";
            if (focused is null || path.Contains(entry) && focused.Name != null)
                Assert.Fail($"Cannot reach {target.Name} from {string.Join(" > ", path)} > {entry}");
            path.Add(entry);
            // The bound protects the test against a loop through unnamed controls.
            Assert.IsLessThan(60, path.Count, string.Join(" > ", path));
            KeyStroke(ui, Key.Tab, PhysicalKey.Tab);
        }
    }

    private static void Activate(JourneyWindow ui, Control target, bool keys)
    {
        if (!keys) Click(target);
        else
        {
            TabTo(ui, target);
            KeyStroke(ui, Key.Enter, PhysicalKey.Enter);
        }
    }

    private static async Task TriggerAsync(JourneyWindow ui, bool keys)
    {
        var saved = ui.Get<Button>("SavedSearchButton");
        if (keys)
        {
            ui.Rows.Focus();
            ui.Window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            Assert.IsTrue(ui.Get<TextBox>("MessageSearchBox").IsFocused);
        }
        Activate(ui, saved, keys);
        await ui.WaitAsync(() => Open(ui), "open manager");
    }

    private static async Task RunAsync(JourneyWindow ui, bool keys)
    {
        await TriggerAsync(ui, keys);
        var choices = Find<ComboBox>(ui, "SavedPicker");
        Assert.AreEqual(2, choices.ItemCount);
        if (keys)
        {
            Assert.IsTrue(choices.IsFocused);
            KeyStroke(ui, Key.Down, PhysicalKey.ArrowDown);
            if (choices.IsDropDownOpen) KeyStroke(ui, Key.Enter, PhysicalKey.Enter);
        }
        else
        {
            Click(choices);
            Assert.IsTrue(choices.IsDropDownOpen);
            await ui.WaitAsync(() => choices.ContainerFromIndex(1) is { IsEffectivelyVisible: true }, "show saved entry");
            Click(choices.ContainerFromIndex(1)!);
        }
        Assert.AreEqual(1, choices.SelectedIndex);
        Assert.AreEqual(Name, Find<TextBox>(ui, "SavedName").Text);
        Assert.AreEqual(Query, Find<TextBox>(ui, "SavedQuery").Text);
        Activate(ui, Find<Button>(ui, "RunSearch"), keys);
        await ui.WaitAsync(() => !Open(ui) && ui.Editor.IsEnabled && ui.Get<Control>("SavedScope").IsVisible,
            "execute saved entry");
    }

    private static async Task BackAsync(JourneyWindow ui, bool keys, Guid expected, Guid previous)
    {
        if (keys)
        {
            ui.Window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            Assert.IsTrue(ui.Get<TextBox>("MessageSearchBox").IsFocused);
            Escape(ui);
        }
        else Click(ui.Get<Button>("LeaveSavedSearch"));
        await ui.WaitAsync(() => ui.Browse.SelectedMailboxId == expected && !ui.Get<Control>("SavedScope").IsVisible,
            "return");
        Assert.AreEqual(previous, ui.Browse.SelectedMessageId);
        Assert.AreEqual(ui.Browse.SelectedAccountId, ui.Compose.SelectedAccountId);
        Assert.IsEmpty(ui.Browse.SearchQuery);
        Assert.Contains(B, ui.Browse.BodyText!);
    }

    private static async Task OpenHitAsync(JourneyWindow ui, bool keys, string uid)
    {
        var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage?.RemoteId == uid);
        var container = ui.Rows.ContainerFromIndex(ui.Rows.Items.IndexOf(row))!;
        if (keys)
        {
            Assert.IsTrue(ui.Rows.IsKeyboardFocusWithin);
            KeyStroke(ui, Key.Down, PhysicalKey.ArrowDown);
        }
        else Click(container);
        Assert.AreEqual(row.Id, (ui.Rows.SelectedItem as ThreadRow)?.Id, $"Move to row {uid}");
        await ui.WaitAsync(() => ui.Browse.SelectedMessageId == row.OpenMessage!.Id && ui.Editor.IsEnabled,
            $"select hit {uid}");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Offline_saved_search_recomputes_without_expanding_a_selection_and_returns_to_its_origin(bool keys) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var first = Server(A);
            await using var second = Server(B);
            var evidence = new JourneyEvidence("search-journey-" + (keys ? "keys" : "pointer"));
            Guid a, b, hit, previous;
            SavedSearch saved;
            MailboxInfo lab, origin, foreign;
            await using (var setup = await OpenAsync(f))
            {
                a = await AddAsync(setup, first, A);
                b = await AddAsync(setup, second, B);
                lab = (await setup.ListMailboxesAsync(a)).Single(m => m.Path == "Lab");
                var boxes = await setup.ListMailboxesAsync(b);
                foreign = boxes.Single(m => m.Path == "Lab");
                origin = boxes.Single(m => m.Role == MailboxRole.Inbox);
                hit = (await setup.ListMessagesAsync(a, lab.Id)).Single(m => m.RemoteId == "1").Id;
                previous = (await setup.ListMessagesAsync(b, origin.Id)).Single().Id;
                using var ui = new JourneyWindow(setup);
                await ui.OpenAsync(a);
                var tree = ui.Get<TreeView>("NavTree");
                tree.GetVisualDescendants().OfType<TreeViewItem>().Single(n =>
                    n.DataContext is ShellNavItem { Kind: ShellNavKind.Account } account && account.AccountId == a).IsExpanded = true;
                await ui.WaitAsync(() => tree.GetVisualDescendants().OfType<TreeViewItem>()
                    .Any(n => n.DataContext is ShellNavItem item && item.MailboxId == lab.Id), "Lab visible");
                var labNode = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(n =>
                    n.DataContext is ShellNavItem item && item.MailboxId == lab.Id);
                if (keys) tree.SelectedItem = labNode.DataContext;
                else
                {
                    var header = labNode.GetVisualDescendants().OfType<Control>().First(n => n.Name == "PART_HeaderPresenter");
                    await ui.WaitAsync(() => CanPointTo(header), "Lab hit test after expansion");
                    Click(header);
                }
                await ui.WaitAsync(() => ui.Browse.SelectedMailboxId == lab.Id && ui.Editor.IsEnabled, "Lab selected");
                var input = ui.Get<TextBox>("MessageSearchBox");
                if (keys)
                {
                    ui.Rows.Focus();
                    ui.Window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
                }
                else Click(input);
                Assert.IsTrue(input.IsFocused);
                ui.Window.KeyTextInput(Query);
                await ui.WaitAsync(() => ui.Browse.SearchQuery == Query, "manual query");
                Assert.AreEqual(hit, ui.Browse.Messages.Single().Id);
                await TriggerAsync(ui, keys);
                Assert.Contains(A, Find<ComboBox>(ui, "SavedMailbox").SelectedItem!.ToString()!);
                Assert.Contains("Lab", Find<ComboBox>(ui, "SavedMailbox").SelectedItem!.ToString()!);
                var title = Find<TextBox>(ui, "SavedName");
                if (keys) TabTo(ui, title);
                else Click(title);
                ui.Window.KeyTextInput(Name);
                Activate(ui, Find<Button>(ui, "SaveSearch"), keys);
                await ui.WaitAsync(() => Find<Button>(ui, "RunSearch").IsEffectivelyVisible
                    && Find<Button>(ui, "RunSearch").IsEffectivelyEnabled, "named");
                saved = (await setup.ListSavedSearchesAsync(a)).Items.Single();
                Assert.AreEqual(Name, saved.Name);
                Assert.AreEqual(Query, saved.Query);
                Assert.AreEqual(lab.Id, saved.MailboxId);
                evidence.Frame(ui, "saved");
                if (keys) Escape(ui);
                else Click(Find<Button>(ui, "CloseSearch"));
                await ui.WaitAsync(() => !Open(ui), "exit");
                await ui.CloseAndPersistAsync();
            }

            await using (var offline = await OpenAsync(f))
            {
                var before = (first.Commands, second.Commands);
                var reads = 0;
                f.SecureStorage.BeforeRead = (_, _) =>
                {
                    Interlocked.Increment(ref reads);
                    throw new IOException("offline");
                };
                using var ui = new JourneyWindow(offline);
                try
                {
                    await ui.OpenAsync(b);
                    ui.Rows.SelectedItem = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage?.Id == previous);
                    await ui.WaitAsync(() => ui.Browse.SelectedMessageId == previous && ui.Editor.IsEnabled, "origin");
                    await RunAsync(ui, keys);
                    await OpenHitAsync(ui, keys, "1");
                    Assert.AreEqual(a, ui.Compose.SelectedAccountId);
                    Assert.AreEqual(lab.Id, ui.Browse.SelectedMailboxId);
                    Assert.AreEqual(hit, ui.Browse.SelectedMessageId);
                    Assert.HasCount(2, ui.Browse.Conversation);
                    Assert.Contains($"中文 {A} 1", ui.Browse.BodyText!);
                    var file = (await offline.ListAttachmentsAsync(a, hit)).Single();
                    var bytes = await offline.OpenAttachmentAsync(a, file.Id);
                    Assert.IsNotNull(bytes);
                    CollectionAssert.AreEqual(new byte[] { (byte)'a', 1 }, bytes.Content);
                    evidence.Frame(ui, "reader");
                    await BackAsync(ui, keys, origin.Id, previous);
                    evidence.Frame(ui, "returned");
                    var after = (first.Commands, second.Commands);
                    Assert.AreEqual(before, after);
                    Assert.AreEqual(0, reads);
                    f.SecureStorage.BeforeRead = null;

                    await RunAsync(ui, keys);
                    if (keys) ui.Window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
                    else
                    {
                        Click(ui.Get<Button>("BatchModeButton"));
                        Click(ui.Rows.ContainerFromIndex(ui.Rows.Items.IndexOf(
                            ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null)))!);
                    }
                    Assert.AreEqual(1, ui.Browse.BatchMessageCount);
                    var old = first.Snapshot("Lab");
                    first.Replace(old with
                    {
                        Messages = [.. old.Messages, Letter(A, 3, true, 1), Letter(A, 4)],
                        UidNext = 5
                    });
                    await offline.SyncNowAsync(a);
                    await ui.View.RefreshAfterAccountWorkAsync();
                    await ui.WaitAsync(() => ui.Browse.Threads.Count == 2, "refresh");
                    var ids = (await offline.RunSavedSearchAsync(saved)).Messages.Select(m => m.RemoteId).ToArray();
                    CollectionAssert.AreEqual(new[] { "4", "3", "1" }, ids);
                    CollectionAssert.AreEqual(new[] { "4", "3" },
                        ui.Browse.Threads.Select(t => ui.Browse.MatchingSearchMessage(t)?.RemoteId).ToArray());
                    Assert.AreEqual(1, ui.Browse.BatchMessageCount);
                    Assert.AreEqual(1, ui.Browse.BatchThreadCount);
                    var selection = ui.Get<TextBlock>("BatchCountText");
                    Assert.Contains("1 other match excluded", selection.Text!);
                    Assert.Contains("Report 1", selection.Text!);
                    evidence.Frame(ui, "new");
                    Click(ui.Get<Button>("BatchStar"));
                    await ui.WaitAsync(() => !ui.Browse.BatchRunning && ui.Browse.LastBatchResult != null, "star");
                    Assert.AreEqual(1, ui.Browse.LastBatchResult!.Succeeded);
                    Assert.AreEqual(1, first.Stores);
                    var contents = first.Snapshot("Lab").Messages;
                    Assert.AreEqual(1u, contents.Single(m => m.IsFlagged).Uid);
                    Assert.AreEqual(2u, contents.Single(m => !m.IsRead).Uid);
                    Assert.AreEqual(0, second.Stores);
                    evidence.Frame(ui, "starred");
                    var refreshed = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage?.RemoteId == "3");
                    Click(ui.Rows.ContainerFromIndex(ui.Rows.Items.IndexOf(refreshed))!);
                    Assert.AreEqual(2, ui.Browse.BatchMessageCount);
                    Assert.DoesNotContain("excluded", selection.Text!);
                    Click(ui.Rows.ContainerFromIndex(ui.Rows.Items.IndexOf(refreshed))!);
                    Assert.AreEqual(0, ui.Browse.BatchMessageCount);
                    Click(ui.Get<Button>("BatchModeButton"));
                    await OpenHitAsync(ui, keys, "4");
                    Assert.Contains($"中文 {A} 4", ui.Browse.BodyText!);
                    await OpenHitAsync(ui, keys, "3");
                    Assert.Contains($"中文 {A} 3", ui.Browse.BodyText!);
                    Assert.HasCount(3, ui.Browse.Conversation);
                    await BackAsync(ui, keys, origin.Id, previous);

                    var renamed = await offline.RenameMailboxAsync(lab, "Renamed");
                    Assert.AreEqual(lab.Id, renamed.Id);
                    await ui.View.RefreshAfterAccountWorkAsync();
                    await RunAsync(ui, keys);
                    Assert.Contains("Renamed", ui.Browse.SavedSearchNotice!);
                    Assert.AreEqual(lab.Id, ui.Browse.SelectedMailboxId);
                    Assert.HasCount(3, ui.Browse.Messages);
                    evidence.Frame(ui, "renamed");
                    ui.Window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
                    Assert.AreEqual(3, ui.Browse.BatchMessageCount);
                    await offline.DeleteMailboxAsync(renamed);
                    var recreated = await offline.CreateMailboxAsync(a, "Lab");
                    Assert.AreNotEqual(lab.Id, recreated.Id);
                    first.Replace(new("Lab", [], [Letter(A, 1)]) { UidValidity = 61 });
                    await offline.SyncNowAsync(a);
                    await ui.View.RefreshAfterAccountWorkAsync();
                    Assert.Contains("unavailable", ui.Browse.SavedSearchNotice!);
                    Assert.IsFalse(ui.Browse.BatchActive);
                    Assert.IsFalse(ui.Browse.CanBeginBatch);
                    Assert.IsEmpty(ui.Browse.Threads);
                    Assert.IsNull(ui.Compose.SelectedAccountId);
                    Assert.IsFalse(ui.Get<Button>("BatchModeButton").IsEffectivelyVisible);
                    evidence.Frame(ui, "removed");
                    await BackAsync(ui, keys, origin.Id, previous);
                    Assert.AreEqual(1, first.Stores);
                    Assert.AreEqual(0, second.Stores);
                    evidence.Write("result", new { keys, beforeA = before.Item1, beforeB = before.Item2,
                        afterA = after.Item1, afterB = after.Item2, reads, ids, starred = contents.Single(m => m.IsFlagged).Uid,
                        a, b, original = lab.Id, renamed = renamed.Id, recreated = recreated.Id, foreign = foreign.Id,
                        previous, ui.Browse.SelectedMessageId, ui.Browse.SelectedAccountId, first.Stores, others = second.Stores });
                    await ui.CloseAndPersistAsync();
                }
                catch
                {
                    if (ui.Window.IsVisible) evidence.Frame(ui, "failed");
                    throw;
                }
            }

            await using var reopened = await OpenAsync(f);
            Assert.AreEqual(saved, (await reopened.ListSavedSearchesAsync(a)).Items.Single());
            await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => reopened.RunSavedSearchAsync(saved));
            Assert.IsEmpty((await reopened.ListSavedSearchesAsync(b)).Items);
            var same = await reopened.ListMessagesAsync(b, foreign.Id);
            Assert.HasCount(2, same);
            Assert.IsTrue(same.All(m => !m.IsFlagged));
            var other = same.Single(m => m.RemoteId == "1");
            Assert.Contains(B, (await reopened.GetMessageBodyAsync(b, other.Id))!);
            var attachment = (await reopened.ListAttachmentsAsync(b, other.Id)).Single();
            var owned = await reopened.OpenAttachmentAsync(b, attachment.Id);
            Assert.IsNotNull(owned);
            CollectionAssert.AreEqual(new byte[] { (byte)'b', 1 }, owned.Content);
        });

    [TestMethod]
    [DataRow("sync")]
    [DataRow("nav")]
    [DataRow("commands")]
    [DataRow("chips")]
    [DataRow("type")]
    public Task Losing_the_scope_must_not_select_Unified_or_submit_another_accounts_queue(string check) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var first = Server(A);
            await using var second = Server(B);
            await using var app = await OpenAsync(f);
            var a = await AddAsync(app, first, A);
            var b = await AddAsync(app, second, B);
            var draft = await app.SaveDraftAsync(b, new(["dest@example.invalid"], "pending", "for B"));
            await app.SendAsync(b, draft.Id);
            var lab = (await app.ListMailboxesAsync(a)).Single(m => m.Path == "Lab");
            var saved = await app.SaveSearchAsync(a, lab.Id, Name, Query);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(b);
            await RunFirstAsync(ui, Query);
            await app.DeleteSavedSearchAsync(saved);
            await ui.View.RefreshAfterAccountWorkAsync();
            Assert.Contains("unavailable", ui.Browse.SavedSearchNotice!);
            var before = (first.Commands, second.Commands);
            if (check == "sync")
            {
                await ui.Browse.SyncCurrentScopeAsync();
                Assert.IsEmpty(f.Smtp.Submitted);
                Assert.AreEqual(before, (first.Commands, second.Commands));
                Assert.AreEqual(OutboxItemState.Queued, (await app.ListOutboxAsync(b)).Single().State);
            }
            else if (check == "chips")
            {
                foreach (var name in new[] { "UnreadFilterButton", "AttachmentFilterButton", "FlaggedFilterButton" })
                    Assert.IsFalse(ui.Get<Button>(name).IsEffectivelyEnabled, name);
                Assert.IsTrue(ui.Get<TextBox>("MessageSearchBox").IsReadOnly);
            }
            else if (check == "type")
            {
                await ui.Browse.SearchAsync("from:ada");
                Assert.Contains("unavailable", ui.Browse.SavedSearchNotice!);
                Assert.IsEmpty(ui.Browse.Threads);
                Assert.IsEmpty(ui.Browse.SearchQuery);
            }
            else if (check == "nav")
                Assert.IsNull(ui.Get<TreeView>("NavTree").SelectedItem);
            else
            {
                Assert.IsFalse(ui.Get<Control>("SyncButton").IsEffectivelyEnabled);
                Assert.IsFalse(ui.Get<Control>("ComposeButton").IsEffectivelyEnabled);
                Assert.IsNull(ui.Compose.SelectedAccountId);
            }
            await ui.NavigateAsync(a, ShellNavKind.Account);
            Assert.IsTrue(ui.Get<Control>("SyncButton").IsEffectivelyEnabled);
            Assert.IsTrue(ui.Get<Control>("ComposeButton").IsEffectivelyEnabled);
            await ui.Browse.SyncCurrentScopeAsync();
            Assert.IsTrue(ui.Get<Button>("UnreadFilterButton").IsEffectivelyEnabled);
            Assert.IsFalse(ui.Get<TextBox>("MessageSearchBox").IsReadOnly);
            Assert.IsGreaterThan(before.Item1, first.Commands);
            Assert.AreEqual(before.Item2, second.Commands);
            Assert.IsEmpty(f.Smtp.Submitted);
            await ui.NavigateAsync(b, ShellNavKind.Account);
            await ui.Browse.SyncCurrentScopeAsync();
            Assert.AreEqual("for B", f.Smtp.Submitted.Single().BodyText);
        });
}
