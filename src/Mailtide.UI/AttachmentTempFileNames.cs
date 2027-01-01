using Mailtide.Core;

namespace Mailtide.UI;

/// <summary>
/// Shared filename sanitization for Host open-attachment temp files.
/// </summary>
public static class AttachmentTempFileNames
{
    public static string BuildUniqueFileName(string fileName, string contentType)
    {
        var leaf = DownloadName.Attachment(fileName);
        if (string.IsNullOrEmpty(Path.GetExtension(leaf)))
            leaf += ExtensionFor(contentType);

        return $"{Guid.NewGuid():N}-{leaf}";
    }

    public static bool IsUnsafeToOpen(string fileName)
    {
        var leaf = DownloadName.Attachment(fileName);
        var extension = Path.GetExtension(leaf);
        return extension.Length > 0 && BlockedExtensions.Contains(extension);
    }

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".apk", ".app", ".application", ".bat", ".cmd", ".com", ".command",
        ".cpl", ".exe", ".gadget", ".hta", ".inf", ".jar", ".js", ".jse",
        ".lnk", ".msc", ".msi", ".msp", ".pif", ".ps1", ".psd1", ".psm1",
        ".reg", ".scf", ".scr", ".sh", ".vb", ".vbe", ".vbs", ".ws",
        ".wsc", ".wsf", ".wsh", ".url", ".desktop", ".webloc", ".library-ms",
        ".search-ms", ".website", ".appref-ms", ".vhd", ".vhdx", ".xll", ".chm",
    };

    private static string ExtensionFor(string contentType)
    {
        return contentType.Trim().ToLowerInvariant() switch
        {
            "application/pdf" => ".pdf",
            "text/plain" => ".txt",
            "text/html" => ".html",
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "application/zip" => ".zip",
            _ => string.Empty,
        };
    }
}
