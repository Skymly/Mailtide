using Avalonia.Controls;
using Avalonia.Interactivity;
using Mailtide.Core;

namespace Mailtide.UI;

public partial class SavedSearchDialog : UserControl
{
    private sealed record Choice(SavedSearch? Item, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly TaskCompletionSource<SavedSearch?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly BrowseShell _browse;
    private readonly string _input;
    private readonly List<SavedSearch> _items;
    private readonly IReadOnlyList<SearchMailbox> _scopes;
    private CancellationTokenSource? _writing;
    private bool _selecting;

    internal bool ContainsRemovedAccounts(IReadOnlyList<AccountInfo> accounts) =>
        _scopes.Any(s => accounts.All(a => a.Id != s.Owner))
        || _items.Any(s => accounts.All(a => a.Id != s.AccountId));

    internal Task<SavedSearch?> Completion => _completion.Task;
    internal Control First => _items.Count == 0 && SavedMailbox.SelectedItem is not null ? SavedName : SavedPicker;
    internal bool ChangedActive { get; private set; }
    internal SavedSearch? Active { get; private set; }

    private SavedSearch? Selected => (SavedPicker.SelectedItem as Choice)?.Item;
    private SearchMailbox? Mailbox => SavedMailbox.SelectedItem as SearchMailbox;

    public SavedSearchDialog()
    {
        // The designer and Avalonia resource loader use the empty editor.
        _browse = null!;
        _input = "";
        _items = [];
        _scopes = [];
        InitializeComponent();
    }

    internal SavedSearchDialog(BrowseShell browse, SearchMenu menu, string input) : this()
    {
        _browse = browse;
        _input = input;
        _items = menu.Searches.ToList();
        _scopes = menu.Mailboxes;
        Active = browse.ActiveSavedSearch;
        SavedMailbox.ItemsSource = _scopes;
        SavedWarning.IsVisible = menu.Unreadable > 0;
        SavedWarning.Text = $"{menu.Unreadable} saved searches could not be read. Their data was left intact.";
        SavedPicker.SelectionChanged += (_, _) => Choose();
        SavedMailbox.SelectionChanged += (_, _) => Update();
        SavedName.TextChanging += (_, _) => Update();
        SavedQuery.TextChanging += (_, _) => Update();
        Populate(Active?.Id);
        if (Active is not null && Selected == Active) SavedQuery.Text = input;
    }

    private SearchMailbox? Scope(Guid? id) => _scopes.FirstOrDefault(m => m.Id == id);

    private void Populate(Guid? select)
    {
        var choices = new List<Choice> { new(null, "+ New search") };
        foreach (var item in _items)
        {
            var label = Scope(item.MailboxId)?.Label ?? $"Unavailable mailbox · {item.OriginalPath}";
            choices.Add(new(item, $"{item.Name} · {label}"));
        }
        _selecting = true;
        SavedPicker.ItemsSource = choices;
        SavedPicker.SelectedItem = choices.FirstOrDefault(c => c.Item?.Id == select) ?? choices[0];
        _selecting = false;
        Choose();
    }

    private void Choose()
    {
        if (_selecting) return;
        _selecting = true;
        var item = Selected;
        SavedMailbox.IsEnabled = item is null;
        SavedMailbox.SelectedItem = Scope(item?.MailboxId ?? _browse.SelectedMailboxId);
        SavedName.Text = item?.Name ?? "";
        SavedQuery.Text = item?.Query ?? _input;
        SaveSearch.IsVisible = item is null;
        RunSearch.IsVisible = RenameSearch.IsVisible = UpdateSearch.IsVisible = DeleteSearch.IsVisible = item is not null;
        _selecting = false;
        Update();
    }

    private void Update()
    {
        if (_selecting) return;
        var item = Selected;
        var rename = item is not null && item.Name != SavedName.Text;
        var edit = item is not null && item.Query != SavedQuery.Text;
        var valid = !string.IsNullOrWhiteSpace(SavedName.Text) && !string.IsNullOrWhiteSpace(SavedQuery.Text);
        SaveSearch.IsEnabled = Mailbox is not null && valid;
        RunSearch.IsEnabled = !rename && !edit;
        RenameSearch.IsEnabled = Mailbox is not null && valid && rename && !edit;
        UpdateSearch.IsEnabled = Mailbox is not null && valid && edit && !rename;
        DeleteSearch.IsEnabled = !rename && !edit;
        MailboxLabel.Text = Mailbox?.Label;
        MailboxLabel.IsVisible = Mailbox?.Label.Length > 50;
        SavedStatus.Text = Mailbox is null
            ? item is null ? "Select the account and mailbox for this search."
                : "This mailbox is unavailable. Delete this search or choose New search."
            : rename && edit ? "Change the name and conditions separately."
            : item is null ? "Saving only stores these conditions. Recent searches are separate."
            : "Run searches the current mail. Changes are saved only when you confirm them.";
    }

    private async void OnWrite(object? sender, RoutedEventArgs e)
    {
        if (_writing is not null) return;
        using var operation = new CancellationTokenSource();
        _writing = operation;
        // Keep Escape and Tab routed to the overlay while the form is disabled.
        CloseSearch.Focus();
        Form.IsEnabled = ConfirmSearchDelete.IsEnabled = false;
        try
        {
            var ct = operation.Token;
            var item = Selected;
            var name = SavedName.Text ?? "";
            var query = SavedQuery.Text ?? "";
            SavedSearch? next;
            if (sender == ConfirmSearchDelete && item is not null)
            {
                await _browse.DeleteSearchAsync(item, ct);
                next = null;
            }
            else if (sender == SaveSearch && Mailbox is { } mailbox && item is null)
                next = await _browse.SaveSearchAsync(mailbox, name, query, ct);
            else if (sender == RenameSearch && item is not null)
                next = await _browse.RenameSearchAsync(item, name, ct);
            else if (sender == UpdateSearch && item is not null)
                next = await _browse.ChangeSearchAsync(item, query, ct);
            else return;

            if (item is not null && item.Id == Active?.Id)
            {
                Active = next;
                ChangedActive = true;
            }
            if (item is not null) _items.Remove(item);
            if (next is not null) _items.Add(next);
            ConfirmSearchDelete.IsVisible = false;
            Populate(next?.Id);
            SavedStatus.Text = next is null ? "Search deleted. Your messages are unchanged." : "Saved on this device.";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SavedStatus.Text = ex is ArgumentException or InvalidOperationException
                ? ex.Message : "Could not save changes. Close and reopen Saved searches to check.";
        }
        finally
        {
            _writing = null;
            Form.IsEnabled = !ConfirmSearchDelete.IsVisible;
            ConfirmSearchDelete.IsEnabled = true;
            if (operation.IsCancellationRequested) Cancel();
        }
    }

    private void OnAskDelete(object? sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        Form.IsEnabled = false;
        ConfirmSearchDelete.IsVisible = true;
        SavedStatus.Text = "Delete this saved search? This keeps all messages in the mailbox.";
        CloseSearch.Focus();
    }

    private void OnRun(object? sender, RoutedEventArgs e) => _completion.TrySetResult(Selected);
    private void OnClose(object? sender, RoutedEventArgs e) => Cancel();

    internal void Cancel()
    {
        if (_writing is { } pending) pending.Cancel();
        else _completion.TrySetResult(null);
    }
}
