namespace Mailtide.Core;

/// <summary>The selection opens each source once and takes ownership of the returned stream.</summary>
public sealed record DraftAttachmentSource(string FileName, string ContentType, Func<CancellationToken, Task<Stream>> Open);

/// <summary>Keep one Draft reserved from the start of a picker through publication of the whole selection.</summary>
public sealed class DraftAttachmentSelection : IDisposable
{
    private readonly MailtideApp _app;
    private readonly Guid _accountId;
    private readonly Guid _draftId;
    private readonly FileStream _lease;
    private readonly Lock _gate = new();
    private bool _disposed;
    private bool _busy;

    internal DraftAttachmentSelection(MailtideApp app, Guid accountId, Guid draftId, FileStream lease)
    {
        _app = app;
        _accountId = accountId;
        _draftId = draftId;
        _lease = lease;
    }

    /// <summary>
    /// Failures and cancellation abort the group. If the original editor
    /// detaches, seal its list at the last fully read and confirmed file.
    /// The optional predicate runs on the reader thread outside all database locks.
    /// </summary>
    public async Task<IReadOnlyList<DraftAttachmentInfo>> AddAsync(IReadOnlyList<DraftAttachmentSource> files,
        Func<bool>? stillSelected = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_busy) throw new InvalidOperationException("Wait for the current attachment selection to finish.");
            _busy = true;
        }
        try
        {
            return await _app.AddSelectedAttachmentsAsync(_accountId, _draftId, files.ToArray(), stillSelected, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _busy = false;
                if (_disposed) _lease.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (!_busy) _lease.Dispose();
        }
    }
}
