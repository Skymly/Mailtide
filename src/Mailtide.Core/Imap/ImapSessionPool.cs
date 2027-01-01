using Mailtide.Core.Imap;

namespace Mailtide.Core;

/// <summary>
/// Reuses one command IMAP session and one IDLE session per Account and endpoint.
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
    private readonly record struct SessionKey(Guid AccountId, Kind Kind, CredentialKind Credential,
        string Host, int Port, string Username, Guid Generation);
    private readonly Dictionary<SessionKey, Slot> _slots = [];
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

    public Task UseAsync(
        Kind kind,
        string host,
        int port,
        string username,
        string secret,
        Func<IImapClient, Task> action,
        CancellationToken cancellationToken,
        CredentialKind credentialKind = CredentialKind.Password)
    {
        ArgumentNullException.ThrowIfNull(action);
        return UseAsync(kind, host, port, username, secret, (client, _) => action(client),
            cancellationToken, credentialKind, Guid.Empty, Guid.Empty);
    }

    public async Task UseAsync(
        Kind kind,
        string host,
        int port,
        string username,
        string secret,
        Func<IImapClient, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        CredentialKind credentialKind,
        Guid accountId,
        Guid generation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        ArgumentNullException.ThrowIfNull(action);

        Slot slot;
        Slot[] stale = [];
        CancellationTokenSource waiting;
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            var key = new SessionKey(accountId, kind, credentialKind, host, port, username, generation);
            if (!_slots.TryGetValue(key, out var current))
            {
                // Command owners hold the account lease. On observing a new
                // binding from another window, cancel the previous IDLE too.
                if (accountId != Guid.Empty)
                    stale = DetachLocked(accountId, key);
                current = new Slot();
                _slots.Add(key, current);
            }
            slot = current;
            waiting = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, cancellationToken, slot.Retired.Token);
        }

        using var lifetime = waiting;
        if (stale.Length != 0)
            await Task.WhenAll(stale.Select(RetireAsync)).ConfigureAwait(false);
        await slot.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
            lifetime.Token.ThrowIfCancellationRequested();
            if (slot.Client is null || slot.Secret != secret)
            {
                await DisposeClientAsync(slot).ConfigureAwait(false);
                var client = _factory.Create();
                try
                {
                    if (credentialKind == CredentialKind.OAuth)
                        await client.ConnectWithOAuthAsync(host, port, username, secret, lifetime.Token).ConfigureAwait(false);
                    else
                        await client.ConnectAndAuthenticateAsync(host, port, username, secret, lifetime.Token).ConfigureAwait(false);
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
                lifetime.Token.ThrowIfCancellationRequested();
                await action(slot.Client, lifetime.Token).ConfigureAwait(false);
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
            if (slot.Retired.IsCancellationRequested)
                await CloseIfUnusedAsync(slot).ConfigureAwait(false);
        }
    }

    public async Task RetireAccountAsync(Guid accountId)
    {
        Slot[] retired;
        lock (_lifetime) retired = DetachLocked(accountId, null);
        await Task.WhenAll(retired.Select(RetireAsync)).ConfigureAwait(false);
    }

    private Slot[] DetachLocked(Guid accountId, SessionKey? incoming)
    {
        bool Outdated(SessionKey key)
        {
            if (key.AccountId != accountId) return false;
            if (incoming is not { } next) return true;
            if (next.Kind == Kind.Idle && key.Kind == Kind.Command) return false;
            return key != (next with { Kind = key.Kind });
        }

        var keys = _slots.Keys.Where(Outdated).ToArray();
        var detached = new Slot[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            detached[i] = _slots[keys[i]];
            _slots.Remove(keys[i]);
        }
        return detached;
    }

    private static async Task RetireAsync(Slot slot)
    {
        using (slot.Retired)
        {
            await slot.Retired.CancelAsync().ConfigureAwait(false);
            await CloseIfUnusedAsync(slot).ConfigureAwait(false);
        }
    }

    // Removal must not wait behind a command which itself may be waiting
    // for the removal to finish. A busy owner closes on its way out.
    private static async Task CloseIfUnusedAsync(Slot slot)
    {
        if (!slot.Gate.Wait(0)) return;
        try { await DisposeClientAsync(slot).ConfigureAwait(false); }
        finally { slot.Gate.Release(); }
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
        using var retired = slot.Retired;
        try { await DisposeClientAsync(slot).ConfigureAwait(false); }
        finally { slot.Gate.Release(); }
    }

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

        public CancellationTokenSource Retired { get; } = new();

        public IImapClient? Client { get; set; }

        public string? Secret { get; set; }
    }
}
