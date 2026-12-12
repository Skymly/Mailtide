using Mailtide.Core.Imap;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    public Task SyncNowAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        SyncAccountAsync(accountId, manual: true, cancellationToken);

    private async Task SyncAccountAsync(Guid accountId, bool manual, CancellationToken cancellationToken)
    {
        var workGate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = TryAcquireAccountLease(accountId, "sync");
            if (lease is null)
            {
                SetStatus(accountId, AccountStatus.Error("This Account is busy in another window. Sync again later."));
                return;
            }
            var prepared = await TryPrepareImapAsync(
                    accountId,
                    reportStatus: true,
                    invalidateOnAuthFailure: true,
                    catchResolveFailures: true,
                    cancellationToken)
                .ConfigureAwait(false);
            if (prepared is null)
            {
                return;
            }

            // Network I/O runs outside _dbGate so other Accounts can sync in parallel.
            SetStatus(accountId, AccountStatus.Syncing());

            try
            {
                await UsingImapClientAsync(
                        prepared.Value.Endpoint,
                        prepared.Value.ProtocolSecret,
                        client => ApplyRemoteSnapshotAsync(accountId, client, cancellationToken),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await ClearTrackerAsync(CancellationToken.None).ConfigureAwait(false);
                SetStatus(accountId, AccountStatus.Idle());
                throw;
            }
            catch (Exception ex)
            {
                await ClearTrackerAsync(CancellationToken.None).ConfigureAwait(false);
                SetStatus(accountId, MapSyncError(ex));
            }
        }
        finally
        {
            workGate.Release();
        }
    }

    private async Task WaitForInboxChangeAsync(
        Guid accountId,
        string mailboxPath,
        CancellationToken cancellationToken)
    {
        var prepared = await TryPrepareImapAsync(
                accountId,
                reportStatus: false,
                invalidateOnAuthFailure: false,
                catchResolveFailures: false,
                cancellationToken)
            .ConfigureAwait(false);
        if (prepared is null)
        {
            throw new InvalidOperationException(AuthenticationFailedMessage);
        }

        // IDLE does not own the command lease. An empty Account can be
        // rebound while a keyring unlock or an OAuth refresh is outstanding.
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
            if (ToImapEndpoint(current) != prepared.Value.Endpoint)
                throw new InvalidOperationException("Account changed while starting IDLE.");
        }
        finally { _dbGate.Release(); }

        await UsingImapClientAsync(
                prepared.Value.Endpoint,
                prepared.Value.ProtocolSecret,
                client => client.WaitForMailboxChangeAsync(mailboxPath, cancellationToken),
                cancellationToken,
                ImapSessionPool.Kind.Idle)
            .ConfigureAwait(false);
    }

    private async Task ApplyRemoteSnapshotAsync(
        Guid accountId,
        IImapClient client,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, KnownRemoteMailbox> known;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            known = await _snapshotSync.LoadKnownAsync(accountId, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }

        var snapshot = await RemoteSnapshotSync.FetchAsync(client, known, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<InboxArrival> arrivals = [];
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Account may have been removed while IMAP ran outside _dbGate.
            var stillPresent = await _db.Accounts
                .AsNoTracking()
                .AnyAsync(a => a.Id == accountId, cancellationToken)
                .ConfigureAwait(false);

            if (!stillPresent)
            {
                lock (_statusGate)
                {
                    _accountStatuses.Remove(accountId);
                }

                return;
            }

            arrivals = await _snapshotSync.PersistAsync(accountId, snapshot, cancellationToken)
                .ConfigureAwait(false);
            SetStatus(accountId, AccountStatus.Idle());
        }
        finally
        {
            _dbGate.Release();
        }

        RaiseInboxArrivals(arrivals);
    }
}
