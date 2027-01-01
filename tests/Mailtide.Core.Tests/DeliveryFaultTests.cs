using System.Data.Common;
using Mailtide.Core.Tests.Protocol;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Mailtide.Core.Tests.DeliveryMimeTests;
using State = Mailtide.Core.OutboxItemState;
using Kind = Mailtide.Core.OutboxAttemptKind;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class DeliveryFaultTests
{
    internal static async Task<Guid> QueueAsync(MailtideApp app, int port)
    {
        var a = (await app.AddManualAccountAsync(A.Login with { SmtpPort = port })).Id;
        var draft = await app.SaveDraftAsync(a, new(["one@example.invalid", "two@example.invalid"], "probe", "hello"));
        await app.AddDraftAttachmentAsync(a, draft.Id, "packet.bin", "application/octet-stream", new byte[8192]);
        await app.SendAsync(a, draft.Id);
        return a;
    }

    internal static string? Durable(string root)
    {
        using var check = UpgradeMatrixTests.Inspect(root);
        return (string?)UpgradeMatrixTests.Query(check, "SELECT State FROM OutboxItems");
    }

    internal static void RunSql(string root, string sql)
    {
        using var db = StoreTestDatabase.Open(Path.Combine(root, "mailtide.db"));
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [TestMethod]
    [DataRow("greeting", "connect", State.Failed, 0, 0, 0)]
    [DataRow("authentication", "auth", State.Failed, 0, 0, 0)]
    [DataRow("first", "rcpt-550", State.Failed, 1, 0, 0)]
    [DataRow("second", "rcpt-550", State.Failed, 1, 0, 0)]
    [DataRow("before-first", "rcpt", State.Failed, 1, 0, 0)]
    [DataRow("before-data", "data", State.Unconfirmed, 1, 0, 0)]
    [DataRow("reject-data", "data-451", State.Failed, 1, 0, 0)]
    [DataRow("in-transfer", "partial", State.Unconfirmed, 1, 0, 0)]
    [DataRow("reject-complete", "terminator", State.Failed, 1, 1, 0)]
    [DataRow("lost-250", "accepted", State.Unconfirmed, 1, 1, 1)]
    [DataRow("incomplete-250", "broken", State.Unconfirmed, 1, 1, 1)]
    [DataRow("invalid-250", "broken", State.Unconfirmed, 1, 1, 1)]
    [DataRow("cancel-after-data", "accepted", State.Unconfirmed, 1, 1, 1)]
    [DataRow("delayed-250", "reply", null, 1, 1, 1)]
    [DataRow("normal", "reply", null, 1, 1, 1)]
    public async Task Failure_boundary_controls_eligibility_after_reopening(
        string point, string reached, State? expected, int mail, int complete, int accepted)
    {
        using var f = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Guid a;
        await using (var app = await OpenAsync(f))
        {
            a = await QueueAsync(app, smtp.Port);
            Inject(smtp, point);
            Task send = app.SendNowAsync(a, stop.Token);
            if (smtp.ReleaseAcknowledgement is { } release)
            {
                try
                {
                    await smtp.Accepted.Task.WaitAsync(stop.Token);
                    Assert.AreEqual("Sending", Durable(f.AppDataDirectory));
                    if (point == "cancel-after-data")
                    {
                        await stop.CancelAsync();
                        await Assert.ThrowsAsync<OperationCanceledException>(() => send);
                    }
                }
                finally { release.TrySetResult(); }
            }
            if (point != "cancel-after-data") await send;
        }

        var stages = smtp.Phases.ToArray();
        CollectionAssert.Contains(stages, reached);
        Assert.AreEqual(mail, smtp.EnvelopeSenders.Count);
        Assert.AreEqual(complete, smtp.CompleteData);
        Assert.AreEqual(accepted, smtp.AcceptedMessages.Count);
        if (point is "first" or "second")
            Assert.AreEqual(point == "first" ? 1 : 2, stages.Count(x => x == "rcpt"));
        var stored = Durable(f.AppDataDirectory);
        Assert.AreEqual(expected?.ToString(), stored);
        Inject(smtp, "normal");
        await using var reopened = await OpenAsync(f);
        await reopened.SendNowAsync(a);
        Assert.AreEqual(mail, smtp.EnvelopeSenders.Count);
        var item = (await reopened.ListOutboxAsync(a)).SingleOrDefault();
        Assert.AreEqual(expected, item?.State);
        if (item is not null)
        {
            var attempts = item.Attempts.Select(x => x.Kind).ToArray();
            Kind[] history = expected == State.Unconfirmed ? [Kind.Queued, Kind.Attempted, Kind.Unconfirmed]
                : mail == 0 ? [Kind.Queued, Kind.Failed] : [Kind.Queued, Kind.Attempted, Kind.Failed];
            CollectionAssert.AreEqual(history, attempts);
            Assert.IsFalse(item.ErrorMessage!.Contains("No such mailbox", StringComparison.Ordinal));
            if (expected == State.Unconfirmed)
            {
                Assert.AreEqual(0, await reopened.RetryFailedOutboxAsync(a));
                await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RetryOutboxItemAsync(item));
                await reopened.ResolveOutboxItemAsync(item, accepted == 1
                    ? OutboxResolution.ConfirmReceived : OutboxResolution.RequeueAfterChecking);
            }
            else
            {
                Assert.AreEqual(1, await reopened.RetryFailedOutboxAsync(a));
            }
        }
        await reopened.SendNowAsync(a);
        await reopened.SendNowAsync(a);
        Assert.AreEqual(mail + 1 - accepted, smtp.EnvelopeSenders.Count);
        Assert.AreEqual(complete + 1 - accepted, smtp.CompleteData);
        Assert.HasCount(1, smtp.AcceptedMessages);
        CollectionAssert.AreEquivalent(new[] { "one@example.invalid", "two@example.invalid" }, smtp.AcceptedRecipients.Single());
        Assert.IsEmpty(await reopened.ListOutboxAsync(a));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        SyntheticEvidence.Write("delivery-faults", new
        {
            point, stages, stored, mail, complete, accepted, FinalMail = smtp.EnvelopeSenders.Count,
            FinalData = smtp.CompleteData, FinalAccepted = smtp.AcceptedMessages.Count,
        });
    }

    private sealed class LostUpdate : DbCommandInterceptor
    {
        private int _updates;
        public bool Reached { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"OutboxItems\"", StringComparison.Ordinal)
                && ++_updates == 2)
            {
                Assert.AreEqual(1, result);
                Reached = true;
                throw new IOException("Injected loss after Accepted persisted.");
            }
            return ValueTask.FromResult(result);
        }
    }

    [TestMethod]
    [DataRow("abort-update", "Sending")]
    [DataRow("ignore-update", "Sending")]
    [DataRow("lost-update", "Accepted")]
    [DataRow("abort-delete", "Accepted")]
    [DataRow("ignore-delete", "Accepted")]
    [DataRow("ignore-part", "Accepted")]
    [DataRow("commit-before", "Accepted")]
    [DataRow("commit-after", null)]
    public async Task Storage_loss_after_the_positive_reply_never_authorizes_a_resend(string point, string? last)
    {
        using var f = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        string root = f.AppDataDirectory;
        Guid a;
        await using (var app = await OpenAsync(f))
            a = await QueueAsync(app, smtp.Port);

        var commit = new BlobOwnershipTests.LostTransfer();
        var reply = new LostUpdate();
        var interceptor = point == "lost-update" ? (IInterceptor)reply : commit;
        await using (var sender = await f.OpenWithSmtpAsync(new Mailtide.Core.Smtp.MailKitSmtpClientFactory(), interceptor))
        {
            string? when = point switch
            {
                "abort-update" or "ignore-update" => "BEFORE UPDATE ON OutboxItems WHEN NEW.State='Accepted'",
                "abort-delete" or "ignore-delete" => "BEFORE DELETE ON OutboxItems",
                "ignore-part" => "BEFORE DELETE ON OutboxAttachments",
                _ => null,
            };
            if (when is not null)
            {
                var error = point.StartsWith("ignore", StringComparison.Ordinal) ? "IGNORE" : "ABORT,'stop'";
                RunSql(root, $"CREATE TRIGGER stop {when} BEGIN SELECT RAISE({error}); END");
            }
            if (point.StartsWith("commit-", StringComparison.Ordinal))
                commit.After = point == "commit-after";
            if (point == "abort-update")
                await Assert.ThrowsAsync<SqliteException>(() => sender.SendNowAsync(a));
            else if (point == "lost-update")
            {
                await Assert.ThrowsAsync<IOException>(() => sender.SendNowAsync(a));
                Assert.IsTrue(reply.Reached);
            }
            else
                await sender.SendNowAsync(a);
            if (when is not null)
                RunSql(root, "DROP TRIGGER stop");
            if (point.StartsWith("commit-", StringComparison.Ordinal))
                Assert.AreEqual(1, commit.Faults);
        }
        CollectionAssert.Contains(smtp.Phases.ToArray(), "reply");
        Assert.HasCount(1, smtp.EnvelopeSenders);
        Assert.AreEqual(1, smtp.CompleteData);
        Assert.HasCount(1, smtp.AcceptedMessages);
        var persisted = Durable(root);
        Assert.AreEqual(last, persisted);
        using (var db = UpgradeMatrixTests.Inspect(root))
            Assert.AreEqual(last is null ? 0L : 1L, UpgradeMatrixTests.Query(db, "SELECT count(*) FROM OutboxAttachments"));

        await using var reopened = await OpenAsync(f);
        var reviewed = (await reopened.ListOutboxAsync(a)).SingleOrDefault();
        Assert.AreEqual(last == "Sending" ? "Unconfirmed" : last, reviewed?.State.ToString());
        Assert.AreEqual(0, await reopened.RetryFailedOutboxAsync(a));
        await reopened.SendNowAsync(a);
        if (last == "Sending")
            await reopened.ResolveOutboxItemAsync(reviewed!, OutboxResolution.ConfirmReceived);
        Assert.IsEmpty(await reopened.ListOutboxAsync(a));
        await reopened.SendNowAsync(a);
        Assert.HasCount(1, smtp.EnvelopeSenders);
        Assert.AreEqual(1, smtp.CompleteData);
        Assert.HasCount(1, smtp.AcceptedMessages);
        Assert.IsEmpty(Directory.EnumerateFiles(Path.Combine(root, "accounts", a.ToString(), "blobs")).ToList());
        StoreAudit.Read(root).RequireClean();
        SyntheticEvidence.Write("delivery-store", new
        {
            point, persisted, Reopened = reviewed?.State.ToString(), smtp.Phases, smtp.CompleteData,
            Accepted = smtp.AcceptedMessages.Count, FinalState = Durable(root),
        });
    }

    [TestMethod]
    [DataRow("discard")]
    [DataRow("edit")]
    public async Task Skipped_attachment_removal_cannot_commit_an_orphan_or_a_second_owner(string action)
    {
        using var f = new CoreAppFixture();
        await using var smtp = LoopbackSmtpServer.Start(A.Address, A.Login.Password);
        smtp.RejectMessage = true;
        await using var app = await OpenAsync(f);
        var a = await QueueAsync(app, smtp.Port);
        await app.SendNowAsync(a);
        var failed = (await app.ListOutboxAsync(a)).Single();
        RunSql(f.AppDataDirectory, "CREATE TRIGGER stop BEFORE DELETE ON OutboxAttachments BEGIN SELECT RAISE(IGNORE); END");
        await Assert.ThrowsAsync<InvalidDataException>(() => action == "edit"
            ? app.EditFailedOutboxItemAsync(failed)
            : app.DiscardOutboxItemAsync(failed));
        Assert.AreEqual("Failed", Durable(f.AppDataDirectory));
        Assert.IsEmpty(await app.ListDraftsAsync(a));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
        RunSql(f.AppDataDirectory, "DROP TRIGGER stop");
        if (action == "edit")
        {
            var draft = await app.EditFailedOutboxItemAsync(failed);
            Assert.HasCount(1, await app.ListDraftAttachmentsAsync(a, draft));
        }
        else
            await app.DiscardOutboxItemAsync(failed);
        Assert.IsEmpty(await app.ListOutboxAsync(a));
        Assert.IsEmpty(smtp.AcceptedMessages);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("OutboxAttachments")]
    [DataRow("OutboxItems")]
    [DataRow("DraftAttachments")]
    [DataRow("Drafts")]
    [DataRow("Attachments")]
    [DataRow("Messages")]
    [DataRow("Mailboxes")]
    [DataRow("PendingFlags")]
    [DataRow("Accounts")]
    public async Task Incomplete_account_deletion_must_not_retire_the_files_or_leave_queued_orphans(string table)
    {
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(A.Mailbox);
        f.Imap.SeedMessages("INBOX", A.Messages(A.Target));
        await using var app = await f.OpenAppAsync();
        var a = await QueueAsync(app, A.Login.SmtpPort);
        var b = (await app.AddManualAccountAsync(new SyntheticMailbox(1229, "B").Login)).Id;
        await app.SaveDraftAsync(b, new([], "B", "peer"));
        await app.SyncNowAsync(a);
        var unread = (await app.ListUnifiedInboxAsync()).First(m => !m.IsRead);
        await app.MarkReadLocallyAsync(a, unread.Id);
        var draft = await app.SaveDraftAsync(a, new([], "A", "keep"));
        await app.AddDraftAttachmentAsync(a, draft.Id, "file.bin", "application/octet-stream", A.Payload(2));
        string root = f.AppDataDirectory;
        using (var check = UpgradeMatrixTests.Inspect(root))
            Assert.AreEqual(1L, UpgradeMatrixTests.Query(check, "SELECT COUNT(*) FROM PendingFlags"));
        RunSql(root, $"CREATE TRIGGER stop BEFORE DELETE ON {table} BEGIN SELECT RAISE(IGNORE); END");
        await Assert.ThrowsAsync<InvalidDataException>(() => app.RemoveAccountAsync(a));
        Assert.IsTrue(app.GetAccountStatus(a).RequiresSignIn);
        Assert.AreEqual(1, f.SecureStorage.StoredCount);
        RunSql(root, "DROP TRIGGER stop");
        await using var restart = await f.OpenAppAsync();
        Assert.HasCount(2, await restart.ListAccountsAsync());
        Assert.AreEqual(State.Queued, (await restart.ListOutboxAsync(a)).Single().State);
        Assert.IsTrue((await restart.ReviewDraftAsync(a, draft.Id))!.FilesIntact);
        Assert.HasCount(A.Target, await restart.ListUnifiedInboxAsync());
        StoreAudit.Read(root).RequireClean();
        await restart.RemoveAccountAsync(a);
        Assert.AreEqual(b, (await restart.ListAccountsAsync()).Single().Id);
        Assert.AreEqual("peer", (await restart.ListDraftsAsync(b)).Single().BodyText);
        Assert.IsFalse(Directory.Exists(Path.Combine(root, "accounts", a.ToString())));
        StoreAudit.Read(root).RequireClean();
    }

    private static void Inject(LoopbackSmtpServer smtp, string point)
    {
        smtp.CloseAtGreeting = point == "greeting";
        smtp.RejectAuthentication = point == "authentication";
        smtp.RejectRecipient = point switch { "first" => 1, "second" => 2, _ => 0 };
        smtp.DisconnectBeforeRecipient = point == "before-first";
        smtp.DisconnectBeforeData = point == "before-data";
        smtp.RejectData = point == "reject-data";
        smtp.DisconnectDuringData = point == "in-transfer";
        smtp.RejectMessage = point == "reject-complete";
        smtp.DropAcknowledgement = point == "lost-250";
        smtp.BrokenReply = point switch
        {
            "incomplete-250" => "250-queued\r\n",
            "invalid-250" => "not-a-reply\r\n",
            _ => null,
        };
        smtp.ReleaseAcknowledgement = point is "cancel-after-data" or "delayed-250"
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    }
}
