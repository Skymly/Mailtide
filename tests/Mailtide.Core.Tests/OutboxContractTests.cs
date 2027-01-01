using System.Text.Json;
using Mailtide.Core.Outbox;
using Mailtide.Core.Store;
using Microsoft.EntityFrameworkCore;
using Kind = Mailtide.Core.OutboxAttemptKind;
using State = Mailtide.Core.OutboxItemState;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class OutboxContractTests
{
    private static readonly SyntheticMailbox A = new(1229, "A");
    private static readonly DraftContent Content = new(["to@example.invalid"], "same", "body");

    // Independent contract. An incoming queued row starts the history.
    // Requeued from Sending is reserved for cancellation before SubmitAsync.
    private static readonly Dictionary<(State, Kind), State> Allowed = new()
    {
        [(State.Queued, Kind.Attempted)] = State.Sending,
        [(State.Queued, Kind.Failed)] = State.Failed,
        [(State.Sending, Kind.Failed)] = State.Failed,
        [(State.Sending, Kind.Requeued)] = State.Queued,
        [(State.Sending, Kind.Unconfirmed)] = State.Unconfirmed,
        [(State.Sending, Kind.Accepted)] = State.Accepted,
        [(State.Failed, Kind.Requeued)] = State.Queued,
        [(State.Unconfirmed, Kind.RequeuedByUser)] = State.Queued,
        [(State.Unconfirmed, Kind.ConfirmedByUser)] = State.Accepted,
    };

    [TestMethod]
    public async Task All_forty_state_and_attempt_pairs_obey_the_persisted_contract()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = (await app.AddManualAccountAsync(A.Login)).Id;
        await using var db = Context(f);
        var machine = new OutboxStateMachine(db);
        using var inspector = UpgradeMatrixTests.Inspect(f.AppDataDirectory);
        var table = new List<object>();
        foreach (var from in Enum.GetValues<State>())
        foreach (var attempt in Enum.GetValues<Kind>())
        {
            var item = await SeedAsync(db, account, from);
            var history = item.AttemptsJson;
            int before = Count(history);
            bool valid = Allowed.TryGetValue((from, attempt), out var expected);
            if (valid)
                Assert.IsTrue(await machine.TransitionAsync(item, attempt));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => machine.TransitionAsync(item, attempt));

            var persisted = valid ? expected : from;
            Assert.AreEqual(persisted, item.State);
            using var sql = inspector.CreateCommand();
            sql.CommandText = "SELECT State, AttemptsJson FROM OutboxItems WHERE AccountId=$a AND Id=$id";
            sql.Parameters.AddWithValue("$a", account);
            sql.Parameters.AddWithValue("$id", item.Id);
            using var reader = sql.ExecuteReader();
            Assert.IsTrue(reader.Read());
            Assert.AreEqual(persisted.ToString(), reader.GetString(0));
            string saved = reader.GetString(1);
            Assert.AreEqual(item.AttemptsJson, saved);
            Assert.AreEqual(before + (valid ? 1 : 0), Count(saved));
            if (valid)
            {
                using var doc = JsonDocument.Parse(saved);
                Assert.AreEqual(attempt.ToString(), doc.RootElement[before].GetProperty("Kind").GetString());
            }
            else Assert.AreEqual(history, saved);
            table.Add(new { From = from.ToString(), Input = attempt.ToString(), Valid = valid,
                After = persisted.ToString(), Entries = Count(saved) });
        }
        Assert.HasCount(40, table);
        SyntheticEvidence.Write("outbox-table", table);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        static int Count(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetArrayLength();
        }
    }

    [TestMethod]
    [DataRow(State.Queued, "state")]
    [DataRow(State.Failed, "state")]
    [DataRow(State.Sending, "state")]
    [DataRow(State.Accepted, "state")]
    [DataRow(State.Unconfirmed, "state")]
    [DataRow(State.Queued, "illegal")]
    [DataRow(State.Queued, "[")]
    [DataRow(State.Queued, "[null]")]
    [DataRow(State.Queued, "[{}]")]
    [DataRow(State.Queued, "null")]
    [DataRow(State.Queued, "[{\"At\":\"2000-01-01T00:00:00Z\",\"Kind\":999}]")]
    public async Task Inconsistent_history_is_preserved_and_only_the_intact_item_can_send(State state, string fault)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        await using var db = Context(f);
        var item = await SeedAsync(db, a, state == State.Accepted ? State.Unconfirmed : State.Accepted);
        string history = fault switch
        {
            "state" => item.AttemptsJson,
            "illegal" => OutboxAttemptLog.Encode([new(DateTimeOffset.UnixEpoch, Kind.Accepted, null),
                new(DateTimeOffset.UnixEpoch, Kind.Requeued, null)]),
            _ => fault,
        };
        Assert.AreEqual(1, await db.OutboxItems.Where(o => o.Id == item.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.State, state).SetProperty(o => o.AttemptsJson, history)));

        var draft = await app.SaveDraftAsync(a, Content with { Subject = "intact" });
        await app.SendAsync(a, draft.Id);
        await using var reopened = await f.OpenAppAsync();
        await reopened.SendNowAsync(a);
        Assert.AreEqual("intact", f.Smtp.Submitted.Single().Subject);
        var bad = (await reopened.ListOutboxAsync(a)).Single();
        Assert.AreEqual(state, bad.State);
        Assert.IsTrue(bad.NeedsAttention);
        StringAssert.Contains(bad.ErrorMessage!, "history");
        Assert.AreEqual(0, await reopened.RetryFailedOutboxAsync(a));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RetryOutboxItemAsync(a, item.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.EditFailedOutboxItemAsync(a, item.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.DiscardOutboxItemAsync(a, item.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.ResolveOutboxItemAsync(bad, OutboxResolution.RequeueAfterChecking));
        var persisted = await db.OutboxItems.AsNoTracking().SingleAsync();
        Assert.AreEqual(item.Id, persisted.Id);
        Assert.AreEqual(state, persisted.State);
        Assert.AreEqual(history, persisted.AttemptsJson);
        Assert.IsEmpty(await reopened.ListDraftsAsync(a));
    }

    [TestMethod]
    public async Task Legacy_empty_history_can_still_be_retried_and_sent()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        await using var db = Context(f);
        var row = await SeedAsync(db, a, State.Failed);
        await db.OutboxItems.Where(o => o.Id == row.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.AttemptsJson, "[]"));
        await app.RetryOutboxItemAsync((await app.ListOutboxAsync(a)).Single());
        await using var reopened = await f.OpenAppAsync();
        Assert.AreEqual(Kind.Requeued, (await reopened.ListOutboxAsync(a)).Single().Attempts.Single().Kind);
        await reopened.SendNowAsync(a);
        Assert.HasCount(1, f.Smtp.Submitted);
        Assert.IsEmpty(await app.ListOutboxAsync(a));
    }

    [TestMethod]
    public async Task Queued_message_survives_the_writer_process_and_only_one_reader_can_consume_it()
    {
        const string method = nameof(Queued_message_survives_the_writer_process_and_only_one_reader_can_consume_it);
        if (ProcessJob.Current<OutboxContractTests>(method) is { } job)
        {
            var smtp = new FakeSmtpClientFactory();
            await using var app = await MailtideApp.OpenAsync(job.Store, new PresenceKeyring(job.Root),
                new FakeOAuthClient(), new FakeImapClientFactory(), smtp);
            if (job.Action == "queue")
            {
                var account = await app.AddManualAccountAsync(A.Login with { Password = PresenceKeyring.SyntheticValue });
                var draft = await app.SaveDraftAsync(account.Id, Content);
                await app.SendAsync(draft, []);
                Assert.AreEqual(Kind.Queued, (await app.ListOutboxAsync(account.Id)).Single().Attempts.Single().Kind);
                Assert.IsEmpty(smtp.Submitted);
            }
            else
            {
                var a = (await app.ListAccountsAsync()).Single().Id;
                Assert.IsEmpty(await app.ListDraftsAsync(a));
                if (job.Action == "deliver")
                    Assert.AreEqual(State.Queued, (await app.ListOutboxAsync(a)).Single().State);
                else
                    Assert.IsEmpty(await app.ListOutboxAsync(a));
                await app.SendNowAsync(a);
                Assert.HasCount(job.Action == "deliver" ? 1 : 0, smtp.Submitted);
                Assert.IsEmpty(await app.ListOutboxAsync(a));
            }
            await job.PauseAsync();
            return;
        }
        using var workspace = new ProcessWorkspace();
        foreach (string action in new[] { "queue", "deliver", "recheck" })
        {
            await using var child = workspace.Start<OutboxContractTests>(method, action);
            await child.WaitAtBarrierAsync();
            await child.FinishAsync(interrupt: false);
            StoreAudit.Read(workspace.Store).RequireClean();
        }
    }

    [TestMethod]
    public async Task Concurrent_retry_of_mixed_accounts_and_revisions_only_releases_the_reviewed_failure()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        var b = (await app.AddManualAccountAsync(new SyntheticMailbox(1229, "B").Login)).Id;
        await using var db = Context(f);
        var current = await SeedAsync(db, a, State.Failed);
        var stale = await SeedAsync(db, a, State.Failed);
        var unknown = await SeedAsync(db, a, State.Unconfirmed);
        var accepted = await SeedAsync(db, a, State.Accepted);
        var peer = await SeedAsync(db, b, State.Failed);
        var page = (await app.ListOutboxAsync(a)).Concat(await app.ListOutboxAsync(b)).ToList();
        page.Add(page.Single(x => x.Id == current.Id));
        await using var other = await f.OpenAppAsync();
        var machine = new OutboxStateMachine(db);
        Assert.IsTrue(await machine.TransitionAsync(stale, Kind.Requeued));
        Assert.IsTrue(await machine.TransitionAsync(stale, Kind.Failed));
        var unseen = await SeedAsync(db, a, State.Failed);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> RetryAsync(MailtideApp client)
        {
            await start.Task;
            return await client.RetryInspectedFailuresAsync(a, page);
        }
        var competing = new[] { RetryAsync(app), RetryAsync(other) };
        start.SetResult();
        CollectionAssert.AreEquivalent(new[] { 0, 1 }, await Task.WhenAll(competing));
        var rows = await db.OutboxItems.AsNoTracking().ToDictionaryAsync(x => x.Id);
        Assert.AreEqual(State.Queued, rows[current.Id].State);
        foreach (var held in new[] { stale, unknown, accepted, peer, unseen })
        {
            Assert.AreEqual(held.State, rows[held.Id].State);
            Assert.AreEqual(held.AttemptsJson, rows[held.Id].AttemptsJson);
        }
        await app.SendNowAsync(a);
        Assert.HasCount(1, f.Smtp.Submitted);
        CollectionAssert.AreEquivalent(new[] { stale.Id, unknown.Id, unseen.Id },
            (await other.ListOutboxAsync(a)).Select(x => x.Id).ToArray());
        Assert.AreEqual(peer.Id, (await app.ListOutboxAsync(b)).Single().Id);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    private static MailtideDbContext Context(CoreAppFixture f) =>
        new(new DbContextOptionsBuilder<MailtideDbContext>().UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(f.AppDataDirectory, "mailtide.db"), Pooling = false,
        }.ToString()).Options);

    private static async Task<OutboxItemRecord> SeedAsync(MailtideDbContext db, Guid account, State state)
    {
        Kind[] steps = state switch
        {
            State.Queued => [Kind.Queued],
            State.Sending => [Kind.Queued, Kind.Attempted],
            State.Failed => [Kind.Queued, Kind.Attempted, Kind.Failed],
            State.Unconfirmed => [Kind.Queued, Kind.Attempted, Kind.Unconfirmed],
            State.Accepted => [Kind.Queued, Kind.Attempted, Kind.Accepted],
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
        var history = steps.Select((kind, index) => new OutboxAttemptInfo(
            DateTimeOffset.UnixEpoch.AddSeconds(index), kind, null)).ToArray();
        var item = new OutboxItemRecord
        {
            Id = Guid.NewGuid(), AccountId = account, Subject = "same", BodyText = "body", State = state,
            AttachmentCount = 0, ToAddresses = "[\"to@example.invalid\"]", UpdatedAt = history[^1].At,
            AttemptsJson = OutboxAttemptLog.Encode(history),
        };
        db.OutboxItems.Add(item);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return item;
    }

    [TestMethod]
    [DataRow("confirm")]
    [DataRow("again")]
    [DataRow("discard")]
    public async Task A_matching_timestamp_and_attempt_count_are_not_proof_of_the_reviewed_history(string action)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(A.Login)).Id;
        await using var db = Context(f);
        var row = await SeedAsync(db, a, State.Unconfirmed);
        var old = (await app.ListOutboxAsync(a)).Single();
        var revised = old.Attempts.ToArray();
        revised[0] = revised[0] with { At = revised[0].At.AddMinutes(-1) };
        string newer = OutboxAttemptLog.Encode(revised);
        Assert.AreEqual(1, await db.OutboxItems.Where(o => o.Id == row.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.AttemptsJson, newer)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            "confirm" => app.ResolveOutboxItemAsync(old, OutboxResolution.ConfirmReceived),
            "again" => app.ResolveOutboxItemAsync(old, OutboxResolution.RequeueAfterChecking),
            _ => app.DiscardOutboxItemAsync(old),
        });
        await using var check = await f.OpenAppAsync();
        var current = (await check.ListOutboxAsync(a)).Single();
        Assert.AreEqual(old.UpdatedAt, current.UpdatedAt);
        Assert.AreEqual(State.Unconfirmed, current.State);
        CollectionAssert.AreEqual(revised, current.Attempts.ToArray());
        await check.SendNowAsync(a);
        Assert.IsEmpty(f.Smtp.Submitted);
        await check.ResolveOutboxItemAsync(current, OutboxResolution.ConfirmReceived);
        Assert.IsEmpty(await check.ListOutboxAsync(a));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    public async Task A_repeated_click_and_a_canceled_command_cannot_requeue_a_consumed_draft()
    {
        using var f = new CoreAppFixture();
        await using var writer = await f.OpenAppAsync();
        var account = (await writer.AddManualAccountAsync(A.Login)).Id;
        var draft = await writer.SaveDraftAsync(account, Content);
        await using var other = await f.OpenAppAsync();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => other.SendAsync(draft, [], stop.Token));
        Assert.IsEmpty(await writer.ListOutboxAsync(account));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Queue(MailtideApp app)
        {
            await start.Task;
            try { await app.SendAsync(draft, []); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var work = new[] { Queue(writer), Queue(other) };
        start.SetResult();
        Assert.AreEqual(1, (await Task.WhenAll(work)).Count(x => x));
        await using var check = await f.OpenAppAsync();
        Assert.IsEmpty(await check.ListDraftsAsync(account));
        var queued = (await check.ListOutboxAsync(account)).Single();
        Assert.AreEqual(State.Queued, queued.State);
        Assert.AreEqual(Kind.Queued, queued.Attempts.Single().Kind);
        Assert.AreEqual(0, await check.RetryFailedOutboxAsync(account));
        await check.SendNowAsync(account);
        await writer.SendNowAsync(account);
        Assert.HasCount(1, f.Smtp.Submitted);
        Assert.IsEmpty(await check.ListOutboxAsync(account));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }
}
