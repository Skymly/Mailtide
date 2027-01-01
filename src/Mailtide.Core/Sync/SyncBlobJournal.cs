using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core.Sync;

/// <summary>
/// SQLite cannot roll files back. Persist a list of candidate blob IDs before writing
/// or dropping references. The store alone decides which IDs are live after a crash.
/// An exclusive file handle protects a batch being prepared by another process.
/// </summary>
internal sealed class SyncBlobJournal : IDisposable
{
    private readonly string _root;
    private readonly Guid _account;
    private FileStream? _stream;
    private readonly List<Guid> _created = [];
    private readonly List<Guid> _retired = [];

    public SyncBlobJournal(string root, Guid account)
    {
        _root = root;
        _account = account;
    }

    private string RelativePath(Guid id) =>
        AttachmentBlob.RelativePath(_account, id);

    public Guid Allocate()
    {
        Guid id;
        do { id = Guid.NewGuid(); }
        while (File.Exists(AttachmentBlob.ResolvePath(_root, _account, RelativePath(id))));
        _created.Add(id);
        return id;
    }

    public void Retire(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (AttachmentBlob.TryParsePath(_account, path, out var id))
                _retired.Add(id);
        }
    }

    public void Flush()
    {
        if (_created.Count == 0 && _retired.Count == 0) return;
        if (_stream is not null && _stream.Length == (_created.Count + _retired.Count) * 16L) return;
        _stream ??= new FileStream(Path.Combine(_root, $".sync-{_account:N}-{Guid.NewGuid():N}.journal"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None);
        _stream.Position = 0;
        foreach (var id in _created.Concat(_retired))
            _stream.Write(id.ToByteArray());
        _stream.Flush(flushToDisk: true);
    }

    // Own the transaction and its candidate files together. An unknown commit
    // leaves a flushed journal for the next open to reconcile against live rows.
    public async Task CommitAsync(MailtideDbContext db, SemaphoreSlim gate,
        Func<SyncBlobJournal, Task> apply, CancellationToken ct)
    {
        using (this)
        {
            bool committing = false;
            try
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await apply(this).ConfigureAwait(false);
                    await KeepLiveFilesAsync(db, ct).ConfigureAwait(false);
                    Flush();
                    ct.ThrowIfCancellationRequested();
                    committing = true;
                    await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    db.ChangeTracker.Clear();
                    gate.Release();
                }
            }
            catch
            {
                // Ambiguous commit outcome: defer to recovery rather than deleting a live blob.
                if (!committing) Finish(false);
                throw;
            }
            Finish(true);
        }
    }

    private static IQueryable<string> References(MailtideDbContext db, Guid account) =>
        db.Attachments.Where(a => a.AccountId == account).Select(a => a.BlobRelativePath)
            .Concat(db.DraftAttachments.Where(a => a.AccountId == account).Select(a => a.BlobRelativePath))
            .Concat(db.OutboxAttachments.Where(a => a.AccountId == account).Select(a => a.BlobRelativePath));

    private async Task KeepLiveFilesAsync(MailtideDbContext db, CancellationToken ct)
    {
        if (_retired.Count == 0) return;
        // A legacy copy may still reference the same blob under a different
        // row ID or path separator. Inspect all owners in the writer snapshot.
        // Limit parameters even for a cleanup page with many attachments.
        var candidates = _retired.ToHashSet();
        var live = References(db, _account);
        if (candidates.Count <= 256)
        {
            var paths = candidates.Select(RelativePath)
                .SelectMany(path => new[] { path.Replace('\\', '/'), path.Replace('/', '\\') }).ToArray();
            live = live.Where(p => paths.Contains(p));
        }
        await foreach (var path in live.AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
            if (AttachmentBlob.TryParsePath(_account, path, out var id)) candidates.Remove(id);
        _retired.RemoveAll(id => !candidates.Contains(id));
    }

    public void Finish(bool committed)
    {
        if (_stream is null) return;
        try
        {
            foreach (var id in committed ? _retired : _created)
                DeleteCandidate(id);
            var path = _stream.Name;
            Dispose();
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave the journal for startup. Never undo a confirmed database commit.
        }
    }

    private void DeleteCandidate(Guid id)
    {
        try { File.Delete(AttachmentBlob.ResolvePath(_root, _account, RelativePath(id))); }
        catch (DirectoryNotFoundException)
        {
            // A failed first write or Account removal can leave a journal
            // with no directory. Its missing candidates are already gone.
        }
    }

    public void Dispose() => _stream?.Dispose();

    public static async Task RecoverAsync(MailtideDbContext db, string root, CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFiles(root, ".sync-*.journal"))
        {
            var parts = Path.GetFileNameWithoutExtension(path).Split('-');
            if (parts.Length != 3 || !Guid.TryParseExact(parts[1], "N", out var account)
                || !Guid.TryParseExact(parts[2], "N", out var run)
                || Path.GetFileName(path) != $".sync-{account:N}-{run:N}.journal") continue;
            try
            {
                AccountPartition.RequireUnlinked(path);
                using var journal = new SyncBlobJournal(root, account);
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    // Enqueue and Edit as Draft transfer ownership atomically. Check
                    // all three tables in one SQLite snapshot, even across windows.
                    var references = References(db, account);
                    var bytes = new byte[16];
                    while (stream.Length - stream.Position >= bytes.Length)
                    {
                        stream.ReadExactly(bytes);
                        var id = new Guid(bytes);
                        var key = journal.RelativePath(id);
                        var portable = key.Replace('\\', '/');
                        var windows = key.Replace('/', '\\');
                        if (!await references.AnyAsync(p => p == portable || p == windows, ct).ConfigureAwait(false))
                            journal.DeleteCandidate(id);
                    }
                }
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or unavailable. A later open can resume recovery.
            }
        }
    }
}
