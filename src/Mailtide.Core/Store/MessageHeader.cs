namespace Mailtide.Core.Store;

/// <summary>The store projection shared by Message lists, threads, and search results.</summary>
internal sealed record MessageHeader(
    Guid Id,
    Guid AccountId,
    Guid MailboxId,
    string RemoteId,
    string Subject,
    string FromAddress,
    DateTimeOffset ReceivedAt,
    bool IsRead,
    bool IsFlagged,
    string PreviewText,
    string ToAddresses,
    string CcAddresses,
    string BccAddresses,
    string ReplyToAddresses,
    string? InternetMessageId,
    string ReferencesJson,
    long SizeBytes,
    bool HasAttachments)
{
    public MessageInfo ToInfo(string? snippet = null) =>
        new(Id, AccountId, MailboxId, RemoteId, Subject, FromAddress, ReceivedAt, IsRead, IsFlagged)
        {
            Preview = snippet ?? PreviewText,
            ToAddresses = PackedStringList.Decode(ToAddresses),
            CcAddresses = PackedStringList.Decode(CcAddresses),
            BccAddresses = PackedStringList.Decode(BccAddresses),
            ReplyToAddresses = PackedStringList.Decode(ReplyToAddresses),
            HasAttachments = HasAttachments,
            SizeBytes = SizeBytes,
            InternetMessageId = InternetMessageId,
        };
}
