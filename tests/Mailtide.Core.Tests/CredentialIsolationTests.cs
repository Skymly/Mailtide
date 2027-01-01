using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class CredentialIsolationTests
{
    private static ManualAccountDraft Account(string name) =>
        new(name, name + "@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, Guid.NewGuid().ToString());

    [TestMethod]
    [DataRow("sync")]
    [DataRow("create")]
    public async Task A_late_keyring_result_cannot_connect_after_account_removal(string operation)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        await using var other = await f.OpenAppAsync();
        var account = (await app.AddManualAccountAsync(Account("alpha"))).Id;
        f.SecureStorage.RetrievalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.SecureStorage.AllowRetrieval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task pending = operation == "sync" ? app.SyncNowAsync(account, stop.Token)
            : app.CreateMailboxAsync(account, "New", stop.Token);
        try
        {
            await f.SecureStorage.RetrievalStarted.Task.WaitAsync(stop.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.UpdateManualAccountAsync(account, Account("alpha") with { ImapHost = "other.invalid" }, stop.Token));
            await other.RemoveAccountAsync(account, stop.Token);
        }
        finally { f.SecureStorage.AllowRetrieval.TrySetResult(); }

        if (operation == "sync") await pending;
        else await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.AreEqual(0, f.Imap.CreateCount);
        Assert.IsNull(f.Imap.LastCreatedMailboxPath);
        Assert.IsEmpty(await app.ListAccountsAsync());
    }

    [TestMethod]
    [DataRow("sync")]
    [DataRow("fetch")]
    [DataRow("create")]
    [DataRow("rename")]
    [DataRow("delete")]
    [DataRow("move")]
    [DataRow("copy")]
    [DataRow("trash")]
    [DataRow("restore")]
    [DataRow("empty")]
    [DataRow("expunge")]
    public async Task A_keyring_prompt_does_not_block_another_accounts_cached_body(string operation)
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(
            new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 72 },
            new RemoteMailbox("Trash", "Trash", MailboxRole.Trash) { UidValidity = 73 },
            new RemoteMailbox("Work", "Work", null) { UidValidity = 74 });
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "first", "user@example.invalid",
            DateTimeOffset.UnixEpoch, true, "A body"));
        f.Imap.SeedMessages("Trash", new RemoteMessage("2", "second", "user@example.invalid",
            DateTimeOffset.UnixEpoch, true, "Trash body"));
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(Account("alpha"))).Id;
        var b = (await app.AddManualAccountAsync(Account("beta"))).Id;
        await app.SyncNowAsync(a);
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "first", "user@example.invalid",
            DateTimeOffset.UnixEpoch, true, "B body"));
        await app.SyncNowAsync(b);
        var boxes = await app.ListMailboxesAsync(a);
        var work = boxes.Single(m => m.Role == null).Id;
        var inbox = (await app.ListMessagesAsync(a, boxes.Single(m => m.Role == MailboxRole.Inbox).Id)).Single().Id;
        var trash = (await app.ListMessagesAsync(a, boxes.Single(m => m.Role == MailboxRole.Trash).Id)).Single().Id;
        var bInbox = (await app.ListMailboxesAsync(b)).Single(m => m.Role == MailboxRole.Inbox).Id;
        var cached = (await app.ListMessagesAsync(b, bInbox)).Single().Id;
        Assert.AreEqual("B body", await app.GetMessageBodyAsync(b, cached));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = stop.Token;
        f.SecureStorage.RetrievalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.SecureStorage.AllowRetrieval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pending = operation switch
        {
            "sync" => app.SyncNowAsync(a, ct),
            "fetch" => app.FetchMessageBodyAsync(a, inbox, ct),
            "create" => app.CreateMailboxAsync(a, "New", ct),
            "rename" => app.RenameMailboxAsync(a, work, "New", ct),
            "delete" => app.DeleteMailboxAsync(a, work, ct),
            "move" => app.MoveMessageAsync(a, inbox, work, ct),
            "copy" => app.CopyMessageAsync(a, inbox, work, ct),
            "trash" => app.MoveToTrashAsync(a, inbox, ct),
            "restore" => app.RestoreFromTrashAsync(a, trash, ct),
            "empty" => app.EmptyTrashAsync(a, ct),
            "expunge" => app.PermanentlyDeleteMessageAsync(a, trash, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        try
        {
            await f.SecureStorage.RetrievalStarted.Task.WaitAsync(ct);
            var body = await app.GetMessageBodyAsync(b, cached, ct).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual("B body", body);
            Assert.IsFalse(pending.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            f.SecureStorage.AllowRetrieval.TrySetResult();
            try { await pending; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        Assert.IsNull(f.Imap.LastCreatedMailboxPath);
        Assert.IsNull(f.Imap.LastRenamedMailboxPath);
        Assert.IsNull(f.Imap.LastDeletedMailboxPath);
        Assert.IsNull(f.Imap.LastMoveSourcePath);
        Assert.IsNull(f.Imap.LastCopySourcePath);
        Assert.IsNull(f.Imap.LastExpungeMailboxPath);
        Assert.AreEqual("B body", await app.GetMessageBodyAsync(b, cached));
    }
}
