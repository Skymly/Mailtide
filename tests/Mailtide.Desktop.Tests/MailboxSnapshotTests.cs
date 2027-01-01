using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass]
public sealed class MailboxSnapshotTests
{
    [TestMethod]
    [DataRow("delete", "Project")]
    [DataRow("rename", "Project")]
    [DataRow("empty", "Bin")]
    [DataRow("permanent", "Bin")]
    [DataRow("move", "Filed")]
    [DataRow("copy", "Filed")]
    [DataRow("archive", "Filed")]
    [DataRow("batch", "Filed")]
    [DataRow("trash", "Bin")]
    public async Task A_peer_sync_must_not_retarget_an_existing_selection(string action, string changed)
    {
        using var f = new DesktopAppFixture();
        const string login = "review@example.invalid";
        SeededMailbox Box(string path, uint epoch, params string[] attributes) => new(path, attributes,
            [new(1, $"{path} {epoch}", login, DateTimeOffset.UnixEpoch, true, "Cached")]) { UidValidity = epoch };
        await using var server = LoopbackImapServer.Start([Box("INBOX", 11, "Inbox"), Box("Project", 22),
            Box("Bin", 33, "Trash"), Box("Filed", 44, "Archive"), Box("Replacement", 55)], login, "synthetic");
        await using var app = await MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
            new MailKitImapClientFactory(), f.Smtp);
        var a = (await app.AddManualAccountAsync(new("Mailbox", login, "127.0.0.1", server.Port,
            "127.0.0.1", 465, "synthetic"))).Id;
        await app.SyncNowAsync(a);
        var index = (await app.ListMailboxesAsync(a)).ToDictionary(m => m.Path);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        var source = action switch
        {
            "delete" or "rename" => "Project",
            "empty" or "permanent" => "Bin",
            _ => "INBOX",
        };
        await shell.SelectMailboxAsync(index[source].Id);
        var selected = shell.Threads.Single().Latest.Id;
        await shell.SelectThreadAsync(selected);
        if (action == "batch")
        {
            Assert.IsTrue(shell.BeginBatch());
            shell.SelectBatchThreads([selected]);
            Assert.AreEqual(1, shell.BatchMessageCount);
        }
        await using var peer = await MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
            new MailKitImapClientFactory(), f.Smtp);
        var current = server.Snapshot(changed);
        if (action is "permanent" or "trash")
        {
            server.Replace(current with { Attributes = [] });
            server.Replace(server.Snapshot("Replacement") with { Attributes = ["Trash"] });
        }
        else server.Replace(Box(changed, current.UidValidity + 1, current.Attributes.ToArray()));
        await peer.SyncNowAsync(a);
        Assert.AreEqual(AccountStatus.Idle(), peer.GetAccountStatus(a));
        _ = server.Schedule;
        if (action == "batch")
        {
            await shell.ApplyBatchAsync(BatchAction.Archive);
            Assert.AreEqual(0, shell.LastBatchResult?.Succeeded);
        }
        else
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
            {
                "delete" => shell.DeleteMailboxAsync(),
                "rename" => shell.RenameMailboxAsync("Other"),
                "empty" => shell.EmptyTrashAsync(),
                "permanent" => shell.PermanentlyDeleteSelectedAsync(),
                "move" => shell.MoveSelectedToMailboxAsync(index["Filed"].Id),
                "copy" => shell.CopySelectedToMailboxAsync(index["Filed"].Id),
                "archive" => shell.MoveSelectedToArchiveAsync(),
                "trash" => shell.MoveSelectedToTrashAsync(),
                _ => throw new ArgumentOutOfRangeException(nameof(action)),
            });
            StringAssert.Contains(ex.Message, "Sync");
        }
        Assert.IsFalse(server.Schedule.Trace.Any(h => h.Operation is ImapOperation.Store or ImapOperation.Delete
            or ImapOperation.Expunge or ImapOperation.Rename or ImapOperation.Move or ImapOperation.Copy));
        Assert.HasCount(1, server.Snapshot(changed).Messages);
        await shell.RefreshAfterAccountWorkAsync();
        var fresh = (await app.ListMailboxesAsync(a)).Single(b => b.Path == changed);
        Assert.HasCount(1, await app.ListMessagesAsync(a, fresh.Id));
    }
}
