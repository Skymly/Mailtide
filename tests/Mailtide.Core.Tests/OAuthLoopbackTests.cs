using Mailtide.Core.Auth;
using Mailtide.Core.Imap;
using Mailtide.Core.Smtp;
using Mailtide.Core.Tests.Protocol;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class OAuthLoopbackTests
{
    private const string Address = "oauth@example.invalid";
    private const string Recipient = "recipient@example.invalid";
    private const string Host = "127.0.0.1";

    private static SeededMailbox Inbox() => new("INBOX", ["Inbox"],
        [new(1, "Received", "sender@example.invalid", DateTimeOffset.UnixEpoch, false, "Synthetic body")])
        { UidValidity = 51 };

    private static async Task<Guid> PrepareAsync(CoreAppFixture fixture, OAuthProvider provider,
        string access, int imapPort, int smtpPort)
    {
        var authority = provider == OAuthProvider.Google
            ? GoogleMailPreset.Authority : MicrosoftConsumerMailPreset.Authority;
        fixture.OAuth.AuthorizeResult = new(Address, Guid.NewGuid().ToString("N"), new(provider, authority, "synthetic"));
        fixture.OAuth.RefreshResult = new(access);
        Guid id;
        // Presets are only used with test doubles. Point both transports at
        // local sockets before ever constructing a MailKit-backed instance.
        await using (var setup = await fixture.OpenAppAsync())
        {
            var account = provider == OAuthProvider.Google
                ? await setup.AddGoogleAccountAsync("Synthetic")
                : await setup.AddMicrosoftConsumerAccountAsync("Synthetic");
            id = account.Id;
            var draft = await setup.SaveDraftAsync(id, new([Recipient], "Submitted", "Synthetic reply"));
            await setup.SendAsync(id, draft.Id);
        }

        using var db = StoreTestDatabase.Open(Path.Combine(fixture.AppDataDirectory, "mailtide.db"));
        using var edit = db.CreateCommand();
        edit.CommandText = "UPDATE Accounts SET ImapHost=$host, SmtpHost=$host, ImapPort=$imap, SmtpPort=$smtp";
        edit.Parameters.AddWithValue("$host", Host);
        edit.Parameters.AddWithValue("$imap", imapPort);
        edit.Parameters.AddWithValue("$smtp", smtpPort);
        Assert.AreEqual(1, edit.ExecuteNonQuery());
        return id;
    }

    private static Task<MailtideApp> OpenAsync(CoreAppFixture fixture) =>
        MailtideApp.OpenAsync(fixture.AppDataDirectory, fixture.SecureStorage, fixture.OAuth,
            new MailKitImapClientFactory(), new MailKitSmtpClientFactory());

    [TestMethod]
    [DataRow(OAuthProvider.Google)]
    [DataRow(OAuthProvider.MicrosoftConsumer)]
    public async Task OAuth_only_servers_receive_the_access_token_and_complete_both_transports(OAuthProvider provider)
    {
        using var fixture = new CoreAppFixture();
        var access = Guid.NewGuid().ToString("N");
        await using var imap = LoopbackImapServer.Start([Inbox()], Address, access);
        await using var smtp = LoopbackSmtpServer.Start(Address, access);
        foreach (var auth in new[] { imap.Authentication, smtp.Authentication })
        {
            auth.OAuthEnabled = true;
            auth.PasswordEnabled = false;
        }

        var account = await PrepareAsync(fixture, provider, access, imap.Port, smtp.Port);
        await using var app = await OpenAsync(fixture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await app.SyncNowAsync(account, deadline.Token);
        await app.SendNowAsync(account, deadline.Token);

        Assert.AreEqual((1, 1), (imap.Authentication.OAuthRequests, smtp.Authentication.OAuthRequests));
        Assert.AreEqual((0, 0), (imap.Authentication.PasswordRequests, smtp.Authentication.PasswordRequests));
        Assert.AreEqual(AccountSyncState.Idle, app.GetAccountStatus(account).State);
        Assert.AreEqual("Received", (await app.ListUnifiedInboxAsync()).Single().Subject);
        Assert.IsEmpty(await app.ListOutboxAsync(account));
        Assert.AreEqual(Recipient, smtp.AcceptedRecipients.Single().Single());
        StringAssert.Contains(smtp.AcceptedMessages.Single(), "Subject: Submitted");
        Assert.AreEqual(2, fixture.OAuth.RefreshCallCount);
    }

    [TestMethod]
    public async Task A_batch_reuses_one_OAuth_SMTP_session_after_a_rotation_without_password_auth()
    {
        using var fixture = new CoreAppFixture();
        var access = Guid.NewGuid().ToString("N");
        await using var smtp = LoopbackSmtpServer.Start(Address, access);
        smtp.Authentication.OAuthEnabled = true;
        var account = await PrepareAsync(fixture, OAuthProvider.Google, access, 1, smtp.Port);
        await using var app = await OpenAsync(fixture);
        var second = await app.SaveDraftAsync(account, new([Recipient], "Second", "Two"));
        await app.SendAsync(account, second.Id);
        fixture.OAuth.RefreshResult = new(access, "replacement");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await app.SendNowAsync(account, deadline.Token);
        Assert.AreEqual(1, fixture.OAuth.RefreshCallCount);
        Assert.AreEqual((1, 0), (smtp.Authentication.OAuthRequests, smtp.Authentication.PasswordRequests));
        Assert.AreEqual(2, smtp.AcceptedMessages.Count);
        Assert.AreEqual(1, smtp.AcceptedMessages.Count(m => m.Contains("Subject: Submitted")));
        Assert.AreEqual(1, smtp.AcceptedMessages.Count(m => m.Contains("Subject: Second")));
        Assert.IsEmpty(await app.ListOutboxAsync(account));
        var current = (await app.ListAccountsAsync()).Single();
        Assert.IsTrue(await fixture.SecureStorage.RetrieveSecretAsync(current.CredentialHandle) == "replacement");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OAuth_never_falls_back_to_password_when_XOAUTH2_is_missing_or_rejected(bool advertised)
    {
        using var fixture = new CoreAppFixture();
        var access = Guid.NewGuid().ToString("N");
        // The honeypot password handler would accept the token. Even an
        // unsuccessful LOGIN or PLAIN exchange counts as a regression.
        await using var imap = LoopbackImapServer.Start([Inbox()], Address, access);
        await using var smtp = LoopbackSmtpServer.Start(Address, access);
        foreach (var auth in new[] { imap.Authentication, smtp.Authentication })
        {
            auth.OAuthEnabled = advertised;
            auth.RejectOAuth = true;
        }

        var account = await PrepareAsync(fixture, OAuthProvider.Google, access, imap.Port, smtp.Port);
        await using var app = await OpenAsync(fixture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await app.SyncNowAsync(account, deadline.Token);
        await app.SendNowAsync(account, deadline.Token);

        Assert.AreEqual((0, 0), (imap.Authentication.PasswordRequests, smtp.Authentication.PasswordRequests));
        var expected = advertised ? 1 : 0;
        Assert.AreEqual((expected, expected), (imap.Authentication.OAuthRequests, smtp.Authentication.OAuthRequests));
        Assert.IsTrue(app.GetAccountStatus(account).RequiresSignIn);
        Assert.IsEmpty(await app.ListUnifiedInboxAsync());
        Assert.IsEmpty(smtp.AcceptedMessages);
        var preserved = (await app.ListOutboxAsync(account)).Single();
        Assert.AreEqual(OutboxItemState.Failed, preserved.State);
        Assert.AreEqual(AccountStatus.AuthenticationFailedMessage, preserved.ErrorMessage);
        Assert.AreEqual("Synthetic reply", preserved.BodyText);
    }
}
