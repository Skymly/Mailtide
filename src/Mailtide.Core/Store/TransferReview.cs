namespace Mailtide.Core.Store;

// A crash or a lost reply can leave the remote effect unknown. These are
// local identities only. There is no command or UID to replay on reconnect.
internal sealed record TransferReview(Guid MessageId, Guid AccountId, Guid SourceMailboxId,
    Guid DestinationMailboxId, bool IsCopy);
