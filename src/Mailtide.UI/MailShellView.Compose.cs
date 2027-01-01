using Mailtide.Core;

namespace Mailtide.UI;

public partial class MailShellView
{
    private EditorChange? _editorChange;

    // Read every control in the same dispatcher turn. TextChanged can still
    // be queued when a notification, Close or a second command arrives.
    private sealed record EditorFields(string To, string Cc, string Bcc, string Subject, string Text, string? Html)
    {
        public DraftContent Content() => new(MailAddresses.Parse(To), Subject, Text)
        {
            CcAddresses = MailAddresses.Parse(Cc),
            BccAddresses = MailAddresses.Parse(Bcc),
            BodyHtml = Html,
        };
    }

    private EditorFields ReadEditor() => new(ComposeToBox.Text ?? "", ComposeCcBox.Text ?? "",
        ComposeBccBox.Text ?? "", ComposeSubjectBox.Text ?? "", ComposeBodyBox.Text ?? "",
        string.IsNullOrWhiteSpace(ComposeHtmlBox.Text) ? null : ComposeHtmlBox.Text);

    private sealed class EditorChange(MailShellView view) : IDisposable
    {
        public bool Saved { get; set; }

        public void Dispose()
        {
            if (view._editorChange != this) return;
            view._editorChange = null;
            view.ComposeSurface.IsEnabled = true;
            if (view._draftConflict is null && view._composeDirty && view.ComposeSurface.IsVisible)
                view._autosaveTimer.Start();
        }
    }

    private EditorChange BeginEditorChange()
    {
        if (_editorChange is not null || _changingSender || _queueingDraft || RequireCompose().IsChoosingAttachments)
            throw new InvalidOperationException("Wait for the current draft operation to finish.");
        _editorChange = new EditorChange(this);
        _autosaveTimer.Stop();
        ComposeSurface.IsEnabled = false;
        return _editorChange;
    }

    private async Task<EditorChange> LeaveComposerAsync()
    {
        if (_draftConflict is not null)
            throw new InvalidOperationException("Resolve the draft conflict or close your local version before leaving.");
        var change = BeginEditorChange();
        try
        {
            if (ComposeSurface.IsVisible)
            {
                var compose = RequireCompose();
                var context = compose.DraftContext;
                var revision = _composeRevision;
                var fields = ReadEditor();
                if (IsComposeBlank())
                {
                    if (compose.SelectedDraftId is { } id)
                    {
                        await compose.DiscardDraftAsync(id).ConfigureAwait(true);
                        if (context + 1 != compose.DraftContext || compose.SelectedDraftId is not null)
                            throw new InvalidOperationException("Draft changed. Check it before continuing.");
                    }
                    else if (!compose.CanSkipBlankDraft)
                    {
                        throw new InvalidOperationException("Wait for the current draft save to finish.");
                    }
                }
                else if (_composeDirty || !compose.MatchesEditor(fields.Content()))
                {
                    await SaveComposeDraftAsync().ConfigureAwait(true);
                }

                if (revision != _composeRevision || fields != ReadEditor())
                {
                    _composeDirty = true;
                    throw new InvalidOperationException("Draft changed while saving. Review the latest input before leaving.");
                }
            }

            change.Saved = true;
            return change;
        }
        catch (Exception ex)
        {
            change.Dispose();
            if (ex is InvalidOperationException && !change.Saved) await DetectDraftConflictAsync().ConfigureAwait(true);
            throw;
        }
    }
}
