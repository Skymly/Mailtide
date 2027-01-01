using System.Globalization;

namespace Mailtide.Core;

public static class MessageSearch
{
    public const string FlaggedOperator = "is:flagged";
    public const string StarredOperator = "is:starred";
    public const string UnreadOperator = "is:unread";
    public const string FailedOperator = "is:failed";
    public const string ReadOperator = "is:read";
    public const string AttachmentOperator = "has:attachment";
    public const string FromOperatorPrefix = "from:";
    public const string ToOperatorPrefix = "to:";
    public const string CcOperatorPrefix = "cc:";
    public const string BccOperatorPrefix = "bcc:";
    public const string SubjectOperatorPrefix = "subject:";
    public const string AfterOperatorPrefix = "after:";
    public const string BeforeOperatorPrefix = "before:";
    public const string OlderThanOperatorPrefix = "older_than:";
    public const string NewerThanOperatorPrefix = "newer_than:";
    public const string InOperatorPrefix = "in:";
    public const string LabelOperatorPrefix = "label:";
    public const string FilenameOperatorPrefix = "filename:";
    public const string FileOperatorPrefix = "file:";
    public const string Rfc822MessageIdOperatorPrefix = "rfc822msgid:";
    public const string MessageIdOperatorPrefix = "msgid:";
    public const string OnOperatorPrefix = "on:";
    public const string LargerOperatorPrefix = "larger:";
    public const string SmallerOperatorPrefix = "smaller:";
    public const string SizeOperatorPrefix = "size:";

    public sealed record Parsed(
        bool FlaggedOnly,
        bool UnreadOnly,
        bool ReadOnly,
        bool AttachmentOnly,
        string? FromContains,
        string? ToContains,
        string? CcContains,
        string? BccContains,
        string? SubjectContains,
        string Text,
        DateTimeOffset? After = null,
        DateTimeOffset? Before = null,
        MailboxRole? InRole = null,
        string? FilenameContains = null,
        string? FromExclude = null,
        string? ToExclude = null,
        string? CcExclude = null,
        string? BccExclude = null,
        string? SubjectExclude = null,
        string? FilenameExclude = null,
        bool WithoutAttachment = false,
        IReadOnlyList<string>? TextExcludes = null,
        bool NotFlagged = false,
        bool InAnywhere = false,
        bool FailedOnly = false,
        string? MessageIdContains = null,
        long? LargerThan = null,
        long? SmallerThan = null,
        bool FromMe = false,
        bool ToMe = false,
        string? InMailboxContains = null)
    {
        // The scalar properties above describe the last chip of a given kind
        // for existing UI callers. Evaluation must keep every field predicate.
        internal bool MatchesFlags(bool flagged, bool read, bool attachment) =>
            (!FlaggedOnly || flagged) && (!NotFlagged || !flagged)
            && (!UnreadOnly || !read) && (!ReadOnly || read)
            && (!AttachmentOnly || attachment) && (!WithoutAttachment || !attachment);

        internal IReadOnlyList<FieldTerm> Fields { get; init; } = [];
        internal IReadOnlyList<DateTerm> Dates { get; init; } = [];
        internal IReadOnlyList<SizeTerm> Sizes { get; init; } = [];
        internal IReadOnlyList<ScopeTerm> Scopes { get; init; } = [];
        public bool HasExclusions => Fields.Any(f => f.Negated) || Dates.Any(d => d.Negated)
            || Sizes.Any(s => s.Negated) || Scopes.Any(s => s.Negated);
    }

    internal sealed record ScopeTerm(MailboxRole? Role, string? Name, bool Negated)
    {
        public bool Anywhere => Role is null && Name is null;
    }

    internal sealed record DateTerm(DateTimeOffset? Start, DateTimeOffset? End, bool Negated)
    {
        public bool Matches(DateTimeOffset received) =>
            ((Start is null || received >= Start) && (End is null || received < End)) != Negated;
    }

    internal sealed record SizeTerm(long Bytes, bool Larger, bool Negated)
    {
        public bool Matches(long size) => (Larger ? size > Bytes : size < Bytes) != Negated;
    }

    internal enum SearchField { From, To, Cc, Bcc, Subject, Filename, MessageId }

    internal sealed record FieldTerm(SearchField Field, string Value, bool Negated)
    {
        public bool IsSelf => Field is SearchField.From or SearchField.To or SearchField.Cc or SearchField.Bcc
            && IsMeToken(Value);

        public bool MatchesSelf(bool from, bool to, bool cc, bool bcc) =>
            (Field switch
            {
                SearchField.From => from,
                SearchField.To => to || cc || bcc,
                SearchField.Cc => cc,
                SearchField.Bcc => bcc,
                _ => throw new InvalidOperationException("Invalid identity field."),
            }) != Negated;
    }

    public static bool Matches(
        bool isFlagged,
        bool isRead,
        string subject,
        string fromAddress,
        string? bodyText,
        string? bodyHtml,
        string query,
        string? toAddresses = null,
        string? ccAddresses = null,
        string? bccAddresses = null,
        bool hasAttachment = false,
        IEnumerable<string>? attachmentNames = null,
        string? internetMessageId = null,
        long sizeBytes = 0,
        IEnumerable<string>? selfAddresses = null)
    {
        var clauses = OrClauses(query);
        if (clauses.Count > 1)
        {
            return clauses.Any(clause => Matches(
                isFlagged,
                isRead,
                subject,
                fromAddress,
                bodyText,
                bodyHtml,
                clause,
                toAddresses,
                ccAddresses,
                bccAddresses,
                hasAttachment,
                attachmentNames,
                internetMessageId,
                sizeBytes,
                selfAddresses));
        }

        var parsed = Parse(query);
        if (!parsed.MatchesFlags(isFlagged, isRead, hasAttachment)) return false;

        foreach (var term in parsed.Fields)
        {
            if (term.IsSelf)
            {
                if (!term.MatchesSelf(ContainsSelf(fromAddress, selfAddresses), ContainsSelf(toAddresses, selfAddresses),
                        ContainsSelf(ccAddresses, selfAddresses), ContainsSelf(bccAddresses, selfAddresses)))
                    return false;
                continue;
            }

            var matches = term.Field switch
            {
                SearchField.From => ContainsIgnoreCase(fromAddress, term.Value),
                SearchField.To => ContainsIgnoreCase(toAddresses, term.Value),
                SearchField.Cc => ContainsIgnoreCase(ccAddresses, term.Value),
                SearchField.Bcc => ContainsIgnoreCase(bccAddresses, term.Value),
                SearchField.Subject => ContainsIgnoreCase(subject, term.Value),
                SearchField.Filename => ContainsAnyIgnoreCase(attachmentNames, term.Value),
                SearchField.MessageId => MatchesMessageId(internetMessageId, term.Value),
                _ => throw new InvalidOperationException("Unknown search field."),
            };
            if (matches == term.Negated) return false;
        }

        if (parsed.TextExcludes is { Count: > 0 } excludes)
        {
            foreach (var exclude in excludes)
            {
                if (ContainsIgnoreCase(subject, exclude)
                    || ContainsIgnoreCase(fromAddress, exclude)
                    || ContainsIgnoreCase(bodyText, exclude)
                    || ContainsIgnoreCase(bodyHtml, exclude)
                    || ContainsAnyIgnoreCase(attachmentNames, exclude))
                {
                    return false;
                }
            }
        }

        if (parsed.Sizes.Any(size => !size.Matches(sizeBytes))) return false;

        if (string.IsNullOrEmpty(parsed.Text))
        {
            return true;
        }

        return ContainsIgnoreCase(subject, parsed.Text)
            || ContainsIgnoreCase(fromAddress, parsed.Text)
            || ContainsIgnoreCase(bodyText, parsed.Text)
            || ContainsIgnoreCase(bodyHtml, parsed.Text)
            || ContainsAnyIgnoreCase(attachmentNames, parsed.Text);
    }

    public static bool IsChipFilterOnly(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        var parsed = Parse(query);
        if (!string.IsNullOrEmpty(parsed.Text)
            || parsed.FromContains is not null
            || parsed.ToContains is not null
            || parsed.CcContains is not null
            || parsed.BccContains is not null
            || parsed.SubjectContains is not null
            || parsed.After is not null
            || parsed.Before is not null
            || parsed.InRole is not null
            || parsed.FilenameContains is not null
            || parsed.FromExclude is not null
            || parsed.ToExclude is not null
            || parsed.CcExclude is not null
            || parsed.BccExclude is not null
            || parsed.SubjectExclude is not null
            || parsed.FilenameExclude is not null
            || parsed.InAnywhere
            || parsed.MessageIdContains is not null
            || parsed.LargerThan is not null
            || parsed.SmallerThan is not null
            || parsed.HasExclusions
            || parsed.Fields.Count > 0
            || parsed.FromMe
            || parsed.ToMe
            || parsed.InMailboxContains is not null
            || parsed.TextExcludes is { Count: > 0 })
        {
            return false;
        }

        return parsed.UnreadOnly
            || parsed.ReadOnly
            || parsed.FlaggedOnly
            || parsed.NotFlagged
            || parsed.AttachmentOnly
            || parsed.WithoutAttachment
            || parsed.FailedOnly;
    }

    public static string? KeepChipFilter(string? query, bool outbox)
    {
        if (!IsChipFilterOnly(query))
        {
            return null;
        }

        var parsed = Parse(query!);
        var mailChip = parsed.UnreadOnly
            || parsed.ReadOnly
            || parsed.FlaggedOnly
            || parsed.NotFlagged
            || parsed.AttachmentOnly
            || parsed.WithoutAttachment;
        if (outbox)
        {
            return parsed.FailedOnly ? query!.Trim() : null;
        }

        return mailChip ? query!.Trim() : null;
    }

    public static string ToggleUnread(string? query) => ToggleOperator(query, UnreadOperator);

    public static string ToggleFailed(string? query) => ToggleOperator(query, FailedOperator);

    public static string ToggleFlagged(string? query) => ToggleOperator(query, FlaggedOperator);

    public static string ToggleAttachment(string? query)
    {
        var tokens = Tokenize(query ?? string.Empty).ToList();
        var removed = tokens.RemoveAll(token =>
            token.Equals(AttachmentOperator, StringComparison.OrdinalIgnoreCase)
            || token.Equals("has:attach", StringComparison.OrdinalIgnoreCase)
            || token.Equals("has:attachments", StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
        {
            tokens.Add(AttachmentOperator);
        }

        return JoinTokens(tokens);
    }

    public static string ToggleOperator(string? query, string op)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(op);
        var tokens = Tokenize(query ?? string.Empty).ToList();
        var removed = tokens.RemoveAll(token => token.Equals(op, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
        {
            tokens.Add(op);
        }

        return JoinTokens(tokens);
    }

    public static IReadOnlyList<string> Tokenize(string query)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < query.Length)
        {
            while (i < query.Length && char.IsWhiteSpace(query[i]))
            {
                i++;
            }

            if (i >= query.Length)
            {
                break;
            }

            if (query[i] == '-' && i + 1 < query.Length && query[i + 1] == '"')
            {
                i += 2;
                var start = i;
                while (i < query.Length && query[i] != '"')
                {
                    i++;
                }

                var quoted = query[start..i];
                if (quoted.Length > 0)
                {
                    tokens.Add("-" + quoted);
                }

                if (i < query.Length)
                {
                    i++;
                }

                continue;
            }

            if (query[i] == '"')
            {
                i++;
                var start = i;
                while (i < query.Length && query[i] != '"')
                {
                    i++;
                }

                var quoted = query[start..i];
                if (quoted.Length > 0)
                {
                    tokens.Add(quoted);
                }

                if (i < query.Length)
                {
                    i++;
                }

                continue;
            }

            var tokenStart = i;
            while (i < query.Length && !char.IsWhiteSpace(query[i]) && query[i] != '"')
            {
                i++;
            }

            if (i < query.Length
                && query[i] == '"'
                && i > tokenStart
                && query[i - 1] == ':')
            {
                var prefix = query[tokenStart..i];
                i++;
                var valueStart = i;
                while (i < query.Length && query[i] != '"')
                {
                    i++;
                }

                var value = query[valueStart..i];
                if (value.Length > 0)
                {
                    tokens.Add(prefix + value);
                }

                if (i < query.Length)
                {
                    i++;
                }

                continue;
            }

            var token = query[tokenStart..i];
            if (token.Length > 0)
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    public static IReadOnlyList<string> OrClauses(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [query ?? string.Empty];
        }

        var clauses = new List<string>();
        var current = new List<string>();
        foreach (var token in Tokenize(query))
        {
            if (token.Equals("OR", StringComparison.Ordinal))
            {
                if (current.Count > 0)
                {
                    clauses.Add(JoinTokens(current));
                    current.Clear();
                }

                continue;
            }

            current.Add(token);
        }

        if (current.Count > 0)
        {
            clauses.Add(JoinTokens(current));
        }

        return clauses.Count == 0 ? [query] : clauses;
    }

    public static Parsed Parse(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new Parsed(false, false, false, false, null, null, null, null, null, string.Empty);
        }

        var flaggedOnly = false;
        var unreadOnly = false;
        var failedOnly = false;
        var readOnly = false;
        var attachmentOnly = false;
        var fields = new List<FieldTerm>();
        string? Last(SearchField field, bool exclude = false) =>
            fields.LastOrDefault(f => f.Field == field && f.Negated == exclude && !f.IsSelf)?.Value;
        var withoutAttachment = false;
        var notFlagged = false;
        var textExcludes = new List<string>();
        var dates = new List<DateTerm>();
        var sizes = new List<SizeTerm>();
        var scopes = new List<ScopeTerm>();
        var now = DateTimeOffset.UtcNow;
        var textParts = new List<string>();
        foreach (var rawToken in Tokenize(query))
        {
            var negated = rawToken.StartsWith('-') && rawToken.Length > 1;
            var token = negated ? rawToken[1..] : rawToken;
            if (token.Equals(FlaggedOperator, StringComparison.OrdinalIgnoreCase)
                || token.Equals(StarredOperator, StringComparison.OrdinalIgnoreCase))
            {
                if (negated)
                {
                    notFlagged = true;
                }
                else
                {
                    flaggedOnly = true;
                }

                continue;
            }

            if (token.Equals(UnreadOperator, StringComparison.OrdinalIgnoreCase))
            {
                if (negated)
                {
                    readOnly = true;
                }
                else
                {
                    unreadOnly = true;
                }

                continue;
            }

            if (token.Equals(FailedOperator, StringComparison.OrdinalIgnoreCase))
            {
                if (!negated)
                {
                    failedOnly = true;
                }

                continue;
            }

            if (token.Equals(ReadOperator, StringComparison.OrdinalIgnoreCase))
            {
                if (negated)
                {
                    unreadOnly = true;
                }
                else
                {
                    readOnly = true;
                }

                continue;
            }

            if (token.Equals(AttachmentOperator, StringComparison.OrdinalIgnoreCase)
                || token.Equals("has:attach", StringComparison.OrdinalIgnoreCase)
                || token.Equals("has:attachments", StringComparison.OrdinalIgnoreCase))
            {
                if (negated)
                {
                    withoutAttachment = true;
                }
                else
                {
                    attachmentOnly = true;
                }

                continue;
            }

            if (TryField(token, negated, out var field))
            {
                fields.Add(field);
                continue;
            }

            if (TryPrefix(token, AfterOperatorPrefix, out var afterText)
                && TryParseDate(afterText, out var after))
                dates.Add(new(after, null, negated));
            else if (TryPrefix(token, BeforeOperatorPrefix, out var beforeText)
                && TryParseDate(beforeText, out var before))
                dates.Add(new(null, before, negated));
            else if (TryPrefix(token, OlderThanOperatorPrefix, out var olderText)
                && TryParseRelativeAge(olderText, out var older) && older <= now - DateTimeOffset.MinValue)
                dates.Add(new(null, now - older, negated));
            else if (TryPrefix(token, NewerThanOperatorPrefix, out var newerText)
                && TryParseRelativeAge(newerText, out var newer) && newer <= now - DateTimeOffset.MinValue)
                dates.Add(new(now - newer, null, negated));
            else if (TryPrefix(token, OnOperatorPrefix, out var onText)
                && TryParseDateRange(onText, out var onStart, out var onEnd))
                dates.Add(new(onStart, onEnd, negated));
            else if ((TryPrefix(token, LargerOperatorPrefix, out var largerText)
                    || TryPrefix(token, SizeOperatorPrefix, out largerText))
                && TryParseByteSize(largerText, out var larger))
                sizes.Add(new(larger, true, negated));
            else if (TryPrefix(token, SmallerOperatorPrefix, out var smallerText)
                && TryParseByteSize(smallerText, out var smaller))
                sizes.Add(new(smaller, false, negated));
            else if (TryScope(token, negated, out var scope))
                scopes.Add(scope);
            else if (negated)
            {
                textExcludes.Add(token);
            }
            else textParts.Add(token);
        }

        return new Parsed(
            flaggedOnly,
            unreadOnly,
            readOnly,
            attachmentOnly,
            Last(SearchField.From),
            Last(SearchField.To),
            Last(SearchField.Cc),
            Last(SearchField.Bcc),
            Last(SearchField.Subject),
            string.Join(' ', textParts),
            dates.Where(d => !d.Negated).Max(d => d.Start),
            dates.Where(d => !d.Negated).Min(d => d.End),
            scopes.LastOrDefault(s => !s.Negated && s.Role is not null)?.Role,
            Last(SearchField.Filename),
            Last(SearchField.From, exclude: true),
            Last(SearchField.To, exclude: true),
            Last(SearchField.Cc, exclude: true),
            Last(SearchField.Bcc, exclude: true),
            Last(SearchField.Subject, exclude: true),
            Last(SearchField.Filename, exclude: true),
            withoutAttachment,
            textExcludes,
            notFlagged,
            scopes.Any(s => !s.Negated && s.Anywhere),
            failedOnly,
            Last(SearchField.MessageId),
            sizes.Where(s => !s.Negated && s.Larger).Max(s => (long?)s.Bytes),
            sizes.Where(s => !s.Negated && !s.Larger).Min(s => (long?)s.Bytes),
            fields.Any(f => f.IsSelf && !f.Negated && f.Field == SearchField.From),
            fields.Any(f => f.IsSelf && !f.Negated && f.Field != SearchField.From),
            scopes.LastOrDefault(s => !s.Negated && s.Name is not null)?.Name)
        {
            Fields = fields,
            Dates = dates,
            Sizes = sizes,
            Scopes = scopes,
        };
    }

    private static bool TryScope(string token, bool negated, out ScopeTerm scope)
    {
        if (TryPrefix(token, InOperatorPrefix, out var name) || TryPrefix(token, LabelOperatorPrefix, out name))
        {
            if (IsAnywhereMailbox(name)) scope = new(null, null, negated);
            else if (TryParseMailboxRole(name, out var role)) scope = new(role, null, negated);
            else scope = new(null, name, negated);
            return true;
        }
        if (TryPrefix(token, "is:", out var value) && TryParseMailboxRole(value, out var parsed))
        {
            scope = new(parsed, null, negated);
            return true;
        }
        scope = null!;
        return false;
    }

    // Bind location predicates to the explicitly chosen Mailbox at save time.
    // A subsequent rename cannot redirect a clause to a different Mailbox with
    // the old name. Every surviving OR branch executes in that same local ID.
    internal static string WithinMailbox(SavedSearch search)
    {
        var eligible = new List<string>();
        foreach (var clause in OrClauses(search.Query))
        {
            var tokens = new List<string>();
            var include = true;
            foreach (var raw in Tokenize(clause))
            {
                var negative = raw.StartsWith('-') && raw.Length > 1;
                if (!TryScope(negative ? raw[1..] : raw, negative, out var scope))
                {
                    tokens.Add(raw);
                    continue;
                }

                var matches = scope.Anywhere || (scope.Role is { } role
                    ? search.OriginalRole == role
                    : MailboxMatchesIn(search.OriginalName, search.OriginalPath, scope.Name));
                if (matches == scope.Negated) include = false;
            }

            if (!include) continue;
            if (tokens.Count == 0) return string.Empty;
            eligible.Add(JoinTokens(tokens));
        }

        if (eligible.Count == 0)
            throw new ArgumentException("The location filters exclude the chosen mailbox. Check the search scope.");
        return string.Join(" OR ", eligible);
    }

    private static bool TryField(string token, bool negated, out FieldTerm field)
    {
        var colon = token.IndexOf(':');
        if (colon > 0 && colon < token.Length - 1)
        {
            SearchField? kind = token[..(colon + 1)].ToLowerInvariant() switch
            {
                FromOperatorPrefix => SearchField.From,
                ToOperatorPrefix => SearchField.To,
                CcOperatorPrefix => SearchField.Cc,
                BccOperatorPrefix => SearchField.Bcc,
                SubjectOperatorPrefix => SearchField.Subject,
                FilenameOperatorPrefix or FileOperatorPrefix => SearchField.Filename,
                Rfc822MessageIdOperatorPrefix or MessageIdOperatorPrefix => SearchField.MessageId,
                _ => null,
            };
            if (kind.HasValue)
            {
                field = new(kind.Value, token[(colon + 1)..], negated);
                return true;
            }
        }
        field = null!;
        return false;
    }

    private static string JoinTokens(IEnumerable<string> tokens) =>
        string.Join(' ', tokens.Select(QuoteToken));

    private static string QuoteToken(string token)
    {
        if (token.IndexOfAny([' ', '	']) < 0)
        {
            return token;
        }

        var colon = token.IndexOf(':');
        if (colon > 0 && colon < token.Length - 1)
        {
            return token[..(colon + 1)] + '"' + token[(colon + 1)..] + '"';
        }

        return '"' + token + '"';
    }

    public static bool MailboxMatchesIn(string? name, string? path, string? inMailbox)
    {
        if (string.IsNullOrWhiteSpace(inMailbox))
        {
            return false;
        }

        var needle = NormalizeInMailbox(inMailbox);
        if (needle.Length == 0)
        {
            return false;
        }

        if (MatchesInNeedle(name, needle) || MatchesInNeedle(path, needle))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalizedPath = NormalizeInMailbox(path);
        var slash = normalizedPath.LastIndexOf('/');
        return slash >= 0
            && slash < normalizedPath.Length - 1
            && normalizedPath[(slash + 1)..].Equals(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeInMailbox(string value) =>
        value.Trim().Replace('\\', '/').Replace('.', '/').Trim('/');

    private static bool MatchesInNeedle(string? value, string needle)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Equals(needle, StringComparison.OrdinalIgnoreCase)
            || NormalizeInMailbox(value).Equals(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryPrefix(string token, string prefix, out string value)
    {
        if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && token.Length > prefix.Length)
        {
            value = token[prefix.Length..];
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool IsAnywhereMailbox(string value) =>
        value.Equals("anywhere", StringComparison.OrdinalIgnoreCase)
        || value.Equals("all", StringComparison.OrdinalIgnoreCase)
        || value.Equals("any", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseMailboxRole(string value, out MailboxRole role)
    {
        if (value.Equals("inbox", StringComparison.OrdinalIgnoreCase))
        {
            role = MailboxRole.Inbox;
            return true;
        }

        if (value.Equals("sent", StringComparison.OrdinalIgnoreCase))
        {
            role = MailboxRole.Sent;
            return true;
        }

        if (value.Equals("drafts", StringComparison.OrdinalIgnoreCase))
        {
            role = MailboxRole.Drafts;
            return true;
        }

        if (value.Equals("trash", StringComparison.OrdinalIgnoreCase)
            || value.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || value.Equals("deleted", StringComparison.OrdinalIgnoreCase))
        {
            role = MailboxRole.Trash;
            return true;
        }

        if (value.Equals("junk", StringComparison.OrdinalIgnoreCase)
            || value.Equals("spam", StringComparison.OrdinalIgnoreCase))
        {
            role = MailboxRole.Junk;
            return true;
        }

        if (value.Equals("draft", StringComparison.OrdinalIgnoreCase))
        {
            role = MailboxRole.Drafts;
            return true;
        }

        if (value.Equals("archive", StringComparison.OrdinalIgnoreCase)
            || value.Equals("archives", StringComparison.OrdinalIgnoreCase))
        {
            role = MailboxRole.Archive;
            return true;
        }

        role = default;
        return false;
    }

    public static bool TryParseByteSize(string value, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var raw = value.Trim();
        var multiplier = 1L;
        if (raw.Length >= 2)
        {
            var suffix2 = raw[^2..].ToLowerInvariant();
            if (suffix2 is "kb" or "mb" or "gb")
            {
                multiplier = suffix2[0] switch
                {
                    'k' => 1024L,
                    'm' => 1024L * 1024,
                    'g' => 1024L * 1024 * 1024,
                    _ => 1L,
                };
                raw = raw[..^2];
            }
        }

        if (multiplier == 1 && raw.Length >= 1)
        {
            var unit = char.ToLowerInvariant(raw[^1]);
            if (unit is 'k' or 'm' or 'g' or 'b')
            {
                multiplier = unit switch
                {
                    'k' => 1024L,
                    'm' => 1024L * 1024,
                    'g' => 1024L * 1024 * 1024,
                    _ => 1L,
                };
                raw = raw[..^1];
            }
        }

        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            || amount < 0)
        {
            return false;
        }

        try
        {
            bytes = checked(amount * multiplier);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public static bool TryParseRelativeAge(string value, out TimeSpan age)
    {
        age = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length < 2)
        {
            return false;
        }

        var unit = char.ToLowerInvariant(value[^1]);
        if (unit is not ('d' or 'w' or 'm' or 'y'))
        {
            return false;
        }

        if (!int.TryParse(value[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            || amount < 0)
        {
            return false;
        }

        var days = amount * (unit switch
        {
            'w' => 7L,
            'm' => 30L,
            'y' => 365L,
            _ => 1L,
        });
        if (days > TimeSpan.MaxValue.Days) return false;
        age = TimeSpan.FromDays((int)days);
        return true;
    }

    private static DateTimeOffset LocalDayStart(int offsetDays)
    {
        var now = DateTimeOffset.Now;
        var start = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
        return start.AddDays(offsetDays);
    }

    private static DateTimeOffset LocalWeekStart(int offsetDays)
    {
        var start = LocalDayStart(0);
        var mondayOffset = ((int)start.DayOfWeek + 6) % 7;
        return start.AddDays(-mondayOffset + offsetDays);
    }

    private static DateTimeOffset LocalMonthStart(int offsetMonths)
    {
        var now = DateTimeOffset.Now;
        var start = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset);
        return start.AddMonths(offsetMonths);
    }

    private static DateTimeOffset LocalYearStart(int offsetYears)
    {
        var now = DateTimeOffset.Now;
        var start = new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, now.Offset);
        return start.AddYears(offsetYears);
    }

    private static DateTimeOffset DateRangeEnd(string token, DateTimeOffset start)
    {
        if (token.Equals("thisweek", StringComparison.OrdinalIgnoreCase)
            || token.Equals("lastweek", StringComparison.OrdinalIgnoreCase))
        {
            return start.AddDays(7);
        }

        if (token.Equals("thismonth", StringComparison.OrdinalIgnoreCase)
            || token.Equals("lastmonth", StringComparison.OrdinalIgnoreCase))
        {
            return start.AddMonths(1);
        }

        if (token.Equals("thisyear", StringComparison.OrdinalIgnoreCase)
            || token.Equals("lastyear", StringComparison.OrdinalIgnoreCase))
        {
            return start.AddYears(1);
        }

        return start.AddDays(1);
    }

    private static bool TryParseDateRange(string value, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = default;
        end = default;
        if (TryParseDate(value, out start) && start <= DateTimeOffset.MaxValue.AddDays(-1))
        {
            var trimmed = value.Trim();
            end = DateRangeEnd(trimmed, start);
            return true;
        }

        return false;
    }

    private static bool TryParseDate(string value, out DateTimeOffset parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Equals("today", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalDayStart(0);
            return true;
        }

        if (trimmed.Equals("yesterday", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalDayStart(-1);
            return true;
        }

        if (trimmed.Equals("tomorrow", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalDayStart(1);
            return true;
        }

        if (trimmed.Equals("thisweek", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalWeekStart(0);
            return true;
        }

        if (trimmed.Equals("lastweek", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalWeekStart(-7);
            return true;
        }

        if (trimmed.Equals("thismonth", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalMonthStart(0);
            return true;
        }

        if (trimmed.Equals("lastmonth", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalMonthStart(-1);
            return true;
        }

        if (trimmed.Equals("thisyear", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalYearStart(0);
            return true;
        }

        if (trimmed.Equals("lastyear", StringComparison.OrdinalIgnoreCase))
        {
            parsed = LocalYearStart(-1);
            return true;
        }

        return DateTimeOffset.TryParse(
            trimmed,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out parsed);
    }

    public static bool ContainsSelf(string? haystack, IEnumerable<string>? selfAddresses)
    {
        if (string.IsNullOrEmpty(haystack) || selfAddresses is null)
        {
            return false;
        }

        foreach (var person in MailAddresses.Parse(haystack))
        {
            if (MailAddresses.TryGetMailbox(person, out var address, out _)
                && selfAddresses.Contains(address, StringComparer.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsMeToken(string value) =>
        value.Equals("me", StringComparison.OrdinalIgnoreCase);

    public static bool MatchesMessageId(string? stored, string? query)
    {
        var needle = NormalizeMessageId(query);
        return needle.Length > 0
            && NormalizeMessageId(stored).Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeMessageId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '<' && trimmed[^1] == '>')
        {
            trimmed = trimmed[1..^1];
        }

        return trimmed.Trim();
    }

    internal static bool ContainsIgnoreCase(string? value, string query)
    {
        if (string.IsNullOrEmpty(value)) return false;
        // Compare canonical forms without changing stored headers, names or bodies.
        try
        {
            if (!value.IsNormalized()) value = value.Normalize();
            if (!query.IsNormalized()) query = query.Normalize();
        }
        catch (ArgumentException)
        {
            // An input edit can briefly contain an incomplete UTF-16 sequence.
        }
        return value.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAnyIgnoreCase(IEnumerable<string>? values, string query)
    {
        if (values is null || string.IsNullOrEmpty(query))
        {
            return false;
        }

        foreach (var value in values)
        {
            if (ContainsIgnoreCase(value, query))
            {
                return true;
            }
        }

        return false;
    }
}
