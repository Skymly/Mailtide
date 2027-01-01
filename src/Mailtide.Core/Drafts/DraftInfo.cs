namespace Mailtide.Core;

/// <summary>Thread identity retained when the user explicitly changes From on a file-free reply.</summary>
public sealed class DraftReplyHeaders(DraftInfo reviewed)
{
    internal string? InReplyTo { get; } = reviewed.InReplyTo;
    internal IReadOnlyList<string> References { get; } = reviewed.References.ToArray();
}

public sealed record DraftContent(
    IReadOnlyList<string> ToAddresses,
    string Subject,
    string BodyText)
{
    public DraftReplyHeaders? ReplyHeaders { get; init; }

    public IReadOnlyList<string> CcAddresses { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> BccAddresses { get; init; } = Array.Empty<string>();

    public string? BodyHtml { get; init; }
}

public sealed record DraftInfo(
    Guid Id,
    Guid AccountId,
    IReadOnlyList<string> ToAddresses,
    string Subject,
    string BodyText,
    DateTimeOffset UpdatedAt)
{
    public IReadOnlyList<string> CcAddresses { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> BccAddresses { get; init; } = Array.Empty<string>();

    public string? InReplyTo { get; init; }

    public IReadOnlyList<string> References { get; init; } = Array.Empty<string>();

    public bool SameRevision(DraftInfo other) =>
        AccountId == other.AccountId && Id == other.Id && UpdatedAt == other.UpdatedAt
        && Subject == other.Subject && BodyText == other.BodyText && BodyHtml == other.BodyHtml
        && InReplyTo == other.InReplyTo && References.SequenceEqual(other.References)
        && ToAddresses.SequenceEqual(other.ToAddresses) && CcAddresses.SequenceEqual(other.CcAddresses)
        && BccAddresses.SequenceEqual(other.BccAddresses);

    public string? BodyHtml { get; init; }
}
