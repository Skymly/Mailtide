using MailKit;

namespace Mailtide.Core.Imap;

// MailKitLite removes bracketed status codes from ImapCommandException.
// Match only the tag and a few fixed prefixes during SELECT and UID STORE. No wire
// transcript, no response text and no inspection of sign-in or message data.
internal sealed class StoreResponse : IProtocolLogger
{
    private static readonly (string Prefix, Failure Kind)[] Codes =
    [
        (" NO [UNAVAILABLE]", Failure.Temporary),
        (" NO [INUSE]", Failure.Temporary),
        (" NO [SERVERBUG]", Failure.Temporary),
        (" NO [AUTHENTICATIONFAILED]", Failure.SignIn),
        (" NO [EXPIRED]", Failure.SignIn),
    ];

    internal enum Failure { Other, Temporary, SignIn }
    private readonly byte[] _tag = new byte[16];
    private int _length, _index, _possible;
    private bool _active, _tagComplete;

    public IAuthenticationSecretDetector? AuthenticationSecretDetector { get; set; }
    internal Failure Result { get; private set; }

    internal void Begin()
    {
        End();
        _active = true;
        StartLine();
    }

    internal void End()
    {
        _active = _tagComplete = false;
        _length = 0;
        Result = Failure.Other;
        Array.Clear(_tag);
    }

    private void StartLine()
    {
        _index = 0;
        _possible = (1 << Codes.Length) - 1;
    }

    public void LogClient(byte[] buffer, int offset, int count)
    {
        if (!_active || _tagComplete) return;
        foreach (var b in buffer.AsSpan(offset, count))
        {
            if (b == ' ' && _length != 0)
            {
                _tagComplete = true;
                return;
            }
            if (_length == _tag.Length || !char.IsAsciiLetterOrDigit((char)b))
            {
                End();
                return;
            }
            _tag[_length++] = b;
        }
    }

    public void LogServer(byte[] buffer, int offset, int count)
    {
        if (!_tagComplete) return;
        foreach (var b in buffer.AsSpan(offset, count))
        {
            if (b == '\n') { StartLine(); continue; }
            if (_possible == 0) continue;
            if (_index < _length)
            {
                if (_tag[_index++] != b) _possible = 0;
                continue;
            }
            int at = _index++ - _length;
            if (at == 0 && b == ' ') Result = Failure.Other;
            for (int i = 0; i < Codes.Length; i++)
            {
                if ((_possible & (1 << i)) == 0) continue;
                var (prefix, kind) = Codes[i];
                if (char.ToUpperInvariant((char)b) != prefix[at])
                    _possible &= ~(1 << i);
                else if (at == prefix.Length - 1)
                {
                    Result = kind;
                    _possible = 0;
                    break;
                }
            }
        }
    }

    public void LogConnect(Uri uri) { }
    public void Dispose() => End();
}
