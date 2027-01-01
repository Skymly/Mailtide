using Mailtide.Core.Smtp;
using MimeKit;

namespace Mailtide.Core;

public static class MessageRfc822
{
    public static string FileName(string? subject) => DownloadName.Message(subject);

    public static void Write(
        Stream destination,
        string fromAddress,
        IReadOnlyList<string> toAddresses,
        IReadOnlyList<string> ccAddresses,
        IReadOnlyList<string> bccAddresses,
        IReadOnlyList<string> replyToAddresses,
        string subject,
        DateTimeOffset date,
        string? bodyText,
        string? bodyHtml,
        string? internetMessageId,
        IReadOnlyList<string> references,
        IReadOnlyList<(string FileName, string ContentType, byte[] Content)> attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        WriteSnapshot(destination, fromAddress, toAddresses, ccAddresses, bccAddresses, replyToAddresses, subject,
            date, bodyText, bodyHtml, internetMessageId, references,
            attachments.Select(a => new OutboundAttachment(a.FileName, a.ContentType, a.Content)).ToList());
    }

    internal static void WriteSnapshot(
        Stream destination,
        string fromAddress,
        IReadOnlyList<string> toAddresses,
        IReadOnlyList<string> ccAddresses,
        IReadOnlyList<string> bccAddresses,
        IReadOnlyList<string> replyToAddresses,
        string subject,
        DateTimeOffset date,
        string? bodyText,
        string? bodyHtml,
        string? internetMessageId,
        IReadOnlyList<string> references,
        IReadOnlyList<OutboundAttachment> attachments)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(toAddresses);
        ArgumentNullException.ThrowIfNull(ccAddresses);
        ArgumentNullException.ThrowIfNull(bccAddresses);
        ArgumentNullException.ThrowIfNull(replyToAddresses);
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(attachments);

        using var mime = new MimeMessage();
        AddAddresses(mime.From, [fromAddress]);
        AddAddresses(mime.To, toAddresses);
        AddAddresses(mime.Cc, ccAddresses);
        AddAddresses(mime.Bcc, bccAddresses);
        AddAddresses(mime.ReplyTo, replyToAddresses);
        mime.Subject = subject ?? string.Empty;
        mime.Date = date;
        if (!string.IsNullOrWhiteSpace(internetMessageId))
        {
            mime.MessageId = internetMessageId.Trim().Trim('<', '>');
        }

        foreach (var reference in references)
        {
            if (!string.IsNullOrWhiteSpace(reference))
            {
                mime.References.Add(reference.Trim().Trim('<', '>'));
            }
        }

        mime.Body = CreateBody(bodyText ?? string.Empty, bodyHtml, attachments);
        mime.WriteTo(destination);
    }

    internal static MimeEntity CreateBody(string text, string? html, IReadOnlyList<OutboundAttachment> attachments)
    {
        if (attachments.Count == 0 && string.IsNullOrEmpty(html))
            return new TextPart("plain") { Text = text };

        var builder = new BodyBuilder { TextBody = text, HtmlBody = string.IsNullOrEmpty(html) ? null : html };
        var referenced = html is not null && attachments.Any(a => a.ContentId != null)
            ? HtmlCidInliner.References(html)
            : null;
        if (referenced is { Count: > 0 })
        {
            // A duplicate ID cannot identify either file reliably.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in attachments)
                if (item.ContentId is { } key && !seen.Add(HtmlCidInliner.Normalize(key)))
                    referenced.Remove(HtmlCidInliner.Normalize(key));
        }
        foreach (var attachment in attachments)
        {
            var type = string.IsNullOrWhiteSpace(attachment.ContentType)
                ? new ContentType("application", "octet-stream")
                : ContentType.Parse(attachment.ContentType);
            var name = string.IsNullOrWhiteSpace(attachment.FileName) ? "attachment" : attachment.FileName;
            var id = attachment.ContentId?.Trim().Trim('<', '>');
            // Only the explicit CID in the reviewed HTML can link a resource.
            // An ordinary forward drops the HTML, so keep the file downloadable.
            if (!string.IsNullOrEmpty(id) && referenced?.Contains(id) == true)
            {
                var linked = builder.LinkedResources.Add(name, attachment.Content, type);
                linked.ContentId = id;
            }
            else
            {
                builder.Attachments.Add(name, attachment.Content, type);
            }
        }
        return builder.ToMessageBody();
    }

    private static void AddAddresses(InternetAddressList list, IEnumerable<string> addresses)
    {
        foreach (var address in addresses)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                continue;
            }

            if (MailboxAddress.TryParse(address, out var parsed))
            {
                list.Add(parsed);
            }
        }
    }
}
