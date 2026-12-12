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
        var id = Guid.NewGuid();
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

    public void Finish(bool committed)
    {
        if (_stream is null) return;
        try
        {
            foreach (var id in committed ? _retired : _created)
                File.Delete(Path.Combine(_root, RelativePath(id)));
            var path = _stream.Name;
            Dispose();
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave the journal for startup. Never undo a confirmed database commit.
        }
    }

    public void Dispose() => _stream?.Dispose();

    public static async Task RecoverAsync(MailtideDbContext db, string root, CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFiles(root, ".sync-*.journal"))
        {
            var parts = Path.GetFileNameWithoutExtension(path).Split('-');
            if (parts.Length != 3 || !Guid.TryParseExact(parts[1], "N", out var account)
                || !Guid.TryParseExact(parts[2], "N", out _)) continue;
            try
            {
                using var journal = new SyncBlobJournal(root, account);
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    // Enqueue and Edit as Draft transfer ownership atomically. Check
                    // all three tables in one SQLite snapshot, even across windows.
                    var references = db.Attachments.Where(a => a.AccountId == account).Select(a => a.BlobRelativePath)
                        .Concat(db.DraftAttachments.Where(a => a.AccountId == account).Select(a => a.BlobRelativePath))
                        .Concat(db.OutboxAttachments.Where(a => a.AccountId == account).Select(a => a.BlobRelativePath));
                    var bytes = new byte[16];
                    while (stream.Length - stream.Position >= bytes.Length)
                    {
                        stream.ReadExactly(bytes);
                        var key = journal.RelativePath(new Guid(bytes));
                        var portable = key.Replace('\\', '/');
                        var windows = key.Replace('/', '\\');
                        if (!await references.AnyAsync(p => p == portable || p == windows, ct).ConfigureAwait(false))
                            File.Delete(Path.Combine(root, key));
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
