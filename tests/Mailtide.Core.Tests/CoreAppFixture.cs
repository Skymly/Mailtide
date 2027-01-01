using Mailtide.Core;
using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Mailtide.Core.Security;
using Mailtide.Core.Smtp;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

internal sealed class CoreAppFixture : IDisposable
{
    private readonly string _appDataDirectory =
        Path.Combine(Path.GetTempPath(), "mailtide-tests", Guid.NewGuid().ToString("N"));

    public FakeSecureStorage SecureStorage { get; } = new();

    public FakeOAuthClient OAuth { get; } = new();

    public FakeImapClientFactory Imap { get; } = new();

    public FakeSmtpClientFactory Smtp { get; } = new();

    public string AppDataDirectory => _appDataDirectory;

    public Task<MailtideApp> OpenAppAsync() =>
        MailtideApp.OpenAsync(_appDataDirectory, SecureStorage, OAuth, Imap, Smtp);

    public Task<MailtideApp> OpenAppAsync(params IInterceptor[] interceptors) =>
        OpenWithSmtpAsync(Smtp, interceptors);

    internal async Task<MailtideApp> OpenWithSmtpAsync(ISmtpClientFactory smtp, params IInterceptor[] interceptors)
    {
        Directory.CreateDirectory(_appDataDirectory);
        var options = new DbContextOptionsBuilder<MailtideDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(_appDataDirectory, "mailtide.db"), Pooling = false }.ToString())
            .AddInterceptors(interceptors).Options;
        var db = new MailtideDbContext(options);
        await StoreMigrator.ApplyAsync(db, CancellationToken.None);
        return new MailtideApp(_appDataDirectory, SecureStorage, OAuth, Imap, smtp, db);
    }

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
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public Func<string, CancellationToken, Task>? BeforeStore { get; set; }
    public Func<string, CancellationToken, Task>? BeforeRead { get; set; }
    public Func<string, CancellationToken, Task>? AfterStore { get; set; }
    public Func<string, CancellationToken, Task>? BeforeDelete { get; set; }
    public Func<string, CancellationToken, Task>? AfterDelete { get; set; }

    public async Task StoreSecretAsync(string key, string secret, CancellationToken cancellationToken = default)
    {
        if (BeforeStore is { } before) await before(key, cancellationToken);
        _secrets[key] = secret;
        OnStored?.Invoke();
        if (AfterStore is { } after) await after(key, cancellationToken);
    }

    public Action? OnStored { get; set; }
    public int StoredCount => _secrets.Count;
    public TaskCompletionSource? RetrievalStarted { get; set; }
    public TaskCompletionSource? AllowRetrieval { get; set; }

    public async Task<string?> RetrieveSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        if (BeforeRead is { } before) await before(key, cancellationToken);
        // A prompt may return an already-read value after the Account was removed.
        _secrets.TryGetValue(key, out var secret);
        RetrievalStarted?.TrySetResult();
        if (AllowRetrieval is { } release)
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return secret;
    }

    public async Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        if (BeforeDelete is { } before) await before(key, cancellationToken);
        _secrets.TryRemove(key, out _);
        if (AfterDelete is { } after) await after(key, cancellationToken);
    }
}

internal sealed class FakeOAuthClient : IOAuthClient
{
    public Func<CancellationToken, Task<OAuthAuthorizationResult>>? Authorize { get; set; }

    public OAuthAuthorizationResult? AuthorizeResult { get; set; }

    public OAuthAccessTokenResult? RefreshResult { get; set; }

    public Exception? AuthorizeFailWith { get; set; }

    public Exception? RefreshFailWith { get; set; }

    public OAuthAuthorizeRequest? LastAuthorizeRequest { get; private set; }

    public OAuthRefreshRequest? LastRefreshRequest { get; private set; }

    public int RefreshCallCount { get; private set; }

    public bool RejectStaleRefreshSecrets { get; set; }

    public TaskCompletionSource? BlockRefreshUntil { get; set; }

    private readonly HashSet<string> _retiredRefreshSecrets = new(StringComparer.Ordinal);

    public Task<OAuthAuthorizationResult> AuthorizeAsync(
        OAuthAuthorizeRequest request,
        CancellationToken cancellationToken = default)
    {
        LastAuthorizeRequest = request;
        if (Authorize is { } grant) return grant(cancellationToken);

        if (AuthorizeFailWith is not null)
        {
            throw AuthorizeFailWith;
        }

        if (AuthorizeResult is null)
        {
            throw new InvalidOperationException("FakeOAuthClient.AuthorizeResult was not set.");
        }

        return Task.FromResult(AuthorizeResult);
    }

    public async Task<OAuthAccessTokenResult> RefreshAsync(
        OAuthRefreshRequest request,
        CancellationToken cancellationToken = default)
    {
        LastRefreshRequest = request;
        RefreshCallCount++;

        if (BlockRefreshUntil is not null)
        {
            await BlockRefreshUntil.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (RefreshFailWith is not null)
        {
            throw RefreshFailWith;
        }

        if (RefreshResult is null)
        {
            throw new InvalidOperationException("FakeOAuthClient.RefreshResult was not set.");
        }

        lock (_retiredRefreshSecrets)
        {
            if (RejectStaleRefreshSecrets && _retiredRefreshSecrets.Contains(request.RefreshSecret))
            {
                throw new OAuthAuthenticationException("invalid_grant");
            }

            if (RejectStaleRefreshSecrets
                && !string.IsNullOrWhiteSpace(RefreshResult.RefreshSecret)
                && !string.Equals(RefreshResult.RefreshSecret, request.RefreshSecret, StringComparison.Ordinal))
            {
                _retiredRefreshSecrets.Add(request.RefreshSecret);
            }
        }

        return RefreshResult;
    }
}

internal sealed class FakeImapClientFactory : IImapClientFactory
{
    public Dictionary<string, FakeImapClientFactory> Servers { get; } = [];
    public TaskCompletionSource? IdleStopped { get; set; }
    public bool TimeoutNextIdle { get; set; }
    public TaskCompletionSource? IdleStarted { get; set; }
    public TaskCompletionSource? ConnectStarted { get; set; }

    private readonly List<RemoteMailbox> _mailboxes = [];
    private readonly Dictionary<string, List<RemoteMessage>> _messagesByPath =
        new(StringComparer.Ordinal);

    public Exception? FailWith { get; set; }

    public TaskCompletionSource? BlockConnectUntil { get; set; }

    public Func<CancellationToken, Task>? BeforeFetchReturns { get; set; }

    public string? LastPassword { get; private set; }

    private int _activeConnects;

    public int MaxActiveConnects { get; private set; }
    public TaskCompletionSource? MoveStarted { get; set; }
    public TaskCompletionSource? ResumeMove { get; set; }
    public TaskCompletionSource? SeenStarted { get; set; }
    public TaskCompletionSource? ReleaseSeen { get; set; }
    public Exception? StoreError { get; set; }

    public string? LastSetSeenMailboxPath { get; private set; }

    public string? LastSetSeenRemoteId { get; private set; }

    public string? LastSetUnseenMailboxPath { get; private set; }

    public string? LastSetUnseenRemoteId { get; private set; }

    public string? LastSetFlaggedMailboxPath { get; private set; }

    public string? LastSetFlaggedRemoteId { get; private set; }

    public bool? LastSetFlaggedValue { get; private set; }

    public string? LastMoveSourcePath { get; private set; }

    public string? LastMoveDestinationPath { get; private set; }

    public string? LastMoveRemoteId { get; private set; }

    public bool OmitMoveCopyUid { get; set; }

    public string? MoveCopyUidOverride { get; set; }

    public string? LastCopySourcePath { get; private set; }

    public string? LastCopyDestinationPath { get; private set; }

    public string? LastCopyRemoteId { get; private set; }

    public string? LastCreatedMailboxPath { get; set; }

    public string? LastRenamedMailboxPath { get; set; }

    public string? LastRenamedMailboxNewName { get; set; }

    public string? LastDeletedMailboxPath { get; set; }

    public string? LastExpungeMailboxPath { get; private set; }

    public string? LastExpungeRemoteId { get; private set; }
    public Func<Task>? AfterRoleRequest { get; set; }



    public List<string> RequestedRemoteIds { get; } = [];

    public List<string> FetchedRemoteIds { get; } = [];

    private TaskCompletionSource _mailboxChange =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int IdleWaiters { get; private set; }

    public void SignalMailboxChange()
    {
        var previous = Interlocked.Exchange(
            ref _mailboxChange,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.TrySetResult();
    }

    internal async Task WaitForMailboxChangeAsync(CancellationToken cancellationToken)
    {
        if (TimeoutNextIdle)
        {
            TimeoutNextIdle = false;
            throw new TaskCanceledException("Injected IMAP idle timeout.");
        }
        var change = _mailboxChange.Task;
        IdleWaiters++;
        IdleStarted?.TrySetResult();
        try
        {
            await change.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            IdleWaiters--;
            IdleStopped?.TrySetResult();
        }
    }


    public void SeedMailboxes(params RemoteMailbox[] mailboxes)
    {
        _mailboxes.Clear();
        _mailboxes.AddRange(mailboxes);
    }

    public void SeedMessages(string mailboxPath, params RemoteMessage[] messages)
    {
        _messagesByPath[mailboxPath] = messages.ToList();
    }

    public void ClearMessages() => _messagesByPath.Clear();

    public int CreateCount { get; private set; }

    public IImapClient Create()
    {
        CreateCount++;
        return new FakeImapClient(this);
    }

    private sealed class FakeImapClient : IImapClient
    {
        private FakeImapClientFactory _factory;
        private bool _authenticated;

        public FakeImapClient(FakeImapClientFactory factory)
        {
            _factory = factory;
        }

        private void ThrowIfFailed()
        {
            if (_factory.FailWith is not null)
            {
                throw _factory.FailWith;
            }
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
            if (_factory.Servers.TryGetValue(username, out var server))
                _factory = server;
            _factory.ConnectStarted?.TrySetResult();
            var active = Interlocked.Increment(ref _factory._activeConnects);
            if (active > _factory.MaxActiveConnects)
            {
                _factory.MaxActiveConnects = active;
            }

            try
            {
            if (_factory.BlockConnectUntil is not null)
            {
                await _factory.BlockConnectUntil.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            ThrowIfFailed();

            _ = host;
            _ = port;
            _ = username;
            _factory.LastPassword = password;
            _authenticated = true;
            }
            finally
            {
                Interlocked.Decrement(ref _factory._activeConnects);
            }
        }

        public async Task<IReadOnlyList<RemoteMailbox>> ListMailboxesAsync(
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            if (_factory.AfterRoleRequest is { } hook) await hook().WaitAsync(cancellationToken);
            return _factory._mailboxes.ToList();
        }

        public Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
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
            ThrowIfFailed();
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

        public async Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
            string mailboxPath,
            IReadOnlyList<string> remoteIds,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            if (!_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                messages = [];
            }

            _factory.RequestedRemoteIds.AddRange(remoteIds);
            var wanted = remoteIds.ToHashSet(StringComparer.Ordinal);
            var fetched = messages.Where(m => wanted.Contains(m.RemoteId)).ToList();
            _factory.FetchedRemoteIds.AddRange(fetched.Select(m => m.RemoteId));
            if (_factory.BeforeFetchReturns is { } beforeReturn) await beforeReturn(cancellationToken);
            return fetched;
        }

        public Task WaitForMailboxChangeAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _ = mailboxPath;
            return _factory.WaitForMailboxChangeAsync(cancellationToken);
        }

        public async Task SetSeenAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _factory.LastSetSeenMailboxPath = mailboxPath;
            _factory.LastSetSeenRemoteId = remoteId;
            _factory.SeenStarted?.TrySetResult();
            if (_factory.ReleaseSeen is { } release)
                await release.Task.WaitAsync(cancellationToken);
            SetRead(mailboxPath, remoteId, true);
        }

        private void SetRead(string path, string uid, bool value)
        {
            if (_factory.StoreError is { } error) throw error;
            if (_factory._messagesByPath.TryGetValue(path, out var messages))
                _factory._messagesByPath[path] = messages
                    .Select(m => m.RemoteId == uid ? m with { IsRead = value } : m).ToList();
        }

        public Task SetUnseenAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _factory.LastSetUnseenMailboxPath = mailboxPath;
            _factory.LastSetUnseenRemoteId = remoteId;
            SetRead(mailboxPath, remoteId, false);
            return Task.CompletedTask;
        }

        public Task SetFlaggedAsync(
            string mailboxPath,
            string remoteId,
            bool flagged,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _factory.LastSetFlaggedMailboxPath = mailboxPath;
            _factory.LastSetFlaggedRemoteId = remoteId;
            _factory.LastSetFlaggedValue = flagged;
            if (_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                _factory._messagesByPath[mailboxPath] = messages
                    .Select(m => m.RemoteId == remoteId ? m with { IsFlagged = flagged } : m)
                    .ToList();
            }

            return Task.CompletedTask;
        }

        public async Task<string?> MoveAsync(
            string sourceMailboxPath, string destinationMailboxPath, string remoteId,
            CancellationToken cancellationToken = default)
        {
            _factory.MoveStarted?.TrySetResult();
            if (_factory.ResumeMove is { } pending)
                await pending.Task.WaitAsync(cancellationToken);
            return await MoveCoreAsync(sourceMailboxPath, destinationMailboxPath, remoteId, cancellationToken);
        }

        private Task<string?> MoveCoreAsync(
            string sourceMailboxPath,
            string destinationMailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _factory.LastMoveSourcePath = sourceMailboxPath;
            _factory.LastMoveDestinationPath = destinationMailboxPath;
            _factory.LastMoveRemoteId = remoteId;
            if (!_factory._messagesByPath.TryGetValue(sourceMailboxPath, out var source))
            {
                return Task.FromResult<string?>(null);
            }

            var moved = source.Where(m => m.RemoteId == remoteId).ToList();
            _factory._messagesByPath[sourceMailboxPath] = source.Where(m => m.RemoteId != remoteId).ToList();
            if (!_factory._messagesByPath.TryGetValue(destinationMailboxPath, out var dest))
            {
                dest = [];
            }

            uint next = 1;
            foreach (var existing in dest)
            {
                if (uint.TryParse(existing.RemoteId, out var uid) && uid >= next)
                {
                    next = uid + 1;
                }
            }

            var remapped = new List<RemoteMessage>(moved.Count);
            string? assigned = null;
            foreach (var message in moved)
            {
                assigned = next.ToString();
                next++;
                remapped.Add(message with { RemoteId = assigned });
            }

            _factory._messagesByPath[destinationMailboxPath] = dest.Concat(remapped).ToList();
            if (_factory.OmitMoveCopyUid)
            {
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult(_factory.MoveCopyUidOverride ?? assigned);
        }

        public Task<string> CopyAsync(
            string sourceMailboxPath,
            string destinationMailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _factory.LastCopySourcePath = sourceMailboxPath;
            _factory.LastCopyDestinationPath = destinationMailboxPath;
            _factory.LastCopyRemoteId = remoteId;
            if (_factory._messagesByPath.TryGetValue(sourceMailboxPath, out var source))
            {
                var copied = source.Where(m => m.RemoteId == remoteId).ToList();
                if (!_factory._messagesByPath.TryGetValue(destinationMailboxPath, out var dest))
                {
                    dest = [];
                }

                var used = dest.Select(m => m.RemoteId).ToHashSet(StringComparer.Ordinal);
                var placed = new List<RemoteMessage>();
                foreach (var message in copied)
                {
                    var destRemoteId = message.RemoteId;
                    if (used.Contains(destRemoteId))
                    {
                        destRemoteId = message.RemoteId + "-copy";
                    }

                    used.Add(destRemoteId);
                    placed.Add(message with { RemoteId = destRemoteId });
                }

                _factory._messagesByPath[destinationMailboxPath] = dest.Concat(placed).ToList();
                return Task.FromResult(placed.FirstOrDefault()?.RemoteId ?? remoteId);
            }

            return Task.FromResult(remoteId);
        }

        public Task<string> CreateMailboxAsync(
            string name,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();

            var path = name.Trim();
            _factory._mailboxes.Add(new RemoteMailbox(path, path, Role: null));
            _factory.LastCreatedMailboxPath = path;
            return Task.FromResult(path);
        }

        public Task<string> RenameMailboxAsync(
            string mailboxPath,
            string newName,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();

            var path = newName.Trim();
            for (var i = 0; i < _factory._mailboxes.Count; i++)
            {
                if (_factory._mailboxes[i].Path == mailboxPath)
                {
                    var current = _factory._mailboxes[i];
                    _factory._mailboxes[i] = current with { Path = path, Name = path };
                }
            }

            if (_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                _factory._messagesByPath.Remove(mailboxPath);
                _factory._messagesByPath[path] = messages;
            }

            _factory.LastRenamedMailboxPath = mailboxPath;
            _factory.LastRenamedMailboxNewName = path;
            return Task.FromResult(path);
        }

        public Task DeleteMailboxAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();

            _factory._mailboxes.RemoveAll(m => m.Path == mailboxPath);
            _factory._messagesByPath.Remove(mailboxPath);
            _factory.LastDeletedMailboxPath = mailboxPath;
            return Task.CompletedTask;
        }

        public Task ExpungeAllAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _factory.LastExpungeMailboxPath = mailboxPath;
            _factory._messagesByPath[mailboxPath] = [];
            return Task.CompletedTask;
        }

        public Task ExpungeAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();
            ThrowIfFailed();
            _factory.LastExpungeMailboxPath = mailboxPath;
            _factory.LastExpungeRemoteId = remoteId;
            if (_factory._messagesByPath.TryGetValue(mailboxPath, out var messages))
            {
                _factory._messagesByPath[mailboxPath] = messages
                    .Where(m => m.RemoteId != remoteId)
                    .ToList();
            }

            return Task.CompletedTask;
        }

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

    public TaskCompletionSource? SubmitStarted { get; set; }

    public TaskCompletionSource? BlockSubmitUntil { get; set; }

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

            _ = host;
            _ = port;
            _ = username;
            _ = password;
            _authenticated = true;
            return Task.CompletedTask;
        }

        public async Task SubmitAsync(OutboundMessage message, CancellationToken cancellationToken = default)
        {
            EnsureAuthenticated();

            _factory.SubmitStarted?.TrySetResult();
            if (_factory.BlockSubmitUntil is not null)
            {
                await _factory.BlockSubmitUntil.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_factory.FailWith is not null)
            {
                throw _factory.FailWith;
            }

            _factory._submitted.Add(message);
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
