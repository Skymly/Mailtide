using Mailtide.Core.Auth;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class OAuthBindingTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly OAuthAuthorizationResult First = new("first@example.invalid", "initial",
        new OAuthTokenMetadata(OAuthProvider.Google, GoogleMailPreset.Authority, "synthetic"));

    [TestMethod]
    [DataRow("same")]
    [DataRow("different")]
    [DataRow("remove")]
    [DataRow("cancel")]
    public async Task A_late_authorization_cannot_replace_a_newer_decision(string action)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        await using var other = await f.OpenAppAsync();
        f.OAuth.AuthorizeResult = First;
        var account = await app.AddGoogleAccountAsync("A");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<OAuthAuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        f.OAuth.Authorize = _ =>
        {
            entered.TrySetResult();
            return reply.Task.WaitAsync(Limit);
        };
        var old = app.ReauthorizeAccountAsync(account.Id, stop.Token);
        var chosen = First with
        {
            RefreshSecret = "new",
            EmailAddress = action == "different" ? "second@example.invalid" : First.EmailAddress,
        };
        try
        {
            await entered.Task.WaitAsync(Limit);
            f.OAuth.Authorize = null;
            f.OAuth.AuthorizeResult = chosen;
            if (action == "remove") await other.RemoveAccountAsync(account.Id).WaitAsync(Limit);
            else if (action == "cancel") stop.Cancel();
            else Assert.IsNotNull(await other.ReauthorizeAccountAsync(account.Id).WaitAsync(Limit));
        }
        finally { reply.TrySetResult(First with { RefreshSecret = "late" }); }

        if (action == "remove") Assert.IsNull(await old.WaitAsync(Limit));
        else if (action == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => old.WaitAsync(Limit));
        else await Assert.ThrowsAsync<InvalidOperationException>(() => old.WaitAsync(Limit));
        await using var reopened = await f.OpenAppAsync();
        if (action == "remove")
        {
            Assert.IsEmpty(await reopened.ListAccountsAsync());
            Assert.AreEqual(0, f.SecureStorage.StoredCount);
            return;
        }
        var current = (await reopened.ListAccountsAsync()).Single();
        Assert.AreEqual(chosen.EmailAddress, current.EmailAddress);
        Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(current.CredentialHandle) ==
            (action == "cancel" ? First.RefreshSecret : chosen.RefreshSecret));
    }

    [TestMethod]
    [DataRow("provider")]
    [DataRow("authority")]
    [DataRow("empty-client")]
    public async Task A_mismatched_grant_cannot_rebind_the_original_account(string invalid)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        f.OAuth.AuthorizeResult = First;
        var account = await app.AddGoogleAccountAsync("A");
        var metadata = invalid switch
        {
            "provider" => First.Metadata with { Provider = OAuthProvider.MicrosoftConsumer },
            "authority" => First.Metadata with { Authority = "https://unrelated.invalid" },
            _ => First.Metadata with { ClientId = " " },
        };
        f.OAuth.AuthorizeResult = First with { RefreshSecret = "invalid", Metadata = metadata };
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.ReauthorizeAccountAsync(account.Id));
        Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(account.CredentialHandle) == First.RefreshSecret);
        Assert.AreEqual(account, (await app.ListAccountsAsync()).Single());
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.AddGoogleAccountAsync("B"));
        Assert.AreEqual(1, f.SecureStorage.StoredCount);
    }

    [TestMethod]
    [DataRow("rejected")]
    [DataRow("rotated")]
    [DataRow("unchanged")]
    public async Task A_new_grant_with_an_identical_secret_still_supersedes_an_inflight_exchange(string result)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        f.OAuth.AuthorizeResult = First;
        var account = await app.AddGoogleAccountAsync("A");
        var idle = new AccountCredentialAuth(f.OAuth, f.SecureStorage, f.AppDataDirectory);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.OAuth.BlockRefreshUntil = paused;
        if (result == "rejected") f.OAuth.RefreshFailWith = new OAuthAuthenticationException("invalid_grant");
        else f.OAuth.RefreshResult = new("expired access", result == "rotated" ? "late" : null);
        var late = idle.GetAccessTokenAsync(First.Metadata, account.CredentialHandle, true, default);
        try
        {
            Assert.AreEqual(1, f.OAuth.RefreshCallCount);
            Assert.IsFalse(late.IsCompleted);
            Assert.IsNotNull(await app.ReauthorizeAccountAsync(account.Id).WaitAsync(Limit));
        }
        finally { paused.TrySetResult(); }
        Assert.IsNull(await late.WaitAsync(Limit));
        Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(account.CredentialHandle) == First.RefreshSecret);
    }

    [TestMethod]
    public async Task A_failed_login_switch_keeps_the_secret_for_the_durable_login()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        f.OAuth.AuthorizeResult = First;
        var account = await app.AddGoogleAccountAsync("A");
        using (var db = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db")))
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER refuse BEFORE UPDATE OF EmailAddress ON Accounts
                BEGIN SELECT RAISE(ABORT, 'injected login failure'); END
                """;
            command.ExecuteNonQuery();
        }
        f.OAuth.AuthorizeResult = First with { EmailAddress = "second@example.invalid", RefreshSecret = "other" };
        await Assert.ThrowsAsync<DbUpdateException>(() => app.ReauthorizeAccountAsync(account.Id));
        await app.SetPreferenceAsync("unrelated", "saved");
        await using var again = await f.OpenAppAsync();
        Assert.AreEqual(account, (await again.ListAccountsAsync()).Single());
        Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(account.CredentialHandle) == First.RefreshSecret);
    }

    [TestMethod]
    public async Task A_replacement_client_id_and_its_secret_are_published_together()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        f.OAuth.AuthorizeResult = First;
        var account = await app.AddGoogleAccountAsync("A");
        var metadata = First.Metadata with { ClientId = "updated-client" };
        f.OAuth.AuthorizeResult = First with { RefreshSecret = "replacement", Metadata = metadata };
        Assert.IsNotNull(await app.ReauthorizeAccountAsync(account.Id));
        await using var other = await f.OpenAppAsync();
        f.OAuth.RefreshResult = new("access");
        await other.SyncNowAsync(account.Id);
        Assert.AreEqual(metadata, f.OAuth.LastRefreshRequest?.Metadata);
        Assert.IsTrue(f.OAuth.LastRefreshRequest?.RefreshSecret == "replacement");
        Assert.AreEqual(1, f.SecureStorage.StoredCount);
    }

    [TestMethod]
    public async Task A_malformed_refresh_is_not_positive_evidence_of_revocation()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        f.OAuth.AuthorizeResult = First;
        f.OAuth.RefreshResult = new(" ", null);
        var account = await app.AddGoogleAccountAsync("A");
        await app.SyncNowAsync(account.Id);
        Assert.IsNull(f.Imap.LastPassword);
        Assert.IsTrue(await f.SecureStorage.RetrieveSecretAsync(account.CredentialHandle) == First.RefreshSecret);
    }
}
