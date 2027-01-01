namespace Mailtide.Core;

public enum OutboxItemState
{
    Queued = 0,
    Sending = 1,
    Failed = 2,
    Unconfirmed = 3,
    Accepted = 4,
}

public enum OutboxResolution
{
    ConfirmReceived,
    RequeueAfterChecking,
}

public enum OutboxAttemptKind
{
    Queued = 0,
    Attempted = 1,
    Failed = 2,
    Requeued = 3,
    Unconfirmed = 4,
    Accepted = 5,
    ConfirmedByUser = 6,
    RequeuedByUser = 7,
}

public sealed record OutboxAttemptInfo(DateTimeOffset At, OutboxAttemptKind Kind, string? Error);

public sealed record OutboxItemInfo(
    Guid Id,
    Guid AccountId,
    OutboxItemState State,
    string Subject,
    string? ErrorMessage,
    DateTimeOffset UpdatedAt)
{
    public IReadOnlyList<string> ToAddresses { get; init; } = [];

    public IReadOnlyList<string> CcAddresses { get; init; } = [];

    public IReadOnlyList<string> BccAddresses { get; init; } = [];

    public int AttachmentCount { get; init; }

    public bool HistoryDamaged { get; init; }

    public bool NeedsAttention => HistoryDamaged || State is OutboxItemState.Failed or OutboxItemState.Unconfirmed;

    public string BodyText { get; init; } = string.Empty;

    public IReadOnlyList<OutboxAttemptInfo> Attempts { get; init; } = [];
}
