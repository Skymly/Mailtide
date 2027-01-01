using System.Data.Common;
using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class CredentialWriteTests
{
    private static readonly ManualAccountDraft Manual =
        new("A", "a@example.invalid", "127.0.0.1", 993, "127.0.0.1", 465, "initial");

    private static OAuthAuthorizationResult Grant(string value) =>
        new(Manual.EmailAddress, value, new OAuthTokenMetadata(OAuthProvider.Google, GoogleMailPreset.Authority, "synthetic"));

    private static Task<AccountInfo> Add(MailtideApp app, string kind, CancellationToken token = default) =>
        kind switch
        {
            "manual" => app.AddManualAccountAsync(Manual, token),
            "qq" => app.AddQqMailAccountAsync(new("A", Manual.EmailAddress, Manual.Password), token),
            "oauth" => app.AddGoogleAccountAsync("A", token),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    private static void RejectNewAccounts(CoreAppFixture f)
    {
        using var connection = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_insert BEFORE INSERT ON Accounts
            BEGIN SELECT RAISE(ABORT, 'injected account insert failure'); END
            """;
        command.ExecuteNonQuery();
    }

    [TestMethod]
    [DataRow("change")]
    [DataRow("draft")]
    [DataRow("signature")]
    [DataRow("blank")]
    public async Task A_binding_prompt_keeps_SQLite_available_and_rechecks_the_original_login(string change)
    {
        using var f = new CoreAppFixture();
        await using var owner = await f.OpenAppAsync();
        await using var other = await f.OpenAppAsync();
        var account = await owner.AddManualAccountAsync(Manual);
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.SecureStorage.AfterStore = async (_, ct) =>
        {
            pause.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        };
        var update = Manual with { DisplayName = "Renamed", ImapPort = 143, Password = "next" };
        if (change == "blank") update = Manual with { DisplayName = "Renamed", Password = " " };
        var edit = owner.UpdateManualAccountAsync(account.Id, update);
        try
        {
            if (change == "blank")
            {
                await edit.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsFalse(pause.Task.IsCompleted);
            }
            else
            {
                await pause.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.AreEqual(2, f.SecureStorage.StoredCount);
                Assert.AreEqual(account, (await other.ListAccountsAsync()).Single());
                Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(account.CredentialHandle) == "initial");
                if (change == "draft") await other.SaveDraftAsync(account.Id, new([], "original", "body"));
                else if (change == "signature") await other.SetAccountSignatureAsync(account.Id, "from other");
                else await other.SetPreferenceAsync("independent", "saved");
                Assert.IsFalse(edit.IsCompleted);
                await Assert.ThrowsAsync<InvalidOperationException>(() => other.UpdateManualAccountAsync(account.Id, Manual));
                await Assert.ThrowsAsync<InvalidOperationException>(() => other.RemoveAccountAsync(account.Id));
            }
        }
        finally { resume.TrySetResult(); }

        if (change == "draft") await Assert.ThrowsAsync<InvalidOperationException>(() => edit);
        else Assert.IsNotNull(await edit);
        await using var reopened = await f.OpenAppAsync();
        var current = (await reopened.ListAccountsAsync()).Single();
        var switched = change is "change" or "signature";
        Assert.AreEqual(switched ? 143 : 993, current.ImapPort);
        Assert.AreEqual(change == "draft" ? "A" : "Renamed", current.DisplayName);
        Assert.AreEqual(change == "signature" ? "from other" : null, current.Signature);
        Assert.AreEqual(switched, current.CredentialHandle != account.CredentialHandle);
        Assert.AreEqual(1, f.SecureStorage.StoredCount);
        if (change == "draft") Assert.AreEqual("body", (await reopened.ListDraftsAsync(account.Id)).Single().BodyText);
        await reopened.SyncNowAsync(account.Id);
        Assert.IsTrue(f.Imap.LastPassword == (switched ? "next" : "initial"));
    }

    [TestMethod]
    [DataRow("add")]
    [DataRow("edit")]
    [DataRow("remove")]
    [DataRow("read")]
    public async Task A_synchronous_OS_prompt_returns_control_to_the_calling_thread(string operation)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Manual);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        Task Wait(string key, CancellationToken ct)
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(20), ct)) throw new TimeoutException("Prompt was not released.");
            return Task.CompletedTask;
        }
        f.SecureStorage.BeforeStore = Wait;
        f.SecureStorage.BeforeDelete = Wait;
        f.SecureStorage.BeforeRead = Wait;
        var call = Task.Factory.StartNew<Task>(() => operation switch
        {
            "add" => app.AddManualAccountAsync(Manual with { EmailAddress = "second@example.invalid" }),
            "edit" => app.UpdateManualAccountAsync(account.Id, Manual with { Password = "different" }),
            "remove" => app.RemoveAccountAsync(account.Id),
            "read" => app.SyncNowAsync(account.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var operationTask = await call.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.IsFalse(operationTask.IsCompleted);
            Assert.IsFalse(release.IsSet);
        }
        finally
        {
            release.Set();
            await call.Unwrap();
        }
    }

    [TestMethod]
    [DataRow("edit")]
    [DataRow("send")]
    [DataRow("sync")]
    public async Task Cancelling_a_waiter_does_not_release_another_owners_leases(string waiting)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        await using var peer = await f.OpenAppAsync();
        var account = await app.AddManualAccountAsync(Manual);
        var b = await app.AddManualAccountAsync(Manual with { EmailAddress = "b@example.invalid" });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ownerStop = new CancellationTokenSource();
        f.SecureStorage.BeforeStore = async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        var owning = app.UpdateManualAccountAsync(account.Id, Manual with { SmtpPort = 587 }, ownerStop.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var stop = new CancellationTokenSource();
            Task waiter = waiting switch
            {
                "edit" => app.UpdateManualAccountAsync(account.Id, Manual, stop.Token),
                "send" => app.SendNowAsync(account.Id, stop.Token),
                _ => app.SyncNowAsync(account.Id, stop.Token),
            };
            Assert.IsFalse(waiter.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
            await app.SaveDraftAsync(b.Id, new([], "safe", "independent"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => peer.RemoveAccountAsync(account.Id));
            Assert.IsFalse(owning.IsCompleted);
        }
        finally
        {
            ownerStop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => owning.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        f.SecureStorage.BeforeStore = null;
        Assert.AreEqual(2, f.SecureStorage.StoredCount);
        Assert.AreEqual(465, (await peer.ListAccountsAsync()).Single(x => x.Id == account.Id).SmtpPort);
        Assert.IsNotNull(await app.UpdateManualAccountAsync(account.Id, Manual));
        await peer.RemoveAccountAsync(account.Id);
        Assert.AreEqual("independent", (await peer.ListDraftsAsync(b.Id)).Single().BodyText);
    }

    private sealed class LostCommit : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            Armed ? Task.FromException(new IOException("Lost the binding commit result.")) : Task.CompletedTask;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Only_the_durable_endpoint_retains_its_password_after_a_lost_result(bool committed)
    {
        using var f = new CoreAppFixture();
        var fault = new LostCommit();
        await using var app = await f.OpenAppAsync(fault);
        var account = await app.AddManualAccountAsync(Manual);
        if (committed) fault.Armed = true;
        else f.SecureStorage.AfterStore = (_, _) => throw new IOException("Lost the staging result.");
        await Assert.ThrowsAsync<IOException>(() =>
            app.UpdateManualAccountAsync(account.Id, Manual with { SmtpPort = 587, Password = "next" }));
        fault.Armed = false;
        await app.SetPreferenceAsync("independent", "done");
        for (var i = 0; i < 2; i++)
        {
            await using var reopened = await f.OpenAppAsync();
            var current = (await reopened.ListAccountsAsync()).Single();
            Assert.AreEqual(committed ? 587 : 465, current.SmtpPort);
            Assert.AreEqual(committed, current.CredentialHandle != account.CredentialHandle);
            Assert.AreEqual(1, f.SecureStorage.StoredCount);
            Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(current.CredentialHandle) ==
                (committed ? "next" : "initial"));
        }
    }

    [TestMethod]
    [DataRow("commit")]
    [DataRow("draft")]
    [DataRow("cancel")]
    [DataRow("keyring")]
    public async Task OAuth_switch_exposes_only_the_selected_identity_or_requests_sign_in(string fault)
    {
        using var f = new CoreAppFixture();
        using var stop = new CancellationTokenSource();
        var lost = new LostCommit();
        f.OAuth.AuthorizeResult = Grant("original");
        await using var app = await f.OpenAppAsync(lost);
        await using var other = await f.OpenAppAsync();
        var account = await app.AddGoogleAccountAsync("A");
        f.OAuth.AuthorizeResult = Grant("next") with { EmailAddress = "second@example.invalid" };
        f.SecureStorage.AfterDelete = async (_, _) =>
        {
            Assert.AreEqual(0, f.SecureStorage.StoredCount);
            if (fault == "cancel") stop.Cancel();
            if (fault == "draft") await other.SaveDraftAsync(account.Id, new([], "first", "body"));
        };
        lost.Armed = fault == "commit";
        if (fault == "keyring") f.SecureStorage.BeforeStore = (_, _) => throw new IOException("Unavailable.");
        var operation = app.ReauthorizeAccountAsync(account.Id, stop.Token);
        if (fault == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => operation);
        else if (fault == "draft") await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        else await Assert.ThrowsAsync<IOException>(() => operation);
        var switched = fault is "commit" or "keyring";
        var current = (await other.ListAccountsAsync()).Single();
        Assert.AreEqual(switched ? "second@example.invalid" : Manual.EmailAddress, current.EmailAddress);
        Assert.AreEqual(account.CredentialHandle, current.CredentialHandle);
        var secret = await f.SecureStorage.RetrieveSecretAsync(current.CredentialHandle);
        if (fault == "keyring")
        {
            Assert.IsNull(secret);
            Assert.IsTrue(app.GetAccountStatus(account.Id).RequiresSignIn);
            f.SecureStorage.BeforeStore = null;
            Assert.IsNotNull(await app.ReauthorizeAccountAsync(account.Id));
            Assert.IsFalse(app.GetAccountStatus(account.Id).RequiresSignIn);
        }
        else Assert.IsTrue(secret == (switched ? "next" : "original"));
        if (fault == "draft") Assert.AreEqual("body", (await other.ListDraftsAsync(account.Id)).Single().BodyText);
        await using var reopened = await f.OpenAppAsync();
        f.OAuth.RefreshResult = new("access");
        await reopened.SyncNowAsync(account.Id);
        Assert.IsTrue(f.OAuth.LastRefreshRequest?.RefreshSecret == (switched ? "next" : "original"));
    }

    private sealed class LostSave : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed) return ValueTask.FromResult(result);
            Armed = false;
            throw new IOException("Lost the outcome after SQLite accepted the write.");
        }
    }

    [TestMethod]
    [DataRow("manual", "before")]
    [DataRow("manual", "after")]
    [DataRow("manual", "cancel")]
    [DataRow("manual", "rollback")]
    [DataRow("manual", "committed")]
    [DataRow("qq", "after")]
    [DataRow("qq", "cancel")]
    [DataRow("qq", "committed")]
    [DataRow("oauth", "before")]
    [DataRow("oauth", "after")]
    [DataRow("oauth", "cancel")]
    [DataRow("oauth", "rollback")]
    [DataRow("oauth", "committed")]
    public async Task Failed_creation_never_leaves_a_partial_binding_or_replays_on_next_save(string kind, string point)
    {
        using var f = new CoreAppFixture();
        using var stop = new CancellationTokenSource();
        f.OAuth.AuthorizeResult = Grant("initial");
        var save = new LostSave();
        await using var app = await f.OpenAppAsync(save);
        static Task Fail(string key, CancellationToken token) => throw new IOException("Keyring unavailable.");
        switch (point)
        {
            case "before": f.SecureStorage.BeforeStore = Fail; break;
            case "after": f.SecureStorage.AfterStore = Fail; break;
            case "cancel": f.SecureStorage.OnStored = stop.Cancel; break;
            case "rollback": RejectNewAccounts(f); break;
            case "committed": save.Armed = true; break;
            default: throw new ArgumentOutOfRangeException(nameof(point));
        }

        if (point == "rollback") await Assert.ThrowsAsync<DbUpdateException>(() => Add(app, kind));
        else if (point == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => Add(app, kind, stop.Token));
        else await Assert.ThrowsAsync<IOException>(() => Add(app, kind));

        await app.SetPreferenceAsync("unrelated", "yes");
        for (var round = 0; round < 2; round++)
        {
            await using var other = await f.OpenAppAsync();
            var accounts = await other.ListAccountsAsync();
            Assert.AreEqual("yes", await other.GetPreferenceAsync("unrelated"));
            if (point == "committed")
            {
                var account = accounts.Single();
                Assert.AreEqual(Manual.EmailAddress, account.EmailAddress);
                Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(account.CredentialHandle) == "initial");
                Assert.IsTrue(Directory.Exists(Path.Combine(f.AppDataDirectory, "accounts", account.Id.ToString("D"))));
                Assert.AreEqual(1, f.SecureStorage.StoredCount);
            }
            else
            {
                Assert.IsEmpty(accounts);
                Assert.AreEqual(0, f.SecureStorage.StoredCount);
            }
        }
    }

    private sealed class BusyRead : DbCommandInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"Accounts\"", StringComparison.Ordinal) && Started.TrySetResult())
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return result;
        }
    }

    [TestMethod]
    [DataRow("manual")]
    [DataRow("qq")]
    [DataRow("oauth")]
    public async Task Cancelling_creation_while_another_reader_owns_the_store_releases_the_new_credential(string kind)
    {
        using var f = new CoreAppFixture();
        f.OAuth.AuthorizeResult = Grant("initial");
        var busy = new BusyRead();
        await using var app = await f.OpenAppAsync(busy);
        var reading = app.ListAccountsAsync();
        try
        {
            await busy.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var stop = new CancellationTokenSource();
            var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.SecureStorage.OnStored = () => stored.TrySetResult();
            var adding = Add(app, kind, stop.Token);
            await stored.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(adding.IsCompleted);
            Assert.AreEqual(1, f.SecureStorage.StoredCount);
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => adding.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(0, f.SecureStorage.StoredCount);
        }
        finally
        {
            busy.Resume.TrySetResult();
            await reading;
        }
        await using var other = await f.OpenAppAsync();
        Assert.IsEmpty(await other.ListAccountsAsync());
    }

    [TestMethod]
    [DataRow("manual", "add")]
    [DataRow("qq", "add")]
    [DataRow("oauth", "add")]
    [DataRow("manual", "compensate")]
    [DataRow("qq", "compensate")]
    [DataRow("oauth", "compensate")]
    [DataRow("manual", "edit")]
    [DataRow("manual", "endpoint")]
    [DataRow("qq", "edit")]
    [DataRow("oauth", "authorize")]
    [DataRow("oauth", "rotate")]
    [DataRow("oauth", "reject")]
    [DataRow("manual", "remove")]
    [DataRow("qq", "remove")]
    [DataRow("oauth", "remove")]
    public async Task Another_account_can_read_and_write_while_the_keyring_is_waiting(string kind, string operation)
    {
        using var f = new CoreAppFixture();
        f.OAuth.AuthorizeResult = Grant("initial");
        f.OAuth.RefreshResult = new("access", "rotated");
        if (operation == "reject") f.OAuth.RefreshFailWith = new OAuthAuthenticationException("invalid_grant");
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "Shared", "sender@example.invalid",
            DateTimeOffset.UnixEpoch, true, "Cached by B"));
        await using var app = await f.OpenAppAsync();
        var b = (await app.AddManualAccountAsync(Manual with { EmailAddress = "b@example.invalid" })).Id;
        await app.SyncNowAsync(b);
        var cached = (await app.ListUnifiedInboxAsync()).Single();
        Assert.AreEqual(b, cached.AccountId);
        var id = operation is "add" or "compensate" ? Guid.Empty : (await Add(app, kind)).Id;
        if (operation == "compensate") RejectNewAccounts(f);
        if (operation == "authorize") f.OAuth.AuthorizeResult = Grant("new");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Pause(string key, CancellationToken ct)
        {
            waiting.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        if (operation is "remove" or "reject" or "compensate") f.SecureStorage.BeforeDelete = Pause;
        else f.SecureStorage.BeforeStore = Pause;

        Task pending = operation switch
        {
            "add" or "compensate" => Add(app, kind),
            "edit" when kind == "qq" => app.UpdateQqMailAccountAsync(id, new("A", Manual.EmailAddress, "new")),
            "edit" => app.UpdateManualAccountAsync(id, Manual with { Password = "new" }),
            "endpoint" => app.UpdateManualAccountAsync(id, Manual with { Password = "new", SmtpPort = 587 }),
            "authorize" => app.ReauthorizeAccountAsync(id),
            "rotate" or "reject" => app.SyncNowAsync(id),
            "remove" => app.RemoveAccountAsync(id),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Assert.AreEqual("Cached by B", await app.GetMessageBodyAsync(b, cached.Id, watchdog.Token));
            await app.SaveDraftAsync(b, new([], "B", "local edit"), cancellationToken: watchdog.Token);
            Assert.IsFalse(pending.IsCompleted);
            Assert.IsFalse(resume.Task.IsCompleted);
        }
        finally
        {
            resume.TrySetResult();
            if (operation == "compensate") await Assert.ThrowsAsync<DbUpdateException>(() => pending);
            else await pending;
        }

        await using var other = await f.OpenAppAsync();
        Assert.AreEqual("local edit", (await other.ListDraftsAsync(b)).Single().BodyText);
        var a = (await other.ListAccountsAsync()).SingleOrDefault(x => x.Id != b);
        if (operation is "remove" or "compensate") Assert.IsNull(a);
        else
        {
            Assert.IsNotNull(a);
            string? expected = operation switch { "add" => "initial", "reject" => null, "rotate" => "rotated", _ => "new" };
            Assert.IsTrue(expected == await f.SecureStorage.RetrieveSecretAsync(a.CredentialHandle));
        }
    }
}
