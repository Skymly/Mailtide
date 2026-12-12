using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private readonly record struct MailboxLifecyclePrep(
        MailboxInfo? Unchanged,
        AccountImapEndpoint Endpoint,
        string? Secret);

    public async Task<MailboxInfo> CreateMailboxAsync(
        Guid accountId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        uint epoch = 0;

        return await WithMailboxLifecycleAsync(
                accountId,
                async ct =>
                {
                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    await EnsureMailboxNameAvailableAsync(accountId, name, exceptMailboxId: null, ct)
                        .ConfigureAwait(false);
                    var (endpoint, secret) = await BindImapEndpointAsync(account, ct).ConfigureAwait(false);
                    return new MailboxLifecyclePrep(Unchanged: null, endpoint, secret);
                },
                async (client, ct) =>
                {
                    var path = await client.CreateMailboxAsync(name, ct).ConfigureAwait(false);
                    epoch = (await client.RequireMailboxIdentityAsync(path, null, ct).ConfigureAwait(false)).UidValidity;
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
                        Role = null,
                        UidValidity = epoch,
                    };
                    _db.Mailboxes.Add(record);
                    await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                    return ToMailboxInfo(record);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<MailboxInfo> RenameMailboxAsync(
        Guid accountId,
        Guid mailboxId,
        string newName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        newName = newName.Trim();
        MailboxRecord previous = null!;

        return await WithMailboxLifecycleAsync(
                accountId,
                async ct =>
                {
                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    var mailbox = await RequireMailboxAsync(accountId, mailboxId, ct).ConfigureAwait(false);
                    if (mailbox.Name == newName)
                    {
                        return new MailboxLifecyclePrep(ToMailboxInfo(mailbox), default, null);
                    }

                    await EnsureMailboxNameAvailableAsync(accountId, newName, mailboxId, ct)
                        .ConfigureAwait(false);
                    var (endpoint, secret) = await BindImapEndpointAsync(account, ct).ConfigureAwait(false);
                    previous = mailbox;
                    return new MailboxLifecyclePrep(Unchanged: null, endpoint, secret);
                },
                async (client, ct) =>
                {
                    await client.RequireMailboxIdentityAsync(previous.Path, previous.UidValidity, ct).ConfigureAwait(false);
                    return await client.RenameMailboxAsync(previous.Path, newName, ct).ConfigureAwait(false);
                },
                async (path, _, ct) =>
                {
                    await RequireCurrentMailboxAsync(previous, ct).ConfigureAwait(false);
                    var record = await _db.Mailboxes
                        .SingleAsync(m => m.Id == mailboxId, ct)
                        .ConfigureAwait(false);
                    record.Name = newName;
                    record.Path = path;
                    await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                    return ToMailboxInfo(record);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeleteMailboxAsync(
        Guid accountId,
        Guid mailboxId,
        CancellationToken cancellationToken = default)
    {
        MailboxRecord previous = null!;
        await WithMailboxLifecycleAsync(
                accountId,
                async ct =>
                {
                    var account = await RequireAccountAsync(accountId, ct).ConfigureAwait(false);
                    var mailbox = await RequireMailboxAsync(accountId, mailboxId, ct).ConfigureAwait(false);
                    if (mailbox.Role is MailboxRole.Inbox
                        or MailboxRole.Sent
                        or MailboxRole.Drafts
                        or MailboxRole.Trash
                        or MailboxRole.Junk)
                    {
                        throw new InvalidOperationException(
                            $"Cannot delete a Mailbox with role '{mailbox.Role}'.");
                    }

                    var (endpoint, secret) = await BindImapEndpointAsync(account, ct).ConfigureAwait(false);
                    previous = mailbox;
                    return new MailboxLifecyclePrep(Unchanged: null, endpoint, secret);
                },
                async (client, ct) =>
                {
                    var current = await client.RequireMailboxIdentityAsync(previous.Path, previous.UidValidity, ct)
                        .ConfigureAwait(false);
                    if (current.Role != previous.Role)
                        throw new ImapProtocolException("Mailbox role changed. Sync before retrying.");
                    await client.DeleteMailboxAsync(previous.Path, ct).ConfigureAwait(false);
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
                    prep.Endpoint,
                    prep.Secret,
                    async client =>
                    {
                        remotePath = await applyRemote(client, cancellationToken).ConfigureAwait(false);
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
        new(record.Id, record.AccountId, record.Name, record.Path, record.Role);
}
