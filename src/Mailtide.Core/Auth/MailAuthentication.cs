using MailKit;
using MailKit.Security;

namespace Mailtide.Core;

/// <summary>Keep OAuth tokens out of password mechanisms on both mail transports.</summary>
internal static class MailAuthentication
{
    public static Task AuthenticateAsync(IMailService service, CredentialKind kind, string username,
        string secret, CancellationToken ct)
    {
        if (kind == CredentialKind.Password)
            return service.AuthenticateAsync(username, secret, ct);

        var mechanism = new SaslMechanismOAuth2(username, secret);
        if (kind != CredentialKind.OAuth || !service.AuthenticationMechanisms.Contains(mechanism.MechanismName))
            throw new AuthenticationException("Server did not advertise XOAUTH2.");
        return service.AuthenticateAsync(mechanism, ct);
    }
}
