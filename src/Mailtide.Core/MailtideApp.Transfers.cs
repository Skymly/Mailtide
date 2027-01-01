using Mailtide.Core.Imap;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    // The caller holds the cross-window Account sync lease from preflight
    // through local commit. Persist the guard before a command can escape.
    private async Task<T> SendTransferAsync<T>(Guid accountId, Guid messageId, Guid destinationId,
        string remoteId, bool copy, Func<Task<T>> send, CancellationToken ct, SavedSearch? saved = null)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Connection setup and LIST can outlive the observed selection.
            // Check its revision atomically with the durable MOVE claim.
            await using var tx = saved is null ? null
                : await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (saved is not null) await CheckSearchAsync(saved, ct).ConfigureAwait(false);
            var inserted = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO TransferReviews(MessageId, AccountId, SourceMailboxId, DestinationMailboxId, IsCopy)
                SELECT Id, AccountId, MailboxId, {destinationId}, {copy}
                FROM Messages WHERE Id={messageId} AND AccountId={accountId} AND RemoteId={remoteId}
                ON CONFLICT(MessageId) DO NOTHING
                """, ct).ConfigureAwait(false);
            if (inserted != 1)
            {
                var error = new InvalidOperationException("Transfer needs reconciliation.");
                if (copy) throw new CopyUnconfirmedException(error);
                throw new MoveUnconfirmedException(error);
            }
            if (tx is not null) await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }

        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (MoveUnconfirmedException or CopyUnconfirmedException))
        {
            // The adapter distinguishes a failed preflight or explicit NO from
            // a lost reply. Only the former authorizes another immediate try.
            await _dbGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await FinishTransferLockedAsync(accountId, messageId).ConfigureAwait(false); }
            finally { _dbGate.Release(); }
            throw;
        }
    }

    private async Task FinishTransferLockedAsync(Guid accountId, Guid messageId)
    {
        var cleared = await _db.TransferReviews.Where(x => x.AccountId == accountId && x.MessageId == messageId)
            .ExecuteDeleteAsync(CancellationToken.None).ConfigureAwait(false);
        if (cleared != 1) throw new InvalidDataException("Transfer needs reconciliation.");
    }

    public async Task<bool> RequiresTransferReviewAsync(Guid accountId, IReadOnlyCollection<Guid> messageIds,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _db.TransferReviews.AnyAsync(x => x.AccountId == accountId && messageIds.Contains(x.MessageId),
                cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }
}
