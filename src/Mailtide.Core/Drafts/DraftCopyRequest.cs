namespace Mailtide.Core;

/// <summary>
/// One explicit request to preserve a local editor revision as another Draft.
/// The source fixes the Account, reply headers and complete reviewed file list.
/// No filesystem path, destination Account or caller-chosen ID is accepted.
/// </summary>
public sealed class DraftCopyRequest
{
    // Claims are scoped to a single user action. Never lock the whole
    // account or a database connection across a file picker or a file read.
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal DraftSnapshot? Attempt { get; set; }
    internal Guid Id { get; } = Guid.NewGuid();
    internal Guid AccountId { get; }
    internal Guid SourceId { get; }
    internal string? InReplyTo { get; }
    internal IReadOnlyList<string> References { get; }
    internal DraftContent Content { get; }
    internal IReadOnlyList<DraftAttachmentInfo> Files { get; }

    public DraftCopyRequest(DraftInfo source, IReadOnlyList<DraftAttachmentInfo> reviewed, DraftContent content)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(content);
        AccountId = source.AccountId;
        SourceId = source.Id;
        InReplyTo = source.InReplyTo;
        References = source.References.ToArray();
        Content = content with
        {
            ToAddresses = content.ToAddresses.ToArray(),
            CcAddresses = content.CcAddresses.ToArray(),
            BccAddresses = content.BccAddresses.ToArray(),
        };
        Files = reviewed.ToArray();
        if (Files.Any(f => f.AccountId != AccountId || f.DraftId != SourceId)
            || Files.Select(f => f.Id).Distinct().Count() != Files.Count)
            throw new ArgumentException("Every attachment must belong to the reviewed draft.", nameof(reviewed));
    }
}

public sealed class DraftCopyFileException(DraftAttachmentInfo file, Exception? inner = null)
    : InvalidOperationException("Could not verify the original attachment. No draft was created.", inner)
{
    public DraftAttachmentInfo File { get; } = file;
    public bool CanReselect => File.ContentSha256 is not null;
}

/// <summary>Retain the same request. A retry will only inspect the attempted copy.</summary>
public sealed class DraftCopyCheckException(Exception cause)
    : InvalidOperationException("Could not confirm the saved copy. Check Drafts before trying again.", cause);
