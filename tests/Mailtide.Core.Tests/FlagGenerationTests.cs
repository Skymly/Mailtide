using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;
using static Mailtide.Core.Tests.UpgradeMatrixTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class FlagGenerationTests
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(15);

    [TestMethod]
    [DataRow(false, "accepted", false)]
    [DataRow(true, "accepted", true)]
    [DataRow(false, "lost", true)]
    [DataRow(true, "lost", false)]
    [DataRow(false, "refused", true)]
    [DataRow(true, "refused", false)]
    [DataRow(true, "cancelled", true)]
    [DataRow(false, "cancelled", false)]
    public async Task A_delayed_response_only_resolves_the_original_generation(bool star, string fate, bool repeat)
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(1));
        var pause = server.Schedule.At(Op.Store, 1, fate == "refused" ? Reply.Refuse : Reply.Normal, hold: true);
        if (fate == "lost") server.DropAfterStoreNumber = 1;
        MessageInfo m;
        Guid original, current, other;
        bool read = star || repeat;
        bool flagged = !star || repeat;
        await using (var sender = await OpenAsync(f))
        {
            var a = (await sender.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await sender.SyncNowAsync(a);
            m = (await sender.ListUnifiedInboxAsync()).Single();
            await using var editor = await OpenAsync(f);
            using var cancel = new CancellationTokenSource();
            var pending = sender.MarkInMailboxAsync(a, m.MailboxId, m.Id, star, true, cancel.Token);
            try
            {
                await pause.Arrived.WaitAsync(Hang);
                original = ReadIntent(f, m, star, true);
                await EditAsync(editor, m, star, false);
                var undone = ReadIntent(f, m, star, false);
                Assert.AreNotEqual(original, undone);
                if (repeat) await EditAsync(editor, m, star, true);
                current = ReadIntent(f, m, star, repeat);
                Assert.AreNotEqual(original, current);
                if (repeat) Assert.AreNotEqual(undone, current);
                await EditAsync(editor, m, !star, true);
                other = ReadIntent(f, m, !star, true);
                await CheckFlagsAsync(sender, m, read, flagged, 2);
                Assert.IsFalse(pending.IsCompleted);
                if (fate == "cancelled")
                {
                    cancel.Cancel();
                    // MarkInMailbox already committed and reports completion for
                    // a cancelled tail. The caller resolves the durable intent.
                    await pending.WaitAsync(Hang);
                }
            }
            finally { pause.Release(); }
            await pending.WaitAsync(Hang);
            await CheckFlagsAsync(editor, m, read, flagged, 2);
            Assert.AreEqual(current, ReadIntent(f, m, star, repeat));
            Assert.AreEqual(other, ReadIntent(f, m, !star, true));
            if (fate == "refused")
                Assert.AreEqual(AccountSyncState.Idle, sender.GetAccountStatus(a).State,
                    "Do not attribute an obsolete refusal to the edited flags.");
        }
        StoreAudit.Read(f.AppDataDirectory).RequireClean();

        await using var reopened = await OpenAsync(f);
        await CheckFlagsAsync(reopened, m, read, flagged, 2);
        Assert.AreEqual(current, ReadIntent(f, m, star, repeat));
        Assert.AreEqual(other, ReadIntent(f, m, !star, true));
        var replay = server.Schedule.At(Op.Store, 2, hold: true);
        var sync = reopened.SyncNowAsync(m.AccountId);
        try
        {
            await replay.Arrived.WaitAsync(Hang);
            await using var peer = await OpenAsync(f);
            await CheckFlagsAsync(peer, m, read, flagged, 2);
            Assert.AreEqual(current, ReadIntent(f, m, star, repeat));
        }
        finally { replay.Release(); }
        await sync.WaitAsync(Hang);
        await CheckFlagsAsync(reopened, m, read, flagged, 0);
        var after = server.Snapshot("INBOX").Messages.Single();
        Assert.AreEqual(read, after.IsRead);
        Assert.AreEqual(flagged, after.IsFlagged);
        server.Replace(Seed(1) with { Messages = [after with { IsRead = !read, IsFlagged = !flagged }] });
        await reopened.SyncNowAsync(m.AccountId);
        await CheckFlagsAsync(reopened, m, !read, !flagged, 0);
        Assert.AreEqual(3, server.Schedule.Trace.Count(x => x.Operation == Op.Store));
        Assert.AreEqual(1, server.Bodies);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("flag-generation", new { star, fate, repeat, read, flagged, original, current, other,
            server.Stores, server.Bodies, attempts = server.Schedule.Trace.Count(x => x.Operation == Op.Store) });
    }

    [TestMethod]
    public async Task An_offline_edit_keeps_one_row_per_kind_and_distinct_same_named_accounts()
    {
        using var f = new CoreAppFixture();
        var b = new SyntheticMailbox(4098, "beta");
        await using var server = Start(Seed(1));
        await using var peer = LoopbackImapServer.Start([Seed(1, 91)], b.Address, b.Login.Password);
        MessageInfo m;
        Guid second, seen = default, star = default;
        await using (var app = await OpenAsync(f))
        {
            var first = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            second = (await app.AddManualAccountAsync(b.Login with { ImapPort = peer.Port })).Id;
            await app.SyncNowAsync(first);
            await app.SyncNowAsync(second);
            m = (await app.ListUnifiedInboxAsync()).Single(x => x.AccountId == first);
            for (int i = 0; i < 9; i++)
            {
                bool target = i % 2 == 0;
                await EditAsync(app, m, false, target);
                await EditAsync(app, m, true, target);
                var previous = (seen, star);
                seen = ReadIntent(f, m, false, target);
                star = ReadIntent(f, m, true, target);
                Assert.AreNotEqual(previous.seen, seen);
                Assert.AreNotEqual(previous.star, star);
                await CheckFlagsAsync(app, m, target, target, 2);
            }
            Assert.AreEqual(0, server.Stores);
        }
        await using var restored = await OpenAsync(f);
        Assert.AreEqual(seen, ReadIntent(f, m, false, true));
        Assert.AreEqual(star, ReadIntent(f, m, true, true));
        await CheckFlagsAsync(restored, m, true, true, 2);
        await restored.SyncNowAsync(second);
        var other = (await restored.ListUnifiedInboxAsync()).Single(x => x.AccountId == second);
        await CheckFlagsAsync(restored, other, false, false, 0);
        await restored.SyncNowAsync(m.AccountId);
        await restored.SyncNowAsync(m.AccountId);
        await CheckFlagsAsync(restored, m, true, true, 0);
        Assert.AreEqual(0, peer.Stores);
        Assert.AreEqual(2, server.Stores);
        Assert.AreEqual(1, server.Bodies);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    internal static Task EditAsync(MailtideApp app, MessageInfo m, bool star, bool value) =>
        app.MarkInMailboxAsync(m.AccountId, m.MailboxId, m.Id, star, value, localOnly: true);

    internal static Guid ReadIntent(CoreAppFixture f, MessageInfo m, bool star, bool value, bool rejected = false)
    {
        using var db = Inspect(f.AppDataDirectory);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT p.Id, p.AccountId, p.MailboxId, p.RemoteId, p.UidValidity, p.Value, p.Rejected,
                   CASE WHEN p.Star THEN m.IsFlagged ELSE m.IsRead END
            FROM PendingFlags p JOIN Messages m ON m.Id=p.MessageId
            WHERE p.MessageId=$id AND p.Star=$star
            """;
        cmd.Parameters.AddWithValue("$id", m.Id);
        cmd.Parameters.AddWithValue("$star", star);
        using var rows = cmd.ExecuteReader();
        Assert.IsTrue(rows.Read());
        var id = rows.GetGuid(0);
        Assert.AreEqual(m.AccountId, rows.GetGuid(1));
        Assert.AreEqual(m.MailboxId, rows.GetGuid(2));
        Assert.AreEqual(m.RemoteId, rows.GetString(3));
        Assert.AreEqual(51L, rows.GetInt64(4));
        Assert.AreEqual(value, rows.GetBoolean(5));
        Assert.AreEqual(rejected, rows.GetBoolean(6));
        Assert.AreEqual(value, rows.GetBoolean(7));
        Assert.IsFalse(rows.Read());
        return id;
    }

    internal static async Task CheckFlagsAsync(MailtideApp app, MessageInfo m, bool read, bool flagged, int pending)
    {
        var item = (await app.ListMessagesAsync(m.AccountId, m.MailboxId)).Single();
        Assert.AreEqual(m.Id, item.Id);
        Assert.AreEqual(read, item.IsRead);
        Assert.AreEqual(flagged, item.IsFlagged);
        Assert.AreEqual(read ? 0 : 1, (await app.ListAccountsAsync()).Single(a => a.Id == m.AccountId).UnreadCount);
        Assert.AreEqual(read ? 0 : 1, (await app.ListMailboxesAsync(m.AccountId)).Single().UnreadCount);
        Assert.AreEqual(!read, (await app.SearchUnifiedInboxAsync("is:unread")).Any(r => r.Id == m.Id));
        Assert.AreEqual(flagged, (await app.SearchUnifiedInboxAsync("is:flagged")).Any(r => r.Id == m.Id));
        Assert.AreEqual(!read && flagged, (await app.SearchUnifiedInboxAsync("is:unread is:starred")).Any(r => r.Id == m.Id));
        Assert.AreEqual(new FlagSyncSummary(pending, 0), await app.GetFlagSyncSummaryAsync(m.AccountId));
    }
}
