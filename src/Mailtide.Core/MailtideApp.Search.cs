using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;
using SearchField = Mailtide.Core.MessageSearch.SearchField;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    public Task<IReadOnlyList<MessageInfo>> SearchMessagesAsync(
        Guid accountId,
        Guid mailboxId,
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return ListMessagesAsync(accountId, mailboxId, cancellationToken);
        }

        return SearchMailboxAsync(accountId, mailboxId, query, cancellationToken);
    }

    public Task<IReadOnlyList<MessageInfo>> SearchUnifiedInboxAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return ListUnifiedInboxAsync(cancellationToken);
        }

        return SearchUnifiedAsync(query, cancellationToken);
    }

    private async Task<IReadOnlyList<MessageInfo>> SearchMailboxAsync(
        Guid accountId,
        Guid mailboxId,
        string query,
        CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var clauses = MessageSearch.OrClauses(query);
            if (clauses.Count > 1)
            {
                var seen = new HashSet<Guid>();
                var merged = new List<MessageInfo>();
                foreach (var clause in clauses)
                {
                    foreach (var item in await SearchMailboxClauseAsync(
                                 accountId, mailboxId, clause, cancellationToken)
                                 .ConfigureAwait(false))
                    {
                        if (seen.Add(item.Id))
                        {
                            merged.Add(item);
                        }
                    }
                }

                return merged
                    .OrderByDescending(item => item.ReceivedAt)
                    .ThenBy(item => item.Subject, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.Id)
                    .ToList();
            }

            return await SearchMailboxClauseAsync(accountId, mailboxId, query, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    // Called under the same Message lease and database gate as the edit.
    // Narrow by local ID first. A search operator may never broaden a batch.
    private async Task<bool> MatchesBatchAsync(MailboxInfo source, Guid messageId, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        foreach (var clause in MessageSearch.OrClauses(query))
        {
            var found = await SearchMailboxClauseAsync(source.AccountId, source.Id, clause, ct, messageId)
                .ConfigureAwait(false);
            if (found.Count != 0) return true;
        }
        return false;
    }

    private async Task<IReadOnlyList<MessageInfo>> SearchMailboxClauseAsync(
        Guid accountId,
        Guid mailboxId,
        string query,
        CancellationToken cancellationToken,
        Guid? restrictTo = null)
    {
        var parsed = MessageSearch.Parse(query);
        var scoped = _db.Messages.AsNoTracking().Where(m => m.AccountId == accountId);
        if (restrictTo is { } messageId)
            scoped = scoped.Where(m => m.Id == messageId && m.MailboxId == mailboxId);
        if (!parsed.Scopes.Any(s => !s.Negated))
            scoped = scoped.Where(m => m.MailboxId == mailboxId);
        scoped = await ScopeToMailboxesAsync(scoped, accountId, parsed, cancellationToken).ConfigureAwait(false);
        return await ExecuteSearchAsync(scoped, parsed, cancellationToken, snippetsEnabled: !restrictTo.HasValue).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<MessageInfo>> SearchUnifiedAsync(
        string query,
        CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var clauses = MessageSearch.OrClauses(query);
            if (clauses.Count > 1)
            {
                var seen = new HashSet<Guid>();
                var merged = new List<MessageInfo>();
                foreach (var clause in clauses)
                {
                    foreach (var item in await SearchUnifiedClauseAsync(clause, cancellationToken)
                                 .ConfigureAwait(false))
                    {
                        if (seen.Add(item.Id))
                        {
                            merged.Add(item);
                        }
                    }
                }

                return merged
                    .OrderByDescending(item => item.ReceivedAt)
                    .ThenBy(item => item.Subject, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.Id)
                    .ToList();
            }

            return await SearchUnifiedClauseAsync(query, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private async Task<IReadOnlyList<MessageInfo>> SearchUnifiedClauseAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var parsed = MessageSearch.Parse(query);
        var scoped = parsed.Scopes.Any(s => !s.Negated)
            ? _db.Messages.AsNoTracking()
            : UnifiedInboxMessages().AsNoTracking();
        scoped = await ScopeToMailboxesAsync(scoped, null, parsed, cancellationToken).ConfigureAwait(false);
        return await ExecuteSearchAsync(scoped, parsed, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IQueryable<MessageRecord>> ScopeToMailboxesAsync(
        IQueryable<MessageRecord> messages,
        Guid? accountId,
        MessageSearch.Parsed parsed,
        CancellationToken cancellationToken)
    {
        if (parsed.Scopes.Count == 0) return messages;
        var query = _db.Mailboxes.AsNoTracking();
        if (accountId is { } id)
            query = query.Where(mailbox => mailbox.AccountId == id);

        // Negation subtracts from the original scope. A negative term by
        // itself never grants access to a wider set of Mailboxes.
        var names = parsed.Scopes.Where(s => s.Name is not null).ToList();
        foreach (var scope in parsed.Scopes)
        {
            if (scope.Role is { } role)
            {
                query = scope.Negated
                    ? query.Where(box => box.Role != role)
                    : query.Where(box => box.Role == role);
            }
            if (scope.Anywhere && scope.Negated)
                return messages.Where(m => false);
        }
        if (names.Count == 0)
            return messages.Where(m => query.Select(box => box.Id).Contains(m.MailboxId));

        var listed = await query.Select(box => new { box.Id, box.Name, box.Path })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var matching = listed.Where(box => names.TrueForAll(s =>
                MessageSearch.MailboxMatchesIn(box.Name, box.Path, s.Name) != s.Negated))
            .Select(box => box.Id).ToList();
        return messages.Where(m => EF.Parameter(matching).Contains(m.MailboxId));
    }

    private IQueryable<MessageRecord> FilterFlags(IQueryable<MessageRecord> scoped, MessageSearch.Parsed parsed)
    {
        if (parsed.FlaggedOnly)
        {
            scoped = scoped.Where(m => m.IsFlagged);
        }

        if (parsed.NotFlagged)
        {
            scoped = scoped.Where(m => !m.IsFlagged);
        }

        if (parsed.UnreadOnly)
        {
            scoped = scoped.Where(m => !m.IsRead);
        }

        if (parsed.ReadOnly)
        {
            scoped = scoped.Where(m => m.IsRead);
        }

        if (parsed.AttachmentOnly)
        {
            scoped = scoped.Where(m => _db.Attachments.Any(a => a.MessageId == m.Id));
        }

        if (parsed.WithoutAttachment)
        {
            scoped = scoped.Where(m => !_db.Attachments.Any(a => a.MessageId == m.Id));
        }

        return scoped;
    }

    // Read each participating Mailbox once. Flag searches need the same
    // headers both for membership and for the full conversation. A subquery
    // excludes mailboxes with no hits unless one contains the open reader.
    public async Task<FilteredThreads?> TryFilterThreadsAsync(Guid? accountId, Guid? mailboxId, string query,
        Guid? readingId, CancellationToken cancellationToken = default)
    {
        if (accountId.HasValue != mailboxId.HasValue)
            throw new ArgumentException("Provide both the account and mailbox, or neither for Unified Inbox.");
        if (!MessageSearch.IsChipFilterOnly(query) || MessageSearch.OrClauses(query).Count != 1) return null;
        var parsed = MessageSearch.Parse(query);
        if (parsed.FailedOnly || parsed.Scopes.Count != 0) return null;

        List<MessageHeader> headers;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var source = mailboxId is null ? UnifiedInboxMessages()
                : _db.Messages.Where(m => m.AccountId == accountId && m.MailboxId == mailboxId);
            var selected = FilterFlags(source, parsed).Select(m => m.MailboxId);
            if (readingId is not null)
                selected = selected.Concat(source.Where(m => m.Id == readingId).Select(m => m.MailboxId));
            headers = await MessageHeaders(source.Where(m => selected.Contains(m.MailboxId)))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }

        cancellationToken.ThrowIfCancellationRequested();
        var hits = new List<MessageInfo>();
        var threads = new List<MessageThreadInfo>();
        MessageThreadInfo? reading = null;
        foreach (var box in headers.GroupBy(h => (h.AccountId, h.MailboxId)))
        {
            foreach (var thread in ReplyThreadIndex.Group(box.ToList(), cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = hits.Count;
                foreach (var member in thread.Messages)
                {
                    if (member.Id == readingId) reading = thread;
                    if (parsed.MatchesFlags(member.IsFlagged, member.IsRead, member.HasAttachments)) hits.Add(member);
                }
                if (before != hits.Count) threads.Add(thread);
            }
        }
        return new FilteredThreads(
            hits.OrderByDescending(m => m.ReceivedAt).ThenBy(m => m.Subject, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.Id).ToList(),
            threads.OrderByDescending(t => t.Latest.ReceivedAt)
                .ThenBy(t => t.Latest.Subject, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Latest.Id).ToList(),
            reading);
    }

    private async Task<IReadOnlyList<MessageInfo>> ExecuteSearchAsync(
        IQueryable<MessageRecord> scoped,
        MessageSearch.Parsed parsed,
        CancellationToken cancellationToken,
        bool snippetsEnabled = true)
    {
        scoped = FilterFlags(scoped, parsed);
        foreach (var term in parsed.Fields)
        {
            if (term.IsSelf || term.Field == SearchField.MessageId) continue;
            var value = term.Value;
            var exclude = term.Negated;
            scoped = term.Field switch
            {
                SearchField.From => scoped.Where(m => MessageSearch.ContainsIgnoreCase(m.FromAddress, value) != exclude),
                SearchField.To => scoped.Where(m => MessageSearchIndex.RecipientContains(m.ToAddresses, value) != exclude),
                SearchField.Cc => scoped.Where(m => MessageSearchIndex.RecipientContains(m.CcAddresses, value) != exclude),
                SearchField.Bcc => scoped.Where(m => MessageSearchIndex.RecipientContains(m.BccAddresses, value) != exclude),
                SearchField.Subject => scoped.Where(m => MessageSearch.ContainsIgnoreCase(m.Subject, value) != exclude),
                SearchField.Filename => scoped.Where(m => _db.Attachments.Any(a => a.MessageId == m.Id
                    && MessageSearch.ContainsIgnoreCase(a.FileName, value)) != exclude),
                _ => throw new InvalidOperationException("Unknown search field."),
            };
        }

        foreach (var size in parsed.Sizes)
        {
            var bytes = size.Bytes;
            var exclude = size.Negated;
            scoped = size.Larger
                ? scoped.Where(m => (m.SizeBytes > bytes) != exclude)
                : scoped.Where(m => (m.SizeBytes < bytes) != exclude);
        }

        if (parsed.TextExcludes is { Count: > 0 } textExcludes)
        {
            foreach (var exclude in textExcludes)
            {
                scoped = FilterText(scoped, exclude, excludeMatches: true);
            }
        }

        if (!string.IsNullOrEmpty(parsed.Text))
        {
            scoped = FilterText(scoped, parsed.Text, excludeMatches: false);
        }

        var records = await MessageHeaders(scoped).ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var date in parsed.Dates)
            records = records.Where(m => date.Matches(m.ReceivedAt)).ToList();

        foreach (var id in parsed.Fields.Where(f => f.Field == SearchField.MessageId))
        {
            records = records.Where(m => MessageSearch.MatchesMessageId(m.InternetMessageId, id.Value) != id.Negated)
                .ToList();
        }

        if (parsed.Fields.Any(f => f.IsSelf))
        {
            var self = await SelfMailboxAddressesAsync(cancellationToken).ConfigureAwait(false);
            var conditions = parsed.Fields.Where(f => f.IsSelf).ToList();
            bool Recipient(string packed) =>
                PackedStringList.Decode(packed).Any(item => MessageSearch.ContainsSelf(item, self));
            records = records.Where(m =>
            {
                var from = MessageSearch.ContainsSelf(m.FromAddress, self);
                var to = Recipient(m.ToAddresses);
                var cc = Recipient(m.CcAddresses);
                var bcc = Recipient(m.BccAddresses);
                return conditions.TrueForAll(f => f.MatchesSelf(from, to, cc, bcc));
            }).ToList();
        }

        var snippets = !snippetsEnabled || string.IsNullOrWhiteSpace(parsed.Text)
            ? null : await SearchSnippetsAsync(records, parsed.Text, cancellationToken).ConfigureAwait(false);
        return OrderMessages(records, snippets);
    }

    private IQueryable<MessageRecord> FilterText(
        IQueryable<MessageRecord> scoped, string text, bool excludeMatches)
    {
        var needle = text.ToLowerInvariant();
        var prefix = MessageSearchIndex.PrefixMatches(_db, text);
        var substring = MessageSearchIndex.SubstringMatches(_db, needle);
        return scoped.Where(m => (prefix.Contains(m.Id) || substring.Contains(m.Id)
            || _db.Attachments.Any(a => a.MessageId == m.Id && MessageSearch.ContainsIgnoreCase(a.FileName, needle)))
            != excludeMatches);
    }

    private async Task<Dictionary<Guid, string>> SearchSnippetsAsync(
        List<MessageHeader> matches, string needle, CancellationToken cancellationToken)
    {
        var snippets = new Dictionary<Guid, string>(matches.Count);
        foreach (var ids in matches.Select(m => m.Id).Chunk(400))
        {
            var htmlIds = new List<Guid>();
            var bodies = _db.Messages.Where(m => ids.Contains(m.Id))
                .Select(m => new { m.Id, m.BodyText, HasHtml = m.BodyHtml != null });
            await foreach (var body in bodies.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (body.HasHtml && !body.BodyText.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    htmlIds.Add(body.Id);
                }
                else
                {
                    snippets[body.Id] = MessagePreview.FromBodyText(body.BodyText, needle);
                }
            }

            if (htmlIds.Count > 0)
            {
                var html = _db.Messages.Where(m => htmlIds.Contains(m.Id)).Select(m => new { m.Id, m.BodyHtml });
                await foreach (var body in html.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    var text = HtmlText.Strip(body.BodyHtml);
                    if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        snippets[body.Id] = MessagePreview.FromBodyText(text, needle);
                    }
                }
            }
        }

        return snippets;
    }

    private async Task<IReadOnlyList<string>> SelfMailboxAddressesAsync(CancellationToken cancellationToken)
    {
        var emails = await _db.Accounts
            .AsNoTracking()
            .Select(account => account.EmailAddress)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var addresses = new List<string>();
        foreach (var email in emails)
        {
            if (MailAddresses.TryGetMailbox(email, out var address, out _))
            {
                addresses.Add(address);
            }
            else if (!string.IsNullOrWhiteSpace(email))
            {
                addresses.Add(email.Trim());
            }
        }

        return addresses;
    }
}
