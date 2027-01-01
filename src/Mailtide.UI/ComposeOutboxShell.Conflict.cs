using Mailtide.Core;

namespace Mailtide.UI;

internal enum DraftConflictKind
{
    Edited,
    Deleted,
    AccountRemoved,
    AttachmentsChanged,
    AttachmentUnavailable,
}

internal sealed record DraftConflict(long Context, DraftConflictKind Kind, DraftSnapshot? Latest);

public sealed partial class ComposeOutboxShell
{
    private (long Context, DraftCopyRequest Request)? _pendingCopy;

    internal void ForgetCopyCheck() => _pendingCopy = null;

    private static bool SameFiles(IReadOnlyList<DraftAttachmentInfo> left, IReadOnlyList<DraftAttachmentInfo> right) =>
        left.Count == right.Count && left.OrderBy(p => p.Id).SequenceEqual(right.OrderBy(p => p.Id));

    internal async Task<DraftConflict?> InspectConflictAsync(CancellationToken ct = default)
    {
        var context = _draftContext;
        var reviewed = SelectedDraft;
        var files = DraftAttachments;
        if (SelectedAccountId is not { } account) return null;
        var latest = reviewed is null ? null : await _app.ReviewDraftAsync(account, reviewed.Id, ct).ConfigureAwait(true);
        DraftConflictKind? kind = null;
        if (latest is null)
        {
            if (!(await _app.ListAccountsAsync(ct).ConfigureAwait(true)).Any(a => a.Id == account))
                kind = DraftConflictKind.AccountRemoved;
            else if (reviewed is not null)
                kind = DraftConflictKind.Deleted;
        }
        else if (!latest.FilesIntact) kind = DraftConflictKind.AttachmentUnavailable;
        else if (!SameFiles(files, latest.Attachments)) kind = DraftConflictKind.AttachmentsChanged;
        else if (!reviewed!.SameRevision(latest.Draft)) kind = DraftConflictKind.Edited;
        if (context != _draftContext || reviewed != SelectedDraft || files != DraftAttachments) return null;
        return kind is null ? null : new DraftConflict(context, kind.Value, latest);
    }

    internal async Task<DraftSnapshot?> ReadConfirmedVersionAsync(DraftConflict reviewed, CancellationToken ct = default)
    {
        if (reviewed.Latest is not { } shown || reviewed.Context != _draftContext) return null;
        var latest = await _app.ReviewDraftAsync(shown.Draft.AccountId, shown.Draft.Id, ct).ConfigureAwait(true);
        if (reviewed.Context != _draftContext || latest is null || latest.FilesIntact != shown.FilesIntact
            || !shown.Draft.SameRevision(latest.Draft) || !SameFiles(shown.Attachments, latest.Attachments))
            return null;
        return latest;
    }

    internal void AcceptReload(DraftConflict reviewed, DraftSnapshot latest)
    {
        if (reviewed.Context != _draftContext || latest.Draft.Id != SelectedDraftId
            || latest.Draft.AccountId != SelectedAccountId)
            throw new InvalidOperationException("Draft changed while reloading. Review the current draft.");
        _draftContext++;
        SelectedDraft = latest.Draft;
        DraftAttachments = latest.Attachments;
        Drafts = Drafts.Where(d => d.Id != latest.Draft.Id).Prepend(latest.Draft).ToArray();
    }

    internal async Task SaveDraftCopyAsync(DraftConflict conflict, DraftContent content,
        Func<DraftAttachmentInfo, CancellationToken, Task<Stream?>> reselected, CancellationToken ct)
    {
        await _saveGate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (conflict.Kind == DraftConflictKind.AccountRemoved || conflict.Context != _draftContext
                || SelectedDraft is not { } original || original.AccountId != SelectedAccountId)
                throw new InvalidOperationException("Review the current account and draft before saving a copy.");
            var request = _pendingCopy is { } pending && pending.Context == _draftContext
                ? pending.Request : new DraftCopyRequest(original, DraftAttachments, content);
            DraftSnapshot copy;
            try
            {
                copy = await _app.SaveDraftCopyAsync(request, reselected, ct).ConfigureAwait(true);
            }
            catch (DraftCopyCheckException)
            {
                _pendingCopy = (_draftContext, request);
                throw;
            }
            _pendingCopy = null;
            if (conflict.Context != _draftContext || SelectedDraft != original)
                throw new InvalidOperationException("A copy was saved. Open Drafts in the original account to review it.");
            _draftContext++;
            SelectedDraft = copy.Draft;
            DraftAttachments = copy.Attachments;
            Drafts = Drafts.Prepend(copy.Draft).ToArray();
        }
        finally { _saveGate.Release(); }
    }
}
