namespace Mailtide.Core.Smtp;

/// <summary>
/// Authentication rejected by the mail server. Core maps this to a human-readable error.
/// </summary>
public sealed class SmtpAuthenticationException : Exception
{
    public SmtpAuthenticationException()
        : base("SMTP authentication failed.")
    {
    }

    public SmtpAuthenticationException(string message)
        : base(message)
    {
    }

    public SmtpAuthenticationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Connection failure or definite non-acceptance. Never use this for a lost acknowledgement.
/// </summary>
public sealed class SmtpProtocolException : Exception
{
    internal bool RequiresSmtpUtf8 { get; init; }

    public SmtpProtocolException()
        : base("SMTP protocol failure.")
    {
    }

    public SmtpProtocolException(string message)
        : base(message)
    {
    }

    public SmtpProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The server may already have accepted DATA. Automatic retry is unsafe.</summary>
public sealed class SmtpSubmissionUnconfirmedException(Exception innerException)
    : Exception("SMTP submission could not be confirmed.", innerException);
