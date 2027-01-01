using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

public sealed partial class DraftConflictTests
{
    [TestMethod]
    [DataRow("held")]
    [DataRow("changed")]
    [DataRow("switch")]
    [DataRow("return")]
    [DataRow("rebound")]
    public async Task Changing_From_checks_other_windows_and_keeps_a_file_free_reply_in_its_thread(string action) =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
            f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "thread", "to@example.invalid",
                DateTimeOffset.UnixEpoch, true, "quoted")
            {
                InternetMessageId = "<reply@example.invalid>", References = ["<root@example.invalid>"],
            });
            await using var app = await f.OpenAppAsync();
            await using var other = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var b = (await app.AddManualAccountAsync(Login("beta"))).Id;
            await app.SetAccountSignatureAsync(a, "Signature A");
            await app.SetAccountSignatureAsync(b, "Signature B");
            await app.SyncNowAsync(a);
            var draft = await app.StartReplyAsync(a, (await app.ListUnifiedInboxAsync()).Single().Id);
            var compose = new ComposeOutboxShell(app);
            var browse = new BrowseShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(a);
                await view.InitializeBrowseAsync();
                view.FindControl<ComboBox>("DraftsCombo")!.SelectedIndex = 0;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                var from = view.FindControl<ComboBox>("ComposeFromBox")!;
                var pane = view.FindControl<Control>("ComposeSurface")!;
                await ShellHost.UntilAsync(() => body.Text == draft.BodyText);
                using var selection = action == "held" ? other.ReserveDraftAttachments(a, draft.Id) : null;
                if (action == "changed") await other.SaveDraftAsync(a, new([], "other", "remote"), draft.Id);
                if (action == "rebound") await other.UpdateManualAccountAsync(b, Login("gamma"));
                from.SelectedItem = browse.Accounts.Single(x => x.Id == b);
                await ShellHost.UntilAsync(() => pane.IsEnabled);
                if (action is "held" or "changed" or "rebound")
                {
                    Assert.AreEqual(a, compose.SelectedAccountId);
                    Assert.AreEqual(a, ((AccountInfo)from.SelectedItem!).Id);
                    Assert.AreEqual(draft.BodyText, body.Text);
                    Assert.IsEmpty(await other.ListDraftsAsync(b));
                    if (action == "changed")
                        Assert.IsTrue(view.FindControl<Control>("DraftConflictBar")!.IsVisible);
                    return;
                }
                Assert.AreEqual(b, compose.SelectedAccountId);
                if (action == "return")
                {
                    from.SelectedItem = browse.Accounts.Single(x => x.Id == a);
                    await ShellHost.UntilAsync(() => pane.IsEnabled && compose.SelectedAccountId == a);
                }
                var sender = action == "return" ? a : b;
                Click(view.FindControl<Button>("SendDraftButton")!);
                await ShellHost.UntilAsync(() => pane.IsEnabled);
                await app.SendNowAsync(sender);
                var sent = f.Smtp.Submitted.Single();
                Assert.AreEqual(action == "return" ? "alpha@example.invalid" : "beta@example.invalid", sent.FromAddress);
                Assert.AreEqual("to@example.invalid", sent.ToAddresses.Single());
                Assert.AreEqual("<reply@example.invalid>", sent.InReplyTo);
                Assert.AreEqual(draft.BodyText.Replace("Signature A", sender == a ? "Signature A" : "Signature B"), sent.BodyText);
                CollectionAssert.AreEqual(new[] { "<root@example.invalid>", "<reply@example.invalid>" }, sent.References.ToArray());
                Assert.IsEmpty(sent.Attachments);
                Assert.AreEqual(draft.BodyText, (await other.ReviewDraftAsync(a, draft.Id))!.Draft.BodyText);
                Click(view.FindControl<Button>("ComposeButton")!);
                await ShellHost.UntilAsync(() => pane.IsVisible && pane.IsEnabled);
                await compose.SaveDraftAsync("new@example.invalid", "new", "next");
                var next = (await other.ReviewDraftAsync(compose.SelectedAccountId!.Value, compose.SelectedDraftId!.Value))!;
                Assert.IsNull(next.Draft.InReplyTo);
                Assert.IsEmpty(next.Draft.References);
            }
            finally { window.Close(); }
        });

    [TestMethod]
    [DataRow("picker")]
    [DataRow("paste")]
    [DataRow("drop")]
    public async Task Close_cancels_an_unpublished_selection_and_saves_the_latest_editor_text(string entry) =>
        await ExerciseAsync(async e =>
        {
            var owner = new App();
            typeof(App).GetField("_core", Private)!.SetValue(owner, e.App);
            typeof(App).GetField("_shell", Private)!.SetValue(owner, e.View);
            e.Window.Closing += typeof(App).GetMethod("OnMainWindowClosing", Private)!
                .CreateDelegate<EventHandler<WindowClosingEventArgs>>(owner);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var selected = OriginalFile.Make(async () =>
            {
                started.TrySetResult();
                await release.Task;
                return new MemoryStream([9, 5]);
            });
            var root = e.Fixture.AppDataDirectory;
            try
            {
                await BeginFilesAsync(e, entry, selected);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                e.Body.Text = "last input";
                e.Window.Close();
                Assert.IsFalse(e.Window.IsVisible);
            }
            finally { release.TrySetResult(); }
            await ShellHost.UntilAsync(() => !Directory.EnumerateFiles(root, ".attach-*.lock").Any());
            typeof(App).GetMethod("DisposeCore", Private)!.CreateDelegate<Action>(owner)();
            await using var check = await e.Fixture.OpenAppAsync();
            var saved = (await check.ReviewDraftAsync(e.Account, e.Original.Id))!;
            Assert.AreEqual("last input", saved.Draft.BodyText);
            Assert.IsEmpty(saved.Attachments);
            Assert.IsEmpty(await check.ListOutboxAsync(e.Account));
            Assert.IsEmpty(Directory.GetFiles(root, ".sync-*.journal"));
        }, host: typeof(ReselectPicker));
}
