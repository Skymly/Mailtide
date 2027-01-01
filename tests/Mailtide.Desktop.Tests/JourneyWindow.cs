using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

// A real Fluent view and routed controls. No system host bootstrap or external data.
internal sealed class JourneyWindow : IDisposable
{
    public MailtideApp Core { get; }
    public BrowseShell Browse { get; }
    public ComposeOutboxShell Compose { get; }
    public MailShellView View { get; }
    public Window Window { get; }
    public ListBox Rows => Get<ListBox>("ThreadsList");
    public Control Editor => Get<Control>("ComposeSurface");
    public TextBox Body => Get<TextBox>("ComposeBodyBox");
    public string? Status => Get<TextBlock>("AccountActionStatus").Text;

    public JourneyWindow(MailtideApp app, double scale = 1, RemoteImageLoader? images = null)
    {
        Core = app;
        Browse = new BrowseShell(app);
        Compose = new ComposeOutboxShell(app);
        View = images == null ? new MailShellView(Browse, Compose) : new MailShellView(Browse, Compose, images);
        Window = ShellHost.Show(View, scale);
    }

    public T Get<T>(string name) where T : Control =>
        View.FindControl<T>(name) ?? throw new AssertFailedException($"Missing {name}.");

    public static void Press(Control control)
    {
        Assert.IsTrue(control.IsEffectivelyVisible, $"Hidden control {control.Name}");
        Assert.IsTrue(control.IsEffectivelyEnabled, $"Disabled control {control.Name}");
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    public void Press(string name)
    {
        var control = Get<Control>(name);
        control.BringIntoView();
        Window.UpdateLayout();
        Press(control);
    }

    public async Task WaitAsync(Func<bool> predicate, string stage)
    {
        try { await ShellHost.UntilAsync(predicate); }
        catch (AssertFailedException)
        {
            Assert.Fail($"{stage}, rows={Rows.ItemCount}, editor={Editor.IsVisible}, status={Status}");
        }
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Window.UpdateLayout();
    }

    public async Task OpenAsync(Guid accountId)
    {
        await View.InitializeBrowseAsync();
        await NavigateAsync(accountId, ShellNavKind.Account);
    }

    public async Task NavigateAsync(Guid accountId, ShellNavKind kind)
    {
        var tree = Get<TreeView>("NavTree");
        static IEnumerable<ShellNavItem> WithChildren(ShellNavItem n) =>
            n.Children.SelectMany(WithChildren).Prepend(n);
        var target = tree.Items.OfType<ShellNavItem>().SelectMany(WithChildren)
            .First(n => n.Kind == kind && n.AccountId == accountId);
        Assert.IsTrue(tree.IsEffectivelyVisible && tree.IsEffectivelyEnabled);
        Window.UpdateLayout();
        var parent = tree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(n => n.DataContext is ShellNavItem { Kind: ShellNavKind.Account } node && node.AccountId == accountId);
        if (kind is ShellNavKind.Mailbox or ShellNavKind.Outbox) parent.IsExpanded = true;
        await WaitAsync(() => tree.GetVisualDescendants().OfType<TreeViewItem>()
            .Any(n => n.DataContext == target && n.IsEffectivelyVisible), "expand " + kind);
        tree.SelectedItem = target;
        await WaitAsync(() => Compose.SelectedAccountId == accountId && Browse.SelectedAccountId == accountId
            && !Browse.ShowingUnifiedInbox && Browse.ShowingOutbox == (kind == ShellNavKind.Outbox)
            && Editor.IsEnabled && !Editor.IsVisible, "navigate " + kind);
    }

    public async Task NewAsync()
    {
        Press("ComposeButton");
        await WaitAsync(() => Editor.IsEffectivelyVisible && Editor.IsEnabled && Compose.SelectedDraftId is null,
            "new draft");
    }

    public async Task SelectDraftAsync(Guid draftId)
    {
        if (!Editor.IsVisible) await NewAsync();
        var drafts = Get<ComboBox>("DraftsCombo");
        Assert.IsTrue(drafts.IsEffectivelyVisible && drafts.IsEffectivelyEnabled);
        drafts.SelectedItem = drafts.Items.OfType<DraftInfo>().Single(d => d.Id == draftId);
        await WaitAsync(() => Editor.IsVisible && Editor.IsEnabled && Compose.SelectedDraftId == draftId, "open draft");
    }

    public async Task FromMessageAsync(string label)
    {
        Rows.SelectedItem = Rows.Items.OfType<ThreadRow>().Single(x => x.Thread is not null);
        var more = Get<Button>("ReadingMoreButton");
        await WaitAsync(() => Browse.SelectedMessageId is not null && more.IsEffectivelyVisible && Editor.IsEnabled,
            "read message");
        more.Focus();
        var menu = (MenuFlyout)more.Flyout!;
        menu.ShowAt(more);
        await WaitAsync(() => menu.IsOpen, "reading menu");
        var item = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == label);
        Assert.IsTrue(item.IsVisible && item.IsEnabled);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        await WaitAsync(() => Editor.IsVisible && Editor.IsEnabled && Compose.SelectedDraftId is not null, label);
    }

    public async Task SendAsync()
    {
        Press("SendDraftButton");
        await WaitAsync(() => Editor.IsEnabled, "queue");
        Assert.IsFalse(Editor.IsVisible, Status);
    }

    public async Task SyncAsync()
    {
        await ShellHost.WaitForRowsAsync(Rows, () => Press("SyncButton"));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    public async Task CloseAndPersistAsync()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var owner = new App();
        typeof(App).GetField("_core", flags)!.SetValue(owner, Core);
        typeof(App).GetField("_shell", flags)!.SetValue(owner, View);
        var close = typeof(App).GetMethod("OnMainWindowClosing", flags)!
            .CreateDelegate<EventHandler<WindowClosingEventArgs>>(owner);
        Window.Closing += close;
        try
        {
            Window.Close();
            await ShellHost.UntilAsync(() => !Window.IsVisible);
            Assert.IsFalse(Window.IsVisible, Status);
            typeof(App).GetMethod("DisposeCore", flags)!.CreateDelegate<Action>(owner)();
        }
        finally { Window.Closing -= close; }
    }

    public void Dispose()
    {
        if (Window.IsVisible) Window.Close();
    }
}

internal sealed class JourneyEvidence(string scenario)
{
    private readonly string? _folder = Environment.GetEnvironmentVariable("MAILTIDE_DAILY_EVIDENCE")
        is { Length: > 0 } root ? Directory.CreateDirectory(Path.Combine(root, "ui", scenario, Guid.NewGuid().ToString("N"))).FullName : null;

    public void Frame(JourneyWindow ui, string stage)
    {
        ui.Window.UpdateLayout();
        using var frame = ui.Window.CaptureRenderedFrame();
        Assert.IsNotNull(frame);
        Assert.IsTrue(frame.PixelSize.Width > 0 && frame.PixelSize.Height > 0);
        if (_folder is not null)
            frame.Save(Path.Combine(_folder, stage + ".png"), PngBitmapEncoderOptions.Default);
    }

    public void Write<T>(string stage, T value)
    {
        if (_folder is null) return;
        using var output = new FileStream(Path.Combine(_folder, stage + ".json"), FileMode.CreateNew);
        JsonSerializer.Serialize(output, value);
    }
}
