using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class MailboxMutationTests
{
    private static LoopbackImapServer StartServer()
    {
        var trash = Seed(3, 33, path: "Discard") with { Attributes = ["Trash"] };
        trash = trash with { Messages = [.. trash.Messages.Take(2), trash.Messages[2] with { Deleted = true }] };
        return Start(Seed(1), Seed(1, 22, path: "Filed") with { Attributes = ["Archive"] },
            trash, Seed(1, 44, path: "Project") with { Attributes = [] });
    }

    private static async Task<Guid> InitializeAsync(MailtideApp app, LoopbackImapServer server)
    {
        var a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(a));
        return a;
    }

    [TestMethod]
    [DataRow("batch", "Filed")]
    [DataRow("move", "Filed")]
    [DataRow("copy", "Filed")]
    [DataRow("restore", "Discard")]
    [DataRow("permanent", "Discard")]
    [DataRow("empty", "Discard")]
    [DataRow("delete", "Project")]
    [DataRow("rename", "Project")]
    public async Task A_role_change_alone_invalidates_the_action(string operation, string folder)
    {
        using var f = new CoreAppFixture();
        await using var server = StartServer();
        await using var app = await OpenAsync(f);
        var a = await InitializeAsync(app, server);
        var index = (await app.ListMailboxesAsync(a)).ToDictionary(m => m.Path);
        var archived = index["Filed"].Id;
        var work = index["Project"].Id;
        var inbox = (await app.ListUnifiedInboxAsync()).Single();
        var trash = (await app.ListMessagesAsync(a, index["Discard"].Id)).Single(m => m.RemoteId == "1");
        server.Replace(server.Snapshot(folder) with { Attributes = ["Sent"] });
        _ = server.Schedule;
        await Assert.ThrowsAsync<ImapProtocolException>(() => operation switch
        {
            "batch" => app.ArchiveMessageFromMailboxAsync(a, inbox.MailboxId, inbox.Id, archived),
            "move" => app.MoveToArchiveAsync(a, inbox.Id),
            "copy" => app.CopyMessageAsync(a, inbox.Id, archived),
            "restore" => app.RestoreFromTrashAsync(a, trash.Id),
            "permanent" => app.PermanentlyDeleteMessageAsync(a, trash.Id),
            "empty" => app.EmptyTrashAsync(a),
            "delete" => app.DeleteMailboxAsync(a, work),
            "rename" => app.RenameMailboxAsync(a, work, "Other"),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        });
        Assert.IsFalse(server.Schedule.Trace.Any(h =>
            h.Operation is Op.Move or Op.Copy or Op.Expunge or Op.Store or Op.Delete or Op.Rename));
        Assert.HasCount(3, server.Snapshot("Discard").Messages);
        Assert.AreEqual(1, server.Snapshot("Filed").Messages.Count);
        Assert.IsFalse(await app.RequiresTransferReviewAsync(a, [inbox.Id, trash.Id]));
        await app.SyncNowAsync(a);
        Assert.AreEqual(MailboxRole.Sent, (await app.ListMailboxesAsync(a)).Single(b => b.Path == folder).Role);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Only_an_explicit_empty_can_use_unqualified_expunge(bool uidPlus, bool empty)
    {
        using var f = new CoreAppFixture();
        await using var server = StartServer();
        server.DisableUidPlus = !uidPlus;
        await using var app = await OpenAsync(f);
        var a = await InitializeAsync(app, server);
        var box = (await app.ListMailboxesAsync(a)).Single(b => b.Role == MailboxRole.Trash);
        var trash = (await app.ListMessagesAsync(a, box.Id)).Single(m => m.RemoteId == "1");
        Task Execute(CancellationToken token) => empty ? app.EmptyTrashAsync(a, token)
            : app.PermanentlyDeleteMessageAsync(a, trash.Id, token);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => Execute(cancelled.Token));
        Assert.AreEqual(0, server.Expunges + server.Stores);
        if (empty || uidPlus) await Execute(default);
        else await Assert.ThrowsAsync<ImapProtocolException>(() => Execute(default));
        Assert.AreEqual(empty || uidPlus ? 1 : 0, server.Stores);
        Assert.AreEqual(server.Stores, server.Expunges);
        Assert.AreEqual(!uidPlus && empty ? 1 : 0, server.PlainExpunges);
        var uids = server.Snapshot("Discard").Messages.Select(m => m.Uid).ToArray();
        uint[] expected = empty ? [] : uidPlus ? [2, 3] : [1, 2, 3];
        CollectionAssert.AreEqual(expected, uids);
        if (!empty) Assert.IsTrue(server.Snapshot("Discard").Messages.Last().Deleted);
        await app.SyncNowAsync(a);
        CollectionAssert.AreEquivalent(expected, (await app.ListMessagesAsync(a, box.Id))
            .Select(m => uint.Parse(m.RemoteId)).ToArray());
        Assert.HasCount(1, server.Snapshot("INBOX").Messages);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("expunge", new { uidPlus, empty, server.PlainExpunges, server.Stores, server.Expunges, uids });
    }

    [TestMethod]
    [DataRow("store", false)]
    [DataRow("store", true)]
    [DataRow("expunge", false)]
    [DataRow("expunge", true)]
    [DataRow("gone", false)]
    [DataRow("lost", false)]
    [DataRow("lost", true)]
    public async Task Unconfirmed_deletion_does_not_erase_cached_content(string fault, bool empty)
    {
        using var f = new CoreAppFixture();
        await using var server = StartServer();
        await using var app = await OpenAsync(f);
        var a = await InitializeAsync(app, server);
        var box = (await app.ListMailboxesAsync(a)).Single(b => b.Role == MailboxRole.Trash);
        var trash = (await app.ListMessagesAsync(a, box.Id)).Single(m => m.RemoteId == "1");
        var attachment = (await app.ListAttachmentsAsync(a, trash.Id)).Single();
        if (fault == "gone") server.Replace(server.Snapshot("Discard") with
            { Messages = server.Snapshot("Discard").Messages.Skip(1).ToArray() });
        else server.Schedule.At(fault == "store" ? Op.Store : Op.Expunge, 1, fault == "lost" ? Reply.LoseReply : Reply.NoEffect);
        await Assert.ThrowsAsync<ImapProtocolException>(() => empty ? app.EmptyTrashAsync(a)
            : app.PermanentlyDeleteMessageAsync(a, trash.Id));
        if (fault == "gone") Assert.AreEqual(0, server.Expunges + server.Stores);
        Assert.HasCount(3, await app.ListMessagesAsync(a, box.Id));
        Assert.IsNotNull(await app.OpenAttachmentAsync(a, attachment.Id));
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(a));
        CollectionAssert.AreEquivalent(server.Snapshot("Discard").Messages.Select(m => m.Uid).ToArray(),
            (await app.ListMessagesAsync(a, box.Id)).Select(m => uint.Parse(m.RemoteId)).ToArray());
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    public async Task Lack_of_MOVE_and_UIDPLUS_cannot_expand_one_transfer_to_unrelated_messages()
    {
        using var f = new CoreAppFixture();
        await using var server = StartServer();
        server.DisableMove = server.DisableUidPlus = true;
        await using var app = await OpenAsync(f);
        var a = await InitializeAsync(app, server);
        var box = (await app.ListMailboxesAsync(a)).Single(b => b.Role == MailboxRole.Trash);
        var trash = (await app.ListMessagesAsync(a, box.Id)).Single(m => m.RemoteId == "1");
        await Assert.ThrowsAsync<ImapProtocolException>(() => app.RestoreFromTrashAsync(a, trash.Id));
        Assert.AreEqual(0, server.Moves + server.Copies + server.Stores + server.Expunges);
        Assert.IsTrue(server.Snapshot("Discard").Messages.Last().Deleted);
        Assert.HasCount(3, await app.ListMessagesAsync(a, box.Id));
    }

    [TestMethod]
    [DataRow("create")]
    [DataRow("rename")]
    [DataRow("delete")]
    public async Task An_acknowledgement_alone_cannot_invent_a_mailbox_change(string action)
    {
        using var f = new CoreAppFixture();
        await using var server = StartServer();
        await using var app = await OpenAsync(f);
        var a = await InitializeAsync(app, server);
        var box = (await app.ListMailboxesAsync(a)).Single(b => b.Path == "Project");
        var message = (await app.ListMessagesAsync(a, box.Id)).Single();
        var op = action switch { "rename" => Op.Rename, "delete" => Op.Delete, _ => Op.Create };
        server.Schedule.At(op, 1, Reply.NoEffect);
        Task Execute(CancellationToken ct) => op switch
        {
            Op.Create => app.CreateMailboxAsync(a, "Reports", ct),
            Op.Rename => app.RenameMailboxAsync(a, box.Id, "Reports", ct),
            _ => app.DeleteMailboxAsync(a, box.Id, ct),
        };
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => Execute(cancelled.Token));
        Assert.IsFalse(server.Schedule.Trace.Any(h => h.Operation == op));
        await Assert.ThrowsAsync<ImapProtocolException>(() => Execute(default));
        Assert.AreEqual(1, server.Schedule.Trace.Count(h => h.Operation == op));
        Assert.AreEqual(box, (await app.ListMailboxesAsync(a)).Single(b => b.Path == "Project"));
        Assert.AreEqual(message.Id, (await app.ListMessagesAsync(a, box.Id)).Single().Id);
        Assert.IsFalse((await app.ListMailboxesAsync(a)).Any(b => b.Path == "Reports"));
        await app.SyncNowAsync(a);
        await Execute(default);
        Assert.AreEqual(2, server.Schedule.Trace.Count(h => h.Operation == op));
        var result = await app.ListMailboxesAsync(a);
        if (action == "delete") Assert.IsFalse(result.Any(b => b.Id == box.Id));
        else
        {
            var changed = result.Single(b => b.Path == "Reports");
            if (action == "rename")
            {
                Assert.AreEqual(box.Id, changed.Id);
                Assert.AreEqual(message.Id, (await app.ListMessagesAsync(a, changed.Id)).Single().Id);
            }
            else Assert.AreNotEqual(box.Id, changed.Id);
            var live = server.Snapshot("Reports");
            Assert.AreEqual(action == "rename" ? 1 : 0, live.Messages.Count);
        }
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(a));
        CollectionAssert.AreEquivalent(result.Select(b => b.Id).ToArray(), (await app.ListMailboxesAsync(a)).Select(b => b.Id).ToArray());
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("delete")]
    [DataRow("create")]
    [DataRow("rename")]
    public async Task The_account_lease_covers_the_remote_change_and_local_commit(string action)
    {
        using var f = new CoreAppFixture();
        await using var server = StartServer();
        await using var app = await OpenAsync(f);
        var a = await InitializeAsync(app, server);
        await using var peer = await OpenAsync(f);
        var boxes = await app.ListMailboxesAsync(a);
        var target = boxes.Single(b => b.Path == "Filed");
        var source = boxes.Single(b => b.Path == "Project");
        var m = (await app.ListMessagesAsync(a, source.Id)).Single();
        var op = action switch { "rename" => Op.Rename, "delete" => Op.Delete, _ => Op.Create };
        var stop = server.Schedule.At(op, 1, hold: true);
        Task changing = op switch
        {
            Op.Create => app.CreateMailboxAsync(a, "Reports"),
            Op.Rename => app.RenameMailboxAsync(a, source.Id, "Reports"),
            _ => app.DeleteMailboxAsync(a, source.Id),
        };
        Task Archive() => peer.ArchiveMessageFromMailboxAsync(a, source.Id, m.Id, target.Id);
        try
        {
            await Task.WhenAny(changing, stop.Arrived).WaitAsync(TimeSpan.FromSeconds(10));
            if (changing.IsCompleted) await changing;
            await Assert.ThrowsAsync<InvalidOperationException>(Archive);
            Assert.AreEqual(0, server.Moves);
            Assert.AreEqual(m.Id, (await peer.ListMessagesAsync(a, source.Id)).Single().Id);
        }
        finally { stop.Release(); }
        await changing;
        if (op == Op.Delete) await Assert.ThrowsAsync<InvalidOperationException>(Archive);
        else await Archive();
        Assert.AreEqual(op == Op.Delete ? 0 : 1, server.Moves);
        await app.SyncNowAsync(a);
        Assert.AreEqual(AccountStatus.Idle(), app.GetAccountStatus(a));
        Assert.HasCount(op == Op.Delete ? 1 : 2, server.Snapshot("Filed").Messages);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("mailbox-lease", new { action, server.Moves, mutations = server.Schedule.Trace.Count(h => h.Operation == op) });
    }
}
