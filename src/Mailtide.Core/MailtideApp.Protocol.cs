using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Mailtide.Core.Store;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    private readonly record struct AccountImapEndpoint(
        string Host,
        int Port,
        string EmailAddress,
        string CredentialHandle,
        CredentialKind CredentialKind,
        OAuthTokenMetadata? OAuthMetadata);

    private static AccountImapEndpoint ToImapEndpoint(AccountRecord account) =>
        new(
            account.ImapHost,
            account.ImapPort,
            account.EmailAddress,
            account.CredentialHandle,
            account.CredentialKind,
            account.CredentialKind == CredentialKind.OAuth ? RequireOAuthMetadata(account) : null);

    private async Task<(AccountImapEndpoint Endpoint, string? Secret)> BindImapEndpointAsync(
        AccountRecord account,
        CancellationToken cancellationToken)
    {
        var endpoint = ToImapEndpoint(account);
        var secret = await _auth
            .RetrieveCredentialSecretAsync(endpoint.CredentialHandle, cancellationToken)
            .ConfigureAwait(false);
        return (endpoint, secret);
    }

    private readonly record struct PreparedImap(
        AccountImapEndpoint Endpoint,
        string ProtocolSecret);

    private async Task<PreparedImap?> TryPrepareImapAsync(
        Guid accountId,
        bool reportStatus,
        bool invalidateOnAuthFailure,
        bool catchResolveFailures,
        CancellationToken cancellationToken)
    {
        AccountImapEndpoint endpoint;
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var account = await RequireAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
            endpoint = ToImapEndpoint(account);
        }
        finally
        {
            _dbGate.Release();
        }

        try
        {
            // A keyring unlock may require user interaction. Cached mail
            // and unrelated Accounts must stay available while it is pending.
            var secret = await _auth.RetrieveCredentialSecretAsync(endpoint.CredentialHandle, cancellationToken)
                .ConfigureAwait(false);
            var protocolSecret = await ResolveImapSecretAsync(
                    endpoint,
                    secret,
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

    private async Task<string?> ResolveImapSecretAsync(
        AccountImapEndpoint endpoint,
        string? secret,
        bool reportStatus,
        Guid accountId,
        CancellationToken cancellationToken,
        bool invalidateOnAuthFailure = true)
    {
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
                cancellationToken)
            .ConfigureAwait(false);

        if (protocolSecret is null)
        {
            if (reportStatus)
            {
                SetStatus(accountId, AccountStatus.AuthenticationFailed());
                return null;
            }

            throw new InvalidOperationException(AuthenticationFailedMessage);
        }

        return protocolSecret;
    }

    private Task UsingImapClientAsync(
        AccountImapEndpoint endpoint,
        string protocolSecret,
        Func<IImapClient, Task> action,
        CancellationToken cancellationToken,
        ImapSessionPool.Kind kind = ImapSessionPool.Kind.Command) =>
        _imapSessions.UseAsync(
            kind,
            endpoint.Host,
            endpoint.Port,
            endpoint.EmailAddress,
            protocolSecret,
            action,
            cancellationToken,
            endpoint.CredentialKind);

    private async Task UsingAuthenticatedImapAsync(
        AccountImapEndpoint endpoint,
        string? secret,
        Func<IImapClient, Task> action,
        CancellationToken cancellationToken)
    {
        var protocolSecret = await ResolveImapSecretAsync(
                endpoint,
                secret,
                reportStatus: false,
                accountId: default,
                cancellationToken)
            .ConfigureAwait(false);
        await UsingImapClientAsync(endpoint, protocolSecret!, action, cancellationToken)
            .ConfigureAwait(false);
    }
}
