using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;
using Microsoft.Data.Sqlite;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class TransferJourneyTests
{
    [TestMethod]
    [DataRow("lost")]
    [DataRow("write")]
    public Task The_thread_copy_menu_stops_on_an_uncertain_result_and_keeps_the_reader(string failure) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            const string login = "source@example.invalid";
            var box = new SeededMailbox("INBOX", ["Inbox"], Enumerable.Range(1, 3)
                .Select(i => new SeededImapMessage((uint)i, $"Letter {i}", "sender@example.invalid",
                    DateTimeOffset.UnixEpoch.AddMinutes(i), true, $"Text {i}")
                {
                    InternetMessageId = $"<thread-{i}@example.invalid>",
                    ReferencesHeader = i == 1 ? null : "<thread-1@example.invalid>",
                }).ToArray());
            await using var server = LoopbackImapServer.Start([box, new("Archive", ["Archive"], [])], login, "synthetic");
            await using var app = await MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
                new MailKitImapClientFactory(), f.Smtp);
            var a = (await app.AddManualAccountAsync(new("Mailbox", login, "127.0.0.1", server.Port,
                "127.0.0.1", 465, "synthetic"))).Id;
            await app.SyncNowAsync(a);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            var evidence = new JourneyEvidence("thread-copy-" + failure);
            var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
            Assert.HasCount(3, row.Thread!.Messages);
            ui.Rows.SelectedItem = row;
            await ui.WaitAsync(() => ui.Browse.SelectedMessageId != null, "reading");
            var selected = ui.Browse.SelectedMessageId;
            void Sql(string text)
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(f.AppDataDirectory, "mailtide.db"), Pooling = false,
                }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = text;
                cmd.ExecuteNonQuery();
            }
            if (failure == "lost") server.Schedule.At(ImapOperation.Copy, 2, ImapReply.LoseReply);
            else Sql("""
                CREATE TRIGGER fail_index BEFORE INSERT ON MessageSearchKeys
                WHEN (SELECT COUNT(*) FROM MessageSearchKeys)=4
                BEGIN SELECT RAISE(ABORT, 'synthetic-local-details'); END;
                """);
            async Task ChooseAsync()
            {
                ui.Rows.Focus();
                var menu = ui.Rows.ContextMenu!;
                ui.Window.UpdateLayout();
                var live = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.Thread != null);
                var target = ui.Rows.ContainerFromItem(live);
                Assert.IsNotNull(target);
                var where = target.TranslatePoint(new Point(70, target.Bounds.Height / 2), ui.Window)!.Value;
                ui.Window.MouseMove(where);
                ui.Window.MouseDown(where, MouseButton.Right);
                ui.Window.MouseUp(where, MouseButton.Right);
                await ui.WaitAsync(() => menu.IsOpen && menu.Items.Count > 0, "thread menu");
                var copy = menu.Items.OfType<MenuItem>().Single(m => m.Header?.ToString() == "Copy");
                Assert.IsTrue(copy.IsVisible);
                copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                MoveMailboxDialog? Dialog() => ui.Window.GetVisualDescendants().OfType<MoveMailboxDialog>().FirstOrDefault();
                await ui.WaitAsync(() => Dialog() != null, "destination");
                var archive = Dialog()!.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Content?.ToString()?.Contains("Archive") == true);
                JourneyWindow.Press(archive);
                await ui.WaitAsync(() => Dialog() == null && !string.IsNullOrEmpty(ui.Status), "copy result");
                StringAssert.Contains(ui.Status!, "both Mailboxes");
                Assert.IsFalse(ui.Status!.Contains("synthetic-local-details"));
                Assert.AreEqual(selected, ui.Browse.SelectedMessageId);
                Assert.AreEqual(2, server.Copies);
            }
            await ChooseAsync();
            evidence.Frame(ui, "uncertain");
            if (failure == "write") Sql("DROP TRIGGER fail_index");
            await ChooseAsync();
            Assert.HasCount(2, server.Snapshot("Archive").Messages);
            await app.SyncNowAsync(a);
            await ui.View.RefreshAfterAccountWorkAsync();
            var dest = (await app.ListMailboxesAsync(a)).Single(b => b.Role == MailboxRole.Archive);
            Assert.HasCount(2, await app.ListMessagesAsync(a, dest.Id));
            Assert.AreEqual(selected, ui.Browse.SelectedMessageId);
            Assert.AreEqual(2, server.Copies);
            evidence.Write("result", new { failure, server.Copies, selected });
        });

    [TestMethod]
    [DataRow("move")]
    [DataRow("copy")]
    [DataRow("archive")]
    [DataRow("trash")]
    [DataRow("junk")]
    [DataRow("delete")]
    public async Task A_stale_reader_does_not_follow_a_message_into_another_mailbox(string action)
    {
        using var f = new DesktopAppFixture();
        const string login = "reader@example.invalid";
        var source = action == "delete" ? "Trash" : "INBOX";
        var boxes = new[] { "INBOX", "Archive", "Trash", "Junk", "Elsewhere" }.Select((name, i) =>
            new SeededMailbox(name, name == "Elsewhere" ? [] : [name], name != source ? [] :
                [new(1, "Selected", "sender@example.invalid", DateTimeOffset.UnixEpoch, true, "Keep")])
                { UidValidity = (uint)(30 + i) }).ToArray();
        await using var server = LoopbackImapServer.Start(boxes, login, "synthetic");
        await using var app = await MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
            new MailKitImapClientFactory(), f.Smtp);
        var a = (await app.AddManualAccountAsync(new("Mailbox", login, "127.0.0.1", server.Port,
            "127.0.0.1", 465, "synthetic"))).Id;
        await app.SyncNowAsync(a);
        var indexes = (await app.ListMailboxesAsync(a)).ToDictionary(x => x.Path, x => x.Id);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(a);
        await shell.SelectMailboxAsync(indexes[source]);
        var id = shell.Threads.Single().Latest.Id;
        await shell.SelectThreadAsync(id);
        await using var peer = await MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
            new MailKitImapClientFactory(), f.Smtp);
        await peer.MoveMessageAsync(a, id, indexes["Elsewhere"]);
        Assert.AreEqual(1, server.Moves);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            "move" => shell.MoveSelectedToMailboxAsync(indexes["Archive"]),
            "copy" => shell.CopySelectedToMailboxAsync(indexes["Archive"]),
            "trash" => shell.MoveSelectedToTrashAsync(),
            "archive" => shell.MoveSelectedToArchiveAsync(),
            "junk" => shell.MoveSelectedToJunkAsync(),
            "delete" => shell.PermanentlyDeleteSelectedAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        });
        StringAssert.Contains(error.Message, "Sync");
        Assert.AreEqual(1, server.Moves);
        Assert.AreEqual(0, server.Copies);
        Assert.AreEqual(id, (await app.ListMessagesAsync(a, indexes["Elsewhere"])).Single().Id);
        Assert.HasCount(1, server.Snapshot("Elsewhere").Messages);
        await shell.SelectMailboxAsync(indexes["Elsewhere"]);
        await shell.SelectThreadAsync(id);
        await shell.MoveSelectedToMailboxAsync(indexes[source]);
        Assert.AreEqual(2, server.Moves);
        Assert.AreEqual(id, (await app.ListMessagesAsync(a, indexes[source])).Single().Id);
    }
}
