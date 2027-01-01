using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Microsoft.Data.Sqlite;
using static Mailtide.Core.Tests.ImapScheduleTests;
using static Mailtide.Core.Tests.UpgradeMatrixTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class TransferRecoveryTests
{
    private static SeededMailbox Box(string path, uint epoch) => Seed(1, epoch, path: path) with { Attributes = [path] };
    private static LoopbackImapServer Host() => Start(Box("INBOX", 51), Box("Archive", 62), Box("Trash", 73));
    private sealed record Selection(Guid Account, MessageInfo Source, MailboxInfo Target, Guid Neighbor, string Path);

    private static async Task<Selection> SetupAsync(MailtideApp app, int port, string action)
    {
        var a = (await app.AddManualAccountAsync(A.Login with { ImapPort = port })).Id;
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(a).State);
        var boxes = await app.ListMailboxesAsync(a);
        var source = boxes.Single(b => b.Path == (action == "restore" ? "Trash" : "INBOX"));
        var target = boxes.Single(b => b.Path == (action == "restore" ? "INBOX" : "Archive"));
        var m = (await app.ListMessagesAsync(a, source.Id)).Single();
        var before = (await app.ListMessagesAsync(a, target.Id)).Single();
        Assert.AreEqual("1", m.RemoteId);
        Assert.AreEqual(m.RemoteId, before.RemoteId);
        Assert.AreNotEqual(m.Id, before.Id);
        return new(a, m, target, before.Id, source.Path);
    }

    private static Task ExecuteAsync(MailtideApp app, Selection row, string action, CancellationToken ct = default) =>
        action switch
        {
            "copy" => app.CopyMessageAsync(row.Account, row.Source.Id, row.Target.Id, ct),
            "move" => app.MoveMessageAsync(row.Account, row.Source.Id, row.Target.Id, ct),
            "archive" => app.MoveToArchiveAsync(row.Account, row.Source.Id, ct),
            "batch" => app.ArchiveMessageFromMailboxAsync(row.Account, row.Source.MailboxId, row.Source.Id,
                row.Target.Id, ct),
            "restore" => app.RestoreFromTrashAsync(row.Account, row.Source.Id, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

    private static async Task<Exception?> FailureAsync(Func<Task> command)
    {
        try { await command(); return null; }
        catch (Exception ex) { return ex; }
    }

    private static void CheckHint(Exception? error)
    {
        Assert.IsNotNull(error);
        StringAssert.Contains(error.Message, "Sync");
        StringAssert.Contains(error.Message, "both Mailboxes");
    }

    private static async Task VerifyAsync(MailtideApp app, Selection row, bool copy)
    {
        var a = row.Account;
        var left = await app.ListMessagesAsync(a, row.Source.MailboxId);
        if (copy) Assert.AreEqual(row.Source.Id, left.Single().Id);
        else Assert.IsEmpty(left);
        var right = await app.ListMessagesAsync(a, row.Target.Id);
        Assert.HasCount(2, right);
        Assert.AreEqual(row.Neighbor, right.Single(m => m.RemoteId == "1").Id);
        var fresh = right.Single(m => m.RemoteId == "2");
        Assert.AreEqual(row.Source.Subject, fresh.Subject);
        if (copy) Assert.AreNotEqual(row.Source.Id, fresh.Id);
        var attachment = (await app.ListAttachmentsAsync(a, fresh.Id)).Single();
        var bytes = await app.OpenAttachmentAsync(a, attachment.Id);
        Assert.IsNotNull(bytes);
        CollectionAssert.AreEqual(A.Payload(row.Path == "INBOX" ? 52 : 74), bytes.Content);
        Assert.AreEqual(copy ? 4 : 3, (await app.ListMailboxesAsync(a)).Sum(b => b.UnreadCount));
    }

    [TestMethod]
    [DataRow("move")]
    [DataRow("archive")]
    [DataRow("restore")]
    [DataRow("batch")]
    [DataRow("copy")]
    public async Task Lost_acknowledgement_requires_both_mailboxes_before_repeating(string action)
    {
        using var f = new CoreAppFixture();
        await using var server = Host();
        bool copy = action == "copy";
        var op = copy ? Op.Copy : Op.Move;
        server.Schedule.At(op, 1, Reply.LoseReply);
        Selection row;
        int Attempts() => server.Schedule.Trace.Count(x => x.Operation == op);
        await using (var app = await OpenAsync(f))
        {
            row = await SetupAsync(app, server.Port, action);
            var first = await FailureAsync(() => ExecuteAsync(app, row, action));
            Assert.IsNotNull(first);
            Assert.HasCount(2, server.Snapshot(row.Target.Path).Messages);
            await using var peer = await OpenAsync(f);
            var second = await FailureAsync(() => ExecuteAsync(peer, row, action));
            Assert.AreEqual(1, Attempts(), "Never submit a second command after an unknown result.");
            Assert.HasCount(2, server.Snapshot(row.Target.Path).Messages);
            CheckHint(first);
            CheckHint(second);
        }
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        await using var reopened = await OpenAsync(f);
        CheckHint(await FailureAsync(() => ExecuteAsync(reopened, row, action)));
        Assert.AreEqual(1, Attempts());
        server.IncompleteSearchPath = "INBOX";
        if (!copy && action != "restore") server.IncompleteSearchPath = "Archive";
        await reopened.SyncNowAsync(row.Account);
        Assert.AreEqual(AccountSyncState.Error, reopened.GetAccountStatus(row.Account).State);
        if (copy) CheckHint(await FailureAsync(() => ExecuteAsync(reopened, row, action)));
        Assert.AreEqual(1, Attempts());
        server.IncompleteSearchPath = null;
        await reopened.SyncNowAsync(row.Account);
        await reopened.SyncNowAsync(row.Account);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(row.Account).State);
        await VerifyAsync(reopened, row, copy);
        Assert.AreEqual(1, Attempts());
        Assert.AreEqual(copy ? 1 : 0, server.Copies);
        Assert.AreEqual(copy ? 0 : 1, server.Moves);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("lost-transfer", new { action, server.Copies, server.Moves, attempts = Attempts(),
            source = server.Snapshot(row.Path).Messages.Count, destination = server.Snapshot(row.Target.Path).Messages.Count });
    }

    [TestMethod]
    [DataRow("move")]
    [DataRow("copy")]
    public async Task A_definite_refusal_and_a_cancelled_preflight_allow_retry(string action)
    {
        using var f = new CoreAppFixture();
        await using var server = Host();
        var op = action == "copy" ? Op.Copy : Op.Move;
        server.Schedule.At(op, 1, Reply.Refuse);
        await using var app = await OpenAsync(f);
        var row = await SetupAsync(app, server.Port, action);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => ExecuteAsync(app, row, action, cancelled.Token));
        await Assert.ThrowsAsync<ImapProtocolException>(() => ExecuteAsync(app, row, action));
        Assert.AreEqual(0, server.Moves + server.Copies);
        await ExecuteAsync(app, row, action);
        Assert.AreEqual(2, server.Schedule.Trace.Count(x => x.Operation == op));
        await VerifyAsync(app, row, action == "copy");
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("move", "epoch")]
    [DataRow("copy", "epoch")]
    [DataRow("archive", "epoch")]
    [DataRow("restore", "epoch")]
    [DataRow("batch", "epoch")]
    [DataRow("move", "gone")]
    [DataRow("copy", "gone")]
    [DataRow("move", "no-guard")]
    [DataRow("copy", "no-guard")]
    [DataRow("move", "write")]
    [DataRow("copy", "write")]
    public async Task Transfer_checks_cannot_be_bypassed(string action, string fault)
    {
        using var f = new CoreAppFixture();
        await using var server = Host();
        _ = server.Schedule;
        await using var app = await OpenAsync(f);
        var row = await SetupAsync(app, server.Port, action);
        using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
        using var sql = db.CreateCommand();
        switch (fault)
        {
            case "epoch": server.Replace(Box(row.Target.Path, 173)); break;
            case "gone": server.Replace(Seed(0)); break;
            default:
                string point = fault == "no-guard" ? "INSERT ON TransferReviews"
                    : action == "move" ? "UPDATE OF MailboxId ON Messages" : "INSERT ON MessageSearchKeys";
                string mode = fault == "no-guard" ? "IGNORE" : "ABORT, 'interrupted'";
                sql.CommandText = $"CREATE TRIGGER fail_transfer BEFORE {point} BEGIN SELECT RAISE({mode}); END";
                sql.ExecuteNonQuery();
                break;
        }
        var error = await FailureAsync(() => ExecuteAsync(app, row, action));
        Assert.IsNotNull(error);
        int attempts = server.Schedule.Trace.Count(x => x.Operation is Op.Copy or Op.Move);
        bool sent = fault == "write";
        Assert.AreEqual(sent ? 1 : 0, attempts, fault);
        Assert.AreEqual(sent, await app.RequiresTransferReviewAsync(row.Account, [row.Source.Id]));
        if (sent)
        {
            sql.CommandText = "DROP TRIGGER fail_transfer";
            sql.ExecuteNonQuery();
            CheckHint(await FailureAsync(() => ExecuteAsync(app, row, action)));
            Assert.AreEqual(1, server.Moves + server.Copies);
            await app.SyncNowAsync(row.Account);
            await VerifyAsync(app, row, action == "copy");
            Assert.IsFalse(await app.RequiresTransferReviewAsync(row.Account, [row.Source.Id]));
        }
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("unknown")]
    [DataRow("sentinel")]
    public async Task A_move_cannot_fabricate_a_destination_for_an_unverified_UID(string mode)
    {
        using var f = new CoreAppFixture();
        var archive = new RemoteMailbox("Archive", "Archive", MailboxRole.Archive)
            { UidValidity = mode == "unknown" ? 0u : 63u };
        f.Imap.SeedMailboxes(A.Mailbox, archive);
        f.Imap.SeedMessages("INBOX", A.Messages(1));
        f.Imap.OmitMoveCopyUid = mode == "sentinel";
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        await app.SyncNowAsync(a);
        var m = (await app.ListUnifiedInboxAsync()).Single();
        var destination = (await app.ListMailboxesAsync(a)).Single(b => b.Role == MailboxRole.Archive);
        if (mode == "unknown")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.MoveMessageAsync(a, m.Id, destination.Id));
            Assert.IsNull(f.Imap.LastMoveRemoteId);
            Assert.AreEqual(m.Id, (await app.ListUnifiedInboxAsync()).Single().Id);
        }
        else
        {
            await app.MoveToArchiveAsync(a, m.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.MoveMessageAsync(a, m.Id, m.MailboxId));
            Assert.IsEmpty(await app.ListUnifiedInboxAsync());
            Assert.AreEqual(m.Id, (await app.ListMessagesAsync(a, destination.Id)).Single().Id);
        }
        Assert.IsFalse(await app.RequiresTransferReviewAsync(a, [m.Id]));
    }
}
