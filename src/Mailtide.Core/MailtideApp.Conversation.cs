using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed record ConversationContent(string? Text, string? Html, IReadOnlyList<AttachmentInfo> Attachments)
{
    public bool BodyUnavailable { get; init; }
}

public sealed partial class MailtideApp
{
    private static string? BodyForDisplay(string? text, string? html)
    {
        if (!string.IsNullOrWhiteSpace(text)) return text;
        var stripped = HtmlText.Strip(html);
        return string.IsNullOrWhiteSpace(stripped) ? text : stripped;
    }

    private static AttachmentInfo Attachment(AttachmentRecord file) =>
        new(file.Id, file.MessageId, file.AccountId, file.FileName, file.ContentType)
        {
            ContentOmitted = file.ContentOmitted,
        };

    private async Task<string?> InlineAsync(string? html, IReadOnlyList<AttachmentRecord> files, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(html) || files.Count == 0) return html;
        var referenced = HtmlCidInliner.References(html);
        if (referenced.Count == 0) return html;

        var parts = new List<(string ContentId, string ContentType, byte[] Content)>();
        var remaining = HtmlCidInliner.MaxPreviewBytes;
        var groups = files.Where(f => !string.IsNullOrWhiteSpace(f.ContentId))
            .GroupBy(f => HtmlCidInliner.Normalize(f.ContentId!), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            if (!referenced.Contains(group.Key) || group.Count() != 1) continue;
            var file = group.Single();
            if (file.ContentOmitted || !HtmlImages.IsRaster(file.ContentType)) continue;
            try
            {
                var path = StoredBlobPath(file.AccountId, file.BlobRelativePath);
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var size = input.Length;
                if (size <= 0 || size > remaining) continue;
                var bytes = new byte[(int)size];
                await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                remaining -= bytes.Length;
                parts.Add((group.Key, file.ContentType, bytes));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A missing preview must not hide the body. Save and export
                // independently check every required original attachment.
                ct.ThrowIfCancellationRequested();
            }
        }
        return HtmlCidInliner.Inline(html, parts);
    }

    private sealed record CachedBody(Guid Id, string Text, string? Html, bool Fetched);

    // A Unified Inbox conversation can include replies from different Accounts.
    // Keep each lookup and its CID resolution local to one Account and Message.
    public async Task<IReadOnlyDictionary<(Guid AccountId, Guid MessageId), ConversationContent>> ReadConversationAsync(
        IReadOnlyList<MessageInfo> members, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(members);
        cancellationToken.ThrowIfCancellationRequested();
        var content = new Dictionary<(Guid AccountId, Guid MessageId), ConversationContent>(members.Count);
        foreach (var owner in members.GroupBy(m => m.AccountId))
        {
            var account = owner.Key;
            foreach (var ids in owner.Select(m => m.Id).Distinct().Chunk(64))
            {
                List<CachedBody> bodies;
                List<AttachmentRecord> files;
                await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    bodies = await _db.Messages.AsNoTracking()
                        .Where(m => m.AccountId == account && ids.Contains(m.Id))
                        .Select(m => new CachedBody(m.Id, m.BodyText, m.BodyHtml, m.BodyFetched))
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                    files = await _db.Attachments.AsNoTracking()
                        .Where(a => a.AccountId == account && ids.Contains(a.MessageId))
                        .OrderBy(a => a.FileName)
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                }
                finally { _dbGate.Release(); }

                // File I/O and rendering must not hold the database gate.
                var grouped = files.ToLookup(a => a.MessageId);
                foreach (var body in bodies)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var related = grouped[body.Id].ToArray();
                    var html = await InlineAsync(body.Html, related, cancellationToken).ConfigureAwait(false);
                    content.Add((account, body.Id), new(BodyForDisplay(body.Text, body.Html), html,
                        related.Select(Attachment).ToArray())
                    {
                        BodyUnavailable = !body.Fetched && body.Text.Length == 0 && string.IsNullOrEmpty(body.Html)
                    });
                }
            }
        }
        return content;
    }
}
