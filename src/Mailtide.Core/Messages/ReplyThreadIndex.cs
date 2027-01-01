using Mailtide.Core.Store;

namespace Mailtide.Core;

/// <summary>
/// Groups stored Messages into reply threads from Internet-Message-Id and References.
/// </summary>
internal static class ReplyThreadIndex
{
    public static IReadOnlyList<MessageThreadInfo> Group(IReadOnlyList<MessageHeader> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        if (records.Count == 0)
        {
            return [];
        }

        var parent = new int[records.Count];
        var tokenOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int Find(int index)
        {
            while (parent[index] != index)
            {
                parent[index] = parent[parent[index]];
                index = parent[index];
            }
            return index;
        }

        void Link(int index, string? value)
        {
            var token = Normalize(value);
            if (token is null)
            {
                return;
            }

            if (!tokenOwner.TryAdd(token, index))
            {
                parent[Find(tokenOwner[token])] = Find(index);
            }
        }

        for (var i = 0; i < records.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parent[i] = i;
            var record = records[i];
            Link(i, record.InternetMessageId);
            foreach (var reference in PackedStringList.Decode(record.ReferencesJson))
            {
                Link(i, reference);
            }
        }

        return Enumerable.Range(0, records.Count)
            .GroupBy(Find, index => records[index])
            .Select(group =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (group.Count() == 1)
                {
                    var single = group.First().ToInfo();
                    return new MessageThreadInfo(single, [single]);
                }
                var ordered = group
                    .Select(record => record.ToInfo())
                    .OrderByDescending(message => message.ReceivedAt)
                    .ThenBy(message => message.Subject, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(message => message.Id)
                    .ToList();
                return new MessageThreadInfo(ordered[0], ordered);
            })
            .OrderByDescending(thread => thread.Latest.ReceivedAt)
            .ThenBy(thread => thread.Latest.Subject, StringComparer.OrdinalIgnoreCase)
            .ThenBy(thread => thread.Latest.Id)
            .ToList();
    }

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '<' && trimmed[^1] == '>')
        {
            trimmed = trimmed[1..^1];
        }

        return trimmed.Length == 0 ? null : trimmed;
    }
}
