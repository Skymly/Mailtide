using System.Buffers;
using System.Text;

namespace Mailtide.Core;

public static class MessagePreview
{
    public const int MaxLength = 80;

    // The same newline sequences recognized by string.ReplaceLineEndings.
    private static readonly SearchValues<char> LineEndings = SearchValues.Create("\r\n\f\u0085\u2028\u2029");

    internal static string FromBody(string? bodyText, string? bodyHtml) =>
        FromBodyText(string.IsNullOrWhiteSpace(bodyText) ? HtmlText.Strip(bodyHtml) : bodyText);

    public static string FromBodyText(string? bodyText, string? needle = null)
    {
        if (string.IsNullOrWhiteSpace(bodyText))
        {
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(needle))
        {
            // Removing quoted history only drops a suffix. The first line is
            // identical even when the entire Message is quoted.
            var line = bodyText.AsSpan();
            var end = line.IndexOfAny(LineEndings);
            return FirstLineSnippet(end < 0 ? line : line[..end]);
        }

        var visible = MessageQuote.Split(bodyText).Visible;
        return Snippet(string.IsNullOrWhiteSpace(visible) ? bodyText : visible, MaxLength, needle);
    }

    private static string FirstLineSnippet(ReadOnlySpan<char> line)
    {
        var result = new StringBuilder(Math.Min(line.Length, MaxLength));
        var space = false;
        foreach (var character in line)
        {
            if (char.IsWhiteSpace(character))
            {
                space = result.Length > 0;
                continue;
            }

            if (space && result.Length < MaxLength)
            {
                result.Append(' ');
            }
            if (result.Length == MaxLength)
            {
                return result.ToString().TrimEnd() + "…";
            }
            result.Append(character);
            space = false;
        }
        return result.ToString();
    }

    public static string Snippet(string? text, int maxLength = MaxLength, string? needle = null)
    {
        if (maxLength <= 0 || string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0)
        {
            return string.Empty;
        }

        var start = 0;
        if (!string.IsNullOrWhiteSpace(needle))
        {
            var n = needle.Trim();
            var found = collapsed.IndexOf(n, StringComparison.OrdinalIgnoreCase);
            if (found >= 0)
            {
                var pad = Math.Max(8, (maxLength - n.Length) / 2);
                start = Math.Max(0, found - pad);
                if (start + maxLength > collapsed.Length)
                {
                    start = Math.Max(0, collapsed.Length - maxLength);
                }
            }
        }

        if (collapsed.Length <= maxLength && start == 0)
        {
            return collapsed;
        }

        var take = Math.Min(maxLength, collapsed.Length - start);
        var slice = collapsed.Substring(start, take).Trim();
        if (start > 0)
        {
            slice = "…" + slice;
        }

        if (start + take < collapsed.Length)
        {
            slice += "…";
        }

        return slice;
    }
}
