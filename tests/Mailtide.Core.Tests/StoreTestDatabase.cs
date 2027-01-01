using Microsoft.Data.Sqlite;

namespace Mailtide.Core.Tests;

internal static class StoreTestDatabase
{
    internal static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    internal static void RestoreV8Schema(SqliteCommand command)
    {
        command.CommandText = "SELECT count(*) FROM pragma_table_info('Messages') WHERE name='PreviewText'";
        if ((long)command.ExecuteScalar()! != 0)
        {
            command.CommandText = """
                DROP TRIGGER IF EXISTS Messages_DeleteSearchIndex;
                DROP TABLE IF EXISTS MessageSubstringFts;
                DROP TABLE IF EXISTS MessageSearchKeys;
                DROP TABLE MessageFts;
                CREATE VIRTUAL TABLE MessageFts USING fts5(
                    MessageId UNINDEXED, Subject, FromAddress, BodyText, HtmlText, tokenize='unicode61');
                DROP INDEX IX_Messages_AccountId_MailboxId_IsRead;
                DROP INDEX IX_Messages_MailboxId;
                DROP INDEX IX_Mailboxes_Role;
                DROP INDEX IX_Attachments_MessageId;
                ALTER TABLE Messages DROP COLUMN PreviewText;
                UPDATE SchemaVersion SET Version=8;
                """;
            command.ExecuteNonQuery();
        }
    }
}
