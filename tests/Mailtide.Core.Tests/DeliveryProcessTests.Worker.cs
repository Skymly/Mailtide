using System.Data.Common;
using Mailtide.Core.Smtp;
using Mailtide.Core.Store;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using State = Mailtide.Core.OutboxItemState;

namespace Mailtide.Core.Tests;

public sealed partial class DeliveryProcessTests
{
    private sealed class StopAtUpdate(ProcessJob job, string point) : DbCommandInterceptor
    {
        private int _updates;

        private static bool Transition(DbCommand command) =>
            command.CommandText.StartsWith("UPDATE \"OutboxItems\"", StringComparison.Ordinal);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            // The second transition starts after the actual SMTP 250. The
            // persisted evidence must still say Sending at this boundary.
            if (Transition(command) && ++_updates == 2 && point == "wire")
                await job.PauseAsync(cancellationToken);
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Transition(command) && (_updates, point) is (1, "sending") or (2, "accepted"))
            {
                Assert.AreEqual(1, result);
                await job.PauseAsync(cancellationToken);
            }
            return result;
        }
    }

    private static async Task WorkerAsync(ProcessJob job)
    {
        var args = job.Action.Split('-');
        string point = args[^1];
        CollectionAssert.Contains(Points, point);
        var storage = new PresenceKeyring(job.Root);
        Assert.HasCount(1, Directory.GetFiles(job.Root, "*.present"));

        if (args[0] == "owner")
        {
            var options = new DbContextOptionsBuilder<MailtideDbContext>().UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(job.Store, "mailtide.db"), Pooling = false,
            }.ToString()).AddInterceptors(new StopAtUpdate(job, point)).Options;
            var db = new MailtideDbContext(options);
            await using var writer = new MailtideApp(job.Store, storage, new FakeOAuthClient(),
                new FakeImapClientFactory(), new MailKitSmtpClientFactory(), db);
            var id = (await writer.ListAccountsAsync()).Single().Id;
            var draft = (await writer.ListDraftsAsync(id)).Single();
            await writer.SendAsync(id, draft.Id);
            if (point == "queued")
                await job.PauseAsync();
            else
                await writer.SendNowAsync(id);
            return;
        }

        await using var app = await ReopenAsync(job.Root, job.Store);
        // Let the new process open the SQLite store normally after a kill.
        // Inspect with an independent read-only connection before any list
        // operation can recover an abandoned Sending record.
        if (args[0] == "reopen")
            File.WriteAllText(Path.Combine(job.Control, "before-recovery"), DeliveryFaultTests.Durable(job.Store));
        var a = (await app.ListAccountsAsync()).Single().Id;
        Assert.IsEmpty(await app.ListDraftsAsync(a));
        var item = (await app.ListOutboxAsync(a)).SingleOrDefault();
        if (args[0] == "compete")
        {
            Assert.IsNotNull(item);
            Assert.AreEqual(point switch
            {
                "queued" => State.Queued, "accepted" => State.Accepted, _ => State.Sending,
            }, item.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.EditFailedOutboxItemAsync(item));
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.RetryOutboxItemAsync(item));
            if (item.State == State.Sending)
                await Assert.ThrowsAsync<InvalidOperationException>(() => app.DiscardOutboxItemAsync(item));
            if (point != "queued")
            {
                await BackgroundPassAsync(app, a);
                await app.SendNowAsync(a);
                Assert.AreEqual(item.State, (await app.ListOutboxAsync(a)).Single().State);
            }
        }
        else
        {
            Assert.AreEqual("reopen", args[0]);
            bool killed = args[1] == "kill";
            State? expected = point == "queued" ? State.Queued : !killed ? null :
                point == "accepted" ? State.Accepted : State.Unconfirmed;
            Assert.AreEqual(expected, item?.State);
            Assert.AreEqual(0, await app.RetryFailedOutboxAsync(a));
            await BackgroundPassAsync(app, a);
            if (expected == State.Unconfirmed)
            {
                var after = (await app.ListOutboxAsync(a)).Single();
                CollectionAssert.AreEqual(item!.Attempts.ToArray(), after.Attempts.ToArray());
                await app.ResolveOutboxItemAsync(after, point == "wire"
                    ? OutboxResolution.ConfirmReceived : OutboxResolution.RequeueAfterChecking);
            }
            await app.SendNowAsync(a);
            Assert.IsEmpty(await app.ListOutboxAsync(a));
            StoreAudit.Read(job.Store).RequireClean();
        }
        await job.PauseAsync();
    }

    private static async Task BackgroundPassAsync(MailtideApp app, Guid account)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.AccountWorkCompleted += (_, current) =>
        {
            if (current == account) done.TrySetResult();
        };
        app.StartForegroundSync(TimeSpan.FromHours(1));
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { await app.StopForegroundSyncAsync(); }
    }
}
