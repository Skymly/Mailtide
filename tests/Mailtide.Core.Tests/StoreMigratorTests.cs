using Mailtide.Core;
using Mailtide.Core.Imap;
using Microsoft.Data.Sqlite;
using Mailtide.Core.Store;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class StoreMigratorTests
{
    [TestMethod]
    public async Task Open_assigns_schema_version_and_upgrades_legacy_columns()
    {
        using var fixture = new CoreAppFixture();
        Directory.CreateDirectory(fixture.AppDataDirectory);
        var path = Path.Combine(fixture.AppDataDirectory, "mailtide.db");
        await using (var seed = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await seed.OpenAsync();
            await using var command = seed.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE "Accounts" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "DisplayName" TEXT NOT NULL,
                    "EmailAddress" TEXT NOT NULL,
                    "ImapHost" TEXT NOT NULL,
                    "ImapPort" INTEGER NOT NULL,
                    "SmtpHost" TEXT NOT NULL,
                    "SmtpPort" INTEGER NOT NULL,
                    "CredentialKind" TEXT NOT NULL,
                    "CredentialHandle" TEXT NOT NULL
                );
                CREATE TABLE "Messages" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "AccountId" TEXT NOT NULL,
                    "MailboxId" TEXT NOT NULL,
                    "RemoteId" TEXT NOT NULL,
                    "Subject" TEXT NOT NULL,
                    "FromAddress" TEXT NOT NULL,
                    "ReceivedAt" TEXT NOT NULL,
                    "IsRead" INTEGER NOT NULL,
                    "BodyText" TEXT NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync();
        }

        await using (var app = await fixture.OpenAppAsync())
        {
            var account = await app.AddManualAccountAsync(
                new ManualAccountDraft(
                    DisplayName: "Personal",
                    EmailAddress: "alice@example.com",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    Password: "s3cret-password"));
            Assert.IsNotNull(account);
        }

        await using var verify = new SqliteConnection($"Data Source={path};Pooling=False");
        await verify.OpenAsync();
        await using var versionCommand = verify.CreateCommand();
        versionCommand.CommandText = "SELECT Version FROM SchemaVersion WHERE Id = 1";
        var version = Convert.ToInt32(await versionCommand.ExecuteScalarAsync());
        Assert.AreEqual(StoreMigrator.CurrentVersion, version);
    }

    [TestMethod]
    public async Task Populated_V8_migrates_atomically_and_can_reopen_without_backfilling_again()
    {
        using var fixture = new CoreAppFixture();
        var path = Path.Combine(fixture.AppDataDirectory, "mailtide.db");
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        fixture.Imap.SeedMessages("INBOX",
            new RemoteMessage("1", "A", "a@example.org", DateTimeOffset.UnixEpoch, false, "First   line\nsecond"),
            new RemoteMessage("2", "B", "a@example.org", DateTimeOffset.UnixEpoch, false, "") { BodyHtml = "<b>Hello</b> &amp; bye" });
        await using (var app = await fixture.OpenAppAsync())
        {
            var account = await app.AddManualAccountAsync(new ManualAccountDraft("A", "a@example.org",
                "imap.example.org", 993, "smtp.example.org", 587, "test"));
            await app.SyncNowAsync(account.Id);
        }

        using var connection = StoreTestDatabase.Open(path);
        using var command = connection.CreateCommand();
        StoreTestDatabase.RestoreV8Schema(command);
        command.CommandText = """
            INSERT INTO MessageFts(MessageId, Subject, FromAddress, BodyText, HtmlText)
            SELECT lower(Id), Subject, FromAddress, BodyText, '' FROM Messages;
            INSERT INTO MessageFts(MessageId, Subject) VALUES ('deleted', 'orphan');
            CREATE TRIGGER fail_backfill BEFORE UPDATE ON Messages BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """;
        command.ExecuteNonQuery();
        await Assert.ThrowsExactlyAsync<SqliteException>(async () =>
        {
            await using var app = await fixture.OpenAppAsync();
        });
        command.CommandText = "SELECT Version FROM SchemaVersion";
        Assert.AreEqual(8L, command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM pragma_table_info('Messages') WHERE name='PreviewText'";
        Assert.AreEqual(0L, command.ExecuteScalar());
        command.CommandText = "DROP TRIGGER fail_backfill";
        command.ExecuteNonQuery();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var app = await fixture.OpenAppAsync();
            var messages = await app.ListUnifiedInboxAsync();
            CollectionAssert.AreEqual(new[] { "First line", "Hello & bye" }, messages.Select(m => m.Preview).ToArray());
            Assert.AreEqual("B", (await app.SearchUnifiedInboxAsync("hello")).Single().Subject);
            command.CommandText = "SELECT count(*) FROM MessageFts";
            Assert.AreEqual(2L, command.ExecuteScalar());
            command.CommandText = "SELECT Version FROM SchemaVersion";
            Assert.AreEqual((long)StoreMigrator.CurrentVersion, command.ExecuteScalar());
            command.CommandText = """
                SELECT count(*) FROM sqlite_schema WHERE type='index' AND name IN (
                    'IX_Messages_AccountId_MailboxId_IsRead', 'IX_Messages_MailboxId',
                    'IX_Mailboxes_Role', 'IX_Attachments_MessageId')
                """;
            Assert.AreEqual(4L, command.ExecuteScalar());
            command.CommandText = """
                CREATE TRIGGER IF NOT EXISTS prevent_repeat BEFORE UPDATE OF PreviewText ON Messages
                BEGIN SELECT RAISE(ABORT, 'repeat backfill'); END
                """;
            command.ExecuteNonQuery();
        }
    }
}
