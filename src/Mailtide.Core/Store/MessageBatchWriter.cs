using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Mailtide.Core.Store;

/// <summary>
/// Append-only sync hot path. Prepared commands share EF's connection and
/// transaction. Bind CLR types through Microsoft.Data.Sqlite just as EF does.
/// </summary>
internal static class MessageBatchWriter
{
    internal static async Task InsertAsync(MailtideDbContext db, IReadOnlyList<MessageRecord> rows, CancellationToken ct)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = """
            INSERT INTO Messages (Id,AccountId,MailboxId,RemoteId,Subject,FromAddress,ReceivedAt,
                IsRead,IsFlagged,BodyText,BodyHtml,PreviewText,InternetMessageId,ReferencesJson,
                ToAddresses,CcAddresses,BccAddresses,ReplyToAddresses,SizeBytes,BodyFetched)
            VALUES ($id,$account,$box,$uid,$subject,$from,$date,$read,$star,$plain,$html,$preview,
                $mid,$refs,$to,$cc,$bcc,$reply,$size,$fetched)
            """;
        SqliteParameter Text(string name) => command.Parameters.Add(name, SqliteType.Text);
        SqliteParameter Number(string name) => command.Parameters.Add(name, SqliteType.Integer);
        var id = Text("$id");
        var account = Text("$account");
        var box = Text("$box");
        var uid = Text("$uid");
        var subject = Text("$subject");
        var from = Text("$from");
        var date = Text("$date");
        var read = Number("$read");
        var star = Number("$star");
        var plain = Text("$plain");
        var html = Text("$html");
        var preview = Text("$preview");
        var mid = Text("$mid");
        var refs = Text("$refs");
        var to = Text("$to");
        var cc = Text("$cc");
        var bcc = Text("$bcc");
        var reply = Text("$reply");
        var size = Number("$size");
        var fetched = Number("$fetched");
        using var index = MessageSearchIndex.CreateUpsertCommand(db);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            id.Value = row.Id;
            account.Value = row.AccountId;
            box.Value = row.MailboxId;
            uid.Value = row.RemoteId;
            subject.Value = row.Subject;
            from.Value = row.FromAddress;
            date.Value = row.ReceivedAt;
            read.Value = row.IsRead;
            star.Value = row.IsFlagged;
            plain.Value = row.BodyText;
            html.Value = (object?)row.BodyHtml ?? DBNull.Value;
            preview.Value = row.PreviewText;
            mid.Value = (object?)row.InternetMessageId ?? DBNull.Value;
            refs.Value = row.ReferencesJson;
            to.Value = row.ToAddresses;
            cc.Value = row.CcAddresses;
            bcc.Value = row.BccAddresses;
            reply.Value = row.ReplyToAddresses;
            size.Value = row.SizeBytes;
            fetched.Value = row.BodyFetched;
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidDataException("Message insert was not applied.");
            await MessageSearchIndex.UpsertAsync(index, row, ct).ConfigureAwait(false);
        }
    }
}
