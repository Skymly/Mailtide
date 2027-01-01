using Mailtide.Core;
using Mailtide.Core.Imap;

namespace Mailtide.UI;

/// <summary>
/// UI-framework-agnostic browse surface. Issues Core queries and Host ports for open/confirm.
/// </summary>
public sealed partial class BrowseShell
{
    private readonly MailtideApp _app;

    private readonly HashSet<Guid> _dismissedAuthenticationFailureAccountIds = [];

    public BrowseShell(MailtideApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;
    }

    /// <summary>UI-provided confirmation gate for Remove Account (not a Host port).</summary>
    public IConfirmAccountRemoval? AccountRemovalConfirmation { get; set; }

    public IReadOnlyList<AccountInfo> Accounts { get; private set; } = [];

    public IReadOnlyList<AccountStatusRow> AccountStatuses { get; private set; } = [];

    public IReadOnlyList<MailboxInfo> Mailboxes { get; private set; } = [];

    public IReadOnlyList<MailboxInfo> AllMailboxes { get; private set; } = [];

    public IReadOnlyList<MessageInfo> Messages { get; private set; } = [];

    public IReadOnlyList<MessageThreadInfo> Threads { get; private set; } = [];

    public IReadOnlyList<AttachmentInfo> Attachments { get; private set; } = [];

    public IReadOnlyList<AttachmentInfo> ThreadAttachments { get; private set; } = [];

    public IReadOnlyDictionary<Guid, int> OutboxCounts { get; private set; } =
        new Dictionary<Guid, int>();

    public IReadOnlyDictionary<Guid, int> OutboxFailedCounts { get; private set; } =
        new Dictionary<Guid, int>();

    public Guid? SelectedAccountId { get; private set; }

    public Guid? SelectedMailboxId { get; private set; }

    public Guid? SelectedThreadId { get; private set; }

    public Guid? SelectedMessageId { get; private set; }

    public bool ShowingUnifiedInbox { get; private set; }

    public bool ShowingOutbox { get; private set; }

    public const string ListNewestFirstPreferenceKey = "browse.listNewestFirst";
    public const string ConversationNewestFirstPreferenceKey = "browse.conversationNewestFirst";

    public const string NavPreferenceKey = "browse.nav";

    public const string LastThreadsPreferenceKey = "browse.lastThreads";

    public const string RecentMovePreferenceKey = "browse.recentMove";

    public const string CollapsedNavPreferenceKey = "browse.navCollapsed";

    public const string FavoritesPreferenceKey = "browse.favorites";

    public const string RecentSearchPreferenceKey = "browse.recentSearch";

    public Task<string?> GetPreferenceAsync(string key, CancellationToken cancellationToken = default) =>
        _app.GetPreferenceAsync(key, cancellationToken);

    public Task SetPreferenceAsync(string key, string value, CancellationToken cancellationToken = default) =>
        _app.SetPreferenceAsync(key, value, cancellationToken);

    public ThreadListSort ListSort { get; set; } = ThreadListSort.Newest;

    public bool ConversationNewestFirst { get; set; }

    public bool ListNewestFirst
    {
        get => ListSort != ThreadListSort.Oldest;
        set => ListSort = value ? ThreadListSort.Newest : ThreadListSort.Oldest;
    }

    public string SearchQuery { get; private set; } = string.Empty;

    public string? BodyText { get; private set; }

    public string? BodyHtml { get; private set; }

    public bool BodyUnavailable { get; private set; }

    public IReadOnlyList<string> SelectedToAddresses { get; private set; } = [];

    public IReadOnlyList<string> SelectedCcAddresses { get; private set; } = [];

    public string? AttachmentOpenError { get; private set; }

    public AuthenticationFailurePrompt? AuthenticationFailurePrompt { get; private set; }

    public async Task LoadAccountsAsync(CancellationToken cancellationToken = default)
    {
        Accounts = await _app.ListAccountsAsync(cancellationToken).ConfigureAwait(false);
        var statuses = new List<AccountStatusRow>();
        foreach (var account in Accounts)
        {
            var flags = await _app.GetFlagSyncSummaryAsync(account.Id, cancellationToken).ConfigureAwait(false);
            statuses.Add(new AccountStatusRow(account, _app.GetAccountStatus(account.Id)) { Flags = flags });
        }
        AccountStatuses = statuses;
        await RefreshAllMailboxesAsync(cancellationToken).ConfigureAwait(false);
        await RefreshOutboxCountsAsync(cancellationToken).ConfigureAwait(false);
        await EnsureRecentMovesAsync(cancellationToken).ConfigureAwait(false);
        await EnsureCollapsedNavAsync(cancellationToken).ConfigureAwait(false);
        await EnsureFavoritesAsync(cancellationToken).ConfigureAwait(false);
        await EnsureRecentSearchesAsync(cancellationToken).ConfigureAwait(false);
        RefreshAuthenticationFailurePrompt();
    }

    public void DismissAuthenticationFailurePrompt()
    {
        if (AuthenticationFailurePrompt is not { } prompt)
        {
            return;
        }

        _dismissedAuthenticationFailureAccountIds.Add(prompt.AccountId);
        AuthenticationFailurePrompt = null;
    }

    public Task<AccountInfo> AddGoogleAccountAsync(
        string displayName,
        CancellationToken cancellationToken = default) =>
        AddThenReloadAsync(
            ct => _app.AddGoogleAccountAsync(displayName, ct),
            cancellationToken);

    public Task<AccountInfo> AddMicrosoftConsumerAccountAsync(
        string displayName,
        CancellationToken cancellationToken = default) =>
        AddThenReloadAsync(
            ct => _app.AddMicrosoftConsumerAccountAsync(displayName, ct),
            cancellationToken);

    public Task<AccountInfo> AddQqMailAccountAsync(
        QqMailAccountDraft draft,
        CancellationToken cancellationToken = default) =>
        AddThenReloadAsync(
            ct => _app.AddQqMailAccountAsync(draft, ct),
            cancellationToken);

    public Task<AccountInfo> AddManualAccountAsync(
        ManualAccountDraft draft,
        CancellationToken cancellationToken = default) =>
        AddThenReloadAsync(
            ct => _app.AddManualAccountAsync(draft, ct),
            cancellationToken);

    public async Task<AccountInfo?> UpdateManualAccountAsync(
        Guid accountId,
        ManualAccountDraft draft,
        CancellationToken cancellationToken = default)
    {
        var updated = await _app
            .UpdateManualAccountAsync(accountId, draft, cancellationToken)
            .ConfigureAwait(false);
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<AccountInfo?> SetAccountSignatureAsync(
        Guid accountId,
        string? signature,
        CancellationToken cancellationToken = default)
    {
        var updated = await _app
            .SetAccountSignatureAsync(accountId, signature, cancellationToken)
            .ConfigureAwait(false);
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<AccountInfo?> UpdateQqMailAccountAsync(
        Guid accountId,
        QqMailAccountDraft draft,
        CancellationToken cancellationToken = default)
    {
        var updated = await _app
            .UpdateQqMailAccountAsync(accountId, draft, cancellationToken)
            .ConfigureAwait(false);
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<AccountInfo?> ReauthorizeAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        var updated = await _app
            .ReauthorizeAccountAsync(accountId, cancellationToken)
            .ConfigureAwait(false);
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private async Task<AccountInfo> AddThenReloadAsync(
        Func<CancellationToken, Task<AccountInfo>> add,
        CancellationToken cancellationToken)
    {
        var account = await add(cancellationToken).ConfigureAwait(false);
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        return account;
    }

    public async Task<bool> RemoveAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        var confirm = AccountRemovalConfirmation
            ?? throw new InvalidOperationException(
                "BrowseShell.AccountRemovalConfirmation was not set by the UI.");

        var account = Accounts.FirstOrDefault(a => a.Id == accountId)
            ?? (await _app.ListAccountsAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(a => a.Id == accountId);
        var displayName = account?.DisplayName ?? accountId.ToString("D");

        if (!await confirm.ConfirmAsync(displayName, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await _app.RemoveAccountAsync(accountId, cancellationToken).ConfigureAwait(false);

        if (SelectedAccountId == accountId)
        {
            BeginNavigation();
            SearchQuery = string.Empty;
            SelectedThreadId = null;
            Threads = [];
            SelectedAccountId = null;
            SelectedMailboxId = null;
            Mailboxes = [];
            Messages = [];
            ClearMessageDetail();
        }

        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public AccountStatus GetAccountStatus(Guid accountId) => _app.GetAccountStatus(accountId);

    public async Task SelectAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var version = BeginNavigation();
        SelectedAccountId = accountId;
        SelectedMailboxId = null;
        Mailboxes = [];
        ShowingUnifiedInbox = false;
        ShowingOutbox = false;
        if (!MessageSearch.IsChipFilterOnly(SearchQuery))
        {
            SearchQuery = string.Empty;
        }

        Messages = [];
        Threads = [];
        SelectedThreadId = null;
        ClearMessageDetail();
        var boxes = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
        lock (_listingGate)
        {
            if (version != _listingVersion || SelectedAccountId != accountId) return;
            Mailboxes = boxes;
            if (boxes.Count == 0) _awaitingFirstInbox = accountId;
        }
    }

    public async Task<MailboxInfo> CreateMailboxAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        if (SelectedAccountId is not { } accountId)
        {
            throw new InvalidOperationException("Select an Account before creating a Mailbox.");
        }

        var created = await _app
            .CreateMailboxAsync(accountId, name, cancellationToken)
            .ConfigureAwait(false);
        Mailboxes = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
        await RefreshAllMailboxesAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }

    public async Task<MailboxInfo> RenameMailboxAsync(
        string newName,
        CancellationToken cancellationToken = default)
    {
        if (SelectedAccountId is not { } accountId)
        {
            throw new InvalidOperationException("Select an Account before renaming a Mailbox.");
        }

        if (SelectedMailboxId is not { } mailboxId)
        {
            throw new InvalidOperationException("Select a Mailbox before renaming it.");
        }

        var renamed = await _app
            .RenameMailboxAsync(ObservedMailbox(accountId, mailboxId), newName, cancellationToken)
            .ConfigureAwait(false);
        Mailboxes = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
        await RefreshAllMailboxesAsync(cancellationToken).ConfigureAwait(false);
        return renamed;
    }

    public async Task DeleteMailboxAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedAccountId is not { } accountId)
        {
            throw new InvalidOperationException("Select an Account before deleting a Mailbox.");
        }

        if (SelectedMailboxId is not { } mailboxId)
        {
            throw new InvalidOperationException("Select a Mailbox before deleting it.");
        }

        await _app
            .DeleteMailboxAsync(ObservedMailbox(accountId, mailboxId), cancellationToken)
            .ConfigureAwait(false);
        BeginNavigation();
        SearchQuery = string.Empty;
        SelectedMailboxId = null;
        SelectedThreadId = null;
        Messages = [];
        Threads = [];
        ClearMessageDetail();
        var boxes = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (SelectedAccountId == accountId)
        {
            Mailboxes = boxes;
        }
        await RefreshAllMailboxesAsync(cancellationToken).ConfigureAwait(false);
        await UnpinFavoriteAsync(mailboxId, cancellationToken).ConfigureAwait(false);
    }

    public async Task RestoreBrowseAsync(CancellationToken cancellationToken = default)
    {
        var newest = await _app
            .GetPreferenceAsync(ListNewestFirstPreferenceKey, cancellationToken)
            .ConfigureAwait(false);
        ListSort = MailShellFormatting.ParseListSort(newest);
        var conversationOrder = await _app
            .GetPreferenceAsync(ConversationNewestFirstPreferenceKey, cancellationToken)
            .ConfigureAwait(false);
        ConversationNewestFirst = conversationOrder == "1";

        var lastThreads = await _app
            .GetPreferenceAsync(LastThreadsPreferenceKey, cancellationToken)
            .ConfigureAwait(false);
        _lastThreadByNav = DecodeLastThreads(lastThreads);
        await EnsureRecentMovesAsync(cancellationToken).ConfigureAwait(false);
        await EnsureCollapsedNavAsync(cancellationToken).ConfigureAwait(false);
        await EnsureFavoritesAsync(cancellationToken).ConfigureAwait(false);
        await EnsureRecentSearchesAsync(cancellationToken).ConfigureAwait(false);

        if (Accounts.Count == 0)
        {
            return;
        }

        var nav = await _app.GetPreferenceAsync(NavPreferenceKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(nav) || nav == "unified")
        {
            await ShowUnifiedInboxAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (nav.StartsWith("outbox:", StringComparison.Ordinal)
            && Guid.TryParse(nav["outbox:".Length..], out var outboxAccountId)
            && Accounts.Any(account => account.Id == outboxAccountId))
        {
            await ShowOutboxAsync(outboxAccountId, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (nav.StartsWith("mailbox:", StringComparison.Ordinal)
            && Guid.TryParse(nav["mailbox:".Length..], out var mailboxId))
        {
            var mailbox = AllMailboxes.FirstOrDefault(item => item.Id == mailboxId)
                ?? Mailboxes.FirstOrDefault(item => item.Id == mailboxId);
            if (mailbox is not null)
            {
                if (SelectedAccountId != mailbox.AccountId)
                {
                    await SelectAccountAsync(mailbox.AccountId, cancellationToken).ConfigureAwait(false);
                }

                await SelectMailboxAsync(mailbox.Id, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await ShowUnifiedInboxAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task PersistListSortAsync(CancellationToken cancellationToken = default) =>
        _app.SetPreferenceAsync(
            ListNewestFirstPreferenceKey,
            MailShellFormatting.EncodeListSort(ListSort),
            cancellationToken);

    public Task PersistConversationOrderAsync(CancellationToken cancellationToken = default) =>
        _app.SetPreferenceAsync(
            ConversationNewestFirstPreferenceKey,
            ConversationNewestFirst ? "1" : "0",
            cancellationToken);

    private Task PersistNavAsync(CancellationToken cancellationToken)
    {
        var value = ShowingUnifiedInbox
            ? "unified"
            : ShowingOutbox && SelectedAccountId is { } outboxAccountId
                ? "outbox:" + outboxAccountId.ToString("D")
                : SelectedMailboxId is { } mailboxId
                    ? "mailbox:" + mailboxId.ToString("D")
                    : "unified";
        return _app.SetPreferenceAsync(NavPreferenceKey, value, cancellationToken);
    }

    public Task SelectMailboxAsync(Guid mailboxId, CancellationToken cancellationToken = default) =>
        SelectMailboxAsync(mailboxId, restoreThread: true, cancellationToken);

    public async Task SelectMailboxAsync(
        Guid mailboxId,
        bool restoreThread,
        CancellationToken cancellationToken = default)
    {
        if (SelectedAccountId is not { } accountId)
        {
            throw new InvalidOperationException("Select an Account before selecting a Mailbox.");
        }

        var navigation = BeginNavigation();
        SelectedMailboxId = mailboxId;
        ShowingUnifiedInbox = false;
        ShowingOutbox = false;
        var chipFilter = MessageSearch.KeepChipFilter(SearchQuery, outbox: false);
        SearchQuery = string.Empty;
        SelectedThreadId = null;
        ClearMessageDetail();
        if (chipFilter is null)
        {
            await ReloadMailboxListingAsync(accountId, mailboxId, cancellationToken).ConfigureAwait(false);
        }
        if (navigation != _listingVersion) return;
        await PersistNavAsync(cancellationToken).ConfigureAwait(false);
        if (navigation != _listingVersion) return;
        if (restoreThread && chipFilter is null)
        {
            await RestoreLastThreadAsync(cancellationToken).ConfigureAwait(false);
        }

        await ReapplyChipFilterAsync(chipFilter, cancellationToken).ConfigureAwait(false);
    }

    public bool IsOnAccountRole(MailboxRole role)
    {
        if (ShowingUnifiedInbox || ShowingOutbox || SelectedMailboxId is not { } mailboxId)
        {
            return false;
        }

        return AccountMailbox(role)?.Id == mailboxId;
    }

    public MailboxInfo? AccountMailbox(MailboxRole role)
    {
        var accountId = SelectedAccountId ?? CurrentAccountId();
        if (accountId is null)
        {
            return null;
        }

        return AllMailboxes.FirstOrDefault(item =>
                item.AccountId == accountId && item.Role == role)
            ?? Mailboxes.FirstOrDefault(item => item.Role == role);
    }

    public async Task GoToMailboxRoleAsync(
        MailboxRole role,
        CancellationToken cancellationToken = default)
    {
        var mailbox = AccountMailbox(role);
        if (mailbox is null || IsOnAccountRole(role))
        {
            return;
        }

        if (SelectedAccountId != mailbox.AccountId)
        {
            await SelectAccountAsync(mailbox.AccountId, cancellationToken).ConfigureAwait(false);
        }

        await SelectMailboxAsync(mailbox.Id, cancellationToken).ConfigureAwait(false);
    }

    private Guid? CurrentAccountId() =>
        SelectedAccountId
        ?? CurrentThread()?.Latest.AccountId
        ?? FindLoadedMessage(SelectedMessageId)?.AccountId
        ?? Accounts.FirstOrDefault()?.Id;

    public Task SelectThreadAsync(Guid latestMessageId, CancellationToken cancellationToken = default) =>
        SelectThreadCoreAsync(latestMessageId, cancellationToken);

    private async Task<bool> SelectThreadCoreAsync(Guid latestMessageId, CancellationToken cancellationToken,
        bool loadAttachments = true)
    {
        var thread = Threads.FirstOrDefault(item => item.Latest.Id == latestMessageId)
            ?? throw new InvalidOperationException("Thread is not in the current list.");
        SetReadingThread(thread);
        var revision = Volatile.Read(ref _readingVersion);
        await MarkListedMessagesReadAsync(cancellationToken).ConfigureAwait(false);
        if (revision != Volatile.Read(ref _readingVersion)) return false;
        if (loadAttachments) await LoadThreadAttachmentsAsync(cancellationToken).ConfigureAwait(false);
        if (revision != Volatile.Read(ref _readingVersion)) return false;
        await RememberSelectedThreadAsync(cancellationToken).ConfigureAwait(false);
        return revision == Volatile.Read(ref _readingVersion);
    }

    private void SetReadingThread(MessageThreadInfo thread)
    {
        if (SelectedThreadId != thread.Latest.Id)
        {
            ConversationExpanded = MailShellFormatting.ThreadWasExpanded(
                thread.Messages.Select(message => message.Id),
                _expandedConversationIds);
        }

        SelectedThreadId = thread.Latest.Id;
        ClearMessageDetail();
        Messages = thread.Messages;
    }

    // Restoring navigation after search or restart must preserve the user's
    // explicit unread flags, including edits to siblings of the open Message.
    private async Task RestoreReadingAsync(MessageThreadInfo thread, MessageInfo target, CancellationToken cancellationToken)
    {
        SetReadingThread(thread);
        await SelectMessageCoreAsync(target.Id, markRead: false, cancellationToken).ConfigureAwait(false);
        if (SelectedMessageId == target.Id) await RefreshConversationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ShowUnifiedInboxAsync(CancellationToken cancellationToken = default)
    {
        var navigation = BeginNavigation();
        SelectedAccountId = null;
        SelectedMailboxId = null;
        SelectedThreadId = null;
        ShowingUnifiedInbox = true;
        ShowingOutbox = false;
        var chipFilter = MessageSearch.KeepChipFilter(SearchQuery, outbox: false);
        SearchQuery = string.Empty;
        Mailboxes = [];
        ClearMessageDetail();
        if (chipFilter is null)
        {
            await ReloadUnifiedInboxListingAsync(cancellationToken).ConfigureAwait(false);
        }
        if (navigation != _listingVersion) return;
        await PersistNavAsync(cancellationToken).ConfigureAwait(false);
        if (navigation != _listingVersion) return;
        if (chipFilter is null)
        {
            await RestoreLastThreadAsync(cancellationToken).ConfigureAwait(false);
        }

        await ReapplyChipFilterAsync(chipFilter, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReapplyChipFilterAsync(string? filter, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(filter))
        {
            return;
        }

        await SearchAsync(filter, cancellationToken).ConfigureAwait(false);
    }

    public Guid SearchOpenMessageId(MessageThreadInfo thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return MatchingSearchMessage(thread)?.Id ?? thread.Latest.Id;
    }

    public async Task OpenListedThreadAsync(
        Guid latestMessageId,
        CancellationToken cancellationToken = default)
    {
        var target = Threads.FirstOrDefault(t => t.Latest.Id == latestMessageId);
        if (target is null) return;
        var openId = SearchOpenMessageId(target);
        if (!await SelectThreadCoreAsync(latestMessageId, cancellationToken, loadAttachments: false).ConfigureAwait(false)) return;
        if (CurrentThread()?.Messages.Any(m => m.Id == openId) != true) return;
        await SelectMessageAsync(openId, cancellationToken).ConfigureAwait(false);
        if (SelectedMessageId != openId) return;
        await RefreshConversationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RetrySelectedBodyAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedMessageId is not { } messageId)
        {
            throw new InvalidOperationException("Select a Message before downloading its body.");
        }

        var message = RequireLoadedMessage(messageId);
        var revision = Volatile.Read(ref _readingVersion);
        await _app.FetchMessageBodyAsync(message.AccountId, messageId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (revision != Volatile.Read(ref _readingVersion) || SelectedMessageId != messageId) return;
        var header = await _app.GetMessageInfoAsync(message.AccountId, messageId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (revision != Volatile.Read(ref _readingVersion) || SelectedMessageId != messageId
            || header is null || header.MailboxId != message.MailboxId || header.RemoteId != message.RemoteId) return;

        lock (_listingGate)
        {
            ++_searchDataVersion;
            if (_searchPending) _refreshOwed = true;
        }
        if (SearchQuery.Length != 0)
        {
            // The listing refresh reconciles membership and preserves the open
            // reader even if the hit disappears. It does not reload that body.
            await SearchCoreAsync(SearchQuery, refresh: true, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (revision != Volatile.Read(ref _readingVersion) || SelectedMessageId != messageId
                || FindLoadedMessage(messageId) is null) return;
        }
        else ApplyToListed([messageId], _ => header);
        await SelectMessageCoreAsync(messageId, markRead: false, cancellationToken).ConfigureAwait(false);
        if (SelectedMessageId == messageId) await RefreshConversationAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task SelectMessageAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        SelectMessageCoreAsync(messageId, markRead: true, cancellationToken);

    private int _readingVersion;
    internal int ReadingVersion => Volatile.Read(ref _readingVersion);

    private async Task SelectMessageCoreAsync(Guid messageId, bool markRead, CancellationToken cancellationToken)
    {
        var message = RequireLoadedMessage(messageId);

        var revision = Interlocked.Increment(ref _readingVersion);
        var contents = await _app.ReadConversationAsync([message], cancellationToken).ConfigureAwait(false);
        var detail = contents.GetValueOrDefault((message.AccountId, messageId));
        cancellationToken.ThrowIfCancellationRequested();
        if (revision != Volatile.Read(ref _readingVersion) || FindLoadedMessage(messageId) is null) return;
        SelectedMessageId = messageId;
        AttachmentOpenError = null;
        BodyText = detail?.Text;
        BodyHtml = detail?.Html;
        BodyUnavailable = detail?.BodyUnavailable ?? true;
        SelectedToAddresses = message.ToAddresses;
        SelectedCcAddresses = message.CcAddresses;

        Attachments = detail?.Attachments ?? [];

        if (markRead && !message.IsRead && (_searchHits == null || _searchHits.ContainsKey(messageId)))
        {
            await _app
                .MarkInMailboxAsync(message.AccountId, message.MailboxId, messageId, false, true,
                    cancellationToken, localOnly: true)
                .ConfigureAwait(false);
            ApplyToListed([messageId], item => item with { IsRead = true });
            await RefreshAfterFlagEditAsync(star: false, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SelectNextUnreadAsync(CancellationToken cancellationToken = default)
    {
        if (await SelectAdjacentMatchingAsync(forward: true, UnreadMatch, UnreadThreadMatch, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        await SelectUnreadInAdjacentMailboxAsync(forward: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task SelectPreviousUnreadAsync(CancellationToken cancellationToken = default)
    {
        if (await SelectAdjacentMatchingAsync(forward: false, UnreadMatch, UnreadThreadMatch, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        await SelectUnreadInAdjacentMailboxAsync(forward: false, cancellationToken).ConfigureAwait(false);
    }

    private static bool UnreadMatch(MessageInfo message) => !message.IsRead;

    private static bool UnreadThreadMatch(MessageThreadInfo thread) =>
        thread.Messages.Any(message => !message.IsRead);

    private async Task<bool> SelectAdjacentMatchingAsync(
        bool forward,
        Func<MessageInfo, bool> matchMessage,
        Func<MessageThreadInfo, bool> matchThread,
        CancellationToken cancellationToken)
    {
        if (SelectedThreadId is not null && Threads.Count > 0 && string.IsNullOrEmpty(SearchQuery))
        {
            return await SelectMatchingThreadAsync(forward, matchThread, cancellationToken).ConfigureAwait(false);
        }

        if (Messages.Count == 0)
        {
            return false;
        }

        var index = -1;
        if (SelectedMessageId is { } selectedId)
        {
            for (var i = 0; i < Messages.Count; i++)
            {
                if (Messages[i].Id == selectedId)
                {
                    index = i;
                    break;
                }
            }
        }

        if (forward)
        {
            var start = index + 1;
            for (var i = start; i < Messages.Count; i++)
            {
                if (matchMessage(Messages[i]))
                {
                    await SelectMessageAsync(Messages[i].Id, cancellationToken).ConfigureAwait(false);
                    return true;
                }
            }

            return false;
        }

        var previous = index < 0 ? Messages.Count - 1 : index - 1;
        for (var i = previous; i >= 0; i--)
        {
            if (matchMessage(Messages[i]))
            {
                await SelectMessageAsync(Messages[i].Id, cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        return false;
    }

    public async Task OpenArrivedMessageAsync(
        Guid accountId,
        Guid mailboxId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        await SelectAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        await SelectMailboxAsync(mailboxId, restoreThread: false, cancellationToken)
            .ConfigureAwait(false);
        var thread = Threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == messageId));
        if (thread is not null &&
            !await SelectThreadCoreAsync(thread.Latest.Id, cancellationToken).ConfigureAwait(false)) return;

        if (Messages.Any(m => m.Id == messageId))
        {
            await SelectMessageAsync(messageId, cancellationToken).ConfigureAwait(false);
        }
    }


    public async Task MarkCurrentReadAsync(CancellationToken cancellationToken = default)
    {
        if (ShowingUnifiedInbox)
        {
            await _app.MarkUnifiedInboxReadAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (SelectedAccountId is { } accountId && SelectedMailboxId is { } mailboxId)
        {
            await _app.MarkMailboxReadAsync(accountId, mailboxId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            return;
        }

        await ReloadAfterSyncAsync(cancellationToken).ConfigureAwait(false);
    }

    // Keep the entire conversation in the reader, but restrict destructive
    // and flag actions to the Messages identified by the current search.
    internal List<MessageInfo> ActionMessages() =>
        MatchingMembers(CurrentThread()?.Messages ?? LoadedSelection());

    private List<MessageInfo> MatchingMembers(IReadOnlyList<MessageInfo> members)
    {
        if (_searchHits is not { } hits) return members.ToList();
        var matches = members.Where(m => hits.ContainsKey(m.Id)).ToList();
        // An optimistic edit may remove the last hit. The reader retains
        // its exact Message so the edit can be undone without touching siblings.
        if (matches.Count == 0 && SelectedThreadId is null && SelectedMessageId is { } selected
            && members.FirstOrDefault(m => m.Id == selected) is { } current)
            matches.Add(current);
        return matches;
    }

    public async Task MarkSelectedReadAsync(CancellationToken cancellationToken = default)
    {
        var targets = ActionMessages();
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("Select a Message before changing read state.");
        }

        var unread = targets.Where(item => !item.IsRead).ToList();
        if (unread.Count == 0)
        {
            return;
        }

        foreach (var message in unread)
        {
            await _app
                .MarkInMailboxAsync(message.AccountId, message.MailboxId, message.Id, false, true, cancellationToken)
                .ConfigureAwait(false);
        }

        ApplyToListed(unread.Select(item => item.Id), item => item with { IsRead = true });
        await RefreshAfterFlagEditAsync(star: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task ToggleSelectedReadAsync(CancellationToken cancellationToken = default)
    {
        var targets = ActionMessages();
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("Select a Message before changing read state.");
        }

        if (targets.Any(message => !message.IsRead))
        {
            await MarkSelectedReadAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await MarkSelectedUnreadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkSelectedUnreadAsync(CancellationToken cancellationToken = default)
    {
        var targets = ActionMessages();
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("Select a Message before marking it unread.");
        }

        foreach (var message in targets)
        {
            await _app
                .MarkInMailboxAsync(message.AccountId, message.MailboxId, message.Id, false, false, cancellationToken)
                .ConfigureAwait(false);
        }

        ApplyToListed(targets.Select(item => item.Id), item => item with { IsRead = false });
        await RefreshAfterFlagEditAsync(star: false, cancellationToken).ConfigureAwait(false);
    }

    public Task ToggleSelectedFlagAsync(CancellationToken cancellationToken = default)
    {
        var id = SelectedThreadId ?? SelectedMessageId;
        if (id is null)
        {
            throw new InvalidOperationException("Select a Message before flagging it.");
        }

        return ToggleFlagAsync(id.Value, cancellationToken);
    }

    public async Task ToggleFlagAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var thread = Threads.FirstOrDefault(item => item.Latest.Id == id)
            ?? Threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == id))
            ?? (CurrentThread() is { } open
                && open.Messages.Any(message => message.Id == id)
                    ? open
                    : null);
        var targets = thread is not null
            ? MatchingMembers(thread.Messages)
            : FindLoadedMessage(id) is { } loaded ? [loaded] : [];
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("Select a Message before flagging it.");
        }

        var flagged = !targets.Any(message => message.IsFlagged);
        foreach (var message in targets)
        {
            await _app
                .MarkInMailboxAsync(message.AccountId, message.MailboxId, message.Id, true, flagged, cancellationToken)
                .ConfigureAwait(false);
        }

        ApplyToListed(targets.Select(item => item.Id), item => item with { IsFlagged = flagged });
        await RefreshAfterFlagEditAsync(star: true, cancellationToken).ConfigureAwait(false);
    }

    public Task RefreshAfterAccountWorkAsync(CancellationToken cancellationToken = default) =>
        ReloadAfterSyncAsync(cancellationToken);

    private async Task ReloadUnifiedInboxListingAsync(CancellationToken cancellationToken)
    {
        var version = _listingVersion;
        var threads = await _app.ListUnifiedInboxThreadsAsync(cancellationToken).ConfigureAwait(false);
        ApplyListing(version, threads);
    }

    private async Task ReloadMailboxListingAsync(
        Guid accountId,
        Guid mailboxId,
        CancellationToken cancellationToken)
    {
        var version = _listingVersion;
        var threads = await _app.ListMailboxThreadsAsync(accountId, mailboxId, cancellationToken).ConfigureAwait(false);
        ApplyListing(version, threads);
    }

    private void ApplyThreadListing()
    {
        if (SelectedThreadId is { } threadId)
        {
            var anchor = SelectedMessageId ?? threadId;
            var thread = Threads.FirstOrDefault(item => item.Latest.Id == anchor)
                ?? Threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == anchor));
            if (thread is null)
            {
                SelectedThreadId = null;
                Messages = Threads.Select(item => item.Latest).ToList();
            }
            else
            {
                SelectedThreadId = thread.Latest.Id;
                Messages = thread.Messages;
                _conversationMembers = null;
            }

            return;
        }

        Messages = Threads.Select(item => item.Latest).ToList();
    }

    public async Task<IReadOnlyList<MailboxInfo>> ListMoveDestinationsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!ShowingUnifiedInbox && SelectedAccountId is { } accountId)
        {
            var scoped = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
            return await WithRecentMoveDestinationsAsync(scoped, cancellationToken).ConfigureAwait(false);
        }

        var ownerId = CurrentThread()?.Latest.AccountId
            ?? FindLoadedMessage(SelectedMessageId)?.AccountId;
        if (ownerId is null)
        {
            throw new InvalidOperationException("Select a Message before moving it.");
        }

        var listed = await _app.ListMailboxesAsync(ownerId.Value, cancellationToken).ConfigureAwait(false);
        return await WithRecentMoveDestinationsAsync(listed, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<Guid> RecentMoveMailboxIds => _recentMoveMailboxIds;

    // Snapshot the visible scope before opening a modal. Account sync can
    // replace the selection and even the membership of a conversation.
    internal Action CaptureSelectionCheck(bool includeMessages = false)
    {
        var account = SelectedAccountId;
        var mailbox = SelectedMailboxId;
        var displayed = account is { } a && mailbox is { } b ? ObservedMailbox(a, b) : null;
        var reading = SelectedMessageId;
        var messages = includeMessages ? CaptureRelocateSelection() : null;
        return () =>
        {
            if (account != SelectedAccountId || mailbox != SelectedMailboxId
                || (includeMessages && reading != SelectedMessageId))
                throw new InvalidOperationException("Selection changed. Review it before retrying.");
            if (displayed != null) CheckDestination(displayed);
            if (messages == null) return;
            if (!messages.Select(m => m.MessageId).SequenceEqual(CaptureRelocateSelection().Select(m => m.MessageId)))
                throw new InvalidOperationException("Conversation changed. Review it before retrying.");
            foreach (var item in messages) CheckDestination(item.Source);
        };
    }

    internal void CheckDestination(MailboxInfo displayed)
    {
        var current = ObservedMailbox(displayed.AccountId, displayed.Id);
        if (current.Path != displayed.Path || current.UidValidity != displayed.UidValidity
            || current.Role != displayed.Role)
            throw new InvalidOperationException("Mailbox changed. Sync and select it again.");
    }

    private MailboxInfo ObservedMailbox(Guid accountId, Guid mailboxId) =>
        Mailboxes.Concat(AllMailboxes).FirstOrDefault(b => b.AccountId == accountId && b.Id == mailboxId)
        ?? throw new InvalidOperationException("Mailbox changed. Sync and select it again.");

    private MailboxInfo ObservedRole(Guid accountId, MailboxRole role) =>
        Mailboxes.Concat(AllMailboxes).FirstOrDefault(b => b.AccountId == accountId && b.Role == role)
        ?? throw new InvalidOperationException($"This Account has no {role} Mailbox. Sync and try again.");

    public async Task MoveSelectedToMailboxAsync(
        Guid destinationMailboxId,
        CancellationToken cancellationToken = default)
    {
        var neighborId = NeighborThreadId();
        var items = CaptureRelocateSelection();
        var sourceMailboxId = CaptureSourceMailboxId();
        var transfers = items.Select(item => (item, target: ObservedMailbox(item.Source.AccountId, destinationMailboxId)))
            .ToArray();
        foreach (var ((sourceBox, messageId), target) in transfers)
        {
            await _app.MoveMessageAsync(sourceBox, messageId, target, cancellationToken)
                .ConfigureAwait(false);
        }

        if (sourceMailboxId is { } source && source != destinationMailboxId)
        {
            await RememberRecentMoveAsync(destinationMailboxId, cancellationToken).ConfigureAwait(false);
        }

        await ReloadAfterRelocateAsync(neighborId, cancellationToken).ConfigureAwait(false);
    }

    public async Task CopySelectedToMailboxAsync(
        Guid destinationMailboxId,
        CancellationToken cancellationToken = default)
    {
        var items = CaptureRelocateSelection();
        var sourceMailboxId = CaptureSourceMailboxId();
        // A thread can be partially copied. Check the whole selection before
        // sending the first command so earlier successes are not replayed.
        var transfers = items.Select(item => (item, target: ObservedMailbox(item.Source.AccountId, destinationMailboxId)))
            .ToArray();
        foreach (var group in items.GroupBy(item => item.Source.AccountId))
        {
            var ids = group.Select(item => item.MessageId).ToArray();
            if (await _app.RequiresTransferReviewAsync(group.Key, ids, cancellationToken).ConfigureAwait(false))
                throw new CopyUnconfirmedException(new InvalidOperationException("Transfer needs reconciliation."));
        }

        foreach (var ((sourceBox, messageId), target) in transfers)
        {
            try
            {
                await _app.CopyMessageAsync(sourceBox, messageId, target, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not CopyUnconfirmedException)
            {
                if (await _app.RequiresTransferReviewAsync(sourceBox.AccountId, [messageId], CancellationToken.None)
                        .ConfigureAwait(false))
                    throw new CopyUnconfirmedException(ex);
                throw;
            }
        }

        if (sourceMailboxId is { } source && source != destinationMailboxId)
        {
            await RememberRecentMoveAsync(destinationMailboxId, cancellationToken).ConfigureAwait(false);
        }

        await RefreshAllMailboxesAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task MoveSelectedToTrashAsync(CancellationToken cancellationToken = default) =>
        MoveToRoleAsync(MailboxRole.Trash, null, cancellationToken);

    public Task RestoreSelectedFromTrashAsync(CancellationToken cancellationToken = default) =>
        MoveToRoleAsync(MailboxRole.Inbox, MailboxRole.Trash, cancellationToken);

    public Task MoveSelectedToJunkAsync(CancellationToken cancellationToken = default) =>
        MoveToRoleAsync(MailboxRole.Junk, null, cancellationToken);

    public Task MoveSelectedToArchiveAsync(CancellationToken cancellationToken = default) =>
        MoveToRoleAsync(MailboxRole.Archive, null, cancellationToken);

    public Task RestoreSelectedFromJunkAsync(CancellationToken cancellationToken = default) =>
        MoveToRoleAsync(MailboxRole.Inbox, MailboxRole.Junk, cancellationToken);

    private async Task MoveToRoleAsync(MailboxRole role, MailboxRole? from, CancellationToken cancellationToken)
    {
        var transfers = CaptureRelocateSelection()
            .Select(item => (item, target: ObservedRole(item.Source.AccountId, role))).ToArray();
        if (from.HasValue && transfers.Any(t => t.item.Source.Role != from))
            throw new InvalidOperationException($"Message is not in {from}. Sync before retrying.");
        var neighbor = NeighborThreadId();
        foreach (var ((source, messageId), target) in transfers)
        {
            await _app.MoveMessageAsync(source, messageId, target, cancellationToken).ConfigureAwait(false);
        }
        await ReloadAfterRelocateAsync(neighbor, cancellationToken).ConfigureAwait(false);
    }

    public async Task PermanentlyDeleteSelectedAsync(CancellationToken cancellationToken = default)
    {
        foreach (var (source, messageId) in CaptureRelocateSelection())
        {
            await _app.PermanentlyDeleteMessageAsync(source, messageId, cancellationToken)
                .ConfigureAwait(false);
        }

        await ReloadAfterRelocateAsync(NeighborThreadId(), cancellationToken).ConfigureAwait(false);
    }

    public Task EmptyTrashAsync(CancellationToken cancellationToken = default) =>
        EmptyRoleMailboxAsync(
            MailboxRole.Trash,
            "Select an Account before emptying Trash.",
            cancellationToken);

    public Task EmptyJunkAsync(CancellationToken cancellationToken = default) =>
        EmptyRoleMailboxAsync(
            MailboxRole.Junk,
            "Select an Account before emptying Junk.",
            cancellationToken);

    private async Task EmptyRoleMailboxAsync(
        MailboxRole role,
        string missingAccountMessage,
        CancellationToken cancellationToken)
    {
        if (SelectedAccountId is not { } accountId)
        {
            throw new InvalidOperationException(missingAccountMessage);
        }

        await _app.EmptyMailboxAsync(ObservedRole(accountId, role), cancellationToken).ConfigureAwait(false);

        ClearMessageDetail();
        if (ShowingUnifiedInbox)
        {
            await ReloadUnifiedInboxListingAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (SelectedMailboxId is { } mailboxId)
        {
            await ReloadMailboxListingAsync(accountId, mailboxId, cancellationToken).ConfigureAwait(false);
            Mailboxes = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
        }

        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string OmittedAttachmentMessage =
        "This attachment was omitted because it is over the size limit.";

    private bool RejectOmittedAttachment(AttachmentInfo attachment)
    {
        if (!attachment.ContentOmitted)
        {
            return false;
        }

        AttachmentOpenError = OmittedAttachmentMessage;
        return true;
    }

    public async Task OpenAttachmentAsync(
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        AttachmentOpenError = null;

        var attachment = ThreadAttachments.FirstOrDefault(item => item.Id == attachmentId)
            ?? Attachments.FirstOrDefault(item => item.Id == attachmentId);
        if (attachment is null)
        {
            AttachmentOpenError = "Attachment is not available.";
            return;
        }

        if (RejectOmittedAttachment(attachment))
        {
            return;
        }

        var content = await _app
            .OpenAttachmentAsync(attachment.AccountId, attachmentId, cancellationToken)
            .ConfigureAwait(false);
        if (content is null)
        {
            AttachmentOpenError = "Attachment is not available.";
            return;
        }

        var opener = HostBootstrap.OpenDownloadedAttachment
            ?? throw new InvalidOperationException(
                "HostBootstrap.OpenDownloadedAttachment was not set by the Host.");

        try
        {
            await opener
                .OpenAsync(content.FileName, content.ContentType, content.Content, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OpenAttachmentException ex)
        {
            AttachmentOpenError = ex.Message;
        }
    }

    public async Task SaveAttachmentAsync(
        Guid attachmentId,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        AttachmentOpenError = null;

        var attachment = ThreadAttachments.FirstOrDefault(item => item.Id == attachmentId)
            ?? Attachments.FirstOrDefault(item => item.Id == attachmentId);
        if (attachment is null)
        {
            AttachmentOpenError = "Attachment is not available.";
            return;
        }

        if (RejectOmittedAttachment(attachment))
        {
            return;
        }

        var content = await _app
            .OpenAttachmentAsync(attachment.AccountId, attachmentId, cancellationToken)
            .ConfigureAwait(false);
        if (content is null)
        {
            AttachmentOpenError = "Attachment is not available.";
            return;
        }

        await destination.WriteAsync(content.Content, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> MaterializeAttachmentAsync(
        Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        AttachmentOpenError = null;
        var attachment = ThreadAttachments.FirstOrDefault(item => item.Id == attachmentId)
            ?? Attachments.FirstOrDefault(item => item.Id == attachmentId);
        if (attachment is null)
        {
            AttachmentOpenError = "Attachment is not available.";
            return null;
        }

        if (RejectOmittedAttachment(attachment))
        {
            return null;
        }

        var content = await _app
            .OpenAttachmentAsync(attachment.AccountId, attachmentId, cancellationToken)
            .ConfigureAwait(false);
        if (content is null)
        {
            AttachmentOpenError = "Attachment is not available.";
            return null;
        }

        return await FileOutput.CreateDragAsync(content.FileName,
            (stream, token) => stream.WriteAsync(content.Content.AsMemory(), token).AsTask(), cancellationToken)
            .ConfigureAwait(false);
    }

    public string SelectedMessageEmlFileName()
    {
        var subject = Conversation.FirstOrDefault(card => card.IsSelected)?.Message.Subject
            ?? Messages.FirstOrDefault(item => item.Id == SelectedMessageId)?.Subject
            ?? CurrentThread()?.Latest.Subject;
        return MessageRfc822.FileName(subject);
    }

    public async Task<string?> MaterializeMessageEmlAsync(
        Guid accountId,
        Guid messageId,
        string? subject,
        CancellationToken cancellationToken = default)
    {
        return await FileOutput.CreateDragAsync(MessageRfc822.FileName(subject),
            (stream, token) => _app.WriteMessageRfc822Async(accountId, messageId, stream, token), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ExportSelectedMessageAsync(
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var message = Conversation.FirstOrDefault(card => card.IsSelected)?.Message
            ?? Messages.FirstOrDefault(item => item.Id == SelectedMessageId)
            ?? CurrentThread()?.Latest
            ?? throw new InvalidOperationException("Select a Message before saving it.");
        await _app
            .WriteMessageRfc822Async(message.AccountId, message.Id, destination, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> ReadSelectedMessageSourceAsync(CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream();
        await ExportSelectedMessageAsync(stream, cancellationToken).ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public async Task<int> SaveAllAttachmentsAsync(
        string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        var version = ReadingVersion;
        AttachmentOpenError = null;
        var attachments = (ThreadAttachments.Count > 0 ? ThreadAttachments : Attachments).ToArray();
        var saved = 0;
        try
        {
            foreach (var attachment in attachments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attachment.ContentOmitted) continue;
                try
                {
                    var content = await _app.OpenAttachmentAsync(attachment.AccountId, attachment.Id, cancellationToken)
                        .ConfigureAwait(false);
                    if (content is null) continue;
                    await FileOutput.SaveUniqueAsync(directory, attachment.FileName,
                        (stream, token) => stream.WriteAsync(content.Content.AsMemory(), token).AsTask(), cancellationToken)
                        .ConfigureAwait(false);
                    saved++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // A failed part must not hide other available files.
                }
            }

            return saved;
        }
        finally
        {
            if (saved < attachments.Length && ReadingVersion == version)
                AttachmentOpenError = $"Saved {saved} of {attachments.Length} attachments. "
                    + (cancellationToken.IsCancellationRequested ? "Save cancelled."
                        : "Some files are unavailable or could not be written.");
        }
    }

    private void RefreshAuthenticationFailurePrompt()
    {
        var requiring = AccountStatuses
            .Where(row => row.Status.RequiresSignIn)
            .ToList();

        _dismissedAuthenticationFailureAccountIds.RemoveWhere(
            id => requiring.All(row => row.Account.Id != id));

        var next = requiring.FirstOrDefault(row =>
            !_dismissedAuthenticationFailureAccountIds.Contains(row.Account.Id));

        AuthenticationFailurePrompt = next is null
            ? null
            : new AuthenticationFailurePrompt(
                next.Account.Id,
                next.Account.DisplayName,
                next.Account.CredentialKind == CredentialKind.OAuth
                    ? AuthenticationFailureAction.Reauthorize
                    : AuthenticationFailureAction.EditAccount);
    }

    private void ClearMessageDetail()
    {
        Interlocked.Increment(ref _readingVersion);
        SelectedMessageId = null;
        BodyText = null;
        BodyHtml = null;
        BodyUnavailable = false;
        SelectedToAddresses = [];
        SelectedCcAddresses = [];
        Attachments = [];
        ThreadAttachments = [];
        Conversation = [];
        _conversationMembers = null;
        AttachmentOpenError = null;
    }

    public async Task ShowOutboxAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var navigation = BeginNavigation();
        SelectedAccountId = accountId;
        SelectedMailboxId = null;
        SelectedThreadId = null;
        ShowingUnifiedInbox = false;
        ShowingOutbox = true;
        var chipFilter = MessageSearch.KeepChipFilter(SearchQuery, outbox: true);
        SearchQuery = string.Empty;
        Messages = [];
        Threads = [];
        ClearMessageDetail();
        var boxes = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (SelectedAccountId == accountId)
        {
            Mailboxes = boxes;
        }
        await RefreshOutboxCountsAsync(cancellationToken).ConfigureAwait(false);
        if (navigation != _listingVersion) return;
        await PersistNavAsync(cancellationToken).ConfigureAwait(false);
        if (navigation != _listingVersion) return;
        await ReapplyChipFilterAsync(chipFilter, cancellationToken).ConfigureAwait(false);
    }

    public async Task SyncCurrentScopeAsync(CancellationToken cancellationToken = default)
    {
        List<Guid> accountIds;
        lock (_listingGate)
        {
            // A removed saved scope has no owner. Only an explicitly unified
            // listing may flush more than one account's Outbox.
            if (ShowingUnifiedInbox) accountIds = Accounts.Select(account => account.Id).ToList();
            else if (SelectedAccountId is { } owner) accountIds = [owner];
            else return;
        }

        foreach (var accountId in accountIds)
        {
            await _app.SendNowAsync(accountId, cancellationToken).ConfigureAwait(false);
            await _app.SyncNowAsync(accountId, cancellationToken).ConfigureAwait(false);
        }

        await ReloadAfterSyncAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SyncAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await _app.SendNowAsync(accountId, cancellationToken).ConfigureAwait(false);
        await _app.SyncNowAsync(accountId, cancellationToken).ConfigureAwait(false);
        await ReloadAfterSyncAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReloadAfterSyncAsync(CancellationToken cancellationToken)
    {
        var version = _listingVersion;
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        await RefreshRejectedBatchAsync(cancellationToken).ConfigureAwait(false);
        lock (_listingGate)
        {
            if (_searchPending)
            {
                ++_searchDataVersion;
                _refreshOwed = true;
                return;
            }
            if (version != _listingVersion) return;
        }

        if (ShowingOutbox || (!ShowingUnifiedInbox && SelectedMailboxId is null))
        {
            lock (_listingGate)
            {
                if (version != _listingVersion || SelectedAccountId is not { } account) return;
                Mailboxes = AllMailboxes.Where(m => m.AccountId == account).ToList();
                // A newly added Account can be selected before it has any local
                // Mailboxes. Only finish that navigation if it is still current.
                if (_awaitingFirstInbox != account || ShowingOutbox || ShowingUnifiedInbox
                    || SelectedMailboxId.HasValue
                    || Mailboxes.FirstOrDefault(m => m.Role == MailboxRole.Inbox) is not { } first) return;
                SelectedMailboxId = first.Id;
                _awaitingFirstInbox = null;
            }

            await PersistNavAsync(cancellationToken).ConfigureAwait(false);
            if (version != _listingVersion) return;
        }

        var reading = SelectedMessageId;
        await ReloadListingAsync(cancellationToken).ConfigureAwait(false);
        if (reading.HasValue && reading == SelectedMessageId && Conversation.Count != ConversationSource().Count)
            await RefreshConversationAsync(cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<ShellNavItem> BuildNavItems()
    {
        var unifiedUnread = Accounts.Sum(account => account.UnreadCount);
        var items = new List<ShellNavItem>
        {
            new()
            {
                Kind = ShellNavKind.Favorites,
                Title = "Favorites",
                Children = BuildFavoriteNavItems(),
            },
            new()
            {
                Kind = ShellNavKind.UnifiedInbox,
                Title = "Unified Inbox",
                UnreadCount = unifiedUnread,
            },
        };

        foreach (var row in AccountStatuses)
        {
            var children = MailShellFormatting
                .MailboxNavTree(AllMailboxes.Where(mailbox => mailbox.AccountId == row.Account.Id))
                .ToList();

            children.Add(new ShellNavItem
            {
                Kind = ShellNavKind.Outbox,
                Title = "Outbox",
                AccountId = row.Account.Id,
                OutboxCount = OutboxCounts.GetValueOrDefault(row.Account.Id),
                OutboxFailedCount = OutboxFailedCounts.GetValueOrDefault(row.Account.Id),
            });

            items.Add(new ShellNavItem
            {
                Kind = ShellNavKind.Account,
                Title = row.Account.DisplayName,
                Flags = row.Flags,
                RequiresSignIn = row.Status.RequiresSignIn,
                AccountId = row.Account.Id,
                UnreadCount = row.Account.UnreadCount,
                SyncState = row.Status.State,
                Children = children,
            });
        }

        ApplyNavExpansion(items);
        return items;
    }

    public IReadOnlyList<Guid> FavoriteMailboxIds => _favoriteMailboxIds;

    public IReadOnlyList<string> RecentSearches => _recentSearches;

    public bool IsFavorite(Guid mailboxId) => _favoriteMailboxIds.Contains(mailboxId);

    public async Task PinFavoriteAsync(
        Guid mailboxId,
        int index = 0,
        CancellationToken cancellationToken = default)
    {
        await EnsureFavoritesAsync(cancellationToken).ConfigureAwait(false);
        if (_favoriteMailboxIds.Contains(mailboxId)
            || AllMailboxes.All(item => item.Id != mailboxId))
        {
            return;
        }

        var dest = Math.Clamp(index, 0, _favoriteMailboxIds.Count);
        _favoriteMailboxIds.Insert(dest, mailboxId);
        if (_favoriteMailboxIds.Count > 15)
        {
            _favoriteMailboxIds.RemoveRange(15, _favoriteMailboxIds.Count - 15);
        }

        await PersistFavoritesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UnpinFavoriteAsync(Guid mailboxId, CancellationToken cancellationToken = default)
    {
        await EnsureFavoritesAsync(cancellationToken).ConfigureAwait(false);
        if (!_favoriteMailboxIds.Remove(mailboxId))
        {
            return;
        }

        await PersistFavoritesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MoveFavoriteAsync(
        Guid mailboxId,
        int index,
        CancellationToken cancellationToken = default)
    {
        await EnsureFavoritesAsync(cancellationToken).ConfigureAwait(false);
        var current = _favoriteMailboxIds.IndexOf(mailboxId);
        if (current < 0 || _favoriteMailboxIds.Count == 0)
        {
            return;
        }

        var dest = Math.Clamp(index, 0, _favoriteMailboxIds.Count - 1);
        if (dest == current)
        {
            return;
        }

        _favoriteMailboxIds.RemoveAt(current);
        _favoriteMailboxIds.Insert(dest, mailboxId);
        await PersistFavoritesAsync(cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<ShellNavItem> BuildFavoriteNavItems()
    {
        var manyAccounts = Accounts.Count > 1;
        var names = Accounts.ToDictionary(account => account.Id, account => account.DisplayName);
        var byId = AllMailboxes.ToDictionary(item => item.Id);
        var children = new List<ShellNavItem>();
        foreach (var id in _favoriteMailboxIds)
        {
            if (!byId.TryGetValue(id, out var mailbox))
            {
                continue;
            }

            children.Add(new ShellNavItem
            {
                Kind = ShellNavKind.Mailbox,
                Title = MailShellFormatting.MailboxPickerLabel(
                    mailbox,
                    manyAccounts ? names.GetValueOrDefault(mailbox.AccountId) : null),
                AccountId = mailbox.AccountId,
                MailboxId = mailbox.Id,
                Role = mailbox.Role,
                UnreadCount = mailbox.UnreadCount,
                IsFavoritePin = true,
            });
        }

        return children;
    }

    private async Task EnsureFavoritesAsync(CancellationToken cancellationToken)
    {
        if (_favoritesLoaded)
        {
            return;
        }

        _favoritesLoaded = true;
        var raw = await _app
            .GetPreferenceAsync(FavoritesPreferenceKey, cancellationToken)
            .ConfigureAwait(false);
        _favoriteMailboxIds = DecodeGuidList(raw);
    }

    public async Task ForgetRecentSearchAsync(string? query, CancellationToken cancellationToken = default)
    {
        await EnsureRecentSearchesAsync(cancellationToken).ConfigureAwait(false);
        var next = MailShellFormatting.RemoveRecentSearch(_recentSearches, query);
        if (next.Count == _recentSearches.Count)
        {
            return;
        }

        _recentSearches = next.ToList();
        await PersistRecentSearchesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RememberRecentSearchAsync(string? query, CancellationToken cancellationToken = default)
    {
        await EnsureRecentSearchesAsync(cancellationToken).ConfigureAwait(false);
        var next = MailShellFormatting.PushRecentSearch(_recentSearches, query);
        if (next.Count == _recentSearches.Count
            && next.SequenceEqual(_recentSearches, StringComparer.Ordinal))
        {
            return;
        }

        _recentSearches = next.ToList();
        await PersistRecentSearchesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureRecentSearchesAsync(CancellationToken cancellationToken)
    {
        if (_recentSearchesLoaded)
        {
            return;
        }

        _recentSearchesLoaded = true;
        var raw = await _app
            .GetPreferenceAsync(RecentSearchPreferenceKey, cancellationToken)
            .ConfigureAwait(false);
        _recentSearches = MailShellFormatting.DecodeRecentSearches(raw);
    }

    private Task PersistRecentSearchesAsync(CancellationToken cancellationToken) =>
        _app.SetPreferenceAsync(
            RecentSearchPreferenceKey,
            MailShellFormatting.EncodeRecentSearches(_recentSearches),
            cancellationToken);

    private Task PersistFavoritesAsync(CancellationToken cancellationToken) =>
        _app.SetPreferenceAsync(
            FavoritesPreferenceKey,
            string.Join(';', _favoriteMailboxIds.Select(id => id.ToString("D"))),
            cancellationToken);

    public async Task SetNavExpandedAsync(
        ShellNavItem item,
        bool expanded,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await EnsureCollapsedNavAsync(cancellationToken).ConfigureAwait(false);
        var key = MailShellFormatting.NavPersistenceKey(item);
        if (key.Length == 0)
        {
            return;
        }

        var changed = expanded ? _collapsedNav.Remove(key) : _collapsedNav.Add(key);
        if (!changed)
        {
            return;
        }

        item.IsExpanded = expanded;
        await _app
            .SetPreferenceAsync(
                CollapsedNavPreferenceKey,
                string.Join(';', _collapsedNav),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private void ApplyNavExpansion(IReadOnlyList<ShellNavItem> items)
    {
        foreach (var item in items)
        {
            var key = MailShellFormatting.NavPersistenceKey(item);
            item.IsExpanded = key.Length == 0 || !_collapsedNav.Contains(key);
            if (item.Children.Count > 0)
            {
                ApplyNavExpansion(item.Children);
            }
        }
    }

    private async Task EnsureCollapsedNavAsync(CancellationToken cancellationToken)
    {
        if (_collapsedNavLoaded)
        {
            return;
        }

        _collapsedNavLoaded = true;
        var raw = await _app
            .GetPreferenceAsync(CollapsedNavPreferenceKey, cancellationToken)
            .ConfigureAwait(false);
        _collapsedNav = new HashSet<string>(
            (raw ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.Ordinal);
    }

    private async Task RefreshAllMailboxesAsync(CancellationToken cancellationToken)
    {
        var all = new List<MailboxInfo>();
        foreach (var account in Accounts)
        {
            var listed = await _app.ListMailboxesAsync(account.Id, cancellationToken).ConfigureAwait(false);
            all.AddRange(listed);
        }

        AllMailboxes = all;
    }

    private async Task RefreshOutboxCountsAsync(CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, int>();
        var failed = new Dictionary<Guid, int>();
        foreach (var account in Accounts)
        {
            var items = await _app.ListOutboxAsync(account.Id, cancellationToken).ConfigureAwait(false);
            counts[account.Id] = items.Count;
            failed[account.Id] = items.Count(item => item.NeedsAttention);
        }

        OutboxCounts = counts;
        OutboxFailedCounts = failed;
    }

    public IReadOnlyList<ConversationCard> Conversation { get; private set; } = [];

    public bool ConversationExpanded { get; private set; }

    private readonly HashSet<Guid> _expandedConversationIds = [];

    private IReadOnlyList<MessageInfo>? _conversationMembers;

    private List<Guid> _recentMoveMailboxIds = [];

    private bool _recentMovesLoaded;

    private HashSet<string> _collapsedNav = new(StringComparer.Ordinal);

    private bool _collapsedNavLoaded;

    private List<Guid> _favoriteMailboxIds = [];

    private bool _favoritesLoaded;

    private List<string> _recentSearches = [];

    private bool _recentSearchesLoaded;

    private Dictionary<string, Guid> _lastThreadByNav = new(StringComparer.Ordinal);

    public async Task OpenSearchHitAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        await SelectMessageAsync(messageId, cancellationToken).ConfigureAwait(false);
        if (SelectedMessageId != messageId) return;
        var hit = RequireLoadedMessage(messageId);
        var thread = Threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == messageId));
        if (thread is null)
        {
            var threads = await _app
                .ListMailboxThreadsAsync(hit.AccountId, hit.MailboxId, cancellationToken)
                .ConfigureAwait(false);
            if (SelectedMessageId != messageId) return;
            thread = threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == messageId));
        }
        _conversationMembers = thread?.Messages ?? [hit];
        var unread = MatchingMembers(_conversationMembers).Where(message => !message.IsRead).ToList();
        foreach (var message in unread)
        {
            await _app
                .MarkInMailboxAsync(message.AccountId, message.MailboxId, message.Id, false, true,
                    cancellationToken, localOnly: true)
                .ConfigureAwait(false);
        }

        if (unread.Count > 0)
        {
            ApplyToListed(unread.Select(message => message.Id), item => item with { IsRead = true });
            await RefreshAfterFlagEditAsync(star: false, cancellationToken).ConfigureAwait(false);
        }

        await RefreshConversationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetConversationExpandedAsync(
        bool expanded,
        CancellationToken cancellationToken = default)
    {
        ConversationExpanded = expanded;
        foreach (var id in ConversationSource().Select(message => message.Id))
        {
            if (expanded)
            {
                _expandedConversationIds.Add(id);
            }
            else
            {
                _expandedConversationIds.Remove(id);
            }
        }

        await RefreshConversationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshConversationAsync(CancellationToken cancellationToken = default)
    {
        var revision = Volatile.Read(ref _readingVersion);
        var selectedId = SelectedMessageId;
        var threadId = SelectedThreadId;
        var needle = MailShellFormatting.SearchHighlightNeedle(SearchQuery);
        var cards = new List<ConversationCard>();
        var threadAttachments = new List<AttachmentInfo>();
        var members = MailShellFormatting.OrderConversationMessages(ConversationSource(), ConversationNewestFirst);
        var contents = await _app.ReadConversationAsync(members, cancellationToken).ConfigureAwait(false);
        foreach (var message in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var detail = contents.GetValueOrDefault((message.AccountId, message.Id));
            var body = detail?.Text;
            var html = detail?.Html;
            var attachments = detail?.Attachments ?? [];
            threadAttachments.AddRange(attachments);
            cards.Add(new ConversationCard
            {
                Message = message,
                Sender = MailShellFormatting.Sender(message.FromAddress),
                DateLabel = MailShellFormatting.DateLabel(message.ReceivedAt),
                ToLine = MailShellFormatting.Recipients("To: ", message.ToAddresses),
                CcLine = MailShellFormatting.Recipients("Cc: ", message.CcAddresses),
                BccLine = MailShellFormatting.Recipients("Bcc: ", message.BccAddresses),
                ReplyToLine = MailShellFormatting.Recipients("Reply-To: ", message.ReplyToAddresses),
                HasRemoteImages = HtmlRemoteContentPolicy.HasRemoteImages(html),
                BodyUnavailable = detail?.BodyUnavailable ?? true,
                BodyText = body ?? string.Empty,
                BodyHtml = html,
                IsSelected = message.Id == selectedId,
                ConversationExpanded = ConversationExpanded,
                Attachments = attachments,
                SearchNeedle = needle,
            });
        }

        if (revision != Volatile.Read(ref _readingVersion) || SelectedMessageId != selectedId
            || (selectedId is null && SelectedThreadId != threadId)) return;
        ThreadAttachments = threadAttachments;
        Conversation = cards;
    }

    // A batch may flag or remove a sibling of the open Message. Keep the reader
    // and its attachment commands in step with the list without reloading bodies.
    private void RefreshListedCards()
    {
        if (Conversation.Count == 0) return;
        var current = ConversationSource().ToDictionary(m => m.Id);
        Conversation = Conversation.Where(card => current.ContainsKey(card.Message.Id))
            .Select(card => card with { Message = current[card.Message.Id] }).ToArray();
        ThreadAttachments = ThreadAttachments.Where(a => current.ContainsKey(a.MessageId)).ToArray();
    }

    private void ApplyToListed(IEnumerable<Guid> messageIds, Func<MessageInfo, MessageInfo> change)
    {
        var ids = messageIds.ToHashSet();
        Messages = Messages
            .Select(item => ids.Contains(item.Id) ? change(item) : item)
            .ToList();
        if (_conversationMembers is { Count: > 0 } members)
        {
            _conversationMembers = members
                .Select(item => ids.Contains(item.Id) ? change(item) : item)
                .ToList();
        }

        Threads = Threads
            .Select(thread =>
            {
                if (thread.Messages.All(message => !ids.Contains(message.Id))
                    && !ids.Contains(thread.Latest.Id))
                {
                    return thread;
                }

                var messages = thread.Messages
                    .Select(item => ids.Contains(item.Id) ? change(item) : item)
                    .ToList();
                var latest = messages.FirstOrDefault(item => item.Id == thread.Latest.Id)
                    ?? (ids.Contains(thread.Latest.Id) ? change(thread.Latest) : thread.Latest);
                return new MessageThreadInfo(latest, messages);
            })
            .ToList();
        RefreshListedCards();
    }

    private IReadOnlyList<(MailboxInfo Source, Guid MessageId)> CaptureRelocateSelection()
    {
        var messages = ActionMessages();
        if (messages.Count == 0) throw new InvalidOperationException("Select a Message before moving it.");
        return messages.Select(item => (ObservedMailbox(item.AccountId, item.MailboxId), item.Id)).ToList();
    }

    private Guid? CaptureSourceMailboxId() =>
        CurrentThread()?.Latest.MailboxId
        ?? FindLoadedMessage(SelectedMessageId)?.MailboxId;

    private async Task EnsureRecentMovesAsync(CancellationToken cancellationToken)
    {
        if (_recentMovesLoaded)
        {
            return;
        }

        _recentMovesLoaded = true;
        var raw = await _app
            .GetPreferenceAsync(RecentMovePreferenceKey, cancellationToken)
            .ConfigureAwait(false);
        _recentMoveMailboxIds = DecodeGuidList(raw);
    }

    private async Task RememberRecentMoveAsync(Guid mailboxId, CancellationToken cancellationToken)
    {
        await EnsureRecentMovesAsync(cancellationToken).ConfigureAwait(false);
        _recentMoveMailboxIds.Remove(mailboxId);
        _recentMoveMailboxIds.Insert(0, mailboxId);
        if (_recentMoveMailboxIds.Count > 5)
        {
            _recentMoveMailboxIds.RemoveRange(5, _recentMoveMailboxIds.Count - 5);
        }

        await _app
            .SetPreferenceAsync(
                RecentMovePreferenceKey,
                string.Join(';', _recentMoveMailboxIds.Select(id => id.ToString("D"))),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<MailboxInfo>> WithRecentMoveDestinationsAsync(
        IReadOnlyList<MailboxInfo> listed,
        CancellationToken cancellationToken)
    {
        await EnsureRecentMovesAsync(cancellationToken).ConfigureAwait(false);
        if (_recentMoveMailboxIds.Count == 0)
        {
            return listed;
        }

        var byId = listed.ToDictionary(item => item.Id);
        var recent = new List<MailboxInfo>();
        foreach (var id in _recentMoveMailboxIds)
        {
            if (byId.TryGetValue(id, out var mailbox))
            {
                recent.Add(mailbox);
            }
        }

        var recentIds = recent.Select(item => item.Id).ToHashSet();
        return recent.Concat(listed.Where(item => !recentIds.Contains(item.Id))).ToList();
    }

    internal static List<Guid> DecodeGuidList(string? raw)
    {
        var ids = new List<Guid>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ids;
        }

        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Guid.TryParse(part, out var id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private Guid? NeighborThreadId()
    {
        if (SelectedThreadId is not { } threadId || Threads.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(SearchQuery) && !ShowingOutbox)
            {
                return NeighborSearchHitId();
            }

            return null;
        }

        var index = -1;
        for (var i = 0; i < Threads.Count; i++)
        {
            if (Threads[i].Latest.Id == threadId
                || Threads[i].Messages.Any(message => message.Id == threadId))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return null;
        }

        if (index + 1 < Threads.Count)
        {
            return Threads[index + 1].Latest.Id;
        }

        if (index > 0)
        {
            return Threads[index - 1].Latest.Id;
        }

        return null;
    }

    private Guid? NeighborSearchHitId()
    {
        if (Messages.Count == 0)
        {
            return null;
        }

        var conversationIds = ConversationSource().Select(item => item.Id).ToHashSet();
        if (SelectedMessageId is { } selected)
        {
            conversationIds.Add(selected);
        }

        var index = -1;
        for (var i = 0; i < Messages.Count; i++)
        {
            if (conversationIds.Contains(Messages[i].Id))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return Messages[0].Id;
        }

        for (var i = index + 1; i < Messages.Count; i++)
        {
            if (!conversationIds.Contains(Messages[i].Id))
            {
                return Messages[i].Id;
            }
        }

        for (var i = index - 1; i >= 0; i--)
        {
            if (!conversationIds.Contains(Messages[i].Id))
            {
                return Messages[i].Id;
            }
        }

        return null;
    }

    private async Task ReloadListingAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(SearchQuery) && !ShowingOutbox)
        {
            await SearchCoreAsync(SearchQuery, refresh: true, cancellationToken).ConfigureAwait(false);
            if (SelectedAccountId is { } searchAccountId)
            {
                Mailboxes = await _app
                    .ListMailboxesAsync(searchAccountId, cancellationToken)
                    .ConfigureAwait(false);
            }

            return;
        }

        if (ShowingUnifiedInbox)
        {
            await ReloadUnifiedInboxListingAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (SelectedAccountId is { } accountId && SelectedMailboxId is { } mailboxId)
        {
            await ReloadMailboxListingAsync(accountId, mailboxId, cancellationToken).ConfigureAwait(false);
            Mailboxes = await _app.ListMailboxesAsync(accountId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReloadAfterRelocateAsync(Guid? neighborThreadId, CancellationToken cancellationToken)
    {
        ClearMessageDetail();
        await ReloadListingAsync(cancellationToken).ConfigureAwait(false);
        await LoadAccountsAsync(cancellationToken).ConfigureAwait(false);
        await RestoreNeighborAsync(neighborThreadId, cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreNeighborAsync(Guid? neighborId, CancellationToken cancellationToken)
    {
        if (neighborId is not { } id)
        {
            return;
        }

        var neighbor = Threads.FirstOrDefault(item => item.Latest.Id == id)
            ?? Threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == id));
        if (neighbor is not null)
        {
            if (_searchHits is not null)
            {
                await OpenListedThreadAsync(neighbor.Latest.Id, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (!await SelectThreadCoreAsync(neighbor.Latest.Id, cancellationToken).ConfigureAwait(false)) return;
            var selectId = neighbor.Messages.Any(message => message.Id == id) ? id : neighbor.Latest.Id;
            if (Messages.Any(message => message.Id == selectId))
            {
                await SelectMessageAsync(selectId, cancellationToken).ConfigureAwait(false);
            }

            await RefreshConversationAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery) && !ShowingOutbox)
        {
            var hit = Messages.FirstOrDefault(item => item.Id == id)
                ?? Messages.FirstOrDefault();
            if (hit is not null)
            {
                await OpenSearchHitAsync(hit.Id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task RevealInMailboxAsync(CancellationToken cancellationToken = default)
    {
        var message = FindLoadedMessage(SelectedMessageId) ?? CurrentThread()?.Latest ?? Messages.FirstOrDefault()
            ?? throw new InvalidOperationException("Select a Message before revealing its Mailbox.");

        var account = SelectAccountAsync(message.AccountId, cancellationToken);
        var navigation = NavigationVersion;
        await account.ConfigureAwait(false);
        if (navigation != NavigationVersion || SelectedAccountId != message.AccountId) return;
        // Reveal leaves the filter, including sticky chips. Keep the exact
        // reading target without marking the rest of the thread read.
        SearchQuery = string.Empty;
        var mailbox = SelectMailboxAsync(message.MailboxId, restoreThread: false, cancellationToken);
        navigation = NavigationVersion;
        await mailbox.ConfigureAwait(false);
        if (navigation != NavigationVersion || SelectedMailboxId != message.MailboxId) return;
        var thread = Threads.FirstOrDefault(t => t.Messages.Any(member => member.Id == message.Id));
        if (thread is not null)
        {
            await RestoreReadingAsync(thread, thread.Messages.Single(m => m.Id == message.Id), cancellationToken)
                .ConfigureAwait(false);
            if (navigation == NavigationVersion && SelectedMessageId == message.Id)
                await RememberSelectedThreadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private MessageThreadInfo? CurrentThread()
    {
        if (SelectedThreadId is { } threadId)
        {
            var listed = Threads.FirstOrDefault(item => item.Latest.Id == threadId)
                ?? Threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == threadId));
            if (listed is not null)
            {
                return listed;
            }
        }

        if (_conversationMembers is { Count: > 0 } members)
        {
            var latest = members.MaxBy(item => item.ReceivedAt) ?? members[0];
            return new MessageThreadInfo(latest, members.ToList());
        }

        return null;
    }

    private async Task<bool> SelectMatchingThreadAsync(
        bool forward,
        Func<MessageThreadInfo, bool> matchThread,
        CancellationToken cancellationToken)
    {
        var index = -1;
        for (var i = 0; i < Threads.Count; i++)
        {
            if (Threads[i].Latest.Id == SelectedThreadId
                || Threads[i].Messages.Any(message => message.Id == SelectedThreadId))
            {
                index = i;
                break;
            }
        }

        if (forward)
        {
            for (var i = index + 1; i < Threads.Count; i++)
            {
                if (matchThread(Threads[i]))
                {
                    var latestId = Threads[i].Latest.Id;
                    await OpenListedThreadAsync(latestId, cancellationToken).ConfigureAwait(false);
                    return true;
                }
            }

            return false;
        }

        for (var i = index - 1; i >= 0; i--)
        {
            if (matchThread(Threads[i]))
            {
                var latestId = Threads[i].Latest.Id;
                await OpenListedThreadAsync(latestId, cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        return false;
    }

    private async Task SelectUnreadInAdjacentMailboxAsync(bool forward, CancellationToken cancellationToken)
    {
        if (ShowingOutbox
            || !(string.IsNullOrEmpty(SearchQuery) || MessageSearch.IsChipFilterOnly(SearchQuery)))
        {
            return;
        }

        var unreadByMailbox = AllMailboxes.ToDictionary(item => item.Id, item => item.UnreadCount);
        var items = MailShellFormatting.FlattenNav(BuildNavItems());
        var current = CurrentNavForUnreadWalk(items);
        while (true)
        {
            var next = MailShellFormatting.AdjacentUnreadMailbox(
                items,
                current,
                SelectedMailboxId,
                unreadByMailbox,
                forward);
            if (next?.MailboxId is not { } mailboxId || next.AccountId is not { } accountId)
            {
                return;
            }

            if (SelectedAccountId != accountId)
            {
                await SelectAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
            }

            await SelectMailboxAsync(mailboxId, restoreThread: false, cancellationToken).ConfigureAwait(false);
            if (await SelectMatchingThreadAsync(forward, UnreadThreadMatch, cancellationToken).ConfigureAwait(false)
                || await SelectExtremeMatchingThreadAsync(forward, UnreadThreadMatch, cancellationToken)
                    .ConfigureAwait(false)
                || await SelectAdjacentMatchingAsync(forward, UnreadMatch, UnreadThreadMatch, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }

            current = next;
        }
    }

    private async Task<bool> SelectExtremeMatchingThreadAsync(
        bool first,
        Func<MessageThreadInfo, bool> matchThread,
        CancellationToken cancellationToken)
    {
        if (first)
        {
            return await SelectMatchingThreadAsync(forward: true, matchThread, cancellationToken).ConfigureAwait(false);
        }

        for (var i = Threads.Count - 1; i >= 0; i--)
        {
            if (matchThread(Threads[i]))
            {
                var latestId = Threads[i].Latest.Id;
                await OpenListedThreadAsync(latestId, cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        return false;
    }

    private ShellNavItem? CurrentNavForUnreadWalk(IReadOnlyList<ShellNavItem> items)
    {
        var inboxId = Mailboxes.FirstOrDefault(mailbox => mailbox.Role == MailboxRole.Inbox)?.Id
            ?? AllMailboxes.FirstOrDefault(mailbox =>
                mailbox.AccountId == SelectedAccountId && mailbox.Role == MailboxRole.Inbox)?.Id;
        foreach (var item in items)
        {
            if (item.Kind == ShellNavKind.Favorites || item.IsFavoritePin)
            {
                continue;
            }

            if (MailShellFormatting.IsCurrentNav(
                    item,
                    ShowingUnifiedInbox,
                    ShowingOutbox,
                    SelectedAccountId,
                    SelectedMailboxId,
                    inboxId))
            {
                return item;
            }
        }

        return null;
    }

    private async Task MarkListedMessagesReadAsync(CancellationToken cancellationToken)
    {
        var unread = MatchingMembers(Messages).Where(message => !message.IsRead).ToList();
        foreach (var message in unread)
        {
            await _app
                .MarkInMailboxAsync(message.AccountId, message.MailboxId, message.Id, false, true,
                    cancellationToken, localOnly: true)
                .ConfigureAwait(false);
        }

        if (unread.Count == 0)
        {
            return;
        }

        ApplyToListed(unread.Select(message => message.Id), item => item with { IsRead = true });
        await RefreshAfterFlagEditAsync(star: false, cancellationToken).ConfigureAwait(false);
    }

    private List<MessageInfo> LoadedSelection()
    {
        if (SelectedMessageId is not { } messageId)
        {
            return [];
        }

        return FindLoadedMessage(messageId) is { } message ? [message] : [];
    }

    private MessageInfo RequireLoadedMessage(Guid messageId) =>
        FindLoadedMessage(messageId)
        ?? throw new InvalidOperationException("Message is not in the current list.");

    private MessageInfo? FindLoadedMessage(Guid? messageId) =>
        messageId is not { } id
            ? null
            : Messages.FirstOrDefault(item => item.Id == id)
                ?? ConversationSource().FirstOrDefault(item => item.Id == id);

    private IReadOnlyList<MessageInfo> ConversationSource()
    {
        if (_conversationMembers is { Count: > 0 } members)
        {
            return members;
        }

        if (CurrentThread() is { } thread)
        {
            return thread.Messages;
        }

        if (SelectedMessageId is { } selectedId)
        {
            return Messages.Where(item => item.Id == selectedId).ToList();
        }

        return [];
    }

    private string? CurrentNavKey()
    {
        if (ShowingUnifiedInbox)
        {
            return "unified";
        }

        if (ShowingOutbox)
        {
            return null;
        }

        return SelectedMailboxId is { } mailboxId
            ? "mailbox:" + mailboxId.ToString("D")
            : null;
    }

    private async Task RememberSelectedThreadAsync(CancellationToken cancellationToken)
    {
        if (SearchQuery.Length != 0 || CurrentNavKey() is not { } key || SelectedThreadId is not { } threadId)
        {
            return;
        }

        _lastThreadByNav[key] = threadId;
        await _app
            .SetPreferenceAsync(
                LastThreadsPreferenceKey,
                EncodeLastThreads(_lastThreadByNav),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RestoreLastThreadAsync(CancellationToken cancellationToken)
    {
        if (CurrentNavKey() is not { } key
            || !_lastThreadByNav.TryGetValue(key, out var threadId))
        {
            return;
        }

        var thread = Threads.FirstOrDefault(item => item.Latest.Id == threadId)
            ?? Threads.FirstOrDefault(item => item.Messages.Any(message => message.Id == threadId));
        if (thread is null)
        {
            _lastThreadByNav.Remove(key);
            return;
        }

        await RestoreReadingAsync(thread, thread.Latest, cancellationToken).ConfigureAwait(false);
    }

    internal static string EncodeLastThreads(IReadOnlyDictionary<string, Guid> map) =>
        string.Join(';', map.Select(pair => pair.Key + "=" + pair.Value.ToString("D")));

    internal static Dictionary<string, Guid> DecodeLastThreads(string? raw)
    {
        var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return map;
        }

        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = part.IndexOf('=');
            if (split <= 0)
            {
                continue;
            }

            if (Guid.TryParse(part[(split + 1)..], out var id))
            {
                map[part[..split]] = id;
            }
        }

        return map;
    }

    private async Task LoadThreadAttachmentsAsync(CancellationToken cancellationToken)
    {
        var threadId = SelectedThreadId;
        var messageId = SelectedMessageId;
        var attachments = new List<AttachmentInfo>();
        foreach (var message in ConversationSource())
        {
            var listed = await _app
                .ListAttachmentsAsync(message.AccountId, message.Id, cancellationToken)
                .ConfigureAwait(false);
            attachments.AddRange(listed);
        }

        if (threadId == SelectedThreadId && messageId == SelectedMessageId) ThreadAttachments = attachments;
    }
}

public sealed record AccountStatusRow(AccountInfo Account, AccountStatus Status)
{
    public FlagSyncSummary Flags { get; init; }
}

public enum AuthenticationFailureAction
{
    Reauthorize = 0,
    EditAccount = 1,
}

public sealed record AuthenticationFailurePrompt(
    Guid AccountId,
    string DisplayName,
    AuthenticationFailureAction Action);
