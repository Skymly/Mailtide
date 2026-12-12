namespace Mailtide.Core.Store;

internal sealed class OutboxItemRecord
{
    public Guid Id { get; set; }

    public Guid AccountId { get; set; }

    public required string ToAddresses { get; set; }

    public string CcAddresses { get; set; } = "[]";

    public string BccAddresses { get; set; } = "[]";

    public required string Subject { get; set; }

    public required string BodyText { get; set; }

    public string? BodyHtml { get; set; }

    public string? InReplyTo { get; set; }

    public string ReferencesJson { get; set; } = "[]";

    public OutboxItemState State { get; set; }

    public int? AttachmentCount { get; set; }

    public string? ErrorMessage { get; set; }

    public string AttemptsJson { get; set; } = "[]";

    public DateTimeOffset UpdatedAt { get; set; }
}
