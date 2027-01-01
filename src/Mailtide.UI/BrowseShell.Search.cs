using Mailtide.Core;

namespace Mailtide.UI;

public sealed partial class BrowseShell
{
    // A result belongs to exactly one navigation and input revision. Querying and grouping
    // happen away from the UI dispatcher. Publish the complete listing only if still current.
    private readonly Lock _listingGate = new();
    private volatile int _listingVersion;
    private volatile int _searchDataVersion;
    private volatile bool _searchPending;
    private CancellationTokenSource? _searchWork;
    private bool _refreshOwed;
    private Guid? _awaitingFirstInbox;
    private (Guid Thread, Guid? Message)? _searchReturn;
    private IReadOnlyDictionary<Guid, string>? _searchHits;

    internal int NavigationVersion { get; private set; }

    internal bool NeedsListingRefresh
    {
        get { lock (_listingGate) return _refreshOwed; }
    }

    internal void InvalidateSearch()
    {
        lock (_listingGate)
        {
            if (_searchPending)
            {
                ++_listingVersion;
                _searchWork?.Cancel();
                _searchPending = false;
            }
        }
    }

    private int BeginNavigation()
    {
        lock (_listingGate)
        {
            EndBatch();
            ++NavigationVersion;
            _searchWork?.Cancel();
            if (SavedSearchNotice is not null) SearchQuery = string.Empty;
            ClearSavedScope();
            _searchPending = false;
            _refreshOwed = false;
            _awaitingFirstInbox = null;
            Threads = [];
            Messages = [];
            _searchHits = null;
            _searchReturn = null;
            return ++_listingVersion;
        }
    }

    private void ApplyListing(int version, IReadOnlyList<MessageThreadInfo> threads)
    {
        lock (_listingGate)
        {
            if (_listingVersion != version || _searchPending) return;
            _refreshOwed = false;
            Threads = threads;
            ReconcileBatch();
            ApplyThreadListing();
            if (SelectedThreadId is null) ClearMessageDetail();
            else RefreshListedCards();
        }
    }

    public Task SearchAsync(string query, CancellationToken cancellationToken = default) =>
        SearchCoreAsync(query, refresh: false, cancellationToken);

    // Offline edits are authoritative immediately. There may be no foreground
    // worker to produce another refresh, including when the server rejects STORE.
    private async Task RefreshAfterFlagEditAsync(bool star, CancellationToken cancellationToken)
    {
        lock (_listingGate)
        {
            ++_searchDataVersion;
            if (_searchPending) _refreshOwed = true;
        }
        var query = SearchQuery;
        if (!ShowingOutbox && query.Length > 0 && MessageSearch.OrClauses(query)
            .Select(MessageSearch.Parse).Any(p => star ? p.FlaggedOnly || p.NotFlagged : p.UnreadOnly || p.ReadOnly))
        {
            await SearchCoreAsync(query, refresh: true, cancellationToken).ConfigureAwait(false);
        }
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        if (SelectedAccountId is { } accountId)
            Mailboxes = AllMailboxes.Where(m => m.AccountId == accountId).ToList();
    }

    private async Task SearchCoreAsync(string query, bool refresh, CancellationToken cancellationToken,
        SavedSearch? saved = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        query = string.IsNullOrWhiteSpace(query) ? string.Empty : query;
        int version;
        SearchOrigin? returning;
        CancellationTokenSource work;
        lock (_listingGate)
        {
            if (refresh && (_searchPending || query != SearchQuery)) return;
            // Typing or pressing a filter must not discard the Back link
            // or turn an unavailable search into an ownerless listing.
            if (saved is null && SavedScopeUnavailable && query.Length > 0) return;
            if (query.Length > 0) saved ??= ActiveSavedSearch;
            returning = query.Length == 0 ? _savedOrigin : null;
            if (query != SearchQuery || saved != ActiveSavedSearch) EndBatch();
            version = ++_listingVersion;
            if (ShowingOutbox)
            {
                SearchQuery = query;
                return;
            }
            // Replacing a search also interrupts queued/running EF reads.
            // A version check alone leaves the old reader holding the gate.
            _searchWork?.Cancel();
            work = _searchWork = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _searchPending = true;
        }

        var accountId = returning is null ? SelectedAccountId : returning.Account;
        var mailboxId = returning is null ? SelectedMailboxId : returning.Mailbox;
        var unified = returning?.Unified ?? ShowingUnifiedInbox;
        try
        {
            SearchListing listing;
            (Guid Thread, Guid? Message)? restore;
            while (true)
            {
                var dataVersion = _searchDataVersion;
                var selectedMessage = SelectedMessageId;
                var selectedThread = SelectedThreadId;
                var reading = refresh ? FindLoadedMessage(selectedMessage ?? selectedThread) : null;
                // SQLite's asynchronous APIs may finish synchronously on the calling thread.
                listing = await Task.Run(() => LoadSearchAsync(
                    query, unified, accountId, mailboxId, reading, version, saved, work.Token), work.Token)
                    .ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
                if (returning is not null) await VerifyReturnAsync(returning, work.Token);
                lock (_listingGate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (version != _listingVersion) return;
                    // Local edits and sync completion can race with both
                    // the database read and its dispatcher continuation.
                    if (dataVersion != _searchDataVersion || (refresh &&
                        (selectedMessage != SelectedMessageId || selectedThread != SelectedThreadId))) continue;
                    PublishScope(saved, listing.Saved, returning, query);
                    restore = PublishSearchListing(query, listing);
                    _refreshOwed = false;
                    _searchPending = false;
                    break;
                }
            }

            if (restore is { } previous)
            {
                var anchor = previous.Message ?? previous.Thread;
                var thread = listing.Threads.FirstOrDefault(t => t.Latest.Id == anchor
                    || t.Messages.Any(m => m.Id == anchor));
                if (thread is null || version != _listingVersion) return;
                var target = thread.Messages.FirstOrDefault(m => m.Id == previous.Message) ?? thread.Latest;
                await RestoreReadingAsync(thread, target, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Input and navigation changes are not caller cancellation.
        }
        catch (ArgumentException ex) when (saved is not null && query != saved.Query)
        {
            lock (_listingGate)
            {
                if (version == _listingVersion)
                {
                    EndBatch();
                    SavedSearchNotice = ex.Message;
                    PublishSearchListing(query, new([], [], new Dictionary<Guid, string>()));
                }
            }
        }
        catch (SavedSearchUnavailableException ex) when (saved is not null || returning is not null)
        {
            lock (_listingGate)
            {
                if (version == _listingVersion) InvalidateSavedScope(ex.Message, returning is not null);
            }
        }
        finally
        {
            var replay = false;
            lock (_listingGate)
            {
                if (_searchWork == work) _searchWork = null;
                work.Dispose();
                if (version == _listingVersion)
                {
                    _searchPending = false;
                    replay = _refreshOwed;
                    _refreshOwed = false;
                }
            }
            // The cancelled request must not discard an independent sync
            // notification. Refresh only the still-committed selection.
            if (replay && _listingVersion == version)
                await ReloadAfterSyncAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private (Guid Thread, Guid? Message)? PublishSearchListing(string query, SearchListing listing)
    {
        if (query.Length > 0 && SearchQuery.Length == 0 && SelectedThreadId is { } selected)
            _searchReturn = (selected, SelectedMessageId);
        var restore = query.Length == 0 ? _searchReturn : null;
        if (query.Length == 0) _searchReturn = null;

        SearchQuery = query;
        Threads = listing.Threads;
        Messages = listing.Messages;
        _searchHits = listing.Hits;
        ReconcileBatch();
        if (listing.Reading is { } open)
        {
            // Opening an unread hit removes it from is:unread. Keep the reader
            // attached to the local Message without putting it back in the list.
            var visible = Threads.FirstOrDefault(t => t.Latest.Id == open.Latest.Id);
            SelectedThreadId = visible?.Latest.Id;
            _conversationMembers = visible is null ? open.Messages : null;
            Messages = visible?.Messages ?? listing.Messages;
            RefreshListedCards();
        }
        else
        {
            SelectedThreadId = null;
            ClearMessageDetail();
        }
        return restore;
    }

    private sealed record SearchListing(
        IReadOnlyList<MessageThreadInfo> Threads,
        IReadOnlyList<MessageInfo> Messages,
        IReadOnlyDictionary<Guid, string>? Hits,
        MessageThreadInfo? Reading = null,
        SavedSearchResult? Saved = null);

    private async Task<SearchListing> LoadSearchAsync(
        string query, bool unified, Guid? accountId, Guid? mailboxId, MessageInfo? reading,
        int version, SavedSearch? saved, CancellationToken cancellationToken)
    {
        if (saved is null && !unified && (accountId is null || mailboxId is null)) return new([], [], null);
        if (query.Length == 0)
        {
            var all = unified
                ? await _app.ListUnifiedInboxThreadsAsync(cancellationToken).ConfigureAwait(false)
                : await _app.ListMailboxThreadsAsync(accountId!.Value, mailboxId!.Value, cancellationToken)
                    .ConfigureAwait(false);
            return new(all, all.Select(t => t.Latest).ToList(), null);
        }

        if (saved is null && await _app.TryFilterThreadsAsync(
            unified ? null : accountId, unified ? null : mailboxId, query, reading?.Id, cancellationToken)
            .ConfigureAwait(false) is { } filtered)
            return new(filtered.Threads, filtered.Matches,
                filtered.Matches.ToDictionary(m => m.Id, m => m.Preview), filtered.Reading);

        var result = saved is null ? null : await _app.PreviewSavedSearchAsync(saved, query, cancellationToken)
            .ConfigureAwait(false);
        var hits = result is not null ? result.Messages : unified
            ? await _app.SearchUnifiedInboxAsync(query, cancellationToken).ConfigureAwait(false)
            : await _app.SearchMessagesAsync(accountId!.Value, mailboxId!.Value, query, cancellationToken)
                .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var previews = hits.ToDictionary(hit => hit.Id, hit => hit.Preview);
        var threads = new List<MessageThreadInfo>();
        MessageThreadInfo? open = null;
        // A query can contain in:anywhere. Load each actual hit Mailbox just once, and
        // never attach Messages from other Accounts sharing the same Internet-Message-Id.
        var scopes = hits.Select(hit => (hit.AccountId, hit.MailboxId)).ToHashSet();
        if (reading is not null) scopes.Add((reading.AccountId, reading.MailboxId));
        foreach (var scope in scopes)
        {
            if (version != _listingVersion) break;
            var listed = await _app.ListMailboxThreadsAsync(scope.AccountId, scope.MailboxId, cancellationToken)
                .ConfigureAwait(false);
            foreach (var thread in listed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = false;
                MessageInfo[]? changed = null;
                for (var i = 0; i < thread.Messages.Count; ++i)
                {
                    var message = thread.Messages[i];
                    if (reading?.Id == message.Id) open = thread;
                    if (!previews.TryGetValue(message.Id, out var preview)) continue;
                    match = true;
                    if (preview.Length == 0 || message.Preview == preview) continue;
                    changed ??= thread.Messages.ToArray();
                    changed[i] = message with { Preview = preview };
                }

                if (!match) continue;
                threads.Add(changed is null ? thread : new MessageThreadInfo(
                    changed.First(m => m.Id == thread.Latest.Id), changed));
            }
        }

        return new(threads.OrderByDescending(t => t.Latest.ReceivedAt)
            .ThenBy(t => t.Latest.Subject, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Latest.Id).ToList(), hits, previews, open, result);
    }

    public MessageInfo? MatchingSearchMessage(MessageThreadInfo thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (_searchHits is not { Count: > 0 } hits) return null;
        MessageInfo? result = null;
        foreach (var message in thread.Messages)
        {
            if (hits.ContainsKey(message.Id) && (result is null || message.ReceivedAt > result.ReceivedAt))
            {
                result = message;
            }
        }
        return result;
    }


    internal int ListingVersion => _listingVersion;

    internal bool MatchesCurrentSearch(Guid messageId) =>
        _searchHits is null || _searchHits.ContainsKey(messageId);

    // A drag can outlive a debounce, selection change or a refreshed result.
    // Do not resolve a detached row against whatever happens to be selected.
    internal Guid[] DragTargets(ThreadRow row)
    {
        if (row.ListingVersion != _listingVersion || _searchPending || BatchActive || ShowingOutbox
            || row.OpenMessage is not { } open || !MatchesCurrentSearch(open.Id)) return [];
        if (row.Thread is null)
            return Messages.Any(m => m.Id == open.Id) ? [open.Id] : [];
        var visible = Threads.FirstOrDefault(t => t.Latest.Id == row.Id);
        if (visible is null || SearchOpenMessageId(visible) != open.Id
            || !visible.Messages.Select(m => m.Id).SequenceEqual(row.Thread.Messages.Select(m => m.Id))) return [];
        return visible.Messages.Where(m => MatchesCurrentSearch(m.Id)).Select(m => m.Id).ToArray();
    }
}
