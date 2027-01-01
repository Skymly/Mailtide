using Avalonia.Controls;
using System.Reflection;
using Avalonia.Controls.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class DraftSafetyTests
{
    private static ManualAccountDraft Account(string name) =>
        new(name, name + "@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, Guid.NewGuid().ToString());

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    public class Picker : DispatchProxy, IStorageProviderFactory
    {
        public static Avalonia.AppBuilder BuildAvaloniaApp() =>
            ShellHost.BuildAvaloniaApp().With<IStorageProviderFactory>(new Picker());

        public IStorageProvider CreateProvider(TopLevel topLevel) => Create<IStorageProvider, Picker>();

        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<IStorageFile>> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IStorageProvider.OpenFilePickerAsync))
                throw new NotSupportedException(method.Name);
            Opened.TrySetResult();
            return Result.Task;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_text_only_switch_can_be_sent_or_reversed_without_mixing_signatures(bool reverse) =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Account("alpha"))).Id;
            var b = (await app.AddManualAccountAsync(Account("beta"))).Id;
            await app.SetAccountSignatureAsync(a, "Signature A");
            await app.SetAccountSignatureAsync(b, "Signature B");
            await app.SaveDraftAsync(a, new DraftContent(["to@example.invalid"], "subject",
                MailSignature.Apply("original", "Signature A")));
            var compose = new ComposeOutboxShell(app);
            await compose.RememberLastFromAsync(a);
            var browse = new BrowseShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                view.FindControl<ComboBox>("DraftsCombo")!.SelectedIndex = 0;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => body.Text?.Contains("original") == true);
                var surface = view.FindControl<Control>("ComposeSurface")!;
                var from = view.FindControl<ComboBox>("ComposeFromBox")!;
                async Task Switch(Guid id)
                {
                    from.SelectedItem = browse.Accounts.Single(x => x.Id == id);
                    await ShellHost.UntilAsync(() => surface.IsEnabled && compose.SelectedAccountId == id);
                }
                await Switch(b);
                if (reverse) await Switch(a);
                Click(view.FindControl<Button>("SendDraftButton")!);
                await ShellHost.UntilAsync(() => surface.IsEnabled);
                Assert.IsEmpty(await app.ListOutboxAsync(reverse ? b : a));
                await app.SendNowAsync(reverse ? a : b);
                var sent = f.Smtp.Submitted.Single();
                Assert.AreEqual(reverse ? "alpha@example.invalid" : "beta@example.invalid", sent.FromAddress);
                Assert.AreEqual("to@example.invalid", sent.ToAddresses.Single());
                Assert.AreEqual(MailSignature.Apply("original", reverse ? "Signature A" : "Signature B"), sent.BodyText);
            }
            finally { window.Close(); }
        });

    [TestMethod]
    [DataRow("add")]
    [DataRow("remove")]
    public async Task Editing_an_attachment_does_not_approve_an_unseen_file(string action)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        await using var other = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(Account("alpha"))).Id;
        var compose = new ComposeOutboxShell(app);
        await compose.SelectAccountAsync(a);
        await compose.SaveDraftAsync("to@example.invalid", "subject", "body");
        var id = compose.SelectedDraftId!.Value;
        if (action == "remove")
            await compose.AddDraftAttachmentAsync("first.bin", "application/octet-stream", [1]);
        await other.AddDraftAttachmentAsync(a, id, "foreign.bin", "application/octet-stream", [2]);
        if (action == "remove")
            await compose.RemoveDraftAttachmentAsync(compose.DraftAttachments.Single().Id);
        else
            await compose.AddDraftAttachmentAsync("second.bin", "application/octet-stream", [3]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => compose.SendAsync(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => compose.DiscardDraftAsync(id));
        // A later autosave or exit save must not overwrite the other window's draft after the conflict.
        await Assert.ThrowsAsync<InvalidOperationException>(() => compose.SaveDraftAsync("", "", ""));
        Assert.AreEqual("body", (await other.ListDraftsAsync(a)).Single().BodyText);
        Assert.IsEmpty(await app.ListOutboxAsync(a));
        await compose.SelectDraftAsync(id);
        Assert.IsTrue(compose.DraftAttachments.Any(file => file.FileName == "foreign.bin"));
        await compose.DiscardDraftAsync(id);
        Assert.IsEmpty(await app.ListDraftsAsync(a));
    }

    [TestMethod]
    [DataRow("picker")]
    [DataRow("drop")]
    [DataRow("paste")]
    public async Task From_and_send_are_guarded_while_a_file_is_being_read(string source) =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Account("alpha"))).Id;
            var b = (await app.AddManualAccountAsync(Account("beta"))).Id;
            var draft = await app.SaveDraftAsync(a, new DraftContent(["to@example.invalid"], "subject", "original"));
            var compose = new ComposeOutboxShell(app);
            await compose.RememberLastFromAsync(a);
            var browse = new BrowseShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Picker? picker = null;
            try
            {
                await view.InitializeBrowseAsync();
                view.FindControl<ComboBox>("DraftsCombo")!.SelectedIndex = 0;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => body.Text == "original");
                var file = OutboxInspectorTests.TestFile.Make("read.bin", async () =>
                {
                    started.TrySetResult();
                    await release.Task;
                    return new MemoryStream([9, 4]);
                });
                window.UpdateLayout();
                if (source == "picker")
                {
                    picker = (Picker)window.StorageProvider;
                    Click(view.FindControl<Button>("AttachDraftButton")!);
                    await picker.Opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                else
                {
                    var data = new DataTransfer();
                    data.Add(DataTransferItem.CreateFile(file));
                    if (source == "drop")
                        view.FindControl<Control>("ComposeSurface")!.RaiseEvent(
                            new DragEventArgs(DragDrop.DropEvent, data, body, default, KeyModifiers.None));
                    else
                    {
                        await window.Clipboard!.SetDataAsync(data);
                        body.RaiseEvent(new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.V,
                            KeyModifiers = KeyModifiers.Control
                        });
                    }
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                var from = view.FindControl<ComboBox>("ComposeFromBox")!;
                from.SelectedItem = browse.Accounts.Single(x => x.Id == b);
                Click(view.FindControl<Button>("SendDraftButton")!);
                Assert.AreEqual(a, ((AccountInfo)from.SelectedItem!).Id);
                Assert.AreEqual(draft.Id, compose.SelectedDraftId);
                Assert.IsEmpty(await app.ListOutboxAsync(a));
                Assert.IsEmpty(await app.ListOutboxAsync(b));
                picker?.Result.TrySetResult([file]);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                release.TrySetResult();
                await ShellHost.UntilAsync(() => view.FindControl<ListBox>("DraftAttachmentsList")!.ItemCount == 1);
                await compose.SendAsync(draft.Id);
                await app.SendNowAsync(a);
                CollectionAssert.AreEqual(new byte[] { 9, 4 }, f.Smtp.Submitted.Single().Attachments.Single().Content);
            }
            finally
            {
                picker?.Result.TrySetResult([]);
                release.TrySetResult();
                window.Close();
            }
        }, typeof(Picker));

    private sealed class ConfirmRemoval : IConfirmAccountRemoval
    {
        public Task<bool> ConfirmAsync(string accountDisplayName, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    [TestMethod]
    [DataRow("keep")]
    [DataRow("switch")]
    [DataRow("removed")]
    [DataRow("menu")]
    public async Task An_attached_reply_stays_with_its_original_sender(string action) =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Account("alpha"))).Id;
            var b = (await app.AddManualAccountAsync(Account("beta"))).Id;
            await app.SetAccountSignatureAsync(a, "Signature A");
            await app.SetAccountSignatureAsync(b, "Signature B");
            f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
            f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "subject", "to@example.invalid",
                DateTimeOffset.UnixEpoch, true, "original body") { InternetMessageId = "<reply@example.invalid>" });
            await app.SyncNowAsync(a);
            var message = (await app.ListUnifiedInboxAsync()).Single();
            var draft = await app.StartReplyAsync(a, message.Id);
            await app.AddDraftAttachmentAsync(a, draft.Id, "report.bin", "application/octet-stream", [3, 1, 4]);
            var compose = new ComposeOutboxShell(app);
            await compose.RememberLastFromAsync(a);
            var browse = new BrowseShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                view.FindControl<ComboBox>("DraftsCombo")!.SelectedIndex = 0;
                var files = view.FindControl<ListBox>("DraftAttachmentsList")!;
                await ShellHost.UntilAsync(() => files.ItemCount == 1);
                var from = view.FindControl<ComboBox>("ComposeFromBox")!;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                body.Text = "edited\n" + draft.BodyText;
                var expected = body.Text;
                if (action == "menu")
                {
                    browse.AccountRemovalConfirmation = new ConfirmRemoval();
                    await browse.SelectAccountAsync(a);
                    window.UpdateLayout();
                    var menu = view.FindControl<TreeView>("NavTree")!.GetVisualDescendants().OfType<DockPanel>()
                        .Select(p => p.ContextMenu).First(m => m is not null)!;
                    menu.Items.OfType<MenuItem>().Single(item => item.Header as string == "Remove Account")
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await ShellHost.UntilAsync(() => browse.Accounts.Count == 1 &&
                        view.FindControl<ComboBox>("ComposeFromBox")!.ItemCount == 1);
                    Assert.AreEqual(a, compose.SelectedAccountId);
                    Assert.AreEqual(draft.Id, compose.SelectedDraftId);
                    StringAssert.Contains(view.FindControl<TextBlock>("AccountActionStatus")!.Text!, "removed");
                }
                if (action == "removed") await app.RemoveAccountAsync(a);
                if (action is "switch" or "removed")
                {
                    from.SelectedItem = browse.Accounts.Single(x => x.Id == b);
                    var status = view.FindControl<TextBlock>("AccountActionStatus")!;
                    await ShellHost.UntilAsync(() => compose.SelectedAccountId == b || status.Text?.Contains("attachment") == true);
                    Assert.AreEqual(a, ((AccountInfo)from.SelectedItem!).Id);
                    StringAssert.Contains(status.Text!, "attachment");
                    Assert.AreEqual(expected, body.Text);
                    Assert.AreEqual(draft.Id, compose.SelectedDraftId);
                    Assert.AreEqual(1, files.ItemCount);
                }
                Click(view.FindControl<Button>("SendDraftButton")!);
                await ShellHost.UntilAsync(() => view.FindControl<Control>("ComposeSurface")!.IsEnabled);
                Assert.IsEmpty(await app.ListDraftsAsync(b));
                Assert.IsEmpty(await app.ListOutboxAsync(b));
                await app.SendNowAsync(b);
                Assert.IsEmpty(f.Smtp.Submitted);
                if (action is "removed" or "menu")
                {
                    Assert.AreEqual(expected, body.Text);
                    Assert.IsEmpty(await app.ListOutboxAsync(a));
                    var discard = view.FindControl<Button>("DiscardDraftButton")!;
                    Click(discard);
                    Button? Confirm() => window.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b != discard && b.IsEffectivelyVisible && b.Content as string == "Discard");
                    await ShellHost.UntilAsync(() => Confirm() != null);
                    Click(Confirm()!);
                    var surface = view.FindControl<Control>("ComposeSurface")!;
                    await ShellHost.UntilAsync(() => !surface.IsVisible);
                    Assert.IsNull(compose.SelectedDraftId);
                    Assert.AreEqual("", body.Text);
                    Assert.IsEmpty(await app.ListDraftsAsync(b));
                    return;
                }
                await app.SendNowAsync(a);
                var sent = f.Smtp.Submitted.Single();
                Assert.AreEqual("alpha@example.invalid", sent.FromAddress);
                Assert.AreEqual("to@example.invalid", sent.ToAddresses.Single());
                Assert.AreEqual(expected, sent.BodyText);
                StringAssert.Contains(sent.BodyText, "Signature A");
                Assert.AreEqual("<reply@example.invalid>", sent.InReplyTo);
                CollectionAssert.Contains(sent.References.ToArray(), "<reply@example.invalid>");
                Assert.AreEqual("report.bin", sent.Attachments.Single().FileName);
                CollectionAssert.AreEqual(new byte[] { 3, 1, 4 }, sent.Attachments.Single().Content);
            }
            finally { window.Close(); }
        });

    [TestMethod]
    [DataRow("unchanged")]
    [DataRow("body")]
    [DataRow("notification")]
    [DataRow("attachment")]
    [DataRow("replacement")]
    public async Task Discard_only_removes_the_draft_reviewed_in_this_window(string change) =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            await using var other = await fixture.OpenAppAsync();
            var id = (await app.AddManualAccountAsync(Account("alpha"))).Id;
            MessageInfo? arrival = null;
            if (change == "notification")
            {
                fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
                fixture.Imap.SeedMessages("INBOX", new RemoteMessage("1", "incoming", "from@example.invalid",
                    DateTimeOffset.UnixEpoch, true, "new mail"));
                await app.SyncNowAsync(id);
                arrival = (await app.ListUnifiedInboxAsync()).Single();
            }
            var original = await app.SaveDraftAsync(id, new DraftContent([], "subject", "original"));
            if (change == "replacement")
                await app.AddDraftAttachmentAsync(id, original.Id, "part.bin", "application/octet-stream", [1]);
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(id);
                await view.InitializeBrowseAsync();
                var drafts = view.FindControl<ComboBox>("DraftsCombo")!;
                drafts.SelectedIndex = 0;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => body.Text == "original");
                var status = view.FindControl<TextBlock>("AccountActionStatus")!;
                var explicitDiscard = change == "replacement";
                var discard = view.FindControl<Button>("DiscardDraftButton")!;
                Button? Confirm() => window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b != discard && b.IsEffectivelyVisible && b.Content as string == "Discard");
                if (explicitDiscard)
                {
                    body.Text = "keep my input";
                    Click(discard);
                    await ShellHost.UntilAsync(() => Confirm() != null);
                    var attachment = compose.DraftAttachments.Single();
                    await other.RemoveDraftAttachmentAsync(id, attachment.Id);
                }
                if (change is "body" or "notification")
                    await other.SaveDraftAsync(id, new DraftContent([], "new subject", "other window"), original.Id);
                if (change is "attachment" or "replacement")
                    await other.AddDraftAttachmentAsync(id, original.Id, "part.bin", "application/octet-stream", [2]);
                await view.RefreshAfterAccountWorkAsync();
                if (explicitDiscard)
                    Click(Confirm()!);
                else
                {
                    view.FindControl<TextBox>("ComposeSubjectBox")!.Text = "";
                    body.Text = "";
                    if (arrival != null)
                        await view.OpenArrivedMessageAsync(id, arrival.MailboxId, arrival.Id);
                    else
                        view.FindControl<Control>("ComposeButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                if (arrival != null) Assert.IsTrue(view.FindControl<Control>("ComposeSurface")!.IsVisible);
                await ShellHost.UntilAsync(() => compose.SelectedDraftId == null || status.Text?.Contains("changed") == true);
                await using var reopened = await fixture.OpenAppAsync();
                var remaining = await reopened.ListDraftsAsync(id);
                if (change == "unchanged")
                {
                    Assert.IsEmpty(remaining);
                    return;
                }
                Assert.HasCount(1, remaining);
                Assert.AreEqual(original.Id, compose.SelectedDraftId);
                Assert.AreEqual(change is "body" or "notification" ? "other window" : "original", remaining.Single().BodyText);
                if (change is "attachment" or "replacement")
                    Assert.HasCount(1, await reopened.ListDraftAttachmentsAsync(id, original.Id));
                Assert.AreEqual(explicitDiscard ? "keep my input" : "", body.Text);
                StringAssert.Contains(status.Text!, "changed");
            }
            finally { window.Close(); }
        });
}
