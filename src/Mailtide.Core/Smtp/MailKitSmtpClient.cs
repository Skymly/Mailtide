using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Mailtide.Core.Smtp;

/// <summary>
/// Creates MailKitLite-backed SMTP protocol clients.
/// </summary>
public sealed class MailKitSmtpClientFactory : ISmtpClientFactory
{
    public ISmtpClient Create() => new MailKitSmtpClient();
}

internal sealed class MailKitSmtpClient : ISmtpClient
{
    private SubmissionClient? _client;

    public Task ConnectAndAuthenticateAsync(string host, int port, string username, string password,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(host, port, username, password, CredentialKind.Password, cancellationToken);

    public Task ConnectWithOAuthAsync(string host, int port, string username, string accessToken,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(host, port, username, accessToken, CredentialKind.OAuth, cancellationToken);

    private async Task ConnectAsync(string host, int port, string username, string secret,
        CredentialKind kind, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(secret);

        _client?.Dispose();
        _client = new SubmissionClient();

        try
        {
            await _client
                .ConnectAsync(host, port, MailTls.SocketOptions(host, port), cancellationToken)
                .ConfigureAwait(false);
            await MailAuthentication.AuthenticateAsync(_client, kind, username, secret, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            await DisposeClientAsync().ConfigureAwait(false);
            throw new SmtpAuthenticationException("SMTP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SmtpAuthenticationException)
        {
            await DisposeClientAsync().ConfigureAwait(false);
            throw new SmtpProtocolException("SMTP protocol failure.", ex);
        }
    }

    public async Task SubmitAsync(OutboundMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var client = EnsureAuthenticated();
        client.RecipientAccepted = false;

        try
        {
            using var mime = new MimeMessage();
            mime.From.Add(MailboxAddress.Parse(message.FromAddress));
            foreach (var to in message.ToAddresses)
            {
                mime.To.Add(MailboxAddress.Parse(to));
            }

            foreach (var cc in message.CcAddresses)
            {
                mime.Cc.Add(MailboxAddress.Parse(cc));
            }

            foreach (var bcc in message.BccAddresses)
            {
                mime.Bcc.Add(MailboxAddress.Parse(bcc));
            }

            if (!string.IsNullOrWhiteSpace(message.InReplyTo))
            {
                mime.InReplyTo = message.InReplyTo;
            }

            foreach (var reference in message.References)
            {
                mime.References.Add(reference);
            }

            mime.Subject = message.Subject;
            if (message.Attachments.Count == 0 && string.IsNullOrEmpty(message.BodyHtml))
            {
                mime.Body = new TextPart("plain")
                {
                    Text = message.BodyText,
                };
            }
            else
            {
                var builder = new BodyBuilder
                {
                    TextBody = message.BodyText,
                    HtmlBody = string.IsNullOrEmpty(message.BodyHtml) ? null : message.BodyHtml,
                };
                foreach (var attachment in message.Attachments)
                {
                    var type = ContentType.Parse(attachment.ContentType);
                    builder.Attachments.Add(attachment.FileName, attachment.Content, type);
                }

                mime.Body = builder.ToMessageBody();
            }

            await client.SendAsync(mime, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            throw new SmtpAuthenticationException("SMTP authentication failed.", ex);
        }
        catch (SmtpCommandException ex) when ((int)ex.StatusCode is >= 400 and <= 599)
        {
            throw new SmtpProtocolException("SMTP submission rejected.", ex);
        }
        catch (Exception ex) when (client.RecipientAccepted && ex is not OperationCanceledException)
        {
            throw new SmtpSubmissionUnconfirmedException(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SmtpAuthenticationException)
        {
            throw new SmtpProtocolException("SMTP protocol failure.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClientAsync().ConfigureAwait(false);
    }

    private async Task DisposeClientAsync()
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            if (_client.IsConnected)
            {
                // QUIT cannot change the DATA result. A peer that never answers
                // it must not hold the Account lease through application shutdown.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _client.DisconnectAsync(quit: true, deadline.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort disconnect on dispose.
        }
        finally
        {
            _client.Dispose();
            _client = null;
        }
    }

    private SubmissionClient EnsureAuthenticated()
    {
        if (_client is null || !_client.IsAuthenticated)
        {
            throw new InvalidOperationException("SMTP client is not authenticated.");
        }

        return _client;
    }

    // Before any RCPT succeeds, the server cannot have accepted the Message.
    // Once a recipient is accepted, prefer manual verification on a broken wire.
    private sealed class SubmissionClient : SmtpClient
    {
        public bool RecipientAccepted { get; set; }

        protected override void OnRecipientAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
        {
            RecipientAccepted = true;
            base.OnRecipientAccepted(message, mailbox, response);
        }
    }
}
