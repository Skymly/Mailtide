using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class MailboxConfirmationTests
{
    [TestMethod]
    [DataRow("pointer")]
    [DataRow("empty")]
    [DataRow("refused")]
    [DataRow("menu")]
    [DataRow("keyboard")]
    [DataRow("changed")]
    [DataRow("cancel")]
    public Task A_delete_confirmation_is_for_the_target_at_invocation_only(string mode) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            bool empty = mode is "empty" or "refused";
            f.Imap.SeedMailboxes(new("INBOX", "INBOX", MailboxRole.Inbox),
                new("First", "First", empty ? MailboxRole.Trash : null), new("Second", "Second", null));
            if (empty)
                f.Imap.SeedMessages("First", new RemoteMessage("1", "Trash", "sample@example.invalid",
                    DateTimeOffset.UnixEpoch, true, "test"));
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(new("Work", "work@example.invalid", "imap.example.invalid",
                993, "smtp.example.invalid", 465, "synthetic"))).Id;
            await app.SyncNowAsync(a);
            var boxes = (await app.ListMailboxesAsync(a)).ToDictionary(b => b.Name, b => b.Id);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            var tree = ui.Get<TreeView>("NavTree");
            DockPanel? Row(string name) => tree.GetVisualDescendants().OfType<DockPanel>().FirstOrDefault(c =>
                c.ContextMenu != null && c.DataContext is ShellNavItem row && row.MailboxId == boxes[name]);
            tree.GetVisualDescendants().OfType<TreeViewItem>().Single(c =>
                c.DataContext is ShellNavItem { Kind: ShellNavKind.Account }).IsExpanded = true;
            await ui.WaitAsync(() => Row("First") is { IsEffectivelyVisible: true }, "mailbox tree");
            tree.SelectedItem = Row("First")!.DataContext;
            await ui.WaitAsync(() => ui.Browse.SelectedMailboxId == boxes["First"], "menu source");
            var first = Row("First")!;
            var menu = first.ContextMenu!;
            var title = first.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "First");
            string? opening = null;
            menu.Opening += (_, e) => opening = $"cancel={e.Cancel}, menu={menu.DataContext?.GetType().Name}, target={menu.PlacementTarget?.GetType().Name}";
            if (mode == "pointer")
            {
                var where = title.TranslatePoint(new Point(8, title.Bounds.Height / 2), ui.Window)!.Value;
                await ui.WaitAsync(() => ui.Window.InputHitTest(where) is Control { DataContext: ShellNavItem item }
                    && item.MailboxId == boxes["First"], "hit test");
                ui.Window.MouseMove(where);
                ui.Window.MouseDown(where, MouseButton.Right);
                ui.Window.MouseUp(where, MouseButton.Right);
            }
            else title.RaiseEvent(new ContextRequestedEventArgs());
            ui.Window.UpdateLayout();
            Assert.IsTrue(menu.IsOpen, "Context requested on live title. " + opening);
            if (mode == "keyboard")
            {
                menu.Close();
                tree.SelectedItem = Row("Second")!.DataContext;
                await ui.WaitAsync(() => ui.Browse.SelectedMailboxId == boxes["Second"], "keyboard destination");
                var row = Row("Second")!;
                row.GetVisualAncestors().OfType<TreeViewItem>().First().Focus();
                ui.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            }
            else
            {
                var delete = menu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == (empty ? "Empty Trash" : "Delete Mailbox"));
                delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
            }

            var confirm = empty ? "Empty Trash" : "Delete";
            Button? ButtonNamed(string label) => ui.Window.GetVisualDescendants().OfType<Button>().LastOrDefault(b =>
                b.Content?.ToString() == label && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
            for (int i = 0; i < 40 && ButtonNamed(confirm) == null; i++)
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(ui.Window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            Assert.IsNotNull(ButtonNamed(confirm), "Confirmation " + ui.Status);
            var expected = mode == "keyboard" ? "Second" : "First";
            Assert.AreEqual(boxes[expected], ui.Browse.SelectedMailboxId);
            if (mode == "changed") await ui.Browse.SelectMailboxAsync(boxes["Second"]);
            if (mode == "refused") f.Imap.FailWith = new ImapProtocolException("synthetic-remote-detail");
            JourneyWindow.Press(ButtonNamed(mode == "cancel" ? "Cancel" : confirm)!);
            await ui.WaitAsync(() => ButtonNamed(confirm) == null, "dismissed");
            if (empty)
            {
                await ui.WaitAsync(() => ui.Browse.Messages.Count == 0 || !string.IsNullOrWhiteSpace(ui.Status), "empty result");
                var count = mode == "empty" ? 0 : 1;
                Assert.HasCount(count, await app.ListMessagesAsync(a, boxes["First"]));
                if (mode == "refused")
                {
                    StringAssert.Contains(ui.Status!, "Sync");
                    Assert.DoesNotContain("synthetic-remote-detail", ui.Status!);
                }
                return;
            }
            if (mode != "cancel")
                await ui.WaitAsync(() => ui.Browse.SelectedMailboxId == null || !string.IsNullOrWhiteSpace(ui.Status), "decision");
            var retained = (await app.ListMailboxesAsync(a)).Select(b => b.Name).ToArray();
            if (mode == "changed")
            {
                Assert.AreEqual(boxes["Second"], ui.Browse.SelectedMailboxId);
                StringAssert.Contains(ui.Status!, "changed");
            }
            if (mode is "changed" or "cancel") CollectionAssert.AreEquivalent(boxes.Keys.ToArray(), retained);
            else CollectionAssert.AreEquivalent(boxes.Keys.Where(key => key != expected).ToArray(), retained);
        });
}
