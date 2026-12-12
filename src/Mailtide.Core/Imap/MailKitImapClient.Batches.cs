using System.Runtime.CompilerServices;
using MailKit;
using MailKit.Search;

namespace Mailtide.Core.Imap;

internal sealed partial class MailKitImapClient
{
    public async IAsyncEnumerable<IReadOnlyList<RemoteMessageSummary>> ReadSummaryBatchesAsync(
        RemoteMailbox mailbox, int limit, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var folder = await SelectSnapshotAsync(mailbox, cancellationToken).ConfigureAwait(false);
        // Sequence numbers shift on EXPUNGE. Keep only the UID manifest, not all envelopes or MIME.
        var count = folder.Count;
        var uids = await folder.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false);
        if (uids.Count != count || count != folder.Count)
            throw new ImapProtocolException("Mailbox changed during UID search.");

        foreach (var page in uids.Reverse().Chunk(limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = await folder.FetchAsync(page, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags
                | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.Size,
                cancellationToken).ConfigureAwait(false);
            var byUid = rows.Where(r => r.UniqueId.IsValid).ToDictionary(r => r.UniqueId);
            var batch = new List<RemoteMessageSummary>(page.Length);
            foreach (var uid in page)
            {
                if (!byUid.TryGetValue(uid, out var row) || row.Flags is null || row.Envelope is null)
                    throw new ImapProtocolException("Incomplete IMAP summary response.");
                batch.Add(new RemoteMessageSummary(uid.Id.ToString(), row.Flags.Value.HasFlag(MessageFlags.Seen),
                    row.Envelope.Subject ?? "", FormatMailbox(row.Envelope.From.Mailboxes.FirstOrDefault()),
                    row.InternalDate ?? default, row.Flags.Value.HasFlag(MessageFlags.Flagged))
                    { SizeBytes = SummarySize(row) });
            }
            if (folder.UidValidity != mailbox.UidValidity)
                throw new ImapProtocolException("Mailbox UIDVALIDITY changed.");
            yield return batch;
        }
        if (folder.UidValidity != mailbox.UidValidity || folder.Count != count)
            throw new ImapProtocolException("Mailbox changed during sync.");
    }

    public async Task<IReadOnlyList<RemoteMessage>> FetchBodiesAsync(RemoteMailbox mailbox,
        IReadOnlyList<RemoteMessageSummary> summaries, CancellationToken cancellationToken)
    {
        var folder = await SelectSnapshotAsync(mailbox, cancellationToken).ConfigureAwait(false);
        var messages = new List<RemoteMessage>(summaries.Count);
        foreach (var summary in summaries)
        {
            var uid = new UniqueId(uint.Parse(summary.RemoteId, System.Globalization.CultureInfo.InvariantCulture));
            var mime = await folder.GetMessageAsync(uid, cancellationToken).ConfigureAwait(false);
            messages.Add(new RemoteMessage(summary.RemoteId, mime.Subject ?? summary.Subject,
                FormatMailbox(mime.From.Mailboxes.FirstOrDefault()), summary.ReceivedAt, summary.IsRead, ExtractBodyText(mime))
            {
                ToAddresses = ExtractAddresses(mime.To),
                CcAddresses = ExtractAddresses(mime.Cc),
                BccAddresses = ExtractAddresses(mime.Bcc),
                ReplyToAddresses = ExtractAddresses(mime.ReplyTo),
                BodyHtml = ExtractBodyHtml(mime),
                IsFlagged = summary.IsFlagged,
                InternetMessageId = ExtractInternetMessageId(mime),
                References = ExtractReferences(mime),
                Attachments = ExtractAttachments(mime),
                SizeBytes = summary.SizeBytes,
            });
        }
        if (folder.UidValidity != mailbox.UidValidity)
            throw new ImapProtocolException("Mailbox UIDVALIDITY changed.");
        return messages;
    }

    private async Task<IMailFolder> SelectSnapshotAsync(RemoteMailbox mailbox, CancellationToken ct)
    {
        var folder = await EnsureAuthenticated().GetFolderAsync(mailbox.Path, ct).ConfigureAwait(false);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        if (mailbox.UidValidity == 0 || folder.UidValidity != mailbox.UidValidity)
            throw new ImapProtocolException("Mailbox UIDVALIDITY changed.");
        return folder;
    }
}
