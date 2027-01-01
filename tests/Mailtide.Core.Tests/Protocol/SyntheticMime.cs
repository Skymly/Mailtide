using System.Text;

namespace Mailtide.Core.Tests.Protocol;

// Independent MIME literals for the loopback IMAP server. We control both the
// wire encoding and the actual bytes without going through the app's composer.
internal static class SyntheticMime
{
    internal sealed record Part(string Name, byte[] Bytes, long? Declared = null, bool Wrap = true,
        string Type = "application/octet-stream", string? Id = null, string Disposition = "attachment");

    internal static byte[] Data(int count, int seed)
    {
        var data = new byte[count];
        for (var i = 0; i < count; i++) data[i] = (byte)((i * 17 + seed) % 251);
        return data;
    }

    internal static byte[] Envelope(string text, params Part[] parts)
    {
        var capacity = parts.Sum(p => (p.Bytes.Length + 2) / 3 * 4 + 2 * (p.Bytes.Length / 57 + 1) + 512);
        using var wire = new MemoryStream(capacity + 2048);
        void Write(string line) => wire.Write(Encoding.ASCII.GetBytes(line + "\r\n"));
        Write("From: Ada <shared@example.invalid>");
        Write("To: Worker <target@example.invalid>");
        Write("Subject: Invoice");
        Write("Message-ID: <invoice@local.invalid>");
        Write("Date: Mon, 01 Jan 2024 10:01:00 +0000");
        Write("MIME-Version: 1.0");
        Write("Content-Type: multipart/mixed; boundary=synthetic_parts");
        Write("");
        Write("--synthetic_parts");
        Write("Content-Type: text/plain; charset=utf-8");
        Write("Content-Transfer-Encoding: base64");
        Write("");
        Write(Convert.ToBase64String(Encoding.UTF8.GetBytes(text), Base64FormattingOptions.InsertLineBreaks));
        foreach (var part in parts)
        {
            Write("--synthetic_parts");
            Write($"Content-Type: {part.Type}");
            if (part.Id is not null) Write($"Content-ID: <{part.Id}>");
            var size = part.Declared is { } declared ? $"; size={declared}" : "";
            Write($"Content-Disposition: {part.Disposition}; filename*=utf-8''{Uri.EscapeDataString(part.Name)}{size}");
            Write("Content-Transfer-Encoding: base64");
            Write("");
            // A whole number of lines per block keeps peak memory independent
            // of any additional full base64 string (e.g. for a 25 MiB part).
            const int block = 57 * 256;
            for (var offset = 0; offset < part.Bytes.Length; offset += block)
            {
                var n = Math.Min(block, part.Bytes.Length - offset);
                var encoded = Convert.ToBase64String(part.Bytes, offset, n,
                    part.Wrap ? Base64FormattingOptions.InsertLineBreaks : Base64FormattingOptions.None);
                wire.Write(Encoding.ASCII.GetBytes(encoded));
                if (part.Wrap || offset + n == part.Bytes.Length) wire.Write("\r\n"u8);
            }
            if (part.Bytes.Length == 0) Write("");
        }
        Write("--synthetic_parts--");
        return wire.ToArray();
    }
}
