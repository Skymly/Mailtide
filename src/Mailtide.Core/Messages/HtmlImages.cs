using MimeKit.Text;

namespace Mailtide.Core;

/// <summary>HTML image attributes only. No network or attachment access.</summary>
public static class HtmlImages
{
    public static IEnumerable<string> Sources(string? html)
    {
        if (html is null || !html.Contains("<img", StringComparison.OrdinalIgnoreCase)) yield break;
        foreach (var token in OfflineHtml.VisibleTokens(NormalizeSources(html)))
        {
            if (token is HtmlTagToken tag && Source(tag)?.Value is { Length: > 0 } value)
                yield return value.Trim();
        }
    }

    private static HtmlAttribute? Source(HtmlTagToken tag) =>
        !tag.IsEndTag && tag.Name.Equals("img", StringComparison.OrdinalIgnoreCase)
            ? tag.Attributes.FirstOrDefault(a => a.Name.Equals("src", StringComparison.OrdinalIgnoreCase))
            : null;

    internal static string Rewrite(string html, Func<string, string?> replace)
    {
        using var input = new StringReader(NormalizeSources(html));
        using var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        var tokenizer = new HtmlTokenizer(input);
        var changed = false;
        while (tokenizer.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken tag && Source(tag) is { Value: { Length: > 0 } value } src
                && replace(value.Trim()) is { } target)
            {
                var attributes = tag.Attributes.Select(a => a == src ? new HtmlAttribute("src", target) : a);
                new HtmlTagToken(tag.Name, attributes, tag.IsEmptyElement).WriteTo(writer);
                changed = true;
            }
            else token.WriteTo(writer);
        }
        return changed ? writer.ToString() : html;
    }

    internal static bool IsRaster(string? type) =>
        type?.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp";

    // MimeKit 4.17 reads a leading slash in an unquoted attribute as a
    // closing delimiter. Normalize only that src value, inside an img tag.
    private static string NormalizeSources(string html)
    {
        if (!html.Contains("//", StringComparison.Ordinal)) return html;
        System.Text.StringBuilder? output = null;
        var copied = 0;
        var i = 0;
        while ((i = html.IndexOf('<', i)) >= 0)
        {
            if (html.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
            {
                var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (end < 0) break;
                i = end + 3;
                continue;
            }

            ++i;
            if (i >= html.Length || !char.IsAsciiLetter(html[i])) continue;
            var start = i;
            while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('>' or '/')) i++;
            var image = html.AsSpan(start, i - start).Equals("img", StringComparison.OrdinalIgnoreCase);
            while (i < html.Length && html[i] != '>')
            {
                if (char.IsWhiteSpace(html[i]) || html[i] == '/') { ++i; continue; }
                start = i;
                while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('>' or '=' or '/')) i++;
                var src = image && html.AsSpan(start, i - start).Equals("src", StringComparison.OrdinalIgnoreCase);
                while (i < html.Length && char.IsWhiteSpace(html[i])) i++;
                if (i >= html.Length || html[i] != '=') continue;
                ++i;
                while (i < html.Length && char.IsWhiteSpace(html[i])) i++;
                if (i == html.Length) break;
                if (html[i] is '\'' or '"')
                {
                    var end = html.IndexOf(html[i], i + 1);
                    i = end < 0 ? html.Length : end + 1;
                    continue;
                }

                if (src && html.AsSpan(i).StartsWith("//", StringComparison.Ordinal))
                {
                    output ??= new System.Text.StringBuilder(html.Length + 6);
                    output.Append(html, copied, i - copied).Append("https:");
                    copied = i;
                }
                while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] != '>') i++;
            }
        }
        return output?.Append(html, copied, html.Length - copied).ToString() ?? html;
    }
}
