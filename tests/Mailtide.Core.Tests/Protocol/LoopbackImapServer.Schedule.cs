namespace Mailtide.Core.Tests.Protocol;

// Record types and ordinals only. Credentials, mailbox names and MIME never enter the trace.
internal enum ImapOperation
{
    Other, Authenticate, List, Status, Select, Search, Summary, Body, Store, Move, Copy, Expunge, Idle, Done, Logout, Create, Rename, Delete,
}

internal enum ImapReply { Normal, Disconnect, LoseReply, EndIdle, Refuse, Unavailable, LoginExpired, Duplicate, Extra, OmitSize, OmitLast, ReplayPage, Reverse, ReportEpoch, NoEffect }

internal sealed record ImapHop(int Session, ImapOperation Operation, int Number, ImapReply Reply);

internal sealed class ImapStop(ImapReply reply, bool hold)
{
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ImapReply Reply => reply;
    public Task Arrived => _arrived.Task;
    public void Release() => _release.TrySetResult();

    internal Task ReachAsync(CancellationToken ct)
    {
        _arrived.TrySetResult();
        return hold ? _release.Task.WaitAsync(ct) : Task.CompletedTask;
    }
}

internal sealed class ImapSchedule
{
    private readonly Dictionary<(ImapOperation, int), ImapStop> _stops = [];
    private readonly List<ImapHop> _trace = [];
    private readonly Dictionary<ImapOperation, int> _counts = [];
    public ImapHop[] Trace { get { lock (_trace) return _trace.ToArray(); } }

    internal static ImapOperation Classify(string command, bool body)
    {
        var verb = command.StartsWith("UID ", StringComparison.Ordinal) ? command.AsSpan(4) : command.AsSpan();
        int end = verb.IndexOf(' ');
        if (end >= 0) verb = verb[..end];
        return verb switch
        {
            "AUTHENTICATE" or "LOGIN" => ImapOperation.Authenticate,
            "LIST" => ImapOperation.List,
            "STATUS" => ImapOperation.Status,
            "SELECT" or "EXAMINE" => ImapOperation.Select,
            "SEARCH" => ImapOperation.Search,
            "FETCH" => body ? ImapOperation.Body : ImapOperation.Summary,
            "STORE" => ImapOperation.Store,
            "CREATE" => ImapOperation.Create,
            "RENAME" => ImapOperation.Rename,
            "DELETE" => ImapOperation.Delete,
            "MOVE" => ImapOperation.Move,
            "COPY" => ImapOperation.Copy,
            "EXPUNGE" => ImapOperation.Expunge,
            "IDLE" => ImapOperation.Idle,
            "LOGOUT" => ImapOperation.Logout,
            _ => ImapOperation.Other,
        };
    }

    public ImapStop At(ImapOperation operation, int number, ImapReply reply = ImapReply.Normal, bool hold = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        lock (_trace)
        {
            if (number <= _counts.GetValueOrDefault(operation))
                throw new ArgumentOutOfRangeException(nameof(number), "Command already arrived.");
            var stop = new ImapStop(reply, hold);
            _stops.Add((operation, number), stop);
            return stop;
        }
    }

    internal async ValueTask<ImapReply> ReachAsync(int session, ImapOperation operation, CancellationToken ct)
    {
        ImapStop? stop;
        lock (_trace)
        {
            int number = _counts[operation] = _counts.GetValueOrDefault(operation) + 1;
            _stops.TryGetValue((operation, number), out stop);
            _trace.Add(new(session, operation, number, stop?.Reply ?? ImapReply.Normal));
        }
        if (stop is null) return ImapReply.Normal;
        await stop.ReachAsync(ct).ConfigureAwait(false);
        return stop.Reply;
    }
}
