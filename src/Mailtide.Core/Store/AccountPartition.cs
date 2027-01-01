using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core.Store;

/// <summary>
/// Serializes creation of a missing blob directory with removal. Payload I/O
/// never holds this lease. Once removed, late writers cannot recreate a tree.
/// A marked lease survives process death until SQLite confirms the outcome.
/// </summary>
internal sealed class AccountPartition(string root, Guid id, FileStream lease) : IDisposable
{
    private static string LeasePath(string root, Guid id) => Path.Combine(root, $".partition-{id:N}.lock");

    public static string DirectoryPath(string root, Guid id)
    {
        var accounts = Path.Combine(root, "accounts");
        var account = Path.Combine(accounts, id.ToString("D"));
        RequireUnlinked(accounts);
        RequireUnlinked(account);
        return account;
    }

    public static void CheckRemoval(string root, Guid id)
    {
        RequireUnlinked(LeasePath(root, id));
        _ = DirectoryPath(root, id);
    }

    // Canonical names alone do not establish ownership when a local folder
    // was moved or replaced with a junction. Check from the trusted store
    // down, including the leaf, before opening or deleting any candidate.
    internal static void RequireUnlinked(string path)
    {
        var attributes = new FileInfo(path).Attributes;
        if (attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A linked file or directory cannot be used for Mailtide storage.");
    }

    internal static string BlobDirectory(string root, Guid id)
    {
        var blobs = Path.Combine(DirectoryPath(root, id), "blobs");
        RequireUnlinked(blobs);
        return blobs;
    }

    public static async Task<AccountPartition> AcquireAsync(string root, Guid id, CancellationToken ct)
    {
        var path = LeasePath(root, id);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (MailtideApp.TryAcquireLease(path) is { } stream) return new(root, id, stream);
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    public static async Task<bool> EnsureBlobsAsync(string root, Guid id, MailtideDbContext db,
        SemaphoreSlim gate, CancellationToken ct)
    {
        var path = BlobDirectory(root, id);
        if (Directory.Exists(path)) return true;

        using var partition = await AcquireAsync(root, id, ct).ConfigureAwait(false);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await db.Accounts.AnyAsync(a => a.Id == id, ct).ConfigureAwait(false)) return false;
        }
        finally { gate.Release(); }
        Directory.CreateDirectory(BlobDirectory(root, id));
        return true;
    }

    public void MarkRemoval()
    {
        lease.Position = 0;
        lease.Write(id.ToByteArray());
        lease.SetLength(16);
        lease.Flush(flushToDisk: true);
    }

    // Only the Account's own directory is eligible. An in-use file leaves
    // the durable marker intact, without undoing a committed removal.
    public void FinishRemoval(bool removed)
    {
        try
        {
            if (removed)
            {
                var directory = DirectoryPath(root, id);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            lease.SetLength(0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retry after the next startup has checked the Account table.
        }
    }

    public static async Task RecoverAsync(MailtideDbContext db, string root, CancellationToken ct)
    {
        foreach (var file in new DirectoryInfo(root).EnumerateFiles(".partition-*.lock"))
        {
            ct.ThrowIfCancellationRequested();
            if (file.Length != 16 || (file.Attributes & FileAttributes.ReparsePoint) != 0
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name).AsSpan(".partition-".Length), "N", out var account)
                || file.Name != $".partition-{account:N}.lock") continue;
            using var stream = MailtideApp.TryAcquireLease(file.FullName);
            if (stream is null || stream.Length != 16 || MailtideApp.ReadGeneration(stream) != account) continue;
            var removed = !await db.Accounts.AnyAsync(a => a.Id == account, ct).ConfigureAwait(false);
            using var partition = new AccountPartition(root, account, stream);
            partition.FinishRemoval(removed);
        }
    }

    public void Dispose() => lease.Dispose();
}
