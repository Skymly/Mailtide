using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Mailtide.Core.Imap;

/// <summary>
/// Creates MailKitLite-backed IMAP protocol clients.
/// </summary>
public sealed class MailKitImapClientFactory : IImapClientFactory
{
    public IImapClient Create() => new MailKitImapClient();
}

internal sealed partial class MailKitImapClient : IImapClient
{
    private ImapClient? _client;

    public Task ConnectAndAuthenticateAsync(string host, int port, string username, string password,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(host, port, username, password, CredentialKind.Password, cancellationToken);

    public Task ConnectWithOAuthAsync(string host, int port, string username, string accessToken,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(host, port, username, accessToken, CredentialKind.OAuth, cancellationToken);

    private async Task ConnectAsync(string host, int port, string username, string secret,
        CredentialKind kind, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(secret);

        _client?.Dispose();
        _client = new ImapClient(new StoreResponse());

        try
        {
            await _client
                .ConnectAsync(host, port, MailTls.SocketOptions(host, port), cancellationToken)
                .ConfigureAwait(false);
            await MailAuthentication.AuthenticateAsync(_client, kind, username, secret, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            await DisposeClientAsync().ConfigureAwait(false);
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException)
        {
            await DisposeClientAsync().ConfigureAwait(false);
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public Task<IReadOnlyList<RemoteMailbox>> ListMailboxesAsync(CancellationToken cancellationToken = default) =>
        ListMailboxesCoreAsync(null, cancellationToken);

    public async Task<RemoteMailbox> RequireMailboxIdentityAsync(
        string path, uint? expected, CancellationToken cancellationToken)
    {
        // Refresh LIST attributes for role checks, but STATUS only the target.
        var current = (await ListMailboxesCoreAsync(path, cancellationToken).ConfigureAwait(false)).SingleOrDefault();
        if (current is null || (expected.HasValue && current.UidValidity != expected))
            throw new ImapProtocolException("Mailbox identity changed. Sync before retrying.");
        return current;
    }

    public async Task RequireRolesAsync(IReadOnlyList<(string Path, MailboxRole? Role)> expected, CancellationToken ct)
    {
        await ListMailboxesCoreAsync(null, ct, expected).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RemoteMailbox>> ListMailboxesCoreAsync(
        string? onlyPath, CancellationToken cancellationToken,
        IReadOnlyList<(string Path, MailboxRole? Role)>? roles = null)
    {
        var client = EnsureAuthenticated();

        try
        {
            var folders = new Dictionary<string, IMailFolder>(StringComparer.Ordinal);

            void Add(IMailFolder folder)
            {
                if (onlyPath is null || folder.FullName == onlyPath)
                    folders[folder.FullName] = folder;
            }

            Add(client.Inbox);

            foreach (var ns in client.PersonalNamespaces)
            {
                foreach (var folder in await client
                             .GetFoldersAsync(ns, StatusItems.None, subscribedOnly: false, cancellationToken)
                             .ConfigureAwait(false))
                {
                    Add(folder);
                }
            }

            if (roles != null)
            {
                foreach (var (path, role) in roles)
                    if (!folders.TryGetValue(path, out var folder)
                        || (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0
                        || MapRole(folder.Attributes, folder.Name) != role)
                        throw new ImapProtocolException("Mailbox role changed. Sync before retrying.");
                return [];
            }

            var available = new List<RemoteMailbox>();
            foreach (var folder in folders.Values)
            {
                if ((folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
                    continue;

                // STATUS on the selected folder can return stale cached information.
                if (folder.IsOpen)
                    await folder.CloseAsync(expunge: false, cancellationToken).ConfigureAwait(false);
                // A failed STATUS must not silently reuse a cached epoch from a pooled session.
                await folder.StatusAsync(StatusItems.UidValidity, cancellationToken).ConfigureAwait(false);
                if (folder.UidValidity == 0)
                    throw new ImapProtocolException("UIDVALIDITY unavailable.");
                available.Add(new RemoteMailbox(folder.Name, folder.FullName, MapRole(folder.Attributes, folder.Name))
                    { UidValidity = folder.UidValidity });
            }

            return available
                .OrderBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        var client = EnsureAuthenticated();

        try
        {
            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);

            if (folder.Count == 0)
            {
                return [];
            }

            var summaries = await folder
                .FetchAsync(
                    0,
                    -1,
                    MessageSummaryItems.UniqueId
                    | MessageSummaryItems.Flags
                    | MessageSummaryItems.InternalDate
                    | MessageSummaryItems.Size,
                    cancellationToken)
                .ConfigureAwait(false);

            var messages = new List<RemoteMessage>(summaries.Count);
            foreach (var summary in summaries)
            {
                var mime = await folder.GetMessageAsync(summary.UniqueId, cancellationToken)
                    .ConfigureAwait(false);

                var remote = new RemoteMessage(
                    RemoteId: summary.UniqueId.Id.ToString(),
                    Subject: mime.Subject ?? string.Empty,
                    FromAddress: FormatMailbox(mime.From.Mailboxes.FirstOrDefault()),
                    ReceivedAt: summary.InternalDate ?? mime.Date,
                    IsRead: summary.Flags?.HasFlag(MessageFlags.Seen) == true,
                    BodyText: ExtractBodyText(mime))
                {
                    ToAddresses = ExtractAddresses(mime.To),
                    CcAddresses = ExtractAddresses(mime.Cc),
                    BccAddresses = ExtractAddresses(mime.Bcc),
                    ReplyToAddresses = ExtractAddresses(mime.ReplyTo),
                    BodyHtml = ExtractBodyHtml(mime),
                    BodyFetched = true,
                    IsFlagged = summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
                    InternetMessageId = ExtractInternetMessageId(mime),
                    References = ExtractReferences(mime),
                    Attachments = ExtractAttachments(mime),
                    SizeBytes = SummarySize(summary),
                };
                messages.Add(remote);
            }

            return messages;
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        var client = EnsureAuthenticated();

        try
        {
            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            if (folder.Count == 0)
            {
                return [];
            }

            var summaries = await folder
                .FetchAsync(
                    0,
                    -1,
                    MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.Size,
                    cancellationToken)
                .ConfigureAwait(false);

            return summaries
                .Select(summary => new RemoteMessageSummary(
                    RemoteId: summary.UniqueId.Id.ToString(),
                    IsRead: summary.Flags?.HasFlag(MessageFlags.Seen) == true,
                    IsFlagged: summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
                    Subject: summary.Envelope?.Subject ?? string.Empty,
                    FromAddress: FormatMailbox(summary.Envelope?.From.Mailboxes.FirstOrDefault()),
                    ReceivedAt: summary.InternalDate ?? default)
                {
                    SizeBytes = SummarySize(summary),
                })
                .ToList();
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task<IReadOnlyList<RemoteMessage>> FetchMessagesAsync(
        string mailboxPath,
        IReadOnlyList<string> remoteIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        ArgumentNullException.ThrowIfNull(remoteIds);
        if (remoteIds.Count == 0)
        {
            return [];
        }

        var client = EnsureAuthenticated();
        try
        {
            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            var uids = new List<UniqueId>(remoteIds.Count);
            foreach (var remoteId in remoteIds)
            {
                if (!uint.TryParse(remoteId, out var uidValue))
                {
                    throw new ImapProtocolException("IMAP protocol failure.", new FormatException($"RemoteId '{remoteId}' is not a UID."));
                }

                uids.Add(new UniqueId(uidValue));
            }

            var summaries = await folder
                .FetchAsync(
                    uids,
                    MessageSummaryItems.UniqueId
                    | MessageSummaryItems.Flags
                    | MessageSummaryItems.InternalDate
                    | MessageSummaryItems.Size,
                    cancellationToken)
                .ConfigureAwait(false);

            var messages = new List<RemoteMessage>(summaries.Count);
            foreach (var summary in summaries)
            {
                var mime = await folder.GetMessageAsync(summary.UniqueId, cancellationToken)
                    .ConfigureAwait(false);
                messages.Add(new RemoteMessage(
                    RemoteId: summary.UniqueId.Id.ToString(),
                    Subject: mime.Subject ?? string.Empty,
                    FromAddress: FormatMailbox(mime.From.Mailboxes.FirstOrDefault()),
                    ReceivedAt: summary.InternalDate ?? mime.Date,
                    IsRead: summary.Flags?.HasFlag(MessageFlags.Seen) == true,
                    BodyText: ExtractBodyText(mime))
                {
                    ToAddresses = ExtractAddresses(mime.To),
                    CcAddresses = ExtractAddresses(mime.Cc),
                    BccAddresses = ExtractAddresses(mime.Bcc),
                    ReplyToAddresses = ExtractAddresses(mime.ReplyTo),
                    BodyHtml = ExtractBodyHtml(mime),
                    BodyFetched = true,
                    IsFlagged = summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
                    InternetMessageId = ExtractInternetMessageId(mime),
                    References = ExtractReferences(mime),
                    Attachments = ExtractAttachments(mime),
                    SizeBytes = SummarySize(summary),
                });
            }

            return messages;
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task StoreFlagAsync(string path, uint epoch, string remoteId, bool star, bool value,
        CancellationToken cancellationToken)
    {
        var client = EnsureAuthenticated();
        var folder = await client.GetFolderAsync(path, cancellationToken).ConfigureAwait(false);
        var reply = (StoreResponse)client.ProtocolLogger;
        reply.Begin();
        try
        {
            var access = await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            if (epoch == 0 || folder.UidValidity != epoch)
                throw new FlagRejectedException(identityChanged: true);

            var flag = star ? MessageFlags.Flagged : MessageFlags.Seen;
            if (access != FolderAccess.ReadWrite || !folder.PermanentFlags.HasFlag(flag))
                throw new FlagRejectedException();

            var uid = new UniqueId(uint.Parse(remoteId, System.Globalization.CultureInfo.InvariantCulture));
            reply.Begin();
            if (value)
                await folder.AddFlagsAsync(uid, flag, true, cancellationToken).ConfigureAwait(false);
            else
                await folder.RemoveFlagsAsync(uid, flag, true, cancellationToken).ConfigureAwait(false);
        }
        catch (ImapCommandException)
        {
            if (reply.Result == StoreResponse.Failure.SignIn) throw new ImapAuthenticationException();
            if (reply.Result == StoreResponse.Failure.Temporary) throw new ImapProtocolException();
            throw new FlagRejectedException();
        }
        finally { reply.End(); }
    }

    public async Task SetSeenAsync(
        string mailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteId);
        var client = EnsureAuthenticated();

        try
        {
            if (!uint.TryParse(remoteId, out var uidValue))
            {
                throw new ImapProtocolException("IMAP protocol failure.", new FormatException($"RemoteId '{remoteId}' is not a UID."));
            }

            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            await folder
                .AddFlagsAsync(new UniqueId(uidValue), MessageFlags.Seen, silent: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task SetUnseenAsync(
        string mailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteId);
        var client = EnsureAuthenticated();

        try
        {
            if (!uint.TryParse(remoteId, out var uidValue))
            {
                throw new ImapProtocolException("IMAP protocol failure.", new FormatException($"RemoteId '{remoteId}' is not a UID."));
            }

            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            await folder
                .RemoveFlagsAsync(new UniqueId(uidValue), MessageFlags.Seen, silent: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task SetFlaggedAsync(
        string mailboxPath,
        string remoteId,
        bool flagged,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteId);
        var client = EnsureAuthenticated();
        try
        {
            if (!uint.TryParse(remoteId, out var uidValue))
            {
                throw new ImapProtocolException("IMAP protocol failure.", new FormatException($"RemoteId '{remoteId}' is not a UID."));
            }

            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            if (flagged)
            {
                await folder
                    .AddFlagsAsync(new UniqueId(uidValue), MessageFlags.Flagged, silent: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await folder
                    .RemoveFlagsAsync(new UniqueId(uidValue), MessageFlags.Flagged, silent: true, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public Task<string?> MoveAsync(
        string sourceMailboxPath,
        string destinationMailboxPath,
        string remoteId,
        CancellationToken cancellationToken = default) =>
        MoveCoreAsync(sourceMailboxPath, null, destinationMailboxPath, null, remoteId, cancellationToken);

    public Task<string?> MoveCheckedAsync(string sourceMailboxPath, uint sourceEpoch,
        string destinationMailboxPath, string remoteId, CancellationToken cancellationToken = default,
        uint? destinationEpoch = null) =>
        MoveCoreAsync(sourceMailboxPath, sourceEpoch, destinationMailboxPath, destinationEpoch, remoteId, cancellationToken);

    private async Task<string?> MoveCoreAsync(string sourceMailboxPath, uint? sourceEpoch,
        string destinationMailboxPath, uint? destinationEpoch, string remoteId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceMailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationMailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteId);
        var client = EnsureAuthenticated();
        try
        {
            if (!uint.TryParse(remoteId, out var uidValue))
            {
                throw new ImapProtocolException("IMAP protocol failure.", new FormatException($"RemoteId '{remoteId}' is not a UID."));
            }

            if (!client.Capabilities.HasFlag(ImapCapabilities.Move)
                && !client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
                throw new ImapProtocolException("The server cannot safely move an individual Message.");

            var source = await client.GetFolderAsync(sourceMailboxPath, cancellationToken).ConfigureAwait(false);
            var access = await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            var sourceUid = new UniqueId(uidValue);
            if (sourceEpoch is { } epoch)
            {
                if (access != FolderAccess.ReadWrite || epoch == 0 || source.UidValidity != epoch)
                    throw new ImapProtocolException("Mailbox identity or access changed. Sync before retrying.");

                await RequireUidAsync(source, sourceUid, epoch, cancellationToken).ConfigureAwait(false);
            }
            var destination = await client.GetFolderAsync(destinationMailboxPath, cancellationToken).ConfigureAwait(false);
            if (destinationEpoch is { } expected)
            {
                await destination.StatusAsync(StatusItems.UidValidity, cancellationToken).ConfigureAwait(false);
                if (expected == 0 || destination.UidValidity != expected)
                    throw new ImapProtocolException("Destination identity changed. Sync before retrying.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var moved = await source.MoveToAsync(sourceUid, destination, cancellationToken).ConfigureAwait(false);
                if (destinationEpoch.HasValue && moved is { Validity: > 0 } copy && copy.Validity != destinationEpoch)
                    throw new InvalidOperationException("Destination identity changed during MOVE.");
                return moved is { IsValid: true } uid ? uid.Id.ToString() : null;
            }
            catch (Exception ex) when (ex is not ImapCommandException || !client.Capabilities.HasFlag(ImapCapabilities.Move))
            {
                // On servers without MOVE a failed COPY/STORE sequence can already have created a copy.
                throw new MoveUnconfirmedException(ex);
            }
        }
        catch (MoveUnconfirmedException)
        {
            throw;
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    private static async Task RequireUidAsync(IMailFolder source, UniqueId uid, uint epoch, CancellationToken ct)
    {
        // A vanished UID can be acknowledged as a no-op, even on COPY.
        var found = await source.FetchAsync([uid], MessageSummaryItems.UniqueId, ct).ConfigureAwait(false);
        if (source.UidValidity != epoch || !found.Any(m => m.UniqueId == uid))
            throw new ImapProtocolException("Message no longer exists. Sync before retrying.");
    }

    public Task<string> CopyAsync(string sourceMailboxPath, string destinationMailboxPath, string remoteId,
        CancellationToken cancellationToken = default) =>
        CopyCoreAsync(sourceMailboxPath, null, destinationMailboxPath, null, remoteId, cancellationToken);

    public Task<string> CopyCheckedAsync(string sourcePath, uint sourceEpoch,
        string destinationPath, uint destinationEpoch, string remoteId, CancellationToken ct) =>
        CopyCoreAsync(sourcePath, sourceEpoch, destinationPath, destinationEpoch, remoteId, ct);

    private async Task<string> CopyCoreAsync(string sourceMailboxPath, uint? sourceEpoch,
        string destinationMailboxPath, uint? destinationEpoch, string remoteId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceMailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationMailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteId);
        var client = EnsureAuthenticated();
        try
        {
            if (!uint.TryParse(remoteId, out var uidValue))
            {
                throw new ImapProtocolException("IMAP protocol failure.", new FormatException($"RemoteId '{remoteId}' is not a UID."));
            }

            var sourceUid = new UniqueId(uidValue);
            var source = await client.GetFolderAsync(sourceMailboxPath, cancellationToken).ConfigureAwait(false);
            await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            if (sourceEpoch.HasValue && (sourceEpoch == 0 || source.UidValidity != sourceEpoch))
                throw new ImapProtocolException("Source identity changed. Sync before retrying.");
            if (sourceEpoch is { } expected)
                await RequireUidAsync(source, sourceUid, expected, cancellationToken).ConfigureAwait(false);
            var destination = await client.GetFolderAsync(destinationMailboxPath, cancellationToken).ConfigureAwait(false);
            if (destinationEpoch.HasValue)
            {
                await destination.StatusAsync(StatusItems.UidValidity, cancellationToken).ConfigureAwait(false);
                if (destinationEpoch == 0 || destination.UidValidity != destinationEpoch)
                    throw new ImapProtocolException("Destination identity changed. Sync before retrying.");
                if (!client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
                    throw new ImapProtocolException("The server cannot report the copied Message's UID.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var destUid = await source.CopyToAsync(sourceUid, destination, cancellationToken).ConfigureAwait(false);
                if (destUid is not { Id: not 0 } copied
                    || (destinationEpoch.HasValue && copied.Validity != destinationEpoch))
                    throw new InvalidOperationException("COPY did not confirm the destination identity.");
                return copied.Id.ToString();
            }
            catch (Exception ex) when (ex is not ImapCommandException)
            {
                throw new CopyUnconfirmedException(ex);
            }
        }
        catch (CopyUnconfirmedException) { throw; }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task<string> CreateMailboxAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var client = EnsureAuthenticated();
        try
        {
            IMailFolder parent;
            if (client.PersonalNamespaces.Count > 0)
            {
                parent = client.GetFolder(client.PersonalNamespaces[0]);
            }
            else
            {
                parent = client.Inbox;
            }

            var created = await parent
                .CreateAsync(name.Trim(), true, cancellationToken)
                .ConfigureAwait(false);
            if (created is null)
            {
                throw new ImapProtocolException("IMAP protocol failure.");
            }

            return created.FullName;
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task<string> RenameMailboxAsync(
        string mailboxPath,
        string newName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        var client = EnsureAuthenticated();
        try
        {
            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            IMailFolder parent;
            if (folder.ParentFolder is not null)
            {
                parent = folder.ParentFolder;
            }
            else if (client.PersonalNamespaces.Count > 0)
            {
                parent = client.GetFolder(client.PersonalNamespaces[0]);
            }
            else
            {
                parent = client.Inbox;
            }

            await folder.RenameAsync(parent, newName.Trim(), cancellationToken).ConfigureAwait(false);
            return folder.FullName;
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task DeleteMailboxAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        var client = EnsureAuthenticated();
        try
        {
            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.DeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    private static async Task<IMailFolder> OpenForDeleteAsync(ImapClient client, string path, uint? epoch,
        CancellationToken ct)
    {
        var folder = await client.GetFolderAsync(path, ct).ConfigureAwait(false);
        var access = await folder.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);
        if (access != FolderAccess.ReadWrite || !folder.PermanentFlags.HasFlag(MessageFlags.Deleted)
            || (epoch.HasValue && (epoch == 0 || folder.UidValidity != epoch)))
            throw new ImapProtocolException("Mailbox identity or access changed. Sync before retrying.");
        return folder;
    }

    public Task ExpungeAllAsync(string mailboxPath, CancellationToken cancellationToken = default) =>
        ExpungeAllCoreAsync(mailboxPath, null, cancellationToken);

    public Task ExpungeAllCheckedAsync(string path, uint epoch, CancellationToken ct) =>
        ExpungeAllCoreAsync(path, epoch, ct);

    private async Task ExpungeAllCoreAsync(string mailboxPath, uint? epoch, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        var client = EnsureAuthenticated();
        try
        {
            var folder = await OpenForDeleteAsync(client, mailboxPath, epoch, cancellationToken).ConfigureAwait(false);
            var count = folder.Count;
            var uids = await folder.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false);
            if (count != folder.Count || count != uids.Count || (epoch.HasValue && folder.UidValidity != epoch))
                throw new ImapProtocolException("Incomplete listing or Mailbox identity changed during search.");
            if (uids.Count == 0) return;
            await folder.AddFlagsAsync(uids, MessageFlags.Deleted, silent: true, cancellationToken).ConfigureAwait(false);
            if (epoch.HasValue && folder.UidValidity != epoch)
                throw new ImapProtocolException("Mailbox identity changed during deletion.");
            if (client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
                await folder.ExpungeAsync(uids, cancellationToken).ConfigureAwait(false);
            else
                await folder.ExpungeAsync(cancellationToken).ConfigureAwait(false);
            if (folder.Count != 0 || (epoch.HasValue && folder.UidValidity != epoch))
                throw new ImapProtocolException("Could not confirm an empty Mailbox. Sync before retrying.");
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public Task ExpungeAsync(string mailboxPath, string remoteId, CancellationToken cancellationToken = default) =>
        ExpungeCoreAsync(mailboxPath, null, remoteId, cancellationToken);

    public Task ExpungeCheckedAsync(string path, uint epoch, string remoteId, CancellationToken ct) =>
        ExpungeCoreAsync(path, epoch, remoteId, ct);

    private async Task ExpungeCoreAsync(string mailboxPath, uint? epoch, string remoteId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteId);
        var client = EnsureAuthenticated();
        try
        {
            if (!uint.TryParse(remoteId, out var uidValue))
            {
                throw new ImapProtocolException("IMAP protocol failure.", new FormatException($"RemoteId '{remoteId}' is not a UID."));
            }

            // A plain EXPUNGE could also delete another client's concurrently
            // flagged messages. Check support before setting any Deleted flag.
            if (!client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
                throw new ImapProtocolException("The server does not support targeted deletion.");
            var folder = await OpenForDeleteAsync(client, mailboxPath, epoch, cancellationToken).ConfigureAwait(false);
            var uid = new UniqueId(uidValue);
            if (epoch is { } expected)
                await RequireUidAsync(folder, uid, expected, cancellationToken).ConfigureAwait(false);
            await folder
                .AddFlagsAsync(uid, MessageFlags.Deleted, silent: true, cancellationToken)
                .ConfigureAwait(false);
            if (epoch.HasValue && folder.UidValidity != epoch)
                throw new ImapProtocolException("Mailbox identity changed during deletion.");
            await folder.ExpungeAsync(new[] { uid }, cancellationToken).ConfigureAwait(false);
            if (epoch.HasValue)
            {
                var remaining = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId, cancellationToken)
                    .ConfigureAwait(false);
                if (folder.UidValidity != epoch || remaining.Any(m => m.UniqueId == uid))
                    throw new ImapProtocolException("Could not confirm deletion. Sync before retrying.");
            }
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ImapAuthenticationException and not ImapProtocolException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async Task WaitForMailboxChangeAsync(
        string mailboxPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailboxPath);
        var client = EnsureAuthenticated();
        try
        {
            var folder = await client.GetFolderAsync(mailboxPath, cancellationToken).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);

            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<EventArgs> handler = (_, _) => arrived.TrySetResult();
            folder.CountChanged += handler;
            try
            {
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var registration = cancellationToken.Register(() => arrived.TrySetCanceled(cancellationToken));
                // The done token only asks the server to finish IDLE. Also
                // cancel the transport if the peer never acknowledges it.
                var idle = client.IdleAsync(idleCts.Token, cancellationToken);
                var completed = await Task.WhenAny(arrived.Task, idle).ConfigureAwait(false);
                if (completed == idle)
                {
                    await idle.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    // Servers can terminate IDLE successfully without an
                    // EXISTS change. Do not treat that as mail and loop.
                    if (!arrived.Task.IsCompletedSuccessfully)
                        throw new ImapProtocolException("IDLE ended without a mailbox change.");
                    return;
                }

                await idleCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await idle.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Normal DONE after a count change.
                }

                cancellationToken.ThrowIfCancellationRequested();
                await arrived.Task.ConfigureAwait(false);
            }
            finally
            {
                folder.CountChanged -= handler;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException("IMAP authentication failed.", ex);
        }
        catch (Exception ex) when (ex is not ImapAuthenticationException)
        {
            throw new ImapProtocolException("IMAP protocol failure.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClientAsync().ConfigureAwait(false);
    }

    private async Task DisposeClientAsync()
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            if (_client.IsConnected)
            {
                // LOGOUT is best effort. Do not leave shutdown waiting on a silent peer.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _client.DisconnectAsync(quit: true, deadline.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort disconnect on dispose.
        }
        finally
        {
            _client.Dispose();
            _client = null;
        }
    }

    private ImapClient EnsureAuthenticated()
    {
        if (_client is null || !_client.IsAuthenticated)
        {
            throw new InvalidOperationException("IMAP client is not authenticated.");
        }

        return _client;
    }

    private static MailboxRole? MapRole(FolderAttributes attributes, string name)
    {
        if (attributes.HasFlag(FolderAttributes.Inbox))
        {
            return MailboxRole.Inbox;
        }

        if (attributes.HasFlag(FolderAttributes.Sent))
        {
            return MailboxRole.Sent;
        }

        if (attributes.HasFlag(FolderAttributes.Drafts))
        {
            return MailboxRole.Drafts;
        }

        if (attributes.HasFlag(FolderAttributes.Trash))
        {
            return MailboxRole.Trash;
        }

        if (attributes.HasFlag(FolderAttributes.Junk))
        {
            return MailboxRole.Junk;
        }

        if (attributes.HasFlag(FolderAttributes.Archive)
            || string.Equals(name, "Archive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Archives", StringComparison.OrdinalIgnoreCase))
        {
            return MailboxRole.Archive;
        }

        return null;
    }

    private static string ExtractBodyText(MimeMessage mime)
    {
        if (!string.IsNullOrWhiteSpace(mime.TextBody))
        {
            return NormalizeBody(mime.TextBody);
        }

        return NormalizeBody(HtmlText.Strip(mime.HtmlBody));
    }

    private static string? ExtractBodyHtml(MimeMessage mime)
    {
        if (string.IsNullOrWhiteSpace(mime.HtmlBody))
        {
            return null;
        }

        return NormalizeBody(mime.HtmlBody);
    }

    private static long SummarySize(IMessageSummary summary) =>
        summary.Size is { } size ? size : 0;

    private static string? ExtractInternetMessageId(MimeMessage mime) =>
        string.IsNullOrWhiteSpace(mime.MessageId) ? null : mime.MessageId.Trim();

    private static IReadOnlyList<string> ExtractReferences(MimeMessage mime) =>
        mime.References
            .Select(id => id.Trim())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();

    private static string NormalizeBody(string? body) =>
        (body ?? string.Empty).TrimEnd('\r', '\n');

    private static IReadOnlyList<string> ExtractAddresses(InternetAddressList list) =>
        list.Mailboxes
            .Select(FormatMailbox)
            .Where(address => address.Length > 0)
            .ToList();

    private static string FormatMailbox(MailboxAddress? mailbox) =>
        mailbox is null || string.IsNullOrWhiteSpace(mailbox.Address)
            ? string.Empty
            : MailAddresses.Format(mailbox);
    private static IReadOnlyList<RemoteAttachment> ExtractAttachments(MimeMessage mime)
    {
        var attachments = new List<RemoteAttachment>();
        foreach (var part in mime.BodyParts.OfType<MimePart>())
        {
            var contentId = string.IsNullOrWhiteSpace(part.ContentId)
                ? null
                : part.ContentId.Trim().Trim('<', '>');
            if (!part.IsAttachment
                && string.IsNullOrEmpty(part.FileName)
                && string.IsNullOrEmpty(contentId))
            {
                continue;
            }

            if (!part.IsAttachment
                && (part.ContentType.IsMimeType("text", "plain")
                    || part.ContentType.IsMimeType("text", "html")))
            {
                continue;
            }

            if (part.Content is null)
            {
                continue;
            }

            attachments.Add(ToRemoteAttachment(part, contentId));
        }

        return attachments;
    }

    private static RemoteAttachment ToRemoteAttachment(MimePart part, string? contentId)
    {
        var fileName = part.FileName ?? (contentId is null ? "attachment" : "inline");
        var contentType = part.ContentType.MimeType;
        // Base64 padding, line folds and quoted-printable escapes are transport
        // bytes. Only an explicit size can short-circuit the bounded decoder.
        long? declared = part.ContentDisposition?.Size is long bytes and > 0 ? bytes : null;
        if (declared is long size && AttachmentBlobLimits.ExceedsLimit(size))
        {
            return new RemoteAttachment(fileName, contentType, Array.Empty<byte>())
            {
                ContentId = contentId,
                DeclaredDecodedBytes = size,
                ContentOmitted = true,
            };
        }

        var content = part.Content
            ?? throw new InvalidOperationException("Attachment part has no content.");
        return new RemoteAttachment(fileName, contentType, Array.Empty<byte>())
        {
            ContentId = contentId,
            DeclaredDecodedBytes = declared,
            WriteContentAsync = (destination, cancellationToken) =>
            {
                content.DecodeTo(destination, cancellationToken);
                return Task.CompletedTask;
            },
        };
    }
}
