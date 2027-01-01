using Mailtide.Core.Store;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    // SemaphoreSlim orders commands in one window. An exclusive OS handle
    // coordinates separate processes and is released on process death.
    // Do not unlink a reusable lock on release, which could split ownership.
    internal static FileStream? TryAcquireLease(string path, FileOptions options = FileOptions.None)
    {
        AccountPartition.RequireUnlinked(path);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, options);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 11 or 35)
        {
            // Sharing violation on Windows, EAGAIN/EWOULDBLOCK on Unix.
            return null;
        }
    }

    // Only ever read or write while owning the exclusive handle. The marker
    // distinguishes two grants even if the provider returned identical bytes.
    // It is random, independent of any credential and never sent off device.
    internal static Guid RenewGeneration(FileStream lease)
    {
        var generation = Guid.NewGuid();
        lease.Position = 0;
        lease.Write(generation.ToByteArray());
        lease.Flush();
        return generation;
    }

    internal static Guid ReadGeneration(FileStream lease)
    {
        if (lease.Length == 0) return Guid.Empty;
        Span<byte> bytes = stackalloc byte[16];
        lease.Position = 0;
        lease.ReadExactly(bytes);
        return new Guid(bytes);
    }

    private static async Task<FileStream> AcquireStartupLeaseAsync(string directory, CancellationToken ct)
    {
        // EF's first-run HasTables / CreateTables pair precedes the versioned
        // SQLite transactions. Another process can be creating this same file.
        var path = Path.Combine(directory, ".startup.lock");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (TryAcquireLease(path) is { } lease) return lease;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(30))
                throw new IOException("Another instance is opening the Mailtide store. Retry when it finishes.");
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private FileStream? TryAcquireAccountLease(Guid accountId, string operation) =>
        TryAcquireLease(Path.Combine(_appDataDirectory, $".{operation}-{accountId:D}.lock"));

    private FileStream? TryAcquireSmtpLease(Guid accountId) => TryAcquireAccountLease(accountId, "smtp");

    private FileStream AcquireImapLease(Guid accountId) =>
        TryAcquireAccountLease(accountId, "sync")
        ?? throw new InvalidOperationException("This Account is busy in another window. Sync and retry.");

    // Local edits must not wait for IMAP. Only serialize the exact Message
    // with a MOVE that would invalidate its current identity in another window.
    private FileStream AcquireMessageLease(Guid messageId) =>
        TryAcquireLease(Path.Combine(_appDataDirectory, $".move-{messageId:N}.lock"), FileOptions.DeleteOnClose)
        ?? throw new InvalidOperationException("This Message is changing in another window. Refresh and retry.");
}
