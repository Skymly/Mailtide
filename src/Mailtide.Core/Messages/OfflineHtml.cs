using System.Net;
using System.Text;
using MimeKit.Text;

namespace Mailtide.Core;

/// <summary>Creates an inert display fragment. The original HTML stays in the store.</summary>
public static class OfflineHtml
{
    internal static IEnumerable<HtmlToken> VisibleTokens(string html)
    {
        using var reader = new StringReader(html);
        var input = new HtmlTokenizer(reader) { DecodeCharacterReferences = true };
        while (input.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken { IsEndTag: false } tag
                && tag.Name.ToLowerInvariant() is "script" or "style" or "title" or "template")
            {
                while (input.ReadNextToken(out var inner))
                    if (inner is HtmlTagToken { IsEndTag: true } close
                        && close.Name.Equals(tag.Name, StringComparison.OrdinalIgnoreCase)) break;
                continue;
            }
            yield return token;
        }
    }

    public static string Fragment(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var result = new StringBuilder(html.Length);
        foreach (var token in VisibleTokens(html))
        {
            if (token is HtmlDataToken data)
            {
                result.Append(WebUtility.HtmlEncode(data.Data));
                continue;
            }
            if (token is not HtmlTagToken tag) continue;
            var name = tag.Name.ToLowerInvariant();
            if (!Allowed(name)) continue;
            if (tag.IsEndTag)
            {
                result.Append("</").Append(name).Append('>');
                continue;
            }

            result.Append('<').Append(name);
            foreach (var attribute in tag.Attributes)
            {
                if (attribute.Value is not { Length: > 0 } value) continue;
                var key = attribute.Name.ToLowerInvariant();
                var safe = key switch
                {
                    "alt" or "title" or "dir" or "lang" or "align" or "valign" or "colspan" or "rowspan"
                        or "width" or "height" or "color" or "bgcolor" or "class" => value,
                    "style" => Style(value),
                    "src" when name == "img" && IsLocalImage(value) => value,
                    _ => null
                };
                if (!string.IsNullOrEmpty(safe))
                    result.Append(' ').Append(key).Append("=\"").Append(WebUtility.HtmlEncode(safe)).Append('"');
            }
            result.Append('>');
        }
        return result.ToString();
    }

    private static bool Allowed(string name) => name is
        "p" or "div" or "span" or "br" or "hr" or "a" or "img" or "blockquote" or "q" or "cite"
        or "b" or "i" or "u" or "s" or "strong" or "bdi" or "bdo" or "em" or "sup" or "sub" or "small"
        or "font" or "mark" or "pre" or "code" or "del" or "ins" or "kbd" or "time" or "abbr" or "wbr"
        or "article" or "section" or "header" or "footer" or "main" or "address" or "figure" or "figcaption"
        or "table" or "thead" or "tbody" or "tfoot" or "th" or "tr" or "td" or "colgroup" or "col" or "caption"
        or "ul" or "ol" or "li" or "dl" or "dt" or "dd" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6";

    private static bool IsLocalImage(string source)
    {
        var separator = source.IndexOf(';');
        return separator is > 5 and < 32 && source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            && source.AsSpan(separator).StartsWith(";base64,", StringComparison.OrdinalIgnoreCase)
            && HtmlImages.IsRaster(source[5..separator]);
    }

    private static string Style(string value)
    {
        var builder = new StringBuilder();
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = part.IndexOf(':');
            if (colon < 1) continue;
            var property = part[..colon].Trim().ToLowerInvariant();
            if (property is not ("color" or "background-color" or "font-family" or "font-size" or "font-style"
                or "font-weight" or "text-align" or "text-decoration" or "vertical-align" or "white-space"
                or "border" or "border-collapse" or "line-height" or "padding" or "margin")) continue;
            var arg = part[(colon + 1)..].Trim();
            if (arg.Length is > 0 and <= 160 && arg.All(ch => char.IsAsciiLetterOrDigit(ch)
                    || ch is ' ' or '#' or '%' or '-' or '.' or ','))
                builder.Append(property).Append(':').Append(arg).Append(';');
        }
        return builder.ToString();
    }
}
