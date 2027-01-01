using Mailtide.Core;

namespace Mailtide.UI;

internal sealed record SearchMailbox(Guid Owner, Guid Id, string Label)
{
    public override string ToString() => Label;
}

internal sealed record SearchMenu(IReadOnlyList<SearchMailbox> Mailboxes, IReadOnlyList<SavedSearch> Searches,
    int Unreadable);

public sealed partial class BrowseShell
{
    private sealed record SearchOrigin(Guid? Account, Guid? Mailbox, bool Unified,
        (Guid Thread, Guid? Message)? Reading);

    private SearchOrigin? _savedOrigin;
    private string? _boundQuery;

    public SavedSearch? ActiveSavedSearch { get; private set; }
    public string? SavedSearchNotice { get; private set; }
    internal bool SavedScopeUnavailable => SavedSearchNotice is not null && ActiveSavedSearch is null;
    internal bool CanReturnFromSavedSearch => _savedOrigin is not null;
    internal string BatchQuery => _boundQuery ?? SearchQuery;

    private static string ScopeLabel(IReadOnlyList<AccountInfo> accounts, MailboxInfo mailbox)
    {
        var account = accounts.FirstOrDefault(a => a.Id == mailbox.AccountId);
        var email = account?.EmailAddress;
        var label = email ?? "Account";
        if (account is null || accounts.Count(a => string.Equals(a.EmailAddress, email,
                StringComparison.OrdinalIgnoreCase)) > 1)
            label += " · " + mailbox.AccountId.ToString("N")[..8];
        return $"{label} / {mailbox.Path}";
    }

    internal async Task<SearchMenu> ReadSavedSearchesAsync()
    {
        var accounts = await _app.ListAccountsAsync().ConfigureAwait(false);
        var scopes = new List<SearchMailbox>();
        var items = new List<SavedSearch>();
        var errors = 0;
        foreach (var account in accounts)
        {
            var boxes = await _app.ListMailboxesAsync(account.Id).ConfigureAwait(false);
            scopes.AddRange(boxes.Select(b => new SearchMailbox(account.Id, b.Id, ScopeLabel(accounts, b))));
            var catalog = await _app.ListSavedSearchesAsync(account.Id).ConfigureAwait(false);
            errors += catalog.UnreadableCount;
            items.AddRange(catalog.Items);
        }
        return new(scopes, items, errors);
    }

    internal Task<SavedSearch> SaveSearchAsync(SearchMailbox mailbox, string name, string query, CancellationToken ct) =>
        _app.SaveSearchAsync(mailbox.Owner, mailbox.Id, name, query, ct);

    internal Task<SavedSearch> RenameSearchAsync(SavedSearch item, string name, CancellationToken ct) =>
        _app.RenameSavedSearchAsync(item, name, ct);

    internal Task<SavedSearch> ChangeSearchAsync(SavedSearch item, string query, CancellationToken ct) =>
        _app.UpdateSavedSearchAsync(item, query, ct);

    internal Task DeleteSearchAsync(SavedSearch item, CancellationToken ct) =>
        _app.DeleteSavedSearchAsync(item, ct);

    public Task RunSavedSearchAsync(SavedSearch item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (ShowingOutbox) throw new InvalidOperationException("Open a mailbox to run a saved search.");
        return SearchCoreAsync(item.Query, false, cancellationToken, item);
    }

    private async Task VerifyReturnAsync(SearchOrigin origin, CancellationToken ct)
    {
        if (origin.Unified) return;
        if (origin.Account is not { } owner || origin.Mailbox is not { } box
            || !(await _app.ListMailboxesAsync(owner, ct).ConfigureAwait(false)).Any(m => m.Id == box))
            throw new SavedSearchUnavailableException("The previous mailbox is unavailable. Choose another mailbox.");
    }

    private void ClearSavedScope()
    {
        _savedOrigin = null;
        _boundQuery = null;
        SavedSearchNotice = null;
        ActiveSavedSearch = null;
    }

    private void CaptureSearchOrigin() =>
        _savedOrigin ??= new(SelectedAccountId, SelectedMailboxId, ShowingUnifiedInbox,
            _searchReturn ?? (SelectedThreadId is { } thread ? (thread, SelectedMessageId) : null));

    private void SetSearchLocation(Guid? account, Guid? mailbox, bool unified)
    {
        SelectedAccountId = account;
        SelectedMailboxId = mailbox;
        ShowingUnifiedInbox = unified;
        _awaitingFirstInbox = null;
        Mailboxes = AllMailboxes.Where(m => m.AccountId == account).ToList();
    }

    private void PublishScope(SavedSearch? item, SavedSearchResult? result, SearchOrigin? returning, string query)
    {
        if (item is not null && result is not null)
        {
            CaptureSearchOrigin();
            SetSearchLocation(item.AccountId, item.MailboxId, false);
            ActiveSavedSearch = item;
            _boundQuery = result.EffectiveQuery;
            var prefix = item.Query == query ? "" : "Edited · ";
            SavedSearchNotice = $"{prefix}{item.Name} · {ScopeLabel(Accounts, result.Mailbox)}";
            return;
        }

        if (returning is not null)
        {
            SetSearchLocation(returning.Account, returning.Mailbox, returning.Unified);
            _searchReturn = returning.Reading;
        }
        ClearSavedScope();
    }

    private void InvalidateSavedScope(string message, bool returning)
    {
        if (returning)
        {
            _savedOrigin = null;
            _searchReturn = null;
        }
        else CaptureSearchOrigin();
        if (_batch is { Running: not null, Result: { } outcome })
            message += " " + outcome.Summary(revoked: true);
        EndBatch();
        ActiveSavedSearch = null;
        _boundQuery = null;
        SavedSearchNotice = message;
        SetSearchLocation(null, null, false);
        SearchQuery = string.Empty;
        Messages = [];
        Threads = [];
        SelectedThreadId = null;
        _searchHits = null;
        ClearMessageDetail();
    }
}
