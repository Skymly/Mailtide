using System.Data.Common;
using Mailtide.Core.Imap;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class AccountRemovalTests
{
    private static readonly ManualAccountDraft Login =
        new("A", "a@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, "synthetic");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string Partition(CoreAppFixture f, Guid id) =>
        Path.Combine(f.AppDataDirectory, "accounts", id.ToString("D"));

    [TestMethod]
    [DataRow("before")]
    [DataRow("after")]
    [DataRow("cancel")]
    [DataRow("rollback")]
    public async Task An_incomplete_removal_keeps_local_work_and_signals_a_missing_credential(string point)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Login);
        var draft = await app.SaveDraftAsync(account.Id, new([], "draft", "body"));
        await app.AddDraftAttachmentAsync(account.Id, draft.Id, "a.bin", "application/octet-stream", [1, 2, 3]);
        using var stop = new CancellationTokenSource();
        if (point == "before") f.SecureStorage.BeforeDelete = (_, _) => throw new IOException("before delete");
        if (point == "after") f.SecureStorage.AfterDelete = (_, _) => throw new IOException("after delete");
        if (point == "cancel") f.SecureStorage.AfterDelete = (_, _) => { stop.Cancel(); return Task.CompletedTask; };
        if (point == "rollback")
        {
            using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var sql = db.CreateCommand();
            sql.CommandText = "CREATE TRIGGER refuse BEFORE DELETE ON Accounts BEGIN SELECT RAISE(ABORT, 'fail'); END";
            sql.ExecuteNonQuery();
        }
        var removing = app.RemoveAccountAsync(account.Id, stop.Token);
        if (point == "rollback") await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => removing);
        else if (point == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => removing);
        else await Assert.ThrowsAsync<IOException>(() => removing);
        Assert.AreEqual(point == "before" ? 1 : 0, f.SecureStorage.StoredCount);
        await using var reopened = await f.OpenAppAsync();
        Assert.AreEqual(account.Id, (await reopened.ListAccountsAsync()).Single().Id);
        Assert.AreEqual("body", (await reopened.ListDraftsAsync(account.Id)).Single().BodyText);
        var blob = Directory.EnumerateFiles(Partition(f, account.Id), "*", SearchOption.AllDirectories).Single();
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(blob));
        Assert.AreEqual(point != "before", app.GetAccountStatus(account.Id).RequiresSignIn);
        Assert.IsNotNull(await app.UpdateManualAccountAsync(account.Id, Login));
        Assert.IsFalse(app.GetAccountStatus(account.Id).RequiresSignIn);
    }

    [TestMethod]
    public async Task A_late_fetch_cannot_recreate_the_partition_or_submit_removed_mail()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        await using var other = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Login);
        var draft = await app.SaveDraftAsync(account.Id, new(["test@example.invalid"], "draft", "body"));
        await app.SendAsync(account.Id, draft.Id);
        var started = Signal();
        var release = Signal();
        f.Imap.SeedMailboxes(new RemoteMailbox("Inbox", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "Late", "from@example.invalid",
            DateTimeOffset.UnixEpoch, false, "response")
        {
            Attachments = [new("late.bin", "application/octet-stream", [1, 2, 3])],
        });
        f.Imap.BeforeFetchReturns = async ct =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(Deadline, ct);
        };
        var syncing = app.SyncNowAsync(account.Id);
        try
        {
            await started.Task.WaitAsync(Deadline);
            await other.RemoveAccountAsync(account.Id).WaitAsync(Deadline);
            Assert.IsFalse(Directory.Exists(Partition(f, account.Id)));
        }
        finally { release.TrySetResult(); }
        await syncing.WaitAsync(Deadline);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendNowAsync(account.Id));
        Assert.IsEmpty(f.Smtp.Submitted);
        Assert.IsEmpty(await app.ListAccountsAsync());
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
        Assert.IsEmpty(await app.ListOutboxAsync(account.Id));
        Assert.IsFalse(Directory.Exists(Partition(f, account.Id)));
        await using var again = await f.OpenAppAsync();
        Assert.IsFalse(Directory.Exists(Partition(f, account.Id)));
    }

    private sealed class CommitFault : DbTransactionInterceptor
    {
        public bool LoseReply { get; set; }
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) => LoseReply
            ? Task.FromException(new IOException("Lost delete reply.")) : Task.CompletedTask;
    }

    private sealed class HoldRemoval : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource AtCommit { get; } = Signal();
        public TaskCompletionSource Release { get; } = Signal();
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                AtCommit.TrySetResult();
                await Release.Task.WaitAsync(Deadline, cancellationToken);
            }
            return result;
        }
    }

    private sealed class ObserveWriter : DbTransactionInterceptor, IDbCommandInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource Writing { get; } = Signal();
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Armed) Writing.TrySetResult();
            return ValueTask.FromResult(result);
        }
        public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("INSERT INTO \"Drafts\"", StringComparison.Ordinal))
                Writing.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    [TestMethod]
    public async Task A_first_save_racing_removal_cannot_create_an_orphan_draft()
    {
        using var f = new CoreAppFixture();
        var hold = new HoldRemoval();
        var observe = new ObserveWriter();
        await using var removing = await f.OpenAppAsync(hold);
        await using var editor = await f.OpenAppAsync(observe);
        var account = await removing.AddManualAccountAsync(Login);
        hold.Armed = observe.Armed = true;
        var delete = removing.RemoveAccountAsync(account.Id);
        await hold.AtCommit.Task.WaitAsync(Deadline);
        var save = Task.Run(() => editor.SaveDraftAsync(account.Id, new([], "subject", "orphan")));
        try { await observe.Writing.Task.WaitAsync(Deadline); }
        finally
        {
            hold.Release.TrySetResult();
            await delete.WaitAsync(Deadline);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => save.WaitAsync(Deadline));
        await using var reopened = await f.OpenAppAsync();
        Assert.IsEmpty(await reopened.ListAccountsAsync());
        Assert.IsEmpty(await reopened.ListDraftsAsync(account.Id));
    }

    [TestMethod]
    [DataRow("committed")]
    [DataRow("held")]
    public async Task A_committed_removal_resumes_only_its_own_cleanup_on_restart(string point)
    {
        using var f = new CoreAppFixture();
        var fault = new CommitFault();
        await using var app = await f.OpenAppAsync(fault);
        var a = await app.AddManualAccountAsync(Login);
        var b = await app.AddManualAccountAsync(Login with { EmailAddress = "b@example.invalid" });
        var pa = Partition(f, a.Id);
        var pb = Partition(f, b.Id);
        var untouched = Partition(f, Guid.NewGuid());
        Directory.CreateDirectory(untouched);
        foreach (var dir in new[] { pa, pb, untouched })
            await File.WriteAllTextAsync(Path.Combine(dir, "marker"), Path.GetFileName(dir));
        fault.LoseReply = point == "committed";
        using (var held = point == "held" ? File.Open(Path.Combine(pa, "marker"), FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var remove = app.RemoveAccountAsync(a.Id);
            if (fault.LoseReply) await Assert.ThrowsAsync<IOException>(() => remove);
            else await remove;
            await using var during = await f.OpenAppAsync();
            Assert.AreEqual(b.Id, (await during.ListAccountsAsync()).Single().Id);
            Assert.AreEqual(1, f.SecureStorage.StoredCount);
        }
        for (var i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            Assert.IsFalse(Directory.Exists(pa));
            Assert.AreEqual(b.Id, (await reopened.ListAccountsAsync()).Single().Id);
            foreach (var dir in new[] { pb, untouched })
                Assert.AreEqual(Path.GetFileName(dir), await File.ReadAllTextAsync(Path.Combine(dir, "marker")));
        }
    }

    [TestMethod]
    public async Task A_failed_signature_update_cannot_be_replayed_by_a_later_account_operation()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Login);
        using var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
        using var sql = db.CreateCommand();
        sql.CommandText = "CREATE TRIGGER reject BEFORE UPDATE OF Signature ON Accounts BEGIN SELECT RAISE(ABORT, 'fail'); END";
        sql.ExecuteNonQuery();
        await Assert.ThrowsAsync<DbUpdateException>(() => app.SetAccountSignatureAsync(account.Id, "rejected"));
        sql.CommandText = "DROP TRIGGER reject";
        sql.ExecuteNonQuery();
        await app.AddManualAccountAsync(Login with { EmailAddress = "b@example.invalid" });
        await using var other = await f.OpenAppAsync();
        Assert.IsNull((await other.ListAccountsAsync()).Single(x => x.Id == account.Id).Signature);
    }
}
