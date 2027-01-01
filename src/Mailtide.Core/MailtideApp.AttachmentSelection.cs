using System.Buffers;
using System.Security.Cryptography;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    internal async Task<IReadOnlyList<DraftAttachmentInfo>> AddSelectedAttachmentsAsync(Guid accountId, Guid draftId,
        DraftAttachmentSource[] files, Func<bool>? stillSelected, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        ct = stop.Token;
        ct.ThrowIfCancellationRequested();
        if (files.Length == 0) return [];
        foreach (var file in files)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(file.FileName);
            ArgumentException.ThrowIfNullOrWhiteSpace(file.ContentType);
            ArgumentNullException.ThrowIfNull(file.Open);
        }
        Task<bool> ExistsAsync() => _db.Drafts.AsNoTracking()
            .AnyAsync(d => d.AccountId == accountId && d.Id == draftId, ct);
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await ExistsAsync().ConfigureAwait(false))
                throw new InvalidOperationException("Draft no longer exists.");
            if (!_pendingDraftAttachments.TryAdd(draftId, 0))
                throw new InvalidOperationException("Wait for the current attachment selection to finish.");
        }
        finally { _dbGate.Release(); }

        using var journal = new SyncBlobJournal(_appDataDirectory, accountId);
        try
        {
            var group = files.Select(file =>
            {
                var id = journal.Allocate();
                return new DraftAttachmentRecord
                {
                    Id = id, DraftId = draftId, AccountId = accountId,
                    FileName = file.FileName, ContentType = AttachmentContentType.Resolve(file.FileName, file.ContentType),
                    BlobRelativePath = BlobRelativePath(accountId, id),
                };
            }).ToArray();
            journal.Flush();
            try
            {
                for (int i = 0; i < group.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (stillSelected?.Invoke() == false)
                    {
                        group = group[..i];
                        break;
                    }
                    await using var input = await files[i].Open(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!await AccountPartition.EnsureBlobsAsync(_appDataDirectory, accountId, _db, _dbGate, ct)
                        .ConfigureAwait(false))
                        throw new InvalidOperationException("The Account was removed.");
                    var path = StoredBlobPath(accountId, group[i].BlobRelativePath);
                    group[i].ContentSha256 = await StoreSelectionAsync(input, path, ct).ConfigureAwait(false);
                    if (stillSelected?.Invoke() == false)
                    {
                        journal.Retire([group[i].BlobRelativePath]);
                        group = group[..i];
                        break;
                    }
                }
            }
            catch
            {
                journal.Finish(false);
                throw;
            }

            await journal.CommitAsync(_db, _dbGate, async _ =>
            {
                if (!await ExistsAsync().ConfigureAwait(false))
                    throw new InvalidOperationException("Draft no longer exists.");
                _db.DraftAttachments.AddRange(group);
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            return group.Select(ToDraftAttachmentInfo).ToArray();
        }
        finally
        {
            // A platform picker can return after shutdown has already closed SQLite.
            _pendingDraftAttachments.TryRemove(draftId, out _);
        }
    }

    private static async Task<string> StoreSelectionAsync(Stream input, string path, CancellationToken ct)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false) is > 0 and var count)
            {
                digest.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
            return Convert.ToHexString(digest.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
