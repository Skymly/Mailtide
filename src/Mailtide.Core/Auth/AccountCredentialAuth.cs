using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Security;

namespace Mailtide.Core.Auth;

/// <summary>
/// Owns OAuth Credential obtain / refresh / invalidate for Accounts.
/// Sync and send only consume short-lived access tokens from this type.
/// </summary>
internal sealed class AccountCredentialAuth
{
    private readonly IOAuthClient _oauthClient;
    private readonly ISecureStorage _secureStorage;
    private readonly string _appDataDirectory;

    public AccountCredentialAuth(IOAuthClient oauthClient, ISecureStorage secureStorage, string appDataDirectory)
    {
        _oauthClient = oauthClient;
        _secureStorage = secureStorage;
        _appDataDirectory = appDataDirectory;
    }

    public async Task<OAuthAuthorizationResult> ObtainAsync(
        OAuthProvider provider,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _oauthClient
                .AuthorizeAsync(new OAuthAuthorizeRequest(provider), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OAuthAuthenticationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NotSupportedException)
        {
            throw new OAuthAuthenticationException(
                "OAuth authorization failed.",
                ex);
        }
    }

    public async Task StoreRefreshSecretAsync(
        string credentialHandle,
        string refreshSecret,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireChangeAsync(credentialHandle, cancellationToken).ConfigureAwait(false);
        await _secureStorage.StoreSecretAsync(credentialHandle, refreshSecret, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteCredentialSecretAsync(
        string credentialHandle,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireChangeAsync(credentialHandle, cancellationToken).ConfigureAwait(false);
        await _secureStorage.DeleteSecretAsync(credentialHandle, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid> ReadGenerationAsync(string credentialHandle, CancellationToken ct)
    {
        using var lease = await AcquireAsync(credentialHandle, "credential", ct).ConfigureAwait(false);
        return MailtideApp.ReadGeneration(lease);
    }

    public async Task<FileStream> AcquireChangeAsync(string credentialHandle, CancellationToken ct)
    {
        var lease = await AcquireAsync(credentialHandle, "credential", ct).ConfigureAwait(false);
        try
        {
            MailtideApp.RenewGeneration(lease);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public Task<string?> RetrieveCredentialSecretAsync(
        string credentialHandle,
        CancellationToken cancellationToken) =>
        _secureStorage.RetrieveSecretAsync(credentialHandle, cancellationToken);

    /// <summary>
    /// Returns a usable access token, or null when the OAuth Credential is invalid
    /// (caller should surface re-sign-in). Non-auth failures propagate.
    /// Only one window may exchange a particular refresh secret at a time.
    /// A user can still remove or reauthorize the Account while the IdP is busy.
    /// </summary>
    public async Task<string?> GetAccessTokenAsync(
        OAuthTokenMetadata metadata,
        string credentialHandle,
        bool invalidateOnAuthFailure,
        CancellationToken cancellationToken,
        Func<Task>? checkBinding = null)
    {
        using var exchange = await AcquireAsync(credentialHandle, "refresh", cancellationToken).ConfigureAwait(false);
        string? original;
        Guid generation;
        using (var read = await AcquireAsync(credentialHandle, "credential", cancellationToken).ConfigureAwait(false))
        {
            generation = MailtideApp.ReadGeneration(read);
            if (checkBinding is not null) await checkBinding().ConfigureAwait(false);
            original = await RetrieveCredentialSecretAsync(credentialHandle, cancellationToken)
                .ConfigureAwait(false);
        }
        if (string.IsNullOrWhiteSpace(original)) return null;

        OAuthAccessTokenResult? result;
        try
        {
            result = await _oauthClient.RefreshAsync(new OAuthRefreshRequest(original, metadata), cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result?.AccessToken))
                throw new IOException("The OAuth service did not return an access token.");
        }
        catch (OAuthAuthenticationException)
        {
            result = null;
        }

        // A successful rotation may already have retired the original. Finish
        // its local write before observing cancellation, but never resurrect a
        // removed Credential or issue an access token for a superseded login.
        bool rotated = !string.IsNullOrWhiteSpace(result?.RefreshSecret) && result.RefreshSecret != original;
        var commit = rotated ? CancellationToken.None : cancellationToken;
        using var lease = await AcquireAsync(credentialHandle, "credential", commit).ConfigureAwait(false);
        if (MailtideApp.ReadGeneration(lease) != generation) return null;
        var current = await RetrieveCredentialSecretAsync(credentialHandle, commit).ConfigureAwait(false);
        if (current != original) return null;
        if (result is null)
        {
            if (invalidateOnAuthFailure)
                await _secureStorage.DeleteSecretAsync(credentialHandle, commit).ConfigureAwait(false);
            return null;
        }
        if (rotated)
            await _secureStorage.StoreSecretAsync(credentialHandle, result.RefreshSecret!, commit).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result.AccessToken;
    }

    private async Task<FileStream> AcquireAsync(string handle, string operation, CancellationToken ct)
    {
        // Handles can be legacy strings with path separators or colons.
        // Lock names depend only on the handle, never on a secret.
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(handle)));
        var path = Path.Combine(_appDataDirectory, $".{operation}-{id}.lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (MailtideApp.TryAcquireLease(path) is { } lease) return lease;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    public Task InvalidateAsync(string credentialHandle, CancellationToken cancellationToken) =>
        DeleteCredentialSecretAsync(credentialHandle, cancellationToken);
}
