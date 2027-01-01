using System.Text;
using Mailtide.Core.Imap;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class AccountProcessTests
{
    private static readonly ManualAccountDraft A =
        new("A", "a@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, PresenceKeyring.SyntheticValue);
    private static readonly ManualAccountDraft B = A with { DisplayName = "B", EmailAddress = "b@example.invalid" };

    private static FakeImapClientFactory Inbox(string owner)
    {
        var imap = new FakeImapClientFactory();
        imap.SeedMailboxes(new RemoteMailbox("Inbox", "INBOX", MailboxRole.Inbox));
        imap.SeedMessages("INBOX", new RemoteMessage("1", "Same", "shared@example.invalid",
            DateTimeOffset.UnixEpoch, false, "body " + owner)
        {
            Attachments = [new("same.bin", "application/octet-stream", Encoding.UTF8.GetBytes(owner))],
        });
        return imap;
    }

    [TestMethod]
    public async Task Independent_processes_coordinate_edit_sync_send_and_removal()
    {
        const string method = nameof(Independent_processes_coordinate_edit_sync_send_and_removal);
        if (ProcessJob.Current<AccountProcessTests>(method) is { } job)
        {
            await WorkerAsync(job);
            return;
        }

        foreach (string action in new[] { "edit", "sync", "send", "remove", "exit-during-edit" })
        {
            using var workspace = new ProcessWorkspace();
            var storage = new PresenceKeyring(workspace.Root);
            var imap = Inbox("B");
            var smtp = new FakeSmtpClientFactory();
            await using var app = await MailtideApp.OpenAsync(workspace.Store, storage, new FakeOAuthClient(), imap, smtp);
            var a = await app.AddManualAccountAsync(A);
            var b = await app.AddManualAccountAsync(B);
            await app.SyncNowAsync(b.Id);
            var message = (await app.ListUnifiedInboxAsync()).Single();
            var item = await app.SaveDraftAsync(a.Id, new(["dest@example.invalid"], "one", "queued"));
            await app.SendAsync(a.Id, item.Id);

            await using var child = workspace.Start<AccountProcessTests>(method, action);
            await child.WaitAtBarrierAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            Assert.AreEqual("body B", await app.GetMessageBodyAsync(b.Id, message.Id, ct));
            await app.SaveDraftAsync(b.Id, new([], action, "independent"), cancellationToken: ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.UpdateManualAccountAsync(a.Id, A, ct));
            if (action == "sync")
            {
                await app.SyncNowAsync(a.Id, ct);
                Assert.IsNotNull(app.GetAccountStatus(a.Id).ErrorMessage);
                await app.RemoveAccountAsync(a.Id, ct);
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => app.RemoveAccountAsync(a.Id, ct));
                await app.SendNowAsync(a.Id, ct);
                Assert.IsEmpty(smtp.Submitted);
                var current = (await app.ListOutboxAsync(a.Id, ct)).Single();
                Assert.AreEqual(action == "send" ? OutboxItemState.Sending : OutboxItemState.Queued, current.State);
            }
            Assert.IsFalse(child.HasExited);
            await child.FinishAsync(interrupt: action == "exit-during-edit");

            await using var reopened = await MailtideApp.OpenAsync(workspace.Store, storage, new FakeOAuthClient(), imap, smtp);
            Assert.AreEqual(action, (await reopened.ListDraftsAsync(b.Id)).Single().Subject);
            Assert.AreEqual("body B", await reopened.GetMessageBodyAsync(b.Id, message.Id));
            var selected = (await reopened.ListAccountsAsync()).SingleOrDefault(x => x.Id == a.Id);
            if (action is "remove" or "sync")
            {
                Assert.IsNull(selected);
                Assert.IsFalse(Directory.Exists(Path.Combine(workspace.Store, "accounts", a.Id.ToString("D"))));
                Assert.IsNull(await storage.RetrieveSecretAsync(a.CredentialHandle));
                await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SendNowAsync(a.Id));
            }
            else
            {
                Assert.IsNotNull(selected);
                Assert.AreEqual(action == "edit" ? 587 : 465, selected.SmtpPort);
                Assert.HasCount(action == "send" ? 0 : 1, await reopened.ListOutboxAsync(a.Id));
                Assert.IsNotNull(await reopened.UpdateManualAccountAsync(a.Id, A));
                await reopened.RemoveAccountAsync(a.Id);
            }
            Assert.IsEmpty(smtp.Submitted);
            var marker = Directory.GetFiles(workspace.Root, "*.present").Single();
            Assert.AreEqual(0L, new FileInfo(marker).Length);
            foreach (var file in Directory.EnumerateFiles(workspace.Store, "*", SearchOption.AllDirectories))
                Assert.IsTrue(File.ReadAllBytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes(PresenceKeyring.SyntheticValue)) < 0);
        }
    }

    private static async Task WorkerAsync(ProcessJob job)
    {
        var storage = new PresenceKeyring(job.Root);
        var imap = Inbox("A");
        var smtp = new FakeSmtpClientFactory();
        await using var app = await MailtideApp.OpenAsync(job.Store, storage, new FakeOAuthClient(), imap, smtp);
        var a = (await app.ListAccountsAsync()).Single(x => x.EmailAddress == A.EmailAddress);
        switch (job.Action)
        {
            case "edit" or "exit-during-edit":
                storage.BeforeStore = job.PauseAsync;
                Assert.IsNotNull(await app.UpdateManualAccountAsync(a.Id, A with { SmtpPort = 587 }));
                break;
            case "sync":
                imap.BeforeFetchReturns = job.PauseAsync;
                await app.SyncNowAsync(a.Id);
                Assert.IsEmpty((await app.ListUnifiedInboxAsync()).Where(m => m.AccountId == a.Id).ToList());
                break;
            case "send":
                smtp.SubmitStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                smtp.BlockSubmitUntil = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var send = app.SendNowAsync(a.Id);
                try
                {
                    await smtp.SubmitStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await job.PauseAsync();
                }
                finally { smtp.BlockSubmitUntil.TrySetResult(); }
                await send;
                Assert.HasCount(1, smtp.Submitted);
                break;
            case "remove":
                storage.BeforeDelete = job.PauseAsync;
                await app.RemoveAccountAsync(a.Id);
                break;
            default: throw new InvalidOperationException("Unknown action.");
        }
    }
}
