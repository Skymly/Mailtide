using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private readonly record struct MailboxLifecyclePrep(
        MailboxInfo? Unchanged,
        AccountImapEndpoint Endpoint);

    public async Task<MailboxInfo> CreateMailboxAsync(
        Guid accountId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        RemoteMailbox created = null!;

        return await WithMailboxLifecycleAsync(
                accountId,
                async ct =>
                {
                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    await EnsureMailboxNameAvailableAsync(accountId, name, exceptMailboxId: null, ct)
                        .ConfigureAwait(false);
                    return new MailboxLifecyclePrep(Unchanged: null, ToImapEndpoint(account));
                },
                async (client, ct) =>
                {
                    var path = await client.CreateMailboxAsync(name, ct).ConfigureAwait(false);
                    created = await client.RequireMailboxIdentityAsync(path, null, ct).ConfigureAwait(false);
                    return path;
                },
                async (path, _, ct) =>
                {
                    var record = new MailboxRecord
                    {
                        Id = Guid.NewGuid(),
                        AccountId = accountId,
                        Name = name,
                        Path = path,
                        Role = created.Role,
                        UidValidity = created.UidValidity,
                    };
                    _db.Mailboxes.Add(record);
                    await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                    return ToMailboxInfo(record);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<MailboxInfo> RenameMailboxAsync(Guid accountId, Guid mailboxId, string newName,
        CancellationToken cancellationToken = default) =>
        RenameMailboxCoreAsync(accountId, mailboxId, newName, null, cancellationToken);

    public Task<MailboxInfo> RenameMailboxAsync(MailboxInfo observed, string newName,
        CancellationToken cancellationToken = default) =>
        RenameMailboxCoreAsync(observed.AccountId, observed.Id, newName, observed, cancellationToken);

    private async Task<MailboxInfo> RenameMailboxCoreAsync(Guid accountId, Guid mailboxId, string newName,
        MailboxInfo? observed, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        newName = newName.Trim();
        RemoteMailbox renamed = null!;
        MailboxRecord previous = null!;

        return await WithMailboxLifecycleAsync(
                accountId,
                async ct =>
                {
                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    var mailbox = await RequireMailboxAsync(accountId, mailboxId, ct).ConfigureAwait(false);
                    CheckObservedMailbox(mailbox, observed);
                    if (mailbox.Name == newName)
                    {
                        return new MailboxLifecyclePrep(ToMailboxInfo(mailbox), default);
                    }

                    await EnsureMailboxNameAvailableAsync(accountId, newName, mailboxId, ct)
                        .ConfigureAwait(false);
                    previous = mailbox;
                    return new MailboxLifecyclePrep(Unchanged: null, ToImapEndpoint(account));
                },
                async (client, ct) =>
                {
                    var current = await client.RequireMailboxIdentityAsync(previous.Path, previous.UidValidity, ct)
                        .ConfigureAwait(false);
                    if (current.Role != previous.Role)
                        throw new ImapProtocolException("Mailbox role changed. Sync before retrying.");
                    var path = await client.RenameMailboxAsync(previous.Path, newName, ct).ConfigureAwait(false);
                    renamed = await client.RequireMailboxIdentityAsync(path, previous.UidValidity, CancellationToken.None)
                        .ConfigureAwait(false);
                    return path;
                },
                async (path, _, ct) =>
                {
                    await RequireCurrentMailboxAsync(previous, ct).ConfigureAwait(false);
                    var record = await _db.Mailboxes
                        .SingleAsync(m => m.Id == mailboxId, ct)
                        .ConfigureAwait(false);
                    record.Name = newName;
                    record.Path = path;
                    record.Role = renamed.Role;
                    await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                    return ToMailboxInfo(record);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task DeleteMailboxAsync(Guid accountId, Guid mailboxId, CancellationToken cancellationToken = default) =>
        DeleteMailboxCoreAsync(accountId, mailboxId, null, cancellationToken);

    public Task DeleteMailboxAsync(MailboxInfo observed, CancellationToken cancellationToken = default) =>
        DeleteMailboxCoreAsync(observed.AccountId, observed.Id, observed, cancellationToken);

    private async Task DeleteMailboxCoreAsync(Guid accountId, Guid mailboxId, MailboxInfo? observed,
        CancellationToken cancellationToken)
    {
        MailboxRecord previous = null!;
        await WithMailboxLifecycleAsync(
                accountId,
                async ct =>
                {
                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    var mailbox = await RequireMailboxAsync(accountId, mailboxId, ct).ConfigureAwait(false);
                    CheckObservedMailbox(mailbox, observed);
                    if (mailbox.Role is MailboxRole.Inbox
                        or MailboxRole.Sent
                        or MailboxRole.Drafts
                        or MailboxRole.Trash
                        or MailboxRole.Junk)
                    {
                        throw new InvalidOperationException(
                            $"Cannot delete a Mailbox with role '{mailbox.Role}'.");
                    }

                    previous = mailbox;
                    return new MailboxLifecyclePrep(Unchanged: null, ToImapEndpoint(account));
                },
                async (client, ct) =>
                {
                    var current = await client.RequireMailboxIdentityAsync(previous.Path, previous.UidValidity, ct)
                        .ConfigureAwait(false);
                    if (current.Role != previous.Role)
                        throw new ImapProtocolException("Mailbox role changed. Sync before retrying.");
                    await client.DeleteMailboxAsync(previous.Path, ct).ConfigureAwait(false);
                    var remaining = await client.ListMailboxesAsync(CancellationToken.None).ConfigureAwait(false);
                    if (remaining.Any(b => b.Path == previous.Path))
                        throw new ImapProtocolException("Could not confirm Mailbox deletion. Sync before retrying.");
                    return previous.Path;
                },
                async (_, journal, ct) =>
                {
                    await RequireCurrentMailboxAsync(previous, ct).ConfigureAwait(false);
                    var messages = _db.Messages.Where(m => m.AccountId == accountId && m.MailboxId == mailboxId);
                    await _snapshotSync.DeleteAsync(accountId, messages, journal, ct).ConfigureAwait(false);
                    await _db.Mailboxes.Where(m => m.AccountId == accountId && m.Id == mailboxId)
                        .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    return ToMailboxInfo(previous);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<MailboxInfo> WithMailboxLifecycleAsync(
        Guid accountId,
        Func<CancellationToken, Task<MailboxLifecyclePrep>> prepare,
        Func<IImapClient, CancellationToken, Task<string>> applyRemote,
        Func<string, SyncBlobJournal, CancellationToken, Task<MailboxInfo>> commitLocal,
        CancellationToken cancellationToken)
    {
        var workGate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = AcquireImapLease(accountId);
            MailboxLifecyclePrep prep;
            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                prep = await prepare(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _dbGate.Release();
            }

            if (prep.Unchanged is not null)
            {
                return prep.Unchanged;
            }

            var remotePath = string.Empty;
            await UsingAuthenticatedImapAsync(
                    accountId,
                    prep.Endpoint,
                    async (client, command) =>
                    {
                        remotePath = await applyRemote(client, command).ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            // Acknowledged remote mutations must finish their local commit even if
            // the caller cancels while waiting for the shared SQLite writer.
            MailboxInfo? result = null;
            await _snapshotSync.CommitAsync(accountId, new(_appDataDirectory, accountId), async journal =>
            {
                result = await commitLocal(remotePath, journal, CancellationToken.None).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
            return result!;
        }
        finally
        {
            workGate.Release();
        }
    }

    // Called inside the writer transaction after the network round trip.
    private async Task RequireCurrentMailboxAsync(MailboxRecord previous, CancellationToken ct)
    {
        if (!await _db.Mailboxes.AnyAsync(b => b.Id == previous.Id && b.AccountId == previous.AccountId
                && b.Path == previous.Path && b.UidValidity == previous.UidValidity && b.Role == previous.Role, ct)
            .ConfigureAwait(false))
            throw new InvalidOperationException("Mailbox changed during the operation. Sync before retrying.");
    }

    private async Task EnsureMailboxNameAvailableAsync(
        Guid accountId,
        string name,
        Guid? exceptMailboxId,
        CancellationToken cancellationToken)
    {
        var exists = await _db.Mailboxes
            .AsNoTracking()
            .AnyAsync(
                m => m.AccountId == accountId
                    && (exceptMailboxId == null || m.Id != exceptMailboxId)
                    && (m.Name == name || m.Path == name),
                cancellationToken)
            .ConfigureAwait(false);
        if (exists)
        {
            throw new InvalidOperationException(
                $"A Mailbox named '{name}' already exists on this Account.");
        }
    }

    private static MailboxInfo ToMailboxInfo(MailboxRecord record) =>
        new(record.Id, record.AccountId, record.Name, record.Path, record.Role) { UidValidity = record.UidValidity };

    // A second process may have completed a sync while a menu or confirmation
    // was visible. The local Id alone can survive a path's UIDVALIDITY change.
    private static void CheckObservedMailbox(MailboxRecord current, MailboxInfo? observed)
    {
        if (observed != null && (current.Id != observed.Id || current.AccountId != observed.AccountId
            || current.Path != observed.Path || current.UidValidity != observed.UidValidity || current.Role != observed.Role))
            throw new InvalidOperationException("Mailbox changed. Sync and review the selection before retrying.");
    }
}
