namespace Mailtide.Core;

public enum MailboxRole
{
    Inbox = 0,
    Sent = 1,
    Drafts = 2,
    Trash = 3,
    Junk = 4,
    Archive = 5,
}

public sealed record MailboxInfo(
    Guid Id,
    Guid AccountId,
    string Name,
    string Path,
    MailboxRole? Role)
{
    internal MailboxInfo(Guid id, Guid accountId, string name, string path, MailboxRole? role,
        uint uidValidity, int unreadCount) : this(id, accountId, name, path, role)
    {
        UidValidity = uidValidity;
        UnreadCount = unreadCount;
    }

    public uint UidValidity { get; init; }

    public int UnreadCount { get; init; }

    public bool HasUnread => UnreadCount > 0;
}
