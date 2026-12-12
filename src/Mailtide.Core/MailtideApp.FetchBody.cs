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
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var lease = AcquireImapLease(accountId);
            MailboxRecord mailbox;
            RemoteMessageSummary summary;
            AccountImapEndpoint endpoint;
            string? secret;

            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var message = await _db.Messages.AsNoTracking()
                    .Where(item => item.AccountId == accountId && item.Id == messageId)
                    .Select(item => new { item.MailboxId, item.RemoteId, item.Subject, item.FromAddress,
                        item.IsRead, item.IsFlagged, item.ReceivedAt, item.SizeBytes })
                    .SingleOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Message '{messageId}' was not found.");
                mailbox = await RequireMailboxAsync(accountId, message.MailboxId, cancellationToken).ConfigureAwait(false);
                if (IsLocalMovedRemoteId(message.RemoteId))
                    throw new InvalidOperationException("Sync the moved Message before fetching it.");
                var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                summary = new RemoteMessageSummary(message.RemoteId, message.IsRead, message.Subject,
                    message.FromAddress, message.ReceivedAt, message.IsFlagged) { SizeBytes = message.SizeBytes };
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
                        var current = await client.RequireMailboxIdentityAsync(mailbox.Path, mailbox.UidValidity, cancellationToken)
                            .ConfigureAwait(false);
                        fetched = await client.FetchBodiesAsync(current, [summary], cancellationToken)
                            .ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (fetched.Count != 1 || fetched[0].RemoteId != summary.RemoteId)
                throw new ImapProtocolException("The Message body could not be downloaded.");
            var remote = fetched[0];

            await _snapshotSync.CommitAsync(accountId, new(_appDataDirectory, accountId), async journal =>
            {
                await RequireCurrentMailboxAsync(mailbox, cancellationToken).ConfigureAwait(false);
                var message = await _db.Messages
                    .SingleAsync(
                        item => item.AccountId == accountId && item.Id == messageId
                            && item.MailboxId == mailbox.Id && item.RemoteId == summary.RemoteId,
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
                    var plan = remote.Attachments.Select(part => (Part: part, Id: journal.Allocate())).ToArray();
                    journal.Flush();
                    foreach (var item in plan)
                    {
                        _db.Attachments.Add(await AttachmentBlob
                            .StoreAsync(
                                accountId,
                                messageId,
                                item.Part,
                                _appDataDirectory,
                                cancellationToken,
                                item.Id)
                            .ConfigureAwait(false));
                    }
                }

                await SaveIndexedMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            workGate.Release();
        }
    }

    private async Task SaveIndexedMessageAsync(MessageRecord message, CancellationToken cancellationToken)
    {
        // Copy and manual body fetch both run inside the journaled sync transaction.
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        using var upsert = MessageSearchIndex.CreateUpsertCommand(_db);
        await MessageSearchIndex.UpsertAsync(upsert, message, cancellationToken).ConfigureAwait(false);
    }
}
