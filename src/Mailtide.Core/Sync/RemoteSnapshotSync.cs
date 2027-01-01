using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core.Sync;

/// <summary>
/// A committed (Mailbox, UIDVALIDITY, UID) is its own checkpoint. Keep only
/// headers for one Mailbox. The Account work gate serializes moves and sync,
/// while local reads and flag edits can proceed between database batches.
/// </summary>
internal sealed class RemoteSnapshotSync(MailtideDbContext db, string root, SemaphoreSlim gate)
{
    internal const int BatchSize = 192;
    private const int BodyBudget = 8 * 1024 * 1024;
    private sealed record Header(Guid Id, string RemoteId, string Subject, string From, DateTimeOffset Date,
        bool Read, bool Star, long Size);
    private sealed record Change(Header Old, RemoteMessageSummary Summary);

    public async Task RunAsync(Guid accountId, IImapClient client, Action<IReadOnlyList<InboxArrival>> notify,
        Action<MailboxProgress> progress, CancellationToken ct)
    {
        // Keep one EF connection lease across pages. With pooling disabled,
        // closing the last SQLite connection after each page forces WAL checkpoints.
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false); }
        finally { gate.Release(); }
        try
        {
            await RunWithConnectionAsync(accountId, client, notify, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await db.Database.CloseConnectionAsync().ConfigureAwait(false); }
            finally { gate.Release(); }
        }
    }

    private async Task RunWithConnectionAsync(Guid accountId, IImapClient client,
        Action<IReadOnlyList<InboxArrival>> notify, Action<MailboxProgress> progress, CancellationToken ct)
    {
        var remote = await client.ListMailboxesAsync(ct).ConfigureAwait(false);
        var paths = remote.Select(m => m.Path).ToHashSet(StringComparer.Ordinal);
        if (paths.Count != remote.Count || paths.Any(string.IsNullOrWhiteSpace))
            throw new ImapProtocolException("Invalid mailbox list.");

        var (name, existing) = await ReadAsync(async () =>
        {
            // FTS updates dirty many pages. Spread checkpoint I/O over
            // several commits (16 MiB with 4 KiB pages) for this connection.
            // Leave journal mode and synchronous durability settings intact.
            await db.Database.ExecuteSqlRawAsync("PRAGMA wal_autocheckpoint=4096", ct).ConfigureAwait(false);
            var displayName = await db.Accounts.Where(a => a.Id == accountId)
                .Select(a => a.DisplayName).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            var boxes = await db.Mailboxes.AsNoTracking().Where(b => b.AccountId == accountId)
                .ToDictionaryAsync(b => b.Path, ct).ConfigureAwait(false);
            return (displayName, boxes);
        }, ct).ConfigureAwait(false);
        if (name is null) throw new AccountRemovedException();

        foreach (var box in remote.OrderByDescending(b => b.Role == MailboxRole.Inbox))
        {
            existing.Remove(box.Path, out var local);
            await SyncMailboxAsync(accountId, name, local, box, client, notify, progress, ct).ConfigureAwait(false);
        }

        // A successful LIST has no advertised count. Before dropping an
        // entire offline mailbox (including unsent flags), corroborate a
        // disappearance with a fresh listing. Ordering is not significant.
        if (existing.Count != 0)
        {
            var confirmed = await client.ListMailboxesAsync(ct).ConfigureAwait(false);
            if (confirmed.Count != remote.Count || !remote.ToHashSet().SetEquals(confirmed))
                throw new ImapProtocolException("Mailbox list changed during sync.");
            if (client is IMailboxPresenceProbe probe)
            {
                foreach (var path in existing.Keys)
                    if (await probe.CanStillReadMailboxAsync(path, ct).ConfigureAwait(false))
                        throw new ImapProtocolException("A mailbox is missing from the server listing.");
            }
        }

        // No mailbox removal on partial LIST/FETCH, cancellation or failed body/index writes.
        foreach (var missing in existing.Values)
        {
            var ids = await ReadAsync(() => db.Messages.Where(m => m.MailboxId == missing.Id)
                .Select(m => m.Id).ToArrayAsync(ct), ct).ConfigureAwait(false);
            await DeletePagesAsync(accountId, missing.Id, ids, ct).ConfigureAwait(false);
            await CommitAsync(accountId, new(root, accountId), async _ =>
            {
                var removed = await db.Mailboxes.Where(b => b.Id == missing.Id && b.AccountId == accountId
                        && !db.Messages.Any(m => m.MailboxId == b.Id))
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                if (removed != 1) throw new InvalidDataException("Mailbox cleanup was incomplete.");
            }, ct).ConfigureAwait(false);
        }
    }

    private async Task SyncMailboxAsync(Guid accountId, string displayName, MailboxRecord? local,
        RemoteMailbox remote, IImapClient client, Action<IReadOnlyList<InboxArrival>> notify,
        Action<MailboxProgress> progress, CancellationToken ct)
    {
        var box = local ?? new MailboxRecord
        {
            Id = Guid.NewGuid(), AccountId = accountId, Name = remote.Name, Path = remote.Path,
            InitialSyncPending = true,
        };
        var remaining = local is null ? new Dictionary<string, Header>(StringComparer.Ordinal) :
            await ReadAsync(() => db.Messages.AsNoTracking().Where(m => m.MailboxId == box.Id)
                .Select(m => new Header(m.Id, m.RemoteId, m.Subject, m.FromAddress, m.ReceivedAt,
                    m.IsRead, m.IsFlagged, m.SizeBytes))
                .ToDictionaryAsync(h => h.RemoteId, ct), ct).ConfigureAwait(false);
        // The previous epoch can still be durable after the last cleanup page
        // committed. An empty cache does not mean the new import completed.
        bool newEpoch = remote.UidValidity == 0 || box.UidValidity != remote.UidValidity;
        bool invalidate = remaining.Count > 0 && newEpoch;
        bool initialize = local is null || invalidate || box.Name != remote.Name || box.Role != remote.Role
            || box.UidValidity != remote.UidValidity;
        bool announce = !box.InitialSyncPending && !newEpoch && remote.Role == MailboxRole.Inbox;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var obsolete = invalidate ? remaining.Values.Select(h => h.Id).ToArray() : [];
        if (invalidate) remaining.Clear();

        async Task InitializeAsync()
        {
            if (!initialize) return;
            if (invalidate)
            {
                // Old bodies remain available offline until the entire new epoch is
                // enumerated. Retire their UID bindings before accepting any reused UID.
                var retired = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE Messages SET RemoteId='moved:' || Id WHERE MailboxId={box.Id}", ct).ConfigureAwait(false);
                // Already detached rows keep the same RemoteId, so the UPDATE
                // trigger does not retire edits made since an interrupted import.
                await db.PendingFlags.Where(p => p.AccountId == accountId && p.MailboxId == box.Id && p.Rejected)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                if (retired != obsolete.Length || await db.PendingFlags.AnyAsync(p => p.MailboxId == box.Id, ct)
                        .ConfigureAwait(false))
                    throw new InvalidDataException("Previous mailbox identities were not retired.");
            }
            if (newEpoch) box.InitialSyncPending = true;
            box.Name = remote.Name;
            box.Role = remote.Role;
            box.UidValidity = remote.UidValidity;
            if (local is null) db.Mailboxes.Add(box);
            else db.Mailboxes.Update(box);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (!await db.Mailboxes.AnyAsync(b => b.Id == box.Id && b.AccountId == accountId
                    && b.UidValidity == remote.UidValidity && b.InitialSyncPending == box.InitialSyncPending, ct)
                    .ConfigureAwait(false))
                throw new InvalidDataException("Mailbox identity was not stored.");
            initialize = false;
        }

        await foreach (var page in client.ReadSummaryBatchesAsync(remote, BatchSize, ct).ConfigureAwait(false))
        {
            foreach (var batch in Split(page))
            {
                ct.ThrowIfCancellationRequested();
                var missing = new List<RemoteMessageSummary>();
                var changes = new List<Change>();
                foreach (var s in batch)
                {
                    if (string.IsNullOrEmpty(s.RemoteId) || !seen.Add(s.RemoteId))
                        throw new ImapProtocolException("Invalid UID listing.");
                    if (!remaining.Remove(s.RemoteId, out var old))
                        missing.Add(s);
                    else if (old.Read != s.IsRead || old.Star != s.IsFlagged || old.Subject != s.Subject
                        || old.From != s.FromAddress || !old.Date.EqualsExact(s.ReceivedAt) || old.Size != s.SizeBytes)
                        changes.Add(new Change(old, s));
                }
                if (missing.Count == 0 && changes.Count == 0 && !initialize) continue;

                var fetched = missing.Count == 0 ? [] :
                    await client.FetchBodiesAsync(remote, missing, ct).ConfigureAwait(false);
                var byId = fetched.ToDictionary(m => m.RemoteId, StringComparer.Ordinal);
                if (byId.Count != missing.Count || missing.Any(s => !byId.ContainsKey(s.RemoteId)))
                    throw new ImapProtocolException("Incomplete message batch.");

                var inserted = missing.Select(s => CreateMessage(box, s, byId[s.RemoteId])).ToList();
                using var journal = new SyncBlobJournal(root, accountId);
                var attachments = await PrepareAttachmentsAsync(journal, inserted, byId, ct).ConfigureAwait(false);
                await CommitAsync(accountId, journal, async _ =>
                {
                    await InitializeAsync().ConfigureAwait(false);
                    await ApplyChangesAsync(box, changes, ct).ConfigureAwait(false);
                    if (inserted.Count == 0) return;
                    await MessageBatchWriter.InsertAsync(db, inserted, ct).ConfigureAwait(false);
                    if (attachments.Count > 0)
                    {
                        db.Attachments.AddRange(attachments);
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        await VerifyAttachmentsAsync(accountId, attachments, ct).ConfigureAwait(false);
                    }
                }, ct).ConfigureAwait(false);

                if (announce)
                    notify(inserted.Where(m => !m.IsRead).Select(m => new InboxArrival(
                        m.Id, accountId, box.Id, m.Subject, m.FromAddress, displayName)).ToList());
                progress(new(accountId, box.Id, seen.Count, false));
            }
        }

        // Only corroborate destructive snapshots. Unchanged sync needs no extra request.
        if (obsolete.Length != 0 || remaining.Count != 0)
            await client.ConfirmManifestAsync(remote, seen, ct).ConfigureAwait(false);

        // Delete only IDs from the original local manifest, never a concurrent insert.
        await DeletePagesAsync(accountId, box.Id, obsolete.Concat(remaining.Values.Select(h => h.Id)), ct)
            .ConfigureAwait(false);
        if (initialize || box.InitialSyncPending)
        {
            await CommitAsync(accountId, new(root, accountId), async _ =>
            {
                // With an empty new epoch there was no chance of colliding
                // UIDs and all old rows have now been removed. Avoid rewriting
                // their large bodies just to assign temporary identifiers.
                if (initialize && seen.Count == 0) invalidate = false;
                await InitializeAsync().ConfigureAwait(false);
                if (box.InitialSyncPending)
                {
                    var updated = await db.Mailboxes.Where(b => b.Id == box.Id && b.AccountId == accountId)
                        .ExecuteUpdateAsync(s => s.SetProperty(b => b.InitialSyncPending, false), ct).ConfigureAwait(false);
                    if (updated != 1) throw new InvalidDataException("Initial mailbox sync was not recorded.");
                }
            }, ct).ConfigureAwait(false);
        }
        progress(new(accountId, box.Id, seen.Count, true));
    }

    // Only reached after a complete manifest. Release the database between
    // pages so cleanup of an old epoch cannot block reads or cancellation.
    private async Task DeletePagesAsync(Guid accountId, Guid mailboxId, IEnumerable<Guid> retired, CancellationToken ct)
    {
        foreach (var page in retired.Chunk(1024))
        {
            ct.ThrowIfCancellationRequested();
            // A single parameter keeps the query plan independent of the
            // page size. SQLite stores Guid keys as uppercase text.
            var packed = PackedStringList.Encode(page.Select(id => id.ToString("D").ToUpperInvariant()).ToArray());
            var ids = db.Database.SqlQuery<Guid>($"SELECT value AS Value FROM json_each({packed})");
            await CommitAsync(accountId, new(root, accountId), async journal =>
            {
                // Validate scope once inside the write transaction. A separate
                // primary-key lookup avoids rescanning the Mailbox for each page.
                var messages = db.Messages.Where(m => ids.Contains(m.Id));
                if (await messages.AnyAsync(m => m.AccountId != accountId || m.MailboxId != mailboxId, ct)
                    .ConfigureAwait(false))
                    throw new ImapProtocolException("The local Mailbox changed during sync.");
                await DeleteAsync(accountId, messages, journal, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
    }

    private static IEnumerable<List<RemoteMessageSummary>> Split(IReadOnlyList<RemoteMessageSummary> page)
    {
        var batch = new List<RemoteMessageSummary>();
        long bytes = 0;
        foreach (var summary in page)
        {
            long size = summary.SizeBytes > 0 ? summary.SizeBytes : 64 * 1024;
            if (batch.Count == BatchSize || (batch.Count != 0 && size > BodyBudget - bytes))
            {
                yield return batch;
                batch = [];
                bytes = 0;
            }
            batch.Add(summary);
            bytes += size;
        }
        if (batch.Count > 0) yield return batch;
    }

    private static MessageRecord CreateMessage(MailboxRecord box, RemoteMessageSummary s, RemoteMessage m) =>
        new()
        {
            Id = Guid.NewGuid(), AccountId = box.AccountId, MailboxId = box.Id, RemoteId = m.RemoteId,
            Subject = m.Subject, FromAddress = m.FromAddress, ReceivedAt = m.ReceivedAt,
            IsRead = s.IsRead, IsFlagged = s.IsFlagged, BodyText = m.BodyText, BodyHtml = m.BodyHtml,
            BodyFetched = m.BodyFetched || m.BodyText.Length > 0 || !string.IsNullOrEmpty(m.BodyHtml),
            PreviewText = MessagePreview.FromBody(m.BodyText, m.BodyHtml), InternetMessageId = m.InternetMessageId,
            ReferencesJson = PackedStringList.Encode(m.References), ToAddresses = PackedStringList.Encode(m.ToAddresses),
            CcAddresses = PackedStringList.Encode(m.CcAddresses), BccAddresses = PackedStringList.Encode(m.BccAddresses),
            ReplyToAddresses = PackedStringList.Encode(m.ReplyToAddresses),
            SizeBytes = m.SizeBytes != 0 ? m.SizeBytes : s.SizeBytes,
        };

    private async Task<List<AttachmentRecord>> PrepareAttachmentsAsync(SyncBlobJournal journal,
        List<MessageRecord> inserted, Dictionary<string, RemoteMessage> fetched, CancellationToken ct)
    {
        var plan = inserted.SelectMany(m => fetched[m.RemoteId].Attachments
            .Select(a => (Message: m, Part: a, Id: journal.Allocate()))).ToList();
        journal.Flush();
        var result = new List<AttachmentRecord>(plan.Count);
        try
        {
            if (plan.Count > 0 && !await AccountPartition.EnsureBlobsAsync(root, plan[0].Message.AccountId, db, gate, ct)
                    .ConfigureAwait(false))
                throw new AccountRemovedException();
            foreach (var item in plan)
                result.Add(await AttachmentBlob.StoreAsync(item.Message.AccountId, item.Message.Id, item.Part,
                    root, ct, item.Id).ConfigureAwait(false));
            return result;
        }
        catch
        {
            journal.Finish(false);
            throw;
        }
    }

    private async Task ApplyChangesAsync(MailboxRecord box, List<Change> changes, CancellationToken ct)
    {
        if (changes.Count == 0) return;
        var ids = changes.Select(c => c.Old.Id).ToArray();
        var pending = (await db.PendingFlags.AsNoTracking().Where(p => p.MailboxId == box.Id && ids.Contains(p.MessageId))
            .ToListAsync(ct).ConfigureAwait(false)).ToDictionary(p => (p.MessageId, p.Star));
        foreach (var (old, s) in changes)
        {
            bool read = pending.GetValueOrDefault((old.Id, false))?.Value ?? s.IsRead;
            bool star = pending.GetValueOrDefault((old.Id, true))?.Value ?? s.IsFlagged;
            var applied = await db.Messages.Where(m => m.Id == old.Id && m.MailboxId == box.Id
                && m.AccountId == box.AccountId && m.RemoteId == old.RemoteId).ExecuteUpdateAsync(setters => setters
                .SetProperty(m => m.IsRead, read).SetProperty(m => m.IsFlagged, star)
                .SetProperty(m => m.Subject, s.Subject).SetProperty(m => m.FromAddress, s.FromAddress)
                .SetProperty(m => m.ReceivedAt, s.ReceivedAt).SetProperty(m => m.SizeBytes, s.SizeBytes), ct)
                .ConfigureAwait(false);
            if (applied != 1) throw new InvalidDataException("Message summary was not updated.");
            if (old.Subject != s.Subject || old.From != s.FromAddress)
                await MessageSearchIndex.UpdateEnvelopeAsync(db, old.Id, s.Subject, s.FromAddress, ct).ConfigureAwait(false);
        }
    }

    internal async Task VerifyAttachmentsAsync(Guid accountId, IEnumerable<AttachmentRecord> attachments,
        CancellationToken ct)
    {
        foreach (var page in attachments.Select(a => a.Id).Chunk(256))
            if (await db.Attachments.CountAsync(a => a.AccountId == accountId && page.Contains(a.Id), ct)
                    .ConfigureAwait(false) != page.Length)
                throw new InvalidDataException("Message attachments were not stored.");
    }

    internal async Task DeleteAsync(Guid accountId, IQueryable<MessageRecord> messages, SyncBlobJournal journal, CancellationToken ct)
    {
        var ids = messages.Select(m => m.Id);
        var targets = await ids.ToArrayAsync(ct).ConfigureAwait(false);
        if (targets.Length == 0) return;
        var attachments = db.Attachments.Where(a => a.AccountId == accountId && ids.Contains(a.MessageId));
        journal.Retire(await attachments.Where(a => !a.ContentOmitted)
            .Select(a => a.BlobRelativePath).ToListAsync(ct).ConfigureAwait(false));
        await attachments.ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (await attachments.AnyAsync(ct).ConfigureAwait(false)
            || await messages.ExecuteDeleteAsync(ct).ConfigureAwait(false) != targets.Length)
            throw new InvalidDataException("Message cleanup was incomplete.");

        // Verify the rows retired by SQLite triggers as part of this same
        // transaction. After DELETE the original query can no longer find them.
        foreach (var page in targets.Chunk(1024))
        {
            var packed = PackedStringList.Encode(page.Select(id => id.ToString("D").ToUpperInvariant()).ToArray());
            if (await db.Database.SqlQuery<int>($"""
                SELECT 1 AS Value FROM json_each({packed}) AS t
                WHERE EXISTS(SELECT 1 FROM PendingFlags WHERE MessageId=t.value)
                   OR EXISTS(SELECT 1 FROM MessageSearchKeys WHERE MessageId=t.value)
                """).AnyAsync(ct).ConfigureAwait(false))
                throw new InvalidDataException("Message indexes or pending flags survived deletion.");
        }
    }

    private async Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await read().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal Task CommitAsync(Guid accountId, SyncBlobJournal journal, Func<SyncBlobJournal, Task> apply,
        CancellationToken ct) =>
        journal.CommitAsync(db, gate, async files =>
        {
            if (!await db.Accounts.AnyAsync(a => a.Id == accountId, ct).ConfigureAwait(false))
                throw new AccountRemovedException();
            await apply(files).ConfigureAwait(false);
        }, ct);

    internal sealed class AccountRemovedException : Exception;
}
