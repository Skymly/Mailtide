using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Mailtide.Core.Tests.Protocol;

/// <summary>
/// Minimal SMTP loopback for protocol-port contract tests.
/// </summary>
internal sealed class LoopbackSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly string _username;
    private readonly string _password;
    private readonly List<Task> _connections = [];
    private readonly List<string> _phases = [];
    private bool _rejectAuth;
    private readonly List<string> _acceptedMessages = [];
    private readonly List<string[]> _acceptedRecipients = [];
    private readonly object _gate = new();
    private readonly List<string> _envelopeSenders = [];
    private int _completeData;
    private int _internationalEnvelopes;

    public int InternationalEnvelopes => Volatile.Read(ref _internationalEnvelopes);

    public IReadOnlyList<string> EnvelopeSenders
    {
        get { lock (_gate) return _envelopeSenders.ToArray(); }
    }

    public int CompleteData => Volatile.Read(ref _completeData);

    private LoopbackSmtpServer(
        TcpListener listener,
        string username,
        string password,
        bool rejectAuth)
    {
        _listener = listener;
        _username = username;
        _password = password;
        _rejectAuth = rejectAuth;
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    public int Port { get; }

    public LoopbackAuthentication Authentication { get; } = new();

    public IReadOnlyList<string> Phases
    {
        get { lock (_gate) return _phases.ToArray(); }
    }

    private void Mark(string phase)
    {
        // Do not log commands containing authentication material.
        lock (_gate) _phases.Add(phase);
    }

    public bool RejectAuthentication { get => _rejectAuth; set => _rejectAuth = value; }
    public bool CloseAtGreeting { get; set; }
    public int RejectRecipient { get; set; }
    public bool DisconnectBeforeData { get; set; }
    public bool RejectData { get; set; }
    public bool DisconnectDuringData { get; set; }
    public string? BrokenReply { get; set; }

    public bool SupportsUtf8 { get; set; }

    public bool DisconnectBeforeRecipient { get; set; }

    public bool RejectMessage { get; set; }

    public bool DropAcknowledgement { get; set; }

    public TaskCompletionSource? ReleaseAcknowledgement { get; set; }

    public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource? ReleaseQuit { get; set; }

    public TaskCompletionSource QuitReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string[]> AcceptedRecipients
    {
        get
        {
            lock (_gate)
                return _acceptedRecipients.ToList();
        }
    }

    public IReadOnlyList<string> AcceptedMessages
    {
        get
        {
            lock (_gate)
            {
                return _acceptedMessages.ToList();
            }
        }
    }

    public static LoopbackSmtpServer Start(
        string username = "alice@example.com",
        string password = "s3cret-password",
        bool rejectAuth = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new LoopbackSmtpServer(listener, username, password, rejectAuth);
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

        // The accept loop is the sole writer. Observe every handler and
        // close stalled reads before returning the fixture to its caller.
        await Task.WhenAll(_connections).ConfigureAwait(false);
        _cts.Dispose();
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

            _connections.Add(ServeAsync(client, cancellationToken));
        }
    }

    private async Task ServeAsync(TcpClient tcp, CancellationToken token)
    {
        using var release = token.Register(tcp.Dispose);
        try
        {
            await HandleClientAsync(tcp).ConfigureAwait(false);
        }
        catch (IOException) { /* The client may be canceled during any command. */ }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (InvalidOperationException) when (token.IsCancellationRequested) { }
    }

    private async Task HandleClientAsync(TcpClient tcp)
    {
        using var _ = tcp;
        await using var stream = tcp.GetStream();
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, bufferSize: 1024, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true,
        };

        Mark("connect");
        if (CloseAtGreeting)
            return;
        await writer.WriteLineAsync("220 localhost ESMTP").ConfigureAwait(false);
        var data = new StringBuilder();
        var recipients = new List<string>();

        while (true)
        {
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                return;
            }

            var upper = line.ToUpperInvariant();
            if (upper.StartsWith("AUTH ", StringComparison.Ordinal)) Mark("auth");
            if (upper.StartsWith("EHLO", StringComparison.Ordinal) || upper.StartsWith("HELO", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("250-localhost").ConfigureAwait(false);
                await writer.WriteLineAsync($"250-AUTH {Authentication.SmtpMechanisms}").ConfigureAwait(false);
                if (SupportsUtf8)
                    await writer.WriteLineAsync("250-SMTPUTF8").ConfigureAwait(false);
                await writer.WriteLineAsync("250-8BITMIME").ConfigureAwait(false);
                await writer.WriteLineAsync("250 OK").ConfigureAwait(false);
            }
            else if (upper.StartsWith("AUTH XOAUTH2", StringComparison.Ordinal))
            {
                var valid = await Authentication.AcceptOAuthAsync(line, "334", reader, writer, _username, _password)
                    .ConfigureAwait(false);
                await writer.WriteLineAsync(valid && !_rejectAuth
                    ? "235 Authentication successful"
                    : "535 Authentication failed").ConfigureAwait(false);
            }
            else if (upper.StartsWith("AUTH ", StringComparison.Ordinal) && !Authentication.AllowPassword())
            {
                await writer.WriteLineAsync("535 Password authentication disabled").ConfigureAwait(false);
            }
            else if (upper.StartsWith("AUTH PLAIN", StringComparison.Ordinal))
            {
                string? payload = null;
                var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length >= 3)
                {
                    payload = tokens[2];
                }
                else
                {
                    await writer.WriteLineAsync("334").ConfigureAwait(false);
                    payload = await reader.ReadLineAsync().ConfigureAwait(false);
                }

                if (_rejectAuth || !CredentialsMatchPlain(payload))
                {
                    await writer.WriteLineAsync("535 Authentication failed").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync("235 Authentication successful").ConfigureAwait(false);
                }
            }
            else if (upper.StartsWith("AUTH LOGIN", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("334 VXNlcm5hbWU6").ConfigureAwait(false);
                var userB64 = await reader.ReadLineAsync().ConfigureAwait(false);
                await writer.WriteLineAsync("334 UGFzc3dvcmQ6").ConfigureAwait(false);
                var passB64 = await reader.ReadLineAsync().ConfigureAwait(false);
                var user = DecodeBase64(userB64);
                var pass = DecodeBase64(passB64);
                if (_rejectAuth || user != _username || pass != _password)
                {
                    await writer.WriteLineAsync("535 Authentication failed").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync("235 Authentication successful").ConfigureAwait(false);
                }
            }
            else if (upper.StartsWith("MAIL FROM", StringComparison.Ordinal) || upper == "RSET")
            {
                if (upper.StartsWith("MAIL FROM", StringComparison.Ordinal))
                {
                    Mark("mail");
                    if (line.Contains(" SMTPUTF8", StringComparison.OrdinalIgnoreCase))
                        Interlocked.Increment(ref _internationalEnvelopes);
                    lock (_gate) _envelopeSenders.Add(line.Split('<')[1].Split('>')[0]);
                }
                recipients.Clear();
                await writer.WriteLineAsync("250 OK").ConfigureAwait(false);
            }
            else if (upper.StartsWith("RCPT TO", StringComparison.Ordinal))
            {
                Mark("rcpt");
                if (DisconnectBeforeRecipient)
                    return;
                if (RejectRecipient == recipients.Count + 1)
                {
                    Mark("rcpt-550");
                    await writer.WriteLineAsync("550 No such mailbox").ConfigureAwait(false);
                    continue;
                }
                recipients.Add(line.Split('<')[1].Split('>')[0]);
                await writer.WriteLineAsync("250 OK").ConfigureAwait(false);
            }
            else if (upper == "DATA")
            {
                Mark("data");
                if (DisconnectBeforeData)
                    return;
                if (RejectData)
                {
                    Mark("data-451");
                    await writer.WriteLineAsync("451 Try again later").ConfigureAwait(false);
                    continue;
                }
                await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>").ConfigureAwait(false);
                data.Clear();
                while (true)
                {
                    var dataLine = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (dataLine is null)
                    {
                        return;
                    }

                    if (dataLine == ".")
                    {
                        break;
                    }

                    if (DisconnectDuringData && data.Length >= 1024)
                    {
                        Mark("partial");
                        return;
                    }
                    data.Append(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine)
                        .Append("\r\n");
                }

                Mark("terminator");
                Interlocked.Increment(ref _completeData);
                if (RejectMessage)
                {
                    await writer.WriteLineAsync("554 Rejected for testing").ConfigureAwait(false);
                    continue;
                }
                lock (_gate)
                {
                    _acceptedMessages.Add(data.ToString());
                    _acceptedRecipients.Add(recipients.ToArray());
                }

                Mark("accepted");
                Accepted.TrySetResult();
                if (ReleaseAcknowledgement is { } release)
                    await release.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                if (DropAcknowledgement)
                    return;
                if (BrokenReply is { } broken)
                {
                    Mark("broken");
                    await writer.WriteAsync(broken).ConfigureAwait(false);
                    return;
                }
                Mark("reply");
                await writer.WriteLineAsync("250 OK: queued").ConfigureAwait(false);
            }
            else if (upper == "QUIT")
            {
                QuitReceived.TrySetResult();
                if (ReleaseQuit is { } held)
                {
                    await held.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                    return;
                }
                await writer.WriteLineAsync("221 Bye").ConfigureAwait(false);
                return;
            }
            else
            {
                await writer.WriteLineAsync("250 OK").ConfigureAwait(false);
            }
        }
    }

    private bool CredentialsMatchPlain(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        var decoded = DecodeBase64(payload);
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
}
