using Mailtide.Core;
using Mailtide.Core.Imap;

namespace Mailtide.UI;

public enum BatchAction { Read, Unread, Star, Unstar, Archive }

public sealed record BatchResult(int Succeeded, int Failed, int Pending, int Cancelled, int Unconfirmed);

public sealed partial class BrowseShell
{
    // The list's current row and the reading pane remain independent of this set.
    // Freeze actual Message IDs on selection. A new reply must never silently join a batch.
    private sealed class Batch(Guid accountId, Guid mailboxId)
    {
        public Guid AccountId { get; } = accountId;
        public Guid MailboxId { get; } = mailboxId;
        public HashSet<Guid> Messages { get; } = [];
        public HashSet<Guid> Threads { get; } = [];
        // An optimistic edit may move the failed Message out of a filtered
        // listing. Only its explicit Retry command may address a hidden row.
        public HashSet<Guid> Rejected { get; set; } = [];
        public BatchAction? Retry { get; set; }
        public BatchResult? Result { get; set; }
        public CancellationTokenSource? Running { get; set; }
    }

    private Batch? _batch;

    public bool BatchActive => _batch is not null;
    public bool BatchRunning => _batch?.Running is not null;
    public BatchResult? LastBatchResult => _batch?.Result;
    public int BatchMessageCount => _batch?.Messages.Count ?? 0;
    public int BatchThreadCount => _batch?.Threads.Count ?? 0;
    public bool IsBatchSelected(Guid threadId) => _batch?.Threads.Contains(threadId) == true;
    public int BatchRetryCount => _batch is { Retry: not null } batch
        ? batch.Messages.Count + batch.Rejected.Count(id => !batch.Messages.Contains(id)) : 0;
    public BatchAction? RetryAction => BatchRetryCount > 0 ? _batch?.Retry : null;

    public bool CanBeginBatch => !ShowingUnifiedInbox && !ShowingOutbox
        && SelectedMailboxId is { } mailbox && SelectedAccountId is { } account
        && Threads.Count > 0 && !_searchPending
        && Threads.All(t => t.Latest.AccountId == account && t.Latest.MailboxId == mailbox);

    private MailboxInfo? ArchiveTarget => Mailboxes.FirstOrDefault(box =>
        box.AccountId == SelectedAccountId && box.Role == MailboxRole.Archive);

    public string? ArchiveUnavailableReason =>
        ArchiveTarget is not { } target ? "This account has no Archive mailbox." :
        target.Id == SelectedMailboxId ? "Already in Archive." :
        GetAccountStatus(target.AccountId).State != AccountSyncState.Idle ? "Sync this account before archiving." :
        null;

    public bool BeginBatch()
    {
        lock (_listingGate)
        {
            if (!CanBeginBatch) return false;
            _batch ??= new Batch(SelectedAccountId!.Value, SelectedMailboxId!.Value);
            return true;
        }
    }

    public void EndBatch()
    {
        lock (_listingGate)
        {
            _batch?.Running?.Cancel();
            _batch = null;
        }
    }

    public void CancelBatch()
    {
        lock (_listingGate) _batch?.Running?.Cancel();
    }

    public void SelectBatchThreads(IEnumerable<Guid> latestIds)
    {
        lock (_listingGate)
        {
            if (_batch is not { Running: null } batch) return;
            var selected = latestIds.ToHashSet();
            if (batch.Threads.SetEquals(selected)) return;
            batch.Retry = null;
            batch.Result = null;
            batch.Rejected = [];
            foreach (var thread in Threads)
            {
                if (selected.Contains(thread.Latest.Id))
                {
                    if (!batch.Threads.Add(thread.Latest.Id)) continue;
                    foreach (var message in thread.Messages)
                    {
                        if (InBatchScope(batch, message)) batch.Messages.Add(message.Id);
                    }
                }
                else if (batch.Threads.Remove(thread.Latest.Id))
                {
                    foreach (var message in thread.Messages) batch.Messages.Remove(message.Id);
                }
            }
            ReconcileBatch();
        }
    }

    private bool InBatchScope(Batch batch, MessageInfo message) =>
        message.AccountId == batch.AccountId && message.MailboxId == batch.MailboxId
        && (_searchHits is null || _searchHits.ContainsKey(message.Id));

    private void ReconcileBatch()
    {
        if (_batch is not { } batch) return;
        batch.Threads.Clear();
        var remaining = new HashSet<Guid>();
        foreach (var thread in Threads)
        {
            foreach (var message in thread.Messages)
            {
                if (!batch.Messages.Contains(message.Id) || !InBatchScope(batch, message)) continue;
                batch.Threads.Add(thread.Latest.Id);
                remaining.Add(message.Id);
            }
        }
        batch.Messages.IntersectWith(remaining);
    }

    private async Task RefreshRejectedBatchAsync(CancellationToken cancellationToken)
    {
        if (_batch is not { Running: null, Rejected.Count: > 0, Retry: { } action } batch) return;
        var failed = batch.Rejected;
        var active = await _app.GetFailedFlagIdsAsync(batch.AccountId, cancellationToken,
            action is BatchAction.Star or BatchAction.Unstar, batch.MailboxId, action is BatchAction.Star or BatchAction.Read)
            .ConfigureAwait(false);
        lock (_listingGate)
        {
            if (_batch != batch || batch.Running is not null || failed != batch.Rejected) return;
            batch.Messages.ExceptWith(failed.Where(id => !active.Contains(id)));
            batch.Rejected = failed.Where(active.Contains).ToHashSet();
            ReconcileBatch();
        }
    }

    public Task RetryBatchAsync(CancellationToken cancellationToken = default) =>
        RetryAction is { } action ? ApplyBatchAsync(action, true, cancellationToken) : Task.CompletedTask;

    public Task ApplyBatchAsync(BatchAction action, CancellationToken cancellationToken = default) =>
        ApplyBatchAsync(action, false, cancellationToken);

    private async Task ApplyBatchAsync(BatchAction action, bool retry, CancellationToken cancellationToken)
    {
        Batch batch;
        Guid[] ids;
        HashSet<Guid> rejected;
        Guid? archive;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_listingGate)
        {
            if (_batch is not { Running: null } selected || _searchPending) return;
            if (retry ? RetryAction != action : selected.Messages.Count == 0) return;
            if (action == BatchAction.Archive && ArchiveUnavailableReason is { } reason)
                throw new InvalidOperationException(reason);
            batch = selected;
            batch.Running = stop;
            batch.Result = null;
            archive = ArchiveTarget?.Id;
            rejected = retry ? batch.Rejected : [];
            ids = batch.Messages.Union(rejected).ToArray();
        }

        try
        {
            var outcome = await Task.Run(() => ExecuteBatchAsync(batch, ids, rejected, archive, action, stop.Token));
            lock (_listingGate)
            {
                if (_batch != batch) return;
                batch.Result = outcome.Result;
                batch.Messages.IntersectWith(outcome.Retry);
                batch.Rejected = outcome.Rejected;
                batch.Retry = action;
                ReconcileBatch();
            }

            // Do not propagate a cancelled operation token into the reconciliation read.
            await ReloadAfterSyncAsync(CancellationToken.None);
        }
        finally
        {
            lock (_listingGate) batch.Running = null;
        }
    }

    private async Task<(BatchResult Result, HashSet<Guid> Retry, HashSet<Guid> Rejected)> ExecuteBatchAsync(
        Batch batch, Guid[] ids, HashSet<Guid> previousFailures, Guid? archive, BatchAction action, CancellationToken token)
    {
        var star = action is BatchAction.Star or BatchAction.Unstar;
        var value = action is BatchAction.Read or BatchAction.Star;
        if (previousFailures.Count != 0)
        {
            var active = await _app.GetFailedFlagIdsAsync(batch.AccountId,
                star: star, mailboxId: batch.MailboxId, value: value).ConfigureAwait(false);
            ids = ids.Where(id => !previousFailures.Contains(id) || active.Contains(id)).ToArray();
        }
        var retry = new HashSet<Guid>(ids);
        HashSet<Guid> rejectedIds = [];
        var uncertain = 0;
        var failed = 0;
        var pending = 0;
        var cancelled = 0;
        var queueOnly = false;
        for (var i = 0; i < ids.Length; ++i)
        {
            var id = ids[i];
            try
            {
                token.ThrowIfCancellationRequested();
                if (action == BatchAction.Archive)
                {
                    await _app.ArchiveMessageFromMailboxAsync(
                        batch.AccountId, batch.MailboxId, id, archive!.Value, token).ConfigureAwait(false);
                }
                else
                {
                    await _app.MarkInMailboxAsync(batch.AccountId, batch.MailboxId, id, star, value,
                        token, queueOnly, rejectedOnly: previousFailures.Contains(id)).ConfigureAwait(false);
                    queueOnly = _app.GetAccountStatus(batch.AccountId).State == AccountSyncState.Error;
                }
                retry.Remove(id);
            }
            catch (MoveUnconfirmedException)
            {
                // Network loss during MOVE or failure saving a remote success must not enable blind retry.
                retry.Remove(id);
                ++uncertain;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancelled = ids.Length - i;
                break;
            }
            catch (Exception ex) when (action == BatchAction.Archive && IsConnectionFailure(ex))
            {
                // The preceding MOVE was not submitted. Keep this and the remaining
                // IDs for a manual retry without making another connection per row.
                failed += ids.Length - i;
                break;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ImapProtocolException
                or ImapAuthenticationException or TimeoutException or System.Net.Sockets.SocketException)
            {
                ++failed;
            }
        }

        if (action != BatchAction.Archive)
        {
            var queued = await _app.GetPendingFlagIdsAsync(batch.AccountId, star: star).ConfigureAwait(false);
            var rejected = await _app.GetFailedFlagIdsAsync(batch.AccountId,
                star: star, mailboxId: batch.MailboxId, value: value).ConfigureAwait(false);
            rejectedIds = ids.Where(rejected.Contains).ToHashSet();
            foreach (var id in ids)
            {
                if (retry.Contains(id)) continue;
                if (rejected.Contains(id))
                {
                    retry.Add(id);
                    ++failed;
                }
                else if (queued.Contains(id))
                {
                    ++pending;
                }
            }
        }

        var succeeded = ids.Length - failed - pending - cancelled - uncertain;
        return (new BatchResult(succeeded, failed, pending, cancelled, uncertain), retry, rejectedIds);
    }

    private static bool IsConnectionFailure(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is IOException or TimeoutException or System.Net.Sockets.SocketException
                or ImapAuthenticationException or OperationCanceledException) return true;
        }
        return false;
    }
}
