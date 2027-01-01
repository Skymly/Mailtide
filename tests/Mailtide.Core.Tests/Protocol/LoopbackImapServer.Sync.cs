using System.Net.Mail;
using System.Text;

namespace Mailtide.Core.Tests.Protocol;

internal sealed partial class LoopbackImapServer
{
    private int _commands, _bodies, _summaries, _stores, _moves, _copies, _expunges;
    private long _receivedBytes, _sentBytes;

    public int DropDuringBodyNumber { get; set; }
    public int DropAfterStoreNumber { get; set; }
    public bool RejectStore { get; set; }
    public bool DisableMove { get; set; }
    public int PlainExpunges { get; private set; }
    public bool DisableUidPlus { get; set; }
    public string? IncompleteSearchPath { get; set; }

    // Count actual IMAP octets at the socket boundary. Do not retain a transcript
    // of AUTH, credentials, Message headers or bodies.
    public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);
    public long SentBytes => Interlocked.Read(ref _sentBytes);
    public int Commands => Volatile.Read(ref _commands);
    public int Bodies => Volatile.Read(ref _bodies);
    public int Summaries => Volatile.Read(ref _summaries);
    public int Stores => Volatile.Read(ref _stores);
    public int Moves => Volatile.Read(ref _moves);
    public int Copies => Volatile.Read(ref _copies);
    public int Expunges => Volatile.Read(ref _expunges);

    public SeededMailbox Snapshot(string path) => FindMailbox(path) ?? throw new KeyNotFoundException();

    public void RemoveMailbox(string path)
    {
        lock (_mailboxes)
            _mailboxes.RemoveAll(box => box.Path == path);
    }

    public void Replace(SeededMailbox mailbox)
    {
        lock (_mailboxes)
            _mailboxes[_mailboxes.IndexOf(Snapshot(mailbox.Path))] = mailbox;
    }

    private bool ChangeFolder(string command, bool rename)
    {
        var args = System.Text.RegularExpressions.Regex.Matches(command, "\"[^\"]*\"|\\S+")
            .Select(match => Unquote(match.Value)).Skip(1).ToArray();
        lock (_mailboxes)
        {
            if (args.Length != (rename ? 2 : 1) || FindMailbox(args[0]) is not { } previous) return false;
            if (rename)
            {
                if (FindMailbox(args[1]) != null) return false;
                _mailboxes[_mailboxes.IndexOf(previous)] = previous with { Path = args[1] };
            }
            else RemoveMailbox(args[0]);
            return true;
        }
    }

    private bool Store(string path, uint uid, bool star, bool value)
    {
        lock (_mailboxes)
        {
            var mailbox = Snapshot(path);
            var messages = mailbox.Messages.ToArray();
            int index = Array.FindIndex(messages, m => m.Uid == uid);
            if (index < 0)
                return false;
            var old = messages[index];
            messages[index] = star ? old with { IsFlagged = value } : old with { IsRead = value };
            Replace(mailbox with { Messages = messages });
            return true;
        }
    }

    private (uint Epoch, uint Uid, int Sequence)? Transfer(string path, uint uid, string destination, bool copy)
    {
        lock (_mailboxes)
        {
            if (copy) Interlocked.Increment(ref _copies);
            else Interlocked.Increment(ref _moves);
            var source = Snapshot(path);
            var target = FindMailbox(destination);
            var messages = source.Messages.ToList();
            int index = messages.FindIndex(m => m.Uid == uid);
            if (target is null || index < 0)
                return null;
            var next = target.UidNext;
            var moved = messages[index] with { Uid = next };
            if (!copy)
            {
                messages.RemoveAt(index);
                Replace(source with { Messages = messages });
            }
            Replace(target with { Messages = [.. target.Messages, moved], UidNext = next + 1 });
            return (target.UidValidity, next, index + 1);
        }
    }

    private void SetDeleted(string path, HashSet<uint> uids, bool value)
    {
        lock (_mailboxes)
        {
            var box = Snapshot(path);
            var updated = box.Messages.Select(m => uids.Contains(m.Uid) ? m with { Deleted = value } : m);
            Replace(box with { Messages = updated.ToArray() });
        }
    }

    private List<int> Expunge(string path, HashSet<uint>? uids)
    {
        lock (_mailboxes)
        {
            Interlocked.Increment(ref _expunges);
            var box = Snapshot(path);
            var messages = box.Messages.ToList();
            var removed = new List<int>();
            for (int i = messages.Count - 1; i >= 0; i--)
            {
                if (!messages[i].Deleted || (uids is not null && !uids.Contains(messages[i].Uid))) continue;
                messages.RemoveAt(i);
                removed.Add(i + 1);
            }
            Replace(box with { Messages = messages });
            return removed;
        }
    }

    private async Task<bool> FetchAsync(StreamWriter writer, Stream stream, string path, string command,
        bool body, ImapReply reply, HashSet<uint>? bodyUids)
    {
        var messages = Snapshot(path).Messages;
        // RFC822.SIZE requests metadata only. Returning a MIME literal here
        // would make even an unchanged sync download every body.
        if (!body)
            Interlocked.Increment(ref _summaries);

        var indexes = MatchingIndexes(messages, bodyUids ?? ParseUidSet(command));
        if (reply == ImapReply.OmitLast) indexes = indexes.SkipLast(1);
        if (reply == ImapReply.Reverse) indexes = indexes.Reverse();
        if (reply == ImapReply.Duplicate) indexes = indexes.Append(indexes.First());
        if (reply == ImapReply.Extra) indexes = indexes.Append(Enumerable.Range(0, messages.Count).Except(indexes).First());
        foreach (var index in indexes)
        {
            var msg = messages[index];
            var flags = ((msg.IsRead ? "\\Seen " : "") + (msg.IsFlagged ? "\\Flagged " : "")
                + (msg.Deleted ? "\\Deleted" : "")).Trim();
            var date = msg.InternalDate.UtcDateTime.ToString("dd-MMM-yyyy HH:mm:ss +0000",
                System.Globalization.CultureInfo.InvariantCulture);
            var header = $"* {index + 1} FETCH (UID {msg.Uid} FLAGS ({flags}) INTERNALDATE \"{date}\"";
            if (!body)
            {
                var envelope = command.Contains("ENVELOPE", StringComparison.Ordinal) ? Envelope(msg) : "";
                var size = reply == ImapReply.OmitSize ? "" : $" RFC822.SIZE {msg.MimeBytes?.Length ?? Encoding.ASCII.GetByteCount(msg.Rfc822)}";
                await writer.WriteLineAsync($"{header}{size}{envelope})");
                continue;
            }

            var request = Interlocked.Increment(ref _bodies);
            var bytes = msg.MimeBytes ?? Encoding.ASCII.GetBytes(msg.Rfc822);
            await writer.WriteLineAsync($"{header} BODY[] {{{bytes.Length}}}");
            if (request == DropDuringBodyNumber)
            {
                await stream.WriteAsync(bytes.AsMemory(0, bytes.Length / 2));
                return false;
            }
            await stream.WriteAsync(bytes);
            await writer.WriteLineAsync(")");
        }
        return true;
    }

    private static string Envelope(SeededImapMessage message)
    {
        var from = new MailAddress(message.From);
        var name = string.IsNullOrEmpty(from.DisplayName) ? "NIL" : $"\"{from.DisplayName}\"";
        var subject = message.Subject.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $" ENVELOPE (NIL \"{subject}\" (({name} NIL \"{from.User}\" \"{from.Host}\")) NIL NIL NIL NIL NIL NIL NIL)";
    }

    private static IEnumerable<int> MatchingIndexes(IReadOnlyList<SeededImapMessage> messages, HashSet<uint>? uids)
    {
        if (uids is null)
        {
            for (int i = 0; i < messages.Count; i++)
                yield return i;
            yield break;
        }

        // IMAP sequence numbers are in UID order. Do not scan the entire
        // fixture for every body request.
        foreach (var uid in uids.Order())
        {
            if (uid > 0 && uid <= messages.Count && messages[(int)uid - 1].Uid == uid)
            {
                yield return (int)uid - 1;
                continue;
            }
            int first = 0, last = messages.Count - 1;
            while (first <= last)
            {
                int index = (first + last) / 2;
                uint current = messages[index].Uid;
                if (current == uid)
                {
                    yield return index;
                    break;
                }
                if (current < uid) first = index + 1;
                else last = index - 1;
            }
        }
    }

    private sealed class MeasuredStream(Stream stream, LoopbackImapServer server) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => stream.Flush();
        public override Task FlushAsync(CancellationToken token) => stream.FlushAsync(token);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var received = stream.Read(buffer, offset, count);
            Interlocked.Add(ref server._receivedBytes, received);
            return received;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var received = await stream.ReadAsync(buffer, token);
            Interlocked.Add(ref server._receivedBytes, received);
            return received;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            stream.Write(buffer, offset, count);
            Interlocked.Add(ref server._sentBytes, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await stream.WriteAsync(buffer, token);
            Interlocked.Add(ref server._sentBytes, buffer.Length);
        }
    }
}
