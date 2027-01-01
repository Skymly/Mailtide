using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mailtide.Core;

namespace Mailtide.UI;

public partial class MailShellView
{
    private DraftConflict? _draftConflict;

    internal bool ProtectConflictingDraft(Window window)
    {
        if (!ComposeSurface.IsVisible) return false;
        if (_draftConflict is not null)
        {
            SetStatus("Your changes are only in this window. Resolve the draft conflict or close the local version first.");
            ComposeBodyBox.Focus();
            return true;
        }

        if (_compose?.SelectedDraftId is null || _editorChange?.Saved == true || (_queueingDraft && !_composeDirty))
            return false;
        if (_editorChange is not null) return true;
        var content = ReadEditor().Content();
        if (_compose.MatchesEditor(content)) return false;
        // The exit snapshot cancels unpublished file selection and releases its lease.
        if (_compose.IsChoosingAttachments) return false;
        if (_queueingDraft || _changingSender)
        {
            SetStatus("Wait for the current draft operation to finish before closing.");
            return true;
        }

        // A conflict can first surface on the final write, before the autosave tick.
        _ = SaveBeforeCloseAsync(window, _compose, content);
        return true;
    }

    private async Task SaveBeforeCloseAsync(Window window, ComposeOutboxShell compose, DraftContent content)
    {
        using var change = BeginEditorChange();
        var context = compose.DraftContext;
        var save = compose.CaptureExitSave(content);
        await Task.Yield(); // Let the cancelled Closing event unwind before any retry.
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var token = deadline.Token;
            await Task.Run(() => save(token), token).WaitAsync(token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (ex is InvalidOperationException && context == compose.DraftContext
                && await DetectDraftConflictAsync().ConfigureAwait(true)) return;
            SetStatus("Could not confirm the draft was saved. Keep a copy of your input and retry closing.");
            return;
        }

        if (context != compose.DraftContext || !compose.MatchesEditor(ReadEditor().Content())) return;
        _composeDirty = false;
        change.Saved = true;
        window.Close();
    }

    private async Task<bool> DetectDraftConflictAsync(bool refresh = false)
    {
        if (!refresh && _draftConflict is not null) return true;
        try
        {
            var conflict = await RequireCompose().InspectConflictAsync().ConfigureAwait(true);
            if (conflict is null) return false;
            PresentDraftConflict(conflict);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The original save/queue command is still rejected. Never use a
            // failed diagnostic read as permission to advance the editor.
            SetStatus("Cannot read Drafts. Keep a copy of your input and retry.");
            return true;
        }
    }

    private void PresentDraftConflict(DraftConflict? conflict)
    {
        _draftConflict = conflict;
        SaveDraftCopyButton.IsVisible = conflict is { Kind: not DraftConflictKind.AccountRemoved };
        if (!SaveDraftCopyButton.IsVisible) ClearReselectedFiles();
        DraftConflictBar.IsVisible = conflict is not null;
        ComposeFromBox.IsEnabled = DraftsCombo.IsEnabled = conflict is null;
        SendDraftButton.IsEnabled = AttachDraftButton.IsEnabled = DraftAttachmentsList.IsEnabled = conflict is null;
        DiscardDraftButton.Content = conflict is null ? "Discard" : "Close local version…";
        DraftConflictPreview.Text = DraftConflictText.Text = "";
        if (conflict is null) return;

        _autosaveTimer.Stop();
        var reason = conflict.Kind switch
        {
            DraftConflictKind.Edited => "Draft changed in another window.",
            DraftConflictKind.Deleted => "Draft deleted or moved to Outbox.",
            DraftConflictKind.AccountRemoved => "Account removed. Copy your text before closing.",
            DraftConflictKind.AttachmentsChanged => "Attachments changed in another window.",
            DraftConflictKind.AttachmentUnavailable => "Attachment unavailable or its contents changed.",
            _ => throw new ArgumentOutOfRangeException(nameof(conflict)),
        };
        DraftConflictText.Text = reason + " Your edits are only in this window.";
        ReloadDraftButton.IsVisible = conflict.Latest is not null;
        DraftConflictPreview.IsVisible = conflict.Latest is not null;
        if (conflict.Latest is { } latest)
        {
            var draft = latest.Draft;
            var names = string.Join(", ", latest.Attachments.Take(3).Select(a => Clip(a.FileName, 50)));
            var to = string.Join(", ", draft.ToAddresses.Take(2).Select(a => Clip(a, 70)));
            DraftConflictPreview.Text = $"Saved version · {Clip(draft.Subject, 70)} · To {to} · "
                + $"{latest.Attachments.Count} file(s) {names}\n{Clip(draft.BodyText, 140)}";
        }
        SetStatus(reason);
        static string Clip(string value, int limit) =>
            (value.Length > limit ? value[..limit] + "…" : value).ReplaceLineEndings(" ");
    }

    private void OnContinueDraftClick(object? sender, RoutedEventArgs e)
    {
        if (_draftConflict is null) return;
        RestoreEditorFocus();
        SetStatus("Keep editing here. Autosave and sending are paused until you resolve the conflict.");
    }

    private void RestoreEditorFocus()
    {
        // Visibility, enabled state and a closing overlay can all be pending
        // in this dispatcher turn. Don't steal focus from the next editor.
        var context = RequireCompose().DraftContext;
        ComposeBodyBox.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (RequireCompose().DraftContext == context && _editorChange is null && !_queueingDraft
                && ComposeSurface.IsEffectivelyVisible && ComposeSurface.IsEffectivelyEnabled)
                ComposeBodyBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    private async void OnReloadDraftClick(object? sender, RoutedEventArgs e)
    {
        if (_draftConflict is not { Latest: not null } reviewed || _editorChange is not null) return;
        try
        {
            using var change = BeginEditorChange();
            var input = ReadEditor();
            if (!await ConfirmAsync("Reload saved version?",
                    "This replaces the text, recipients and attachments in this window. Unsaved changes will be lost.",
                    "Reload now").ConfigureAwait(true)) return;
            if (_draftConflict != reviewed || ReadEditor() != input)
            {
                SetStatus("Your input changed. Review it before reloading.");
                return;
            }
            var current = await RequireCompose().ReadConfirmedVersionAsync(reviewed).ConfigureAwait(true);
            if (_draftConflict != reviewed || ReadEditor() != input)
            {
                SetStatus("Your input changed while reloading. Review it before trying again.");
                return;
            }
            if (current is null)
            {
                await DetectDraftConflictAsync(refresh: true).ConfigureAwait(true);
                SetStatus("Draft changed again. Review the latest version before reloading.");
                return;
            }
            RequireCompose().AcceptReload(reviewed, current);
            change.Saved = true;
            PresentDraftConflict(null);
            FillComposeFromDraft(current.Draft);
            BindLists();
            SetStatus(current.FilesIntact ? "Loaded the saved version."
                : "The saved draft has an unreadable attachment. Remove or replace it before sending.");
        }
        catch (Exception ex) { SetStatus(ex.Message); }
        finally { RestoreEditorFocus(); }
    }

    private async Task CloseLocalVersionAsync()
    {
        try
        {
            using var change = BeginEditorChange();
            var input = ReadEditor();
            if (!await ConfirmAsync("Close local version?",
                    "Discard only the edits in this window? Saved drafts and queued mail will remain unchanged.",
                    "Discard").ConfigureAwait(true)) return;
            if (ReadEditor() != input)
            {
                SetStatus("Your input changed. Review it before closing.");
                return;
            }
            change.Saved = true;
            if (_draftConflict?.Kind == DraftConflictKind.AccountRemoved) RequireCompose().ClearSelection();
            else RequireCompose().StartNewDraft();
            PresentDraftConflict(null);
            ClearComposeFields();
            ShowReadSurface();
            BindLists();
            SetStatus("Closed the local version.");
        }
        catch (Exception ex) { SetStatus(ex.Message); }
        finally { if (ComposeSurface.IsVisible) RestoreEditorFocus(); }
    }
}
