using System.Data.Common;
using System.Security.Cryptography;
using Mailtide.Core.Outbox;
using Mailtide.Core.Smtp;
using Mailtide.Core.Store;
using Mailtide.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace Mailtide.Core;

public sealed partial class MailtideApp
{
    public async Task<IReadOnlyList<OutboxItemInfo>> ListOutboxAsync(
        Guid accountId, CancellationToken cancellationToken = default)
    {
        var rows = await LoadOutboxAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (rows.Any(item => item.State == OutboxItemState.Sending))
        {
            // Only the exclusive owner can declare a submission abandoned. A second
            // window must never offer a resend while the first is still in SubmitAsync.
            using var lease = TryAcquireSmtpLease(accountId);
            if (lease is not null)
            {
                await RecoverInterruptedAsync(rows.Where(OutboxStateMachine.HasValidHistory)).ConfigureAwait(false);
                rows = await LoadOutboxAsync(accountId, cancellationToken).ConfigureAwait(false);
            }
        }
        return rows.OrderByDescending(o => o.UpdatedAt).ThenBy(o => o.Subject)
            .Select(ToOutboxItemInfo).ToList();
    }

    private async Task RecoverInterruptedAsync(IEnumerable<OutboxItemRecord> rows)
    {
        foreach (var item in rows.Where(i => i.State == OutboxItemState.Sending))
            await RecordAttemptAsync(item, OutboxAttemptKind.Unconfirmed, OutboxStateMachine.UnconfirmedError)
                .ConfigureAwait(false);
    }

    public async Task SendNowAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var workGate = AccountWorkGate(accountId);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        cancellationToken = lifetime.Token;
        await workGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Bind endpoint, credential and queue under the same Account lease.
            // An editor in another window must not swap the server between reads.
            using var lease = TryAcquireSmtpLease(accountId);
            if (lease is null)
                return;

            var account = await WithOutboxStoreAsync(() => RequireAccountAsync(accountId, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            var items = await LoadOutboxAsync(accountId, cancellationToken).ConfigureAwait(false);
            items.RemoveAll(item => !OutboxStateMachine.HasValidHistory(item));
            if (items.Count == 0)
                return;

            await RecoverInterruptedAsync(items).ConfigureAwait(false);
            foreach (var accepted in items.Where(i => i.State == OutboxItemState.Accepted))
                await CleanAcceptedAsync(accepted).ConfigureAwait(false);

            var queued = items.Where(i => i.State == OutboxItemState.Queued).OrderBy(i => i.UpdatedAt).ToList();
            if (queued.Count > 0)
                await SendQueuedAsync(account, queued, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            workGate.Release();
        }
    }

    private async Task SendQueuedAsync(AccountRecord account, List<OutboxItemRecord> queued, CancellationToken token)
    {
        string? secret;
        try
        {
            var stored = await _auth.RetrieveCredentialSecretAsync(account.CredentialHandle, token).ConfigureAwait(false);
            secret = stored is null ? null : await ResolveProtocolSecretAsync(
                account.CredentialKind,
                account.CredentialKind == CredentialKind.OAuth ? RequireOAuthMetadata(account) : null,
                stored, account.CredentialHandle, invalidateOnAuthFailure: true, token).ConfigureAwait(false);
            if (secret is null)
                throw new SmtpAuthenticationException();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            foreach (var item in queued)
                await RecordAttemptAsync(item, OutboxAttemptKind.Failed, MapSendFailure(ex)).ConfigureAwait(false);
            return;
        }

        ISmtpClient? client = null;
        try
        {
            foreach (var item in queued)
            {
                token.ThrowIfCancellationRequested();
                var attachments = await WithOutboxStoreAsync(() => _outbox.AttachmentsAsync(item, token), token)
                    .ConfigureAwait(false);
                var legacy = attachments.Where(a => a.ContentSha256 is null).ToArray();
                OutboundMessage message;
                try
                {
                    message = await PrepareMessageAsync(account.EmailAddress, item, attachments, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                    or ArgumentException or NotSupportedException)
                {
                    await RecordAttemptAsync(item, OutboxAttemptKind.Failed, OutboxStateMachine.AttachmentError)
                        .ConfigureAwait(false);
                    continue;
                }

                if (client is null)
                {
                    try
                    {
                        client = _smtpClientFactory.Create();
                        if (account.CredentialKind == CredentialKind.OAuth)
                            await client.ConnectWithOAuthAsync(account.SmtpHost, account.SmtpPort,
                                account.EmailAddress, secret, token).ConfigureAwait(false);
                        else
                            await client.ConnectAndAuthenticateAsync(account.SmtpHost, account.SmtpPort,
                                account.EmailAddress, secret, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        foreach (var pending in queued.Where(i => i.State == OutboxItemState.Queued))
                            await RecordAttemptAsync(pending, OutboxAttemptKind.Failed, MapSendFailure(ex)).ConfigureAwait(false);
                        return;
                    }
                }

                // A discard may have won while we read files or authenticated.
                if (!await WithOutboxStoreAsync(() => _outbox.BeginSubmissionAsync(item, legacy, token), token)
                    .ConfigureAwait(false))
                    continue;

                if (token.IsCancellationRequested)
                {
                    await RecordAttemptAsync(item, OutboxAttemptKind.Requeued).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }

                try
                {
                    await client.SubmitAsync(message, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Cancellation or a dead connection after DATA can hide a 250.
                    // Only explicit rejection / local construction failure is retryable.
                    if (ex is SmtpProtocolException or SmtpAuthenticationException)
                        await RecordAttemptAsync(item, OutboxAttemptKind.Failed, MapSendFailure(ex)).ConfigureAwait(false);
                    else
                        await RecordAttemptAsync(item, OutboxAttemptKind.Unconfirmed, OutboxStateMachine.UnconfirmedError)
                            .ConfigureAwait(false);
                    if (ex is OperationCanceledException && token.IsCancellationRequested)
                        throw;
                    await client.DisposeAsync().ConfigureAwait(false);
                    client = null;
                    continue;
                }

                // Never let caller cancellation, a subsequent DB failure, or a locked
                // blob turn an acknowledged submission back into a retryable one.
                if (await RecordAttemptAsync(item, OutboxAttemptKind.Accepted).ConfigureAwait(false))
                    await CleanAcceptedAsync(item).ConfigureAwait(false);
            }
        }
        finally
        {
            if (client is not null)
                await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<OutboundMessage> PrepareMessageAsync(
        string sender, OutboxItemRecord item, List<OutboxAttachmentRecord> attachments, CancellationToken token)
    {
        if (item.AttachmentCount != attachments.Count)
            throw new InvalidDataException("Attachment count does not match.");

        var parts = new List<OutboundAttachment>(attachments.Count);
        foreach (var attachment in attachments)
        {
            var bytes = await File.ReadAllBytesAsync(OutboxBlobPath(attachment), token).ConfigureAwait(false);
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            if (attachment.ContentSha256 is { } expected && expected != digest)
                throw new InvalidDataException("Attachment checksum does not match.");
            attachment.ContentSha256 = digest;
            parts.Add(new OutboundAttachment(attachment.FileName, attachment.ContentType, bytes)
            {
                ContentId = attachment.ContentId,
            });
        }

        return new OutboundMessage(sender, PackedStringList.Decode(item.ToAddresses), item.Subject, item.BodyText)
        {
            CcAddresses = PackedStringList.Decode(item.CcAddresses),
            BccAddresses = PackedStringList.Decode(item.BccAddresses),
            InReplyTo = item.InReplyTo,
            References = PackedStringList.Decode(item.ReferencesJson),
            Attachments = parts,
            BodyHtml = item.BodyHtml,
        };
    }

    private string OutboxBlobPath(OutboxAttachmentRecord attachment) =>
        StoredBlobPath(attachment.AccountId, attachment.BlobRelativePath);

    private async Task CleanAcceptedAsync(OutboxItemRecord item)
    {
        try
        {
            await RemoveOutboxAndFilesAsync(item, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidDataException)
        {
            // Accepted is durable and visible in the inspector. Retry cleanup only.
        }
    }

    private async Task<bool> RemoveOutboxAndFilesAsync(OutboxItemRecord item, CancellationToken ct)
    {
        // A rollback must leave Accepted bytes readable. Persist retirement
        // candidates before commit, then release only unreferenced files.
        bool removed = false;
        var journal = new SyncBlobJournal(_appDataDirectory, item.AccountId);
        await journal.CommitAsync(_db, _dbGate, async files =>
        {
            var attachments = await _outbox.AttachmentsAsync(item, ct).ConfigureAwait(false);
            removed = await _outbox.RemoveInTransactionAsync(item, attachments.Count, ct).ConfigureAwait(false);
            if (removed) files.Retire(attachments.Select(a => a.BlobRelativePath));
        }, ct).ConfigureAwait(false);
        return removed;
    }

    public Task RetryOutboxItemAsync(Guid accountId, Guid outboxItemId, CancellationToken cancellationToken = default) =>
        RetryOutboxItemAsync(accountId, outboxItemId, null, cancellationToken);

    public Task RetryOutboxItemAsync(OutboxItemInfo inspected, CancellationToken cancellationToken = default) =>
        RetryOutboxItemAsync(inspected.AccountId, inspected.Id, inspected, cancellationToken);

    private async Task RetryOutboxItemAsync(Guid accountId, Guid id, OutboxItemInfo? inspected, CancellationToken ct)
    {
        var item = await RequireOutboxItemAsync(accountId, id, ct).ConfigureAwait(false);
        if (item.State != OutboxItemState.Failed || inspected is not null && !IsCurrentAttempt(item, inspected)
            || !await RecordAttemptAsync(item, OutboxAttemptKind.Requeued, token: ct).ConfigureAwait(false))
            throw new InvalidOperationException("Only a current failed attempt can be retried. Refresh the Outbox.");
    }

    public Task<int> RetryFailedOutboxAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        RetryFailuresAsync(accountId, null, cancellationToken);

    public Task<int> RetryInspectedFailuresAsync(Guid accountId, IReadOnlyList<OutboxItemInfo> inspected,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inspected);
        var eligible = inspected.Where(o => o.AccountId == accountId && o.State == OutboxItemState.Failed)
            .DistinctBy(o => o.Id).ToDictionary(o => o.Id);
        return RetryFailuresAsync(accountId, eligible, cancellationToken);
    }

    private async Task<int> RetryFailuresAsync(Guid accountId,
        Dictionary<Guid, OutboxItemInfo>? inspected, CancellationToken ct)
    {
        var items = await LoadOutboxAsync(accountId, ct).ConfigureAwait(false);
        int count = 0;
        foreach (var item in items.Where(o => o.State == OutboxItemState.Failed && OutboxStateMachine.HasValidHistory(o)))
        {
            if (inspected is not null && (!inspected.TryGetValue(item.Id, out var row) || !IsCurrentAttempt(item, row)))
                continue;
            if (await RecordAttemptAsync(item, OutboxAttemptKind.Requeued, token: ct).ConfigureAwait(false)) count++;
        }
        return count;
    }

    public Task<Guid> EditFailedOutboxItemAsync(
        Guid accountId, Guid outboxItemId, CancellationToken cancellationToken = default) =>
        EditFailedOutboxItemAsync(accountId, outboxItemId, null, cancellationToken);

    public Task<Guid> EditFailedOutboxItemAsync(OutboxItemInfo inspected, CancellationToken cancellationToken = default) =>
        EditFailedOutboxItemAsync(inspected.AccountId, inspected.Id, inspected, cancellationToken);

    private async Task<Guid> EditFailedOutboxItemAsync(Guid accountId, Guid id, OutboxItemInfo? inspected, CancellationToken ct)
    {
        var item = await RequireOutboxItemAsync(accountId, id, ct).ConfigureAwait(false);
        if (inspected is not null && !IsCurrentAttempt(item, inspected))
            throw new InvalidOperationException("Outbox item changed. Refresh before editing.");
        return await WithOutboxStoreAsync(() => _outbox.RestoreDraftAsync(item, ct), ct).ConfigureAwait(false);
    }

    public async Task ResolveOutboxItemAsync(
        OutboxItemInfo inspected, OutboxResolution resolution, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inspected);
        var item = await RequireOutboxItemAsync(inspected.AccountId, inspected.Id, cancellationToken).ConfigureAwait(false);
        var attempt = resolution switch
        {
            OutboxResolution.ConfirmReceived => OutboxAttemptKind.ConfirmedByUser,
            OutboxResolution.RequeueAfterChecking => OutboxAttemptKind.RequeuedByUser,
            _ => throw new ArgumentOutOfRangeException(nameof(resolution)),
        };
        if (inspected.State != OutboxItemState.Unconfirmed || !IsCurrentAttempt(item, inspected)
            || !await RecordAttemptAsync(item, attempt, token: cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("This attempt changed. Refresh and check its result again.");
        if (item.State == OutboxItemState.Accepted)
            await CleanAcceptedAsync(item).ConfigureAwait(false);
    }

    private static bool IsCurrentAttempt(OutboxItemRecord item, OutboxItemInfo inspected) =>
        item.AccountId == inspected.AccountId && item.Id == inspected.Id
        && item.State == inspected.State && item.UpdatedAt == inspected.UpdatedAt
        && item.ErrorMessage == inspected.ErrorMessage && item.Subject == inspected.Subject
        && item.BodyText == inspected.BodyText && (item.AttachmentCount ?? 0) == inspected.AttachmentCount
        && PackedStringList.Decode(item.ToAddresses).SequenceEqual(inspected.ToAddresses)
        && PackedStringList.Decode(item.CcAddresses).SequenceEqual(inspected.CcAddresses)
        && PackedStringList.Decode(item.BccAddresses).SequenceEqual(inspected.BccAddresses)
        && !inspected.HistoryDamaged
        && OutboxAttemptLog.Read(item.AttemptsJson, item.State) is { } history
        && history.SequenceEqual(inspected.Attempts);

    public Task DiscardOutboxItemAsync(Guid accountId, Guid outboxItemId, CancellationToken cancellationToken = default) =>
        DiscardOutboxItemAsync(accountId, outboxItemId, null, cancellationToken);

    public Task DiscardOutboxItemAsync(OutboxItemInfo inspected, CancellationToken cancellationToken = default) =>
        DiscardOutboxItemAsync(inspected.AccountId, inspected.Id, inspected, cancellationToken);

    private async Task DiscardOutboxItemAsync(Guid accountId, Guid outboxItemId, OutboxItemInfo? inspected,
        CancellationToken cancellationToken)
    {
        var item = await FindOutboxItemAsync(accountId, outboxItemId, cancellationToken).ConfigureAwait(false);
        if (item is null)
            return;
        if (!OutboxStateMachine.HasValidHistory(item))
            throw new InvalidOperationException(OutboxStateMachine.HistoryError);
        if (inspected is not null && !IsCurrentAttempt(item, inspected))
            throw new InvalidOperationException("Outbox item changed. Check the current attempt before discarding.");
        if (item.State == OutboxItemState.Accepted)
        {
            await CleanAcceptedAsync(item).ConfigureAwait(false);
            return;
        }
        if (!await RemoveOutboxAndFilesAsync(item, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Outbox item changed. Check the result before discarding.");
    }

    private Task<List<OutboxItemRecord>> LoadOutboxAsync(Guid accountId, CancellationToken token) =>
        WithOutboxStoreAsync(() => _db.OutboxItems.AsNoTracking().Where(o => o.AccountId == accountId).ToListAsync(token), token);

    private Task<OutboxItemRecord?> FindOutboxItemAsync(Guid accountId, Guid id, CancellationToken token) =>
        WithOutboxStoreAsync(() => _db.OutboxItems.AsNoTracking()
            .SingleOrDefaultAsync(o => o.AccountId == accountId && o.Id == id, token), token);

    private async Task<OutboxItemRecord> RequireOutboxItemAsync(Guid accountId, Guid id, CancellationToken token) =>
        await FindOutboxItemAsync(accountId, id, token).ConfigureAwait(false)
        ?? throw new InvalidOperationException("Outbox item no longer exists.");

    private Task<bool> RecordAttemptAsync(
        OutboxItemRecord item, OutboxAttemptKind attempt, string? error = null, CancellationToken token = default) =>
        WithOutboxStoreAsync(() => _outbox.TransitionAsync(item, attempt, error, token), token);

    private async Task<T> WithOutboxStoreAsync<T>(Func<Task<T>> action, CancellationToken token = default)
    {
        await _dbGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }
}
