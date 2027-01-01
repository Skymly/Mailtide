using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Mailtide.Core.Tests.Protocol;

/// <summary>
/// Minimal IMAP4rev1 loopback for protocol-port contract tests.
/// Speaks enough of the wire protocol for MailKitLite connect/list/fetch.
/// </summary>
internal sealed partial class LoopbackImapServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly List<Task> _sessions = [];
    private int _activeSessions, _bodyRequests, _bodyCommands;
    private ImapSchedule? _schedule;
    public ImapSchedule Schedule => LazyInitializer.EnsureInitialized(ref _schedule);
    public TimeSpan ResponseDelay { get; set; }
    private long _delayTicks;
    public TimeSpan MeasuredDelay => TimeSpan.FromTicks(Interlocked.Read(ref _delayTicks));

    public int ActiveSessions => Volatile.Read(ref _activeSessions);
    public int BodyCommands => Volatile.Read(ref _bodyCommands);
    public int BodyRequests => Volatile.Read(ref _bodyRequests);
    public Action<IReadOnlyCollection<uint>>? ObserveBodyRequest { get; set; }
    private readonly List<SeededMailbox> _mailboxes;
    private readonly string _username;
    private readonly string _password;
    private readonly bool _rejectAuth;
    private readonly bool _dropOnIdle;

    private int _appendCommands;
    public int AppendCommands => Volatile.Read(ref _appendCommands);

    public string? LastCreateArgument { get; private set; }

    private LoopbackImapServer(
        TcpListener listener,
        IEnumerable<SeededMailbox> mailboxes,
        string username,
        string password,
        bool rejectAuth,
        bool dropOnIdle)
    {
        _listener = listener;
        _mailboxes = mailboxes.ToList();
        _username = username;
        _password = password;
        _rejectAuth = rejectAuth;
        _dropOnIdle = dropOnIdle;
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    public int Port { get; }

    public LoopbackAuthentication Authentication { get; } = new();

    public TaskCompletionSource LogoutReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource? ReleaseLogout { get; set; }

    public static LoopbackImapServer Start(
        IEnumerable<SeededMailbox> mailboxes,
        string username = "alice@example.com",
        string password = "s3cret-password",
        bool rejectAuth = false,
        bool dropOnIdle = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new LoopbackImapServer(listener, mailboxes, username, password, rejectAuth, dropOnIdle);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        try { await Task.WhenAll(_sessions).ConfigureAwait(false); }
        finally { _cts.Dispose(); }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            int session = _sessions.Count + 1;
            _sessions.Add(RunSessionAsync(client, session, cancellationToken));
        }
    }

    private async Task RunSessionAsync(TcpClient tcp, int session, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeSessions);
        using var closer = ct.Register(static s => ((TcpClient)s!).Dispose(), tcp);
        try { await HandleClientAsync(tcp, session).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) { } // A cancelled client can close during a response.
        catch (IOException ex) when (ex.InnerException is SocketException || ct.IsCancellationRequested) { }
        finally { Interlocked.Decrement(ref _activeSessions); }
    }

    private async Task HandleClientAsync(TcpClient tcp, int session)
    {
        using var _ = tcp;
        tcp.NoDelay = true;
        await using var stream = new MeasuredStream(tcp.GetStream(), this);
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, bufferSize: 1024, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true,
        };

        await writer.WriteLineAsync($"* OK [CAPABILITY IMAP4rev1 {Authentication.ImapCapabilities} NAMESPACE] IMAP ready")
            .ConfigureAwait(false);

        string? selectedPath = null;
        string? previousPage = null;

        while (true)
        {
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                return;
            }

            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            var tag = parts[0];
            var command = parts.Length > 1 ? parts[1] : string.Empty;
            var upper = command.ToUpperInvariant();
            Interlocked.Increment(ref _commands);
            var body = upper.Contains("BODY.PEEK[]", StringComparison.Ordinal)
                || upper.Contains("BODY[]", StringComparison.Ordinal);
            var bodyUids = body ? ParseUidSet(upper) : null;
            if (body)
            {
                Interlocked.Increment(ref _bodyCommands);
                Interlocked.Add(ref _bodyRequests, bodyUids?.Count ?? 1);
                if (bodyUids is not null) ObserveBodyRequest?.Invoke(bodyUids);
            }
            if (ResponseDelay > TimeSpan.Zero)
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                await Task.Delay(ResponseDelay, _cts.Token).ConfigureAwait(false);
                Interlocked.Add(ref _delayTicks, System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks);
            }
            var reply = ImapReply.Normal;
            if (Volatile.Read(ref _schedule) is { } schedule)
            {
                reply = await schedule.ReachAsync(session, ImapSchedule.Classify(upper, body), _cts.Token)
                    .ConfigureAwait(false);
                if (reply == ImapReply.Disconnect) return;
                if (reply is ImapReply.Refuse or ImapReply.Unavailable or ImapReply.LoginExpired)
                {
                    var code = reply switch
                    {
                        ImapReply.Unavailable => "UNAVAILABLE",
                        ImapReply.LoginExpired => "AUTHENTICATIONFAILED",
                        _ => "NOPERM",
                    };
                    await writer.WriteLineAsync($"{tag} NO [{code}] Request refused");
                    continue;
                }
                if (reply == ImapReply.ReportEpoch)
                    await writer.WriteLineAsync($"* OK [UIDVALIDITY {Snapshot(selectedPath!).UidValidity}] New epoch");
            }

            if (upper.StartsWith("APPEND ", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _appendCommands);
                await writer.WriteLineAsync($"{tag} BAD APPEND not supported").ConfigureAwait(false);
            }
            else if (upper.StartsWith("AUTHENTICATE XOAUTH2", StringComparison.Ordinal))
            {
                var valid = await Authentication.AcceptOAuthAsync(command, "+", reader, writer, _username, _password)
                    .ConfigureAwait(false);
                await writer.WriteLineAsync(valid && !_rejectAuth
                    ? $"{tag} OK AUTHENTICATE completed"
                    : $"{tag} NO AUTHENTICATE failed").ConfigureAwait(false);
            }
            else if ((upper.StartsWith("AUTHENTICATE ", StringComparison.Ordinal)
                     || upper.StartsWith("LOGIN ", StringComparison.Ordinal)) && !Authentication.AllowPassword())
            {
                await writer.WriteLineAsync($"{tag} NO Password authentication disabled").ConfigureAwait(false);
            }
            else if (upper.StartsWith("AUTHENTICATE PLAIN", StringComparison.Ordinal))
            {
                string? payload = null;
                var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length >= 3)
                {
                    payload = tokens[2];
                }
                else
                {
                    await writer.WriteLineAsync("+").ConfigureAwait(false);
                    payload = await reader.ReadLineAsync().ConfigureAwait(false);
                }

                if (_rejectAuth || !CredentialsMatchPlain(payload))
                {
                    await writer.WriteLineAsync($"{tag} NO AUTHENTICATE failed").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync($"{tag} OK AUTHENTICATE completed").ConfigureAwait(false);
                }
            }
            else if (upper.StartsWith("AUTHENTICATE LOGIN", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("+ VXNlcm5hbWU6").ConfigureAwait(false);
                var userB64 = await reader.ReadLineAsync().ConfigureAwait(false);
                await writer.WriteLineAsync("+ UGFzc3dvcmQ6").ConfigureAwait(false);
                var passB64 = await reader.ReadLineAsync().ConfigureAwait(false);
                var user = DecodeBase64(userB64);
                var pass = DecodeBase64(passB64);
                if (_rejectAuth || user != _username || pass != _password)
                {
                    await writer.WriteLineAsync($"{tag} NO AUTHENTICATE failed").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync($"{tag} OK AUTHENTICATE completed").ConfigureAwait(false);
                }
            }
            else if (upper.StartsWith("LOGIN ", StringComparison.Ordinal))
            {
                if (_rejectAuth)
                {
                    await writer.WriteLineAsync($"{tag} NO LOGIN failed").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync($"{tag} OK LOGIN completed").ConfigureAwait(false);
                }
            }
            else if (upper.StartsWith("CAPABILITY", StringComparison.Ordinal))
            {
                var move = DisableMove ? "" : " MOVE";
                var uidPlus = DisableUidPlus ? "" : " UIDPLUS";
                await writer.WriteLineAsync($"* CAPABILITY IMAP4rev1 IDLE{move}{uidPlus} UNSELECT {Authentication.ImapCapabilities} NAMESPACE")
                    .ConfigureAwait(false);
                await writer.WriteLineAsync($"{tag} OK CAPABILITY completed").ConfigureAwait(false);
            }
            else if (upper.StartsWith("NAMESPACE", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("* NAMESPACE ((\"\" \"/\")) NIL NIL").ConfigureAwait(false);
                await writer.WriteLineAsync($"{tag} OK NAMESPACE completed").ConfigureAwait(false);
            }
            else if (upper.StartsWith("DELETE ", StringComparison.Ordinal) || upper.StartsWith("RENAME ", StringComparison.Ordinal))
            {
                var ok = reply == ImapReply.NoEffect || ChangeFolder(command, upper.StartsWith("RENAME ", StringComparison.Ordinal));
                if (reply == ImapReply.LoseReply) return;
                await writer.WriteLineAsync($"{tag} {(ok ? "OK" : "NO")} mutation");
            }
            else if (upper.StartsWith("CREATE", StringComparison.Ordinal))
            {
                var argument = command.Length > 6 ? command[6..].Trim() : string.Empty;
                var name = Unquote(argument);
                LastCreateArgument = name;
                var path = name.TrimEnd('/');
                IReadOnlyList<string> attrs = name.EndsWith('/')
                    ? ["Noselect"]
                    : [];
                if (FindMailbox(path) != null)
                {
                    await writer.WriteLineAsync($"{tag} NO already exists");
                    continue;
                }
                if (reply != ImapReply.NoEffect)
                    lock (_mailboxes)
                        _mailboxes.Add(new SeededMailbox(path, attrs, []));
                if (reply == ImapReply.LoseReply) return;
                await writer.WriteLineAsync($"{tag} OK CREATE completed").ConfigureAwait(false);
            }
            else if (upper.StartsWith("LIST", StringComparison.Ordinal))
            {
                SeededMailbox[] snapshot;
                lock (_mailboxes)
                    snapshot = _mailboxes.ToArray();
                if (reply == ImapReply.OmitLast) snapshot = snapshot.SkipLast(1).ToArray();
                foreach (var mailbox in snapshot)
                {
                    var attrs = string.Join(' ', mailbox.Attributes.Select(a => "\\" + a));
                    if (attrs.Length == 0)
                    {
                        attrs = "\\HasNoChildren";
                    }
                    else if (!mailbox.Attributes.Contains("HasNoChildren", StringComparer.OrdinalIgnoreCase))
                    {
                        attrs += " \\HasNoChildren";
                    }

                    await writer.WriteLineAsync($"* LIST ({attrs}) \"/\" \"{mailbox.Path}\"")
                        .ConfigureAwait(false);
                }

                await writer.WriteLineAsync($"{tag} OK LIST completed").ConfigureAwait(false);
            }
            else if (upper.StartsWith("STATUS ", StringComparison.Ordinal))
            {
                var path = Unquote(command[7..command.LastIndexOf('(')]);
                var mailbox = FindMailbox(path);
                if (mailbox is null)
                {
                    await writer.WriteLineAsync($"{tag} NO Missing mailbox");
                    continue;
                }
                await writer.WriteLineAsync($"* STATUS \"{path}\" (UIDVALIDITY {mailbox.UidValidity})");
                await writer.WriteLineAsync($"{tag} OK STATUS completed");
            }
            else if (upper == "IDLE")
            {
                var mailbox = FindMailbox(selectedPath);
                var count = mailbox?.Messages.Count ?? 0;
                await writer.WriteLineAsync("+ idling").ConfigureAwait(false);
                if (reply == ImapReply.EndIdle)
                {
                    await writer.WriteLineAsync($"{tag} OK IDLE terminated");
                    continue;
                }
                if (_dropOnIdle)
                {
                    return;
                }

                await writer.WriteLineAsync($"* {count + 1} EXISTS").ConfigureAwait(false);
                while (true)
                {
                    var done = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (done is null) return;
                    if (done.Equals("DONE", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref _commands);
                        if (_schedule is { } idlePlan)
                            await idlePlan.ReachAsync(session, ImapOperation.Done, _cts.Token).ConfigureAwait(false);
                        break;
                    }
                }

                await writer.WriteLineAsync($"{tag} OK IDLE terminated").ConfigureAwait(false);
            }
            else if (upper.StartsWith("SELECT ", StringComparison.Ordinal)
                     || upper.StartsWith("EXAMINE ", StringComparison.Ordinal))
            {
                previousPage = null;
                selectedPath = Unquote(command.Split(' ', 2)[1]);
                var mailbox = FindMailbox(selectedPath);
                var count = mailbox?.Messages.Count ?? 0;
                await writer.WriteLineAsync($"* {count} EXISTS").ConfigureAwait(false);
                await writer.WriteLineAsync("* 0 RECENT").ConfigureAwait(false);
                await writer.WriteLineAsync($"* OK [UIDVALIDITY {mailbox?.UidValidity}] UIDs valid").ConfigureAwait(false);
                await writer.WriteLineAsync($"* OK [UIDNEXT {mailbox?.UidNext}] Predicted next UID")
                    .ConfigureAwait(false);
                await writer.WriteLineAsync("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)")
                    .ConfigureAwait(false);
                await writer.WriteLineAsync("* OK [PERMANENTFLAGS (\\Deleted \\Seen \\Flagged \\*)] Limited")
                    .ConfigureAwait(false);
                var access = upper.StartsWith("EXAMINE", StringComparison.Ordinal) ? "READ-ONLY" : "READ-WRITE";
                await writer.WriteLineAsync($"{tag} OK [{access}] completed").ConfigureAwait(false);
            }
            else if (upper is "UNSELECT" or "CLOSE")
            {
                selectedPath = null;
                await writer.WriteLineAsync($"{tag} OK {upper} completed");
            }
            else if (upper.StartsWith("UID SEARCH ", StringComparison.Ordinal))
            {
                var uids = FindMailbox(selectedPath)!.Messages.Select(m => m.Uid);
                if (reply == ImapReply.Reverse) uids = uids.Reverse();
                if (reply == ImapReply.OmitLast || selectedPath == IncompleteSearchPath)
                    uids = uids.SkipLast(1);
                await writer.WriteLineAsync(("* SEARCH " + string.Join(' ', uids)).TrimEnd());
                await writer.WriteLineAsync($"{tag} OK SEARCH completed");
            }
            else if (upper.StartsWith("UID MOVE ", StringComparison.Ordinal)
                     || upper.StartsWith("UID COPY ", StringComparison.Ordinal))
            {
                var args = command.Split(' ', 4);
                var uid = uint.Parse(args[2]);
                var copy = args[1].Equals("COPY", StringComparison.OrdinalIgnoreCase);
                var result = Transfer(selectedPath!, uid, Unquote(args[3]), copy);
                if (result is not { } moved)
                {
                    await writer.WriteLineAsync($"{tag} NO Transfer failed");
                    continue;
                }
                if (reply == ImapReply.LoseReply) return;
                if (copy)
                {
                    await writer.WriteLineAsync($"{tag} OK [COPYUID {moved.Epoch} {uid} {moved.Uid}] Copied");
                    continue;
                }
                await writer.WriteLineAsync($"* OK [COPYUID {moved.Epoch} {uid} {moved.Uid}] Moved");
                await writer.WriteLineAsync($"* {moved.Sequence} EXPUNGE");
                await writer.WriteLineAsync($"{tag} OK MOVE completed");
            }
            else if (upper.Contains("FETCH", StringComparison.Ordinal))
            {
                var requested = reply == ImapReply.ReplayPage
                    ? previousPage ?? throw new InvalidOperationException("Missing previous summary request.") : upper;
                if (!body) previousPage = upper;
                if (!await FetchAsync(writer, stream, selectedPath!, requested, body, reply, bodyUids))
                    return;
                await writer.WriteLineAsync($"{tag} OK FETCH completed");
            }
            else if (upper.StartsWith("UID STORE ", StringComparison.Ordinal))
            {
                var args = upper.Split(' ', 5);
                var request = Interlocked.Increment(ref _stores);
                var star = args[4].Contains("\\FLAGGED", StringComparison.Ordinal);
                if (!RejectStore && args[4].Contains("\\DELETED", StringComparison.Ordinal))
                {
                    if (reply != ImapReply.NoEffect)
                        SetDeleted(selectedPath!, ParseUidSet(command)!, args[3].StartsWith('+'));
                }
                else if (RejectStore || !Store(selectedPath!, uint.Parse(args[2]), star, args[3].StartsWith('+')))
                {
                    await writer.WriteLineAsync($"{tag} NO STORE failed");
                    continue;
                }
                if (request == DropAfterStoreNumber)
                    return;
                await writer.WriteLineAsync($"{tag} OK STORE completed");
            }
            else if (upper == "EXPUNGE" || upper.StartsWith("UID EXPUNGE ", StringComparison.Ordinal))
            {
                if (upper == "EXPUNGE") ++PlainExpunges;
                if (reply != ImapReply.NoEffect)
                    foreach (int sequence in Expunge(selectedPath!, ParseUidSet(command)))
                        await writer.WriteLineAsync($"* {sequence} EXPUNGE");
                if (reply == ImapReply.LoseReply) return;
                await writer.WriteLineAsync($"{tag} OK EXPUNGE completed");
            }
            else if (upper.StartsWith("LOGOUT", StringComparison.Ordinal))
            {
                LogoutReceived.TrySetResult();
                if (ReleaseLogout is { } held)
                {
                    await held.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                    return;
                }
                await writer.WriteLineAsync("* BYE").ConfigureAwait(false);
                await writer.WriteLineAsync($"{tag} OK LOGOUT completed").ConfigureAwait(false);
                return;
            }
            else
            {
                await writer.WriteLineAsync($"{tag} OK completed").ConfigureAwait(false);
            }
        }
    }

    private SeededMailbox? FindMailbox(string? path)
    {
        if (path is null)
        {
            return null;
        }

        lock (_mailboxes)
            return _mailboxes.FirstOrDefault(m =>
                string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    private bool CredentialsMatchPlain(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        var decoded = DecodeBase64(payload);
        // PLAIN: \0 username \0 password
        var pieces = decoded.Split('\0');
        if (pieces.Length < 3)
        {
            return false;
        }

        return pieces[^2] == _username && pieces[^1] == _password;
    }

    private static string DecodeBase64(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    private static HashSet<uint>? ParseUidSet(string command)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            command,
            @"UID\s+(?:FETCH|STORE|EXPUNGE)\s+([\d:,]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        var uids = new HashSet<uint>();
        foreach (var part in match.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split(':');
            if (bounds.Length == 1 && uint.TryParse(bounds[0], out var one))
            {
                uids.Add(one);
            }
            else if (bounds.Length == 2
                     && uint.TryParse(bounds[0], out var start)
                     && uint.TryParse(bounds[1], out var end))
            {
                // MailKit may encode a newest-first page as "196:5".
                for (var uid = Math.Min(start, end); uid <= Math.Max(start, end) && uid != 0; uid++)
                {
                    uids.Add(uid);
                }
            }
        }

        return uids;
    }
    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value[1..^1];
        }

        return value;
    }
}

internal sealed record SeededMailbox(
    string Path,
    IReadOnlyList<string> Attributes,
    IReadOnlyList<SeededImapMessage> Messages)
{
    public uint UidValidity { get; init; } = 1;
    public uint UidNext { get; init; } = Messages.Count == 0 ? 1 : Messages.Max(m => m.Uid) + 1;
}

internal sealed record SeededImapMessage(
    uint Uid,
    string Subject,
    string From,
    DateTimeOffset InternalDate,
    bool IsRead,
    string BodyText,
    IReadOnlyList<SeededImapAttachment>? Attachments = null)
{
    public bool IsFlagged { get; init; }

    public bool Deleted { get; init; }

    public string? HtmlBody { get; init; }

    public string? InternetMessageId { get; init; }

    // Use an exact wire literal for independent MIME tests only.
    public byte[]? MimeBytes { get; init; }

    public string? ReferencesHeader { get; init; }

    public string? To { get; init; }

    public string? Bcc { get; init; }

    public string? ReplyTo { get; init; }

    private string ThreadHeaders
    {
        get
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(InternetMessageId))
            {
                sb.Append("Message-ID: ").Append(InternetMessageId).Append("\r\n");
            }

            if (!string.IsNullOrWhiteSpace(ReferencesHeader))
            {
                sb.Append("References: ").Append(ReferencesHeader).Append("\r\n");
            }

            if (!string.IsNullOrWhiteSpace(To))
            {
                sb.Append("To: ").Append(To).Append("\r\n");
            }

            if (!string.IsNullOrWhiteSpace(Bcc))
            {
                sb.Append("Bcc: ").Append(Bcc).Append("\r\n");
            }

            if (!string.IsNullOrWhiteSpace(ReplyTo))
            {
                sb.Append("Reply-To: ").Append(ReplyTo).Append("\r\n");
            }

            return sb.ToString();
        }
    }

    private static string TextPart(string kind, string text)
    {
        var header = $"Content-Type: text/{kind}; charset=utf-8\r\n";
        return Ascii.IsValid(text)
            ? header + "\r\n" + text + "\r\n"
            : header + "Content-Transfer-Encoding: base64\r\n\r\n"
              + Convert.ToBase64String(Encoding.UTF8.GetBytes(text), Base64FormattingOptions.InsertLineBreaks) + "\r\n";
    }

    public string Rfc822
    {
        get
        {
            if (Attachments is { Count: > 0 })
            {
                var boundary = "mailtide-boundary";
                var sb = new StringBuilder();
                sb.Append("From: ").Append(From).Append("\r\n");
                sb.Append("Subject: ").Append(Subject).Append("\r\n");
                sb.Append("Date: ").Append(InternalDate.UtcDateTime.ToString("r")).Append("\r\n");
                sb.Append(ThreadHeaders);
                sb.Append("MIME-Version: 1.0\r\n");
                sb.Append("Content-Type: multipart/mixed; boundary=\"").Append(boundary).Append("\"\r\n");
                sb.Append("\r\n");
                sb.Append("--").Append(boundary).Append("\r\n");
                sb.Append(TextPart("plain", BodyText));
                foreach (var attachment in Attachments)
                {
                    sb.Append("--").Append(boundary).Append("\r\n");
                    sb.Append("Content-Type: ").Append(attachment.ContentType).Append("\r\n");
                    sb.Append("Content-Transfer-Encoding: base64\r\n");
                    if (!string.IsNullOrWhiteSpace(attachment.ContentId))
                    {
                        sb.Append("Content-ID: <").Append(attachment.ContentId).Append(">\r\n");
                    }

                    sb.Append("Content-Disposition: attachment; filename=\"")
                        .Append(attachment.FileName)
                        .Append('"');
                    if (attachment.DeclaredSize is long declaredSize)
                    {
                        sb.Append("; size=").Append(declaredSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }

                    sb.Append("\r\n\r\n");
                    sb.Append(Convert.ToBase64String(attachment.Content)).Append("\r\n");
                }

                sb.Append("--").Append(boundary).Append("--\r\n");
                return sb.ToString();
            }

            if (!string.IsNullOrEmpty(HtmlBody) && string.IsNullOrEmpty(BodyText))
            {
                return
                    $"From: {From}\r\n" +
                    $"Subject: {Subject}\r\n" +
                    $"Date: {InternalDate.UtcDateTime:r}\r\n" +
                    ThreadHeaders +
                    "MIME-Version: 1.0\r\n" +
                    TextPart("html", HtmlBody);
            }

            return
                $"From: {From}\r\n" +
                $"Subject: {Subject}\r\n" +
                $"Date: {InternalDate.UtcDateTime:r}\r\n" +
                ThreadHeaders +
                "MIME-Version: 1.0\r\n" +
                TextPart("plain", BodyText);
        }
    }
}

internal sealed record SeededImapAttachment(
    string FileName,
    string ContentType,
    byte[] Content)
{
    public string? ContentId { get; init; }

    public long? DeclaredSize { get; init; }
}
