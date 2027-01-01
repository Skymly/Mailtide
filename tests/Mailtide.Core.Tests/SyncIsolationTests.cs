using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SyncIsolationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static RemoteMailbox Inbox => new("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 31 };
    private static RemoteMailbox Archive => new("Archive", "Archive", MailboxRole.Archive) { UidValidity = 41 };
    private static RemoteMessage Message(int index, string key) =>
        new(index.ToString(), key, "sender@example.invalid", DateTimeOffset.UnixEpoch, false, $"Body {index} {key}")
        {
            Attachments = [new("payload.bin", "application/octet-stream", BitConverter.GetBytes(index))],
        };
    private static Task<AccountInfo> AddAsync(MailtideApp app, string key) =>
        app.AddManualAccountAsync(new(key, $"{key}@example.invalid", "127.0.0.1", 993,
            "127.0.0.1", 465, Guid.NewGuid().ToString("N")));

    [TestMethod]
    public async Task Account_delete_abort_requires_sign_in_but_recovers_all_local_content_and_intent()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(Inbox);
        f.Imap.SeedMessages("INBOX", Message(7, "preserved"));
        AccountInfo account;
        Guid messageId;
        await using (var app = await f.OpenAppAsync())
        {
            account = await AddAsync(app, "one");
            await app.SyncNowAsync(account.Id);
            messageId = (await app.ListUnifiedInboxAsync()).Single().Id;
            await app.MarkReadLocallyAsync(account.Id, messageId);
            await app.SaveDraftAsync(account.Id, new(["stub@example.org"], "draft", "one"));
            var outgoing = await app.SaveDraftAsync(account.Id, new(["stub@example.org"], "queued", "two"));
            await app.AddDraftAttachmentAsync(account.Id, outgoing.Id, "queued.bin", "application/octet-stream", [2, 4]);
            await app.SendAsync(account.Id, outgoing.Id);

            using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var abort = db.CreateCommand();
            abort.CommandText = """
                CREATE TRIGGER fail_removal BEFORE DELETE ON Accounts
                BEGIN SELECT RAISE(ABORT, 'injected final delete failure'); END
                """;
            abort.ExecuteNonQuery();
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => app.RemoveAccountAsync(account.Id));
            abort.CommandText = "DROP TRIGGER fail_removal";
            abort.ExecuteNonQuery();
        }

        await using var reopened = await f.OpenAppAsync();
        Assert.IsNull(await f.SecureStorage.RetrieveSecretAsync(account.CredentialHandle));
        Assert.AreEqual(account.Id, (await reopened.ListAccountsAsync()).Single().Id);
        await reopened.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountStatus.AuthenticationFailed(), reopened.GetAccountStatus(account.Id));
        var message = (await reopened.SearchUnifiedInboxAsync("preserved")).Single();
        Assert.AreEqual(messageId, message.Id);
        Assert.IsTrue(message.IsRead);
        Assert.AreEqual(new FlagSyncSummary(1, 0), await reopened.GetFlagSyncSummaryAsync(account.Id));
        var attachment = (await reopened.ListAttachmentsAsync(account.Id, message.Id)).Single();
        CollectionAssert.AreEqual(BitConverter.GetBytes(7), (await reopened.OpenAttachmentAsync(account.Id, attachment.Id))!.Content);
        Assert.HasCount(1, await reopened.ListDraftsAsync(account.Id));
        Assert.HasCount(1, await reopened.ListOutboxAsync(account.Id));

        await reopened.UpdateManualAccountAsync(account.Id, new(account.DisplayName, account.EmailAddress,
            account.ImapHost, account.ImapPort, account.SmtpHost, account.SmtpPort, Guid.NewGuid().ToString("N")));
        await reopened.SyncNowAsync(account.Id);
        await reopened.SendNowAsync(account.Id);
        Assert.IsEmpty(await reopened.GetPendingFlagIdsAsync(account.Id));
        Assert.HasCount(1, f.Smtp.Submitted);
        Assert.IsEmpty(await reopened.ListOutboxAsync(account.Id));
    }

    [TestMethod]
    public async Task Reusing_an_endpoint_cannot_share_password_and_OAuth_sessions()
    {
        var factory = new FakeImapClientFactory();
        await using var pool = new ImapSessionPool(factory);
        var sameValue = Guid.NewGuid().ToString("N");
        foreach (var kind in new[] { CredentialKind.Password, CredentialKind.OAuth, CredentialKind.Password })
            await pool.UseAsync(ImapSessionPool.Kind.Command, "imap.example.invalid", 993, "a@example.invalid",
                sameValue, _ => Task.CompletedTask, CancellationToken.None, kind);
        Assert.AreEqual(2, factory.CreateCount);
    }

    [TestMethod]
    public async Task Page_two_delete_abort_keeps_uncommitted_attachments_search_and_other_Account_intact_after_restart()
    {
        using var f = new CoreAppFixture();
        var b = new FakeImapClientFactory();
        f.Imap.Servers["two@example.invalid"] = b;
        f.Imap.SeedMailboxes(Inbox);
        b.SeedMailboxes(Inbox);
        f.Imap.SeedMessages("INBOX", Enumerable.Range(1, 1528).Select(n => Message(n, "retiring")).ToArray());
        b.SeedMessages("INBOX", Message(1, "independent"));
        Guid one, two, kept;
        await using (var app = await f.OpenAppAsync())
        {
            one = (await AddAsync(app, "one")).Id;
            two = (await AddAsync(app, "two")).Id;
            await Task.WhenAll(app.SyncNowAsync(one), app.SyncNowAsync(two));
            kept = (await app.SearchUnifiedInboxAsync("independent")).Single().Id;
            await app.MarkReadLocallyAsync(two, kept);
            using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER stop_page BEFORE DELETE ON Messages
                WHEN (SELECT count(*) FROM Messages WHERE MailboxId=old.MailboxId)=504
                BEGIN SELECT RAISE(ABORT, 'page two'); END
                """;
            cmd.ExecuteNonQuery();
            f.Imap.ClearMessages();
            await app.SyncNowAsync(one);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(one).State);
            var remaining = await app.SearchUnifiedInboxAsync("retiring");
            Assert.HasCount(504, remaining);
            Assert.HasCount(505, Directory.GetFiles(Path.Combine(f.AppDataDirectory, "accounts"), "*", SearchOption.AllDirectories));
            Assert.IsEmpty(Directory.GetFiles(f.AppDataDirectory, ".sync-*.journal"));
            var sample = remaining[0];
            var part = (await app.ListAttachmentsAsync(one, sample.Id)).Single();
            CollectionAssert.AreEqual(BitConverter.GetBytes(int.Parse(sample.RemoteId)),
                (await app.OpenAttachmentAsync(one, part.Id))!.Content);
            cmd.CommandText = "DROP TRIGGER stop_page";
            cmd.ExecuteNonQuery();
        }
        await using var reopened = await f.OpenAppAsync();
        await reopened.SyncNowAsync(one);
        Assert.AreEqual(AccountSyncState.Idle, reopened.GetAccountStatus(one).State);
        Assert.IsEmpty(await reopened.SearchUnifiedInboxAsync("retiring"));
        var survivor = (await reopened.ListUnifiedInboxAsync()).Single();
        Assert.AreEqual(kept, survivor.Id);
        Assert.IsTrue(survivor.IsRead);
        Assert.AreEqual(1, (await reopened.GetFlagSyncSummaryAsync(two)).Pending);
        Assert.HasCount(1, Directory.GetFiles(Path.Combine(f.AppDataDirectory, "accounts"), "*", SearchOption.AllDirectories));
        await reopened.SyncNowAsync(two);
        Assert.AreEqual("1", b.LastSetSeenRemoteId);
        Assert.IsNull(f.Imap.LastSetSeenRemoteId);
    }

    [TestMethod]
    public async Task Stalled_STORE_and_backgrounding_do_not_drop_another_Account_s_edits_before_restart()
    {
        using var f = new CoreAppFixture();
        var b = new FakeImapClientFactory();
        f.Imap.Servers["two@example.invalid"] = b;
        foreach (var server in new[] { f.Imap, b })
        {
            server.SeedMailboxes(Inbox);
            server.SeedMessages("INBOX", Message(7, "same"));
            server.SeenStarted = Signal();
        }
        Guid one, two;
        await using (var app = await f.OpenAppAsync())
        {
            one = (await AddAsync(app, "one")).Id;
            two = (await AddAsync(app, "two")).Id;
            var readyOne = Signal();
            var readyTwo = Signal();
            app.AccountWorkCompleted += (_, id) => (id == one ? readyOne : readyTwo).TrySetResult();
            app.StartForegroundSync(TimeSpan.FromHours(1));
            await Task.WhenAll(readyOne.Task, readyTwo.Task).WaitAsync(Timeout);
            var rows = await app.ListUnifiedInboxAsync();
            f.Imap.ReleaseSeen = Signal();
            var drained = Signal();
            app.AccountWorkCompleted += (_, id) => { if (id == two) drained.TrySetResult(); };
            try
            {
                await app.MarkReadLocallyAsync(one, rows.Single(m => m.AccountId == one).Id);
                await f.Imap.SeenStarted!.Task.WaitAsync(Timeout);
                await app.MarkReadLocallyAsync(two, rows.Single(m => m.AccountId == two).Id);
                await drained.Task.WaitAsync(Timeout);
                Assert.AreEqual(1, (await app.GetFlagSyncSummaryAsync(one)).Pending);
                Assert.AreEqual(0, (await app.GetFlagSyncSummaryAsync(two)).Pending);
                await app.StopForegroundSyncAsync().WaitAsync(Timeout);
            }
            finally { f.Imap.ReleaseSeen.TrySetResult(); }
        }
        await using var reopened = await f.OpenAppAsync();
        Assert.IsEmpty(await reopened.SearchUnifiedInboxAsync("is:unread"));
        Assert.AreEqual(1, (await reopened.GetFlagSyncSummaryAsync(one)).Pending);
        Assert.AreEqual(0, (await reopened.GetFlagSyncSummaryAsync(two)).Pending);
        await Task.WhenAll(reopened.SyncNowAsync(one), reopened.SyncNowAsync(two));
        await Task.WhenAll(reopened.SyncNowAsync(one), reopened.SyncNowAsync(two));
        Assert.IsEmpty(await reopened.SearchUnifiedInboxAsync("is:unread"));
        Assert.IsEmpty(await reopened.GetPendingFlagIdsAsync(one));
        Assert.IsEmpty(await reopened.GetPendingFlagIdsAsync(two));
    }

    [TestMethod]
    public async Task Earlier_STORE_in_another_window_cannot_win_after_a_reversal()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(Inbox);
        f.Imap.SeedMessages("INBOX", Message(1, "original"));
        await using var first = await f.OpenAppAsync();
        var account = (await AddAsync(first, "one")).Id;
        await first.SyncNowAsync(account);
        var message = (await first.ListUnifiedInboxAsync()).Single();
        await using var second = await f.OpenAppAsync();
        f.Imap.SeenStarted = Signal();
        f.Imap.ReleaseSeen = Signal();
        var old = first.MarkReadAsync(account, message.Id);
        try
        {
            await f.Imap.SeenStarted.Task.WaitAsync(Timeout);
            await second.MarkUnreadAsync(account, message.Id).WaitAsync(Timeout);
            Assert.IsFalse((await first.ListUnifiedInboxAsync()).Single().IsRead);
        }
        finally
        {
            f.Imap.ReleaseSeen.TrySetResult();
            await old.WaitAsync(Timeout);
        }
        await first.SyncNowAsync(account);
        await second.SyncNowAsync(account);
        Assert.IsFalse((await first.ListUnifiedInboxAsync()).Single().IsRead);
        Assert.IsEmpty(await first.GetPendingFlagIdsAsync(account));
    }

    [TestMethod]
    public async Task Another_window_cannot_attach_a_new_intent_to_a_UID_in_the_middle_of_a_MOVE()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(Inbox, Archive);
        f.Imap.SeedMessages("INBOX", Message(1, "original"));
        await using var first = await f.OpenAppAsync();
        var id = (await AddAsync(first, "one")).Id;
        await first.SyncNowAsync(id);
        var message = (await first.ListUnifiedInboxAsync()).Single();
        var destination = (await first.ListMailboxesAsync(id)).Single(b => b.Role == MailboxRole.Archive);
        await using var other = await f.OpenAppAsync();
        f.Imap.MoveStarted = Signal();
        f.Imap.ResumeMove = Signal();
        var move = first.MoveMessageAsync(id, message.Id, destination.Id);
        try
        {
            await f.Imap.MoveStarted.Task.WaitAsync(Timeout);
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.MarkReadLocallyAsync(id, message.Id));
        }
        finally
        {
            f.Imap.ResumeMove.TrySetResult();
            await move.WaitAsync(Timeout);
        }
        await other.MarkReadAsync(id, message.Id);
        await first.SyncNowAsync(id);
        Assert.IsTrue((await other.ListMessagesAsync(id, destination.Id)).Single().IsRead);
    }
}
