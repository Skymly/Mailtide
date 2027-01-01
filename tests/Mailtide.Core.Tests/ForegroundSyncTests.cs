using Mailtide.Core;
using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ForegroundSyncTests
{
    [TestMethod]
    // Exercise the real periodic timer and IDLE retry without other tests
    // occupying the thread pool. Keep both original timeout budgets.
    [DoNotParallelize]
    public async Task Transport_timeout_does_not_cancel_the_periodic_or_IDLE_loop()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 44 });
        await using var app = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        f.Imap.FailWith = new TaskCanceledException("Injected IMAP connect timeout.");
        f.Imap.TimeoutNextIdle = true;
        f.Imap.IdleStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.AccountWorkCompleted += (_, id) =>
        {
            if (id != account.Id || app.GetAccountStatus(id).State != AccountSyncState.Error) return;
            f.Imap.FailWith = null;
            timedOut.TrySetResult();
        };
        app.StartForegroundSync(TimeSpan.FromMilliseconds(200));
        try
        {
            await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await f.Imap.IdleStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsFalse(f.Imap.TimeoutNextIdle);
            Assert.HasCount(1, await app.ListMailboxesAsync(account.Id));
        }
        finally { await app.StopForegroundSyncAsync(); }
    }

    [TestMethod]
    public async Task Unrequested_cancellation_during_STORE_is_a_temporary_failure()
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 44 });
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "subject", "sender@example.org",
            DateTimeOffset.UnixEpoch, false, "body"));
        await using var app = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        await app.SyncNowAsync(account.Id);
        var message = (await app.ListUnifiedInboxAsync()).Single();
        f.Imap.StoreError = new TaskCanceledException("Injected STORE timeout.");
        await app.MarkReadAsync(account.Id, message.Id);
        Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(account.Id).State);
        Assert.AreEqual(new FlagSyncSummary(1, 0), await app.GetFlagSyncSummaryAsync(account.Id));
        f.Imap.StoreError = null;
        await app.SyncNowAsync(account.Id);
        Assert.IsEmpty(await app.GetPendingFlagIdsAsync(account.Id));
        Assert.IsTrue((await app.ListUnifiedInboxAsync()).Single().IsRead);
    }

    [TestMethod]
    public async Task Submission_timeout_requires_review_but_does_not_cancel_the_next_item()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        foreach (var subject in new[] { "one", "two" })
        {
            var draft = await app.SaveDraftAsync(account.Id, new(["stub@example.org"], subject, "content"));
            await app.SendAsync(account.Id, draft.Id);
        }

        f.Smtp.FailWith = new TaskCanceledException("Injected submission timeout.");
        await app.SendNowAsync(account.Id);
        var items = await app.ListOutboxAsync(account.Id);
        Assert.HasCount(2, items);
        Assert.IsTrue(items.All(item => item.State == OutboxItemState.Unconfirmed));
        f.Smtp.FailWith = null;
        await app.SendNowAsync(account.Id);
        Assert.IsEmpty(f.Smtp.Submitted);
    }

    [TestMethod]
    public async Task StartForegroundSync_fetches_Messages_without_manual_SyncNow()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "fg-1",
                Subject: "Arrived on its own",
                FromAddress: "bob@example.com",
                ReceivedAt: new DateTimeOffset(2026, 4, 3, 8, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "self-drive"));

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.AccountWorkCompleted += (_, id) => { if (id == account.Id) completed.TrySetResult(); };
        app.StartForegroundSync(TimeSpan.FromHours(1));

        // The first committed page is now readable while sync is still active.
        // Verify both early visibility and the final status at the completion event.
        await WaitUntilAsync(async () =>
            (await app.ListUnifiedInboxAsync()).Count == 1);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var messages = await app.ListUnifiedInboxAsync();
        Assert.HasCount(1, messages);
        Assert.AreEqual("Arrived on its own", messages[0].Subject);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account.Id).State);
    }

    [TestMethod]
    public async Task StopForegroundSync_prevents_later_passes()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());

        app.StartForegroundSync(TimeSpan.FromMilliseconds(40));
        await WaitUntilAsync(async () =>
            (await app.ListMailboxesAsync(account.Id)).Count == 1);
        await app.StopForegroundSyncAsync();

        fixture.Imap.SeedMessages(
            "INBOX",
            new RemoteMessage(
                RemoteId: "fg-late",
                Subject: "Should not arrive",
                FromAddress: "bob@example.com",
                ReceivedAt: new DateTimeOffset(2026, 4, 3, 9, 0, 0, TimeSpan.Zero),
                IsRead: false,
                BodyText: "after stop"));

        await Task.Delay(150);
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
    }

    [TestMethod]
    public async Task StartForegroundSync_flushes_Outbox_without_manual_SendNow()
    {
        using var fixture = new CoreAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());
        var draft = await app.SaveDraftAsync(
            account.Id,
            new DraftContent(["bob@example.com"], "Hello", "Body"));
        await app.SendAsync(account.Id, draft.Id);

        // The server sees DATA before the durable acknowledgement and local cleanup.
        // Observe completion of this Account's pass before asserting both outcomes.
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.AccountWorkCompleted += (_, id) =>
        {
            if (id == account.Id)
                completed.TrySetResult();
        };
        app.StartForegroundSync(TimeSpan.FromHours(1));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.HasCount(1, fixture.Smtp.Submitted);
        Assert.AreEqual("Hello", fixture.Smtp.Submitted[0].Subject);
        Assert.IsEmpty(await app.ListOutboxAsync(account.Id));
    }


    [TestMethod]
    public async Task SyncNow_on_the_same_Account_does_not_overlap_protocol_work()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Imap.BlockConnectUntil = gate;

        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());

        var first = app.SyncNowAsync(account.Id);
        await WaitUntilAsync(() =>
            Task.FromResult(app.GetAccountStatus(account.Id).State == AccountSyncState.Syncing));
        var second = app.SyncNowAsync(account.Id);

        await Task.Delay(50);
        Assert.AreEqual(1, fixture.Imap.MaxActiveConnects);

        gate.SetResult();
        await Task.WhenAll(first, second);
        Assert.AreEqual(1, fixture.Imap.MaxActiveConnects);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account.Id).State);
    }

    [TestMethod]
    public async Task Foreground_pass_raises_AccountWorkCompleted()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddManualAccountAsync(ValidDraft());

        Guid? completed = null;
        app.AccountWorkCompleted += (_, accountId) => completed = accountId;
        app.StartForegroundSync(TimeSpan.FromHours(1));

        await WaitUntilAsync(() => Task.FromResult(completed == account.Id));
        Assert.AreEqual(account.Id, completed);
    }
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("Timed out waiting for condition.");
    }

    private static ManualAccountDraft ValidDraft() =>
        new(
            DisplayName: "Personal",
            EmailAddress: "alice@example.com",
            ImapHost: "imap.example.com",
            ImapPort: 993,
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            Password: "s3cret-password");
}
