namespace Mailtide.Core.Imap;

/// <summary>
/// Host/test-provided factory for protocol clients.
/// Core ships <see cref="MailKitImapClientFactory"/>; hosts wire it (or a fake in tests).
/// </summary>
public interface IImapClientFactory
{
    IImapClient Create();
}

/// <summary>
/// Protocol port for discovering Mailboxes and fetching Message snapshots.
/// </summary>
public interface IImapClient : IAsyncDisposable
{
    Task ConnectAndAuthenticateAsync(
        string host,
        int port,
        string username,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>Use the bearer token only with an explicitly supported OAuth mechanism.</summary>
    Task ConnectWithOAuthAsync(string host, int port, string username, string accessToken,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This client does not support OAuth.");

    Task<IReadOnlyList<RemoteMailbox>> ListMailboxesAsync(
        CancellationToken cancellationToken = default);

    // Role checks complement the epoch checks on the selected source and
    // destination. MailKit refreshes both sets of LIST attributes in one pass.
    async Task RequireRolesAsync(IReadOnlyList<(string Path, MailboxRole? Role)> expected, CancellationToken ct)
    {
        var current = await ListMailboxesAsync(ct).ConfigureAwait(false);
        foreach (var (path, role) in expected)
            if (current.SingleOrDefault(box => box.Path == path) is not { } found || found.Role != role)
                throw new ImapProtocolException("Mailbox role changed. Sync before retrying.");
    }

    // A path can be reused after a folder is deleted. A null expectation is
    // reserved for learning the identity immediately after CREATE.
    async Task<RemoteMailbox> RequireMailboxIdentityAsync(
        string path, uint? expected, CancellationToken cancellationToken)
    {
        var boxes = await ListMailboxesAsync(cancellationToken).ConfigureAwait(false);
        var current = boxes.SingleOrDefault(b => b.Path == path);
        if (current is null || current.UidValidity == 0
            || (expected.HasValue && current.UidValidity != expected))
            throw new ImapProtocolException("Mailbox identity changed. Sync before retrying.");
        return current;
    }

    Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
        string mailboxPath,
        IReadOnlyList<string> remoteIds,
        CancellationToken cancellationToken = default);

    // Production validates SELECT on the same session immediately before STORE.
    async Task StoreFlagAsync(string path, uint epoch, string remoteId, bool star, bool value,
        CancellationToken cancellationToken)
    {
        var boxes = await ListMailboxesAsync(cancellationToken).ConfigureAwait(false);
        if (epoch == 0 || boxes.SingleOrDefault(b => b.Path == path)?.UidValidity != epoch)
            throw new FlagRejectedException(identityChanged: true);

        await (star ? SetFlaggedAsync(path, remoteId, value, cancellationToken)
            : value ? SetSeenAsync(path, remoteId, cancellationToken)
            : SetUnseenAsync(path, remoteId, cancellationToken)).ConfigureAwait(false);
    }

    // A normal end of the stream certifies a complete manifest. An interrupted
    // or incomplete listing must throw, even after some pages were delivered.
    async IAsyncEnumerable<IReadOnlyList<RemoteMessageSummary>> ReadSummaryBatchesAsync(
        RemoteMailbox mailbox, int limit,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var all = await FetchMessageSummariesAsync(mailbox.Path, cancellationToken).ConfigureAwait(false);
        foreach (var batch in all.Reverse().Chunk(limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return batch;
        }
    }

    // An apparently complete stream that omits cached UIDs needs corroboration
    // before cleanup. Adapters with a UID-only operation can avoid fetching envelopes.
    async Task ConfirmManifestAsync(RemoteMailbox mailbox, IReadOnlySet<string> seen, CancellationToken ct)
    {
        var rows = await FetchMessageSummariesAsync(mailbox.Path, ct).ConfigureAwait(false);
        if (rows.Count != seen.Count || !seen.SetEquals(rows.Select(row => row.RemoteId)))
            throw new ImapProtocolException("Conflicting mailbox manifests.");
    }

    Task<IReadOnlyList<RemoteMessage>> FetchBodiesAsync(RemoteMailbox mailbox,
        IReadOnlyList<RemoteMessageSummary> summaries, CancellationToken cancellationToken) =>
        FetchMessagesAsync(mailbox.Path, summaries.Select(m => m.RemoteId).ToArray(), cancellationToken);

    Task SetSeenAsync(
        string mailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default);

    Task SetUnseenAsync(
        string mailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default);

    Task SetFlaggedAsync(
        string mailboxPath,
        string remoteId,
        bool flagged,
        CancellationToken cancellationToken = default);

    Task WaitForMailboxChangeAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a Message and returns the destination IMAP UID when the server reports it.
    /// </summary>
    Task<string?> MoveAsync(
        string sourceMailboxPath,
        string destinationMailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default);

    // Production checks UIDVALIDITY on the selected folder immediately before MOVE.
    async Task<string?> MoveCheckedAsync(string sourceMailboxPath, uint sourceEpoch,
        string destinationMailboxPath, string remoteId, CancellationToken cancellationToken = default,
        uint? destinationEpoch = null)
    {
        var boxes = await ListMailboxesAsync(cancellationToken).ConfigureAwait(false);
        var target = boxes.SingleOrDefault(b => b.Path == destinationMailboxPath);
        if (sourceEpoch == 0 || boxes.SingleOrDefault(b => b.Path == sourceMailboxPath)?.UidValidity != sourceEpoch
            || target is null || destinationEpoch == 0 || (destinationEpoch.HasValue && target.UidValidity != destinationEpoch))
        {
            throw new InvalidOperationException("Mailbox identity changed. Sync before retrying.");
        }
        return await MoveAsync(sourceMailboxPath, destinationMailboxPath, remoteId, cancellationToken)
            .ConfigureAwait(false);
    }

    Task<string> CopyAsync(
        string sourceMailboxPath,
        string destinationMailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default);

    async Task<string> CopyCheckedAsync(string sourcePath, uint sourceEpoch,
        string destinationPath, uint destinationEpoch, string remoteId, CancellationToken ct)
    {
        await RequireMailboxIdentityAsync(sourcePath, sourceEpoch, ct).ConfigureAwait(false);
        await RequireMailboxIdentityAsync(destinationPath, destinationEpoch, ct).ConfigureAwait(false);
        return await CopyAsync(sourcePath, destinationPath, remoteId, ct).ConfigureAwait(false);
    }

    Task<string> CreateMailboxAsync(
        string name,
        CancellationToken cancellationToken = default);

    Task<string> RenameMailboxAsync(
        string mailboxPath,
        string newName,
        CancellationToken cancellationToken = default);

    Task DeleteMailboxAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default);

    Task ExpungeAllAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default);

    Task ExpungeAsync(
        string mailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default);

    async Task ExpungeAllCheckedAsync(string path, uint epoch, CancellationToken ct)
    {
        await RequireMailboxIdentityAsync(path, epoch, ct).ConfigureAwait(false);
        await ExpungeAllAsync(path, ct).ConfigureAwait(false);
    }

    async Task ExpungeCheckedAsync(string path, uint epoch, string remoteId, CancellationToken ct)
    {
        await RequireMailboxIdentityAsync(path, epoch, ct).ConfigureAwait(false);
        await ExpungeAsync(path, remoteId, ct).ConfigureAwait(false);
    }
}

public sealed record RemoteMessageSummary(
    string RemoteId,
    bool IsRead,
    string Subject,
    string FromAddress,
    DateTimeOffset ReceivedAt,
    bool IsFlagged = false)
{
    public long SizeBytes { get; init; }
}

public sealed record RemoteMailbox(
    string Name,
    string Path,
    MailboxRole? Role)
{
    public uint UidValidity { get; init; } = 1;
}

public sealed record RemoteAttachment(
    string FileName,
    string ContentType,
    byte[] Content)
{
    public string? ContentId { get; init; }

    internal Func<Stream, CancellationToken, Task>? WriteContentAsync { get; init; }

    internal long? DeclaredDecodedBytes { get; init; }

    internal bool ContentOmitted { get; init; }
}

public sealed record RemoteMessage(
    string RemoteId,
    string Subject,
    string FromAddress,
    DateTimeOffset ReceivedAt,
    bool IsRead,
    string BodyText)
{
    public IReadOnlyList<string> ToAddresses { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> CcAddresses { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> BccAddresses { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ReplyToAddresses { get; init; } = Array.Empty<string>();

    public string? BodyHtml { get; init; }

    /// <summary>A complete response can legitimately contain no body.</summary>
    public bool BodyFetched { get; init; }

    public string? InternetMessageId { get; init; }

    public bool IsFlagged { get; init; }

    public IReadOnlyList<string> References { get; init; } = Array.Empty<string>();

    public long SizeBytes { get; init; }

    public IReadOnlyList<RemoteAttachment> Attachments { get; init; } =
        Array.Empty<RemoteAttachment>();
}
