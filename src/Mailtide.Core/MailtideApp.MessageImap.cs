using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private readonly record struct MessageRelocatePrep(
        MailboxRecord Source, MailboxRecord Destination, string RemoteId, AccountImapEndpoint Endpoint,
        SavedSearch? Saved = null);

    private static void CheckSource(Guid actual, Guid? expected)
    {
        if (expected.HasValue && actual != expected)
            throw new InvalidOperationException("Message moved. Sync before retrying.");
    }

    private async Task<bool> RelocateMessageAsync(
        Guid accountId,
        Guid messageId,
        Func<CancellationToken, Task<MessageRelocatePrep?>> prepare,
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
                if (await prepare(cancellationToken).ConfigureAwait(false) is not { } observed) return false;
                prep = observed;
                pending = await _db.PendingFlags.AnyAsync(p => p.MessageId == messageId, cancellationToken).ConfigureAwait(false);
                _relocations[messageId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            finally
            {
                _dbGate.Release();
            }

            if (prep.Source.Id == prep.Destination.Id)
            {
                return true;
            }

            if (IsLocalMovedRemoteId(prep.RemoteId) || prep.Destination.UidValidity == 0 || prep.Source.UidValidity == 0)
                throw new InvalidOperationException("Sync both Mailboxes before moving this Message.");

            string? destinationRemoteId = null;
            await UsingAuthenticatedImapAsync(
                    accountId,
                    prep.Endpoint,
                    async (client, command) =>
                    {
                        if (pending)
                        {
                            await DrainFlagsAsync(client, accountId, messageId, manual: true, command)
                                .ConfigureAwait(false);
                            var remaining = await GetPendingFlagIdsAsync(accountId, command).ConfigureAwait(false);
                            if (remaining.Contains(messageId))
                                throw new InvalidOperationException("Sync pending flags before moving.");
                        }
                        await client.RequireRolesAsync(
                            [(prep.Source.Path, prep.Source.Role), (prep.Destination.Path, prep.Destination.Role)],
                            command).ConfigureAwait(false);
                        destinationRemoteId = await SendTransferAsync(accountId, messageId,
                            prep.Destination.Id, prep.RemoteId, copy: false,
                            () => client.MoveCheckedAsync(prep.Source.Path, prep.Source.UidValidity, prep.Destination.Path,
                                prep.RemoteId, command, prep.Destination.UidValidity), command, prep.Saved)
                            .ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            // Once the server acknowledged MOVE, finish the local change even on cancellation.
            await _dbGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await using var tx = await _db.Database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
                await RequireCurrentMailboxAsync(prep.Source, CancellationToken.None).ConfigureAwait(false);
                await RequireCurrentMailboxAsync(prep.Destination, CancellationToken.None).ConfigureAwait(false);
                var assigned = await AssignDestinationRemoteIdAsync(accountId, messageId,
                    prep.Destination.Id, destinationRemoteId, CancellationToken.None).ConfigureAwait(false);
                var changed = await _db.Messages.Where(m => m.AccountId == accountId && m.Id == messageId
                        && m.MailboxId == prep.Source.Id && m.RemoteId == prep.RemoteId)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.MailboxId, prep.Destination.Id)
                        .SetProperty(m => m.RemoteId, assigned), CancellationToken.None).ConfigureAwait(false);
                if (changed != 1) throw new InvalidDataException("Message changed during MOVE.");
                await FinishTransferLockedAsync(accountId, messageId).ConfigureAwait(false);
                await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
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

    public Task MoveMessageAsync(MailboxInfo source, Guid messageId, MailboxInfo destination,
        CancellationToken cancellationToken = default) =>
        MoveMessageCoreAsync(source.AccountId, source.Id, messageId, destination.Id, cancellationToken,
            observedSource: source, observedDestination: destination);

    public Task<bool> ArchiveMatchingMessageAsync(MailboxInfo source, Guid messageId, MailboxInfo destination,
        string query, CancellationToken cancellationToken = default, SavedSearch? saved = null) =>
        MoveMessageCoreAsync(source.AccountId, source.Id, messageId, destination.Id, cancellationToken, true,
            source, destination, query, saved);

    public Task ArchiveMessageFromMailboxAsync(Guid accountId, Guid mailboxId, Guid messageId,
        Guid destinationMailboxId, CancellationToken cancellationToken = default) =>
        MoveMessageCoreAsync(accountId, mailboxId, messageId, destinationMailboxId, cancellationToken, archive: true);

    private async Task<bool> MoveMessageCoreAsync(Guid accountId, Guid? expectedMailboxId, Guid messageId,
        Guid destinationMailboxId, CancellationToken cancellationToken, bool archive = false,
        MailboxInfo? observedSource = null, MailboxInfo? observedDestination = null, string query = "", SavedSearch? saved = null)
    {
        return await RelocateMessageAsync(
                accountId,
                messageId,
                async ct =>
                {
                    if (saved is not null && observedSource is not null)
                        await CheckBatchSearchAsync(saved, observedSource, ct).ConfigureAwait(false);
                    if (archive && observedSource != null
                        && !await MatchesBatchAsync(observedSource, messageId, query, ct).ConfigureAwait(false))
                        return null;
                    var message = await RequireStoredMessageAsync(accountId, messageId, ct)
                        .ConfigureAwait(false);
                    var source = await RequireMailboxAsync(accountId, message.MailboxId, ct)
                        .ConfigureAwait(false);
                    var destination = await RequireMailboxAsync(accountId, destinationMailboxId, ct)
                        .ConfigureAwait(false);
                    CheckSource(source.Id, expectedMailboxId);
                    CheckObservedMailbox(source, observedSource);
                    CheckObservedMailbox(destination, observedDestination);
                    if (archive && (IsLocalMovedRemoteId(message.RemoteId) || destination.Role != MailboxRole.Archive
                        || await _db.PendingFlags.AnyAsync(p => p.MessageId == messageId, ct).ConfigureAwait(false)))
                    {
                        throw new InvalidOperationException("Message moved or flags still pending. Sync first.");
                    }
                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    return new MessageRelocatePrep(source, destination, message.RemoteId, ToImapEndpoint(account), saved);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<Guid> CopyMessageAsync(Guid accountId, Guid messageId, Guid destinationMailboxId,
        CancellationToken cancellationToken = default) =>
        CopyMessageCoreAsync(accountId, null, messageId, destinationMailboxId, cancellationToken);

    public Task<Guid> CopyMessageAsync(MailboxInfo source, Guid messageId, MailboxInfo destination,
        CancellationToken cancellationToken = default) =>
        CopyMessageCoreAsync(source.AccountId, source, messageId, destination.Id, cancellationToken, destination);

    private async Task<Guid> CopyMessageCoreAsync(Guid accountId, MailboxInfo? observedSource, Guid messageId,
        Guid destinationMailboxId, CancellationToken cancellationToken, MailboxInfo? observedDestination = null)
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

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages.AsNoTracking()
                    .Where(m => m.AccountId == accountId && m.Id == messageId)
                    .Select(m => new { m.MailboxId, m.RemoteId }).SingleAsync(cancellationToken).ConfigureAwait(false);
                source = await RequireMailboxAsync(accountId, message.MailboxId, cancellationToken).ConfigureAwait(false);
                destination = await RequireMailboxAsync(accountId, destinationMailboxId, cancellationToken).ConfigureAwait(false);
                CheckObservedMailbox(source, observedSource);
                CheckObservedMailbox(destination, observedDestination);
                if (source.Id == destination.Id) return messageId;
                if (IsLocalMovedRemoteId(message.RemoteId))
                    throw new InvalidOperationException("Sync the moved Message before copying it.");

                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                endpoint = ToImapEndpoint(account);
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

                await UsingAuthenticatedImapAsync(accountId, endpoint, async (client, command) =>
                {
                    await client.RequireRolesAsync([(source.Path, source.Role), (destination.Path, destination.Role)],
                        command).ConfigureAwait(false);
                    copiedRemoteId = await SendTransferAsync(accountId, messageId, destination.Id, remoteId, copy: true,
                        () => client.CopyCheckedAsync(source.Path, source.UidValidity,
                            destination.Path, destination.UidValidity, remoteId, command), command)
                        .ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(copiedRemoteId))
                    throw new CopyUnconfirmedException(new InvalidDataException("Missing destination UID."));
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
                await SaveIndexedMessageAsync(message, parts, CancellationToken.None).ConfigureAwait(false);
                await FinishTransferLockedAsync(accountId, messageId).ConfigureAwait(false);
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
            await MoveMessageCoreAsync(accountId, mailboxId, message.Id, destinationMailboxId, cancellationToken)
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
                var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                return new MessageRelocatePrep(source, destination, message.RemoteId, ToImapEndpoint(account));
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
                return new MessageRelocatePrep(source, inbox, message.RemoteId, ToImapEndpoint(account));
            },
            cancellationToken);

    public Task EmptyMailboxAsync(MailboxInfo observed, CancellationToken cancellationToken = default) =>
        observed.Role is MailboxRole.Trash or MailboxRole.Junk
            ? EmptyRoleMailboxAsync(observed.AccountId, observed.Role.Value,
                "Mailbox changed. Sync before retrying.", cancellationToken, observed)
            : throw new InvalidOperationException("Only Trash and Junk may be emptied.");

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
        CancellationToken cancellationToken,
        MailboxInfo? observed = null)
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

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                mailbox = await RequireRoleMailboxAsync(accountId, role, missingMailboxMessage, cancellationToken)
                    .ConfigureAwait(false);
                CheckObservedMailbox(mailbox, observed);
                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                endpoint = ToImapEndpoint(account);
            }
            finally
            {
                _dbGate.Release();
            }

            await UsingAuthenticatedImapAsync(accountId, endpoint, async (client, command) =>
            {
                var current = await client.RequireMailboxIdentityAsync(mailbox.Path, mailbox.UidValidity, command)
                    .ConfigureAwait(false);
                if (current.Role != role)
                    throw new ImapProtocolException("Mailbox role changed. Sync before retrying.");
                command.ThrowIfCancellationRequested();
                await client.ExpungeAllCheckedAsync(mailbox.Path, mailbox.UidValidity, command)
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

    public Task PermanentlyDeleteMessageAsync(Guid accountId, Guid messageId,
        CancellationToken cancellationToken = default) =>
        PermanentlyDeleteCoreAsync(accountId, null, messageId, cancellationToken);

    public Task PermanentlyDeleteMessageAsync(MailboxInfo source, Guid messageId,
        CancellationToken cancellationToken = default) =>
        PermanentlyDeleteCoreAsync(source.AccountId, source, messageId, cancellationToken);

    private async Task PermanentlyDeleteCoreAsync(Guid accountId, MailboxInfo? observedSource, Guid messageId,
        CancellationToken cancellationToken)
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

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages.AsNoTracking()
                    .Where(m => m.AccountId == accountId && m.Id == messageId)
                    .Select(m => new { m.MailboxId, m.RemoteId }).SingleAsync(cancellationToken).ConfigureAwait(false);
                source = await RequireMailboxAsync(accountId, message.MailboxId, cancellationToken).ConfigureAwait(false);
                CheckObservedMailbox(source, observedSource);
                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                remoteId = message.RemoteId;
                if (IsLocalMovedRemoteId(remoteId))
                    throw new InvalidOperationException("Sync the moved Message before deleting it.");
                endpoint = ToImapEndpoint(account);
            }
            finally
            {
                _dbGate.Release();
            }

            await UsingAuthenticatedImapAsync(accountId, endpoint,
                    async (client, command) =>
                    {
                        await client.RequireRolesAsync([(source.Path, source.Role)], command).ConfigureAwait(false);
                        command.ThrowIfCancellationRequested();
                        await client.ExpungeCheckedAsync(source.Path, source.UidValidity, remoteId, command)
                            .ConfigureAwait(false);
                    },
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
        var message = await _db.Messages.AsNoTracking()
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
