using Mailtide.Core;

namespace Mailtide.UI;

/// <summary>
/// UI-framework-agnostic compose / Outbox surface. Issues Core intents only.
/// </summary>
public sealed class ComposeOutboxShell
{
    private readonly MailtideApp _app;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private long _draftContext;
    private AttachmentSelection? _selection;

    internal bool IsChoosingAttachments => _selection is not null;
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
        private IDisposable? _lease;

        internal AttachmentSelection(ComposeOutboxShell owner)
        {
            _owner = owner;
            _account = owner.RequireSelectedAccount();
            _context = owner._draftContext;
            _draft = owner.SelectedDraftId;
            if (_draft is { } id)
                _lease = owner._app.ReserveDraftAttachments(_account, id);
        }

        internal void CheckCurrent()
        {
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
            _lease = _owner._app.ReserveDraftAttachments(_account, id);
        }

        public void Dispose()
        {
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
        if (SelectedAccountId != accountId)
        {
            _draftContext++;
            SelectedDraft = null;
        }

        SelectedAccountId = accountId;
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    public Task RememberLastFromAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        _app.SetPreferenceAsync(LastFromPreferenceKey, accountId.ToString("D"), cancellationToken);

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
            var saved = previous is null
                ? await _app.SaveDraftAsync(accountId, content, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await _app.SaveDraftIfUnchangedAsync(previous, content, cancellationToken).ConfigureAwait(false);
            EnsureCurrent(previous?.Id);
            SelectedDraft = saved;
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
        var draft = Drafts.FirstOrDefault(item => item.Id == draftId);
        if (draft is null)
        {
            Drafts = await _app.ListDraftsAsync(accountId, cancellationToken).ConfigureAwait(false);
            draft = Drafts.FirstOrDefault(item => item.Id == draftId);
        }

        if (draft is null)
        {
            throw new InvalidOperationException($"Draft '{draftId}' was not found.");
        }

        _draftContext++;
        SelectedDraft = draft;
        DraftAttachments = await _app
            .ListDraftAttachmentsAsync(accountId, draft.Id, cancellationToken)
            .ConfigureAwait(false);
        return draft;
    }

    public async Task<DraftInfo> StartForwardAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var draft = await _app
            .StartForwardAsync(accountId, messageId, cancellationToken)
            .ConfigureAwait(false);
        _draftContext++;
        SelectedAccountId = accountId;
        SelectedDraft = draft;
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        return draft;
    }

    public async Task<DraftInfo> StartForwardAsAttachmentAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var draft = await _app
            .StartForwardAsAttachmentAsync(accountId, messageId, cancellationToken)
            .ConfigureAwait(false);
        _draftContext++;
        SelectedAccountId = accountId;
        SelectedDraft = draft;
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        return draft;
    }

    public Task<DraftInfo> StartReplyAllAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        StartReplyAllAsync(accountId, messageId, quoteBody: null, cancellationToken);

    public async Task<DraftInfo> StartReplyAllAsync(
        Guid accountId,
        Guid messageId,
        string? quoteBody,
        CancellationToken cancellationToken = default)
    {
        var draft = await _app
            .StartReplyAllAsync(accountId, messageId, quoteBody, cancellationToken)
            .ConfigureAwait(false);
        _draftContext++;
        SelectedAccountId = accountId;
        SelectedDraft = draft;
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        return draft;
    }

    public Task<DraftInfo> StartReplyAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        StartReplyAsync(accountId, messageId, quoteBody: null, cancellationToken);

    public async Task<DraftInfo> StartReplyAsync(
        Guid accountId,
        Guid messageId,
        string? quoteBody,
        CancellationToken cancellationToken = default)
    {
        var draft = await _app
            .StartReplyAsync(accountId, messageId, quoteBody, cancellationToken)
            .ConfigureAwait(false);
        _draftContext++;
        SelectedAccountId = accountId;
        SelectedDraft = draft;
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        return draft;
    }

    public async Task<DraftInfo> StartEditAsNewAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var draft = await _app
            .StartEditAsNewAsync(accountId, messageId, cancellationToken)
            .ConfigureAwait(false);
        _draftContext++;
        SelectedAccountId = accountId;
        SelectedDraft = draft;
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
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

        await _app
            .AddDraftAttachmentAsync(accountId, draftId, fileName, contentType, content, cancellationToken)
            .ConfigureAwait(false);
        var updated = await _app
            .ListDraftAttachmentsAsync(accountId, draftId, cancellationToken)
            .ConfigureAwait(false);
        if (SelectedAccountId == accountId && SelectedDraftId == draftId)
            DraftAttachments = updated;
    }

    public async Task RemoveDraftAttachmentAsync(
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        await _app
            .RemoveDraftAttachmentAsync(accountId, attachmentId, cancellationToken)
            .ConfigureAwait(false);
        if (SelectedDraftId is { } draftId)
        {
            DraftAttachments = await _app
                .ListDraftAttachmentsAsync(accountId, draftId, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            DraftAttachments = [];
        }
    }

    public async Task DiscardDraftAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        await _app.DiscardDraftAsync(accountId, draftId, cancellationToken).ConfigureAwait(false);
        if (SelectedDraftId == draftId)
        {
            _draftContext++;
            SelectedDraft = null;
        }

        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    public Task SendAsync(Guid draftId, CancellationToken cancellationToken = default)
    {
        if (SelectedDraft is not { } draft || draft.Id != draftId)
            throw new InvalidOperationException("Select and review this draft before sending.");
        return SendAsync(draft, DraftAttachments.Select(a => a.Id).ToArray(), cancellationToken);
    }

    internal async Task SendAsync(DraftInfo confirmed, IReadOnlyCollection<Guid> attachmentIds,
        CancellationToken cancellationToken = default)
    {
        if (IsChoosingAttachments)
            throw new InvalidOperationException("Wait for the current attachments to finish saving.");
        var accountId = RequireSelectedAccount();
        if (accountId != confirmed.AccountId || SelectedDraftId != confirmed.Id)
            throw new InvalidOperationException("This draft changed. Reopen it before sending.");
        await _app.SendAsync(confirmed, attachmentIds, cancellationToken).ConfigureAwait(false);
        if (SelectedDraftId == confirmed.Id)
        {
            SelectedDraft = null;
        }

        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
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

    public async Task RetryOutboxItemAsync(Guid outboxItemId, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        await _app.RetryOutboxItemAsync(accountId, outboxItemId, cancellationToken).ConfigureAwait(false);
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

    public async Task<DraftInfo> EditFailedOutboxItemAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        var draftId = await _app.EditFailedOutboxItemAsync(accountId, id, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (SelectedAccountId != accountId)
            throw new InvalidOperationException("The Message is in the original Account's Drafts.");
        return await SelectDraftAsync(draftId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> RetryFailedOutboxAsync(CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        var count = await _app.RetryFailedOutboxAsync(accountId, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
        return count;
    }

    public Task DiscardOutboxItemAsync(Guid outboxItemId, CancellationToken cancellationToken = default) =>
        DiscardOutboxItemAsync(OutboxItems.SingleOrDefault(item => item.Id == outboxItemId)
            ?? throw new InvalidOperationException("Refresh the Outbox before discarding."), cancellationToken);

    public async Task DiscardOutboxItemAsync(OutboxItemInfo inspected, CancellationToken cancellationToken = default)
    {
        var accountId = RequireSelectedAccount();
        if (accountId != inspected.AccountId)
            throw new InvalidOperationException("Select the original Account before discarding.");
        await _app.DiscardOutboxItemAsync(inspected, cancellationToken).ConfigureAwait(false);
        await RefreshListsAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshListsAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var selected = SelectedDraftId;
        var drafts = await _app.ListDraftsAsync(accountId, cancellationToken).ConfigureAwait(false);
        var outbox = await _app.ListOutboxAsync(accountId, cancellationToken).ConfigureAwait(false);
        var attachments = selected is { } draftId
            ? await _app.ListDraftAttachmentsAsync(accountId, draftId, cancellationToken).ConfigureAwait(false)
            : [];
        if (SelectedAccountId != accountId)
            return;
        Drafts = drafts;
        OutboxItems = outbox;
        if (SelectedDraftId == selected)
            DraftAttachments = attachments;
    }

    private Guid RequireSelectedAccount() =>
        SelectedAccountId
        ?? throw new InvalidOperationException("Select an Account before composing.");

    private static IReadOnlyList<string> ParseAddresses(string toAddresses) =>
        MailAddresses.Parse(toAddresses);
}
