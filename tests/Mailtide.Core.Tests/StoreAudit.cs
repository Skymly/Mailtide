using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

// Independent, read-only oracle for quiescent synthetic stores. This must not
// call MailtideApp.OpenAsync, the product path resolver or journal recovery.
internal sealed class StoreAudit
{
    internal sealed record Reference(string Owner, Guid Id, Guid Account, Guid Parent, string Path,
        bool Omitted, string? Digest);
    internal sealed record Issue(string Kind, string Evidence);
    public List<Reference> References { get; } = [];
    public Dictionary<string, string?> Files { get; } = new(StringComparer.Ordinal);
    public List<Issue> Issues { get; } = [];

    public static StoreAudit Read(string root)
    {
        var report = new StoreAudit();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "mailtide.db"), Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private, Pooling = false,
        }.ToString());
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        report.CheckRows(cmd);
        report.ReadReferences(cmd);
        report.ReadFiles(root);
        report.Compare();
        return report;
    }

    public void RequireClean()
    {
        if (Issues.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, Issues.Take(10)));
    }

    private void CheckRows(SqliteCommand cmd)
    {
        cmd.CommandText = "PRAGMA integrity_check";
        if (cmd.ExecuteScalar() as string != "ok") Issues.Add(new("integrity", "integrity_check"));
        cmd.CommandText = "PRAGMA foreign_key_check";
        if (cmd.ExecuteScalar() is not null) Issues.Add(new("integrity", "foreign_key_check"));

        cmd.CommandText = """
            SELECT 'detached', m.Id FROM Messages m LEFT JOIN Mailboxes b
                ON m.MailboxId=b.Id AND m.AccountId=b.AccountId WHERE b.Id IS NULL
            UNION ALL SELECT 'detached', Id FROM Mailboxes WHERE AccountId NOT IN (SELECT Id FROM Accounts)
            UNION ALL SELECT 'detached', Id FROM Drafts WHERE AccountId NOT IN (SELECT Id FROM Accounts)
            UNION ALL SELECT 'detached', Id FROM OutboxItems WHERE AccountId NOT IN (SELECT Id FROM Accounts)
            UNION ALL SELECT 'detached', p.Id FROM PendingFlags p LEFT JOIN Messages m ON m.Id=p.MessageId
                AND m.AccountId=p.AccountId AND m.MailboxId=p.MailboxId AND m.RemoteId=p.RemoteId
                LEFT JOIN Mailboxes b ON b.Id=p.MailboxId AND b.UidValidity=p.UidValidity WHERE m.Id IS NULL OR b.Id IS NULL
            UNION ALL SELECT 'attachment-count', o.Id FROM OutboxItems o WHERE o.AttachmentCount IS NOT NULL AND
                o.AttachmentCount<>(SELECT COUNT(*) FROM OutboxAttachments a WHERE a.OutboxItemId=o.Id AND a.AccountId=o.AccountId)
            UNION ALL SELECT 'index', m.Id FROM Messages m LEFT JOIN MessageSearchKeys k ON k.MessageId=m.Id
                LEFT JOIN MessageFts f ON f.rowid=k.SearchId LEFT JOIN MessageSubstringFts s ON s.rowid=k.SearchId
                WHERE f.rowid IS NULL OR s.rowid IS NULL OR lower(m.Id)<>f.MessageId OR m.BodyText<>f.BodyText
                    OR m.Subject<>f.Subject OR m.FromAddress<>f.FromAddress
            UNION ALL SELECT 'index', MessageId FROM MessageSearchKeys WHERE MessageId NOT IN (SELECT Id FROM Messages)
            UNION ALL SELECT 'index', MessageId FROM MessageFts WHERE rowid NOT IN (SELECT SearchId FROM MessageSearchKeys)
            UNION ALL SELECT 'index', CAST(rowid AS TEXT) FROM MessageSubstringFts
                WHERE rowid NOT IN (SELECT SearchId FROM MessageSearchKeys)
            """;
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) Issues.Add(new(rows.GetString(0), rows.GetString(1)));
    }

    private void ReadReferences(SqliteCommand cmd)
    {
        cmd.CommandText = """
            SELECT 'message',a.Id,a.AccountId,a.MessageId,a.BlobRelativePath,a.ContentOmitted,NULL,m.Id
                FROM Attachments a LEFT JOIN Messages m ON m.Id=a.MessageId AND m.AccountId=a.AccountId
            UNION ALL SELECT 'draft',a.Id,a.AccountId,a.DraftId,a.BlobRelativePath,0,a.ContentSha256,d.Id
                FROM DraftAttachments a LEFT JOIN Drafts d ON d.Id=a.DraftId AND d.AccountId=a.AccountId
            UNION ALL SELECT 'outbox',a.Id,a.AccountId,a.OutboxItemId,a.BlobRelativePath,0,a.ContentSha256,o.Id
                FROM OutboxAttachments a LEFT JOIN OutboxItems o ON o.Id=a.OutboxItemId AND o.AccountId=a.AccountId
            """;
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var path = rows.GetString(4);
            var item = new Reference(rows.GetString(0), rows.GetGuid(1), rows.GetGuid(2), rows.GetGuid(3),
                path.Replace('\\', '/'), rows.GetBoolean(5), rows.IsDBNull(6) ? null : rows.GetString(6));
            References.Add(item);
            if (rows.IsDBNull(7)) Issues.Add(new("detached", item.Id.ToString()));
            var parts = item.Path.Split('/');
            if (parts.Length != 4 || parts[0] != "accounts" || parts[2] != "blobs"
                || !Guid.TryParseExact(parts[3], "D", out var id) || parts[3] != id.ToString()
                || (path.Contains('/') && path.Contains('\\')))
                Issues.Add(new("invalid-path", item.Id.ToString()));
            else if (parts[1] != item.Account.ToString()) Issues.Add(new("wrong-account", item.Id.ToString()));
        }
    }

    private void ReadFiles(string root)
    {
        var system = new DirectoryInfo(root);
        foreach (var file in system.EnumerateFiles())
            if ((file.Name.StartsWith(".sync-", StringComparison.Ordinal) && file.Extension == ".journal")
                || (file.Name.StartsWith(".partition-", StringComparison.Ordinal) && file.Extension == ".lock" && file.Length != 0))
                Issues.Add(new("journal", file.Name));

        var accounts = new DirectoryInfo(Path.Combine(root, "accounts"));
        if (!accounts.Exists || !Regular(accounts)) return;
        foreach (var partition in accounts.EnumerateDirectories())
        {
            if (!Regular(partition)) continue;
            var blobs = new DirectoryInfo(Path.Combine(partition.FullName, "blobs"));
            if (!blobs.Exists || !Regular(blobs)) continue;
            foreach (var file in blobs.EnumerateFileSystemInfos())
            {
                if (!Regular(file)) continue;
                var key = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                if (file is not FileInfo blob)
                {
                    Issues.Add(new("unexpected-directory", key));
                    continue;
                }
                try
                {
                    using var stream = blob.OpenRead();
                    Files.Add(key, Convert.ToHexString(SHA256.HashData(stream)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Files.Add(key, null);
                    Issues.Add(new("unreadable", key));
                }
            }
        }
        bool Regular(FileSystemInfo item)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) == 0) return true;
            Issues.Add(new("link", Path.GetRelativePath(root, item.FullName)));
            return false;
        }
    }

    private void Compare()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in References)
        {
            if (!seen.Add(item.Path)) Issues.Add(new("duplicate", item.Path));
            var present = Files.TryGetValue(item.Path, out var digest);
            if (item.Omitted && present) Issues.Add(new("omitted-file", item.Path));
            if (!item.Omitted && !present) Issues.Add(new("missing", item.Path));
            if (digest is not null && item.Digest is not null && digest != item.Digest) Issues.Add(new("tampered", item.Path));
        }
        foreach (var key in Files.Keys)
            if (!seen.Contains(key)) Issues.Add(new("unreferenced", key));
    }
}
