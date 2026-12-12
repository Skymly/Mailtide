using Mailtide.UI;
using Microsoft.Data.Sqlite;

namespace Mailtide.Desktop.Tests;

[TestClass]
public sealed class UpgradeFlowTests
{
    [TestMethod]
    public async Task Release_database_can_initialize_browse_twice()
    {
        using var fixture = new DesktopAppFixture();
        Directory.CreateDirectory(fixture.AppDataDirectory);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(fixture.AppDataDirectory, "mailtide.db")};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ReleaseV2.sql"));
            command.ExecuteNonQuery();
        }
        for (var i = 0; i < 2; i++)
        {
            await using var app = await fixture.OpenAppAsync();
            var browse = new BrowseShell(app);
            await browse.LoadAccountsAsync();
            await browse.RestoreBrowseAsync();
            Assert.AreEqual(2, browse.Accounts.Count);
            await browse.ShowUnifiedInboxAsync();
            Assert.AreEqual(2, browse.Threads.Count);
        }
    }
}
