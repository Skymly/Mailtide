using System.Net;
using MimeKit.Text;
using System.Text;
using System.Text.RegularExpressions;

namespace Mailtide.Core;

public static partial class HtmlText
{
    public static string Strip(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        foreach (var token in OfflineHtml.VisibleTokens(html))
        {
            if (token is HtmlDataToken data) text.Append(data.Data);
            else if (token is HtmlTagToken tag && tag.Name.ToLowerInvariant() is
                "p" or "div" or "br" or "hr" or "blockquote" or "pre" or "table" or "tr" or "td" or "th"
                or "ul" or "ol" or "li" or "dl" or "dt" or "dd" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
                or "header" or "footer" or "section" or "article" or "address" or "figure" or "figcaption" or "main")
                text.Append(' ');
        }
        return WhitespacePattern().Replace(text.ToString(), " ").Trim();
    }

    public static string Highlight(string? html, string? needle, int currentOccurrence = -1)
    {
        if (string.IsNullOrEmpty(html) || string.IsNullOrWhiteSpace(needle))
        {
            return html ?? string.Empty;
        }

        var n = needle.Trim();
        var sb = new StringBuilder(html.Length + 64);
        var occurrence = 0;
        using var writer = new StringWriter(sb, System.Globalization.CultureInfo.InvariantCulture);
        foreach (var token in OfflineHtml.VisibleTokens(html))
        {
            if (token is HtmlDataToken data)
                AppendHighlighted(sb, data.Data, n, ref occurrence, currentOccurrence);
            else token.WriteTo(writer);
        }

        return sb.ToString();
    }

    private static void AppendHighlighted(
        StringBuilder sb,
        string hay,
        string needle,
        ref int occurrence,
        int currentOccurrence)
    {
        var start = 0;
        while (start < hay.Length)
        {
            var found = hay.IndexOf(needle, start, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                sb.Append(WebUtility.HtmlEncode(hay[start..]));
                return;
            }

            sb.Append(WebUtility.HtmlEncode(hay[start..found]));
            sb.Append(occurrence == currentOccurrence
                ? "<mark class=\"mailtide-current\">"
                : "<mark>");
            occurrence++;
            sb.Append(WebUtility.HtmlEncode(hay.Substring(found, needle.Length)));
            sb.Append("</mark>");
            start = found + Math.Max(needle.Length, 1);
        }
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();
}
