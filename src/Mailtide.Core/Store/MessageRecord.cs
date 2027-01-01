namespace Mailtide.Core.Store;

internal sealed class MessageRecord
{
    public Guid Id { get; set; }

    public Guid AccountId { get; set; }

    public Guid MailboxId { get; set; }

    public required string RemoteId { get; set; }

    public required string Subject { get; set; }

    public required string FromAddress { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }

    public bool IsRead { get; set; }

    public bool IsFlagged { get; set; }

    public required string BodyText { get; set; }

    public string PreviewText { get; set; } = string.Empty;

    public string? BodyHtml { get; set; }

    // An empty string in older stores could be a placeholder. Only a
    // completed download can confirm that a Message has no body.
    public bool BodyFetched { get; set; }

    public string ToAddresses { get; set; } = "[]";

    public string CcAddresses { get; set; } = "[]";

    public string BccAddresses { get; set; } = "[]";

    public string ReplyToAddresses { get; set; } = "[]";

    public string? InternetMessageId { get; set; }

    public string ReferencesJson { get; set; } = "[]";

    public long SizeBytes { get; set; }
}
