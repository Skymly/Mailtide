using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed partial class DraftConflictTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Local = "local text to keep";

    private sealed record Editor(DesktopAppFixture Fixture, MailtideApp App, MailtideApp Other, Guid Account,
        DraftInfo Original, ComposeOutboxShell Compose, MailShellView View, Window Window)
    {
        public T Get<T>(string name) where T : Control => View.FindControl<T>(name)
            ?? throw new AssertFailedException($"Missing control {name}.");

        public TextBox Body => Get<TextBox>("ComposeBodyBox");
        public Control Pane => Get<Control>("ComposeSurface");
        public Button Action(string name) => Get<Button>(name);
        public Control Conflict => Get<Control>("DraftConflictBar");
        public string Preview => Get<TextBlock>("DraftConflictPreview").Text!;
        public string Explanation => Get<TextBlock>("DraftConflictText").Text!;

        public async Task RespondAsync(string label)
        {
            Button? Find() => Window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Content as string == label && b.IsEffectivelyEnabled);
            await ShellHost.UntilAsync(() => Find() is not null);
            Click(Find()!);
            await ShellHost.UntilAsync(() => Pane.IsEnabled && Find() is null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }

        public async Task TrySendAsync()
        {
            Click(Action("SendDraftButton"));
            await ShellHost.UntilAsync(() => Pane.IsEnabled);
            Assert.IsTrue(Pane.IsVisible);
            Assert.IsTrue(Conflict.IsEffectivelyVisible);
            Assert.AreEqual(Local, Body.Text);
            Assert.IsEmpty(await Other.ListOutboxAsync(Account));
            Assert.IsEmpty(Fixture.Smtp.Submitted);
        }
    }

    private static Task ExerciseAsync(Func<Editor, Task> test, bool attachment = false, Type? host = null) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            await using var other = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var original = await app.SaveDraftAsync(a, new(["recipient@example.invalid"], "title", "original"));
            if (attachment) await app.AddDraftAttachmentAsync(a, original.Id, "same.bin", "application/octet-stream", [1,2]);
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            var editor = new Editor(f, app, other, a, original, compose, view, window);
            try
            {
                await compose.RememberLastFromAsync(a);
                await view.InitializeBrowseAsync();
                editor.Get<ComboBox>("DraftsCombo").SelectedIndex = 0;
                await ShellHost.UntilAsync(() => editor.Pane.IsVisible && editor.Body.Text == "original");
                editor.Body.Text = Local;
                await test(editor);
            }
            finally { window.Close(); }
        }, host);

    [TestMethod]
    [DataRow("edited")]
    [DataRow("file")]
    public async Task Reload_requires_confirming_the_previewed_version_and_keeps_focus_on_cancel(string change) =>
        await ExerciseAsync(async e =>
        {
            if (change == "edited")
                await e.Other.SaveDraftAsync(e.Account, new(["updated@example.invalid"], "new title", "remote"), e.Original.Id);
            else
            {
                var old = e.Compose.DraftAttachments.Single();
                await e.Other.RemoveDraftAttachmentAsync(e.Account, old.Id);
                await e.Other.AddDraftAttachmentAsync(e.Account, e.Original.Id, old.FileName, old.ContentType, [9]);
            }
            await e.TrySendAsync();
            StringAssert.Contains(e.Explanation, change == "edited" ? "Draft changed" : "Attachments changed");
            StringAssert.Contains(e.Preview, change == "edited" ? "remote" : "same.bin");
            if (change == "edited") StringAssert.Contains(e.Preview, "updated@example.invalid");
            await e.View.RefreshAfterAccountWorkAsync();
            Assert.IsTrue(e.Conflict.IsEffectivelyVisible);
            Assert.IsFalse(e.Action("SendDraftButton").IsEnabled);
            Click(e.Action("ContinueDraftButton"));
            await ShellHost.UntilAsync(() => e.Body.IsFocused);
            Assert.AreEqual(Local, e.Body.Text);
            Click(e.Action("ReloadDraftButton"));
            await e.RespondAsync("Cancel");
            Assert.IsTrue(e.Conflict.IsEffectivelyVisible);
            Assert.AreEqual(Local, e.Body.Text);
            Assert.IsTrue(e.Body.IsFocused);
            Click(e.Action("ReloadDraftButton"));
            await e.Other.SaveDraftAsync(e.Account, new(["final@example.invalid"], "changed again", "latest"), e.Original.Id);
            await e.RespondAsync("Reload now");
            Assert.AreEqual(Local, e.Body.Text);
            StringAssert.Contains(e.Preview, "latest");
            Click(e.Action("ReloadDraftButton"));
            await e.RespondAsync("Reload now");
            Assert.AreEqual("latest", e.Body.Text);
            Assert.AreEqual("final@example.invalid", e.Get<TextBox>("ComposeToBox").Text);
            Assert.IsTrue(e.Body.IsFocused);
            Assert.IsFalse(e.Conflict.IsVisible);
            Assert.IsTrue(e.Action("SendDraftButton").IsEnabled);
            if (change == "file")
                Assert.AreEqual((await e.Other.ListDraftAttachmentsAsync(e.Account, e.Original.Id)).Single().Id,
                    e.Compose.DraftAttachments.Single().Id);
            Assert.IsEmpty(await e.Other.ListOutboxAsync(e.Account));
        }, change == "file");

    [TestMethod]
    [DataRow("deleted")]
    [DataRow("removed")]
    [DataRow("missing")]
    [DataRow("modified")]
    public async Task Loss_is_explained_and_does_not_hide_or_redirect_local_text(string loss) =>
        await ExerciseAsync(async e =>
        {
            if (loss == "deleted") await e.Other.DiscardDraftAsync(e.Account, e.Original.Id);
            else if (loss == "removed") await e.Other.RemoveAccountAsync(e.Account);
            else
            {
                var file = Path.Combine(e.Fixture.AppDataDirectory, "accounts", e.Account.ToString(), "blobs",
                    e.Compose.DraftAttachments.Single().Id.ToString());
                if (loss == "missing") File.Delete(file);
                else File.WriteAllBytes(file, [9, 8]);
            }
            await e.TrySendAsync();
            StringAssert.Contains(e.Explanation, loss switch
            {
                "deleted" => "Draft deleted",
                "removed" => "Account removed",
                _ => "Attachment unavailable",
            });
            await e.View.RefreshAfterAccountWorkAsync();
            Assert.IsTrue(e.Conflict.IsEffectivelyVisible);
            Assert.IsTrue(e.Body.IsEffectivelyVisible);
            Assert.AreEqual(e.Account, e.Compose.SelectedAccountId);
            Assert.AreEqual(Local, e.Body.Text);
            e.Body.SelectAll();
            Assert.AreEqual(Local, e.Body.SelectedText);
            if (loss is "deleted" or "removed")
                Assert.IsFalse(e.Action("ReloadDraftButton").IsEffectivelyVisible);
            Click(e.Action("DiscardDraftButton"));
            await e.RespondAsync("Cancel");
            Assert.AreEqual(Local, e.Body.Text);
            Click(e.Action("DiscardDraftButton"));
            Assert.IsTrue(e.Window.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.IsEffectivelyVisible && t.Text == "Close local version?"));
            await e.RespondAsync("Discard");
            Assert.IsFalse(e.Pane.IsVisible);
            await using var reopened = await e.Fixture.OpenAppAsync();
            Assert.HasCount(loss is "deleted" or "removed" ? 0 : 1, await reopened.ListDraftsAsync(e.Account));
            Assert.IsEmpty(await reopened.ListOutboxAsync(e.Account));
        }, loss is "missing" or "modified");

    [TestMethod]
    public async Task Local_input_during_the_confirmed_read_is_never_replaced_by_its_late_result() =>
        await ExerciseAsync(async e =>
        {
            await e.Other.SaveDraftAsync(e.Account, new([], "new", "remote"), e.Original.Id);
            await e.TrySendAsync();
            Click(e.Action("ReloadDraftButton"));
            var gate = Writer(e.App);
            await gate.WaitAsync();
            try
            {
                var confirm = e.Window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && b.Content as string == "Reload now");
                Click(confirm);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.IsFalse(e.Pane.IsEnabled);
                e.Body.Text = "later input";
            }
            finally { gate.Release(); }
            await ShellHost.UntilAsync(() => e.Pane.IsEnabled);
            Assert.AreEqual("later input", e.Body.Text);
            Assert.IsTrue(e.Conflict.IsEffectivelyVisible);
            Assert.AreEqual("remote", (await e.Other.ListDraftsAsync(e.Account)).Single().BodyText);
        });

    [TestMethod]
    public async Task Keep_editing_permits_plain_text_paste_without_granting_attachment_access() =>
        await ExerciseAsync(async e =>
        {
            await e.Other.SaveDraftAsync(e.Account, new([], "new", "remote"), e.Original.Id);
            await e.TrySendAsync();
            Click(e.Action("ContinueDraftButton"));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            e.Body.SelectAll();
            await e.Window.Clipboard!.SetTextAsync("pasted");
            e.Body.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.V, KeyModifiers = KeyModifiers.Control,
            });
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.AreEqual("pasted", e.Body.Text);
            Assert.IsTrue(e.Conflict.IsEffectivelyVisible);
            Assert.IsFalse(e.Action("AttachDraftButton").IsEnabled);
            Assert.AreEqual("remote", (await e.Other.ListDraftsAsync(e.Account)).Single().BodyText);
        });

    [TestMethod]
    public async Task An_autosave_conflict_survives_refresh_navigation_and_desktop_close_until_resolved() =>
        await ExerciseAsync(async e =>
        {
            await e.Other.SaveDraftAsync(e.Account, new([], "remote", "not mine"), e.Original.Id);
            var save = typeof(MailShellView).GetMethod("AutosaveComposeAsync", Private)!;
            await (Task)save.Invoke(e.View, null)!;
            Assert.IsTrue(e.Conflict.IsEffectivelyVisible);
            Click(e.Get<Control>("ComposeButton"));
            await e.View.RefreshAfterAccountWorkAsync();
            Assert.IsTrue(e.Conflict.IsEffectivelyVisible);
            Assert.AreEqual(Local, e.Body.Text);
            var owner = new App();
            typeof(App).GetField("_core", Private)!.SetValue(owner, e.App);
            typeof(App).GetField("_shell", Private)!.SetValue(owner, e.View);
            var closing = typeof(App).GetMethod("OnMainWindowClosing", Private)!
                .CreateDelegate<EventHandler<WindowClosingEventArgs>>(owner);
            e.Window.Closing += closing;
            try
            {
                e.Window.Close();
                Assert.IsTrue(e.Window.IsVisible);
                Assert.AreEqual(Local, e.Body.Text);
                Assert.AreEqual("not mine", (await e.Other.ListDraftsAsync(e.Account)).Single().BodyText);
            }
            finally { e.Window.Closing -= closing; }
        });
}
