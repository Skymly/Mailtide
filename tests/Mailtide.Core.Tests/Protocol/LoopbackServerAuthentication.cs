using System.Text;

namespace Mailtide.Core.Tests.Protocol;

// Record methods only. Neither the decoded token nor its SASL exchange belongs
// in a test result, even when the issuer and both endpoints are synthetic.
internal sealed class LoopbackAuthentication
{
    private int _passwordRequests;
    private int _oauthRequests;

    public bool OAuthEnabled { get; set; }
    public bool PasswordEnabled { get; set; } = true;
    public bool RejectOAuth { get; set; }

    public int PasswordRequests => Volatile.Read(ref _passwordRequests);
    public int OAuthRequests => Volatile.Read(ref _oauthRequests);

    public string ImapCapabilities =>
        (PasswordEnabled ? "AUTH=PLAIN AUTH=LOGIN LOGIN" : "LOGINDISABLED")
        + (OAuthEnabled ? " AUTH=XOAUTH2" : "");

    public string SmtpMechanisms =>
        ((PasswordEnabled ? "LOGIN PLAIN" : "") + (OAuthEnabled ? " XOAUTH2" : "")).Trim();

    public bool AllowPassword()
    {
        Interlocked.Increment(ref _passwordRequests);
        return PasswordEnabled;
    }

    public async Task<bool> AcceptOAuthAsync(string command, string challenge, StreamReader reader,
        StreamWriter writer, string username, string expectedAccess)
    {
        Interlocked.Increment(ref _oauthRequests);
        if (!OAuthEnabled) return false;
        var fields = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? response;
        if (fields.Length == 2)
        {
            await writer.WriteLineAsync(challenge).ConfigureAwait(false);
            response = await reader.ReadLineAsync().ConfigureAwait(false);
        }
        else
        {
            response = fields.Length == 3 ? fields[2] : null;
        }

        var expected = $"user={username}\u0001auth=Bearer {expectedAccess}\u0001\u0001";
        return !RejectOAuth && response == Convert.ToBase64String(Encoding.UTF8.GetBytes(expected));
    }
}
