using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using System.Reflection;
using Mailtide.Core;
using Mailtide.Core.Smtp;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class OutboxInspectorTests
{
    [TestMethod]
    public async Task Retry_without_a_selected_row_does_not_queue_hidden_failures() =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var id = (await app.AddManualAccountAsync(Account())).Id;
            var draft = await app.SaveDraftAsync(id, new(["to@example.invalid"], "hidden", "body"));
            await app.SendAsync(id, draft.Id);
            f.Smtp.FailWith = new SmtpProtocolException("refused");
            await app.SendNowAsync(id);
            var browse = new BrowseShell(app);
            await browse.ShowOutboxAsync(id);
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var rows = view.FindControl<ListBox>("ThreadsList")!;
                Assert.AreEqual(OutboxItemState.Failed, compose.OutboxItems.Single().State);
                rows.SelectedIndex = -1;
                Assert.IsNull(rows.SelectedItem);
                var retry = typeof(MailShellView).GetMethod("RetrySelectedOutboxAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Func<Task>>(view);
                await retry();
                Assert.AreEqual(OutboxItemState.Failed, (await app.ListOutboxAsync(id)).Single().State);
                rows.SelectedIndex = 0;
                await retry();
                Assert.AreEqual(OutboxItemState.Queued, (await app.ListOutboxAsync(id)).Single().State);
            }
            finally { window.Close(); }
        });

    [TestMethod]
    [DataRow("recipient")]
    [DataRow("attachment")]
    public async Task Another_window_cannot_change_a_message_while_the_sender_confirms_it(string change) =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            await using var other = await fixture.OpenAppAsync();
            var id = (await app.AddManualAccountAsync(Account())).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                await compose.SelectAccountAsync(id);
                view.FindControl<TextBox>("ComposeToBox")!.Text = "original@example.com";
                view.FindControl<TextBox>("ComposeBodyBox")!.Text = "Original";
                await compose.SaveDraftAsync("original@example.com", "", "Original");
                await compose.AddDraftAttachmentAsync("part.bin", "application/octet-stream", [1]);
                var draft = compose.SelectedDraftId!.Value;
                var original = compose.DraftAttachments.Single();
                var send = view.FindControl<Button>("SendDraftButton")!;
                Button? Confirm() => window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button != send && button.IsEffectivelyVisible && button.Content as string == "Send");
                send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await ShellHost.UntilAsync(() => Confirm() is not null);

                if (change == "recipient")
                    await other.SaveDraftAsync(id, new DraftContent(["changed@example.com"], "", "Original"), draft);
                else
                {
                    await other.RemoveDraftAttachmentAsync(id, original.Id);
                    await other.AddDraftAttachmentAsync(id, draft, "part.bin", "application/octet-stream", [2]);
                }
                // A background refresh during confirmation must not replace the authorized snapshot.
                await view.RefreshAfterAccountWorkAsync();
                Confirm()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var sending = typeof(MailShellView).GetField("_queueingDraft", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ShellHost.UntilAsync(() => !(bool)sending.GetValue(view)!);
                Assert.IsEmpty(await app.ListOutboxAsync(id));
                var preserved = (await other.ListDraftsAsync(id)).Single();
                Assert.AreEqual(change == "recipient" ? "changed@example.com" : "original@example.com",
                    preserved.ToAddresses.Single());
                Assert.AreEqual(change == "recipient", original.Id == (await other.ListDraftAttachmentsAsync(id, draft)).Single().Id);
                await app.SendNowAsync(id);
                Assert.IsEmpty(fixture.Smtp.Submitted);
                StringAssert.Contains(view.FindControl<TextBlock>("AccountActionStatus")!.Text!, "changed");
            }
            finally
            {
                window.Close();
            }
        });

    [TestMethod]
    public async Task Autosave_does_not_overwrite_another_windows_draft_revision()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        await using var other = await fixture.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(Account())).Id;
        var compose = new ComposeOutboxShell(app);
        await compose.SelectAccountAsync(id);
        await compose.SaveDraftAsync("original@example.com", "original", "original");
        var draft = compose.SelectedDraftId!.Value;
        await other.SaveDraftAsync(id, new DraftContent(["changed@example.com"], "changed", "other window"), draft);
        await compose.SelectAccountAsync(id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            compose.SaveDraftAsync("original@example.com", "original", "autosave"));
        Assert.AreEqual("other window", (await app.ListDraftsAsync(id)).Single().BodyText);
        await compose.SelectDraftAsync(draft);
        await compose.SaveDraftAsync("changed@example.com", "changed", "reviewed");
        await compose.SendAsync(draft);
        Assert.AreEqual("reviewed", (await app.ListOutboxAsync(id)).Single().BodyText);
    }

    [TestMethod]
    public async Task Send_during_the_first_autosave_uses_one_draft_and_the_last_visible_recipient() =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            var id = (await app.AddManualAccountAsync(Account())).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                await compose.SelectAccountAsync(id);
                var to = view.FindControl<TextBox>("ComposeToBox")!;
                to.Text = "first@example.com";
                view.FindControl<TextBox>("ComposeSubjectBox")!.Text = "Save once";
                view.FindControl<TextBox>("ComposeBodyBox")!.Text = "Edited before sending";
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                var gate = (SemaphoreSlim)typeof(MailtideApp).GetField("_dbGate", fields)!.GetValue(app)!;
                var saving = typeof(MailShellView).GetMethod("SaveComposeDraftAsync", fields)!;
                var sending = typeof(MailShellView).GetField("_queueingDraft", fields)!;
                await gate.WaitAsync();
                Task autosave;
                try
                {
                    autosave = (Task)saving.Invoke(view, null)!;
                    Assert.IsFalse(autosave.IsCompleted);
                    to.Text = "final@example.com";
                    view.FindControl<Button>("SendDraftButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.IsTrue((bool)sending.GetValue(view)!);
                }
                finally
                {
                    gate.Release();
                }
                await autosave;
                await ShellHost.UntilAsync(() => !(bool)sending.GetValue(view)!);
                Assert.IsEmpty(await app.ListDraftsAsync(id));
                var queued = (await app.ListOutboxAsync(id)).Single();
                Assert.AreEqual("final@example.com", queued.ToAddresses.Single());
                await app.SendNowAsync(id);
                Assert.AreEqual("final@example.com", fixture.Smtp.Submitted.Single().ToAddresses.Single());
            }
            finally
            {
                window.Close();
            }
        });

    [TestMethod]
    public async Task Send_button_is_guarded_from_first_save_through_refresh() =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var id = (await app.AddManualAccountAsync(Account())).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                await compose.SelectAccountAsync(id);
                view.FindControl<TextBox>("ComposeToBox")!.Text = "recipient@example.com";
                view.FindControl<TextBox>("ComposeSubjectBox")!.Text = "One copy";
                view.FindControl<TextBox>("ComposeBodyBox")!.Text = "Only once";
                var send = view.FindControl<Button>("SendDraftButton")!;
                var gate = (SemaphoreSlim)typeof(MailtideApp)
                    .GetField("_dbGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
                await gate.WaitAsync();
                try
                {
                    send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                finally
                {
                    gate.Release();
                }
                await ShellHost.UntilAsync(() => compose.OutboxItems.Count > 0
                    && view.FindControl<TextBox>("ComposeSubjectBox")!.Text == "");
                Assert.IsEmpty(await app.ListDraftsAsync(id));
                Assert.HasCount(1, await app.ListOutboxAsync(id));
                await app.SendNowAsync(id);
                Assert.HasCount(1, f.Smtp.Submitted);
            }
            finally
            {
                window.Close();
            }
        });

    [TestMethod]
    public async Task A_stale_queued_row_cannot_discard_an_unconfirmed_submission()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage,
            fixture.OAuth, fixture.Imap, new LostConfirmation());
        var id = (await app.AddManualAccountAsync(Account())).Id;
        var compose = new ComposeOutboxShell(app);
        await compose.SelectAccountAsync(id);
        await compose.SaveDraftAsync("recipient@example.com", "Check", "Full copy");
        await compose.SendAsync(compose.SelectedDraftId!.Value);
        var queued = compose.OutboxItems.Single();
        await app.SendNowAsync(id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => compose.DiscardOutboxItemAsync(queued.Id));
        Assert.AreEqual(OutboxItemState.Unconfirmed, (await app.ListOutboxAsync(id)).Single().State);
    }

    [TestMethod]
    public async Task Sending_and_changing_draft_while_reading_second_file_never_loses_or_redirects_it() =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            await using var other = await f.OpenAppAsync();
            var first = (await app.AddManualAccountAsync(Account())).Id;
            var second = (await app.AddManualAccountAsync(Account() with { EmailAddress = "second@example.com" })).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                await compose.SelectAccountAsync(first);
                await compose.SaveDraftAsync("recipient@example.com", "Original", "Body");
                var draft = compose.SelectedDraftId!.Value;
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var one = TestFile.Make("first.bin", () => Task.FromResult<Stream>(new MemoryStream([1])));
                var two = TestFile.Make("second.bin", async () =>
                {
                    started.TrySetResult();
                    await release.Task;
                    return new MemoryStream([2]);
                });
                var attach = typeof(MailShellView).GetMethod("AttachStorageFilesAsync",
                    BindingFlags.NonPublic | BindingFlags.Instance, [typeof(IReadOnlyList<IStorageFile>)])!;
                var copying = (Task)attach.Invoke(view, [new[] { one, two }])!;
                try
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Assert.ThrowsAsync<InvalidOperationException>(() => compose.SendAsync(draft));
                    await Assert.ThrowsAsync<InvalidOperationException>(() => other.SendAsync(first, draft));
                    await compose.SelectAccountAsync(second);
                    await compose.SaveDraftAsync("recipient@example.com", "Other", "Other body");
                }
                finally
                {
                    release.TrySetResult();
                }
                await Assert.ThrowsAsync<InvalidOperationException>(() => copying);
                Assert.IsEmpty(await app.ListOutboxAsync(first));
                Assert.IsEmpty(await app.ListDraftAttachmentsAsync(second, compose.SelectedDraftId!.Value));
                Assert.AreEqual("first.bin", (await app.ListDraftAttachmentsAsync(first, draft)).Single().FileName);
            }
            finally
            {
                window.Close();
            }
        });

    public class TestFile : DispatchProxy
    {
        private string _name = "";
        private Func<Task<Stream>> _open = null!;

        public static IStorageFile Make(string name, Func<Task<Stream>> open)
        {
            var file = Create<IStorageFile, TestFile>();
            ((TestFile)file)._name = name;
            ((TestFile)file)._open = open;
            return file;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_Name" => _name,
            "OpenReadAsync" => _open(),
            "Dispose" => null,
            _ => throw new NotSupportedException(method.Name),
        };
    }

    [TestMethod]
    public async Task Unconfirmed_delivery_requires_a_second_action_and_can_be_left_in_place() =>
        await ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage,
                fixture.OAuth, fixture.Imap, new LostConfirmation());
            var id = (await app.AddManualAccountAsync(Account())).Id;
            var draft = await app.SaveDraftAsync(id, new DraftContent(["recipient@example.com"], "Check delivery", "Body"));
            await app.SendAsync(id, draft.Id);
            await app.SendNowAsync(id);
            var browse = new BrowseShell(app);
            await browse.ShowOutboxAsync(id);
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var panel = view.FindControl<WrapPanel>("OutboxCheckPanel")!;
                Assert.IsTrue(panel.IsEffectivelyVisible);
                var error = view.FindControl<TextBlock>("OutboxErrorText")!.Text!;
                StringAssert.Contains(error, "duplicate");
                Assert.DoesNotContain("raw failure", error, StringComparison.Ordinal);
                Assert.AreEqual(1, browse.OutboxFailedCounts[id]);
                Assert.AreEqual(0, await compose.RetryFailedOutboxAsync());
                Assert.IsTrue(MailShellFormatting.OutboxItemMatches(compose.OutboxItems.Single(), "is:failed"));

                static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Button InDialog(string label) => window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && b.Content as string == label);

                Press(panel.Children.OfType<Button>().Last());
                Press(InDialog("Cancel"));
                Assert.AreEqual(OutboxItemState.Unconfirmed, (await app.ListOutboxAsync(id)).Single().State);
                Press(panel.Children.OfType<Button>().First());
                await ShellHost.WaitForRowsAsync(view.FindControl<ListBox>("ThreadsList")!,
                    () => Press(InDialog("Confirm receipt")));
                Assert.IsEmpty(compose.OutboxItems);
                Assert.IsEmpty(await app.ListOutboxAsync(id));
                Assert.AreEqual(0, browse.OutboxFailedCounts[id]);
            }
            finally
            {
                window.Close();
            }
        });

    [TestMethod]
    public async Task Edit_failed_attachment_returns_one_draft_and_replaces_only_the_bad_file()
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var id = (await app.AddManualAccountAsync(Account())).Id;
        var compose = new ComposeOutboxShell(app);
        await compose.SelectAccountAsync(id);
        await compose.SaveDraftAsync("a@example.com", "Test", "Plain", "cc@example.com", "bcc@example.com", "<p>HTML</p>");
        await compose.AddDraftAttachmentAsync("note.bin", "application/octet-stream", [1, 2]);
        var attachment = compose.DraftAttachments.Single();
        await compose.SendAsync(compose.SelectedDraftId!.Value);
        var path = Path.Combine(fixture.AppDataDirectory, "accounts", id.ToString(), "blobs", attachment.Id.ToString());
        File.Delete(path);
        await compose.SendNowAsync();
        var failed = compose.OutboxItems.Single();
        Assert.AreEqual(OutboxItemState.Failed, failed.State);
        var draft = await compose.EditFailedOutboxItemAsync(failed.Id);
        Assert.AreEqual(draft.Id, compose.SelectedDraftId);
        Assert.HasCount(1, compose.Drafts);
        Assert.IsEmpty(compose.OutboxItems);
        Assert.AreEqual("Plain", draft.BodyText);
        Assert.AreEqual("<p>HTML</p>", draft.BodyHtml);
        Assert.AreEqual("cc@example.com", draft.CcAddresses.Single());
        Assert.AreEqual("bcc@example.com", draft.BccAddresses.Single());
        Assert.AreEqual("note.bin", compose.DraftAttachments.Single().FileName);
        await compose.RemoveDraftAttachmentAsync(compose.DraftAttachments.Single().Id);
        await compose.AddDraftAttachmentAsync("note.bin", "application/octet-stream", [3, 4]);
        await compose.SendAsync(draft.Id);
        await compose.SendNowAsync();
        CollectionAssert.AreEqual(new byte[] { 3, 4 }, fixture.Smtp.Submitted.Single().Attachments.Single().Content);
        Assert.IsEmpty(compose.OutboxItems);
    }

    private static ManualAccountDraft Account() =>
        new("Smoke", "sender@example.com", "127.0.0.1", 993, "127.0.0.1", 465, Guid.NewGuid().ToString());

    private sealed class LostConfirmation : ISmtpClientFactory, ISmtpClient
    {
        public ISmtpClient Create() => this;

        public Task ConnectAndAuthenticateAsync(string host, int port, string username, string password,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SubmitAsync(OutboundMessage message, CancellationToken cancellationToken = default) =>
            throw new IOException("raw failure");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
