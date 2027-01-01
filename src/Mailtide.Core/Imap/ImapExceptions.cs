namespace Mailtide.Core.Imap;

/// <summary>
/// Authentication rejected by the mail server. Core maps this to a human-readable Account error.
/// </summary>
public sealed class ImapAuthenticationException : Exception
{
    public ImapAuthenticationException()
        : base("IMAP authentication failed.")
    {
    }

    public ImapAuthenticationException(string message)
        : base(message)
    {
    }

    public ImapAuthenticationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Protocol-level failure while talking to the mail server. Core maps this without leaking wire details.
/// </summary>
public sealed class ImapProtocolException : Exception
{
    public ImapProtocolException()
        : base("IMAP protocol failure.")
    {
    }

    public ImapProtocolException(string message)
        : base(message)
    {
    }

    public ImapProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal sealed class FlagRejectedException(bool identityChanged = false) : Exception
{
    internal bool IdentityChanged { get; } = identityChanged;
}

/// <summary>MOVE may have run. Do not issue another MOVE until the Account has been reconciled.</summary>
public sealed class MoveUnconfirmedException(Exception innerException)
    : Exception("Move could not be confirmed. Sync and check both Mailboxes before retrying.", innerException);

/// <summary>COPY may have run. The source UID can remain valid even after success.</summary>
public sealed class CopyUnconfirmedException(Exception innerException)
    : Exception("Copy could not be confirmed. Sync and check both Mailboxes before retrying.", innerException);
