using Mailtide.Core.Imap;

namespace Mailtide.Core.Store;

internal static class AttachmentBlob
{
    internal static string RelativePath(Guid accountId, Guid attachmentId) =>
        Path.Combine("accounts", accountId.ToString("D"), "blobs", attachmentId.ToString("D"));

    // Earlier stores persisted the creating OS's separator. Only accept the two
    // canonical forms for this Account. Never resolve a path supplied by a row directly.
    internal static bool TryParsePath(Guid accountId, string relativePath, out Guid attachmentId)
    {
        var normalized = relativePath.Replace('\\', '/');
        if (Guid.TryParseExact(Path.GetFileName(normalized), "D", out var id)
            && normalized == $"accounts/{accountId:D}/blobs/{id:D}"
            && (relativePath == normalized || !relativePath.Contains('/')))
        {
            attachmentId = id;
            return true;
        }
        attachmentId = default;
        return false;
    }

    internal static string ResolvePath(string appDataDirectory, Guid accountId, string relativePath) =>
        TryParsePath(accountId, relativePath, out var id)
            ? Path.Combine(appDataDirectory, RelativePath(accountId, id))
            : throw new InvalidDataException("Invalid attachment location.");

    internal static async Task<AttachmentRecord> StoreAsync(
        Guid accountId,
        Guid messageId,
        RemoteAttachment remote,
        string appDataDirectory,
        CancellationToken cancellationToken,
        Guid? allocatedId = null)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);

        var attachmentId = allocatedId ?? Guid.NewGuid();
        var blobRelativePath = RelativePath(accountId, attachmentId);
        var absolutePath = Path.Combine(appDataDirectory, blobRelativePath);
        bool wrote;
        try
        {
            wrote = await TryWriteAsync(remote, absolutePath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The caller cannot track this unique path for rollback until StoreAsync returns.
            if (File.Exists(absolutePath))
            {
                File.Delete(absolutePath);
            }
            throw;
        }
        return new AttachmentRecord
        {
            Id = attachmentId,
            AccountId = accountId,
            MessageId = messageId,
            FileName = remote.FileName,
            ContentType = remote.ContentType,
            BlobRelativePath = blobRelativePath,
            ContentId = remote.ContentId,
            ContentOmitted = !wrote,
        };
    }

    internal static void DeleteFiles(string appDataDirectory, IEnumerable<string> relativePaths)
    {
        foreach (var path in relativePaths)
        {
            var absolutePath = Path.Combine(appDataDirectory, path);
            if (File.Exists(absolutePath))
            {
                File.Delete(absolutePath);
            }
        }
    }

    internal static async Task<bool> TryWriteAsync(
        RemoteAttachment attachment,
        string absolutePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);

        if (ShouldOmitWithoutWriting(attachment))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(absolutePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (attachment.WriteContentAsync is not null)
        {
            var omitted = false;
            await using (var file = new FileStream(
                absolutePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.Asynchronous))
            {
                var bounded = new BoundedWriteStream(file, AttachmentBlobLimits.MaxDecodedBytes);
                try
                {
                    await attachment.WriteContentAsync(bounded, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsDecodeLimit(ex))
                {
                    omitted = true;
                }

                if (bounded.Exceeded)
                {
                    omitted = true;
                }
            }

            if (omitted && File.Exists(absolutePath))
            {
                File.Delete(absolutePath);
            }

            return !omitted;
        }

        await File.WriteAllBytesAsync(absolutePath, attachment.Content, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static bool ShouldOmitWithoutWriting(RemoteAttachment attachment)
    {
        if (attachment.ContentOmitted)
        {
            return true;
        }

        if (attachment.DeclaredDecodedBytes is long declared
            && AttachmentBlobLimits.ExceedsLimit(declared))
        {
            return true;
        }

        return attachment.WriteContentAsync is null
            && attachment.Content.LongLength > AttachmentBlobLimits.MaxDecodedBytes;
    }

    private static bool IsDecodeLimit(Exception exception) =>
        exception is AttachmentDecodeLimitException
        || exception.InnerException is AttachmentDecodeLimitException;

    private sealed class AttachmentDecodeLimitException : Exception;

    private sealed class BoundedWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private long _written;

        public BoundedWriteStream(Stream inner, long limit)
        {
            _inner = inner;
            _limit = limit;
        }

        public bool Exceeded { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _written;

        public override long Position
        {
            get => _written;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length == 0)
            {
                return;
            }

            if (Exceeded || _written + buffer.Length > _limit)
            {
                Exceeded = true;
                throw new AttachmentDecodeLimitException();
            }

            _inner.Write(buffer);
            _written += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            Span<byte> one = stackalloc byte[1];
            one[0] = value;
            Write(one);
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return ValueTask.CompletedTask;
            }

            if (Exceeded || _written + buffer.Length > _limit)
            {
                Exceeded = true;
                throw new AttachmentDecodeLimitException();
            }

            _written += buffer.Length;
            return _inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
