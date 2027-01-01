using Mailtide.Core.Auth;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private async Task<AccountInfo?> UpdateBindingAsync(Guid accountId, ManualAccountDraft? manual,
        OAuthAuthorizationResult? authorization, CancellationToken cancellationToken, Guid request = default)
    {
        var gate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        var ct = lifetime.Token;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            const string busy = "This Account is busy in another window. Wait for sync and sending to finish.";
            using var sync = TryAcquireAccountLease(accountId, "sync") ?? throw new InvalidOperationException(busy);
            using var send = TryAcquireSmtpLease(accountId) ?? throw new InvalidOperationException(busy);
            var before = await ReadAccountSnapshotAsync(accountId, ct).ConfigureAwait(false);
            if (before is null) return null;
            using var signIn = authorization is null ? null : AcquireAuthorizationLease(accountId);
            if (signIn is not null && ReadGeneration(signIn) != request)
                throw new InvalidOperationException("A newer sign-in superseded this request.");
            if (manual is not null && before.CredentialKind != CredentialKind.Password)
                throw new InvalidOperationException($"Account '{accountId}' is not a Password Account.");
            if (authorization is not null && (before.CredentialKind != CredentialKind.OAuth
                || before.OAuthProvider != authorization.Metadata.Provider))
                throw new InvalidOperationException($"Account '{accountId}' is not an OAuth Account.");

            var email = manual?.EmailAddress ?? authorization!.EmailAddress;
            var loginChanged = before.EmailAddress != email || (manual is not null &&
                (!string.Equals(before.ImapHost, manual.ImapHost, StringComparison.OrdinalIgnoreCase)
                 || before.ImapPort != manual.ImapPort));
            if (loginChanged)
            {
                await _dbGate.WaitAsync(ct).ConfigureAwait(false);
                try { await RequireEmptyAccountLockedAsync(accountId, ct).ConfigureAwait(false); }
                finally { _dbGate.Release(); }
            }

            if (authorization is not null && (loginChanged || RequireOAuthMetadata(before) != authorization.Metadata))
                return await SwitchOAuthLoginAsync(before, authorization, loginChanged, ct).ConfigureAwait(false);

            // Only the per-Account leases span a prompt. A different endpoint
            // must never observe the password intended for the new binding.
            var secret = manual?.Password ?? authorization?.RefreshSecret;
            var stage = manual is not null && !string.IsNullOrWhiteSpace(secret) && (loginChanged
                || before.SmtpPort != manual.SmtpPort
                || !string.Equals(before.SmtpHost, manual.SmtpHost, StringComparison.OrdinalIgnoreCase));
            var handle = stage ? $"account:{accountId:D}:credential:{Guid.NewGuid():N}" : before.CredentialHandle;
            try
            {
                if (authorization is not null)
                    await _auth.StoreRefreshSecretAsync(handle, authorization.RefreshSecret, ct).ConfigureAwait(false);
                else if (!string.IsNullOrWhiteSpace(secret))
                {
                    using var change = await _auth.AcquireChangeAsync(handle, ct).ConfigureAwait(false);
                    await _secureStorage.StoreSecretAsync(handle, secret, ct).ConfigureAwait(false);
                }

                return await CommitBindingAsync(before, manual, email, handle, loginChanged, ct).ConfigureAwait(false);
            }
            finally
            {
                if (stage)
                {
                    // Commit may have succeeded even if the provider threw. Re-read
                    // after disposal and never delete a potentially active handle.
                    var current = await ReadAccountSnapshotAsync(accountId, CancellationToken.None).ConfigureAwait(false);
                    var obsolete = current?.CredentialHandle == handle ? before.CredentialHandle : handle;
                    await _auth.DeleteCredentialSecretAsync(obsolete, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                if (authorization is not null || !string.IsNullOrWhiteSpace(manual?.Password))
                    await _imapSessions.RetireAccountAsync(accountId).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
    }

    private async Task<AccountInfo> SwitchOAuthLoginAsync(AccountRecord before, OAuthAuthorizationResult grant,
        bool loginChanged, CancellationToken ct)
    {
        // This API preserves the original handle. While changing its meaning,
        // keep exchanges out and leave it empty across the SQLite commit. Even
        // a hard stop can then require sign-in but cannot pair two identities.
        var handle = before.CredentialHandle;
        using var change = await _auth.AcquireChangeAsync(handle, ct).ConfigureAwait(false);
        var original = await _secureStorage.RetrieveSecretAsync(handle, ct).ConfigureAwait(false);
        try
        {
            await _secureStorage.DeleteSecretAsync(handle, ct).ConfigureAwait(false);
            return await CommitBindingAsync(before, null, grant.EmailAddress, handle, loginChanged, ct,
                grant.Metadata).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                var current = await ReadAccountSnapshotAsync(before.Id, CancellationToken.None).ConfigureAwait(false);
                if (current?.CredentialHandle == handle)
                {
                    var selected = current.EmailAddress == grant.EmailAddress && RequireOAuthMetadata(current) == grant.Metadata
                        ? grant.RefreshSecret
                        : ToImapEndpoint(current) == ToImapEndpoint(before) ? original : null;
                    if (selected is not null)
                        await _secureStorage.StoreSecretAsync(handle, selected, CancellationToken.None).ConfigureAwait(false);
                    else SetStatus(before.Id, AccountStatus.AuthenticationFailed());
                }
            }
            catch
            {
                SetStatus(before.Id, AccountStatus.AuthenticationFailed());
                throw;
            }
        }
    }

    private async Task<AccountInfo> CommitBindingAsync(AccountRecord before, ManualAccountDraft? manual,
        string email, string handle, bool loginChanged, CancellationToken ct, OAuthTokenMetadata? metadata = null)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
            var accountId = before.Id;
            var record = await _db.Accounts.SingleOrDefaultAsync(a => a.Id == accountId, ct).ConfigureAwait(false);
            if (record is null || ToImapEndpoint(record) != ToImapEndpoint(before)
                || record.SmtpHost != before.SmtpHost || record.SmtpPort != before.SmtpPort
                || record.DisplayName != before.DisplayName)
                throw new InvalidOperationException("The Account changed. Refresh before editing it.");

            if (loginChanged)
            {
                // Another window could have saved a draft during the prompt.
                await RequireEmptyAccountLockedAsync(accountId, ct).ConfigureAwait(false);
                await _db.Mailboxes.Where(m => m.AccountId == accountId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            if (manual is not null)
            {
                record.DisplayName = manual.DisplayName;
                record.ImapHost = manual.ImapHost;
                record.ImapPort = manual.ImapPort;
                record.SmtpHost = manual.SmtpHost;
                record.SmtpPort = manual.SmtpPort;
            }
            record.CredentialHandle = handle;
            record.EmailAddress = email;
            if (metadata is not null)
            {
                record.OAuthAuthority = metadata.Authority;
                record.OAuthClientId = metadata.ClientId;
            }
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            SetStatus(accountId, AccountStatus.Idle());
            return ToInfo(record);
        }
        finally
        {
            _db.ChangeTracker.Clear();
            _dbGate.Release();
        }
    }

    // UIDVALIDITY only identifies a Mailbox within the same login.
    private async Task RequireEmptyAccountLockedAsync(Guid accountId, CancellationToken ct)
    {
        if (await _db.Messages.AnyAsync(m => m.AccountId == accountId, ct).ConfigureAwait(false)
            || await _db.PendingFlags.AnyAsync(p => p.AccountId == accountId, ct).ConfigureAwait(false)
            || await _db.Drafts.AnyAsync(d => d.AccountId == accountId, ct).ConfigureAwait(false)
            || await _db.OutboxItems.AnyAsync(o => o.AccountId == accountId, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Add a new Account for a different email address or IMAP server. This Account contains local mail.");
    }
}
