using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Mailtide.Core;

namespace Mailtide.UI;

public partial class MailShellView
{
    private readonly Dictionary<Guid, IStorageFile> _reselectedFiles = [];
    private DraftAttachmentInfo? _missingOriginal;

    private CancellationTokenSource? _savingCopy;

    private void OnCancelDraftCopyClick(object? sender, RoutedEventArgs e)
    {
        _savingCopy?.Cancel();
        CancelDraftCopyButton.IsEnabled = false;
        SetStatus("Cancel requested. Waiting for the current file or save to finish.");
    }

    private void ClearReselectedFiles()
    {
        _missingOriginal = null;
        RequireCompose().ForgetCopyCheck();
        SaveDraftCopyButton.Content = "Save as new draft";
        ReselectDraftFileButton.IsVisible = false;
        foreach (var file in _reselectedFiles.Values) ReleasePickerItem(file);
        _reselectedFiles.Clear();
    }

    private async void OnReselectDraftFileClick(object? sender, RoutedEventArgs e)
    {
        if (_editorChange is not null || _missingOriginal is not { } file || _draftConflict is null) return;
        try
        {
            using var change = BeginEditorChange();
            var top = TopLevel.GetTopLevel(this) ?? throw new InvalidOperationException("Window unavailable.");
            var selection = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose the original attachment",
                AllowMultiple = false,
            }).ConfigureAwait(true);
            if (selection.Count == 0) return;
            if (_missingOriginal != file || selection.Count != 1)
            {
                foreach (var item in selection) ReleasePickerItem(item);
                return;
            }
            if (_reselectedFiles.Remove(file.Id, out var old)) ReleasePickerItem(old);
            _reselectedFiles.Add(file.Id, selection[0]);
            DraftConflictText.Text = $"Selected {selection[0].Name} for {file.FileName}. "
                + "Choose Save as new draft to verify the contents and save all files together.";
        }
        catch (Exception) { SetStatus("Could not select the original attachment. Your edits remain in this window."); }
        finally { RestoreEditorFocus(); }
    }

    private async void OnSaveDraftCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_editorChange is not null || _savingCopy is not null
            || _draftConflict is not { Kind: not DraftConflictKind.AccountRemoved } conflict) return;
        using var cancel = new CancellationTokenSource();
        EditorChange? change = null;
        try
        {
            change = BeginEditorChange();
            var fields = ReadEditor();
            _savingCopy = cancel;
            CancelDraftCopyButton.IsEnabled = CancelDraftCopyButton.IsVisible = true;
            await RequireCompose().SaveDraftCopyAsync(conflict, fields.Content(), OpenReselectedAsync,
                cancel.Token).ConfigureAwait(true);
            _composeDirty = fields != ReadEditor() || !RequireCompose().MatchesEditor(fields.Content());
            change.Saved = !_composeDirty;
            PresentDraftConflict(null);
            BindLists();
            SetStatus(_composeDirty ? "Copy saved. Your newer edits still need to be saved."
                : "Saved as a new draft in the original account.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            SetStatus("Canceled. Your edits remain in this window.");
        }
        catch (DraftCopyCheckException)
        {
            SaveDraftCopyButton.Content = "Check saved copy";
            ReselectDraftFileButton.IsVisible = false;
            DraftConflictText.Text = "Save result unknown. Check the saved copy before continuing.";
        }
        catch (DraftCopyFileException ex)
        {
            // The account can disappear while opening the selected file.
            // Only offer reselection if the original account still exists.
            await DetectDraftConflictAsync(refresh: true).ConfigureAwait(true);
            if (_draftConflict?.Kind == DraftConflictKind.AccountRemoved) return;
            if (_reselectedFiles.Remove(ex.File.Id, out var invalid)) ReleasePickerItem(invalid);
            _missingOriginal = ex.File;
            ReselectDraftFileButton.IsVisible = ex.CanReselect;
            DraftConflictText.Text = $"Could not verify {ex.File.FileName}. No copy saved. "
                + (ex.CanReselect ? "Reselect the original file or copy your text."
                    : "The original contents are unknown. Copy your text before closing.");
            SetStatus("Your local edits remain in this window.");
        }
        catch (Exception)
        {
            await DetectDraftConflictAsync(refresh: true).ConfigureAwait(true);
            if (_draftConflict?.Kind == DraftConflictKind.AccountRemoved) return;
            RequireCompose().ForgetCopyCheck();
            SaveDraftCopyButton.Content = "Save as new draft";
            SetStatus("Check Drafts before retrying. Your edits remain in this window.");
        }
        finally
        {
            _savingCopy = null;
            change?.Dispose();
            CancelDraftCopyButton.IsVisible = false;
            RestoreEditorFocus();
        }
    }

    private async Task<Stream?> OpenReselectedAsync(DraftAttachmentInfo file, CancellationToken ct)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            return _reselectedFiles.TryGetValue(file.Id, out var item)
                ? await item.OpenReadAsync().ConfigureAwait(true) : null;
        });
    }
}
