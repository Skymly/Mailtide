using System.Data.Common;
using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class AccountBindingTests
{
    private const string First = "first@example.invalid";
    private const string Second = "second@example.invalid";

    private static SeededMailbox Inbox(string text) => new("INBOX", ["Inbox"],
        [new(1, text, "sender@example.invalid", DateTimeOffset.UnixEpoch, false, text)]) { UidValidity = 51 };

    private static ManualAccountDraft Login(string address, int port, string secret) =>
        new("Synthetic", address, "127.0.0.1", port, "127.0.0.1", 465, secret);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Failed_server_edit_cannot_pair_the_old_endpoint_with_the_new_password(bool cancel)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var original = Login(First, 993, Guid.NewGuid().ToString("N"));
        var account = await app.AddManualAccountAsync(original);
        var replacement = original with { SmtpPort = 587, Password = Guid.NewGuid().ToString("N") };
        using var cancelled = new CancellationTokenSource();
        if (cancel)
        {
            f.SecureStorage.OnStored = cancelled.Cancel;
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => app.UpdateManualAccountAsync(account.Id, replacement, cancelled.Token));
        }
        else
        {
            using var connection = StoreTestDatabase.Open(Path.Combine(f.AppDataDirectory, "mailtide.db"));
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER fail_server_edit BEFORE UPDATE OF SmtpPort ON Accounts
                BEGIN SELECT RAISE(ABORT, 'injected endpoint failure'); END
                """;
            command.ExecuteNonQuery();
            await Assert.ThrowsAsync<DbUpdateException>(() => app.UpdateManualAccountAsync(account.Id, replacement));
        }

        await using var other = await f.OpenAppAsync();
        var current = (await other.ListAccountsAsync()).Single();
        Assert.AreEqual(original.SmtpPort, current.SmtpPort);
        Assert.IsTrue(original.Password == await f.SecureStorage.RetrieveSecretAsync(current.CredentialHandle));
        Assert.AreEqual(1, f.SecureStorage.StoredCount);
    }

    [TestMethod]
    public async Task Sending_reserves_the_endpoint_before_reading_the_queue()
    {
        using var f = new CoreAppFixture();
        await using var editor = await f.OpenAppAsync();
        var original = Login(First, 993, Guid.NewGuid().ToString("N"));
        var account = await editor.AddManualAccountAsync(original);
        var replacement = original with { SmtpPort = 587, Password = Guid.NewGuid().ToString("N") };
        var draft = await editor.SaveDraftAsync(account.Id, new([Second], "queued", "body"));
        await editor.SendAsync(account.Id, draft.Id);
        var interceptor = new BeforeQueueRead(() => editor.UpdateManualAccountAsync(account.Id, replacement));
        await using var sender = await f.OpenAppAsync(interceptor);

        await sender.SendNowAsync(account.Id);
        Assert.IsTrue(interceptor.Attempted);
        Assert.IsTrue(interceptor.Busy);
        Assert.HasCount(1, f.Smtp.Submitted);
        var updated = await editor.UpdateManualAccountAsync(account.Id, replacement);
        Assert.IsNotNull(updated);
        Assert.AreEqual(replacement.SmtpPort, updated.SmtpPort);
        Assert.IsTrue(replacement.Password == await f.SecureStorage.RetrieveSecretAsync(updated.CredentialHandle));
        Assert.AreEqual(1, f.SecureStorage.StoredCount);
    }

    private sealed class BeforeQueueRead(Func<Task> edit) : DbCommandInterceptor
    {
        public bool Attempted { get; private set; }
        public bool Busy { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Attempted || !command.CommandText.Contains("OutboxItems", StringComparison.Ordinal)) return result;
            Attempted = true;
            try { await edit(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("busy", StringComparison.OrdinalIgnoreCase))
            {
                Busy = true;
            }
            return result;
        }
    }

    private static async Task RejectChangeAsync(Func<Task> change)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(change);
        Assert.Contains("new Account", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task Identical_UID_and_UIDVALIDITY_on_another_server_cannot_receive_a_pending_STORE()
    {
        using var fixture = new CoreAppFixture();
        var secret = Guid.NewGuid().ToString("N");
        var otherSecret = Guid.NewGuid().ToString("N");
        await using var original = LoopbackImapServer.Start([Inbox("first message")], First, secret);
        await using var other = LoopbackImapServer.Start([Inbox("unrelated message")], Second, otherSecret);
        await using var app = await MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage,
            fixture.OAuth, new MailKitImapClientFactory(), fixture.Smtp);
        var account = await app.AddManualAccountAsync(Login(First, original.Port, secret));
        await app.SyncNowAsync(account.Id);
        var cached = (await app.ListUnifiedInboxAsync()).Single();
        await app.MarkReadLocallyAsync(account.Id, cached.Id);
        Assert.AreEqual(new FlagSyncSummary(1, 0), await app.GetFlagSyncSummaryAsync(account.Id));

        await RejectChangeAsync(() => app.UpdateManualAccountAsync(account.Id, Login(Second, other.Port, otherSecret)));
        Assert.IsTrue(secret == await fixture.SecureStorage.RetrieveSecretAsync(account.CredentialHandle));
        Assert.AreEqual(First, (await app.ListAccountsAsync()).Single().EmailAddress);
        await app.SyncNowAsync(account.Id);
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account.Id).State);
        Assert.AreEqual(1, original.Stores);
        Assert.IsTrue(original.Snapshot("INBOX").Messages.Single().IsRead);
        Assert.AreEqual(0, other.Commands);
        Assert.IsFalse(other.Snapshot("INBOX").Messages.Single().IsRead);
        var current = (await app.ListUnifiedInboxAsync()).Single();
        Assert.AreEqual(cached.Id, current.Id);
        Assert.AreEqual("first message", current.Subject);
        Assert.AreEqual("first message", (await app.GetMessageBodyAsync(account.Id, current.Id))?.Trim());
        Assert.AreEqual(new FlagSyncSummary(0, 0), await app.GetFlagSyncSummaryAsync(account.Id));
    }

    [TestMethod]
    public async Task Cached_messages_alone_protect_the_binding_but_permit_password_and_display_name_updates()
    {
        using var fixture = new CoreAppFixture();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 51 });
        fixture.Imap.SeedMessages("INBOX", new RemoteMessage("1", "cached", First, DateTimeOffset.UnixEpoch, false, "text"));
        await using var app = await fixture.OpenAppAsync();
        var login = Login(First, 993, Guid.NewGuid().ToString("N"));
        var account = await app.AddManualAccountAsync(login);
        await app.SyncNowAsync(account.Id);
        var message = (await app.ListUnifiedInboxAsync()).Single();

        await RejectChangeAsync(() => app.UpdateManualAccountAsync(account.Id, login with { ImapPort = 994 }));
        await RejectChangeAsync(() => app.UpdateManualAccountAsync(account.Id, login with { ImapHost = "localhost" }));
        await RejectChangeAsync(() => app.UpdateManualAccountAsync(account.Id, login with { EmailAddress = Second }));
        var password = Guid.NewGuid().ToString("N");
        var updated = await app.UpdateManualAccountAsync(account.Id, login with { DisplayName = "Updated", Password = password });
        Assert.AreEqual("Updated", updated?.DisplayName);
        Assert.IsTrue(password == await fixture.SecureStorage.RetrieveSecretAsync(account.CredentialHandle));
        Assert.AreEqual(message.Id, (await app.ListUnifiedInboxAsync()).Single().Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task An_unsent_message_protects_the_sending_identity_even_without_cached_mail(bool queued)
    {
        using var fixture = new CoreAppFixture();
        await using var app = await fixture.OpenAppAsync();
        var login = Login(First, 993, Guid.NewGuid().ToString("N"));
        var account = await app.AddManualAccountAsync(login);
        var draft = await app.SaveDraftAsync(account.Id, new([Second], "draft", "outgoing text"));
        if (queued) await app.SendAsync(account.Id, draft.Id);

        await RejectChangeAsync(() => app.UpdateManualAccountAsync(account.Id, login with { EmailAddress = Second }));
        Assert.AreEqual(First, (await app.ListAccountsAsync()).Single().EmailAddress);
        Assert.HasCount(queued ? 1 : 0, await app.ListOutboxAsync(account.Id));
        Assert.HasCount(queued ? 0 : 1, await app.ListDraftsAsync(account.Id));
        Assert.IsEmpty(fixture.Smtp.Submitted);
    }

    [TestMethod]
    public async Task Reauthorizing_a_different_OAuth_identity_cannot_replace_a_used_Account_or_its_Credential()
    {
        using var fixture = new CoreAppFixture();
        var initial = new OAuthAuthorizationResult(First, Guid.NewGuid().ToString("N"),
            new(OAuthProvider.Google, GoogleMailPreset.Authority, "synthetic"));
        fixture.OAuth.AuthorizeResult = initial;
        await using var app = await fixture.OpenAppAsync();
        var account = await app.AddGoogleAccountAsync("Synthetic");
        await app.SaveDraftAsync(account.Id, new([Second], "draft", "outgoing text"));
        fixture.OAuth.AuthorizeResult = initial with { EmailAddress = Second, RefreshSecret = Guid.NewGuid().ToString("N") };

        await RejectChangeAsync(() => app.ReauthorizeAccountAsync(account.Id));
        Assert.AreEqual(First, (await app.ListAccountsAsync()).Single().EmailAddress);
        Assert.IsTrue(initial.RefreshSecret == await fixture.SecureStorage.RetrieveSecretAsync(account.CredentialHandle));
        Assert.HasCount(1, await app.ListDraftsAsync(account.Id));
    }
}
