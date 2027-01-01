namespace Mailtide.Core;

public sealed record FilteredThreads(IReadOnlyList<MessageInfo> Matches,
    IReadOnlyList<MessageThreadInfo> Threads, MessageThreadInfo? Reading);
