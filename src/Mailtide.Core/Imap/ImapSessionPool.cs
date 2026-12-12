using Mailtide.Core.Imap;

namespace Mailtide.Core;

/// <summary>
/// Reuses one command IMAP session and one IDLE session per endpoint.
/// Failed sessions are dropped so the next use reconnects.
/// </summary>
internal sealed class ImapSessionPool : IAsyncDisposable
{
    internal static readonly TimeSpan DisposeGateTimeout = TimeSpan.FromSeconds(2);

    public enum Kind
    {
        Command = 0,
        Idle = 1,
    }

    private readonly IImapClientFactory _factory;
    private readonly Lock _lifetime = new();
    private readonly Dictionary<(Kind Kind, CredentialKind Credential, string Key), Slot> _slots = [];
    private readonly CancellationTokenSource _stopping = new();
    private Task? _shutdown;

    public ImapSessionPool(IImapClientFactory factory)
    {
        _factory = factory;
    }

    public Task UseCommandAsync(
        string host,
        int port,
        string username,
        string secret,
        Func<IImapClient, Task> action,
        CancellationToken cancellationToken) =>
        UseAsync(Kind.Command, host, port, username, secret, action, cancellationToken);

    public Task UseIdleAsync(
        string host,
        int port,
        string username,
        string secret,
        Func<IImapClient, Task> action,
        CancellationToken cancellationToken) =>
        UseAsync(Kind.Idle, host, port, username, secret, action, cancellationToken);

    public async Task UseAsync(
        Kind kind,
        string host,
        int port,
        string username,
        string secret,
        Func<IImapClient, Task> action,
        CancellationToken cancellationToken,
        CredentialKind credentialKind = CredentialKind.Password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        ArgumentNullException.ThrowIfNull(action);

        Slot slot;
        CancellationTokenSource waiting;
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            var key = (kind, credentialKind, Key(host, port, username));
            if (!_slots.TryGetValue(key, out var current))
            {
                current = new Slot();
                _slots.Add(key, current);
            }
            slot = current;
            waiting = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, cancellationToken);
        }

        using (waiting)
            await slot.Gate.WaitAsync(waiting.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
            if (slot.Client is null || slot.Secret != secret)
            {
                await DisposeClientAsync(slot).ConfigureAwait(false);
                var client = _factory.Create();
                try
                {
                    if (credentialKind == CredentialKind.OAuth)
                        await client.ConnectWithOAuthAsync(host, port, username, secret, cancellationToken).ConfigureAwait(false);
                    else
                        await client.ConnectAndAuthenticateAsync(host, port, username, secret, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                slot.Client = client;
                slot.Secret = secret;
            }

            try
            {
                // Shutdown may have started during authentication. Do not start
                // an additional command on a session that is being retired.
                ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
                await action(slot.Client).ConfigureAwait(false);
            }
            catch
            {
                await DisposeClientAsync(slot).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetime)
        {
            if (_shutdown is null)
            {
                var slots = _slots.Values.ToArray();
                _slots.Clear();
                _stopping.Cancel();
                _stopping.Dispose();
                _shutdown = DrainAsync(slots);
            }
            return new ValueTask(_shutdown);
        }
    }

    private static async Task DrainAsync(Slot[] slots)
    {
        // One deadline for all Accounts and both command and IDLE sessions.
        // Leave a late owner its gate. It must finish its protocol operation
        // before we dispose the client, even after the caller stops waiting.
        var closing = Task.WhenAll(slots.Select(CloseAfterUseAsync));
        try { await closing.WaitAsync(DisposeGateTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            System.Diagnostics.Trace.TraceWarning("IMAP session cleanup continued after the shutdown deadline.");
        }
    }

    private static async Task CloseAfterUseAsync(Slot slot)
    {
        // Never run client code while holding the pool's lifetime lock.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await slot.Gate.WaitAsync().ConfigureAwait(false);
        try { await DisposeClientAsync(slot).ConfigureAwait(false); }
        finally { slot.Gate.Release(); }
    }

    private static string Key(string host, int port, string username) =>
        host + "\u001f" + port + "\u001f" + username;

    private static async Task DisposeClientAsync(Slot slot)
    {
        if (slot.Client is null)
        {
            return;
        }

        try
        {
            await slot.Client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort dispose of a dropped session.
        }
        finally
        {
            slot.Client = null;
            slot.Secret = null;
        }
    }

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public IImapClient? Client { get; set; }

        public string? Secret { get; set; }
    }
}
