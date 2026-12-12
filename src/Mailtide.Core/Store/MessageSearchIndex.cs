using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Mailtide.Core.Store;

internal static class MessageSearchIndex
{
    // Independently allocated integer keys remain stable when SQLite VACUUM
    // renumbers implicit rowids in Messages. Both FTS indexes share the key.
    public static SqliteCommand CreateUpsertCommand(MailtideDbContext db)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            INSERT OR IGNORE INTO MessageSearchKeys(MessageId) VALUES ($id);
            INSERT OR REPLACE INTO MessageFts(rowid, MessageId, Subject, FromAddress, BodyText, HtmlText)
            VALUES ((SELECT SearchId FROM MessageSearchKeys WHERE MessageId=$id),
                    lower($id), $subject, $from, $body, $html);
            INSERT OR REPLACE INTO MessageSubstringFts(rowid, Subject, FromAddress, BodyText)
            VALUES (last_insert_rowid(), lower($subject), lower($from),
                    lower(CASE WHEN $html='' THEN $body ELSE $body || char(10) || $html END));
            """;
        foreach (var name in new[] { "$id", "$subject", "$from", "$body", "$html" })
        {
            command.Parameters.Add(name, SqliteType.Text);
        }
        return command;
    }

    public static Task UpsertAsync(SqliteCommand command, MessageRecord message, CancellationToken cancellationToken)
    {
        command.Parameters["$id"].Value = message.Id;
        command.Parameters["$subject"].Value = message.Subject;
        command.Parameters["$from"].Value = message.FromAddress;
        command.Parameters["$body"].Value = message.BodyText;
        command.Parameters["$html"].Value = HtmlText.Strip(message.BodyHtml);
        return command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static Task UpdateEnvelopeAsync(
        MailtideDbContext db,
        Guid messageId,
        string subject,
        string fromAddress,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE MessageFts SET Subject={subject}, FromAddress={fromAddress}
            WHERE rowid=(SELECT SearchId FROM MessageSearchKeys WHERE MessageId={messageId});
            INSERT OR REPLACE INTO MessageSubstringFts(rowid, Subject, FromAddress, BodyText)
            SELECT rowid, lower(Subject), lower(FromAddress),
                   lower(CASE WHEN HtmlText='' THEN BodyText ELSE BodyText || char(10) || HtmlText END)
            FROM MessageFts WHERE rowid=(SELECT SearchId FROM MessageSearchKeys WHERE MessageId={messageId});
            """, cancellationToken);

    // V13 adds stripped HTML to the contentless trigram index without touching stable keys,
    // reparsing MIME or rewriting plain-text-only rows. Parsed search terms cannot span a newline.
    public static Task IndexHtmlSubstringsAsync(MailtideDbContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            INSERT OR REPLACE INTO MessageSubstringFts(rowid, Subject, FromAddress, BodyText)
            SELECT rowid, lower(Subject), lower(FromAddress), lower(BodyText || char(10) || HtmlText)
            FROM MessageFts WHERE HtmlText <> '';
            """, cancellationToken);

    // Called inside the V9 migration transaction. INSERT ... SELECT streams the
    // source in SQLite, passing at most one HTML body at a time to managed code.
    public static async Task RebuildAllAsync(MailtideDbContext db, CancellationToken cancellationToken)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        connection.CreateFunction<string?, string>("mailtide_strip_html", HtmlText.Strip);
        try
        {
            await db.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER IF EXISTS Messages_DeleteSearchIndex;
                DROP TABLE IF EXISTS MessageFts;
                DROP TABLE IF EXISTS MessageSubstringFts;
                DROP TABLE IF EXISTS MessageSearchKeys;
                CREATE TABLE MessageSearchKeys(SearchId INTEGER PRIMARY KEY, MessageId TEXT NOT NULL UNIQUE);
                INSERT INTO MessageSearchKeys(MessageId) SELECT Id FROM Messages;
                CREATE VIRTUAL TABLE MessageFts USING fts5(
                    MessageId UNINDEXED, Subject, FromAddress, BodyText, HtmlText, tokenize='unicode61');
                CREATE VIRTUAL TABLE MessageSubstringFts USING fts5(
                    Subject, FromAddress, BodyText, tokenize='trigram case_sensitive 1',
                    content='', contentless_delete=1);
                INSERT INTO MessageFts(rowid, MessageId, Subject, FromAddress, BodyText, HtmlText)
                SELECT k.SearchId, lower(m.Id), m.Subject, m.FromAddress, m.BodyText, mailtide_strip_html(m.BodyHtml)
                FROM Messages m JOIN MessageSearchKeys k ON k.MessageId=m.Id;
                INSERT INTO MessageSubstringFts(rowid, Subject, FromAddress, BodyText)
                SELECT rowid, lower(Subject), lower(FromAddress), lower(BodyText) FROM MessageFts;

                CREATE TRIGGER Messages_DeleteSearchIndex AFTER DELETE ON Messages BEGIN
                    DELETE FROM MessageSubstringFts WHERE rowid=(SELECT SearchId FROM MessageSearchKeys WHERE MessageId=old.Id);
                    DELETE FROM MessageFts WHERE rowid=(SELECT SearchId FROM MessageSearchKeys WHERE MessageId=old.Id);
                    DELETE FROM MessageSearchKeys WHERE MessageId=old.Id;
                END;
                """, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.CreateFunction<string?, string>("mailtide_strip_html", null);
        }
    }

    public static IQueryable<Guid> PrefixMatches(MailtideDbContext db, string text)
    {
        if (text.Contains('\0'))
        {
            // FTS5 cannot parse a NUL in a MATCH expression.
            return db.Messages.Where(m => false).Select(m => m.Id);
        }

        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var match = string.Join(" AND ", tokens.Select(token => Quote(token) + "*"));
        return db.Database.SqlQuery<Guid>(
            $"SELECT upper(MessageId) AS Value FROM MessageFts WHERE MessageFts MATCH {match}");
    }

    public static bool CanIndexSubstring(string text) =>
        !text.Contains('\0') && text.EnumerateRunes().Take(3).Count() == 3;

    public static IQueryable<Guid> SubstringMatches(MailtideDbContext db, string lowerNeedle)
    {
        if (!CanIndexSubstring(lowerNeedle))
        {
            // FTS5 trigrams need three code points. Read visible text, never HTML markup.
            return db.Database.SqlQuery<Guid>($"""
                SELECT upper(MessageId) AS Value FROM MessageFts
                WHERE instr(lower(Subject), {lowerNeedle}) OR instr(lower(FromAddress), {lowerNeedle})
                   OR instr(lower(BodyText), {lowerNeedle}) OR instr(lower(HtmlText), {lowerNeedle})
                """);
        }

        // Index precisely the same SQLite lower() values as the short-needle
        // instr fallback. MATCH is a literal contiguous trigram phrase.
        var phrase = Quote(lowerNeedle);
        return db.Database.SqlQuery<Guid>($"""
            SELECT MessageId AS Value FROM MessageSearchKeys WHERE SearchId IN
                (SELECT rowid FROM MessageSubstringFts WHERE MessageSubstringFts MATCH {phrase})
            """);
    }

    private static string Quote(string token) =>
        "\"" + token.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
