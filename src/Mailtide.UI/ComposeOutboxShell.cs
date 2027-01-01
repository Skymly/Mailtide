using Mailtide.Core;

namespace Mailtide.UI;

/// <summary>
/// UI-framework-agnostic compose / Outbox surface. Issues Core intents only.
/// </summary>
public sealed partial class ComposeOutboxShell
{
    private readonly MailtideApp _app;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private long _draftContext;
    private (long Context, DraftReplyHeaders Headers)? _pendingReply;
    private AttachmentSelection? _selection;

    internal bool IsChoosingAttachments => _selection is not null;
    internal void CancelAttachmentSelection() => _selection?.Cancel();
    internal long DraftContext => _draftContext;

    internal AttachmentSelection BeginAttachmentSelection()
    {
        if (_selection is not null)
            throw new InvalidOperationException("Wait for the current attachments to finish saving.");
        return _selection = new AttachmentSelection(this);
    }

    // A picker, a drop or a paste can yield several times before Core even sees
    // the first byte. Keep the original draft reserved across the entire group.
    internal sealed class AttachmentSelection : IDisposable
    {
        private readonly ComposeOutboxShell _owner;
        private readonly Guid _account;
        private readonly long _context;
        private Guid? _draft;
        private DraftAttachmentSelection? _lease;
        private readonly CancellationTokenSource _closing = new();

        internal AttachmentSelection(ComposeOutboxShell owner)
        {
            _owner = owner;
            _account = owner.RequireSelectedAccount();
            _context = owner._draftContext;
            _draft = owner.SelectedDraftId;
            if (_draft is { } id)
                _lease = owner._app.BeginDraftAttachmentSelection(_account, id);
        }

        internal void CheckCurrent()
        {
            _closing.Token.ThrowIfCancellationRequested();
            if (_owner.SelectedAccountId != _account || _owner._draftContext != _context
                || _owner.SelectedDraftId != _draft)
                throw new InvalidOperationException("Draft changed. Check its attachments before sending.");
        }

        internal async Task EnsureSavedAsync(Func<Task> save)
        {
            CheckCurrent();
            if (_draft.HasValue)
                return;
            await save().ConfigureAwait(true);
            _draft = _owner.SelectedDraftId;
            CheckCurrent();
            if (_draft is not { } id)
                throw new InvalidOperationException("Save the draft before attaching a file.");
            _lease = _owner._app.BeginDraftAttachmentSelection(_account, id);
        }

        internal async Task AddAsync(IReadOnlyList<DraftAttachmentSource> files)
        {
            CheckCurrent();
            if (_lease is null) throw new InvalidOperationException("Save the draft before attaching a file.");
            var added = await _lease.AddAsync(files, () => Volatile.Read(ref _owner._draftContext) == _context,
                _closing.Token).ConfigureAwait(true);
            CheckCurrent();
            _owner.DraftAttachments = _owner.DraftAttachments.Concat(added)
                .OrderBy(a => a.FileName, StringComparer.Ordinal).ToArray();
        }

        public void Cancel()
        {
            _closing.Cancel();
            _lease?.Dispose();
        }

        public void Dispose()
        {
            _closing.Dispose();
            _lease?.Dispose();
            if (_owner._selection == this)
                _owner._selection = null;
        }
    }

    public ComposeOutboxShell(MailtideApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;
    }

    public const string LastFromPreferenceKey = "compose.lastFrom";

    public const string ShowCcBccPreferenceKey = "compose.showCcBcc";

    public Guid? SelectedAccountId { get; private set; }

    public Guid? SelectedDraftId => SelectedDraft?.Id;

    internal DraftInfo? SelectedDraft { get; private set; }

    // A first autosave can still create a row after the user clears the editor.
    internal bool CanSkipBlankDraft => _saveGate.CurrentCount != 0 && SelectedDraft is null;

    public IReadOnlyList<DraftInfo> Drafts { get; private set; } = [];

    public IReadOnlyList<OutboxItemInfo> OutboxItems { get; private set; } = [];

    public IReadOnlyList<DraftAttachmentInfo> DraftAttachments { get; private set; } = [];

    public IReadOnlyList<string> RecentAddresses { get; private set; } = [];

    public async Task SelectAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (SelectedAccountId == accountId)
        {
            await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Do not orphan the current editor if either target list fails to load.
        var request = Interlocked.Increment(ref _refreshSequence);
        var context = _draftContext;
        var drafts = await _app.ListDraftsAsync(accountId, cancellationToken).ConfigureAwait(true);
        var outbox = await _app.ListOutboxAsync(accountId, cancellationToken).ConfigureAwait(true);
        if (request != Interlocked.Read(ref _refreshSequence) || context != _draftContext)
            throw new InvalidOperationException("Draft changed while switching accounts. Try again.");
        _draftContext++;
        SelectedDraft = null;
        DraftAttachments = [];
        SelectedAccountId = accountId;
        Drafts = drafts;
        OutboxItems = outbox;
    }

    public Task RememberLastFromAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        _app.SetPreferenceAsync(LastFromPreferenceKey, accountId.ToString("D"), cancellationToken);

    // Navigation can leave a draft behind. Changing From keeps the editor's text,
    // so validate the original binding before replacing any compose state.
    internal async Task ChangeSenderAsync(AccountInfo displayed)
    {
        var accountId = displayed.Id;
        var context = _draftContext;
        var original = RequireSelectedAccount();
        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var accounts = await _app.ListAccountsAsync().ConfigureAwait(true);
            if (!accounts.Any(a => a.Id == original) || !accounts.Any(a => a.Id == accountId))
                throw new InvalidOperationException("Account removed. Keep a copy of your text before reopening Drafts.");
            RequireSender(accounts, displayed);
            var drafts = await _app.ListDraftsAsync(accountId).ConfigureAwait(true);
            var outbox = await _app.ListOutboxAsync(accountId).ConfigureAwait(true);
            var reviewed = SelectedDraft;
            using var reservation = reviewed is null ? null : _app.ReserveDraftAttachments(original, reviewed.Id);
            if (reviewed is not null)
            {
                var latest = await _app.ReviewDraftAsync(original, reviewed.Id).ConfigureAwait(true);
                if (latest is null || !reviewed.SameRevision(latest.Draft) || latest.Attachments.Count != 0)
                    throw new InvalidOperationException("Draft or attachments changed. Review the original before changing From.");
            }
            if (context != _draftContext || IsChoosingAttachments || DraftAttachments.Count != 0 || reviewed != SelectedDraft)
                throw new InvalidOperationException("Draft changed. Check its attachments before changing From.");

            var headers = reviewed is not null ? new DraftReplyHeaders(reviewed)
                : _pendingReply is { } pending && pending.Context == context ? pending.Headers : null;
            _draftContext++;
            _pendingReply = headers is null ? null : (_draftContext, headers);
            SelectedAccountId = accountId;
            SelectedDraft = null;
            Drafts = drafts;
            OutboxItems = outbox;
        }
        finally { _saveGate.Release(); }
    }

    private static void RequireSender(IReadOnlyList<AccountInfo> accounts, AccountInfo displayed)
    {
        if (!accounts.Any(a => a.Id == displayed.Id && a.EmailAddress == displayed.EmailAddress))
            throw new InvalidOperationException("Sender changed. Refresh Accounts before sending.");
    }

    internal async Task CheckSenderAsync(AccountInfo displayed) =>
        RequireSender(await _app.ListAccountsAsync().ConfigureAwait(false), displayed);

    public async Task<Guid?> GetLastFromAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _app.GetPreferenceAsync(LastFromPreferenceKey, cancellationToken).ConfigureAwait(false);
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    public Task RememberShowCcBccAsync(bool visible, CancellationToken cancellationToken = default) =>
        _app.SetPreferenceAsync(ShowCcBccPreferenceKey, visible ? "1" : "0", cancellationToken);

    public async Task<bool> GetShowCcBccAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _app.GetPreferenceAsync(ShowCcBccPreferenceKey, cancellationToken).ConfigureAwait(false);
        return raw == "1";
    }

    public void ClearSelection()
    {
        _draftContext++;
        SelectedAccountId = null;
        SelectedDraft = null;
        Drafts = [];
        OutboxItems = [];
        DraftAttachments = [];
    }

    public void StartNewDraft()
    {
        _ = RequireSelectedAccount();
        _draftContext++;
        SelectedDraft = null;
        DraftAttachments = [];
    }

    public async Task LoadRecentAddressesAsync(CancellationToken cancellationToken = default)
    {
        RecentAddresses = await _app
            .ListRecentAddressesAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public Task SaveDraftAsync(
        string toAddresses,
        string subject,
        string bodyText,
        string ccAddresses = "",
        string bccAddresses = "",
        string? bodyHtml = null,
        CancellationToken cancellationToken = default) =>
        SaveDraftCoreAsync(new DraftContent(ParseAddresses(toAddresses), subject, bodyText)
        {
            CcAddresses = ParseAddresses(ccAddresses),
            BccAddresses = ParseAddresses(bccAddresses),
            BodyHtml = bodyHtml,
        }, RequireSelectedAccount(), _draftContext, refresh: true, cancellationToken);

    internal Func<CancellationToken, Task> CaptureExitSave(DraftContent content)
    {
        var accountId = RequireSelectedAccount();
        var context = _draftContext;
        return token => SaveDraftCoreAsync(content, accountId, context, refresh: false, token);
    }

    internal bool MatchesEditor(DraftContent content) =>
        SelectedDraft is { } saved && Matches(saved, content) && _saveGate.CurrentCount != 0;

    private static bool Matches(DraftInfo saved, DraftContent content) =>
        saved.Subject == content.Subject && saved.BodyText == content.BodyText && saved.BodyHtml == content.BodyHtml
        && saved.ToAddresses.SequenceEqual(content.ToAddresses)
        && saved.CcAddresses.SequenceEqual(content.CcAddresses)
        && saved.BccAddresses.SequenceEqual(content.BccAddresses);

    private async Task SaveDraftCoreAsync(DraftContent content, Guid accountId, long context,
        bool refresh, CancellationToken cancellationToken)
    {
        // A send can start while the first autosave is creating the draft. Use
        // the ID that save produced, provided we're still editing the same draft.
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = SelectedDraft;
            EnsureCurrent(previous?.Id);
            // Compare the closing snapshot only after earlier writes finish. An
            // undo may have restored the text visible before a pending autosave.
            if (!refresh && previous is not null && Matches(previous, content))
                return;
            if (previous is null && _pendingReply is { } reply && reply.Context == context)
                content = content with { ReplyHeaders = reply.Headers };
            var saved = previous is null
                ? await _app.SaveDraftAsync(accountId, content, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await _app.SaveDraftIfUnchangedAsync(previous, DraftAttachments.Select(a => a.Id).ToArray(),
                    content, cancellationToken).ConfigureAwait(false);
            EnsureCurrent(previous?.Id);
            SelectedDraft = saved;
            _pendingReply = null;
            if (!refresh) return;
            await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
            EnsureCurrent(saved.Id);
        }
        finally
        {
            _saveGate.Release();
        }

        void EnsureCurrent(Guid? expected)
        {
            if (_draftContext != context || accountId != SelectedAccountId || expected != SelectedDraftId)
                throw new InvalidOperationException("Draft changed while saving. Check Drafts before continuing.");
        }
    }

    public async Task<DraftInfo> SelectDraftAsync(
        Guid draftId,
        CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        var context = ++_draftContext;
        var drafts = await _app.ListDraftsAsync(accountId, cancellationToken).ConfigureAwait(false);
        var snapshot = await _app.ReviewDraftAsync(accountId, draftId, cancellationToken).ConfigureAwait(true)
            ?? throw new InvalidOperationException("Draft changed. Open the latest draft from the list.");
        if (_draftContext != context || SelectedAccountId != accountId)
            throw new InvalidOperationException("Draft changed while opening. Select it again.");
        Drafts = drafts;
        SelectedDraft = snapshot.Draft;
        DraftAttachments = snapshot.Attachments;
        return snapshot.Draft;
    }

    public Task<DraftInfo> StartForwardAsync(
        Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        OpenCreatedDraftAsync(accountId, () => _app.StartForwardAsync(accountId, messageId, cancellationToken),
            cancellationToken);

    public Task<DraftInfo> StartForwardAsAttachmentAsync(
        Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        OpenCreatedDraftAsync(accountId, () => _app.StartForwardAsAttachmentAsync(accountId, messageId, cancellationToken),
            cancellationToken);

    public Task<DraftInfo> StartReplyAllAsync(
        Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        StartReplyAllAsync(accountId, messageId, quoteBody: null, cancellationToken);

    public Task<DraftInfo> StartReplyAllAsync(
        Guid accountId, Guid messageId, string? quoteBody, CancellationToken cancellationToken = default) =>
        OpenCreatedDraftAsync(accountId, () => _app.StartReplyAllAsync(accountId, messageId, quoteBody, cancellationToken),
            cancellationToken);

    public Task<DraftInfo> StartReplyAsync(
        Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        StartReplyAsync(accountId, messageId, quoteBody: null, cancellationToken);

    public Task<DraftInfo> StartReplyAsync(
        Guid accountId, Guid messageId, string? quoteBody, CancellationToken cancellationToken = default) =>
        OpenCreatedDraftAsync(accountId, () => _app.StartReplyAsync(accountId, messageId, quoteBody, cancellationToken),
            cancellationToken);

    public Task<DraftInfo> StartEditAsNewAsync(
        Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        OpenCreatedDraftAsync(accountId, () => _app.StartEditAsNewAsync(accountId, messageId, cancellationToken),
            cancellationToken);

    private async Task<DraftInfo> OpenCreatedDraftAsync(Guid accountId, Func<Task<DraftInfo>> create,
        CancellationToken cancellationToken)
    {
        // Publish the editor and the reviewed file list together. A command
        // that completed late may have created a persisted draft, but never
        // takes control of the editor selected in the meantime.
        var context = ++_draftContext;
        var draft = await create().ConfigureAwait(true);
        var drafts = await _app.ListDraftsAsync(accountId, cancellationToken).ConfigureAwait(true);
        var outbox = await _app.ListOutboxAsync(accountId, cancellationToken).ConfigureAwait(true);
        var snapshot = await _app.ReviewDraftAsync(accountId, draft.Id, cancellationToken).ConfigureAwait(true);
        if (context != _draftContext || draft.AccountId != accountId || snapshot is null
            || !draft.SameRevision(snapshot.Draft))
            throw new InvalidOperationException("Draft changed while opening. Check the original Account's Drafts.");
        SelectedAccountId = accountId;
        SelectedDraft = draft;
        DraftAttachments = snapshot.Attachments;
        Drafts = drafts;
        OutboxItems = outbox;
        return draft;
    }

    public async Task AddDraftAttachmentAsync(
        string fileName,
        string contentType,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        if (SelectedDraftId is not { } draftId)
        {
            throw new InvalidOperationException("Save the Draft before attaching a file.");
        }

        var context = _draftContext;
        var added = await _app
            .AddDraftAttachmentAsync(accountId, draftId, fileName, contentType, content, cancellationToken)
            .ConfigureAwait(true);
        // Only the local edit has been reviewed. Pulling the entire list here
        // would silently authorize files added in another window for send/discard.
        if (context == _draftContext && SelectedDraftId == draftId)
            DraftAttachments = DraftAttachments.Append(added).OrderBy(a => a.FileName, StringComparer.Ordinal).ToArray();
    }

    public async Task RemoveDraftAttachmentAsync(
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        var context = _draftContext;
        if (!DraftAttachments.Any(a => a.Id == attachmentId))
            throw new InvalidOperationException("Draft attachments changed. Reopen the draft before removing a file.");
        await _app
            .RemoveDraftAttachmentAsync(accountId, attachmentId, cancellationToken)
            .ConfigureAwait(true);
        if (context == _draftContext)
            DraftAttachments = DraftAttachments.Where(a => a.Id != attachmentId).ToArray();
    }

    public async Task DiscardDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        if (SelectedDraft is not { } reviewed || reviewed.Id != draftId || IsChoosingAttachments)
            throw new InvalidOperationException("Check the current draft and its attachments before discarding.");
        var context = _draftContext;
        var files = DraftAttachments.Select(a => a.Id).ToArray();
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (context != _draftContext || SelectedDraft != reviewed)
                throw new InvalidOperationException("Draft changed. Check it before discarding.");
            await _app.DiscardDraftAsync(reviewed, files, cancellationToken).ConfigureAwait(false);
            if (context != _draftContext) return;
            _draftContext++;
            SelectedDraft = null;
            DraftAttachments = [];
        }
        finally { _saveGate.Release(); }

        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    public Task SendAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        if (SelectedDraft is not { } draft || draft.Id != draftId)
            throw new InvalidOperationException("Select and review this draft before sending.");
        return SendAsync(draft, DraftAttachments.Select(a => a.Id).ToArray(), cancellationToken);
    }

    internal async Task<(bool Consumed, bool RefreshFailed)> SendAsync(DraftInfo confirmed, IReadOnlyCollection<Guid> attachmentIds,
        CancellationToken cancellationToken = default)
    {
        var context = _draftContext;
        var accountId = RequireSelectedAccount();
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsChoosingAttachments)
                throw new InvalidOperationException("Wait for the current attachments to finish saving.");
            if (context != _draftContext || accountId != confirmed.AccountId || SelectedDraftId != confirmed.Id)
                throw new InvalidOperationException("This draft changed. Reopen it before sending.");
            await _app.SendAsync(confirmed, attachmentIds, cancellationToken).ConfigureAwait(false);
            if (context != _draftContext || SelectedDraftId != confirmed.Id) return (false, false);
            // Invalidate any exit save captured while this row was still a Draft.
            _draftContext++;
            SelectedDraft = null;
            DraftAttachments = [];
            Drafts = Drafts.Where(d => d.Id != confirmed.Id).ToArray();
        }
        finally { _saveGate.Release(); }

        // The queue transaction has committed. A failed read must not invite another send.
        var refreshFailed = false;
        try { await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false); }
        catch (Exception) { refreshFailed = true; }
        return (_draftContext == context + 1 && SelectedDraftId is null, refreshFailed);
    }

    public async Task SendNowAsync(CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        await _app.SendNowAsync(accountId, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SyncNowAsync(CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        await _app.SyncNowAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    private OutboxItemInfo ReviewedItem(Guid id) =>
        OutboxItems.SingleOrDefault(item => item.Id == id)
        ?? throw new InvalidOperationException("Refresh the Outbox to review this Message.");

    public Task RetryOutboxItemAsync(Guid outboxItemId, CancellationToken cancellationToken = default) =>
        RetryOutboxItemAsync(ReviewedItem(outboxItemId), cancellationToken);

    internal async Task RetryOutboxItemAsync(OutboxItemInfo item, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        if (item.AccountId != accountId) throw new InvalidOperationException("Select the original Account before retrying.");
        await _app.RetryOutboxItemAsync(item, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    public async Task ResolveOutboxItemAsync(
        OutboxItemInfo inspected, OutboxResolution resolution, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        if (accountId != inspected.AccountId)
            throw new InvalidOperationException("Select the original Account to check this Message.");
        await _app.ResolveOutboxItemAsync(inspected, resolution, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    public Task<DraftInfo> EditFailedOutboxItemAsync(Guid id, CancellationToken cancellationToken = default) =>
        EditFailedOutboxItemAsync(ReviewedItem(id), cancellationToken);

    internal async Task<DraftInfo> EditFailedOutboxItemAsync(OutboxItemInfo item, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        var context = _draftContext;
        if (item.AccountId != accountId) throw new InvalidOperationException("Select the original Account before editing.");
        var draftId = await _app.EditFailedOutboxItemAsync(item, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (SelectedAccountId != accountId || context != _draftContext)
            throw new InvalidOperationException("Draft changed. The Message is in the original Account's Drafts.");
        return await SelectDraftAsync(draftId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> RetryFailedOutboxAsync(CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        var count = await _app.RetryInspectedFailuresAsync(accountId, OutboxItems, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        return count;
    }

    public Task DiscardOutboxItemAsync(Guid outboxItemId, CancellationToken cancellationToken = default) =>
        DiscardOutboxItemAsync(ReviewedItem(outboxItemId), cancellationToken);

    public async Task DiscardOutboxItemAsync(OutboxItemInfo inspected, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        if (accountId != inspected.AccountId)
            throw new InvalidOperationException("Select the original Account before discarding.");
        await _app.DiscardOutboxItemAsync(inspected, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    private long _refreshSequence;

    private async Task RefreshListsAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var request = Interlocked.Increment(ref _refreshSequence);
        var context = _draftContext;
        var drafts = await _app.ListDraftsAsync(accountId, cancellationToken).ConfigureAwait(false);
        var outbox = await _app.ListOutboxAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (SelectedAccountId != accountId || context != _draftContext
            || request != Interlocked.Read(ref _refreshSequence)) return;
        // Only explicit opening or an edit initiated in this editor can
        // update its reviewed snapshot, even when the row ID is unchanged.
        Drafts = drafts;
        OutboxItems = outbox;
    }

    private Guid RequireSelectedAccount() =>
        SelectedAccountId
        ?? throw new InvalidOperationException("Select an Account before composing.");

    private static IReadOnlyList<string> ParseAddresses(string toAddresses) =>
        MailAddresses.Parse(toAddresses);
}
