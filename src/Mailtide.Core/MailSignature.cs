namespace Mailtide.Core;

public static class MailSignature
{
    public const string Marker = "-- ";

    public static string Apply(string? body, string? signature, bool beforeQuoted = false)
    {
        var text = body ?? string.Empty;
        if (string.IsNullOrWhiteSpace(signature) || FindBlock(text, signature) is not null) return text;
        var block = "\n\n" + Block(signature, "\n");
        if (!beforeQuoted || text.Length == 0) return text + block;
        return block + "\n" + text;
    }

    public static string Without(string? body, string? signature)
    {
        var text = body ?? string.Empty;
        if (FindBlock(text, signature) is not { } found) return text;
        var start = found.Start;
        var end = found.End;
        var gap = found.LineEnding + found.LineEnding;
        if (text.AsSpan(0, start).EndsWith(gap, StringComparison.Ordinal)) start -= gap.Length;
        if (text.AsSpan(end).StartsWith(found.LineEnding, StringComparison.Ordinal)) end += found.LineEnding.Length;
        return text.Remove(start, end - start);
    }

    public static string Replace(string? body, string? oldSignature, string? newSignature)
    {
        var text = body ?? string.Empty;
        if (string.IsNullOrWhiteSpace(newSignature)) return Without(text, oldSignature);
        if (FindBlock(text, oldSignature) is { } found)
            return string.Concat(text.AsSpan(0, found.Start), Block(newSignature, found.LineEnding), text.AsSpan(found.End));

        // Keep authored whitespace, reply introductions and forwarded mail
        // byte-for-byte. The previous signature may be empty or user-edited.
        if (FindBlock(text, newSignature) is not null) return text;
        int quote = QuoteStart(text);
        if (quote == text.Length) return Apply(text, newSignature);
        if (quote > 0 && text[quote - 1] == '\n') quote--;
        if (quote > 0 && text[quote - 1] == '\r') quote--;
        return text.Insert(quote, "\n\n" + Block(newSignature, "\n") + "\n");
    }

    private static string Block(string signature, string newline) =>
        Marker + newline + signature.ReplaceLineEndings(newline).TrimEnd();

    private static (int Start, int End, string LineEnding)? FindBlock(string text, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return null;
        // Only a complete signature in the editor footer may be replaced.
        // Searching the whole body can erase examples or the original sender's signature.
        var authored = text.AsSpan(0, QuoteStart(text)).TrimEnd();
        foreach (var newline in new[] { "\n", "\r\n" })
        {
            var block = Block(signature, newline);
            if (!authored.EndsWith(block, StringComparison.Ordinal)) continue;
            int start = authored.Length - block.Length;
            if (start == 0 || authored[start - 1] == '\n') return (start, authored.Length, newline);
        }
        return null;
    }

    private static int QuoteStart(string text)
    {
        for (int i = 0; i < text.Length;)
        {
            int next = text.IndexOf('\n', i);
            var line = text.AsSpan(i, (next == -1 ? text.Length : next) - i).TrimEnd();
            if (line.SequenceEqual("---------- Forwarded Message ----------")
                || line.StartsWith("On ", StringComparison.Ordinal) && line.EndsWith(" wrote:", StringComparison.Ordinal)
                || line.StartsWith("> ", StringComparison.Ordinal))
                return i;
            if (next < 0) break;
            i = next + 1;
        }
        return text.Length;
    }
}
