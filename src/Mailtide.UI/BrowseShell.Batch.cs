using Mailtide.Core;
using Mailtide.Core.Imap;

namespace Mailtide.UI;

public enum BatchAction { Read, Unread, Star, Unstar, Archive }

public sealed record BatchResult(int Succeeded, int Failed, int Pending, int Cancelled, int Unconfirmed)
{
    public int Skipped { get; init; }

    internal string Summary(bool revoked = false) =>
        $"{Succeeded} succeeded · {Failed} failed · {Pending} pending sync"
        + (Skipped > 0 ? $" · {Skipped} " + (revoked ? "skipped" : "no longer match") : "")
        + (Cancelled > 0 ? $" · {Cancelled} cancelled" : "")
        + (Unconfirmed > 0 ? $" · {Unconfirmed} unconfirmed. Sync and check both mailboxes." : "")
        + (Failed > 0 ? ". Check the connection and sync before retrying." : "");
}

public sealed partial class BrowseShell
{
    // The list's current row and the reading pane remain independent of this set.
    // Freeze actual Message IDs on selection. A new reply must never silently join a batch.
    private sealed class Batch(MailboxInfo source, string query, SavedSearch? saved)
    {
        public MailboxInfo Source { get; } = source;
        public string Query { get; } = query;
        public SavedSearch? Saved { get; } = saved;
        public MailboxInfo? Archive { get; set; }
        public Guid AccountId => Source.AccountId;
        public Guid MailboxId => Source.Id;
        public HashSet<Guid> Messages { get; } = [];
        public HashSet<Guid> Threads { get; } = [];
        public int Excluded { get; set; }
        public string? SingleSubject { get; set; }
        // An optimistic edit may move the failed Message out of a filtered
        // listing. Only its explicit Retry command may address a hidden row.
        public Dictionary<Guid, Guid> Rejected { get; set; } = [];
        public BatchAction? Retry { get; set; }
        public BatchResult? Result { get; set; }
        public CancellationTokenSource? Running { get; set; }
    }

    private Batch? _batch;

    public bool BatchActive => _batch is not null;
    public bool BatchRunning => _batch?.Running is not null;
    public BatchResult? LastBatchResult => _batch?.Result;
    public int BatchMessageCount => _batch?.Messages.Count ?? 0;
    internal string? BatchSelectionNotice
    {
        get
        {
            if (_batch is not { Excluded: > 0 } batch) return null;
            var count = batch.Excluded == 1 ? "1 other match excluded" : $"{batch.Excluded} other matches excluded";
            if (batch.Messages.Count != 1) return count;
            var subject = MailShellFormatting.Subject(batch.SingleSubject).ReplaceLineEndings(" ");
            if (subject.Length > 36)
                subject = subject[..(char.IsHighSurrogate(subject[35]) ? 35 : 36)] + "…";
            return $"Selected “{subject}”\n{count}";
        }
    }

    public int BatchThreadCount => _batch?.Threads.Count ?? 0;
    public bool IsBatchSelected(Guid threadId) => _batch?.Threads.Contains(threadId) == true;
    public int BatchRetryCount => _batch is { Retry: not null } batch
        ? batch.Messages.Count + batch.Rejected.Keys.Count(id => !batch.Messages.Contains(id)) : 0;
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
            _batch ??= new Batch(ObservedMailbox(SelectedAccountId!.Value, SelectedMailboxId!.Value), BatchQuery, ActiveSavedSearch);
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
            batch.Archive = null;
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
        batch.Excluded = 0;
        batch.SingleSubject = null;
        foreach (var thread in Threads)
        {
            var selected = 0;
            var matches = 0;
            foreach (var message in thread.Messages)
            {
                if (!InBatchScope(batch, message)) continue;
                ++matches;
                if (!batch.Messages.Contains(message.Id)) continue;
                ++selected;
                remaining.Add(message.Id);
                batch.SingleSubject = message.Subject;
            }
            if (selected == 0) continue;
            batch.Threads.Add(thread.Latest.Id);
            batch.Excluded += matches - selected;
        }
        batch.Messages.IntersectWith(remaining);
    }

    private async Task RefreshRejectedBatchAsync(CancellationToken cancellationToken)
    {
        bool Current(MailboxInfo observed) => AllMailboxes.Any(m => m.Id == observed.Id
            && m.AccountId == observed.AccountId && m.Path == observed.Path
            && m.Role == observed.Role && m.UidValidity == observed.UidValidity);
        lock (_listingGate)
        {
            if (_batch is not { } current) return;
            if (!Current(current.Source))
            {
                EndBatch();
                return;
            }
            if (current.Archive != null && !Current(current.Archive))
            {
                current.Messages.Clear();
                current.Threads.Clear();
                current.Rejected.Clear();
                current.Archive = null;
                current.Retry = null;
            }
        }
        if (_batch is not { Running: null, Rejected.Count: > 0, Retry: { } action } batch) return;
        var failed = batch.Rejected;
        var changes = await _app.ListMatchingFlagsAsync(batch.AccountId, batch.MailboxId,
            action is BatchAction.Star or BatchAction.Unstar, action is BatchAction.Star or BatchAction.Read,
            cancellationToken).ConfigureAwait(false);
        lock (_listingGate)
        {
            if (_batch != batch || batch.Running is not null || failed != batch.Rejected) return;
            batch.Rejected = changes.Where(x => x.Rejected && failed.GetValueOrDefault(x.MessageId) == x.Generation)
                .ToDictionary(x => x.MessageId, x => x.Generation);
            batch.Messages.ExceptWith(failed.Keys.Except(batch.Rejected.Keys));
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
        Dictionary<Guid, Guid> rejected;
        MailboxInfo? archive;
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
            archive = action == BatchAction.Archive ? batch.Archive ?? ArchiveTarget : null;
            batch.Archive = archive;
            rejected = retry ? batch.Rejected : [];
            ids = batch.Messages.Union(rejected.Keys).ToArray();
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

    private async Task<(BatchResult Result, HashSet<Guid> Retry, Dictionary<Guid, Guid> Rejected)> ExecuteBatchAsync(
        Batch batch, Guid[] ids, Dictionary<Guid, Guid> previousFailures, MailboxInfo? archive, BatchAction action, CancellationToken token)
    {
        var star = action is BatchAction.Star or BatchAction.Unstar;
        var value = action is BatchAction.Read or BatchAction.Star;
        var retry = new HashSet<Guid>(ids);
        Dictionary<Guid, Guid> submitted = [];
        Dictionary<Guid, Guid> rejectedIds = [];
        var skipped = 0;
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
                    if (!await _app.ArchiveMatchingMessageAsync(batch.Source, id, archive!, batch.Query, token, batch.Saved)
                            .ConfigureAwait(false))
                        ++skipped;
                }
                else
                {
                    var generation = await _app.MarkMatchingMessageAsync(batch.Source, id, batch.Query,
                        star, value, token, queueOnly, previousFailures.TryGetValue(id, out var prior) ? prior : null, batch.Saved)
                        .ConfigureAwait(false);
                    if (!generation.HasValue) ++skipped;
                    else if (generation != Guid.Empty) submitted[id] = generation.Value;
                    queueOnly = _app.GetAccountStatus(batch.AccountId).State == AccountSyncState.Error;
                }
                retry.Remove(id);
            }
            catch (SavedSearchUnavailableException)
            {
                // Already submitted changes remain real. Never carry the
                // remaining selection or retries into another revision.
                skipped += ids.Length - i;
                retry.Clear();
                break;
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
            var changes = await _app.ListMatchingFlagsAsync(batch.AccountId, batch.MailboxId, star, value)
                .ConfigureAwait(false);
            foreach (var change in changes)
            {
                var id = change.MessageId;
                if (retry.Contains(id))
                {
                    // Preserve hidden, explicitly rejected rows in a cancelled tail.
                    if (change.Rejected && previousFailures.GetValueOrDefault(id) == change.Generation)
                        rejectedIds[id] = change.Generation;
                    continue;
                }
                if (submitted.GetValueOrDefault(id) != change.Generation) continue;
                if (change.Rejected)
                {
                    rejectedIds[id] = change.Generation;
                    retry.Add(id);
                    ++failed;
                }
                else ++pending;
            }
        }

        var succeeded = ids.Length - failed - pending - cancelled - uncertain - skipped;
        return (new BatchResult(succeeded, failed, pending, cancelled, uncertain) { Skipped = skipped }, retry, rejectedIds);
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
