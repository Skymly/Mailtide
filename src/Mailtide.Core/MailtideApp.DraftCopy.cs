using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    /// <summary>
    /// Copy exactly the reviewed attachments. The optional resolver returns a
    /// newly opened stream for a file explicitly reselected by the user, or
    /// null to use the original. This method owns every returned stream.
    /// </summary>
    public async Task<DraftSnapshot> SaveDraftCopyAsync(DraftCopyRequest request,
        Func<DraftAttachmentInfo, CancellationToken, Task<Stream?>>? reselected = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await request.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (request.Attempt is { } prior)
                return await ReadCopyOutcomeAsync(prior, cancellationToken).ConfigureAwait(false) ?? throw DraftChanged();
            return await MakeDraftCopyAsync(request, reselected, cancellationToken).ConfigureAwait(false);
        }
        finally { request.Gate.Release(); }
    }

    private async Task<DraftSnapshot?> ReadCopyOutcomeAsync(DraftSnapshot expected, CancellationToken ct)
    {
        DraftSnapshot? persisted;
        try
        {
            persisted = await ReviewDraftAsync(expected.Draft.AccountId, expected.Draft.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new DraftCopyCheckException(ex);
        }
        if (persisted is null) return null;
        if (!persisted.FilesIntact || !expected.Draft.SameRevision(persisted.Draft)
            || !expected.Attachments.OrderBy(a => a.Id).SequenceEqual(persisted.Attachments.OrderBy(a => a.Id)))
            throw DraftChanged();
        return persisted;
    }

    private async Task<DraftSnapshot> MakeDraftCopyAsync(DraftCopyRequest request,
        Func<DraftAttachmentInfo, CancellationToken, Task<Stream?>>? reselected, CancellationToken cancellationToken)
    {
        var account = request.AccountId;
        var record = NewDraftRecord(request.Id, account, request.Content, DateTimeOffset.UtcNow);
        record.InReplyTo = request.InReplyTo;
        record.ReferencesJson = PackedStringList.Encode(request.References);

        Dictionary<Guid, DraftAttachmentRecord> sources;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RequireAccountExistsAsync(account, cancellationToken).ConfigureAwait(false);
            sources = await _db.DraftAttachments.AsNoTracking()
                .Where(a => a.AccountId == account && a.DraftId == request.SourceId)
                .ToDictionaryAsync(a => a.Id, cancellationToken).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }

        using var journal = new SyncBlobJournal(_appDataDirectory, account);
        var files = new List<DraftAttachmentRecord>(request.Files.Count);
        var plan = request.Files.Select(file => (File: file, Id: journal.Allocate())).ToArray();
        journal.Flush();
        try
        {
            foreach (var (file, id) in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.ContentSha256 is null) throw new DraftCopyFileException(file);
                await using var input = await OpenOriginalAsync(file).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await WriteDraftAttachmentAsync(record, id, file.FileName, file.ContentType,
                    output => input.CopyToAsync(output, cancellationToken), files, cancellationToken, file.ContentId).ConfigureAwait(false);
                if (files[^1].ContentSha256 != file.ContentSha256) throw new DraftCopyFileException(file);
            }
        }
        catch
        {
            journal.Finish(false);
            throw;
        }

        try
        {
            await journal.CommitAsync(_db, _dbGate, async _ =>
            {
                await RequireAccountExistsAsync(account, cancellationToken).ConfigureAwait(false);
                _db.Drafts.Add(record);
                _db.DraftAttachments.AddRange(files);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                request.Attempt = new DraftSnapshot(ToDraftInfo(record), files.Select(ToDraftAttachmentInfo).ToArray(), true);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch when (request.Attempt is not null)
        {
            // SQLite may have committed before the error reached us. Do not
            // trust tracked rows, repeat the insert, or delete candidate files.
            var stored = await ReadCopyOutcomeAsync(request.Attempt, CancellationToken.None).ConfigureAwait(false);
            if (stored is null) throw;
            return stored;
        }
        return new DraftSnapshot(ToDraftInfo(record), files.Select(ToDraftAttachmentInfo).ToArray(), true);

        async Task<Stream> OpenOriginalAsync(DraftAttachmentInfo file)
        {
            try
            {
                if (reselected is not null
                    && await reselected(file, cancellationToken).ConfigureAwait(false) is { } replacement)
                    return replacement;
                if (!sources.TryGetValue(file.Id, out var original)
                    || original.ContentId != file.ContentId
                    || original.FileName != file.FileName || original.ContentType != file.ContentType
                    || original.ContentSha256 is not null && original.ContentSha256 != file.ContentSha256)
                    throw new DraftCopyFileException(file);
                return new FileStream(StoredBlobPath(account, original.BlobRelativePath), FileMode.Open,
                    FileAccess.Read, FileShare.Read | FileShare.Delete, 81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new DraftCopyFileException(file, ex);
            }
        }
    }
}
