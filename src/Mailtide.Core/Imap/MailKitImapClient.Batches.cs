using System.Runtime.CompilerServices;
using MailKit;
using MailKit.Search;

namespace Mailtide.Core.Imap;

internal interface IMailboxPresenceProbe
{
    Task<bool> CanStillReadMailboxAsync(string path, CancellationToken ct);
}

internal sealed partial class MailKitImapClient : IMailboxPresenceProbe
{
    // A folder object may be cached from an earlier sync. Look up the exact
    // path and require a live STATUS before contradicting two fresh LISTs.
    public async Task<bool> CanStillReadMailboxAsync(string path, CancellationToken ct)
    {
        try
        {
            var folder = await EnsureAuthenticated().GetFolderAsync(path, ct).ConfigureAwait(false);
            if ((folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
                return false;
            if (folder.IsOpen) await folder.CloseAsync(expunge: false, ct).ConfigureAwait(false);
            await folder.StatusAsync(StatusItems.UidValidity, ct).ConfigureAwait(false);
            return true;
        }
        // A tagged NO can mean permission denied or a stale cached folder.
        // Propagate it so that a fresh session verifies the next attempt.
        catch (FolderNotFoundException) { return false; }
    }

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

    public async Task ConfirmManifestAsync(RemoteMailbox mailbox, IReadOnlySet<string> seen, CancellationToken ct)
    {
        var folder = await SelectSnapshotAsync(mailbox, ct).ConfigureAwait(false);
        var ids = await folder.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
        if (folder.UidValidity != mailbox.UidValidity || ids.Count != folder.Count || ids.Count != seen.Count
            || !seen.SetEquals(ids.Select(uid => uid.Id.ToString())))
            throw new ImapProtocolException("Mailbox changed before cleanup.");
    }

    public async Task<IReadOnlyList<RemoteMessage>> FetchBodiesAsync(RemoteMailbox mailbox,
        IReadOnlyList<RemoteMessageSummary> summaries, CancellationToken cancellationToken)
    {
        var folder = await SelectSnapshotAsync(mailbox, cancellationToken).ConfigureAwait(false);
        if (summaries.Count == 0) return [];
        // The scheduler already bounded this page by count and advertised bytes.
        // FETCH responses may arrive in any order. Never couple a body to a
        // summary by sequence number or publish an incomplete set to the store.
        var positions = new Dictionary<uint, int>(summaries.Count);
        var uids = new UniqueId[summaries.Count];
        var messages = new RemoteMessage[summaries.Count];
        for (var i = 0; i < summaries.Count; i++)
        {
            var uid = uint.Parse(summaries[i].RemoteId, System.Globalization.CultureInfo.InvariantCulture);
            if (!positions.TryAdd(uid, i))
                throw new ImapProtocolException("Duplicate IMAP body request.");
            uids[i] = new UniqueId(uid);
        }

        var imap = (MailKit.Net.Imap.IImapFolder)folder;
        await imap.GetStreamsAsync(uids, async (_, _, uid, stream, ct) =>
        {
            if (!positions.Remove(uid.Id, out var index))
                throw new ImapProtocolException("Unexpected IMAP body response.");
            var summary = summaries[index];
            // The callback stream expires on return. Parse into independent
            // buffers and keep MIME content alive for deferred blob decoding.
            var mime = await MimeKit.MimeMessage.LoadAsync(stream, persistent: false, ct).ConfigureAwait(false);
            messages[index] = new RemoteMessage(summary.RemoteId, mime.Subject ?? summary.Subject,
                FormatMailbox(mime.From.Mailboxes.FirstOrDefault()), summary.ReceivedAt, summary.IsRead, ExtractBodyText(mime))
            {
                ToAddresses = ExtractAddresses(mime.To),
                CcAddresses = ExtractAddresses(mime.Cc),
                BccAddresses = ExtractAddresses(mime.Bcc),
                ReplyToAddresses = ExtractAddresses(mime.ReplyTo),
                BodyHtml = ExtractBodyHtml(mime),
                BodyFetched = true,
                IsFlagged = summary.IsFlagged,
                InternetMessageId = ExtractInternetMessageId(mime),
                References = ExtractReferences(mime),
                Attachments = ExtractAttachments(mime),
                SizeBytes = summary.SizeBytes,
            };
        }, cancellationToken).ConfigureAwait(false);
        if (positions.Count != 0)
            throw new ImapProtocolException("Incomplete IMAP body response.");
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
