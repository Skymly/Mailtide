using System.Threading.Channels;
using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public readonly record struct FlagSyncSummary(int Pending, int Failed);

public readonly record struct PendingFlagInfo(Guid MessageId, Guid Generation, bool Rejected);

public sealed partial class MailtideApp
{
    private static readonly AccountStatus FlagRefused =
        AccountStatus.Error("Mailbox rejected flags. Check permissions and sync again.");
    private static readonly AccountStatus FlagMailboxChanged =
        AccountStatus.Error("Mailbox identity changed. Sync before retrying flags.");

    // Wake-ups are hints only. PendingFlags remains the source of truth after
    // cancellation, backgrounding or a crash. A full sync also drains this queue.
    private readonly Channel<Guid> _flagWakeups = Channel.CreateUnbounded<Guid>();
    private readonly Dictionary<Guid, bool> _queuedFlagAccounts = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> _retryFlagsAfter = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> _relocations = new();

    public Task MarkReadAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        SetFlagAsync(accountId, messageId, false, true, false, cancellationToken);

    public Task MarkUnreadAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        SetFlagAsync(accountId, messageId, false, false, false, cancellationToken);

    public Task MarkFlaggedAsync(Guid accountId, Guid messageId, bool flagged, CancellationToken cancellationToken = default) =>
        SetFlagAsync(accountId, messageId, true, flagged, false, cancellationToken);

    public Task MarkReadLocallyAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken = default) =>
        SetFlagAsync(accountId, messageId, false, true, true, cancellationToken);

    public async Task<FlagSyncSummary> GetFlagSyncSummaryAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rows = await _db.PendingFlags.Where(x => x.AccountId == accountId)
                .GroupBy(x => x.Rejected).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken).ConfigureAwait(false);
            return new(rows.GetValueOrDefault(false), rows.GetValueOrDefault(true));
        }
        finally { _dbGate.Release(); }
    }

    public async Task<IReadOnlySet<Guid>> GetPendingFlagIdsAsync(Guid accountId,
        CancellationToken cancellationToken = default, bool? star = null)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _db.PendingFlags.Where(x => x.AccountId == accountId && (star == null || x.Star == star))
                .Select(x => x.MessageId).ToHashSetAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }

    public async Task<IReadOnlySet<Guid>> GetFailedFlagIdsAsync(Guid accountId,
        CancellationToken cancellationToken = default, bool? star = null, Guid? mailboxId = null, bool? value = null)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _db.PendingFlags.Where(x => x.AccountId == accountId && x.Rejected
                    && (star == null || x.Star == star) && (mailboxId == null || x.MailboxId == mailboxId)
                    && (value == null || x.Value == value))
                .Select(x => x.MessageId).ToHashSetAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }

    public Task MarkInMailboxAsync(Guid accountId, Guid mailboxId, Guid messageId, bool star, bool value,
        CancellationToken ct = default, bool localOnly = false, bool rejectedOnly = false) =>
        SetFlagAsync(accountId, messageId, star, value, localOnly, ct, mailboxId, rejectedOnly);

    public async Task<IReadOnlyList<PendingFlagInfo>> ListMatchingFlagsAsync(Guid accountId, Guid mailboxId,
        bool star, bool value, CancellationToken ct = default)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _db.PendingFlags.Where(p => p.AccountId == accountId && p.MailboxId == mailboxId
                    && p.Star == star && p.Value == value)
                .Select(p => new PendingFlagInfo(p.MessageId, p.Id, p.Rejected))
                .ToListAsync(ct).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }

    /// <summary>Returns null if out of scope, an empty ID for a no-op, otherwise the generation written.</summary>
    public Task<Guid?> MarkMatchingMessageAsync(MailboxInfo source, Guid messageId, string query,
        bool star, bool value, CancellationToken ct, bool localOnly, Guid? rejectedGeneration, SavedSearch? saved = null) =>
        SetFlagAsync(source.AccountId, messageId, star, value, localOnly, ct, source.Id,
            rejectedGeneration.HasValue, source, query, rejectedGeneration, saved);

    private async Task<Guid?> SetFlagAsync(Guid accountId, Guid messageId, bool star, bool value,
        bool localOnly, CancellationToken ct, Guid? expectedMailboxId = null, bool rejectedOnly = false,
        MailboxInfo? source = null, string query = "", Guid? rejectedGeneration = null, SavedSearch? saved = null)
    {
        Guid generation;
        // MOVE can replace the UID. Never wait behind it while holding the
        // database lock. Re-read the target (including the expected Mailbox)
        // after the move either commits or fails.
        while (true)
        {
            await _dbGate.WaitAsync(ct).ConfigureAwait(false);
            if (!_relocations.TryGetValue(messageId, out var move)) break;
            _dbGate.Release();
            await move.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            using var editing = AcquireMessageLease(messageId);
            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var message = await _db.Messages.AsNoTracking()
                .Where(m => m.AccountId == accountId && m.Id == messageId)
                .Select(m => new { m.MailboxId, m.RemoteId, m.IsRead, m.IsFlagged })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (source != null)
            {
                if (message == null || message.MailboxId != source.Id) return null;
                if (saved is not null) await CheckBatchSearchAsync(saved, source, ct).ConfigureAwait(false);
                // A rejected local read/star may itself have hidden a row. Its
                // exact generation replaces the filter for explicit Retry only.
                if (!rejectedOnly && !await MatchesBatchAsync(source, messageId, query, ct).ConfigureAwait(false))
                    return null;
            }
            if (message == null) throw new InvalidOperationException("Message no longer exists.");
            if (expectedMailboxId.HasValue && expectedMailboxId != message.MailboxId)
                throw new InvalidOperationException("Message moved. Sync and refresh the Mailbox before retrying.");
            bool unchanged = (star ? message.IsFlagged : message.IsRead) == value;
            // A retry can outlive its filtered row. Never replace a newer edit
            // or re-create an intent already acknowledged by a background sync.
            if (rejectedOnly && !unchanged) return null;
            // Redisplaying a read Message is not a new edit or an explicit retry.
            if (unchanged && localOnly && !rejectedOnly) return Guid.Empty;
            if (unchanged && !await _db.PendingFlags.AnyAsync(p => p.MessageId == messageId && p.Star == star
                    && (!rejectedOnly || (p.Rejected && p.Value == value && p.MailboxId == message.MailboxId
                        && (!rejectedGeneration.HasValue || p.Id == rejectedGeneration))), ct)
                .ConfigureAwait(false))
                return rejectedOnly ? null : Guid.Empty;

            var mailbox = await RequireMailboxAsync(accountId, message.MailboxId, ct).ConfigureAwait(false);
            CheckObservedMailbox(mailbox, source);
            if (star)
                await _db.Messages.Where(m => m.Id == messageId).ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.IsFlagged, value), ct).ConfigureAwait(false);
            else
                await _db.Messages.Where(m => m.Id == messageId).ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.IsRead, value), ct).ConfigureAwait(false);

            generation = Guid.NewGuid();
            bool unsafeMapping = mailbox.UidValidity == 0 || IsLocalMovedRemoteId(message.RemoteId);
            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO PendingFlags(Id,MessageId,AccountId,MailboxId,UidValidity,RemoteId,Star,Value,Rejected,RetryAfter)
                VALUES({generation},{messageId},{accountId},{mailbox.Id},{mailbox.UidValidity},{message.RemoteId},
                    {star},{value},{unsafeMapping},0)
                ON CONFLICT(MessageId,Star) DO UPDATE SET
                    Id=excluded.Id, Value=excluded.Value, Rejected=excluded.Rejected, RetryAfter=0
                """, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            if (unsafeMapping) return generation;
            var status = GetAccountStatus(accountId);
            if ((ReferenceEquals(status, FlagRefused) || ReferenceEquals(status, FlagMailboxChanged))
                && !await _db.PendingFlags.AnyAsync(p => p.AccountId == accountId && p.Rejected, CancellationToken.None)
                    .ConfigureAwait(false))
            {
                lock (_statusGate)
                {
                    if (ReferenceEquals(_accountStatuses.GetValueOrDefault(accountId), status))
                        _accountStatuses[accountId] = AccountStatus.Idle();
                }
            }
        }
        finally
        {
            _db.ChangeTracker.Clear();
            _dbGate.Release();
        }

        if (localOnly)
        {
            lock (_queuedFlagAccounts)
            {
                if (_queuedFlagAccounts.TryAdd(accountId, true))
                    _flagWakeups.Writer.TryWrite(accountId);
                else
                    _queuedFlagAccounts[accountId] = true;
            }
        }
        else
        {
            try
            {
                await SubmitFlagsAsync(accountId, generation, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (expectedMailboxId.HasValue && ct.IsCancellationRequested)
            {
                // The batch's local edit has already committed. Its caller reads
                // PendingFlags for this Message before reporting the cancelled tail.
            }
        }
        return generation;
    }

    private async Task RunFlagWorkerAsync(CancellationToken ct)
    {
        // A stalled STORE must not hold up other Accounts. At most one
        // queued or running entry per Account, even during a bulk mark.
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 };
        await Parallel.ForEachAsync(_flagWakeups.Reader.ReadAllAsync(ct), options, async (account, token) =>
        {
            lock (_queuedFlagAccounts) _queuedFlagAccounts[account] = false;
            try
            {
                if (_retryFlagsAfter.GetValueOrDefault(account) <= Environment.TickCount64
                    && await SubmitFlagsAsync(account, null, token).ConfigureAwait(false))
                    AccountWorkCompleted?.Invoke(this, account);
            }
            finally
            {
                lock (_queuedFlagAccounts)
                {
                    if (_queuedFlagAccounts[account]) _flagWakeups.Writer.TryWrite(account);
                    else _queuedFlagAccounts.Remove(account);
                }
            }
        }).ConfigureAwait(false);
    }

    private async Task<bool> SubmitFlagsAsync(Guid accountId, Guid? generation, CancellationToken ct)
    {
        var gate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, ct);
        ct = lifetime.Token;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = TryAcquireAccountLease(accountId, "sync");
            if (lease is null)
            {
                // A different window may still be awaiting an older STORE.
                // The new intent is already durable and will be drained on sync.
                return false;
            }
            if (generation is null)
            {
                if (GetAccountStatus(accountId).RequiresSignIn) return false;
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await _dbGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!await _db.PendingFlags.AnyAsync(p => p.AccountId == accountId && !p.Rejected && p.RetryAfter <= now, ct)
                            .ConfigureAwait(false)) return false;
                }
                finally { _dbGate.Release(); }
            }
            var prepared = await TryPrepareImapAsync(accountId, true, true, true, ct).ConfigureAwait(false);
            if (prepared is null)
            {
                if (!GetAccountStatus(accountId).RequiresSignIn)
                    await BackOffFlagsAsync(accountId, ct).ConfigureAwait(false);
                return true;
            }
            await UsingImapClientAsync(prepared.Value.Endpoint, prepared.Value.ProtocolSecret,
                client => DrainFlagsAsync(client, accountId, null, manual: generation.HasValue, ct, generation), ct)
                .ConfigureAwait(false);
            _retryFlagsAfter.TryRemove(accountId, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            SetStatus(accountId, MapSyncError(ex));
            if (ex is not ImapAuthenticationException)
                await BackOffFlagsAsync(accountId, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
        return true;
    }

    private async Task BackOffFlagsAsync(Guid accountId, CancellationToken ct)
    {
        // Failure may precede STORE (DNS, Connect or OAuth). Bound even newly
        // queued automatic reads until the next scheduled or explicit sync.
        _retryFlagsAfter[accountId] = Environment.TickCount64 + 30_000;
        long retry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30;
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _db.PendingFlags.Where(p => p.AccountId == accountId && !p.Rejected)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.RetryAfter, retry), ct).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }

    // Caller owns AccountWorkGate. Local intent changes can still commit while
    // STORE is in flight. Validate both identity and generation before each send.
    private async Task DrainFlagsAsync(IImapClient client, Guid accountId, Guid? messageId, bool manual,
        CancellationToken ct, Guid? generation = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        List<Guid> ids;
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A direct edit or targeted retry cannot authorize another kind
            // of flag, or a generation that superseded the one just written.
            ids = generation is { } selected ? [selected] : await _db.PendingFlags
                .Where(p => p.AccountId == accountId && (!messageId.HasValue || p.MessageId == messageId)
                    && (manual || (!p.Rejected && p.RetryAfter <= now)))
                .Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }

        foreach (var id in ids)
        {
            PendingFlag intent;
            string path;
            await _dbGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var entry = await (from p in _db.PendingFlags.AsNoTracking()
                                   join b in _db.Mailboxes on p.MailboxId equals b.Id
                                   join m in _db.Messages on p.MessageId equals m.Id
                                   where p.Id == id && p.AccountId == accountId && b.AccountId == accountId && m.AccountId == accountId
                                      && p.MailboxId == m.MailboxId && p.RemoteId == m.RemoteId
                                      && p.UidValidity == b.UidValidity && p.UidValidity != 0
                                   select new { Intent = p, b.Path }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (entry is null || IsLocalMovedRemoteId(entry.Intent.RemoteId)) continue;
                intent = entry.Intent;
                path = entry.Path;
            }
            finally { _dbGate.Release(); }

            try
            {
                await client.StoreFlagAsync(path, intent.UidValidity, intent.RemoteId, intent.Star, intent.Value, ct)
                    .ConfigureAwait(false);
            }
            catch (FlagRejectedException ex)
            {
                await SetFlagFailureAsync(accountId, id, ex.IdentityChanged ? FlagMailboxChanged : FlagRefused)
                    .ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (ex is not ImapAuthenticationException
                && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                await SetFlagFailureAsync(accountId, id, null).ConfigureAwait(false);
                throw;
            }

            await _dbGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await _db.PendingFlags.Where(p => p.Id == id)
                    .ExecuteDeleteAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally { _dbGate.Release(); }
        }
    }

    private async Task SetFlagFailureAsync(Guid accountId, Guid id, AccountStatus? reason)
    {
        bool rejected = reason is not null;
        long retry = rejected ? 0 : DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30;
        await _dbGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var changed = await _db.PendingFlags.Where(p => p.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Rejected, rejected)
                    .SetProperty(p => p.RetryAfter, retry), CancellationToken.None).ConfigureAwait(false);
            // A later edit can replace the generation while STORE is in flight.
            if (reason is not null && changed == 1)
                SetStatus(accountId, reason);
        }
        finally { _dbGate.Release(); }
    }
}
