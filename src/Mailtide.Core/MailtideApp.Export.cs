using Mailtide.Core.Smtp;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    public async Task WriteMessageRfc822Async(
        Guid accountId,
        Guid messageId,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);

        MessageRecord message;
        List<AttachmentRecord> attachments;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            message = await _db.Messages
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    item => item.AccountId == accountId && item.Id == messageId,
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Message '{messageId}' was not found.");

            attachments = await _db.Attachments
                .AsNoTracking()
                .Where(item => item.AccountId == accountId && item.MessageId == messageId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            await RequireAttachmentSourceAsync(accountId, messageId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
        await WriteRfc822SnapshotAsync(message, attachments, destination, cancellationToken).ConfigureAwait(false);
    }

    // Another window can delete a message and its attachments between the two
    // reads. Never mistake the resulting empty list for a complete snapshot.
    private async Task RequireAttachmentSourceAsync(Guid accountId, Guid messageId, CancellationToken ct)
    {
        if (!await _db.Messages.AnyAsync(m => m.AccountId == accountId && m.Id == messageId, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The source message was removed. Refresh before continuing.");
    }

    private async Task WriteRfc822SnapshotAsync(MessageRecord message, IReadOnlyList<AttachmentRecord> attachments,
        Stream destination, CancellationToken cancellationToken, bool forwarding = false)
    {
        var parts = new List<OutboundAttachment>(attachments.Count);
        try
        {
            foreach (var attachment in attachments)
            {
                if (attachment.ContentOmitted)
                    throw new InvalidOperationException("An original attachment isn't available offline.");
                var path = StoredBlobPath(message.AccountId, attachment.BlobRelativePath);
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                parts.Add(new(attachment.FileName, attachment.ContentType, bytes) { ContentId = attachment.ContentId });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidOperationException("Could not read every original attachment. Check the local files.", ex);
        }

        MessageRfc822.WriteSnapshot(
            destination,
            message.FromAddress,
            PackedStringList.Decode(message.ToAddresses),
            PackedStringList.Decode(message.CcAddresses),
            forwarding ? [] : PackedStringList.Decode(message.BccAddresses),
            PackedStringList.Decode(message.ReplyToAddresses),
            message.Subject,
            message.ReceivedAt,
            message.BodyText,
            message.BodyHtml,
            message.InternetMessageId,
            PackedStringList.Decode(message.ReferencesJson),
            parts);
    }
}
