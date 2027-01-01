using Mailtide.Core.Imap;
using Mailtide.Core.Sync;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SyncRecoveryTests
{
    private const int Count = 701;

    private static RemoteMessage Message(int i) =>
        new(i.ToString(), $"Subject {i}", "synthetic@example.org", DateTimeOffset.UnixEpoch.AddDays(i / 5),
            i % 3 == 0, $"body-token-{i}")
        {
            BodyHtml = i % 4 == 0 ? $"<p>html-token-{i}</p>" : null,
            IsFlagged = i % 7 == 0,
            SizeBytes = 1024,
            Attachments = i % 29 == 0 ? [new("part.bin", "application/octet-stream", BitConverter.GetBytes(i))] : [],
        };

    private static async Task<Guid> SetupAsync(CoreAppFixture f, MailtideApp app)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 41 });
        f.Imap.SeedMessages("INBOX", Enumerable.Range(1, Count).Select(Message).ToArray());
        return (await app.AddManualAccountAsync(new("A", "a@example.org", "imap.example.org", 993,
            "smtp.example.org", 587, Guid.NewGuid().ToString()))).Id;
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(4)]
    public async Task Restart_reuses_committed_batches_and_converges_without_initial_notifications(int stop)
    {
        using var f = new CoreAppFixture();
        Guid account;
        int arrivals = 0, saved = 0, batches = 0;
        await using (var app = await f.OpenAppAsync())
        {
            account = await SetupAsync(f, app);
            app.InboxMessageArrived += (_, _) => arrivals++;
            using var cts = new CancellationTokenSource();
            app.SyncProgress += (_, progress) =>
            {
                if (progress.Complete) return;
                Assert.AreEqual(AccountSyncState.Syncing, app.GetAccountStatus(account).State);
                Assert.IsTrue(progress.Processed - saved <= RemoteSnapshotSync.BatchSize);
                saved = progress.Processed;
                if (++batches == stop) cts.Cancel();
            };
            if (stop == 0) await app.SyncNowAsync(account);
            else await Assert.ThrowsAsync<OperationCanceledException>(() => app.SyncNowAsync(account, cts.Token));
            var rows = await app.ListUnifiedInboxAsync();
            Assert.HasCount(saved, rows);
            Assert.AreEqual(Count.ToString(), f.Imap.RequestedRemoteIds.First());
            var first = rows.Single(m => m.RemoteId == Count.ToString());
            Assert.AreEqual(Message(Count).BodyText, await app.GetMessageBodyAsync(account, first.Id));
            Assert.HasCount(saved, await app.SearchUnifiedInboxAsync("token"));
        }

        f.Imap.FetchedRemoteIds.Clear();
        await using var reopened = await f.OpenAppAsync();
        reopened.InboxMessageArrived += (_, _) => arrivals++;
        await reopened.SyncNowAsync(account);
        Assert.HasCount(Count - saved, f.Imap.FetchedRemoteIds);
        Assert.AreEqual(0, arrivals);
        f.Imap.FetchedRemoteIds.Clear();
        await reopened.SyncNowAsync(account);
        Assert.IsEmpty(f.Imap.FetchedRemoteIds);
        var final = await reopened.ListUnifiedInboxAsync();
        Assert.HasCount(Count, final);
        Assert.HasCount(Count, final.Select(m => m.RemoteId).Distinct().ToArray());
        Assert.AreEqual(Count - Count / 3, (await reopened.ListAccountsAsync()).Single().UnreadCount);
        Assert.HasCount(Count / 4, await reopened.SearchUnifiedInboxAsync("tml-tok"));
        Assert.HasCount(Count / 29, await reopened.SearchUnifiedInboxAsync("has:attachment"));
        foreach (var message in final)
        {
            var i = int.Parse(message.RemoteId);
            var expected = Message(i);
            Assert.AreEqual(expected.IsRead, message.IsRead);
            Assert.AreEqual(expected.IsFlagged, message.IsFlagged);
            Assert.AreEqual(expected.BodyText, message.Preview);
            if (i % 29 == 0)
            {
                var file = (await reopened.ListAttachmentsAsync(account, message.Id)).Single();
                CollectionAssert.AreEqual(BitConverter.GetBytes(i), (await reopened.OpenAttachmentAsync(account, file.Id))!.Content);
            }
        }
        using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
        using var command = db.CreateCommand();
        command.CommandText = "SELECT RemoteId, BodyText, BodyHtml FROM Messages";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var expected = Message(int.Parse(reader.GetString(0)));
            Assert.AreEqual(expected.BodyText, reader.GetString(1));
            Assert.AreEqual(expected.BodyHtml, reader.IsDBNull(2) ? null : reader.GetString(2));
        }
    }

    [TestMethod]
    public async Task Interrupted_listing_preserves_unseen_records_and_never_notifies_twice()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = await SetupAsync(f, app);
        f.Imap.SeedMessages("INBOX", Message(1), Message(2));
        await app.SyncNowAsync(account);
        var before = await app.ListUnifiedInboxAsync();
        f.Imap.SeedMessages("INBOX", Enumerable.Range(2, Count - 1).Select(Message).ToArray());
        using var cts = new CancellationTokenSource();
        var arrivals = new List<Guid>();
        app.InboxMessageArrived += (_, arrival) => arrivals.Add(arrival.MessageId);
        app.SyncProgress += (_, _) => cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => app.SyncNowAsync(account, cts.Token));
        var during = await app.ListUnifiedInboxAsync();
        Assert.IsTrue(before.All(old => during.Any(m => m.Id == old.Id)));
        await app.SyncNowAsync(account);
        Assert.HasCount(Count - 1, await app.ListUnifiedInboxAsync());
        Assert.HasCount(Count - Count / 3 - 2, arrivals);
        Assert.HasCount(arrivals.Count, arrivals.Distinct().ToList());
    }

    [TestMethod]
    public async Task Crash_journal_removes_only_unreferenced_candidates()
    {
        using var f = new CoreAppFixture();
        Guid account, live;
        await using (var app = await f.OpenAppAsync())
        {
            account = await SetupAsync(f, app);
            f.Imap.SeedMessages("INBOX", Message(29));
            await app.SyncNowAsync(account);
            live = (await app.ListAttachmentsAsync(account, (await app.ListUnifiedInboxAsync()).Single().Id)).Single().Id;
        }
        var root = f.AppDataDirectory;
        var directory = Path.Combine(root, "accounts", account.ToString(), "blobs");
        var unrelated = Path.Combine(directory, Guid.NewGuid().ToString());
        File.WriteAllText(unrelated, "unrelated");
        string orphan;
        using (var journal = new SyncBlobJournal(root, account))
        {
            orphan = Path.Combine(directory, journal.Allocate().ToString());
            journal.Retire([Path.GetRelativePath(root, Path.Combine(directory, live.ToString()))]);
            journal.Flush();
            File.WriteAllText(orphan, "partial");
        }
        await using var reopened = await f.OpenAppAsync();
        Assert.IsFalse(File.Exists(orphan));
        Assert.IsTrue(File.Exists(unrelated));
        CollectionAssert.AreEqual(BitConverter.GetBytes(29), (await reopened.OpenAttachmentAsync(account, live))!.Content);
        Assert.IsEmpty(Directory.GetFiles(root, ".sync-*.journal"));
    }

    [TestMethod]
    public async Task Failed_index_in_second_page_of_a_new_epoch_keeps_old_blobs_until_the_manifest_completes()
    {
        using var f = new CoreAppFixture();
        Guid account, oldId, oldBlob;
        string[] Files() => Directory.GetFiles(Path.Combine(f.AppDataDirectory, "accounts"), "*", SearchOption.AllDirectories);
        await using (var app = await f.OpenAppAsync())
        {
            account = await SetupAsync(f, app);
            f.Imap.SeedMessages("INBOX", Message(29) with { BodyText = "previousversion" });
            await app.SyncNowAsync(account);
            oldId = (await app.ListUnifiedInboxAsync()).Single().Id;
            oldBlob = (await app.ListAttachmentsAsync(account, oldId)).Single().Id;
            await app.MarkReadLocallyAsync(account, oldId);

            using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER stop_page BEFORE INSERT ON MessageSearchKeys
                WHEN (SELECT RemoteId FROM Messages WHERE Id=NEW.MessageId)='450'
                BEGIN SELECT RAISE(ABORT, 'rollback page two'); END
                """;
            cmd.ExecuteNonQuery();
            f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 42 });
            f.Imap.SeedMessages("INBOX", Enumerable.Range(1, Count).Select(Message).ToArray());
            await app.SyncNowAsync(account);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account).State);
            Assert.HasCount(RemoteSnapshotSync.BatchSize, await app.SearchUnifiedInboxAsync("body-token"));
            Assert.AreEqual(oldId, (await app.SearchUnifiedInboxAsync("previousversion")).Single().Id);
            Assert.IsEmpty(await app.GetPendingFlagIdsAsync(account));
            Assert.IsNull(f.Imap.LastSetSeenRemoteId);
            CollectionAssert.AreEqual(BitConverter.GetBytes(29), (await app.OpenAttachmentAsync(account, oldBlob))!.Content);
            Assert.HasCount(1 + Count / 29 - (Count - RemoteSnapshotSync.BatchSize) / 29, Files());
            Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
            cmd.CommandText = "DROP TRIGGER stop_page";
            cmd.ExecuteNonQuery();
        }
        f.Imap.FetchedRemoteIds.Clear();
        await using var reopened = await f.OpenAppAsync();
        var arrivals = new List<Guid>();
        reopened.InboxMessageArrived += (_, m) => arrivals.Add(m.MessageId);
        await reopened.SyncNowAsync(account);
        Assert.AreEqual(AccountStatus.Idle(), reopened.GetAccountStatus(account));
        Assert.HasCount(Count - RemoteSnapshotSync.BatchSize, f.Imap.FetchedRemoteIds);
        Assert.HasCount(Count, await reopened.SearchUnifiedInboxAsync("body-token"));
        Assert.IsEmpty(await reopened.SearchUnifiedInboxAsync("previousversion"));
        Assert.IsEmpty(arrivals);
        Assert.HasCount(Count / 29, Files());
        var reused = (await reopened.ListUnifiedInboxAsync()).Single(m => m.RemoteId == "29");
        Assert.AreNotEqual(oldId, reused.Id);
        Assert.IsFalse(reused.IsRead);
        Assert.IsNull(f.Imap.LastSetSeenRemoteId);
    }

    [TestMethod]
    public async Task Declared_sizes_split_small_pages_and_a_single_oversized_message_makes_progress()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = await SetupAsync(f, app);
        f.Imap.SeedMessages("INBOX", Enumerable.Range(1, 8)
            .Select(i => Message(i) with { SizeBytes = (i == 4 ? 12 : 3) * 1024L * 1024 }).ToArray());
        var progress = new List<int>();
        app.SyncProgress += (_, p) => { if (!p.Complete) progress.Add(p.Processed); };
        await app.SyncNowAsync(account);
        CollectionAssert.AreEqual(new[] { 2, 4, 5, 7, 8 }, progress);
        Assert.HasCount(8, await app.ListUnifiedInboxAsync());
    }
}
