namespace Mailtide.Core;

public static class HtmlCidInliner
{
    // Limit repeated references as well as distinct files. This only affects
    // the in-memory preview, never the stored Message or its attachments.
    internal const int MaxPreviewBytes = 48 * 1024 * 1024;

    internal static string Normalize(string id) => id.Trim().Trim('<', '>');

    private static string? Reference(string value)
    {
        if (!value.StartsWith("cid:", StringComparison.OrdinalIgnoreCase) || value.Length <= 4) return null;
        var id = Normalize(Uri.UnescapeDataString(value[4..]));
        return id.Length > 0 ? id : null;
    }

    internal static HashSet<string> References(string html) =>
        HtmlImages.Sources(html).Select(Reference).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static string Inline(string html, IEnumerable<(string ContentId, string ContentType, byte[] Content)> parts)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(parts);

        var available = parts.Where(p => !string.IsNullOrWhiteSpace(p.ContentId))
            .GroupBy(p => Normalize(p.ContentId), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        if (available.Count == 0) return html;

        var remaining = MaxPreviewBytes;
        return HtmlImages.Rewrite(html, src =>
        {
            if (Reference(src) is not { } id || !available.TryGetValue(id, out var part)
                || !HtmlImages.IsRaster(part.ContentType) || part.Content.Length == 0
                || part.Content.Length > remaining)
                return null;
            remaining -= part.Content.Length;
            return $"data:{part.ContentType};base64,{Convert.ToBase64String(part.Content)}";
        });
    }
}
