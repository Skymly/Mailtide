using Mailtide.Core;
using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Mailtide.Core.Security;
using Mailtide.Core.Smtp;

namespace Mailtide.Desktop.Tests;

internal sealed class DesktopAppFixture : IDisposable
{
    private readonly string _appDataDirectory =
        Path.Combine(Path.GetTempPath(), "mailtide-desktop-tests", Guid.NewGuid().ToString("N"));

    public FakeSecureStorage SecureStorage { get; } = new();

    public ControllableOAuthClient OAuth { get; } = new();

    public FakeImapClientFactory Imap { get; } = new();

    public FakeSmtpClientFactory Smtp { get; } = new();

    public string AppDataDirectory => _appDataDirectory;

    public Task<MailtideApp> OpenAppAsync() =>
        MailtideApp.OpenAsync(_appDataDirectory, SecureStorage, OAuth, Imap, Smtp);

    public void Dispose()
    {
        if (Directory.Exists(_appDataDirectory))
        {
            Directory.Delete(_appDataDirectory, recursive: true);
        }
    }
}

internal sealed class FakeSecureStorage : ISecureStorage
{
    private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public Task StoreSecretAsync(string key, string secret, CancellationToken cancellationToken = default)
    {
        _secrets[key] = secret;
        return Task.CompletedTask;
    }

    public Func<string, CancellationToken, Task>? BeforeRead { get; set; }

    public async Task<string?> RetrieveSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        if (BeforeRead is { } before) await before(key, cancellationToken).ConfigureAwait(false);
        _secrets.TryGetValue(key, out var secret);
        return secret;
    }

    public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        _secrets.Remove(key);
        return Task.CompletedTask;
    }
}

internal sealed class FakeImapClientFactory : IImapClientFactory
{
    private readonly List<RemoteMailbox> _mailboxes = [];
    private readonly Dictionary<string, List<RemoteMessage>> _messagesByPath =
        new(StringComparer.Ordinal);

    public Exception? FailWith { get; set; }

    public int ConnectAttempts { get; private set; }

    public TaskCompletionSource? BlockConnectUntil { get; set; }

    private int _nextMove;
    public Func<string, CancellationToken, Task<string?>>? MoveHook { get; set; }

    public Func<string, CancellationToken, Task>? SeenHook { get; set; }

    public void SeedMailboxes(params RemoteMailbox[] mailboxes)
    {
        _mailboxes.Clear();
        _mailboxes.AddRange(mailboxes);
    }

    public void SeedMessages(string mailboxPath, params RemoteMessage[] messages)
    {
        _messagesByPath[mailboxPath] = messages.ToList();
    }

    public IImapClient Create() => new FakeImapClient(this);

    private sealed class FakeImapClient : IImapClient
    {
        private readonly FakeImapClientFactory _factory;
        private bool _authenticated;

        public FakeImapClient(FakeImapClientFactory factory)
        {
            _factory = factory;
        }

        public Task ConnectWithOAuthAsync(string host, int port, string username, string accessToken,
            CancellationToken cancellationToken = default) =>
            ConnectAndAuthenticateAsync(host, port, username, accessToken, cancellationToken);

        public async Task ConnectAndAuthenticateAsync(
            string host,
            int port,
            string username,
            string password,
            CancellationToken cancellationToken = default)
        {
            ++_factory.ConnectAttempts;
            if (_factory.BlockConnectUntil is not null)
            {
                await _factory.BlockConnectUntil.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_factory.FailWith is not null)
            {
                throw _factory.FailWith;
            }

            _ = host;
            _ = port;
            _ = username;
            _ = password;
            _authenticated = true;
        }

        public Task<IReadOnlyList<RemoteMailbox>> ListMailboxesAsync(
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            if (_factory.FailWith is { } failure) throw failure;
            return Task.FromResult<IReadOnlyList<RemoteMailbox>>(_factory._mailboxes.ToList());
        }

        public Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            if (!_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                messages = [];
            }

            return Task.FromResult<IReadOnlyList<RemoteMessage>>(messages.ToList());
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            if (!_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                messages = [];
            }

            return Task.FromResult<IReadOnlyList<RemoteMessageSummary>>(
                messages.Select(m => new RemoteMessageSummary(m.RemoteId, m.IsRead, m.Subject, m.FromAddress, m.ReceivedAt, m.IsFlagged)
                {
                    SizeBytes = m.SizeBytes,
                }).ToList());
        }

        public Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
            string mailboxPath,
            IReadOnlyList<string> remoteIds,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            if (!_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                messages = [];
            }

            var wanted = remoteIds.ToHashSet(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<RemoteMessage>>(
                messages.Where(m => wanted.Contains(m.RemoteId)).ToList());
        }
        public Task WaitForMailboxChangeAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetUnseenAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetFlaggedAsync(
            string mailboxPath,
            string remoteId,
            bool flagged,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<string?> MoveAsync(
            string sourceMailboxPath,
            string destinationMailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
        {
            if (_factory.MoveHook is { } hook) return hook(remoteId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var source = _factory._messagesByPath[sourceMailboxPath];
            var message = source.Single(m => m.RemoteId == remoteId);
            if (!_factory._messagesByPath.TryGetValue(destinationMailboxPath, out var destination))
                _factory._messagesByPath[destinationMailboxPath] = destination = [];
            string next;
            do { next = $"transfer-{++_factory._nextMove}"; }
            while (destination.Any(m => m.RemoteId == next));
            source.Remove(message);
            destination.Add(message with { RemoteId = next });
            return Task.FromResult<string?>(next);
        }

        public Task<string> CopyAsync(
            string sourceMailboxPath,
            string destinationMailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(remoteId);

        public Task<string> CreateMailboxAsync(
            string name,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            if (_factory.FailWith is { } failure) throw failure;
            var path = name.Trim();
            _factory._mailboxes.Add(new RemoteMailbox(path, path, null));
            return Task.FromResult(path);
        }

        public Task<string> RenameMailboxAsync(
            string mailboxPath,
            string newName,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            if (_factory.FailWith is { } failure) throw failure;
            var path = newName.Trim();
            var index = _factory._mailboxes.FindIndex(m => m.Path == mailboxPath);
            if (index < 0) throw new ImapProtocolException();
            _factory._mailboxes[index] = _factory._mailboxes[index] with { Name = path, Path = path };
            if (_factory._messagesByPath.Remove(mailboxPath, out var messages))
                _factory._messagesByPath[path] = messages;
            return Task.FromResult(path);
        }

        public Task DeleteMailboxAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            if (_factory.FailWith is { } failure) throw failure;
            if (_factory._mailboxes.RemoveAll(m => m.Path == mailboxPath) == 0)
                throw new ImapProtocolException();
            _factory._messagesByPath.Remove(mailboxPath);
            return Task.CompletedTask;
        }

        public Task ExpungeAllAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            if (_factory._messagesByPath.TryGetValue(mailboxPath, out _))
            {
                _factory._messagesByPath[mailboxPath] = [];
            }

            return Task.CompletedTask;
        }

        public Task ExpungeAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
        {
            if (_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                _factory._messagesByPath[mailboxPath] = messages
                    .Where(m => m.RemoteId != remoteId)
                    .ToList();
            }

            return Task.CompletedTask;
        }

        public Task SetSeenAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
            => _factory.SeenHook?.Invoke(remoteId, cancellationToken) ?? Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void EnsureAuthenticated()
        {
            if (!_authenticated)
            {
                throw new InvalidOperationException("IMAP client is not authenticated.");
            }
        }
    }
}

internal sealed class FakeSmtpClientFactory : ISmtpClientFactory
{
    private readonly List<OutboundMessage> _submitted = [];

    public Exception? FailWith { get; set; }

    public IReadOnlyList<OutboundMessage> Submitted => _submitted;

    public ISmtpClient Create() => new FakeSmtpClient(this);

    private sealed class FakeSmtpClient : ISmtpClient
    {
        private readonly FakeSmtpClientFactory _factory;
        private bool _authenticated;

        public FakeSmtpClient(FakeSmtpClientFactory factory)
        {
            _factory = factory;
        }

        public Task ConnectWithOAuthAsync(string host, int port, string username, string accessToken,
            CancellationToken cancellationToken = default) =>
            ConnectAndAuthenticateAsync(host, port, username, accessToken, cancellationToken);

        public Task ConnectAndAuthenticateAsync(
            string host,
            int port,
            string username,
            string password,
            CancellationToken cancellationToken = default)
        {
            if (_factory.FailWith is SmtpAuthenticationException)
            {
                throw _factory.FailWith;
            }

            if (_factory.FailWith is not null)
            {
                throw _factory.FailWith;
            }

            _ = host;
            _ = port;
            _ = username;
            _ = password;
            _authenticated = true;
            return Task.CompletedTask;
        }

        public Task SubmitAsync(OutboundMessage message, CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();

            if (_factory.FailWith is not null)
            {
                throw _factory.FailWith;
            }

            _factory._submitted.Add(message);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void EnsureAuthenticated()
        {
            if (!_authenticated)
            {
                throw new InvalidOperationException("SMTP client is not authenticated.");
            }
        }
    }
}
