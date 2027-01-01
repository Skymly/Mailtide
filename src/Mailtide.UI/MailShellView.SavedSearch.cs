using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Mailtide.UI;

public partial class MailShellView
{
    private bool _openingSavedSearch;
    private SavedSearchDialog? _savedDialog;
    private Task? _savedDialogClose;

    private void BindSavedSearch(BrowseShell browse)
    {
        var unavailable = browse.SavedScopeUnavailable;
        MessageSearchBox.IsReadOnly = unavailable;
        UnreadFilterButton.IsEnabled = FlaggedFilterButton.IsEnabled = AttachmentFilterButton.IsEnabled = !unavailable;
        SyncButton.IsEnabled = ComposeButton.IsEnabled = !unavailable;
        SavedSearchButton.IsVisible = !browse.ShowingOutbox;
        SavedSearchButton.IsEnabled = !browse.BatchRunning;
        SavedScope.IsVisible = browse.SavedSearchNotice is not null;
        LeaveSavedSearch.IsVisible = browse.CanReturnFromSavedSearch;
        SavedScopeText.Text = browse.SavedSearchNotice;
        ToolTip.SetTip(SavedScopeText, browse.SavedSearchNotice);
    }

    private async void OnSavedSearchClick(object? sender, RoutedEventArgs e)
    {
        var browse = RequireBrowse();
        if (_openingSavedSearch || browse.ShowingOutbox || browse.BatchRunning) return;
        _openingSavedSearch = true;
        _searchTimer.Stop();
        browse.InvalidateSearch();
        HideSearchHistory();
        var navigation = browse.NavigationVersion;
        var input = MessageSearchBox.Text ?? "";
        try
        {
            var menu = await browse.ReadSavedSearchesAsync();
            if (navigation != browse.NavigationVersion) return;
            if (browse.ActiveSavedSearch is { } current && (!menu.Searches.Contains(current)
                || menu.Mailboxes.All(m => m.Id != current.MailboxId)))
            {
                // A peer may have removed the owner before a refresh reached
                // this window. Never offer its query to a different mailbox.
                input = "";
                _editingSearchIn = null;
                await RefreshAfterAccountWorkAsync();
                if (navigation != browse.NavigationVersion || browse.Accounts.Count == 0) return;
            }
            var dialog = new SavedSearchDialog(browse, menu, input);
            _savedDialog = dialog;
            var show = AvaloniaOverlayDialog.ShowAsync(this, dialog, dialog.Completion, dialog.First, dialog.Cancel);
            _savedDialogClose = show;
            var selected = await show;
            if (dialog.ContainsRemovedAccounts(browse.Accounts)) return;
            if (navigation != browse.NavigationVersion || TopLevel.GetTopLevel(this) is null) return;
            if (selected is null && !dialog.ChangedActive) return;
            selected ??= dialog.Active;
            using var change = await LeaveComposerAsync();
            _editingSearchIn = null;
            HideSearchHistory();
            if (selected is not null) await browse.RunSavedSearchAsync(selected);
            else await browse.SearchAsync("");
            if (navigation != browse.NavigationVersion || _editingSearchIn is not null) return;
            await RestoreSearchAccountAsync();
            if (navigation != browse.NavigationVersion) return;
            ShowReadSurface();
            BindLists();
            if (browse.ActiveSavedSearch is not null) ThreadsList.Focus();
            else if (SavedScope.IsVisible) LeaveSavedSearch.Focus();
        }
        catch (Exception ex) { SetStatus(ex.Message); }
        finally
        {
            _savedDialog = null;
            _savedDialogClose = null;
            _openingSavedSearch = false;
            if (_editingSearchIn == browse.NavigationVersion) _searchTimer.Start();
        }
    }

    private async Task RestoreSearchAccountAsync()
    {
        var browse = RequireBrowse();
        var compose = RequireCompose();
        if (browse.SelectedAccountId is { } account && compose.SelectedAccountId != account)
            await compose.SelectAccountAsync(account);
        else if (browse.SelectedAccountId is null && !browse.ShowingUnifiedInbox)
        {
            compose.ClearSelection();
            await browse.LoadAccountsAsync();
        }
    }

    private async Task ApplySearchInputAsync(string query)
    {
        var browse = RequireBrowse();
        var returning = string.IsNullOrWhiteSpace(query) && browse.SavedSearchNotice is not null;
        await browse.SearchAsync(query);
        if (returning && !ComposeSurface.IsVisible && browse.ActiveSavedSearch is null)
            await RestoreSearchAccountAsync();
    }

    private async void OnLeaveSavedSearch(object? sender, RoutedEventArgs e) =>
        await ClearSearchAsync(focusList: true);
}
