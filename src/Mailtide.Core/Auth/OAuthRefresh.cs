namespace Mailtide.Core.Auth;

/// <summary>
/// Convert a Host's token exchange into the Credential contract. Only a
/// rejected refresh grant permits Core to remove the existing secret.
/// </summary>
public static class OAuthRefresh
{
    public static async Task<OAuthAccessTokenResult> ExchangeAsync(
        Func<CancellationToken, Task<(string? AccessToken, string? RefreshSecret, string? Error)>> exchange,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (string? AccessToken, string? RefreshSecret, string? Error) result;
        try
        {
            result = await exchange(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // HTTP timeouts can also throw OperationCanceledException. Only
            // the caller's token is allowed to stop foreground work.
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Could not complete the OAuth token request.", ex);
        }

        if (!string.IsNullOrWhiteSpace(result.AccessToken))
        {
            // Deliver any rotation even if the caller cancelled as the response arrived.
            return new(result.AccessToken, string.IsNullOrWhiteSpace(result.RefreshSecret) ? null : result.RefreshSecret);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (result.Error == "invalid_grant")
            throw new OAuthAuthenticationException("Refresh grant rejected. Sign in again.");
        // Discovery, client configuration and malformed responses are not
        // evidence of a revoked grant. Avoid exposing provider error text.
        throw new IOException("The OAuth service did not return an access token.");
    }
}
