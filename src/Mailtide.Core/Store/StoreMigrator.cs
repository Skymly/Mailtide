using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Mailtide.Core.Store;

/// <summary>
/// Versioned SQLite schema. Failures propagate; missing columns are detected via
/// pragma_table_info rather than swallowed ALTER exceptions.
/// </summary>
internal static class StoreMigrator
{
    public static int CurrentVersion => Steps.Length;

    private static readonly Func<MailtideDbContext, CancellationToken, Task>[] Steps =
    [
        ApplyV1Async, ApplyV2Async, ApplyV3Async, ApplyV4Async, ApplyV5Async,
        ApplyV6Async, ApplyV7Async, ApplyV8Async, ApplyV9Async, ApplyV10Async, ApplyV11Async,
        ApplyV12Async, MessageSearchIndex.IndexHtmlSubstringsAsync,
        (db, ct) => AddColumnIfMissingAsync(db, "Mailboxes", "InitialSyncPending", "INTEGER NOT NULL DEFAULT 0", ct),
        ApplyV15Async, ApplyV16Async,
        (db, ct) => AddColumnIfMissingAsync(db, "Messages", "BodyFetched", "INTEGER NOT NULL DEFAULT 0", ct),
        MessageSearchIndex.RefreshHtmlAsync,
    ];

    public static async Task ApplyAsync(MailtideDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);

        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Even INSERT OR IGNORE can execute a future schema's BEFORE
            // triggers. Do not attempt any writes to a populated checkpoint.
            await using var inspect = db.Database.GetDbConnection().CreateCommand();
            inspect.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='SchemaVersion' COLLATE NOCASE";
            if (await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                await ExecuteAsync(
                    db,
                    """
                    CREATE TABLE IF NOT EXISTS SchemaVersion (
                        Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
                        Version INTEGER NOT NULL
                    )
                    """,
                    cancellationToken)
                    .ConfigureAwait(false);
            }
            var initial = await ReadVersionAsync(db, cancellationToken).ConfigureAwait(false);
            if (initial is null)
            {
                await ExecuteAsync(
                    db,
                    "INSERT OR IGNORE INTO SchemaVersion (Id, Version) VALUES (1, 0)",
                    cancellationToken)
                    .ConfigureAwait(false);
            }

            var version = initial ?? 0;
            while (version < CurrentVersion)
            {
                // Re-read under SQLite's writer lock. Another process may have upgraded
                // this store while we waited. DDL, backfill and checkpoint commit together.
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                version = await ReadVersionAsync(db, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The Mailtide store checkpoint is missing.");
                if (version < CurrentVersion)
                {
                    await Steps[version](db, cancellationToken).ConfigureAwait(false);
                    await SetVersionAsync(db, ++version, cancellationToken).ConfigureAwait(false);
                }
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static async Task ApplyV1Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "Mailboxes" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_Mailboxes" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Path" TEXT NOT NULL,
                    "Role" TEXT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_Mailboxes_AccountId_Path"
                ON "Mailboxes" ("AccountId", "Path")
                """,
                cancellationToken)
            .ConfigureAwait(false);

        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "Messages" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_Messages" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "MailboxId" TEXT NOT NULL,
                    "RemoteId" TEXT NOT NULL,
                    "Subject" TEXT NOT NULL,
                    "FromAddress" TEXT NOT NULL,
                    "ReceivedAt" TEXT NOT NULL,
                    "IsRead" INTEGER NOT NULL,
                    "BodyText" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_Messages_AccountId_MailboxId_RemoteId"
                ON "Messages" ("AccountId", "MailboxId", "RemoteId")
                """,
                cancellationToken)
            .ConfigureAwait(false);

        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "Attachments" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_Attachments" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "MessageId" TEXT NOT NULL,
                    "FileName" TEXT NOT NULL,
                    "ContentType" TEXT NOT NULL,
                    "BlobRelativePath" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE INDEX IF NOT EXISTS "IX_Attachments_AccountId_MessageId"
                ON "Attachments" ("AccountId", "MessageId")
                """,
                cancellationToken)
            .ConfigureAwait(false);

        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "Drafts" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_Drafts" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "ToAddresses" TEXT NOT NULL,
                    "Subject" TEXT NOT NULL,
                    "BodyText" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE INDEX IF NOT EXISTS "IX_Drafts_AccountId"
                ON "Drafts" ("AccountId")
                """,
                cancellationToken)
            .ConfigureAwait(false);

        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "DraftAttachments" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_DraftAttachments" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "DraftId" TEXT NOT NULL,
                    "FileName" TEXT NOT NULL,
                    "ContentType" TEXT NOT NULL,
                    "BlobRelativePath" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE INDEX IF NOT EXISTS "IX_DraftAttachments_AccountId_DraftId"
                ON "DraftAttachments" ("AccountId", "DraftId")
                """,
                cancellationToken)
            .ConfigureAwait(false);

        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "OutboxItems" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxItems" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "ToAddresses" TEXT NOT NULL,
                    "Subject" TEXT NOT NULL,
                    "BodyText" TEXT NOT NULL,
                    "State" TEXT NOT NULL,
                    "ErrorMessage" TEXT NULL,
                    "UpdatedAt" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE INDEX IF NOT EXISTS "IX_OutboxItems_AccountId"
                ON "OutboxItems" ("AccountId")
                """,
                cancellationToken)
            .ConfigureAwait(false);

        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "OutboxAttachments" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxAttachments" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "OutboxItemId" TEXT NOT NULL,
                    "FileName" TEXT NOT NULL,
                    "ContentType" TEXT NOT NULL,
                    "BlobRelativePath" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE INDEX IF NOT EXISTS "IX_OutboxAttachments_AccountId_OutboxItemId"
                ON "OutboxAttachments" ("AccountId", "OutboxItemId")
                """,
                cancellationToken)
            .ConfigureAwait(false);

        await AddColumnIfMissingAsync(db, "Accounts", "OAuthProvider", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Accounts", "OAuthAuthority", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Accounts", "OAuthClientId", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Accounts", "Signature", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Messages", "ToAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Messages", "CcAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Messages", "BodyHtml", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Messages", "InternetMessageId", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Messages", "ReferencesJson", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Messages", "IsFlagged", "INTEGER NOT NULL DEFAULT 0", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Attachments", "ContentId", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Drafts", "CcAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Drafts", "BccAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Drafts", "BodyHtml", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Drafts", "InReplyTo", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "Drafts", "ReferencesJson", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxItems", "CcAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxItems", "BccAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxItems", "BodyHtml", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxItems", "InReplyTo", "TEXT", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxItems", "ReferencesJson", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ApplyV2Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(db, "Mailboxes", "UidValidity", "INTEGER NOT NULL DEFAULT 0", cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE VIRTUAL TABLE IF NOT EXISTS MessageFts USING fts5(
                    MessageId UNINDEXED,
                    Subject,
                    FromAddress,
                    BodyText,
                    HtmlText,
                    tokenize = 'unicode61'
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        // V9 builds the current search indexes after all legacy columns exist.
    }

    private static async Task ApplyV3Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "Preferences" (
                    "Key" TEXT NOT NULL CONSTRAINT "PK_Preferences" PRIMARY KEY,
                    "Value" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ApplyV4Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(db, "Messages", "BccAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ApplyV5Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(db, "Messages", "ReplyToAddresses", "TEXT NOT NULL DEFAULT '[]'", cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ApplyV6Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(db, "Messages", "SizeBytes", "INTEGER NOT NULL DEFAULT 0", cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ApplyV7Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(
                db,
                "Attachments",
                "ContentOmitted",
                "INTEGER NOT NULL DEFAULT 0",
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ApplyV8Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await ExecuteAsync(
                db,
                """
                CREATE TABLE IF NOT EXISTS "OutboxItems" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxItems" PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "ToAddresses" TEXT NOT NULL,
                    "CcAddresses" TEXT NOT NULL DEFAULT '[]',
                    "BccAddresses" TEXT NOT NULL DEFAULT '[]',
                    "Subject" TEXT NOT NULL,
                    "BodyText" TEXT NOT NULL,
                    "BodyHtml" TEXT NULL,
                    "InReplyTo" TEXT NULL,
                    "ReferencesJson" TEXT NOT NULL DEFAULT '[]',
                    "State" TEXT NOT NULL,
                    "ErrorMessage" TEXT NULL,
                    "AttemptsJson" TEXT NOT NULL DEFAULT '[]',
                    "UpdatedAt" TEXT NOT NULL
                )
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(
                db,
                """
                CREATE INDEX IF NOT EXISTS "IX_OutboxItems_AccountId"
                ON "OutboxItems" ("AccountId")
                """,
                cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(
                db,
                "OutboxItems",
                "AttemptsJson",
                "TEXT NOT NULL DEFAULT '[]'",
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ApplyV9Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(db, "Messages", "PreviewText", "TEXT NOT NULL DEFAULT ''", cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(db, """
            CREATE INDEX IF NOT EXISTS IX_Messages_AccountId_MailboxId_IsRead ON Messages(AccountId, MailboxId, IsRead);
            CREATE INDEX IF NOT EXISTS IX_Messages_MailboxId ON Messages(MailboxId);
            CREATE INDEX IF NOT EXISTS IX_Attachments_MessageId ON Attachments(MessageId);
            CREATE INDEX IF NOT EXISTS IX_Mailboxes_Role ON Mailboxes(Role);
            """, cancellationToken).ConfigureAwait(false);
        await MessageSearchIndex.RebuildAllAsync(db, cancellationToken).ConfigureAwait(false);

        // Reuse the HTML stripped during the rebuild. SQLite invokes the preview
        // function once per row, without accumulating Message bodies in managed memory.
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        connection.CreateFunction<string?, string?, string>("mailtide_preview",
            (plain, htmlText) => MessagePreview.FromBodyText(string.IsNullOrWhiteSpace(plain) ? htmlText : plain));
        try
        {
            await ExecuteAsync(db, """
                UPDATE Messages SET PreviewText = (
                    SELECT mailtide_preview(f.BodyText, f.HtmlText)
                    FROM MessageSearchKeys k JOIN MessageFts f ON f.rowid=k.SearchId
                    WHERE k.MessageId=Messages.Id)
                """, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.CreateFunction<string?, string?, string>("mailtide_preview", null);
        }
    }

    // v0.2.0 shipped V2 before Signature was added to V1. A V9 checkpoint
    // therefore does not prove the column exists. Leave existing values alone.
    private static Task ApplyV10Async(MailtideDbContext db, CancellationToken cancellationToken) =>
        AddColumnIfMissingAsync(db, "Accounts", "Signature", "TEXT NULL", cancellationToken);

    private static async Task ApplyV11Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(db, "DraftAttachments", "ContentSha256", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxAttachments", "ContentSha256", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxItems", "AttachmentCount", "INTEGER NULL", cancellationToken)
            .ConfigureAwait(false);
        await ExecuteAsync(db, """
            UPDATE OutboxItems SET AttachmentCount = (
                SELECT count(*) FROM OutboxAttachments a
                WHERE a.AccountId=OutboxItems.AccountId AND a.OutboxItemId=OutboxItems.Id)
            WHERE AttachmentCount IS NULL
            """, cancellationToken).ConfigureAwait(false);
    }

    private static Task ApplyV12Async(MailtideDbContext db, CancellationToken cancellationToken) =>
        ExecuteAsync(db, """
            CREATE TABLE IF NOT EXISTS PendingFlags (
                Id TEXT NOT NULL PRIMARY KEY, MessageId TEXT NOT NULL, AccountId TEXT NOT NULL,
                MailboxId TEXT NOT NULL, UidValidity INTEGER NOT NULL, RemoteId TEXT NOT NULL,
                Star INTEGER NOT NULL, Value INTEGER NOT NULL, Rejected INTEGER NOT NULL, RetryAfter INTEGER NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS IX_PendingFlags_MessageId_Star ON PendingFlags(MessageId, Star);
            CREATE INDEX IF NOT EXISTS IX_PendingFlags_AccountId_MailboxId ON PendingFlags(AccountId, MailboxId);
            CREATE TRIGGER IF NOT EXISTS Messages_RemoveFlags AFTER DELETE ON Messages
            BEGIN DELETE FROM PendingFlags WHERE MessageId=old.Id; END;
            CREATE TRIGGER IF NOT EXISTS Messages_InvalidateFlags AFTER UPDATE OF MailboxId,RemoteId ON Messages
            WHEN old.MailboxId<>new.MailboxId OR old.RemoteId<>new.RemoteId
            BEGIN DELETE FROM PendingFlags WHERE MessageId=old.Id; END;
            """, cancellationToken);

    private static Task ApplyV16Async(MailtideDbContext db, CancellationToken cancellationToken) =>
        ExecuteAsync(db, """
            CREATE TABLE IF NOT EXISTS TransferReviews (
                MessageId TEXT NOT NULL PRIMARY KEY, AccountId TEXT NOT NULL,
                SourceMailboxId TEXT NOT NULL, DestinationMailboxId TEXT NOT NULL, IsCopy INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_TransferReviews_AccountId ON TransferReviews(AccountId);
            CREATE TRIGGER IF NOT EXISTS Accounts_RemoveTransferReviews AFTER DELETE ON Accounts
            BEGIN DELETE FROM TransferReviews WHERE AccountId=old.Id; END;
            """, cancellationToken);

    private static async Task ApplyV15Async(MailtideDbContext db, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(db, "DraftAttachments", "ContentId", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);
        await AddColumnIfMissingAsync(db, "OutboxAttachments", "ContentId", "TEXT NULL", cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task AddColumnIfMissingAsync(
        MailtideDbContext db,
        string table,
        string column,
        string sqlType,
        CancellationToken cancellationToken)
    {
        if (await ColumnExistsAsync(db, table, column, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await ExecuteAsync(
                db,
                $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {sqlType}",
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<int?> ReadVersionAsync(MailtideDbContext db, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT Id, Version FROM SchemaVersion LIMIT 2";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        if (reader.GetValue(0) is not 1L || reader.GetValue(1) is not long version
            || version < 0 || version > CurrentVersion || await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Unsupported Mailtide store version. Check the installed application version.");
        return (int)version;
    }

    private static async Task SetVersionAsync(MailtideDbContext db, int version, CancellationToken cancellationToken)
    {
        var updated = await ExecuteAsync(
                db,
                $"UPDATE SchemaVersion SET Version = {version} WHERE Id = 1",
                cancellationToken)
            .ConfigureAwait(false);
        // A trigger can ignore the update or change its value again. Validate
        // progress inside the migration transaction, before committing the DDL.
        if (updated != 1 || await ReadVersionAsync(db, cancellationToken).ConfigureAwait(false) != version)
            throw new InvalidDataException($"The Mailtide store checkpoint did not advance to {version}.");
    }

    private static async Task<bool> ColumnExistsAsync(
        MailtideDbContext db,
        string table,
        string column,
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = @name LIMIT 1";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@name";
        parameter.Value = column;
        command.Parameters.Add(parameter);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is not null and not DBNull;
    }

    private static Task<int> ExecuteAsync(MailtideDbContext db, string sql, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
}
