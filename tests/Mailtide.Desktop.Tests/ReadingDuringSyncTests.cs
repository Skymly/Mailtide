using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class ReadingDuringSyncTests
{
    [TestMethod]
    public Task A_second_window_can_read_and_keep_a_selection_during_an_initial_IMAP_import() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            const string login = "alpha@example.invalid";
            const string credential = "synthetic";
            var box = new SeededMailbox("INBOX", ["Inbox"], Enumerable.Range(1, 193)
                .Select(i => new SeededImapMessage((uint)i, $"Subject {i}", "sender@example.invalid",
                    DateTimeOffset.UnixEpoch.AddMinutes(i), true, $"Committed text {i}")
                    { InternetMessageId = $"<number-{i}@example.invalid>" }).ToArray());
            await using var server = LoopbackImapServer.Start([box], login, credential);
            var hold = server.Schedule.At(ImapOperation.Summary, 2, hold: true);
            Task<MailtideApp> Open() => MailtideApp.OpenAsync(f.AppDataDirectory, f.SecureStorage, f.OAuth,
                new MailKitImapClientFactory(), f.Smtp);
            await using var writer = await Open();
            Guid a = (await writer.AddManualAccountAsync(new("Reader", login, "127.0.0.1", server.Port,
                "127.0.0.1", 465, credential))).Id;
            using var source = new JourneyWindow(writer);
            await source.OpenAsync(a);
            await using var reader = await Open();
            using var ui = new JourneyWindow(reader);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var transfer = Task.Run(() => writer.SyncNowAsync(a, cancel.Token));
            var evidence = new JourneyEvidence("latest-page");
            int Count() => ui.Rows.Items.OfType<ThreadRow>().Count(r => r.Thread != null);
            var body = ui.Get<TextBox>("MessageBodyBox");
            Guid? selected;
            try
            {
                await hold.Arrived.WaitAsync(cancel.Token);
                await ui.OpenAsync(a);
                await ui.WaitAsync(() => Count() == 192, "committed prefix");
                var newest = ui.Rows.Items.OfType<ThreadRow>().First(r => r.Thread != null);
                Assert.AreEqual("Subject 193", newest.Subject);
                ui.Rows.SelectedItem = newest;
                await ui.WaitAsync(() => body.IsEffectivelyVisible && body.Text?.TrimEnd() == "Committed text 193",
                    "read peer page");
                selected = ui.Browse.SelectedMessageId;
                Assert.IsNotNull(selected);
                Assert.AreEqual(AccountSyncState.Syncing, writer.GetAccountStatus(a).State);
                Assert.AreEqual(192, server.Bodies);
                Assert.IsFalse(transfer.IsCompleted);
                evidence.Frame(ui, "during");
            }
            finally
            {
                hold.Release();
                await transfer.WaitAsync(TimeSpan.FromSeconds(30));
            }
            Assert.AreEqual(AccountSyncState.Idle, writer.GetAccountStatus(a).State);
            await ui.View.RefreshAfterAccountWorkAsync();
            await ui.WaitAsync(() => Count() == 193, "complete import");
            Assert.AreEqual(selected, ui.Browse.SelectedMessageId);
            Assert.AreEqual("Committed text 193", body.Text?.TrimEnd());
            Assert.AreEqual(193, server.Bodies);
            evidence.Frame(ui, "complete");
            evidence.Write("result", new { Rows = Count(), server.BodyRequests, server.Bodies, server.Commands });
        });
}
