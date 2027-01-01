using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core.Outbox;

/// <summary>
/// Store operations for the Outbox. Call under the shared DbContext gate. Work on
/// detached snapshots so neither a failed write nor a second app instance can make
/// us submit using stale EF state. A transition also compares the attempt history
/// so an old result can't act on an item that has since been requeued.
/// </summary>
internal sealed class OutboxStateMachine(MailtideDbContext db)
{
    public const string AttachmentError =
        "An attachment is missing, locked or damaged. Restore the original file and retry, or edit the Message to replace it.";
    public const string UnconfirmedError =
        "Delivery unconfirmed. Check with your provider or recipient first. Sending again may deliver a duplicate.";

    public Task<List<OutboxAttachmentRecord>> AttachmentsAsync(OutboxItemRecord item, CancellationToken token) =>
        db.OutboxAttachments.AsNoTracking()
            .Where(a => a.AccountId == item.AccountId && a.OutboxItemId == item.Id)
            .ToListAsync(token);

    private IQueryable<OutboxItemRecord> Match(OutboxItemRecord item) =>
        db.OutboxItems.Where(o => o.AccountId == item.AccountId && o.Id == item.Id
            && o.State == item.State && o.AttemptsJson == item.AttemptsJson);

    public const string HistoryError =
        "Delivery history is inconsistent. Sending and cleanup are paused. Check delivery and restore the local store.";

    public static bool HasValidHistory(OutboxItemRecord item) =>
        OutboxAttemptLog.Read(item.AttemptsJson, item.State) is not null;

    internal static OutboxItemState? Next(OutboxItemState current, OutboxAttemptKind attempt) =>
        (current, attempt) switch
        {
            (OutboxItemState.Queued, OutboxAttemptKind.Attempted) => OutboxItemState.Sending,
            (OutboxItemState.Queued or OutboxItemState.Sending, OutboxAttemptKind.Failed) => OutboxItemState.Failed,
            (OutboxItemState.Sending, OutboxAttemptKind.Unconfirmed) => OutboxItemState.Unconfirmed,
            (OutboxItemState.Sending, OutboxAttemptKind.Accepted) => OutboxItemState.Accepted,
            (OutboxItemState.Failed or OutboxItemState.Sending, OutboxAttemptKind.Requeued) => OutboxItemState.Queued,
            (OutboxItemState.Unconfirmed, OutboxAttemptKind.ConfirmedByUser) => OutboxItemState.Accepted,
            (OutboxItemState.Unconfirmed, OutboxAttemptKind.RequeuedByUser) => OutboxItemState.Queued,
            _ => null,
        };

    public async Task<bool> TransitionAsync(
        OutboxItemRecord item,
        OutboxAttemptKind attempt,
        string? error = null,
        CancellationToken token = default)
    {
        var state = Next(item.State, attempt)
            ?? throw new InvalidOperationException("The Outbox item changed. Refresh and check its current state.");
        var prior = OutboxAttemptLog.Read(item.AttemptsJson, item.State)
            ?? throw new InvalidOperationException(HistoryError);
        var now = DateTimeOffset.UtcNow;
        var history = OutboxAttemptLog.Encode([..prior, new(now, attempt, error)]);
        var changed = await Match(item).ExecuteUpdateAsync(setters => setters
            .SetProperty(o => o.State, state)
            .SetProperty(o => o.ErrorMessage, error)
            .SetProperty(o => o.UpdatedAt, now)
            .SetProperty(o => o.AttemptsJson, history), token).ConfigureAwait(false);
        if (changed == 0)
            return false;

        item.State = state;
        item.AttemptsJson = history;
        item.ErrorMessage = error;
        item.UpdatedAt = now;
        return true;
    }

    // The Queued row stays recoverable during file I/O. Only after all files
    // passed validation is the durable Sending boundary crossed.
    public async Task<bool> BeginSubmissionAsync(
        OutboxItemRecord item,
        IReadOnlyList<OutboxAttachmentRecord> legacy,
        CancellationToken token)
    {
        if (legacy.Count == 0)
            return await TransitionAsync(item, OutboxAttemptKind.Attempted, token: token).ConfigureAwait(false);

        // Old releases didn't store hashes. Pin the first readable copy for all later attempts.
        await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        if (!await TransitionAsync(item, OutboxAttemptKind.Attempted, token: token).ConfigureAwait(false))
            return false;
        foreach (var attachment in legacy)
        {
            var changed = await db.OutboxAttachments
                .Where(a => a.AccountId == item.AccountId && a.OutboxItemId == item.Id
                    && a.Id == attachment.Id && a.ContentSha256 == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.ContentSha256, attachment.ContentSha256), token)
                .ConfigureAwait(false);
            if (changed != 1)
                throw new InvalidOperationException("Outbox attachments changed during preparation.");
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return true;
    }

    public Task<bool> RemoveInTransactionAsync(OutboxItemRecord item, int attachmentRows, CancellationToken token)
    {
        if (item.State == OutboxItemState.Sending)
            throw new InvalidOperationException("Sending is in progress. Check the result before discarding.");
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Removing an Outbox item requires the attachment transaction.");
        return DeleteRowsAsync(item, attachmentRows, token);
    }

    private async Task<bool> DeleteRowsAsync(OutboxItemRecord item, int attachmentRows, CancellationToken token)
    {
        if (!HasValidHistory(item))
            throw new InvalidOperationException(HistoryError);
        if (await Match(item).ExecuteDeleteAsync(token).ConfigureAwait(false) == 0)
            return false;
        int removed = await db.OutboxAttachments
            .Where(a => a.AccountId == item.AccountId && a.OutboxItemId == item.Id)
            .ExecuteDeleteAsync(token).ConfigureAwait(false);
        // Compare the actual rows loaded inside this same transaction.
        // A skipped DELETE must not orphan a file or create a second owner.
        if (removed != attachmentRows)
            throw new InvalidDataException("Could not remove all Outbox attachment records.");
        return true;
    }

    public async Task<Guid> RestoreDraftAsync(OutboxItemRecord item, CancellationToken token)
    {
        if (item.State != OutboxItemState.Failed)
            throw new InvalidOperationException("Only a failed Message can be returned to Drafts.");

        await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        var attachments = await AttachmentsAsync(item, token).ConfigureAwait(false);
        if (attachments.Count != item.AttachmentCount)
            throw new InvalidOperationException("Attachment records are incomplete. Restore the local store first.");
        if (!await DeleteRowsAsync(item, attachments.Count, token).ConfigureAwait(false))
            throw new InvalidOperationException("Outbox item changed. Refresh before editing.");

        var draftId = Guid.NewGuid();
        db.Drafts.Add(new DraftRecord
        {
            Id = draftId,
            AccountId = item.AccountId,
            UpdatedAt = DateTimeOffset.UtcNow,
            ToAddresses = item.ToAddresses,
            CcAddresses = item.CcAddresses,
            BccAddresses = item.BccAddresses,
            Subject = item.Subject,
            BodyText = item.BodyText,
            BodyHtml = item.BodyHtml,
            InReplyTo = item.InReplyTo,
            ReferencesJson = item.ReferencesJson,
        });
        foreach (var a in attachments)
        {
            db.DraftAttachments.Add(new DraftAttachmentRecord
            {
                Id = Guid.NewGuid(),
                AccountId = a.AccountId,
                DraftId = draftId,
                FileName = a.FileName,
                ContentType = a.ContentType,
                BlobRelativePath = a.BlobRelativePath,
                ContentId = a.ContentId,
                ContentSha256 = a.ContentSha256,
            });
        }

        try
        {
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return draftId;
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
