using System.Security.Cryptography;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private static DraftAttachmentInfo ToDraftAttachmentInfo(DraftAttachmentRecord record) =>
        new(record.Id, record.DraftId, record.AccountId, record.FileName, record.ContentType)
        {
            ContentId = record.ContentId,
            ContentSha256 = record.ContentSha256,
        };

    private sealed record ReviewedDraftRow(DraftRecord Draft, List<DraftAttachmentRecord> Files);

    /// <summary>
    /// Read an editor revision and its file list in one SQLite statement.
    /// Check bytes outside the database gate. A successful review establishes
    /// the first durable digest for attachments from earlier stores.
    /// </summary>
    public async Task<DraftSnapshot?> ReviewDraftAsync(Guid accountId, Guid draftId,
        CancellationToken cancellationToken = default)
    {
        DraftInfo draft;
        List<DraftAttachmentRecord> files;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await _db.Drafts.AsNoTracking()
                .Where(d => d.AccountId == accountId && d.Id == draftId)
                .Select(d => new ReviewedDraftRow(d, _db.DraftAttachments.AsNoTracking()
                        .Where(f => f.AccountId == d.AccountId && f.DraftId == d.Id)
                        .OrderBy(f => f.FileName).ThenBy(f => f.Id).ToList()))
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is null) return null;
            draft = ToDraftInfo(snapshot.Draft);
            files = snapshot.Files;
        }
        finally { _dbGate.Release(); }

        bool intact = true;
        HashSet<Guid>? legacy = null;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var path = StoredBlobPath(accountId, file.BlobRelativePath);
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
                if (file.ContentSha256 is null)
                {
                    (legacy ??= []).Add(file.Id);
                    file.ContentSha256 = hash;
                }
                else if (hash != file.ContentSha256) intact = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                intact = false;
            }
        }
        if (intact && legacy is not null)
            await PinReviewedAttachmentsAsync(draft, files, legacy, cancellationToken).ConfigureAwait(false);
        return new DraftSnapshot(draft, files.Select(ToDraftAttachmentInfo).ToArray(), intact);
    }

    private async Task PinReviewedAttachmentsAsync(DraftInfo draft, List<DraftAttachmentRecord> files,
        HashSet<Guid> legacy, CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var current = await _db.Drafts.AsNoTracking()
                .SingleOrDefaultAsync(d => d.AccountId == draft.AccountId && d.Id == draft.Id, ct)
                .ConfigureAwait(false) ?? throw DraftChanged();
            CheckDraft(current, draft);
            var rows = _db.DraftAttachments.Where(a => a.AccountId == draft.AccountId && a.DraftId == draft.Id);
            var manifest = await rows.AsNoTracking().ToDictionaryAsync(a => a.Id, ct).ConfigureAwait(false);
            if (manifest.Count != files.Count) throw DraftChanged();
            foreach (var file in files)
            {
                if (!manifest.TryGetValue(file.Id, out var row) || row.BlobRelativePath != file.BlobRelativePath
                    || row.FileName != file.FileName || row.ContentType != file.ContentType || row.ContentId != file.ContentId)
                    throw DraftChanged();
                // Another window may already have reviewed the same bytes.
                if (row.ContentSha256 == file.ContentSha256) continue;
                if (row.ContentSha256 is not null || !legacy.Contains(file.Id)) throw DraftChanged();
                var changed = await rows.Where(a => a.Id == file.Id && a.ContentSha256 == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.ContentSha256, file.ContentSha256), ct)
                    .ConfigureAwait(false);
                if (changed != 1) throw DraftChanged();
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }
}
