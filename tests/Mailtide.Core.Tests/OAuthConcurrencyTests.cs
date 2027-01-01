using Mailtide.Core.Auth;
using Mailtide.Core.Security;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class OAuthConcurrencyTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly OAuthTokenMetadata Metadata = new(
        OAuthProvider.Google, GoogleMailPreset.Authority, "synthetic");

    // Each instance has its own in-memory state, but shares the data directory
    // and OS credential store, like IDLE and sync in separate processes.
    private static AccountCredentialAuth Window(CoreAppFixture fixture, IOAuthClient client, ISecureStorage? storage = null)
    {
        Directory.CreateDirectory(fixture.AppDataDirectory);
        return new(client, storage ?? fixture.SecureStorage, fixture.AppDataDirectory);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task Late_IDLE_response_cannot_restore_a_removed_or_replaced_login(bool remove, bool rotate)
    {
        using var fixture = new CoreAppFixture();
        var initial = new OAuthAuthorizationResult("me@example.invalid", "first", Metadata);
        fixture.OAuth.AuthorizeResult = initial;
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddGoogleAccountAsync("Synthetic");
        var remote = new ControlledRefresh();
        var idle = Window(fixture, remote);
        var refresh = idle.GetAccessTokenAsync(Metadata, account.CredentialHandle, false, default);
        await remote.Started.Task.WaitAsync(Deadline);
        try
        {
            if (remove)
                await app.RemoveAccountAsync(account.Id).WaitAsync(Deadline);
            else
            {
                fixture.OAuth.AuthorizeResult = initial with { RefreshSecret = "replacement" };
                await app.ReauthorizeAccountAsync(account.Id).WaitAsync(Deadline);
            }
        }
        finally
        {
            remote.Response.TrySetResult(new("stale access", rotate ? "stale rotation" : null));
        }

        var access = await refresh.WaitAsync(Deadline);
        var current = await fixture.SecureStorage.RetrieveSecretAsync(account.CredentialHandle);
        Assert.IsTrue(current == (remove ? null : "replacement"));
        Assert.IsNull(access, "An obsolete IDLE operation must not sign in with the old access token.");
    }

    [TestMethod]
    public async Task Separate_windows_refresh_consecutively_and_read_the_latest_rotation()
    {
        using var fixture = new CoreAppFixture();
        var first = new ControlledRefresh();
        var second = new ControlledRefresh();
        var a = Window(fixture, first);
        var b = Window(fixture, second);
        await a.StoreRefreshSecretAsync("one", "first", default);
        var owner = a.GetAccessTokenAsync(Metadata, "one", true, default);
        await first.Started.Task.WaitAsync(Deadline);
        var waiting = b.GetAccessTokenAsync(Metadata, "one", true, default);
        second.Response.SetResult(new("access 2", "third"));
        first.Response.SetResult(new("access 1", "second"));
        await Task.WhenAll(owner, waiting).WaitAsync(Deadline);
        Assert.IsTrue((await second.Started.Task.WaitAsync(Deadline)).RefreshSecret == "second");
        Assert.IsTrue(await fixture.SecureStorage.RetrieveSecretAsync("one") == "third");
        Assert.IsTrue(await owner == "access 1" && await waiting == "access 2");
    }

    [TestMethod]
    public async Task Cancelling_a_waiting_window_does_not_issue_a_second_refresh_or_block_other_accounts()
    {
        using var fixture = new CoreAppFixture();
        var first = new ControlledRefresh();
        var second = new ControlledRefresh();
        var a = Window(fixture, first);
        var b = Window(fixture, second);
        await a.StoreRefreshSecretAsync("one", "first", default);
        await a.StoreRefreshSecretAsync("two", "independent", default);
        var owner = a.GetAccessTokenAsync(Metadata, "one", true, default);
        await first.Started.Task.WaitAsync(Deadline);
        try
        {
            using var stop = new CancellationTokenSource();
            var waiting = b.GetAccessTokenAsync(Metadata, "one", true, stop.Token);
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => waiting.WaitAsync(Deadline));
            Assert.IsFalse(second.Started.Task.IsCompleted);
            second.Response.SetResult(new("other"));
            Assert.IsTrue(await b.GetAccessTokenAsync(Metadata, "two", true, default).WaitAsync(Deadline) == "other");
        }
        finally
        {
            first.Response.SetResult(new("access 1", "second"));
            await owner.WaitAsync(Deadline);
        }
    }

    [TestMethod]
    public async Task Cancellation_after_a_successful_rotation_preserves_the_new_secret_before_returning()
    {
        using var fixture = new CoreAppFixture();
        using var stop = new CancellationTokenSource();
        var auth = Window(fixture, new CancellingRefresh(stop));
        await auth.StoreRefreshSecretAsync("one", "first", default);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            auth.GetAccessTokenAsync(Metadata, "one", true, stop.Token));
        Assert.IsTrue(await fixture.SecureStorage.RetrieveSecretAsync("one") == "rotated");
    }

    [TestMethod]
    public async Task A_rejected_refresh_cannot_delete_a_login_written_after_its_comparison()
    {
        using var fixture = new CoreAppFixture();
        var store = new BlockingDelete(fixture.SecureStorage);
        var remote = new ControlledRefresh();
        var old = Window(fixture, remote, store);
        var fresh = Window(fixture, fixture.OAuth, store);
        await old.StoreRefreshSecretAsync("one", "first", default);
        remote.Response.SetException(new OAuthAuthenticationException("rejected"));
        var rejected = old.GetAccessTokenAsync(Metadata, "one", true, default);
        await store.Started.Task.WaitAsync(Deadline);
        var replacement = fresh.StoreRefreshSecretAsync("one", "replacement", default);
        store.Release.SetResult();
        await Task.WhenAll(rejected, replacement).WaitAsync(Deadline);
        Assert.IsNull(await rejected);
        Assert.IsTrue(await fixture.SecureStorage.RetrieveSecretAsync("one") == "replacement");
    }

    private sealed class CancellingRefresh(CancellationTokenSource stop) : IOAuthClient
    {
        public Task<OAuthAuthorizationResult> AuthorizeAsync(OAuthAuthorizeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OAuthAccessTokenResult> RefreshAsync(OAuthRefreshRequest request, CancellationToken cancellationToken)
        {
            stop.Cancel();
            return Task.FromResult(new OAuthAccessTokenResult("access", "rotated"));
        }
    }

    private sealed class ControlledRefresh : IOAuthClient
    {
        public TaskCompletionSource<OAuthRefreshRequest> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<OAuthAccessTokenResult> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<OAuthAuthorizationResult> AuthorizeAsync(OAuthAuthorizeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OAuthAccessTokenResult> RefreshAsync(OAuthRefreshRequest request, CancellationToken cancellationToken)
        {
            Started.SetResult(request);
            return Response.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class BlockingDelete(ISecureStorage inner) : ISecureStorage
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StoreSecretAsync(string key, string secret, CancellationToken cancellationToken) =>
            inner.StoreSecretAsync(key, secret, cancellationToken);

        public Task<string?> RetrieveSecretAsync(string key, CancellationToken cancellationToken) =>
            inner.RetrieveSecretAsync(key, cancellationToken);

        public async Task DeleteSecretAsync(string key, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(Deadline, cancellationToken);
            await inner.DeleteSecretAsync(key, cancellationToken);
        }
    }
}
