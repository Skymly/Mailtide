using System.Security.Cryptography;
using Mailtide.Core.Outbox;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    public Task<DraftInfo> StartForwardAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        // Forwarding starts a new conversation. Only replies inherit the
        // original thread identifiers, which can expose unrelated messages.
        CreateOriginDraftAsync(accountId, messageId, (account, message) =>
            NewDraftRecord(Guid.NewGuid(), accountId, new DraftContent([], ForwardSubject(message.Subject),
                MailSignature.Apply(FormatForwardedBody(message.FromAddress, message.ReceivedAt,
                    message.Subject, PlainBody(message)), account.Signature, beforeQuoted: true)),
                DateTimeOffset.UtcNow), cancellationToken, OriginAttachments.Copy);

    public Task<DraftInfo> StartForwardAsAttachmentAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        CreateOriginDraftAsync(accountId, messageId, (account, message) => new DraftRecord
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            ToAddresses = PackedStringList.Encode([]),
            Subject = ForwardSubject(message.Subject),
            BodyText = MailSignature.Apply(string.Empty, account.Signature),
            UpdatedAt = DateTimeOffset.UtcNow,
        }, cancellationToken, OriginAttachments.OriginalMessage);

    public Task<DraftInfo> StartReplyAllAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        StartReplyAllAsync(accountId, messageId, quoteBody: null, cancellationToken);

    public Task<DraftInfo> StartReplyAllAsync(
        Guid accountId,
        Guid messageId,
        string? quoteBody,
        CancellationToken cancellationToken = default) =>
        CreateOriginDraftAsync(
            accountId,
            messageId,
            (account, message) =>
            {
                var self = account.EmailAddress;
                var to = DistinctAddresses(
                    [..ReplyDestinations(account, message), ..PackedStringList.Decode(message.ToAddresses)],
                    except: [self]);
                var cc = DistinctAddresses(
                    PackedStringList.Decode(message.CcAddresses),
                    except: [self, ..to]);
                return NewReplyDraft(
                    accountId,
                    message,
                    to,
                    cc,
                    ReplySubject(message.Subject),
                    MailSignature.Apply(
                        QuoteForReply(
                            message.FromAddress,
                            message.ReceivedAt,
                            ReplyQuoteBody(message, quoteBody)),
                        account.Signature,
                        beforeQuoted: true));
            },
            cancellationToken);

    public Task<DraftInfo> StartReplyAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default) =>
        StartReplyAsync(accountId, messageId, quoteBody: null, cancellationToken);

    public Task<DraftInfo> StartReplyAsync(
        Guid accountId,
        Guid messageId,
        string? quoteBody,
        CancellationToken cancellationToken = default) =>
        CreateOriginDraftAsync(
            accountId,
            messageId,
            (account, message) => NewReplyDraft(
                accountId,
                message,
                to: ReplyDestinations(account, message),
                cc: [],
                subject: ReplySubject(message.Subject),
                bodyText: MailSignature.Apply(
                    QuoteForReply(
                        message.FromAddress,
                        message.ReceivedAt,
                        ReplyQuoteBody(message, quoteBody)),
                    account.Signature,
                    beforeQuoted: true)),
            cancellationToken);

    private static string ReplyQuoteBody(MessageRecord message, string? quoteBody) =>
        string.IsNullOrWhiteSpace(quoteBody) ? PlainBody(message) : quoteBody.Trim();

    public async Task<DraftInfo> StartEditAsNewAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var draft = await CreateOriginDraftAsync(
                accountId,
                messageId,
                (_, message) => new DraftRecord
                {
                    Id = Guid.NewGuid(),
                    AccountId = accountId,
                    ToAddresses = message.ToAddresses,
                    CcAddresses = message.CcAddresses,
                    BccAddresses = message.BccAddresses,
                    Subject = message.Subject,
                    BodyText = PlainBody(message),
                    BodyHtml = message.BodyHtml,
                    InReplyTo = null,
                    ReferencesJson = "[]",
                    UpdatedAt = DateTimeOffset.UtcNow,
                },
                cancellationToken, OriginAttachments.Copy)
            .ConfigureAwait(false);
        return draft;
    }

    public Task<DraftInfo> SaveDraftAsync(
        Guid accountId,
        DraftContent content,
        Guid? draftId = null,
        CancellationToken cancellationToken = default) =>
        SaveDraftCoreAsync(accountId, content, draftId, null, null, cancellationToken);

    public Task<DraftInfo> SaveDraftIfUnchangedAsync(
        DraftInfo previous, DraftContent content, CancellationToken cancellationToken = default) =>
        SaveDraftCoreAsync(previous.AccountId, content, previous.Id, previous, null, cancellationToken);

    public Task<DraftInfo> SaveDraftIfUnchangedAsync(DraftInfo previous, IReadOnlyCollection<Guid> attachmentIds,
        DraftContent content, CancellationToken cancellationToken = default) =>
        SaveDraftCoreAsync(previous.AccountId, content, previous.Id, previous, attachmentIds.ToHashSet(), cancellationToken);

    private async Task<DraftInfo> SaveDraftCoreAsync(
        Guid accountId, DraftContent content, Guid? draftId, DraftInfo? previous,
        HashSet<Guid>? attachmentIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(content.ToAddresses);

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A first save must also exclude a concurrent Account removal
            // between checking the Account and inserting its Draft.
            await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
            await RequireAccountExistsAsync(accountId, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            if (draftId is { } existingId)
            {
                // Another window can edit this draft after our last save. Check a
                // fresh row under the same SQLite write lock as the update.
                var existing = await _db.Drafts
                    .SingleOrDefaultAsync(
                        d => d.AccountId == accountId && d.Id == existingId,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (existing is null)
                {
                    throw DraftChanged();
                }
                if (previous is not null) CheckDraft(existing, previous);
                // An attachment-only edit does not change Draft.UpdatedAt. A delayed
                // autosave must respect the same conflict as discard and send.
                if (attachmentIds is not null)
                {
                    var current = await _db.DraftAttachments
                        .Where(a => a.AccountId == accountId && a.DraftId == existingId)
                        .Select(a => a.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                    if (!attachmentIds.SetEquals(current)) throw DraftChanged();
                }

                ApplyDraftContent(existing, content, now);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return ToDraftInfo(existing);
            }

            var record = NewDraftRecord(Guid.NewGuid(), accountId, content, now);
            _db.Drafts.Add(record);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ToDraftInfo(record);
        }
        finally
        {
            _db.ChangeTracker.Clear();
            _dbGate.Release();
        }
    }

    private static InvalidOperationException DraftChanged() =>
        new("This draft changed in another window. Reopen it and check the recipients and attachments before sending.");

    private static void CheckDraft(DraftRecord current, DraftInfo expected)
    {
        if (!ToDraftInfo(current).SameRevision(expected))
            throw DraftChanged();
    }

    public Task SendAsync(
        Guid accountId,
        Guid draftId,
        CancellationToken cancellationToken = default) =>
        SendDraftCoreAsync(accountId, draftId, null, null, cancellationToken);

    /// <summary>Queue only the exact draft and attachments reviewed by the sender.</summary>
    public Task SendAsync(
        DraftInfo confirmed, IReadOnlyCollection<Guid> attachmentIds, CancellationToken cancellationToken = default) =>
        SendDraftCoreAsync(confirmed.AccountId, confirmed.Id, confirmed, attachmentIds.ToHashSet(), cancellationToken);

    private async Task SendDraftCoreAsync(Guid accountId, Guid draftId, DraftInfo? confirmed,
        HashSet<Guid>? attachmentIds, CancellationToken cancellationToken)
    {
        using var lease = ReserveDraftAttachments(accountId, draftId);
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Freeze the attachment manifest for the entire transfer, including
            // when another process is finishing a previously started file write.
            await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
            await EnqueueDraftLockedAsync(accountId, draftId, confirmed, attachmentIds, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A cancelled/failed enqueue must not leak into a later SaveChanges.
            _db.ChangeTracker.Clear();
            throw;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    /// <summary>Prevent enqueue while the UI picks and reads a group of files, including in other windows.</summary>
    public IDisposable ReserveDraftAttachments(Guid accountId, Guid draftId) =>
        BeginDraftAttachmentSelection(accountId, draftId);

    public DraftAttachmentSelection BeginDraftAttachmentSelection(Guid accountId, Guid draftId)
    {
        var path = Path.Combine(_appDataDirectory, $".attach-{accountId:N}-{draftId:N}.lock");
        try
        {
            AccountPartition.RequireUnlinked(path);
            var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose);
            return new DraftAttachmentSelection(this, accountId, draftId, lease);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("This draft is busy. Wait for its attachments to finish saving.", ex);
        }
    }

    private enum OriginAttachments { None, Copy, OriginalMessage }

    private async Task<DraftInfo> CreateOriginDraftAsync(
        Guid accountId,
        Guid messageId,
        Func<AccountRecord, MessageRecord, DraftRecord> compose,
        CancellationToken cancellationToken,
        OriginAttachments mode = OriginAttachments.None)
    {
        DraftRecord record;
        MessageRecord message;
        List<AttachmentRecord> attachments;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
            message = await _db.Messages
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    m => m.AccountId == accountId && m.Id == messageId,
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Message '{messageId}' was not found.");

            record = compose(account, message);
            attachments = mode != OriginAttachments.None
                ? await _db.Attachments.AsNoTracking()
                    .Where(a => a.AccountId == accountId && a.MessageId == messageId)
                    .ToListAsync(cancellationToken).ConfigureAwait(false)
                : [];
            if (mode != OriginAttachments.None)
                await RequireAttachmentSourceAsync(accountId, messageId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }

        using var journal = new SyncBlobJournal(_appDataDirectory, accountId);
        var count = mode == OriginAttachments.OriginalMessage ? 1 : attachments.Count;
        var candidates = Enumerable.Range(0, count).Select(_ => journal.Allocate()).ToArray();
        journal.Flush();
        var copies = new List<DraftAttachmentRecord>(count);
        try
        {
            if (mode == OriginAttachments.OriginalMessage)
            {
                await WriteDraftAttachmentAsync(record, candidates[0], MessageRfc822.FileName(message.Subject), "message/rfc822",
                    output => WriteRfc822SnapshotAsync(message, attachments, output, cancellationToken, forwarding: true),
                    copies, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                foreach (var source in attachments)
                {
                    await WriteDraftAttachmentAsync(record, candidates[copies.Count], source.FileName, source.ContentType, async output =>
                    {
                        if (source.ContentOmitted)
                            throw new InvalidOperationException("An original attachment isn't available offline.");
                        await using var input = File.OpenRead(StoredBlobPath(accountId, source.BlobRelativePath));
                        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    }, copies, cancellationToken, source.ContentId).ConfigureAwait(false);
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
            await RequireAccountExistsAsync(accountId, cancellationToken).ConfigureAwait(false);
            _db.Drafts.Add(record);
            _db.DraftAttachments.AddRange(copies);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return ToDraftInfo(record);
    }

    private static DraftRecord NewReplyDraft(
        Guid accountId,
        MessageRecord message,
        IReadOnlyList<string> to,
        IReadOnlyList<string> cc,
        string subject,
        string bodyText) =>
        new()
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            ToAddresses = PackedStringList.Encode(to),
            CcAddresses = PackedStringList.Encode(cc),
            Subject = subject,
            BodyText = bodyText,
            InReplyTo = message.InternetMessageId,
            ReferencesJson = EncodeReplyReferences(message.ReferencesJson, message.InternetMessageId),
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static DraftRecord NewDraftRecord(Guid id, Guid account, DraftContent content, DateTimeOffset now) =>
        new()
        {
            Id = id,
            AccountId = account,
            ToAddresses = PackedStringList.Encode(content.ToAddresses),
            CcAddresses = PackedStringList.Encode(content.CcAddresses),
            BccAddresses = PackedStringList.Encode(content.BccAddresses),
            Subject = content.Subject,
            BodyText = content.BodyText,
            BodyHtml = content.BodyHtml,
            InReplyTo = content.ReplyHeaders?.InReplyTo,
            ReferencesJson = PackedStringList.Encode(content.ReplyHeaders?.References ?? []),
            UpdatedAt = now,
        };

    private static void ApplyDraftContent(DraftRecord record, DraftContent content, DateTimeOffset now)
    {
        record.ToAddresses = PackedStringList.Encode(content.ToAddresses);
        record.CcAddresses = PackedStringList.Encode(content.CcAddresses);
        record.BccAddresses = PackedStringList.Encode(content.BccAddresses);
        record.Subject = content.Subject;
        record.BodyText = content.BodyText;
        record.BodyHtml = content.BodyHtml;
        record.UpdatedAt = now;
    }

    private async Task EnqueueDraftLockedAsync(
        Guid accountId,
        Guid draftId,
        DraftInfo? confirmed,
        HashSet<Guid>? attachmentIds,
        CancellationToken cancellationToken)
    {
        if (_pendingDraftAttachments.ContainsKey(draftId))
            throw new InvalidOperationException("Wait until the attachments finish saving before sending.");
        var draft = await _db.Drafts
            .SingleOrDefaultAsync(d => d.AccountId == accountId && d.Id == draftId, cancellationToken)
            .ConfigureAwait(false);
        if (draft is null)
        {
            throw DraftChanged();
        }
        if (confirmed is not null) CheckDraft(draft, confirmed);

        var to = PackedStringList.Decode(draft.ToAddresses);
        var cc = PackedStringList.Decode(draft.CcAddresses);
        var bcc = PackedStringList.Decode(draft.BccAddresses);
        if (to.Count == 0 && cc.Count == 0 && bcc.Count == 0)
        {
            throw new InvalidOperationException("Add at least one recipient before sending.");
        }

        var invalid = MailAddresses.Invalid([..to, ..cc, ..bcc]);
        if (invalid.Count > 0)
        {
            throw new InvalidOperationException(
                invalid.Count == 1
                    ? $"This address looks invalid: {invalid[0]}"
                    : "These addresses look invalid: " + string.Join(", ", invalid));
        }

        var now = DateTimeOffset.UtcNow;
        var outboxItemId = Guid.NewGuid();
        var draftAttachments = await _db.DraftAttachments
            .Where(a => a.AccountId == accountId && a.DraftId == draftId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (attachmentIds is not null && !attachmentIds.SetEquals(draftAttachments.Select(a => a.Id)))
            throw DraftChanged();
        _db.OutboxItems.Add(new OutboxItemRecord
        {
            Id = outboxItemId,
            AccountId = accountId,
            ToAddresses = draft.ToAddresses,
            CcAddresses = draft.CcAddresses,
            BccAddresses = draft.BccAddresses,
            Subject = draft.Subject,
            BodyText = draft.BodyText,
            BodyHtml = draft.BodyHtml,
            InReplyTo = draft.InReplyTo,
            ReferencesJson = draft.ReferencesJson,
            State = OutboxItemState.Queued,
            AttachmentCount = draftAttachments.Count,
            ErrorMessage = null,
            AttemptsJson = OutboxAttemptLog.Encode([new(now, OutboxAttemptKind.Queued, null)]),
            UpdatedAt = now,
        });
        foreach (var attachment in draftAttachments)
        {
            _db.OutboxAttachments.Add(new OutboxAttachmentRecord
            {
                Id = Guid.NewGuid(),
                AccountId = accountId,
                OutboxItemId = outboxItemId,
                FileName = attachment.FileName,
                ContentType = attachment.ContentType,
                BlobRelativePath = attachment.BlobRelativePath,
                ContentSha256 = attachment.ContentSha256,
                ContentId = attachment.ContentId,
            });
        }

        _db.DraftAttachments.RemoveRange(draftAttachments);
        _db.Drafts.Remove(draft);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteDraftAttachmentAsync(
        DraftRecord draft,
        Guid attachmentId,
        string fileName,
        string contentType,
        Func<Stream, Task> write,
        List<DraftAttachmentRecord> copies,
        CancellationToken cancellationToken,
        string? contentId = null)
    {
        var copy = new DraftAttachmentRecord
        {
            Id = attachmentId,
            AccountId = draft.AccountId,
            DraftId = draft.Id,
            FileName = fileName,
            ContentType = contentType,
            ContentId = contentId,
            BlobRelativePath = BlobRelativePath(draft.AccountId, attachmentId),
        };
        try
        {
            if (!await AccountPartition.EnsureBlobsAsync(_appDataDirectory, draft.AccountId, _db, _dbGate, cancellationToken)
                    .ConfigureAwait(false))
                throw new InvalidOperationException("The Account was removed.");
            var path = StoredBlobPath(draft.AccountId, copy.BlobRelativePath);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 81920, useAsync: true);
            copies.Add(copy);
            await write(output).ConfigureAwait(false);
            output.Position = 0;
            copy.ContentSha256 = Convert.ToHexString(await SHA256.HashDataAsync(output, cancellationToken)
                .ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidOperationException("Could not copy every original attachment. No draft was created.", ex);
        }
    }

    private async Task RequireAccountExistsAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var accountExists = await _db.Accounts
            .AsNoTracking()
            .AnyAsync(a => a.Id == accountId, cancellationToken)
            .ConfigureAwait(false);
        if (!accountExists)
        {
            throw new InvalidOperationException($"Account '{accountId}' was not found.");
        }
    }
}
