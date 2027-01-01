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
                        async client =>
                        {
                            await ApplyRemoteSnapshotAsync(accountId, client, cancellationToken).ConfigureAwait(false);
                            await DrainFlagsAsync(client, accountId, null, manual, cancellationToken).ConfigureAwait(false);
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (RemoteSnapshotSync.AccountRemovedException)
            {
                ClearAccountStatus(accountId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ClearTrackerAsync(CancellationToken.None).ConfigureAwait(false);
                SetStatus(accountId, AccountStatus.Idle());
                throw;
            }
            catch (Exception ex)
            {
                await ClearTrackerAsync(CancellationToken.None).ConfigureAwait(false);
                // Retirement can interrupt authentication before the first
                // snapshot write. Do not recreate a removed Account's status.
                if (ex is OperationCanceledException
                    && await ReadAccountSnapshotAsync(accountId, CancellationToken.None).ConfigureAwait(false) is null)
                    ClearAccountStatus(accountId);
                else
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

        await UsingImapClientAsync(
                prepared.Value.Endpoint,
                prepared.Value.ProtocolSecret,
                (client, lifetime) => client.WaitForMailboxChangeAsync(mailboxPath, lifetime),
                cancellationToken,
                ImapSessionPool.Kind.Idle)
            .ConfigureAwait(false);
    }

    public event EventHandler<MailboxProgress>? SyncProgress;

    private async Task ApplyRemoteSnapshotAsync(Guid accountId, IImapClient client, CancellationToken cancellationToken)
    {
        await _snapshotSync.RunAsync(accountId, client, RaiseInboxArrivals,
            progress => SyncProgress?.Invoke(this, progress), cancellationToken).ConfigureAwait(false);
        // Only a complete account snapshot has reconciled both sides of a
        // transfer. The Account lease excludes transfers from other windows.
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _db.TransferReviews.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
        SetStatus(accountId, AccountStatus.Idle());
    }
}

public sealed record MailboxProgress(Guid AccountId, Guid MailboxId, int Processed, bool Complete);
