using System.Text.Json;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private static string SearchPrefix(Guid accountId) => $"browse.savedSearch.{accountId:N}.";

    private static string SearchKey(SavedSearch item) =>
        SearchPrefix(item.AccountId) + $"{item.MailboxId:N}.{item.Id:N}";

    private static string SearchName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Any(char.IsControl))
            throw new ArgumentException("Use a single line for the saved search name.");
        return name.Trim().Normalize();
    }

    private static string CheckSavedQuery(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Contains('\0')) throw new ArgumentException("The search contains an invalid character.");
        if (!MessageSearch.Tokenize(query).Any(t => t != "OR" && !string.IsNullOrWhiteSpace(t)))
            throw new ArgumentException("Enter a search condition before saving.");
        if (MessageSearch.OrClauses(query).Any(clause => MessageSearch.Parse(clause).FailedOnly))
            throw new ArgumentException("The is:failed condition applies only to the Outbox.");
        return query;
    }

    private static SavedSearch? ReadSearch(PreferenceRecord preference)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize(preference.Value, SavedSearchJson.Default.SavedSearchPreference);
            if (parsed is not { Version: 1, Search: { } item } || item.Id == Guid.Empty || item.Revision == Guid.Empty
                || item.AccountId == Guid.Empty || item.MailboxId == Guid.Empty || preference.Key != SearchKey(item)
                || string.IsNullOrWhiteSpace(item.OriginalPath) || string.IsNullOrWhiteSpace(item.OriginalName)
                || (item.OriginalRole is { } role && !Enum.IsDefined(role)) || SearchName(item.Name) != item.Name)
                return null;
            CheckSavedQuery(item.Query);
            _ = MessageSearch.WithinMailbox(item);
            return item;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Keep the individual malformed or future-version preference intact.
            return null;
        }
    }

    public async Task<SavedSearchCatalog> ListSavedSearchesAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SearchCatalogCoreAsync(accountId, cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }

    private async Task<SavedSearchCatalog> SearchCatalogCoreAsync(Guid accountId, CancellationToken ct)
    {
        var prefix = SearchPrefix(accountId);
        var rows = await _db.Preferences.AsNoTracking()
            .Where(p => p.Key.StartsWith(prefix) && _db.Accounts.Any(a => a.Id == accountId))
            .ToListAsync(ct).ConfigureAwait(false);
        var searches = rows.Select(ReadSearch).OfType<SavedSearch>()
            .Where(s => s.AccountId == accountId).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Id).ToList();
        return new(searches, rows.Count - searches.Count);
    }

    private static SavedSearchUnavailableException ChangedSearch() =>
        new("This saved search is unavailable. Reopen Saved searches to check for changes.");

    private async Task<MailboxInfo> SearchMailboxInfoAsync(Guid owner, Guid mailbox, CancellationToken ct)
    {
        var m = await _db.Mailboxes.AsNoTracking()
            .Where(m => m.AccountId == owner && m.Id == mailbox && _db.Accounts.Any(a => a.Id == owner))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw new SavedSearchUnavailableException("The saved mailbox is unavailable. Choose a mailbox and save a new search.");
        return new MailboxInfo(m.Id, m.AccountId, m.Name, m.Path, m.Role) { UidValidity = m.UidValidity };
    }

    private async Task<PreferenceRecord> CheckSearchAsync(SavedSearch observed, CancellationToken ct)
    {
        var key = SearchKey(observed);
        var row = await _db.Preferences.AsNoTracking().SingleOrDefaultAsync(p => p.Key == key, ct).ConfigureAwait(false);
        if (row is null || ReadSearch(row) != observed) throw ChangedSearch();
        return row;
    }

    private async Task CheckBatchSearchAsync(SavedSearch saved, MailboxInfo source, CancellationToken ct)
    {
        if (saved.AccountId != source.AccountId || saved.MailboxId != source.Id) throw ChangedSearch();
        await CheckSearchAsync(saved, ct).ConfigureAwait(false);
    }

    private async Task<MailboxInfo> ResolveSearchAsync(SavedSearch observed, CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CheckSearchAsync(observed, ct).ConfigureAwait(false);
            return await SearchMailboxInfoAsync(observed.AccountId, observed.MailboxId, ct).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }

    private static SavedSearch Refine(SavedSearch item, MailboxInfo mailbox, string query)
    {
        if (query == item.Query) return item;
        // Editing a non-location term after a rename must keep the old label
        // bound. An explicit change to the location is evaluated as of today.
        static IEnumerable<MessageSearch.ScopeTerm> Locations(string text) =>
            MessageSearch.OrClauses(text).SelectMany(clause => MessageSearch.Parse(clause).Scopes);
        return Locations(query).SequenceEqual(Locations(item.Query))
            ? item with { Query = query }
            : item with { Query = query, OriginalName = mailbox.Name, OriginalPath = mailbox.Path, OriginalRole = mailbox.Role };
    }

    public Task<SavedSearchResult> RunSavedSearchAsync(SavedSearch observed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observed);
        return PreviewSavedSearchAsync(observed, observed.Query, cancellationToken);
    }

    public async Task<SavedSearchResult> PreviewSavedSearchAsync(SavedSearch observed, string input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observed);
        var current = await ResolveSearchAsync(observed, cancellationToken).ConfigureAwait(false);
        var query = MessageSearch.WithinMailbox(Refine(observed, current, CheckSavedQuery(input)));
        var messages = await SearchMessagesAsync(observed.AccountId, observed.MailboxId, query, cancellationToken)
            .ConfigureAwait(false);

        // Never hold a write transaction over a potentially large text search.
        // A concurrent removal or replacement must invalidate the result.
        var mailbox = await ResolveSearchAsync(observed, cancellationToken).ConfigureAwait(false);
        if (messages.Any(m => m.AccountId != mailbox.AccountId || m.MailboxId != mailbox.Id))
            throw ChangedSearch();
        return new(mailbox, query, messages);
    }

    public Task<SavedSearch> SaveSearchAsync(Guid accountId, Guid mailboxId, string name, string query,
        CancellationToken cancellationToken = default) =>
        WriteSavedSearchAsync(accountId, mailboxId, null, SearchName(name), CheckSavedQuery(query), cancellationToken);

    public Task<SavedSearch> RenameSavedSearchAsync(SavedSearch observed, string name,
        CancellationToken cancellationToken = default) =>
        WriteSavedSearchAsync(observed.AccountId, observed.MailboxId, observed, SearchName(name), null, cancellationToken);

    public Task<SavedSearch> UpdateSavedSearchAsync(SavedSearch observed, string query,
        CancellationToken cancellationToken = default) =>
        WriteSavedSearchAsync(observed.AccountId, observed.MailboxId, observed, observed.Name, CheckSavedQuery(query),
            cancellationToken);

    private async Task<SavedSearch> WriteSavedSearchAsync(Guid owner, Guid mailboxId, SavedSearch? observed,
        string name, string? query, CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Serialize the name check with insertion across windows. Individual
            // rows keep unrelated saves and unknown formats out of this write.
            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var mailbox = await SearchMailboxInfoAsync(owner, mailboxId, ct).ConfigureAwait(false);
            var previous = observed is null ? null : await CheckSearchAsync(observed, ct).ConfigureAwait(false);
            var catalog = await SearchCatalogCoreAsync(owner, ct).ConfigureAwait(false);
            if (catalog.Items.Any(s => s.MailboxId == mailboxId && s.Id != observed?.Id
                    && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A search with this name already exists in this mailbox.");

            var next = observed is null
                ? new SavedSearch(Guid.NewGuid(), Guid.NewGuid(), owner, mailboxId,
                    name, query!, mailbox.Name, mailbox.Path, mailbox.Role)
                : Refine(observed, mailbox, query ?? observed.Query) with { Revision = Guid.NewGuid(), Name = name };
            _ = MessageSearch.WithinMailbox(next);
            var key = SearchKey(next);
            var encoded = JsonSerializer.Serialize(new SavedSearchPreference(1, next),
                SavedSearchJson.Default.SavedSearchPreference);
            var changed = previous is null
                ? await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO Preferences ("Key", "Value") VALUES ({key}, {encoded})
                    """, ct).ConfigureAwait(false)
                : await _db.Preferences.Where(p => p.Key == key && p.Value == previous.Value)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Value, encoded), ct).ConfigureAwait(false);
            if (changed != 1) throw ChangedSearch();
            await CheckSearchAsync(next, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return next;
        }
        finally { _dbGate.Release(); }
    }

    public async Task DeleteSavedSearchAsync(SavedSearch observed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observed);
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A deleted mailbox still leaves a removable saved condition.
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var row = await CheckSearchAsync(observed, cancellationToken).ConfigureAwait(false);
            var count = await _db.Preferences.Where(p => p.Key == row.Key && p.Value == row.Value)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            if (count != 1 || await _db.Preferences.AnyAsync(p => p.Key == row.Key, cancellationToken).ConfigureAwait(false))
                throw ChangedSearch();
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }
}
