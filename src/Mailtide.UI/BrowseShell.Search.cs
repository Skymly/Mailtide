using Mailtide.Core;

namespace Mailtide.UI;

public sealed partial class BrowseShell
{
    // A result belongs to exactly one navigation and input revision. Querying and grouping
    // happen away from the UI dispatcher. Publish the complete listing only if still current.
    private readonly Lock _listingGate = new();
    private volatile int _listingVersion;
    private volatile int _flagVersion;
    private volatile bool _searchPending;
    private Guid? _awaitingFirstInbox;
    private (Guid Thread, Guid? Message)? _searchReturn;
    private IReadOnlyDictionary<Guid, string>? _searchHits;

    internal int NavigationVersion { get; private set; }

    internal void InvalidateSearch()
    {
        lock (_listingGate)
        {
            if (_searchPending)
            {
                ++_listingVersion;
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
            _searchPending = false;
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
        lock (_listingGate) ++_flagVersion;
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

    private async Task SearchCoreAsync(string query, bool refresh, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        query = string.IsNullOrWhiteSpace(query) ? string.Empty : query;
        int version;
        lock (_listingGate)
        {
            if (refresh && (_searchPending || query != SearchQuery)) return;
            if (query != SearchQuery) EndBatch();
            version = ++_listingVersion;
            if (ShowingOutbox)
            {
                SearchQuery = query;
                return;
            }
            _searchPending = true;
        }

        var accountId = SelectedAccountId;
        var mailboxId = SelectedMailboxId;
        var unified = ShowingUnifiedInbox;
        try
        {
            SearchListing listing;
            (Guid Thread, Guid? Message)? restore;
            while (true)
            {
                var flags = _flagVersion;
                var selectedMessage = SelectedMessageId;
                var selectedThread = SelectedThreadId;
                var reading = refresh ? FindLoadedMessage(selectedMessage ?? selectedThread) : null;
                // SQLite's asynchronous APIs may finish synchronously on the calling thread.
                listing = await Task.Run(() => LoadSearchAsync(
                    query, unified, accountId, mailboxId, reading, version, cancellationToken), cancellationToken)
                    .ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
                lock (_listingGate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (version != _listingVersion) return;
                    // A flag edit during an existing query cannot launch another refresh.
                    // Re-read before publishing instead of resurrecting an ineligible row.
                    if (flags != _flagVersion || (refresh &&
                        (selectedMessage != SelectedMessageId || selectedThread != SelectedThreadId))) continue;
                    restore = PublishSearchListing(query, listing);
                    _searchPending = false;
                    break;
                }
            }

            if (restore is { } previous)
            {
                var thread = listing.Threads.FirstOrDefault(t => t.Latest.Id == previous.Thread
                    || t.Messages.Any(m => m.Id == previous.Thread));
                if (thread is null || version != _listingVersion) return;
                var target = thread.Messages.FirstOrDefault(m => m.Id == previous.Message) ?? thread.Latest;
                await RestoreReadingAsync(thread, target, cancellationToken);
            }
        }
        finally
        {
            lock (_listingGate)
            {
                if (version == _listingVersion) _searchPending = false;
            }
        }
    }

    private (Guid Thread, Guid? Message)? PublishSearchListing(string query, SearchListing listing)
    {
        if (SearchQuery.Length == 0 && SelectedThreadId is { } selected)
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
        MessageThreadInfo? Reading = null);

    private async Task<SearchListing> LoadSearchAsync(
        string query, bool unified, Guid? accountId, Guid? mailboxId, MessageInfo? reading,
        int version, CancellationToken cancellationToken)
    {
        if (!unified && (accountId is null || mailboxId is null)) return new([], [], null);
        if (query.Length == 0)
        {
            var all = unified
                ? await _app.ListUnifiedInboxThreadsAsync(cancellationToken).ConfigureAwait(false)
                : await _app.ListMailboxThreadsAsync(accountId!.Value, mailboxId!.Value, cancellationToken)
                    .ConfigureAwait(false);
            return new(all, all.Select(t => t.Latest).ToList(), null);
        }

        var hits = unified
            ? await _app.SearchUnifiedInboxAsync(query, cancellationToken).ConfigureAwait(false)
            : await _app.SearchMessagesAsync(accountId!.Value, mailboxId!.Value, query, cancellationToken)
                .ConfigureAwait(false);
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
            .ThenBy(t => t.Latest.Id).ToList(), hits, previews, open);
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
}
