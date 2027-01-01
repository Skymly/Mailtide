namespace Mailtide.Core;

public sealed record DraftAttachmentInfo(
    Guid Id,
    Guid DraftId,
    Guid AccountId,
    string FileName,
    string ContentType)
{
    // Captured by Core. A filename alone never identifies reviewed content.
    internal string? ContentId { get; init; }
    internal string? ContentSha256 { get; init; }
}

/// <summary>A single revision and its attachment manifest. Contains no storage paths.</summary>
public sealed record DraftSnapshot(DraftInfo Draft, IReadOnlyList<DraftAttachmentInfo> Attachments, bool FilesIntact);
