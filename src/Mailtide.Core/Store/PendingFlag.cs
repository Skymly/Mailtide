namespace Mailtide.Core.Store;

// Id is an immutable attempt generation. An acknowledgement must match the
// generation it actually submitted, even if the value toggled twice meanwhile.
internal sealed class PendingFlag
{
    public Guid Id { get; set; }
    public Guid MessageId { get; set; }
    public Guid AccountId { get; set; }
    public Guid MailboxId { get; set; }
    public uint UidValidity { get; set; }
    public required string RemoteId { get; set; }
    public bool Star { get; set; }
    public bool Value { get; set; }
    public bool Rejected { get; set; }
    public long RetryAfter { get; set; }
}
