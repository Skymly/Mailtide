using System.Text;

namespace Mailtide.Core;

/// <summary>Portable suggestions only. Keep sender-provided names in MIME and in the store.</summary>
public static class DownloadName
{
    // Leave room for a GUID, collision suffixes and the extension on common file systems.
    private const int MaxBytes = 192;

    public static string Attachment(string? name)
    {
        var source = name ?? "";
        var leaf = source[(source.LastIndexOfAny(['/', '\\']) + 1)..];
        var clean = Clean(leaf, "attachment");
        var ext = Path.GetExtension(clean);
        if (Encoding.UTF8.GetByteCount(ext) > 48) ext = "";
        var stem = Limit(clean[..^ext.Length], MaxBytes - Encoding.UTF8.GetByteCount(ext), MaxBytes);
        return (stem.Length > 0 ? stem : "attachment") + ext;
    }

    internal static string Message(string? subject)
    {
        var name = Clean((subject ?? "").ReplaceLineEndings(" "), "message");
        while (name.Contains("  ", StringComparison.Ordinal))
            name = name.Replace("  ", " ", StringComparison.Ordinal);
        return Limit(name, MaxBytes - 4, 80) + ".eml";
    }

    private static string Clean(string text, string fallback)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            builder.Append(char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'
                or '\u061C' or '\u200E' or '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'
                ? '_' : c);
        }

        var name = builder.ToString().Trim().TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var firstDot = name.IndexOf('.');
        var stem = (firstDot < 0 ? name : name[..firstDot]).TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3]))
            return "_" + name;
        return name;
    }

    private static string Limit(string text, int bytes, int chars)
    {
        var result = new StringBuilder(Math.Min(text.Length, chars));
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > bytes || rune.Utf16SequenceLength > chars) break;
            result.Append(rune);
            bytes -= rune.Utf8SequenceLength;
            chars -= rune.Utf16SequenceLength;
        }
        return result.ToString().TrimEnd(' ', '.');
    }
}
