using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ImapSessionPoolDisposeTests
{
    [TestMethod]
    public async Task Client_shutdown_does_not_wait_for_a_silent_logout_peer()
    {
        await using var server = LoopbackImapServer.Start([]);
        server.ReleaseLogout = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync("127.0.0.1", server.Port, "alice@example.com", "s3cret-password");
        var closing = client.DisposeAsync().AsTask();
        try
        {
            await server.LogoutReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            server.ReleaseLogout.TrySetResult();
            await closing;
        }
    }

    [TestMethod]
    public async Task All_sessions_begin_shutdown_before_waiting_for_one_to_finish()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var pool = new ImapSessionPool(new HangImapFactory(async () =>
        {
            if (Interlocked.Increment(ref count) == 6) started.TrySetResult();
            await release.Task;
        }));
        for (var i = 0; i < 3; ++i)
        {
            await pool.UseCommandAsync("127.0.0.1", 143, $"{i}@example.invalid", "stub",
                _ => Task.CompletedTask, CancellationToken.None);
            await pool.UseIdleAsync("127.0.0.1", 143, $"{i}@example.invalid", "stub",
                _ => Task.CompletedTask, CancellationToken.None);
        }

        var closing = pool.DisposeAsync().AsTask();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(closing.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await closing;
        }
        Assert.AreEqual(6, count);
    }

    [TestMethod]
    public async Task Late_completion_after_shutdown_releases_the_session_once_and_rejects_new_work()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var pool = new ImapSessionPool(new HangImapFactory(() =>
        {
            Interlocked.Increment(ref count);
            dropped.TrySetResult();
            return Task.CompletedTask;
        }));
        var idle = pool.UseIdleAsync("127.0.0.1", 143, "late@example.invalid", "stub", async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = pool.UseIdleAsync("127.0.0.1", 143, "late@example.invalid", "stub",
            _ => throw new AssertFailedException("Queued work ran during shutdown."), CancellationToken.None);
        try
        {
            var closing = pool.DisposeAsync().AsTask();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
            await Task.WhenAll(closing, pool.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(dropped.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await idle;
        }
        await dropped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, count);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            pool.UseIdleAsync("127.0.0.1", 143, "late@example.invalid", "stub",
                _ => Task.CompletedTask, CancellationToken.None));
    }

    [TestMethod]
    public async Task DisposeAsync_does_not_wait_forever_for_an_in_flight_Idle()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ImapSessionPool(new HangImapFactory());
        var idle = pool.UseIdleAsync(
            "127.0.0.1",
            143,
            "alice@example.com",
            "secret",
            async client =>
            {
                started.TrySetResult();
                await client.WaitForMailboxChangeAsync("INBOX").ConfigureAwait(false);
            },
            CancellationToken.None);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var dispose = pool.DisposeAsync().AsTask();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(dispose.IsCompleted);
        _ = idle;
    }

    private sealed class HangImapFactory(Func<Task>? onDispose = null) : IImapClientFactory
    {
        public IImapClient Create() => new HangImapClient(onDispose);
    }

    private sealed class HangImapClient(Func<Task>? onDispose) : IImapClient
    {
        public Task ConnectAndAuthenticateAsync(
            string host,
            int port,
            string username,
            string password,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<RemoteMailbox>> ListMailboxesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteMailbox>>([]);

        public Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteMessage>>([]);

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
            string mailboxPath,
            IReadOnlyList<string> remoteIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteMessage>>([]);

        public Task SetSeenAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetUnseenAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetFlaggedAsync(
            string mailboxPath,
            string remoteId,
            bool flagged,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task WaitForMailboxChangeAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default) =>
            Task.Delay(Timeout.Infinite, CancellationToken.None);

        public Task<string?> MoveAsync(
            string sourceMailboxPath,
            string destinationMailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string> CopyAsync(
            string sourceMailboxPath,
            string destinationMailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(remoteId);

        public Task<string> CreateMailboxAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(name);

        public Task<string> RenameMailboxAsync(
            string mailboxPath,
            string newName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(newName);

        public Task DeleteMailboxAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ExpungeAllAsync(
            string mailboxPath,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ExpungeAsync(
            string mailboxPath,
            string remoteId,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => onDispose is null ? ValueTask.CompletedTask : new(onDispose());
    }
}
