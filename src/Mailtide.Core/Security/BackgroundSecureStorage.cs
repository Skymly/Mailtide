namespace Mailtide.Core.Security;

/// <summary>
/// Host keyrings can block inside a native call before they even return a Task.
/// Always yield the caller's thread. Once started, keep awaiting the actual
/// operation so cancellation cannot race a write with its compensation.
/// </summary>
internal sealed class BackgroundSecureStorage(ISecureStorage storage) : ISecureStorage
{
    public Task StoreSecretAsync(string key, string secret, CancellationToken cancellationToken = default) =>
        Task.Run(() => storage.StoreSecretAsync(key, secret, cancellationToken), cancellationToken);

    public Task<string?> RetrieveSecretAsync(string key, CancellationToken cancellationToken = default) =>
        Task.Run(() => storage.RetrieveSecretAsync(key, cancellationToken), cancellationToken);

    public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default) =>
        Task.Run(() => storage.DeleteSecretAsync(key, cancellationToken), cancellationToken);
}
