using System.Security.Cryptography;
using System.Collections.Concurrent;
using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Mailtide.Core.Security;
using Mailtide.Core.Smtp;
using Mailtide.Core.Outbox;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

/// <summary>
/// Application surface for host/UI intents.
/// </summary>
public sealed partial class MailtideApp : IAsyncDisposable
{
    private readonly string _appDataDirectory;
    private readonly ISecureStorage _secureStorage;
    private readonly AccountCredentialAuth _auth;
    private readonly IImapClientFactory _imapClientFactory;
    private readonly ISmtpClientFactory _smtpClientFactory;
    private readonly MailtideDbContext _db;
    private readonly ImapSessionPool _imapSessions;
    private readonly RemoteSnapshotSync _snapshotSync;
    private readonly OutboxStateMachine _outbox;
    private readonly Dictionary<Guid, AccountStatus> _accountStatuses = new();
    private readonly object _statusGate = new();
    // DbContext is not thread-safe; serialize all store access on this single-user desktop app.
    private readonly SemaphoreSlim _dbGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _accountWorkGates = new();
    private readonly object _foregroundGate = new();
    public event EventHandler<Guid>? AccountWorkCompleted;
    /// <summary>
    /// Best-effort, post-commit notification of unread increments in an initialized
    /// Inbox epoch. Imports are silent. A restart does not replay committed rows.
    /// </summary>
    public event EventHandler<InboxArrival>? InboxMessageArrived;
    private CancellationTokenSource? _foregroundCts;
    private Task? _foregroundTask;
    private Task _stopping = Task.CompletedTask;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _disposeTask;
    public static readonly TimeSpan DefaultForegroundSyncInterval = TimeSpan.FromMinutes(5);

    internal MailtideApp(
        string appDataDirectory,
        ISecureStorage secureStorage,
        IOAuthClient oauthClient,
        IImapClientFactory imapClientFactory,
        ISmtpClientFactory smtpClientFactory,
        MailtideDbContext db)
    {
        _appDataDirectory = appDataDirectory;
        _secureStorage = new BackgroundSecureStorage(secureStorage);
        _auth = new AccountCredentialAuth(oauthClient, _secureStorage, appDataDirectory);
        _imapClientFactory = imapClientFactory;
        _smtpClientFactory = smtpClientFactory;
        _db = db;
        MessageSearchIndex.RegisterFunctions(db);
        _imapSessions = new ImapSessionPool(imapClientFactory);
        _snapshotSync = new RemoteSnapshotSync(db, appDataDirectory, _dbGate);
        _outbox = new OutboxStateMachine(db);
    }

    public static async Task<MailtideApp> OpenAsync(
        string appDataDirectory,
        ISecureStorage secureStorage,
        IOAuthClient oauthClient,
        IImapClientFactory imapClientFactory,
        ISmtpClientFactory smtpClientFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        ArgumentNullException.ThrowIfNull(secureStorage);
        ArgumentNullException.ThrowIfNull(oauthClient);
        ArgumentNullException.ThrowIfNull(imapClientFactory);
        ArgumentNullException.ThrowIfNull(smtpClientFactory);

        appDataDirectory = Path.GetFullPath(appDataDirectory);
        Directory.CreateDirectory(appDataDirectory);
        var database = Path.Combine(appDataDirectory, "mailtide.db");
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            AccountPartition.RequireUnlinked(database + suffix);

        var options = new DbContextOptionsBuilder<MailtideDbContext>()
            // Single-user desktop store: disable pooling so Dispose releases the file promptly.
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = database,
                Pooling = false,
            }.ToString())
            .Options;

        var db = new MailtideDbContext(options);
        try
        {
            using var startup = await AcquireStartupLeaseAsync(appDataDirectory, cancellationToken).ConfigureAwait(false);
            await StoreMigrator.ApplyAsync(db, cancellationToken).ConfigureAwait(false);
            await AccountPartition.RecoverAsync(db, appDataDirectory, cancellationToken).ConfigureAwait(false);
            await SyncBlobJournal.RecoverAsync(db, appDataDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await db.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new MailtideApp(
            appDataDirectory,
            secureStorage,
            oauthClient,
            imapClientFactory,
            smtpClientFactory,
            db);
    }

    public Task<AccountInfo> AddQqMailAccountAsync(
        QqMailAccountDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.AuthorizationCode);

        return AddManualAccountAsync(
            new ManualAccountDraft(
                DisplayName: draft.DisplayName,
                EmailAddress: draft.EmailAddress,
                ImapHost: QqMailPreset.ImapHost,
                ImapPort: QqMailPreset.ImapPort,
                SmtpHost: QqMailPreset.SmtpHost,
                SmtpPort: QqMailPreset.SmtpPort,
                Password: draft.AuthorizationCode),
            cancellationToken);
    }

    public Task<AccountInfo> AddGoogleAccountAsync(
        string displayName,
        CancellationToken cancellationToken = default) =>
        AddOAuthAccountAsync(
            displayName,
            OAuthProvider.Google,
            GoogleMailPreset.ImapHost,
            GoogleMailPreset.ImapPort,
            GoogleMailPreset.SmtpHost,
            GoogleMailPreset.SmtpPort,
            cancellationToken);

    public Task<AccountInfo> AddMicrosoftConsumerAccountAsync(
        string displayName,
        CancellationToken cancellationToken = default) =>
        AddOAuthAccountAsync(
            displayName,
            OAuthProvider.MicrosoftConsumer,
            MicrosoftConsumerMailPreset.ImapHost,
            MicrosoftConsumerMailPreset.ImapPort,
            MicrosoftConsumerMailPreset.SmtpHost,
            MicrosoftConsumerMailPreset.SmtpPort,
            cancellationToken);

    private async Task<AccountInfo> AddOAuthAccountAsync(
        string displayName,
        OAuthProvider provider,
        string imapHost,
        int imapPort,
        string smtpHost,
        int smtpPort,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        var authorization = await _auth
            .ObtainAsync(provider, cancellationToken)
            .ConfigureAwait(false);

        ValidateAuthorization(provider, authorization);

        var accountId = Guid.NewGuid();
        return await AddAccountAsync(new AccountRecord
        {
            Id = accountId,
            DisplayName = displayName,
            EmailAddress = authorization.EmailAddress,
            ImapHost = imapHost,
            ImapPort = imapPort,
            SmtpHost = smtpHost,
            SmtpPort = smtpPort,
            CredentialKind = CredentialKind.OAuth,
            CredentialHandle = $"account:{accountId:D}:credential",
            OAuthProvider = authorization.Metadata.Provider,
            OAuthAuthority = authorization.Metadata.Authority,
            OAuthClientId = authorization.Metadata.ClientId,
        }, authorization.RefreshSecret, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountInfo> AddManualAccountAsync(
        ManualAccountDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Password);

        var accountId = Guid.NewGuid();
        return await AddAccountAsync(new AccountRecord
        {
            Id = accountId,
            DisplayName = draft.DisplayName,
            EmailAddress = draft.EmailAddress,
            ImapHost = draft.ImapHost,
            ImapPort = draft.ImapPort,
            SmtpHost = draft.SmtpHost,
            SmtpPort = draft.SmtpPort,
            CredentialKind = CredentialKind.Password,
            CredentialHandle = $"account:{accountId:D}:credential",
        }, draft.Password, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AccountInfo> AddAccountAsync(AccountRecord record, string secret, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _ = AccountPartitionPath(record.Id);
        var retain = false;
        try
        {
            // The OS can persist the value and then throw or observe cancellation.
            // Compensation therefore covers both the write and the wait for SQLite.
            if (record.CredentialKind == CredentialKind.OAuth)
                await _auth.StoreRefreshSecretAsync(record.CredentialHandle, secret, ct).ConfigureAwait(false);
            else
                await _secureStorage.StoreSecretAsync(record.CredentialHandle, secret, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(AccountPartitionPath(record.Id));
            await _dbGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _db.Accounts.Add(record);
                // If even the independent re-read fails, protect the potentially
                // live OS handle. Never infer rollback from an exception alone.
                retain = true;
                try
                {
                    await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    _db.ChangeTracker.Clear();
                    retain = await _db.Accounts.AsNoTracking().AnyAsync(a => a.Id == record.Id
                        && a.CredentialHandle == record.CredentialHandle, CancellationToken.None).ConfigureAwait(false);
                    if (retain)
                        throw new IOException("The Account was saved. Refresh Accounts before adding another one.");
                    throw;
                }
                SetStatus(record.Id, AccountStatus.Idle());
                return ToInfo(record);
            }
            finally
            {
                _db.ChangeTracker.Clear();
                _dbGate.Release();
            }
        }
        finally
        {
            if (!retain)
            {
                await _auth.DeleteCredentialSecretAsync(record.CredentialHandle, CancellationToken.None).ConfigureAwait(false);
                // This ID was freshly allocated. Never sweep unexpected contents.
                try { Directory.Delete(AccountPartitionPath(record.Id), recursive: false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public async Task<IReadOnlyList<AccountInfo>> ListAccountsAsync(
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await _db.Accounts
                .AsNoTracking()
                .OrderBy(a => a.DisplayName)
                .ThenBy(a => a.EmailAddress)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var unreadByAccount = await _db.Messages
                .AsNoTracking()
                .Where(m => !m.IsRead)
                .GroupBy(m => m.AccountId)
                .Select(g => new { AccountId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.AccountId, g => g.Count, cancellationToken)
                .ConfigureAwait(false);

            return records
                .Select(record => ToInfo(record) with
                {
                    UnreadCount = unreadByAccount.GetValueOrDefault(record.Id),
                })
                .ToList();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private async Task<AccountRecord?> ReadAccountSnapshotAsync(Guid accountId, CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == accountId, ct)
                .ConfigureAwait(false);
        }
        finally { _dbGate.Release(); }
    }

    public async Task RemoveAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        using var lease = TryAcquireSmtpLease(accountId)
            ?? throw new InvalidOperationException("Sending is in progress. Check the Outbox before removing this Account.");
        var record = await ReadAccountSnapshotAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (record is null) return;

        // The SMTP lease also excludes binding changes. Keep it, but let other
        // Accounts use the shared store while the OS prompts for access.
        cancellationToken.ThrowIfCancellationRequested();
        AccountPartition.CheckRemoval(_appDataDirectory, accountId);
        var cleared = false;
        try
        {
            await _auth.DeleteCredentialSecretAsync(record.CredentialHandle, cancellationToken).ConfigureAwait(false);
            cleared = true;
            using var partition = await AccountPartition.AcquireAsync(_appDataDirectory, accountId, cancellationToken)
                .ConfigureAwait(false);
            partition.MarkRemoval();
            await DeleteAccountRowsAsync(record, cancellationToken).ConfigureAwait(false);
            ClearAccountStatus(accountId);
            partition.FinishRemoval(removed: true);
        }
        catch
        {
            // The store can report a lost reply even after committing. The
            // durable marker lets startup recover without trusting an error.
            if (await ReadAccountSnapshotAsync(accountId, CancellationToken.None).ConfigureAwait(false) is null)
                ClearAccountStatus(accountId);
            else if (cleared || cancellationToken.IsCancellationRequested
                || !await CanStillSignInAsync(record, cancellationToken).ConfigureAwait(false))
                SetStatus(accountId, AccountStatus.AuthenticationFailed());
            throw;
        }
        finally
        {
            await _imapSessions.RetireAccountAsync(accountId).ConfigureAwait(false);
        }
    }

    private async Task<bool> CanStillSignInAsync(AccountRecord record, CancellationToken ct)
    {
        // A keyring error alone cannot tell us whether the secret was deleted.
        // Keep the original failure if the verification read is also denied.
        try
        {
            return !string.IsNullOrWhiteSpace(await _auth.RetrieveCredentialSecretAsync(record.CredentialHandle, ct)
                .ConfigureAwait(false));
        }
        catch (Exception) { return false; }
    }

    private void ClearAccountStatus(Guid accountId)
    {
        _retryFlagsAfter.TryRemove(accountId, out _);
        lock (_statusGate) _accountStatuses.Remove(accountId);
    }

    private async Task DeleteAccountRowsAsync(AccountRecord record, CancellationToken cancellationToken)
    {
        var accountId = record.Id;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Keep all tables in a single transaction without materializing every
            // cached body and attachment in a tracked object graph.
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await _db.Accounts.AnyAsync(a => a.Id == accountId && a.CredentialHandle == record.CredentialHandle,
                    cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The Account changed. Refresh before removing it.");
            var savedPrefix = SearchPrefix(accountId);
            await _db.Preferences.Where(p => p.Key.StartsWith(savedPrefix))
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.PendingFlags.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.Attachments.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.Messages.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.Mailboxes.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.DraftAttachments.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.Drafts.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.OutboxAttachments.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.OutboxItems.Where(r => r.AccountId == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.Accounts.Where(a => a.Id == accountId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

            // A trigger can silently skip a delete. Never authorize removal
            // of the entire partition until all its owners are gone.
            var owners = _db.Accounts.Select(x => x.Id)
                .Concat(_db.PendingFlags.Select(x => x.AccountId))
                .Concat(_db.Attachments.Select(x => x.AccountId))
                .Concat(_db.Messages.Select(x => x.AccountId))
                .Concat(_db.Mailboxes.Select(x => x.AccountId))
                .Concat(_db.DraftAttachments.Select(x => x.AccountId))
                .Concat(_db.Drafts.Select(x => x.AccountId))
                .Concat(_db.OutboxAttachments.Select(x => x.AccountId))
                .Concat(_db.OutboxItems.Select(x => x.AccountId));
            if (await owners.AnyAsync(id => id == accountId, cancellationToken).ConfigureAwait(false)
                || await _db.Preferences.AnyAsync(p => p.Key.StartsWith(savedPrefix), cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Account removal was incomplete. Local changes were rolled back.");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.ChangeTracker.Clear();
            _dbGate.Release();
        }
    }

    /// <summary>
    /// Updates display fields and optionally the password Credential on a Password Account.
    /// Blank/omitted <see cref="ManualAccountDraft.Password"/> keeps the existing secret.
    /// Missing Account is a no-op (returns null), matching <see cref="RemoveAccountAsync"/>.
    /// </summary>
    public Task<AccountInfo?> UpdateManualAccountAsync(
        Guid accountId,
        ManualAccountDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return UpdateBindingAsync(accountId, draft, null, cancellationToken);
    }

    /// <summary>
    /// Updates a QQ Mail Password Account. Endpoints stay <see cref="QqMailPreset"/>.
    /// Blank/omitted <see cref="QqMailAccountDraft.AuthorizationCode"/> keeps the existing secret.
    /// Missing Account is a no-op (returns null), matching <see cref="RemoveAccountAsync"/>.
    /// </summary>
    public Task<AccountInfo?> UpdateQqMailAccountAsync(
        Guid accountId,
        QqMailAccountDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        return UpdateManualAccountAsync(
            accountId,
            new ManualAccountDraft(
                DisplayName: draft.DisplayName,
                EmailAddress: draft.EmailAddress,
                ImapHost: QqMailPreset.ImapHost,
                ImapPort: QqMailPreset.ImapPort,
                SmtpHost: QqMailPreset.SmtpHost,
                SmtpPort: QqMailPreset.SmtpPort,
                Password: draft.AuthorizationCode),
            cancellationToken);
    }

    /// <summary>
    /// Re-runs OAuth obtain for an OAuth Account, replaces the refresh secret under the same
    /// CredentialHandle, and accepts a different EmailAddress only for an empty Account.
    /// Missing Account is a no-op (returns null), matching <see cref="RemoveAccountAsync"/>.
    /// </summary>
    public async Task<AccountInfo?> ReauthorizeAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        var record = await ReadAccountSnapshotAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (record is null) return null;
        if (record.CredentialKind != CredentialKind.OAuth || record.OAuthProvider is not { } provider)
            throw new InvalidOperationException($"Account '{accountId}' is not an OAuth Account.");

        // No lease spans the browser round trip. A later sign-in (even if it
        // is cancelled) supersedes an earlier, still outstanding request.
        Guid request;
        using (var lease = AcquireAuthorizationLease(accountId))
            request = RenewGeneration(lease);
        var authorization = await _auth.ObtainAsync(provider, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAuthorization(provider, authorization);
        return await UpdateBindingAsync(accountId, null, authorization, cancellationToken, request).ConfigureAwait(false);
    }

    private FileStream AcquireAuthorizationLease(Guid accountId) =>
        TryAcquireAccountLease(accountId, "authorize")
        ?? throw new InvalidOperationException("This Account is already applying a sign-in. Retry after it finishes.");

    private static void ValidateAuthorization(OAuthProvider provider, OAuthAuthorizationResult authorization)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorization.EmailAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorization.RefreshSecret);
        ArgumentNullException.ThrowIfNull(authorization.Metadata);

        if (authorization.Metadata.Provider != provider)
        {
            throw new InvalidOperationException(
                $"OAuth provider mismatch: expected '{provider}', got '{authorization.Metadata.Provider}'.");
        }

        var expectedAuthority = provider switch
        {
            OAuthProvider.Google => GoogleMailPreset.Authority,
            OAuthProvider.MicrosoftConsumer => MicrosoftConsumerMailPreset.Authority,
            _ => throw new InvalidOperationException($"Unsupported OAuth provider '{provider}'."),
        };

        if (!string.Equals(
                authorization.Metadata.Authority,
                expectedAuthority,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"OAuth authority mismatch for '{provider}': expected '{expectedAuthority}'.");
        }
        if (string.IsNullOrWhiteSpace(authorization.Metadata.ClientId))
            throw new InvalidOperationException("OAuth authorization is missing its client ID.");
    }

    public AccountStatus GetAccountStatus(Guid accountId)
    {
        lock (_statusGate)
        {
            return _accountStatuses.TryGetValue(accountId, out var status)
                ? status
                : AccountStatus.Idle();
        }
    }

    public void StartForegroundSync(TimeSpan? interval = null)
    {
        lock (_foregroundGate)
        {
            if (_foregroundCts is not null || _disposeTask is not null) return;
            _foregroundCts = new CancellationTokenSource();
            var cancellationToken = _foregroundCts.Token;
            var period = interval ?? DefaultForegroundSyncInterval;
            var previous = _stopping;
            _foregroundTask = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await Task.WhenAll(
                    RunFlagWorkerAsync(cancellationToken),
                    RunForegroundAccountsAsync(period, cancellationToken)).ConfigureAwait(false);
            }, CancellationToken.None);
        }
    }

    public Task StopForegroundSyncAsync()
    {
        lock (_foregroundGate)
        {
            if (_foregroundCts is null) return _stopping;
            var cts = _foregroundCts;
            var running = _foregroundTask!;
            _foregroundCts = null;
            _foregroundTask = null;
            return _stopping = StopAsync(cts, running);
        }

        static async Task StopAsync(CancellationTokenSource cts, Task running)
        {
            using (cts)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                try { await running.ConfigureAwait(false); }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            }
        }
    }

    private async Task<HashSet<Guid>> GetAccountIdsAsync(CancellationToken cancellationToken)
    {
        // The IDLE supervisor polls membership. Avoid a GROUP BY over the
        // entire message cache and loading account settings on every tick.
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await _db.Accounts.Select(a => a.Id).ToHashSetAsync(cancellationToken).ConfigureAwait(false); }
        finally { _dbGate.Release(); }
    }

    private async Task RunForegroundSyncAsync(Guid accountId, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            await SyncAndSendAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
    }

    private async Task SyncAndSendAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        try
        {
            await SyncAccountAsync(accountId, manual: false, cancellationToken).ConfigureAwait(false);
            await SendNowAsync(accountId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The account list is only a snapshot. Removal between IMAP and
            // SMTP must not terminate periodic work for the remaining accounts.
            if (!(await GetAccountIdsAsync(cancellationToken).ConfigureAwait(false)).Contains(accountId)) return;
            SetStatus(accountId, MapSyncError(ex));
        }
        AccountWorkCompleted?.Invoke(this, accountId);
    }

    private async Task RunForegroundAccountsAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        var loops = new Dictionary<Guid, (CancellationTokenSource Stop, Task Running)>();
        var retiring = new List<Task>();
        async Task RetireRemovedAsync(Guid id)
        {
            try
            {
                await Task.WhenAll(RetireAsync(id), _imapSessions.RetireAccountAsync(id)).ConfigureAwait(false);
            }
            finally { ClearAccountStatus(id); }
        }

        async Task RetireAsync(Guid id)
        {
            var (stop, running) = loops[id];
            loops.Remove(id);
            using (stop)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                try { await running.ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var accounts = await GetAccountIdsAsync(cancellationToken).ConfigureAwait(false);
                // A native prompt may outlive cancellation. Keep ownership
                // through shutdown, without delaying another Account's start.
                for (int i = retiring.Count - 1; i >= 0; --i)
                {
                    if (!retiring[i].IsCompleted) continue;
                    await retiring[i].ConfigureAwait(false);
                    retiring.RemoveAt(i);
                }
                foreach (var id in loops.Keys.Where(id => !accounts.Contains(id)).ToArray())
                    retiring.Add(RetireRemovedAsync(id));
                foreach (var id in accounts)
                {
                    if (loops.TryGetValue(id, out var loop))
                    {
                        if (!loop.Running.IsCompleted) continue;
                        await RetireAsync(id).ConfigureAwait(false);
                    }

                    var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    // A new Account starts immediately, independent of the prior
                    // tick or the time another server spends connecting.
                    var token = stop.Token;
                    var running = Task.WhenAll(
                        Task.Run(() => RunForegroundSyncAsync(id, interval, token), token),
                        Task.Run(() => IdleAccountAsync(id, token), token));
                    loops.Add(id, (stop, running));
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var id in loops.Keys.ToArray())
                retiring.Add(RetireAsync(id));
            await Task.WhenAll(retiring).ConfigureAwait(false);
        }
    }

    private async Task IdleAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var inbox = (await ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(mailbox => mailbox.Role == MailboxRole.Inbox);
                if (inbox is null)
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await WaitForInboxChangeAsync(accountId, inbox.Path, cancellationToken).ConfigureAwait(false);
                await SyncAndSendAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // A transport timeout must not stop the IDLE loop.
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ClearTrackerAsync(CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _db.ChangeTracker.Clear();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<IReadOnlyList<MailboxInfo>> ListMailboxesAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _db.Mailboxes.AsNoTracking()
                .Where(m => m.AccountId == accountId)
                .OrderBy(m => m.Name)
                .Select(m => new MailboxInfo(m.Id, m.AccountId, m.Name, m.Path, m.Role, m.UidValidity,
                    _db.Messages.Count(message =>
                        message.AccountId == accountId && message.MailboxId == m.Id
                        && message.IsRead == EF.Parameter(false))))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<IReadOnlyList<MessageInfo>> ListMessagesAsync(
        Guid accountId,
        Guid mailboxId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var messages = _db.Messages.Where(m => m.AccountId == accountId && m.MailboxId == mailboxId);
            var headers = await MessageHeaders(messages).ToListAsync(cancellationToken).ConfigureAwait(false);
            return OrderMessages(headers);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<IReadOnlyList<MessageThreadInfo>> ListMailboxThreadsAsync(
        Guid accountId,
        Guid mailboxId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var messages = _db.Messages.Where(m => m.AccountId == accountId && m.MailboxId == mailboxId);
            var headers = await MessageHeaders(messages).ToListAsync(cancellationToken).ConfigureAwait(false);
            return ReplyThreadIndex.Group(headers);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    /// <summary>
    /// Aggregates Messages from every Account's Inbox-role Mailbox as a query view —
    /// not a stored Mailbox/container.
    /// </summary>
    public async Task<IReadOnlyList<MessageInfo>> ListUnifiedInboxAsync(
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var headers = await MessageHeaders(UnifiedInboxMessages())
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return OrderMessages(headers);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<IReadOnlyList<MessageThreadInfo>> ListUnifiedInboxThreadsAsync(
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var headers = await MessageHeaders(UnifiedInboxMessages())
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return ReplyThreadIndex.Group(headers);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<string?> GetMessageBodyAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await _db.Messages
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    m => m.AccountId == accountId && m.Id == messageId,
                    cancellationToken)
                .ConfigureAwait(false);

            if (record is null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(record.BodyText))
            {
                return record.BodyText;
            }

            var stripped = HtmlText.Strip(record.BodyHtml);
            return string.IsNullOrWhiteSpace(stripped) ? record.BodyText : stripped;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<string?> GetMessageHtmlAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await _db.Messages
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    m => m.AccountId == accountId && m.Id == messageId,
                    cancellationToken)
                .ConfigureAwait(false);

            return record?.BodyHtml;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<string?> GetMessageHtmlForDisplayAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var html = await GetMessageHtmlAsync(accountId, messageId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(html))
        {
            return html;
        }

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await _db.Attachments
                .AsNoTracking()
                .Where(a => a.AccountId == accountId && a.MessageId == messageId && a.ContentId != null)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (records.Count == 0)
            {
                return html;
            }

            var parts = new List<(string ContentId, string ContentType, byte[] Content)>();
            foreach (var record in records)
            {
                var blobPath = StoredBlobPath(accountId, record.BlobRelativePath);
                if (!File.Exists(blobPath) || string.IsNullOrWhiteSpace(record.ContentId))
                {
                    continue;
                }

                var bytes = await File.ReadAllBytesAsync(blobPath, cancellationToken).ConfigureAwait(false);
                parts.Add((record.ContentId, record.ContentType, bytes));
            }

            return HtmlCidInliner.Inline(html, parts);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task MarkMailboxReadAsync(
        Guid accountId,
        Guid mailboxId,
        CancellationToken cancellationToken = default)
    {
        List<Guid> unreadIds;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            unreadIds = await _db.Messages
                .AsNoTracking()
                .Where(m => m.AccountId == accountId && m.MailboxId == mailboxId && !m.IsRead)
                .Select(m => m.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }

        foreach (var messageId in unreadIds)
        {
            await MarkReadAsync(accountId, messageId, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task MarkUnifiedInboxReadAsync(CancellationToken cancellationToken = default)
    {
        List<(Guid AccountId, Guid MessageId)> unread;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var inboxIds = await _db.Mailboxes
                .AsNoTracking()
                .Where(m => m.Role == MailboxRole.Inbox)
                .Select(m => m.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            unread = await _db.Messages
                .AsNoTracking()
                .Where(m => inboxIds.Contains(m.MailboxId) && !m.IsRead)
                .Select(m => new ValueTuple<Guid, Guid>(m.AccountId, m.Id))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }

        foreach (var (accountId, messageId) in unread)
        {
            await MarkReadAsync(accountId, messageId, cancellationToken).ConfigureAwait(false);
        }
    }


    public async Task<IReadOnlyList<AttachmentInfo>> ListAttachmentsAsync(
        Guid accountId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await _db.Attachments
                .AsNoTracking()
                .Where(a => a.AccountId == accountId && a.MessageId == messageId)
                .OrderBy(a => a.FileName)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return records
                .Select(a => new AttachmentInfo(
                    a.Id,
                    a.MessageId,
                    a.AccountId,
                    a.FileName,
                    a.ContentType)
                {
                    ContentOmitted = a.ContentOmitted,
                })
                .ToList();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<AttachmentContent?> OpenAttachmentAsync(
        Guid accountId,
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await _db.Attachments
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    a => a.AccountId == accountId && a.Id == attachmentId,
                    cancellationToken)
                .ConfigureAwait(false);

            if (record is null)
            {
                return null;
            }

            var blobPath = StoredBlobPath(accountId, record.BlobRelativePath);
            if (!File.Exists(blobPath))
            {
                return null;
            }

            var content = await File
                .ReadAllBytesAsync(blobPath, cancellationToken)
                .ConfigureAwait(false);

            return new AttachmentContent(
                record.Id,
                record.FileName,
                record.ContentType,
                content);
        }
        finally
        {
            _dbGate.Release();
        }
    }



    public async Task<IReadOnlyList<DraftInfo>> ListDraftsAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await _db.Drafts
                .AsNoTracking()
                .Where(d => d.AccountId == accountId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return records
                .OrderByDescending(d => d.UpdatedAt)
                .ThenBy(d => d.Subject)
                .Select(ToDraftInfo)
                .ToList();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task DiscardDraftAsync(
        Guid accountId,
        Guid draftId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var draft = await _db.Drafts
                .SingleOrDefaultAsync(d => d.AccountId == accountId && d.Id == draftId, cancellationToken)
                .ConfigureAwait(false);
            if (draft is null)
            {
                return;
            }

            await DeleteDraftAttachmentsLockedAsync(accountId, draftId, cancellationToken).ConfigureAwait(false);
            _db.Drafts.Remove(draft);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private readonly Dictionary<Guid, int> _pendingDraftAttachments = [];

    public async Task<DraftAttachmentInfo> AddDraftAttachmentAsync(
        Guid accountId,
        Guid draftId,
        string fileName,
        string contentType,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentNullException.ThrowIfNull(content);
        contentType = AttachmentContentType.Resolve(fileName, contentType);

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var draftExists = await _db.Drafts
                .AsNoTracking()
                .AnyAsync(d => d.AccountId == accountId && d.Id == draftId, cancellationToken)
                .ConfigureAwait(false);
            if (!draftExists)
            {
                throw new InvalidOperationException($"Draft '{draftId}' was not found.");
            }

            _pendingDraftAttachments[draftId] = _pendingDraftAttachments.GetValueOrDefault(draftId) + 1;
        }
        finally
        {
            _dbGate.Release();
        }

        var attachmentId = Guid.NewGuid();
        var blobRelativePath = BlobRelativePath(accountId, attachmentId);
        var blobPath = Path.Combine(_appDataDirectory, blobRelativePath);
        var saved = false;
        try
        {
            var digest = Convert.ToHexString(SHA256.HashData(content));
            Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);
            await File.WriteAllBytesAsync(blobPath, content, cancellationToken).ConfigureAwait(false);

            var record = new DraftAttachmentRecord
            {
                Id = attachmentId,
                AccountId = accountId,
                DraftId = draftId,
                FileName = fileName,
                ContentType = contentType,
                BlobRelativePath = blobRelativePath,
                ContentSha256 = digest,
            };
            await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                if (!await _db.Drafts.AsNoTracking().AnyAsync(d => d.AccountId == accountId && d.Id == draftId, cancellationToken)
                    .ConfigureAwait(false))
                    throw new InvalidOperationException("Draft no longer exists.");
                _db.DraftAttachments.Add(record);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                saved = true;
            }
            catch
            {
                _db.Entry(record).State = EntityState.Detached;
                throw;
            }
            finally
            {
                _dbGate.Release();
            }
            return new DraftAttachmentInfo(record.Id, record.DraftId, record.AccountId, record.FileName, record.ContentType);
        }
        finally
        {
            await _dbGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (--_pendingDraftAttachments[draftId] == 0)
                    _pendingDraftAttachments.Remove(draftId);
            }
            finally
            {
                _dbGate.Release();
            }
            if (!saved)
                DeleteBlobIfPresent(blobPath);
        }
    }

    public async Task<IReadOnlyList<DraftAttachmentInfo>> ListDraftAttachmentsAsync(
        Guid accountId,
        Guid draftId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await _db.DraftAttachments
                .AsNoTracking()
                .Where(a => a.AccountId == accountId && a.DraftId == draftId)
                .OrderBy(a => a.FileName)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return records
                .Select(a => new DraftAttachmentInfo(a.Id, a.DraftId, a.AccountId, a.FileName, a.ContentType))
                .ToList();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task RemoveDraftAttachmentAsync(
        Guid accountId,
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await _db.DraftAttachments
                .SingleOrDefaultAsync(
                    a => a.AccountId == accountId && a.Id == attachmentId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (record is null)
            {
                return;
            }

            var blobPath = StoredBlobPath(accountId, record.BlobRelativePath);
            if (File.Exists(blobPath))
            {
                File.Delete(blobPath);
            }

            _db.DraftAttachments.Remove(record);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private async Task DeleteDraftAttachmentsLockedAsync(
        Guid accountId,
        Guid draftId,
        CancellationToken cancellationToken)
    {
        var attachments = await _db.DraftAttachments
            .Where(a => a.AccountId == accountId && a.DraftId == draftId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var attachment in attachments)
        {
            var blobPath = StoredBlobPath(accountId, attachment.BlobRelativePath);
            if (File.Exists(blobPath))
            {
                File.Delete(blobPath);
            }
        }

        _db.DraftAttachments.RemoveRange(attachments);
    }


    public ValueTask DisposeAsync()
    {
        lock (_foregroundGate)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await StopForegroundSyncAsync().ConfigureAwait(false);
        // Manual commands also own leases. Let cancellation handlers finish
        // persisting status and releasing the SQLite connection before closing it.
        foreach (var gate in _accountWorkGates.Values)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            gate.Release();
        }
        await _imapSessions.DisposeAsync().ConfigureAwait(false);
        await _dbGate.WaitAsync().ConfigureAwait(false);
        try { await _db.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            _dbGate.Release();
            _dbGate.Dispose();
            _shutdown.Dispose();
        }
    }

    private SemaphoreSlim AccountWorkGate(Guid accountId) =>
        _accountWorkGates.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));

    private void SetStatus(Guid accountId, AccountStatus status)
    {
        lock (_statusGate)
        {
            _accountStatuses[accountId] = status;
        }
    }

    private const string AuthenticationFailedMessage = AccountStatus.AuthenticationFailedMessage;
    private const string SyncFailedMessage = "Could not sync this Account. Try again later.";
    private const string SendFailedMessage = "Could not send this Message. Try again later.";

    private static AccountStatus MapSyncError(Exception ex) =>
        ex is ImapAuthenticationException
            ? AccountStatus.AuthenticationFailed()
            : AccountStatus.Error(SyncFailedMessage);

    private static string MapSendFailure(Exception ex) =>
        ex is SmtpAuthenticationException
            ? AuthenticationFailedMessage
            : SendFailedMessage;

    private static string EncodeReplyReferences(string existingJson, string? internetMessageId)
    {
        var ids = PackedStringList.Decode(existingJson).ToList();
        if (!string.IsNullOrWhiteSpace(internetMessageId)
            && !ids.Contains(internetMessageId, StringComparer.OrdinalIgnoreCase))
        {
            ids.Add(internetMessageId);
        }

        return PackedStringList.Encode(ids);
    }

    private static string ForwardSubject(string subject) =>
        subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase)
            ? subject
            : "Fwd: " + subject;

    private static string FormatForwardedBody(
        string fromAddress,
        DateTimeOffset receivedAt,
        string subject,
        string bodyText)
    {
        var when = receivedAt.ToLocalTime().ToString(
            "yyyy-MM-dd HH:mm",
            System.Globalization.CultureInfo.InvariantCulture);
        return $"\n---------- Forwarded Message ----------\nFrom: {fromAddress}\nDate: {when}\nSubject: {subject}\n\n{bodyText}";
    }
    private static IReadOnlyList<string> DistinctAddresses(
        IEnumerable<string> addresses,
        IEnumerable<string> except)
    {
        var skip = except
            .Select(MailboxKey)
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var address in addresses)
        {
            var key = MailboxKey(address);
            if (key.Length == 0 || skip.Contains(key) || !seen.Add(key))
            {
                continue;
            }

            result.Add(address);
        }

        return result;
    }

    private static IReadOnlyList<string> ReplyDestinations(AccountRecord account, MessageRecord message)
    {
        if (IsFromSelf(account, message))
        {
            var to = PackedStringList.Decode(message.ToAddresses);
            var withoutSelf = DistinctAddresses(to, except: [account.EmailAddress]);
            if (withoutSelf.Count > 0)
            {
                return withoutSelf;
            }

            if (to.Count > 0)
            {
                return to;
            }

            return DistinctAddresses(
                PackedStringList.Decode(message.CcAddresses),
                except: [account.EmailAddress]);
        }

        var replyTo = PackedStringList.Decode(message.ReplyToAddresses);
        return replyTo.Count > 0 ? replyTo : [message.FromAddress];
    }

    private static bool IsFromSelf(AccountRecord account, MessageRecord message)
    {
        var self = MailboxKey(account.EmailAddress);
        var from = MailboxKey(message.FromAddress);
        return self.Length > 0 && from.Equals(self, StringComparison.OrdinalIgnoreCase);
    }

    private static string MailboxKey(string? value) =>
        MailAddresses.TryGetMailbox(value, out var address, out _) ? address : (value ?? string.Empty).Trim();
    private static string ReplySubject(string subject) =>
        subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
            ? subject
            : "Re: " + subject;

    private static string PlainBody(MessageRecord message)
    {
        if (!string.IsNullOrWhiteSpace(message.BodyText))
        {
            return message.BodyText;
        }

        return HtmlText.Strip(message.BodyHtml);
    }

    private static string QuoteForReply(string fromAddress, DateTimeOffset receivedAt, string bodyText)
    {
        var when = receivedAt.ToLocalTime().ToString(
            "yyyy-MM-dd HH:mm",
            System.Globalization.CultureInfo.InvariantCulture);
        var quoted = string.Join(
            "\n",
            bodyText.ReplaceLineEndings("\n").Split('\n').Select(line => "> " + line));
        return $"\nOn {when}, {fromAddress} wrote:\n\n{quoted}";
    }

    private static DraftInfo ToDraftInfo(DraftRecord record) =>
        new(
            record.Id,
            record.AccountId,
            PackedStringList.Decode(record.ToAddresses),
            record.Subject,
            record.BodyText,
            record.UpdatedAt)
        {
            CcAddresses = PackedStringList.Decode(record.CcAddresses),
            BccAddresses = PackedStringList.Decode(record.BccAddresses),
            InReplyTo = record.InReplyTo,
            References = PackedStringList.Decode(record.ReferencesJson),
            BodyHtml = record.BodyHtml,
        };

    private static OutboxItemInfo ToOutboxItemInfo(OutboxItemRecord record) =>
        new(
            record.Id,
            record.AccountId,
            record.State,
            record.Subject,
            record.ErrorMessage,
            record.UpdatedAt)
        {
            ToAddresses = PackedStringList.Decode(record.ToAddresses),
            CcAddresses = PackedStringList.Decode(record.CcAddresses),
            BccAddresses = PackedStringList.Decode(record.BccAddresses),
            AttachmentCount = record.AttachmentCount ?? 0,
            BodyText = record.BodyText,
            Attempts = OutboxAttemptLog.Decode(record.AttemptsJson),
        };

    private void RaiseInboxArrivals(IReadOnlyList<InboxArrival> arrivals)
    {
        // Only newly inserted rows reach this callback, after commit. The
        // unique UID mapping survives restart and avoids a lifetime ID cache.
        foreach (var arrival in arrivals)
            InboxMessageArrived?.Invoke(this, arrival);
    }

    private string AccountPartitionPath(Guid accountId) =>
        AccountPartition.DirectoryPath(_appDataDirectory, accountId);

    private static string BlobRelativePath(Guid accountId, Guid attachmentId) =>
        AttachmentBlob.RelativePath(accountId, attachmentId);

    private string StoredBlobPath(Guid accountId, string relativePath) =>
        AttachmentBlob.ResolvePath(_appDataDirectory, accountId, relativePath);

    public async Task<AccountInfo?> SetAccountSignatureAsync(
        Guid accountId,
        string? signature,
        CancellationToken cancellationToken = default)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _db.ChangeTracker.Clear();
            var record = await _db.Accounts
                .SingleOrDefaultAsync(a => a.Id == accountId, cancellationToken)
                .ConfigureAwait(false);
            if (record is null)
            {
                return null;
            }

            record.Signature = string.IsNullOrWhiteSpace(signature) ? null : signature.TrimEnd();
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return ToInfo(record);
        }
        finally
        {
            _db.ChangeTracker.Clear();
            _dbGate.Release();
        }
    }

    private static AccountInfo ToInfo(AccountRecord record) =>
        new(
            record.Id,
            record.DisplayName,
            record.EmailAddress,
            record.ImapHost,
            record.ImapPort,
            record.SmtpHost,
            record.SmtpPort,
            record.CredentialKind,
            record.CredentialHandle,
            record.OAuthProvider,
            record.OAuthAuthority)
        {
            Signature = record.Signature,
        };

    private static OAuthTokenMetadata RequireOAuthMetadata(AccountRecord account)
    {
        if (account.OAuthProvider is null
            || string.IsNullOrWhiteSpace(account.OAuthAuthority)
            || string.IsNullOrWhiteSpace(account.OAuthClientId))
        {
            throw new InvalidOperationException(
                $"Account '{account.Id}' is missing OAuth metadata.");
        }

        return new OAuthTokenMetadata(
            account.OAuthProvider.Value,
            account.OAuthAuthority,
            account.OAuthClientId);
    }

    /// <summary>
    /// Password Accounts return the stored secret; OAuth Accounts return a short-lived
    /// access token from Auth. Null means the OAuth Credential was invalidated.
    /// </summary>
    private async Task<string?> ResolveProtocolSecretAsync(
        CredentialKind credentialKind,
        OAuthTokenMetadata? oauthMetadata,
        string credentialSecret,
        string credentialHandle,
        bool invalidateOnAuthFailure,
        CancellationToken cancellationToken,
        Func<Task>? checkBinding = null)
    {
        if (credentialKind != CredentialKind.OAuth)
        {
            return credentialSecret;
        }

        ArgumentNullException.ThrowIfNull(oauthMetadata);

        var accessToken = await _auth
            .GetAccessTokenAsync(
                oauthMetadata,
                credentialHandle,
                invalidateOnAuthFailure,
                cancellationToken,
                checkBinding)
            .ConfigureAwait(false);

        return accessToken;
    }

    private IQueryable<MessageRecord> UnifiedInboxMessages()
    {
        var inboxIds = _db.Mailboxes.Where(m => m.Role == MailboxRole.Inbox).Select(m => m.Id);
        return _db.Messages.Where(m => inboxIds.Contains(m.MailboxId));
    }

    private IQueryable<MessageHeader> MessageHeaders(IQueryable<MessageRecord> messages) =>
        messages.AsNoTracking().Select(m => new MessageHeader(
            m.Id, m.AccountId, m.MailboxId, m.RemoteId, m.Subject, m.FromAddress, m.ReceivedAt,
            m.IsRead, m.IsFlagged, m.PreviewText, m.ToAddresses, m.CcAddresses, m.BccAddresses,
            m.ReplyToAddresses, m.InternetMessageId, m.ReferencesJson, m.SizeBytes,
            _db.Attachments.Any(a => a.MessageId == m.Id)));

    private static IReadOnlyList<MessageInfo> OrderMessages(
        IEnumerable<MessageHeader> headers, Dictionary<Guid, string>? snippets = null) =>
        headers.OrderByDescending(m => m.ReceivedAt).ThenBy(m => m.Subject, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Id)
            .Select(m => m.ToInfo(snippets?.GetValueOrDefault(m.Id))).ToList();
}
