using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Mailtide.Core.Store;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private readonly record struct AccountImapEndpoint(
        Guid AccountId,
        string Host,
        int Port,
        string EmailAddress,
        string CredentialHandle,
        CredentialKind CredentialKind,
        OAuthTokenMetadata? OAuthMetadata);

    private static AccountImapEndpoint ToImapEndpoint(AccountRecord account) =>
        new(
            account.Id,
            account.ImapHost,
            account.ImapPort,
            account.EmailAddress,
            account.CredentialHandle,
            account.CredentialKind,
            account.CredentialKind == CredentialKind.OAuth ? RequireOAuthMetadata(account) : null);

    private sealed class ImapAuthorization(string secret, Guid generation)
    {
        public string Secret { get; } = secret;
        public Guid Generation { get; } = generation;
    }

    private readonly record struct PreparedImap(
        AccountImapEndpoint Endpoint,
        ImapAuthorization ProtocolSecret);

    private async Task<PreparedImap?> TryPrepareImapAsync(
        Guid accountId,
        bool reportStatus,
        bool invalidateOnAuthFailure,
        bool catchResolveFailures,
        CancellationToken cancellationToken)
    {
        var endpoint = await ReadImapEndpointAsync(accountId, cancellationToken).ConfigureAwait(false);

        try
        {
            var protocolSecret = await ResolveImapSecretAsync(
                    endpoint,
                    reportStatus,
                    accountId,
                    cancellationToken,
                    invalidateOnAuthFailure)
                .ConfigureAwait(false);
            if (protocolSecret is null)
            {
                return null;
            }

            return new PreparedImap(endpoint, protocolSecret);
        }
        catch (Exception ex) when (catchResolveFailures && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            SetStatus(accountId, MapSyncError(ex));
            return null;
        }
    }

    private async Task<AccountImapEndpoint> ReadImapEndpointAsync(Guid accountId, CancellationToken ct)
    {
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try { return ToImapEndpoint(await RequireAccountAsync(accountId, ct).ConfigureAwait(false)); }
        finally { _dbGate.Release(); }
    }

    private async Task<ImapAuthorization?> ResolveImapSecretAsync(
        AccountImapEndpoint endpoint,
        bool reportStatus,
        Guid accountId,
        CancellationToken cancellationToken,
        bool invalidateOnAuthFailure = true)
    {
        // A keyring prompt can outlive the Account. Never hold the shared database
        // gate across the prompt or OAuth refresh, and recheck before using the result.
        var generation = await _auth.ReadGenerationAsync(endpoint.CredentialHandle, cancellationToken)
            .ConfigureAwait(false);
        var secret = await _auth.RetrieveCredentialSecretAsync(endpoint.CredentialHandle, cancellationToken)
            .ConfigureAwait(false);
        await CheckBindingAsync().ConfigureAwait(false);
        if (secret is null)
        {
            if (reportStatus)
            {
                SetStatus(accountId, AccountStatus.AuthenticationFailed());
                return null;
            }

            throw new InvalidOperationException(AuthenticationFailedMessage);
        }

        var protocolSecret = await ResolveProtocolSecretAsync(
                endpoint.CredentialKind,
                endpoint.OAuthMetadata,
                secret,
                endpoint.CredentialHandle,
                invalidateOnAuthFailure: invalidateOnAuthFailure,
                cancellationToken,
                CheckBindingAsync)
            .ConfigureAwait(false);

        if (endpoint.CredentialKind == CredentialKind.OAuth)
            await CheckBindingAsync().ConfigureAwait(false);

        if (protocolSecret is null)
        {
            if (reportStatus)
            {
                SetStatus(accountId, AccountStatus.AuthenticationFailed());
                return null;
            }

            throw new InvalidOperationException(AuthenticationFailedMessage);
        }

        if (generation != await _auth.ReadGenerationAsync(endpoint.CredentialHandle, cancellationToken)
                .ConfigureAwait(false))
            throw new InvalidOperationException("Sign-in changed while preparing IMAP. Retry the operation.");
        return new ImapAuthorization(protocolSecret, generation);

        async Task CheckBindingAsync()
        {
            var current = await ReadImapEndpointAsync(accountId, cancellationToken).ConfigureAwait(false);
            if (current != endpoint)
                throw new InvalidOperationException("Account changed while preparing IMAP. Retry the operation.");
        }
    }

    private Task UsingImapClientAsync(
        AccountImapEndpoint endpoint,
        ImapAuthorization protocolSecret,
        Func<IImapClient, Task> action,
        CancellationToken cancellationToken) =>
        UsingImapClientAsync(endpoint, protocolSecret, (client, _) => action(client), cancellationToken,
            ImapSessionPool.Kind.Command);

    private Task UsingImapClientAsync(
        AccountImapEndpoint endpoint,
        ImapAuthorization protocolSecret,
        Func<IImapClient, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        ImapSessionPool.Kind kind) =>
        _imapSessions.UseAsync(
            kind,
            endpoint.Host,
            endpoint.Port,
            endpoint.EmailAddress,
            protocolSecret.Secret,
            action,
            cancellationToken,
            endpoint.CredentialKind,
            endpoint.AccountId,
            protocolSecret.Generation);

    private async Task UsingAuthenticatedImapAsync(
        Guid accountId,
        AccountImapEndpoint endpoint,
        Func<IImapClient, CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        var protocolSecret = await ResolveImapSecretAsync(
                endpoint,
                reportStatus: false,
                accountId,
                cancellationToken)
            .ConfigureAwait(false);
        await UsingImapClientAsync(endpoint, protocolSecret!, action, cancellationToken, ImapSessionPool.Kind.Command)
            .ConfigureAwait(false);
    }
}
