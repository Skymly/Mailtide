namespace Mailtide.Core.Smtp;

/// <summary>
/// Host/test-provided factory for protocol clients.
/// Core ships <see cref="MailKitSmtpClientFactory"/>; hosts wire it (or a fake in tests).
/// </summary>
public interface ISmtpClientFactory
{
    ISmtpClient Create();
}

/// <summary>
/// Protocol port for submitting outbound Messages.
/// </summary>
public interface ISmtpClient : IAsyncDisposable
{
    Task ConnectAndAuthenticateAsync(
        string host,
        int port,
        string username,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>Use the bearer token only with an explicitly supported OAuth mechanism.</summary>
    Task ConnectWithOAuthAsync(string host, int port, string username, string accessToken,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This client does not support OAuth.");

    /// <summary>
    /// Return only after positive acceptance. Throw <see cref="SmtpProtocolException"/>
    /// or <see cref="SmtpAuthenticationException"/> only for definite non-acceptance.
    /// Any other exception (including cancellation) requires manual reconciliation.
    /// </summary>
    Task SubmitAsync(OutboundMessage message, CancellationToken cancellationToken = default);
}

public sealed record OutboundMessage(
    string FromAddress,
    IReadOnlyList<string> ToAddresses,
    string Subject,
    string BodyText)
{
    public IReadOnlyList<string> CcAddresses { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> BccAddresses { get; init; } = Array.Empty<string>();

    public string? InReplyTo { get; init; }

    public IReadOnlyList<string> References { get; init; } = Array.Empty<string>();

    public IReadOnlyList<OutboundAttachment> Attachments { get; init; } = Array.Empty<OutboundAttachment>();

    public string? BodyHtml { get; init; }
}

public sealed record OutboundAttachment(
    string FileName,
    string ContentType,
    byte[] Content)
{
    public string? ContentId { get; init; }
}
