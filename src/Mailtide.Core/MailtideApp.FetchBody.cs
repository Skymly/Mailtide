using Mailtide.Core.Imap;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    public async Task FetchMessageBodyAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var workGate = AccountWorkGate(accountId);
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string mailboxPath;
            string remoteId;
            AccountImapEndpoint endpoint;
            string? secret;

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages.AsNoTracking()
                    .Where(item => item.AccountId == accountId && item.Id == messageId)
                    .Select(item => new { item.MailboxId, item.RemoteId })
                    .SingleOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Message '{messageId}' was not found.");
                var mailbox = await _db.Mailboxes
                    .AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == message.MailboxId, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Mailbox was not found.");
                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                mailboxPath = mailbox.Path;
                remoteId = message.RemoteId;
                (endpoint, secret) = await BindImapEndpointAsync(account, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _dbGate.Release();
            }

            IReadOnlyList<RemoteMessage> fetched = [];
            await UsingAuthenticatedImapAsync(
                    endpoint,
                    secret,
                    async client =>
                    {
                        fetched = await client
                            .FetchMessagesAsync(mailboxPath, [remoteId], cancellationToken)
                            .ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            var remote = fetched.FirstOrDefault()
                ?? throw new InvalidOperationException("The Message body could not be downloaded.");

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages
                    .SingleAsync(
                        item => item.AccountId == accountId && item.Id == messageId,
                        cancellationToken)
                    .ConfigureAwait(false);
                message.BodyText = remote.BodyText;
                message.BodyHtml = remote.BodyHtml;
                message.PreviewText = MessagePreview.FromBody(remote.BodyText, remote.BodyHtml);
                message.Subject = remote.Subject;
                message.FromAddress = remote.FromAddress;
                message.ToAddresses = PackedStringList.Encode(remote.ToAddresses);
                message.CcAddresses = PackedStringList.Encode(remote.CcAddresses);
                message.BccAddresses = PackedStringList.Encode(remote.BccAddresses);
                message.ReplyToAddresses = PackedStringList.Encode(remote.ReplyToAddresses);
                message.InternetMessageId = remote.InternetMessageId;
                message.ReferencesJson = PackedStringList.Encode(remote.References);

                var hasAttachments = await _db.Attachments
                    .AnyAsync(item => item.MessageId == messageId, cancellationToken)
                    .ConfigureAwait(false);
                if (!hasAttachments)
                {
                    foreach (var remoteAttachment in remote.Attachments)
                    {
                        _db.Attachments.Add(await AttachmentBlob
                            .StoreAsync(
                                accountId,
                                messageId,
                                remoteAttachment,
                                _appDataDirectory,
                                cancellationToken)
                            .ConfigureAwait(false));
                    }
                }

                await SaveIndexedMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _dbGate.Release();
            }
        }
        finally
        {
            workGate.Release();
        }
    }

    private async Task SaveIndexedMessageAsync(MessageRecord message, CancellationToken cancellationToken)
    {
        var addedBlobs = _db.ChangeTracker.Entries<AttachmentRecord>()
            .Where(e => e.State == EntityState.Added && !e.Entity.ContentOmitted)
            .Select(e => e.Entity.BlobRelativePath)
            .ToArray();
        try
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            using var upsert = MessageSearchIndex.CreateUpsertCommand(_db);
            await MessageSearchIndex.UpsertAsync(upsert, message, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _db.ChangeTracker.Clear();
            AttachmentBlob.DeleteFiles(_appDataDirectory, addedBlobs);
            throw;
        }
    }
}
