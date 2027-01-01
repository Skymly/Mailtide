using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class ComposeTransitionTests
{
    [TestMethod]
    [DataRow("ComposeToBox")]
    [DataRow("ComposeBodyBox")]
    public async Task Send_confirmation_cannot_approve_text_that_changed_in_the_meantime(string name) =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(a);
                await view.InitializeBrowseAsync();
                Click(view.FindControl<Control>("ComposeButton")!);
                var pane = view.FindControl<Control>("ComposeSurface")!;
                await ShellHost.UntilAsync(() => pane.IsVisible);
                view.FindControl<TextBox>("ComposeToBox")!.Text = "target@example.invalid";
                view.FindControl<TextBox>("ComposeBodyBox")!.Text = "original";
                var send = view.FindControl<Button>("SendDraftButton")!;
                Click(send);
                Button? Confirm() => window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b != send && b.IsEffectivelyVisible && b.Content as string == "Send");
                await ShellHost.UntilAsync(() => Confirm() != null);
                var field = view.FindControl<TextBox>(name)!;
                field.Text = "changed@example.invalid";
                Click(Confirm()!);
                await ShellHost.UntilAsync(() => pane.IsEnabled);
                await using var reopened = await f.OpenAppAsync();
                Assert.IsEmpty(await reopened.ListOutboxAsync(a));
                Assert.IsTrue(pane.IsVisible);
                Assert.AreEqual("changed@example.invalid", field.Text);
                Assert.IsEmpty(f.Smtp.Submitted);
            }
            finally { window.Close(); }
        });

    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    internal static ManualAccountDraft Login(string name) =>
        new(name, name + "@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, "synthetic");

    internal static SemaphoreSlim Writer(MailtideApp app) =>
        (SemaphoreSlim)typeof(MailtideApp).GetField("_dbGate", Private)!.GetValue(app)!;

    internal static void Click(Control button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task<MessageInfo> SeedAsync(DesktopAppFixture f, MailtideApp app, Guid account)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "arrival", "from@example.invalid",
            DateTimeOffset.UnixEpoch, true, "inbound") { InternetMessageId = "<arrival@example.invalid>" });
        await app.SyncNowAsync(account);
        return (await app.ListUnifiedInboxAsync()).Single();
    }

    [TestMethod]
    [DataRow("new")]
    [DataRow("select")]
    [DataRow("arrived")]
    [DataRow("navigate")]
    [DataRow("reply")]
    [DataRow("mailto")]
    public async Task Leaving_the_editor_in_the_same_dispatcher_turn_as_input_keeps_the_latest_fields(string path) =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var b = (await app.AddManualAccountAsync(Login("beta"))).Id;
            var message = await SeedAsync(f, app, a);
            var other = await app.SaveDraftAsync(a, new([], "existing", "another draft"));
            var compose = new ComposeOutboxShell(app);
            var browse = new BrowseShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(a);
                await view.InitializeBrowseAsync();
                await view.OpenArrivedMessageAsync(a, message.MailboxId, message.Id);
                var start = view.FindControl<Control>("ComposeButton")!;
                Click(start);
                var pane = view.FindControl<Control>("ComposeSurface")!;
                var subject = view.FindControl<TextBox>("ComposeSubjectBox")!;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => pane.IsVisible);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.AreEqual(a, compose.SelectedAccountId);
                Assert.IsNull(compose.SelectedDraftId);
                const string text = "typed before leaving";
                subject.Text = "local input";
                body.Text = text;
                view.FindControl<TextBox>("ComposeToBox")!.Text = "target@example.invalid";
                view.FindControl<TextBox>("ComposeCcBox")!.Text = "cc@example.invalid";
                view.FindControl<TextBox>("ComposeBccBox")!.Text = "bcc@example.invalid";
                view.FindControl<TextBox>("ComposeHtmlBox")!.Text = "<b>typed</b>";
                // TextChanged may still be queued. Do not pump or wait before the intent.
                switch (path)
                {
                    case "new":
                        Click(start);
                        await ShellHost.UntilAsync(() => string.IsNullOrEmpty(body.Text));
                        break;
                    case "select":
                        view.FindControl<ComboBox>("DraftsCombo")!.SelectedIndex = 0;
                        await ShellHost.UntilAsync(() => body.Text == other.BodyText);
                        break;
                    case "arrived":
                        await view.OpenArrivedMessageAsync(a, message.MailboxId, message.Id);
                        Assert.IsFalse(pane.IsVisible);
                        break;
                    case "navigate":
                        var nav = view.FindControl<TreeView>("NavTree")!;
                        nav.SelectedItem = nav.Items.OfType<ShellNavItem>().Single(n => n.AccountId == b);
                        await ShellHost.UntilAsync(() => compose.SelectedAccountId == b && !pane.IsVisible);
                        break;
                    case "reply":
                        typeof(MailShellView).GetMethod("OnReplyClick", Private)!.Invoke(view,
                            [start, new RoutedEventArgs(Button.ClickEvent)]);
                        await ShellHost.UntilAsync(() => subject.Text?.Contains("arrival") == true);
                        break;
                    case "mailto":
                        typeof(MailShellView).GetMethod("OpenExternalUri", Private)!.Invoke(view,
                            [new Uri("mailto:local@example.invalid?subject=link&body=second")]);
                        await ShellHost.UntilAsync(() => subject.Text == "link" && body.Text == "second");
                        break;
                }
                await using var reopened = await f.OpenAppAsync();
                var drafts = await reopened.ListDraftsAsync(a);
                var kept = drafts.Where(d => d.Subject == "local input").ToList();
                Assert.HasCount(1, kept, path);
                var saved = kept.Single();
                Assert.AreEqual(text, saved.BodyText);
                Assert.AreEqual("<b>typed</b>", saved.BodyHtml);
                Assert.AreEqual("target@example.invalid", saved.ToAddresses.Single());
                Assert.AreEqual("cc@example.invalid", saved.CcAddresses.Single());
                Assert.AreEqual("bcc@example.invalid", saved.BccAddresses.Single());
                Assert.AreEqual(other.BodyText, drafts.Single(d => d.Id == other.Id).BodyText);
                Assert.IsEmpty(await reopened.ListDraftsAsync(b));
                Assert.IsEmpty(await reopened.ListOutboxAsync(a));
            }
            finally { window.Close(); }
        });

    [TestMethod]
    public async Task A_new_editor_from_Outbox_remains_visible_during_a_background_refresh() =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var compose = new ComposeOutboxShell(app);
            var browse = new BrowseShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(a);
                await view.InitializeBrowseAsync();
                var waiting = await app.SaveDraftAsync(a, new(["target@example.invalid"], "one", "body"));
                await app.SendAsync(a, waiting.Id);
                await browse.ShowOutboxAsync(a);
                await view.RefreshAfterAccountWorkAsync();
                await ShellHost.WaitForRowsAsync(view.FindControl<ListBox>("ThreadsList")!,
                    () => Click(view.FindControl<Control>("ComposeButton")!));
                var pane = view.FindControl<Control>("ComposeSurface")!;
                Assert.IsTrue(pane.IsVisible);
                view.FindControl<TextBox>("ComposeBodyBox")!.Text = "visible";
                await view.RefreshAfterAccountWorkAsync();
                Assert.IsTrue(pane.IsVisible);
                Assert.AreEqual("visible", view.FindControl<TextBox>("ComposeBodyBox")!.Text);
                Assert.AreEqual(a, compose.SelectedAccountId);
            }
            finally { window.Close(); }
        });

    [TestMethod]
    public async Task A_queued_draft_is_never_resurrected_by_an_older_exit_snapshot()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
        var compose = new ComposeOutboxShell(app);
        await compose.SelectAccountAsync(a);
        await compose.SaveDraftAsync("to@example.invalid", "sent", "queued");
        var capture = typeof(ComposeOutboxShell).GetMethod("CaptureExitSave", Private)!;
        var save = (Func<CancellationToken, Task>)capture.Invoke(compose,
            [new DraftContent(["to@example.invalid"], "sent", "queued")])!;
        await compose.SendAsync(compose.SelectedDraftId!.Value);
        try { await save(CancellationToken.None); }
        catch (InvalidOperationException ex) { StringAssert.Contains(ex.Message, "changed"); }
        await using var reopened = await f.OpenAppAsync();
        Assert.IsEmpty(await reopened.ListDraftsAsync(a));
        Assert.HasCount(1, await reopened.ListOutboxAsync(a));
    }

    [TestMethod]
    [DataRow("reply")]
    [DataRow("reply-all")]
    [DataRow("forward")]
    [DataRow("forward-file")]
    [DataRow("edit")]
    public async Task A_late_compose_result_cannot_publish_over_a_newer_editor(string action)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
        var b = (await app.AddManualAccountAsync(Login("beta"))).Id;
        var message = await SeedAsync(f, app, a);
        var compose = new ComposeOutboxShell(app);
        await compose.SelectAccountAsync(b);
        var gate = Writer(app);
        await gate.WaitAsync();
        Task<DraftInfo> late;
        try
        {
            late = action switch
            {
                "reply" => compose.StartReplyAsync(a, message.Id),
                "reply-all" => compose.StartReplyAllAsync(a, message.Id),
                "forward" => compose.StartForwardAsync(a, message.Id),
                "forward-file" => compose.StartForwardAsAttachmentAsync(a, message.Id),
                _ => compose.StartEditAsNewAsync(a, message.Id),
            };
            Assert.IsFalse(late.IsCompleted);
            compose.StartNewDraft();
        }
        finally { gate.Release(); }
        try { await late; }
        catch (InvalidOperationException ex) { StringAssert.Contains(ex.Message, "changed"); }
        Assert.AreEqual(b, compose.SelectedAccountId);
        Assert.IsNull(compose.SelectedDraftId);
        Assert.IsEmpty(compose.DraftAttachments);
        await compose.SaveDraftAsync("", "new editor", "input");
        await using var reopened = await f.OpenAppAsync();
        Assert.AreEqual("input", (await reopened.ListDraftsAsync(b)).Single().BodyText);
        Assert.IsFalse((await reopened.ListDraftsAsync(a)).Any(d => d.Subject == "new editor"));
    }

    [TestMethod]
    public async Task A_change_while_navigation_is_saving_cannot_be_cleared_by_that_older_navigation() =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var message = await SeedAsync(f, app, a);
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(a);
                await view.InitializeBrowseAsync();
                Click(view.FindControl<Control>("ComposeButton")!);
                var pane = view.FindControl<Control>("ComposeSurface")!;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => pane.IsVisible);
                body.Text = "old";
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var gate = Writer(app);
                await gate.WaitAsync();
                Task leaving;
                try
                {
                    leaving = view.OpenArrivedMessageAsync(a, message.MailboxId, message.Id);
                    Assert.IsFalse(leaving.IsCompleted);
                    // A delayed paste may update a field even after controls were disabled.
                    body.Text = "last input";
                }
                finally { gate.Release(); }
                await leaving;
                Assert.IsTrue(pane.IsVisible);
                Assert.AreEqual("last input", body.Text);
                await view.OpenArrivedMessageAsync(a, message.MailboxId, message.Id);
                Assert.IsFalse(pane.IsVisible);
                await using var reopened = await f.OpenAppAsync();
                Assert.AreEqual("last input", (await reopened.ListDraftsAsync(a)).Single().BodyText);
            }
            finally { window.Close(); }
        });

    [TestMethod]
    public async Task A_confirmation_for_older_text_does_not_discard_new_input() =>
        await ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(new BrowseShell(app), compose);
            var window = ShellHost.Show(view);
            try
            {
                await compose.RememberLastFromAsync(a);
                await view.InitializeBrowseAsync();
                Click(view.FindControl<Control>("ComposeButton")!);
                var pane = view.FindControl<Control>("ComposeSurface")!;
                var body = view.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => pane.IsVisible);
                body.Text = "before confirmation";
                var discard = view.FindControl<Button>("DiscardDraftButton")!;
                Click(discard);
                Button? Confirm() => window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b != discard && b.IsEffectivelyVisible && b.Content as string == "Discard");
                await ShellHost.UntilAsync(() => Confirm() != null);
                body.Text = "delayed input";
                Click(Confirm()!);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.IsTrue(pane.IsVisible);
                Assert.AreEqual("delayed input", body.Text);
            }
            finally { window.Close(); }
        });
}
