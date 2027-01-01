using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Mailtide.UI;

public partial class MailShellView
{
    private void OnBatchModeClick(object? sender, RoutedEventArgs e)
    {
        var browse = RequireBrowse();
        if (browse.BatchActive)
        {
            ExitBatch(focusList: true);
        }
        else if (_editingSearchIn is null && browse.BeginBatch())
        {
            ClearPendingThreadDrag();
            BindCurrentBatch();
            ThreadsList.Focus();
        }
    }

    private void ExitBatch(bool focusList)
    {
        RequireBrowse().EndBatch();
        BindCurrentBatch();
        if (focusList) ThreadsList.Focus();
    }

    private void BindCurrentBatch()
    {
        _suppressSelectionHandlers = true;
        try
        {
            BindBatchSelection(ThreadsList.Items.OfType<ThreadRow>().ToList(), RequireBrowse());
        }
        finally
        {
            _suppressSelectionHandlers = false;
        }
    }

    private void BindBatchSelection(IReadOnlyList<ThreadRow> rows, BrowseShell browse, Guid? reviewed = null)
    {
        ThreadsList.SelectionMode = browse.BatchActive
            ? SelectionMode.Multiple | SelectionMode.Toggle
            : SelectionMode.Single;
        if (browse.BatchActive)
        {
            ThreadsList.SelectedItems!.Clear();
            foreach (var row in rows)
            {
                if (row.Thread is not null && browse.IsBatchSelected(row.Id))
                    ThreadsList.SelectedItems.Add(row);
            }
        }
        else
        {
            var pending = browse.ShowingOutbox && reviewed is not null
                ? rows.FirstOrDefault(row => row.OutboxItem?.Id == reviewed)
                : null;
            ThreadsList.SelectedItem = pending ?? SelectThreadRow(rows, browse);
        }
        BindBatchCommands();
    }

    private void OnBatchPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_suppressSelectionHandlers && _browse is { BatchActive: false }
            && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0
            && e.GetCurrentPoint(ThreadsList).Properties.IsLeftButtonPressed
            && FindAncestorData<ThreadRow>(e.Source)?.Thread is not null)
        {
            // Switch before ListBox processes the click. Keep the currently focused row as range anchor.
            EnterRangeSelection();
        }
    }

    private void EnterRangeSelection()
    {
        if (_editingSearchIn is not null || !RequireBrowse().BeginBatch()) return;
        ClearPendingThreadDrag();
        ThreadsList.SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle;
        ReadBatchSelection();
    }

    private bool HandleBatchKey(KeyEventArgs e)
    {
        if (_browse is not { } browse) return false;
        if (e.Key == Key.Escape && browse.BatchActive)
        {
            e.Handled = true;
            if (browse.BatchRunning) browse.CancelBatch();
            else ExitBatch(focusList: true);
            return true;
        }

        if (!IsInside(ThreadsList, e.Source) && !ThreadsList.IsFocused)
        {
            // Focus can be on the batch toolbar or in the reader. A shortcut
            // for the retained single selection must not escape multiple mode.
            if (browse.BatchActive && MailShellShortcuts.FromKey(e.Key, e.KeyModifiers, e.Source is TextBox, false)
                is MailShellShortcut.Delete or MailShellShortcut.Move or MailShellShortcut.Flag or MailShellShortcut.MarkUnread)
            {
                e.Handled = true;
                return true;
            }
            return false;
        }
        if (!browse.BatchActive &&
            ((e.KeyModifiers == KeyModifiers.Control && e.Key is Key.A or Key.Space)
             || (e.KeyModifiers == KeyModifiers.Shift && e.Key is Key.Up or Key.Down)))
        {
            EnterRangeSelection();
        }
        if (!browse.BatchActive) return false;

        // Let ListBox handle range selection, focus, Space and Ctrl+A. Suppress destructive
        // single-conversation shortcuts while the list owns a multiple selection.
        if (e.Key == Key.Delete) e.Handled = true;
        return true;
    }

    private void ReadBatchSelection()
    {
        var browse = RequireBrowse();
        browse.SelectBatchThreads(ThreadsList.SelectedItems!.OfType<ThreadRow>()
            .Where(row => row.Thread is not null).Select(row => row.Id));
        BindBatchCommands();
    }

    private void BindBatchCommands()
    {
        var browse = RequireBrowse();
        BatchModeButton.IsVisible = browse.BatchActive || browse.CanBeginBatch;
        BatchModeButton.Content = browse.BatchActive ? "Done" : "Select";
        BatchModeButton.IsEnabled = !browse.BatchRunning && _editingSearchIn is null;
        ThreadsList.IsEnabled = !browse.BatchRunning;
        BatchPanel.IsVisible = browse.BatchActive;
        if (!browse.BatchActive) return;

        var threads = browse.BatchThreadCount == 1 ? "1 conversation" : $"{browse.BatchThreadCount} conversations";
        var messages = browse.BatchMessageCount == 1 ? "1 message" : $"{browse.BatchMessageCount} messages";
        var scope = browse.RetryAction is not null ? "Failed or cancelled messages only"
            : browse.SearchQuery.Length == 0 ? "All messages at selection time" : "Matching messages only";
        if (browse.BatchRetryCount > browse.BatchMessageCount)
            scope = $"Retry includes {browse.BatchRetryCount - browse.BatchMessageCount} hidden by this filter.";
        if (browse.BatchSelectionNotice is { } notice)
            scope += "\n" + notice;
        BatchCountText.Text = $"{threads} · {messages}\n{scope}";
        BatchCommands.IsEnabled = browse.BatchMessageCount != 0 && !browse.BatchRunning;
        BatchArchive.IsEnabled = browse.ArchiveUnavailableReason is null;
        BatchArchiveHint.Text = browse.ArchiveUnavailableReason;
        BatchArchiveHint.IsVisible = !BatchArchive.IsEnabled;
        BatchCancel.IsVisible = browse.BatchRunning;
        BatchRetry.IsVisible = browse.RetryAction is not null && !browse.BatchRunning;
        BatchRetry.IsEnabled = browse.RetryAction != BatchAction.Archive || BatchArchive.IsEnabled;
        BatchRetry.Content = $"Retry {browse.RetryAction} ({browse.BatchRetryCount})";
        BatchStatus.IsVisible = browse.BatchRunning || browse.LastBatchResult is not null;
        if (browse.BatchRunning)
        {
            BatchStatus.Text = "Applying changes…";
        }
        else if (browse.LastBatchResult is { } result)
        {
            BatchStatus.Text = result.Summary();
        }
    }

    private void OnBatchCancel(object? sender, RoutedEventArgs e) => RequireBrowse().CancelBatch();

    private async void OnBatchClick(object? sender, RoutedEventArgs e)
    {
        var browse = RequireBrowse();
        if (browse.BatchRunning || !browse.BatchActive) return;
        try
        {
            var command = sender is Button { Tag: string tag } && Enum.TryParse<BatchAction>(tag, out var action)
                ? browse.ApplyBatchAsync(action)
                : browse.RetryBatchAsync();
            BindBatchCommands();
            await command;
            BindLists(rebindCompose: ComposeSurface?.IsVisible != true);
            if (browse.BatchActive) ThreadsList.Focus();
        }
        catch (Exception)
        {
            SetStatus("Changes could not be refreshed. Sync and check the mailbox before continuing.");
            BindBatchCommands();
        }
    }
}
