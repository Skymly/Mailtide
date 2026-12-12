using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private readonly record struct MessageRelocatePrep(
        bool Unchanged,
        string SourcePath,
        string DestinationPath,
        string RemoteId,
        Guid DestinationMailboxId,
        AccountImapEndpoint Endpoint,
        string? Secret,
        uint SourceEpoch = 0,
        uint? DestinationEpoch = null);

    private async Task RelocateMessageAsync(
        Guid accountId,
        Guid messageId,
        Func<CancellationToken, Task<MessageRelocatePrep>> prepare,
        CancellationToken cancellationToken)
    {
        var workGate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        FileStream? moving = null;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = AcquireImapLease(accountId);
            MessageRelocatePrep prep;
            bool pending;
            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                moving = AcquireMessageLease(messageId);
                prep = await prepare(cancellationToken).ConfigureAwait(false);
                pending = await _db.PendingFlags.AnyAsync(p => p.MessageId == messageId, cancellationToken).ConfigureAwait(false);
                _relocations[messageId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            finally
            {
                _dbGate.Release();
            }

            if (prep.Unchanged)
            {
                return;
            }

            string? destinationRemoteId = null;
            if (!IsLocalMovedRemoteId(prep.RemoteId))
            {
                await UsingAuthenticatedImapAsync(
                        prep.Endpoint,
                        prep.Secret,
                        async client =>
                        {
                            if (pending)
                            {
                                await DrainFlagsAsync(client, accountId, messageId, manual: true, cancellationToken)
                                    .ConfigureAwait(false);
                                var remaining = await GetPendingFlagIdsAsync(accountId, cancellationToken).ConfigureAwait(false);
                                if (remaining.Contains(messageId))
                                    throw new InvalidOperationException("Sync pending flags before moving.");
                            }
                            destinationRemoteId = await client
                                .MoveCheckedAsync(
                                    prep.SourcePath,
                                    prep.SourceEpoch,
                                    prep.DestinationPath,
                                    prep.RemoteId,
                                    cancellationToken,
                                    prep.DestinationEpoch)
                                .ConfigureAwait(false);
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            // Once the server acknowledged MOVE, finish the local change even on cancellation.
            await _dbGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages
                    .SingleOrDefaultAsync(
                        m => m.AccountId == accountId && m.Id == messageId,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (message is not null)
                {
                    message.MailboxId = prep.DestinationMailboxId;
                    message.RemoteId = await AssignDestinationRemoteIdAsync(
                            accountId,
                            message.Id,
                            prep.DestinationMailboxId,
                            destinationRemoteId,
                            CancellationToken.None)
                        .ConfigureAwait(false);

                    await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!IsLocalMovedRemoteId(prep.RemoteId))
            {
                throw new MoveUnconfirmedException(ex);
            }
            finally
            {
                _db.ChangeTracker.Clear();
                _dbGate.Release();
            }
        }
        finally
        {
            moving?.Dispose();
            if (_relocations.TryRemove(messageId, out var move)) move.TrySetResult();
            workGate.Release();
        }
    }

    public Task MoveMessageAsync(
        Guid accountId,
        Guid messageId,
        Guid destinationMailboxId,
        CancellationToken cancellationToken = default) =>
        MoveMessageCoreAsync(accountId, null, messageId, destinationMailboxId, cancellationToken);

    public Task ArchiveMessageFromMailboxAsync(Guid accountId, Guid mailboxId, Guid messageId,
        Guid destinationMailboxId, CancellationToken cancellationToken = default) =>
        MoveMessageCoreAsync(accountId, mailboxId, messageId, destinationMailboxId, cancellationToken);

    private async Task MoveMessageCoreAsync(Guid accountId, Guid? expectedMailboxId, Guid messageId,
        Guid destinationMailboxId, CancellationToken cancellationToken)
    {
        await RelocateMessageAsync(
                accountId,
                messageId,
                async ct =>
                {
                    var message = await RequireStoredMessageAsync(accountId, messageId, ct)
                        .ConfigureAwait(false);
                    var source = await RequireMailboxAsync(accountId, message.MailboxId, ct)
                        .ConfigureAwait(false);
                    var destination = await RequireMailboxAsync(accountId, destinationMailboxId, ct)
                        .ConfigureAwait(false);
                    if (expectedMailboxId is { } expected && (source.Id != expected
                        || IsLocalMovedRemoteId(message.RemoteId) || destination.Role != MailboxRole.Archive
                        || await _db.PendingFlags.AnyAsync(p => p.MessageId == messageId, ct).ConfigureAwait(false)))
                    {
                        throw new InvalidOperationException("Message moved or flags still pending. Sync first.");
                    }
                    if (source.Id == destination.Id)
                    {
                        return new MessageRelocatePrep(true, "", "", "", default, default, null);
                    }

                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    var (endpoint, secret) = await BindImapEndpointAsync(account, ct).ConfigureAwait(false);
                    return new MessageRelocatePrep(
                        false,
                        source.Path,
                        destination.Path,
                        message.RemoteId,
                        destination.Id,
                        endpoint,
                        secret,
                        source.UidValidity,
                        expectedMailboxId.HasValue || destination.UidValidity != 0 ? destination.UidValidity : null);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Guid> CopyMessageAsync(
        Guid accountId,
        Guid messageId,
        Guid destinationMailboxId,
        CancellationToken cancellationToken = default)
    {
        var workGate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = AcquireImapLease(accountId);
            MailboxRecord source, destination;
            string remoteId;
            List<AttachmentRecord> originals;
            AccountImapEndpoint endpoint;
            string? secret;

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages.AsNoTracking()
                    .Where(m => m.AccountId == accountId && m.Id == messageId)
                    .Select(m => new { m.MailboxId, m.RemoteId }).SingleAsync(cancellationToken).ConfigureAwait(false);
                source = await RequireMailboxAsync(accountId, message.MailboxId, cancellationToken).ConfigureAwait(false);
                destination = await RequireMailboxAsync(accountId, destinationMailboxId, cancellationToken).ConfigureAwait(false);
                if (source.Id == destination.Id) return messageId;
                if (IsLocalMovedRemoteId(message.RemoteId))
                    throw new InvalidOperationException("Sync the moved Message before copying it.");

                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                (endpoint, secret) = await BindImapEndpointAsync(account, cancellationToken).ConfigureAwait(false);
                remoteId = message.RemoteId;
                originals = await _db.Attachments.AsNoTracking()
                    .Where(a => a.AccountId == accountId && a.MessageId == messageId)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _dbGate.Release();
            }

            // Prepare outside the SQLite gate. A missing cached part must not turn
            // into a successful COPY with silently missing local attachment metadata.
            var copyId = Guid.NewGuid();
            using var journal = new SyncBlobJournal(_appDataDirectory, accountId);
            var parts = new List<AttachmentRecord>(originals.Count);
            foreach (var original in originals)
            {
                var id = journal.Allocate();
                parts.Add(new AttachmentRecord
                {
                    Id = id,
                    BlobRelativePath = BlobRelativePath(accountId, id),
                    AccountId = accountId,
                    MessageId = copyId,
                    FileName = original.FileName,
                    ContentType = original.ContentType,
                    ContentId = original.ContentId,
                    ContentOmitted = original.ContentOmitted,
                });
            }
            string? copiedRemoteId = null;
            try
            {
                journal.Flush();
                foreach (var (original, copy) in originals.Zip(parts))
                {
                    if (copy.ContentOmitted) continue;
                    await using var input = File.OpenRead(StoredBlobPath(accountId, original.BlobRelativePath));
                    await using var output = new FileStream(StoredBlobPath(accountId, copy.BlobRelativePath),
                        FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }

                await UsingAuthenticatedImapAsync(endpoint, secret, async client =>
                {
                    copiedRemoteId = await client.CopyCheckedAsync(source.Path, source.UidValidity,
                        destination.Path, destination.UidValidity, remoteId, cancellationToken).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(copiedRemoteId))
                    throw new ImapProtocolException("IMAP COPY did not return a destination UID.");
            }
            catch
            {
                journal.Finish(false);
                throw;
            }

            await _snapshotSync.CommitAsync(accountId, journal, async _ =>
            {
                await RequireCurrentMailboxAsync(source, CancellationToken.None).ConfigureAwait(false);
                await RequireCurrentMailboxAsync(destination, CancellationToken.None).ConfigureAwait(false);
                var message = await _db.Messages.AsNoTracking()
                    .SingleAsync(m => m.AccountId == accountId && m.Id == messageId
                        && m.MailboxId == source.Id && m.RemoteId == remoteId)
                    .ConfigureAwait(false);
                message.Id = copyId;
                message.MailboxId = destination.Id;
                message.RemoteId = copiedRemoteId;
                _db.Messages.Add(message);
                _db.Attachments.AddRange(parts);
                await SaveIndexedMessageAsync(message, CancellationToken.None).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
            return copyId;
        }
        finally
        {
            workGate.Release();
        }
    }

    public async Task MoveMailboxThreadAsync(
        Guid accountId,
        Guid mailboxId,
        Guid latestMessageId,
        Guid destinationMailboxId,
        CancellationToken cancellationToken = default)
    {
        var threads = await ListMailboxThreadsAsync(accountId, mailboxId, cancellationToken)
            .ConfigureAwait(false);
        var thread = threads.FirstOrDefault(item => item.Latest.Id == latestMessageId)
            ?? threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == latestMessageId))
            ?? throw new InvalidOperationException("Thread is not in the current Mailbox.");

        foreach (var message in thread.Messages)
        {
            await MoveMessageAsync(accountId, message.Id, destinationMailboxId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public Task MoveToTrashAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        RelocateToRoleAsync(
            accountId,
            messageId,
            MailboxRole.Trash,
            "This Account has no Trash Mailbox.",
            cancellationToken);

    public Task MoveToJunkAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        RelocateToRoleAsync(
            accountId,
            messageId,
            MailboxRole.Junk,
            "This Account has no Junk Mailbox.",
            cancellationToken);

    public Task MoveToArchiveAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        RelocateToRoleAsync(
            accountId,
            messageId,
            MailboxRole.Archive,
            "This Account has no Archive Mailbox.",
            cancellationToken);

    public Task RestoreFromTrashAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        RestoreFromRoleToInboxAsync(
            accountId,
            messageId,
            MailboxRole.Trash,
            "This Account has no Trash Mailbox.",
            "Message is not in Trash.",
            cancellationToken);

    public Task RestoreFromJunkAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        RestoreFromRoleToInboxAsync(
            accountId,
            messageId,
            MailboxRole.Junk,
            "This Account has no Junk Mailbox.",
            "Message is not in Junk.",
            cancellationToken);

    private Task RelocateToRoleAsync(
        Guid accountId,
        Guid messageId,
        MailboxRole role,
        string missingMailboxMessage,
        CancellationToken cancellationToken) =>
        RelocateMessageAsync(
            accountId,
            messageId,
            async ct =>
            {
                var message = await RequireStoredMessageAsync(accountId, messageId, ct)
                    .ConfigureAwait(false);
                var source = await RequireMailboxAsync(accountId, message.MailboxId, ct)
                    .ConfigureAwait(false);
                var destination = await RequireRoleMailboxAsync(
                        accountId,
                        role,
                        missingMailboxMessage,
                        ct)
                    .ConfigureAwait(false);
                if (source.Id == destination.Id)
                {
                    return new MessageRelocatePrep(true, "", "", "", default, default, null);
                }

                var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                var (endpoint, secret) = await BindImapEndpointAsync(account, ct).ConfigureAwait(false);
                return new MessageRelocatePrep(
                    false,
                    source.Path,
                    destination.Path,
                    message.RemoteId,
                    destination.Id,
                    endpoint,
                    secret,
                    source.UidValidity,
                    destination.UidValidity != 0 ? destination.UidValidity : null);
            },
            cancellationToken);

    private Task RestoreFromRoleToInboxAsync(
        Guid accountId,
        Guid messageId,
        MailboxRole role,
        string missingMailboxMessage,
        string notInRoleMessage,
        CancellationToken cancellationToken) =>
        RelocateMessageAsync(
            accountId,
            messageId,
            async ct =>
            {
                var message = await RequireStoredMessageAsync(accountId, messageId, ct)
                    .ConfigureAwait(false);
                var source = await RequireMailboxAsync(accountId, message.MailboxId, ct)
                    .ConfigureAwait(false);
                var roleMailbox = await RequireRoleMailboxAsync(
                        accountId,
                        role,
                        missingMailboxMessage,
                        ct)
                    .ConfigureAwait(false);
                if (source.Id != roleMailbox.Id)
                {
                    throw new InvalidOperationException(notInRoleMessage);
                }

                var inbox = await RequireRoleMailboxAsync(
                        accountId,
                        MailboxRole.Inbox,
                        "This Account has no Inbox Mailbox.",
                        ct)
                    .ConfigureAwait(false);
                var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                var (endpoint, secret) = await BindImapEndpointAsync(account, ct).ConfigureAwait(false);
                return new MessageRelocatePrep(
                    false,
                    roleMailbox.Path,
                    inbox.Path,
                    message.RemoteId,
                    inbox.Id,
                    endpoint,
                    secret,
                    roleMailbox.UidValidity,
                    inbox.UidValidity != 0 ? inbox.UidValidity : null);
            },
            cancellationToken);

    public Task EmptyTrashAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        EmptyRoleMailboxAsync(
            accountId,
            MailboxRole.Trash,
            "This Account has no Trash Mailbox.",
            cancellationToken);

    public Task EmptyJunkAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        EmptyRoleMailboxAsync(
            accountId,
            MailboxRole.Junk,
            "This Account has no Junk Mailbox.",
            cancellationToken);

    private async Task EmptyRoleMailboxAsync(
        Guid accountId,
        MailboxRole role,
        string missingMailboxMessage,
        CancellationToken cancellationToken)
    {
        var workGate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = AcquireImapLease(accountId);
            MailboxRecord mailbox;
            AccountImapEndpoint endpoint;
            string? secret;

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                mailbox = await RequireRoleMailboxAsync(accountId, role, missingMailboxMessage, cancellationToken)
                    .ConfigureAwait(false);
                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                (endpoint, secret) = await BindImapEndpointAsync(account, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _dbGate.Release();
            }

            await UsingAuthenticatedImapAsync(endpoint, secret, async client =>
            {
                var current = await client.RequireMailboxIdentityAsync(mailbox.Path, mailbox.UidValidity, cancellationToken)
                    .ConfigureAwait(false);
                if (current.Role != role)
                    throw new ImapProtocolException("Mailbox role changed. Sync before retrying.");
                await client.ExpungeAllCheckedAsync(mailbox.Path, mailbox.UidValidity, cancellationToken)
                    .ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);

            await _snapshotSync.CommitAsync(accountId, new(_appDataDirectory, accountId), async journal =>
            {
                await RequireCurrentMailboxAsync(mailbox, CancellationToken.None).ConfigureAwait(false);
                var messages = _db.Messages.Where(m => m.AccountId == accountId && m.MailboxId == mailbox.Id);
                await _snapshotSync.DeleteAsync(accountId, messages, journal, CancellationToken.None).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            workGate.Release();
        }
    }

    public async Task PermanentlyDeleteMessageAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var workGate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = AcquireImapLease(accountId);
            MailboxRecord source;
            string remoteId;
            AccountImapEndpoint endpoint;
            string? secret;

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages.AsNoTracking()
                    .Where(m => m.AccountId == accountId && m.Id == messageId)
                    .Select(m => new { m.MailboxId, m.RemoteId }).SingleAsync(cancellationToken).ConfigureAwait(false);
                source = await RequireMailboxAsync(accountId, message.MailboxId, cancellationToken).ConfigureAwait(false);
                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                remoteId = message.RemoteId;
                if (IsLocalMovedRemoteId(remoteId))
                    throw new InvalidOperationException("Sync the moved Message before deleting it.");
                (endpoint, secret) = await BindImapEndpointAsync(account, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _dbGate.Release();
            }

            await UsingAuthenticatedImapAsync(endpoint, secret,
                    client => client.ExpungeCheckedAsync(source.Path, source.UidValidity, remoteId, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);

            await _snapshotSync.CommitAsync(accountId, new(_appDataDirectory, accountId), async journal =>
            {
                await RequireCurrentMailboxAsync(source, CancellationToken.None).ConfigureAwait(false);
                var messages = _db.Messages.Where(m => m.AccountId == accountId && m.Id == messageId
                    && m.MailboxId == source.Id && m.RemoteId == remoteId);
                await _snapshotSync.DeleteAsync(accountId, messages, journal, CancellationToken.None).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            workGate.Release();
        }
    }

    private async Task<MessageRecord> RequireStoredMessageAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        var message = await _db.Messages
            .SingleOrDefaultAsync(
                m => m.AccountId == accountId && m.Id == messageId,
                cancellationToken)
            .ConfigureAwait(false);
        if (message is null)
        {
            throw new InvalidOperationException($"Message '{messageId}' was not found.");
        }

        return message;
    }

    private async Task<MailboxRecord> RequireMailboxAsync(
        Guid accountId,
        Guid mailboxId,
        CancellationToken cancellationToken)
    {
        var mailbox = await _db.Mailboxes
            .AsNoTracking()
            .SingleOrDefaultAsync(
                m => m.AccountId == accountId && m.Id == mailboxId,
                cancellationToken)
            .ConfigureAwait(false);
        if (mailbox is null)
        {
            throw new InvalidOperationException($"Mailbox '{mailboxId}' was not found.");
        }

        return mailbox;
    }

    private async Task<MailboxRecord> RequireRoleMailboxAsync(
        Guid accountId,
        MailboxRole role,
        string missingMessage,
        CancellationToken cancellationToken)
    {
        var mailbox = await _db.Mailboxes
            .AsNoTracking()
            .SingleOrDefaultAsync(
                m => m.AccountId == accountId && m.Role == role,
                cancellationToken)
            .ConfigureAwait(false);
        if (mailbox is null)
        {
            throw new InvalidOperationException(missingMessage);
        }

        return mailbox;
    }

    private async Task<AccountRecord> RequireAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var account = await _db.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == accountId, cancellationToken)
            .ConfigureAwait(false);
        if (account is null)
        {
            throw new InvalidOperationException($"Account '{accountId}' was not found.");
        }

        return account;
    }

    private const string MovedRemoteIdPrefix = "moved:";

    private static bool IsLocalMovedRemoteId(string remoteId) =>
        remoteId.StartsWith(MovedRemoteIdPrefix, StringComparison.Ordinal);

    private static string NewMovedRemoteId() =>
        MovedRemoteIdPrefix + Guid.NewGuid().ToString("N");

    private async Task<string> AssignDestinationRemoteIdAsync(
        Guid accountId,
        Guid messageId,
        Guid destinationMailboxId,
        string? reportedRemoteId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(reportedRemoteId)
            && !IsLocalMovedRemoteId(reportedRemoteId))
        {
            var collision = await _db.Messages
                .AsNoTracking()
                .AnyAsync(
                    m => m.AccountId == accountId
                        && m.MailboxId == destinationMailboxId
                        && m.RemoteId == reportedRemoteId
                        && m.Id != messageId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!collision)
            {
                return reportedRemoteId;
            }
        }

        return NewMovedRemoteId();
    }
}
