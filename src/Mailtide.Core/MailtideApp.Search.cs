using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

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
                    .ThenBy(item => item.Subject)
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

    private async Task<IReadOnlyList<MessageInfo>> SearchMailboxClauseAsync(
        Guid accountId,
        Guid mailboxId,
        string query,
        CancellationToken cancellationToken)
    {
        var parsed = MessageSearch.Parse(query);
        var scoped = _db.Messages.AsNoTracking().Where(m => m.AccountId == accountId);
        if (!parsed.InAnywhere)
        {
            if (!string.IsNullOrEmpty(parsed.InMailboxContains) || parsed.InRole is not null)
            {
                scoped = await ScopeToMailboxesAsync(scoped, accountId, parsed, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                scoped = scoped.Where(m => m.MailboxId == mailboxId);
            }
        }

        return await ExecuteSearchAsync(scoped, parsed, cancellationToken).ConfigureAwait(false);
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
                    .ThenBy(item => item.Subject)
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
        var scoped = _db.Messages.AsNoTracking();
        if (!parsed.InAnywhere)
        {
            scoped = await ScopeToMailboxesAsync(scoped, null, parsed, cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteSearchAsync(scoped, parsed, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IQueryable<MessageRecord>> ScopeToMailboxesAsync(
        IQueryable<MessageRecord> messages,
        Guid? accountId,
        MessageSearch.Parsed parsed,
        CancellationToken cancellationToken)
    {
        var query = _db.Mailboxes.AsNoTracking();
        if (accountId is { } id)
        {
            query = query.Where(mailbox => mailbox.AccountId == id);
        }

        if (string.IsNullOrEmpty(parsed.InMailboxContains))
        {
            var role = parsed.InRole ?? MailboxRole.Inbox;
            var ids = query.Where(mailbox => mailbox.Role == role).Select(mailbox => mailbox.Id);
            return messages.Where(m => ids.Contains(m.MailboxId));
        }

        var listed = await query
            .Select(mailbox => new { mailbox.Id, mailbox.Name, mailbox.Path })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var matching = listed
            .Where(mailbox => MessageSearch.MailboxMatchesIn(mailbox.Name, mailbox.Path, parsed.InMailboxContains))
            .Select(mailbox => mailbox.Id)
            .ToList();
        return messages.Where(m => EF.Parameter(matching).Contains(m.MailboxId));
    }

    private async Task<IReadOnlyList<MessageInfo>> ExecuteSearchAsync(
        IQueryable<MessageRecord> scoped,
        MessageSearch.Parsed parsed,
        CancellationToken cancellationToken)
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

        if (!string.IsNullOrEmpty(parsed.FromContains))
        {
            var fromNeedle = parsed.FromContains.ToLowerInvariant();
            scoped = scoped.Where(m => m.FromAddress.ToLower().Contains(fromNeedle));
        }

        if (!string.IsNullOrEmpty(parsed.ToContains))
        {
            var toNeedle = parsed.ToContains.ToLowerInvariant();
            scoped = scoped.Where(m => m.ToAddresses.ToLower().Contains(toNeedle));
        }

        if (!string.IsNullOrEmpty(parsed.CcContains))
        {
            var ccNeedle = parsed.CcContains.ToLowerInvariant();
            scoped = scoped.Where(m => m.CcAddresses.ToLower().Contains(ccNeedle));
        }

        if (!string.IsNullOrEmpty(parsed.BccContains))
        {
            var bccNeedle = parsed.BccContains.ToLowerInvariant();
            scoped = scoped.Where(m => m.BccAddresses.ToLower().Contains(bccNeedle));
        }

        if (!string.IsNullOrEmpty(parsed.SubjectContains))
        {
            var subjectNeedle = parsed.SubjectContains.ToLowerInvariant();
            scoped = scoped.Where(m => m.Subject.ToLower().Contains(subjectNeedle));
        }

        if (parsed.AttachmentOnly)
        {
            scoped = scoped.Where(m => _db.Attachments.Any(a => a.MessageId == m.Id));
        }

        if (!string.IsNullOrEmpty(parsed.FilenameContains))
        {
            var needle = parsed.FilenameContains.ToLowerInvariant();
            scoped = scoped.Where(m => _db.Attachments.Any(a => a.MessageId == m.Id
                && a.FileName.ToLower().Contains(needle)));
        }

        if (!string.IsNullOrEmpty(parsed.FromExclude))
        {
            var fromExclude = parsed.FromExclude.ToLowerInvariant();
            scoped = scoped.Where(m => !m.FromAddress.ToLower().Contains(fromExclude));
        }

        if (!string.IsNullOrEmpty(parsed.ToExclude))
        {
            var toExclude = parsed.ToExclude.ToLowerInvariant();
            scoped = scoped.Where(m => !m.ToAddresses.ToLower().Contains(toExclude));
        }

        if (!string.IsNullOrEmpty(parsed.CcExclude))
        {
            var ccExclude = parsed.CcExclude.ToLowerInvariant();
            scoped = scoped.Where(m => !m.CcAddresses.ToLower().Contains(ccExclude));
        }

        if (!string.IsNullOrEmpty(parsed.BccExclude))
        {
            var bccExclude = parsed.BccExclude.ToLowerInvariant();
            scoped = scoped.Where(m => !m.BccAddresses.ToLower().Contains(bccExclude));
        }

        if (!string.IsNullOrEmpty(parsed.SubjectExclude))
        {
            var subjectExclude = parsed.SubjectExclude.ToLowerInvariant();
            scoped = scoped.Where(m => !m.Subject.ToLower().Contains(subjectExclude));
        }

        if (parsed.WithoutAttachment)
        {
            scoped = scoped.Where(m => !_db.Attachments.Any(a => a.MessageId == m.Id));
        }

        if (!string.IsNullOrEmpty(parsed.FilenameExclude))
        {
            var needle = parsed.FilenameExclude.ToLowerInvariant();
            scoped = scoped.Where(m => !_db.Attachments.Any(a => a.MessageId == m.Id
                && a.FileName.ToLower().Contains(needle)));
        }

        if (parsed.LargerThan is { } largerThan)
        {
            scoped = scoped.Where(m => m.SizeBytes > largerThan);
        }

        if (parsed.SmallerThan is { } smallerThan)
        {
            scoped = scoped.Where(m => m.SizeBytes < smallerThan);
        }

        if (parsed.TextExcludes is { Count: > 0 } textExcludes)
        {
            foreach (var exclude in textExcludes)
            {
                var needle = exclude.ToLowerInvariant();
                if (MessageSearchIndex.CanIndexSubstring(needle))
                {
                    var excluded = MessageSearchIndex.SubstringMatches(_db, needle);
                    scoped = scoped.Where(m => !excluded.Contains(m.Id));
                }
                else
                {
                    scoped = scoped.Where(m => !m.Subject.ToLower().Contains(needle)
                        && !m.FromAddress.ToLower().Contains(needle) && !m.BodyText.ToLower().Contains(needle));
                }
            }
        }

        if (!string.IsNullOrEmpty(parsed.Text))
        {
            var needle = parsed.Text.ToLowerInvariant();
            var prefix = MessageSearchIndex.PrefixMatches(_db, parsed.Text);
            if (MessageSearchIndex.CanIndexSubstring(needle))
            {
                var substring = MessageSearchIndex.SubstringMatches(_db, needle);
                scoped = scoped.Where(m => prefix.Contains(m.Id) || substring.Contains(m.Id)
                    || _db.Attachments.Any(a => a.MessageId == m.Id && a.FileName.ToLower().Contains(needle)));
            }
            else
            {
                scoped = scoped.Where(m => prefix.Contains(m.Id)
                    || m.Subject.ToLower().Contains(needle) || m.FromAddress.ToLower().Contains(needle)
                    || m.BodyText.ToLower().Contains(needle)
                    || _db.Attachments.Any(a => a.MessageId == m.Id && a.FileName.ToLower().Contains(needle)));
            }
        }

        var records = await MessageHeaders(scoped).ToListAsync(cancellationToken).ConfigureAwait(false);

        if (parsed.After is { } after)
        {
            records = records.Where(m => m.ReceivedAt >= after).ToList();
        }

        if (parsed.Before is { } before)
        {
            records = records.Where(m => m.ReceivedAt < before).ToList();
        }

        if (!string.IsNullOrEmpty(parsed.MessageIdContains))
        {
            records = records
                .Where(m => MessageSearch.MatchesMessageId(m.InternetMessageId, parsed.MessageIdContains))
                .ToList();
        }

        if (parsed.FromMe || parsed.ToMe)
        {
            var self = await SelfMailboxAddressesAsync(cancellationToken).ConfigureAwait(false);
            if (parsed.FromMe)
            {
                records = records
                    .Where(m => MessageSearch.ContainsSelf(m.FromAddress, self))
                    .ToList();
            }

            if (parsed.ToMe)
            {
                records = records
                    .Where(m => MessageSearch.ContainsSelf(m.ToAddresses, self)
                        || MessageSearch.ContainsSelf(m.CcAddresses, self)
                        || MessageSearch.ContainsSelf(m.BccAddresses, self))
                    .ToList();
            }
        }

        var snippets = string.IsNullOrWhiteSpace(parsed.Text)
            ? null : await SearchSnippetsAsync(records, parsed.Text, cancellationToken).ConfigureAwait(false);
        return OrderMessages(records, snippets);
    }

    private async Task<Dictionary<Guid, string>> SearchSnippetsAsync(
        List<MessageHeader> matches, string needle, CancellationToken cancellationToken)
    {
        var snippets = new Dictionary<Guid, string>(matches.Count);
        foreach (var ids in matches.Select(m => m.Id).Chunk(400))
        {
            var htmlIds = new List<Guid>();
            var bodies = _db.Messages.Where(m => ids.Contains(m.Id)).Select(m => new { m.Id, m.BodyText });
            await foreach (var body in bodies.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(body.BodyText))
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
                    snippets[body.Id] = MessagePreview.FromBodyText(HtmlText.Strip(body.BodyHtml), needle);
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
