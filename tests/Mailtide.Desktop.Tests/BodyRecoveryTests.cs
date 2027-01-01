using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.BatchScopeTests;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class BodyRecoveryTests
{
    private const string Owner = "alpha@example.invalid";
    private const string Recovered = "Recovered 正文";
    private const string Cached = "Always here";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static RemoteMessage First(string text = "") => new("1", "Waiting", "ada@example.invalid",
        DateTimeOffset.UnixEpoch, true, text) { InternetMessageId = "<one@host.invalid>" };

    private static void Prepare(DesktopAppFixture f, string text = "", uint generation = 11)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = generation });
        f.Imap.SeedMessages("INBOX", First(text) with
        {
            Attachments = text.Length == 0 ? [] : [new("document.txt", "text/plain", [1, 2, 3])]
        }, First(Cached) with
        {
            RemoteId = "2", Subject = "Next", ReceivedAt = DateTimeOffset.UnixEpoch.AddHours(1),
            InternetMessageId = "<two@host.invalid>"
        });
    }

    private static async Task<Guid> SeedAsync(DesktopAppFixture f, MailtideApp app)
    {
        Prepare(f);
        var a = (await app.AddManualAccountAsync(new("Same", Owner, "127.0.0.1", 993,
            "127.0.0.1", 465, "synthetic"))).Id;
        await app.SyncNowAsync(a);
        return a;
    }

    private static async Task<Guid> SelectAsync(JourneyWindow ui, string remoteId)
    {
        var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage?.RemoteId == remoteId);
        var id = row.OpenMessage!.Id;
        ui.Rows.SelectedItem = row;
        await ui.WaitAsync(() => ui.Browse.SelectedMessageId == id && ui.Editor.IsEnabled &&
            ui.Browse.Conversation.Any(c => c.IsSelected && c.Message.Id == id), "select " + remoteId);
        return id;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task A_fully_downloaded_empty_body_is_not_an_unavailable_body_even_offline(bool attachment) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            var item = new SeededImapMessage(1, "No body", "ada@example.invalid",
                DateTimeOffset.UnixEpoch, true, "",
                attachment ? [new("only.bin", "application/octet-stream", [1])] : null);
            await using var server = LoopbackImapServer.Start(
                [new("INBOX", ["Inbox"], [item]) { UidValidity = 31 }], Owner, "synthetic");
            Guid a;
            await using (var initial = await OpenAsync(f))
            {
                a = await AddAsync(initial, server, Owner);
                Assert.AreEqual(1, server.BodyRequests);
            }

            f.SecureStorage.BeforeRead = (_, _) => throw new IOException("offline");
            await using var app = await OpenAsync(f);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            await SelectAsync(ui, "1");
            var evidence = new JourneyEvidence("empty-body-" + attachment);
            var notice = ui.Get<TextBlock>("BodyUnavailableText");
            evidence.Frame(ui, "reader");
            Assert.IsFalse(ui.Browse.BodyUnavailable);
            Assert.IsFalse(ui.Browse.Conversation.Single().BodyUnavailable);
            Assert.IsTrue(notice.IsEffectivelyVisible);
            Assert.Contains("no body", notice.Text!);
            Assert.IsFalse(ui.Get<Button>("RetryBodyButton").IsEffectivelyVisible);
            Assert.AreEqual(attachment ? 1 : 0, ui.Browse.Attachments.Count);
            Assert.AreEqual(1, server.BodyRequests);
        });

    [TestMethod]
    [DataRow("transport")]
    [DataRow("identity")]
    public Task Retry_updates_the_list_reader_and_files_and_reopens_without_network(string fault) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            var evidence = new JourneyEvidence("body-retry-" + fault);
            Guid account, target;
            await using (var app = await f.OpenAppAsync())
            {
                account = await SeedAsync(f, app);
                using var ui = new JourneyWindow(app);
                await ui.OpenAsync(account);
                target = await SelectAsync(ui, "1");
                var retry = ui.Get<Button>("RetryBodyButton");
                var notice = ui.Get<TextBlock>("BodyUnavailableText");
                Assert.IsTrue(ui.Browse.BodyUnavailable);
                Assert.IsTrue(retry.IsEffectivelyVisible);
                Assert.IsEmpty(ui.Browse.Attachments);
                evidence.Frame(ui, "missing");
                if (fault == "transport") f.Imap.FailWith = new IOException("synthetic-private-server-text");
                else Prepare(f, "Wrong epoch", generation: 12);
                ui.Press("RetryBodyButton");
                await ui.WaitAsync(() => !string.IsNullOrEmpty(ui.Status) || retry.Content as string == "Retry",
                    "failed request");
                evidence.Frame(ui, "failed");
                Assert.AreEqual("Retry", retry.Content);
                Assert.IsTrue(retry.IsEffectivelyEnabled && retry.IsEffectivelyVisible);
                Assert.Contains("Could not", notice.Text!);
                Assert.DoesNotContain("synthetic-private", notice.Text! + ui.Status);
                Assert.IsTrue(ui.Browse.BodyUnavailable);
                Assert.IsEmpty(ui.Browse.Attachments);
                Assert.IsEmpty(await app.SearchUnifiedInboxAsync("epoch"));
                Assert.AreEqual("", await app.GetMessageBodyAsync(account, target));

                f.Imap.FailWith = null;
                Prepare(f, Recovered);
                ui.Press("RetryBodyButton");
                await ui.WaitAsync(() => !retry.IsEffectivelyVisible
                    && ui.Get<TextBox>("MessageBodyBox").Text == Recovered, "recovered");
                var item = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage?.Id == target);
                Assert.Contains(Recovered, item.Preview);
                Assert.IsTrue(item.HasAttachments);
                Assert.AreEqual(target, ui.Browse.SelectedMessageId);
                Assert.IsFalse(ui.Browse.BodyUnavailable);
                Assert.AreEqual(Recovered, ui.Browse.Conversation.Single().BodyText);
                Assert.AreEqual("document.txt", ui.Browse.Attachments.Single().FileName);
                Assert.AreEqual(target, (await app.SearchUnifiedInboxAsync("正文")).Single().Id);
                evidence.Frame(ui, "recovered");
                await ui.CloseAndPersistAsync();
            }

            f.SecureStorage.BeforeRead = (_, _) => throw new IOException("offline");
            var connections = f.Imap.ConnectAttempts;
            await using var next = await f.OpenAppAsync();
            using var reopened = new JourneyWindow(next);
            await reopened.OpenAsync(account);
            Assert.AreEqual(target, await SelectAsync(reopened, "1"));
            Assert.AreEqual(Recovered, reopened.Browse.BodyText);
            var file = reopened.Browse.Attachments.Single();
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, (await next.OpenAttachmentAsync(account, file.Id))!.Content);
            Assert.AreEqual(connections, f.Imap.ConnectAttempts);
            evidence.Frame(reopened, "offline");
        });

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("switch")]
    [DataRow("stale-error")]
    public Task A_body_download_can_be_cancelled_or_left_without_touching_a_different_reader(string decision) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = await SeedAsync(f, app);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            var first = await SelectAsync(ui, "1");
            Prepare(f, Recovered);
            var evidence = new JourneyEvidence("body-" + decision);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.SecureStorage.BeforeRead = async (_, ct) =>
            {
                entered.TrySetResult();
                try
                {
                    if (decision == "cancel") await release.Task.WaitAsync(ct);
                    else await release.Task;
                    if (decision == "stale-error") throw new IOException("late origin fault");
                }
                finally { left.TrySetResult(); }
            };
            var retry = ui.Get<Button>("RetryBodyButton");
            Guid? other = null;
            try
            {
                ui.Press("RetryBodyButton");
                await entered.Task.WaitAsync(Limit);
                evidence.Frame(ui, "pending");
                Assert.AreEqual("Cancel download", retry.Content);
                Assert.IsTrue(retry.IsEffectivelyEnabled);
                if (decision == "cancel")
                {
                    ui.Press("RetryBodyButton");
                    await left.Task.WaitAsync(Limit);
                    await ui.WaitAsync(() => retry.Content as string == "Get body", "cancelled");
                    Assert.IsTrue(ui.Browse.BodyUnavailable);
                    Assert.AreEqual(first, ui.Browse.SelectedMessageId);
                }
                else
                {
                    other = await SelectAsync(ui, "2");
                    Assert.AreEqual(Cached, ui.Browse.BodyText);
                    Assert.IsFalse(retry.IsEffectivelyVisible);
                    Assert.IsFalse(left.Task.IsCompleted);
                }
            }
            finally
            {
                release.TrySetResult();
                f.SecureStorage.BeforeRead = null;
            }
            await left.Task.WaitAsync(Limit);
            // The credential prompt was inside the account gate. Wait until
            // a subsequent operation has owned that gate before inspecting UI.
            await app.SyncNowAsync(a);
            await ui.WaitAsync(() => ui.Editor.IsEnabled, "settled");
            if (other.HasValue)
            {
                Assert.AreEqual(other, ui.Browse.SelectedMessageId);
                Assert.AreEqual(Cached, ui.Get<TextBox>("MessageBodyBox").Text);
                Assert.AreEqual(Cached, ui.Browse.Conversation.Single().BodyText);
                Assert.IsFalse(ui.Browse.BodyUnavailable);
                Assert.IsEmpty(ui.Browse.Attachments);
                Assert.IsTrue(string.IsNullOrEmpty(ui.Status), ui.Status);
                evidence.Frame(ui, "other");
                await SelectAsync(ui, "1");
            }
            else Assert.AreEqual("", await app.GetMessageBodyAsync(a, first));
            evidence.Frame(ui, "settled");
            if (ui.Browse.BodyUnavailable) ui.Press("RetryBodyButton");
            await ui.WaitAsync(() => ui.Get<TextBox>("MessageBodyBox").Text == Recovered, "retry");
            Assert.AreEqual(first, ui.Browse.SelectedMessageId);
        });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Downloading_inside_search_updates_membership_and_never_opens_another_result(bool negate) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var account = await SeedAsync(f, app);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(account);
            var query = negate ? "-has:attachment" : "subject:Waiting";
            ui.Get<TextBox>("MessageSearchBox").Text = query;
            await ui.WaitAsync(() => ui.Browse.SearchQuery == query
                && ui.Rows.Items.OfType<ThreadRow>().Count(r => r.OpenMessage != null) == (negate ? 2 : 1), "filter");
            var target = await SelectAsync(ui, "1");
            Prepare(f, Recovered);
            ui.Press("RetryBodyButton");
            await ui.WaitAsync(() => !ui.Get<Button>("RetryBodyButton").IsEffectivelyVisible
                && ui.Rows.Items.OfType<ThreadRow>().Count(r => r.OpenMessage != null) == 1, "search refresh");
            Assert.AreEqual(query, ui.Browse.SearchQuery);
            Assert.AreEqual(query, ui.Get<TextBox>("MessageSearchBox").Text);
            var open = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage != null).OpenMessage!;
            Assert.AreEqual(negate ? "2" : "1", open.RemoteId);
            if (negate)
            {
                // The visible list loses its selection. As with unread hits,
                // the reader stays on the original, still valid local Message.
                Assert.IsNull(ui.Browse.SelectedThreadId);
                Assert.IsNull(ui.Rows.SelectedItem);
                Assert.AreEqual(target, ui.Browse.SelectedMessageId);
                Assert.AreEqual(Recovered, ui.Browse.BodyText);
                Assert.AreEqual("document.txt", ui.Browse.Attachments.Single().FileName);
            }
            else
            {
                Assert.AreEqual(target, ui.Browse.SelectedMessageId);
                Assert.AreEqual(Recovered, ui.Browse.BodyText);
                Assert.IsTrue(open.HasAttachments);
            }
            Assert.AreEqual(target, (await app.SearchUnifiedInboxAsync("has:attachment")).Single().Id);
            new JourneyEvidence("body-search-" + negate).Frame(ui, "after");
        });

    [TestMethod]
    [DataRow("close")]
    [DataRow("return")]
    public Task Leaving_mid_download_revokes_the_pending_request_even_if_the_same_message_reopens(string action) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var account = await SeedAsync(f, app);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(account);
            var target = await SelectAsync(ui, "1");
            Prepare(f, Recovered);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.SecureStorage.BeforeRead = async (_, ct) =>
            {
                using var registration = ct.Register(() => stopped.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                throw new IOException("old request failed");
            };
            try
            {
                ui.Press("RetryBodyButton");
                await entered.Task.WaitAsync(Limit);
                if (action == "close") ui.Window.Close();
                else
                {
                    await SelectAsync(ui, "2");
                    await SelectAsync(ui, "1");
                    Assert.AreEqual("Get body", ui.Get<Button>("RetryBodyButton").Content);
                }
                await stopped.Task.WaitAsync(Limit);
            }
            finally
            {
                f.SecureStorage.BeforeRead = null;
                release.TrySetResult();
            }
            await app.SyncNowAsync(account);
            Assert.AreEqual("", await app.GetMessageBodyAsync(account, target));
            if (action == "return")
            {
                Assert.AreEqual(target, ui.Browse.SelectedMessageId);
                Assert.IsTrue(string.IsNullOrEmpty(ui.Status));
                Assert.AreEqual("Get body", ui.Get<Button>("RetryBodyButton").Content);
                ui.Press("RetryBodyButton");
                await ui.WaitAsync(() => ui.Browse.BodyText == Recovered, "new request");
            }
            else Assert.IsFalse(ui.Window.IsVisible);
        });

    [TestMethod]
    [DataRow("subject:Waiting")]
    [DataRow("subject:Waiting -has:attachment")]
    public async Task A_local_download_refreshes_a_search_even_before_the_view_rebinds(string query)
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        var owner = await SeedAsync(f, app);
        var browse = new BrowseShell(app);
        await browse.LoadAccountsAsync();
        await browse.SelectAccountAsync(owner);
        await browse.SelectMailboxAsync((await app.ListMailboxesAsync(owner)).Single().Id);
        await browse.SearchAsync(query);
        var target = browse.Threads.Single().Latest.Id;
        await browse.OpenListedThreadAsync(target);
        Assert.IsTrue(browse.BodyUnavailable);
        Prepare(f, Recovered);
        await browse.RetrySelectedBodyAsync();
        Assert.AreEqual(Recovered, await app.GetMessageBodyAsync(owner, target));
        Assert.AreEqual(query, browse.SearchQuery);
        if (query.Contains('-'))
        {
            Assert.IsEmpty(browse.Threads);
            Assert.IsNull(browse.SelectedThreadId);
            Assert.AreEqual(target, browse.SelectedMessageId);
            Assert.AreEqual(Recovered, browse.BodyText);
        }
        else
        {
            Assert.AreEqual(target, browse.SelectedMessageId);
            Assert.AreEqual(Recovered, browse.BodyText);
            Assert.IsTrue(browse.Threads.Single().Latest.HasAttachments);
        }
    }
}
