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
        }
        finally
        {
            _dbGate.Release();
        }
        await WriteRfc822SnapshotAsync(message, attachments, destination, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteRfc822SnapshotAsync(MessageRecord message, IReadOnlyList<AttachmentRecord> attachments,
        Stream destination, CancellationToken cancellationToken)
    {
        var parts = new List<(string FileName, string ContentType, byte[] Content)>();
        try
        {
            foreach (var attachment in attachments)
            {
                if (attachment.ContentOmitted)
                    throw new InvalidOperationException("An original attachment isn't available offline.");
                var path = StoredBlobPath(message.AccountId, attachment.BlobRelativePath);
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                parts.Add((attachment.FileName, attachment.ContentType, bytes));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidOperationException("Could not read every original attachment. Check the local files.", ex);
        }

        MessageRfc822.Write(
            destination,
            message.FromAddress,
            PackedStringList.Decode(message.ToAddresses),
            PackedStringList.Decode(message.CcAddresses),
            PackedStringList.Decode(message.BccAddresses),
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
