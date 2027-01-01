using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class SearchNavigationTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Current_search_must_not_offer_rows_which_lost_their_local_match(bool read)
    {
        using var fixture = new DesktopAppFixture();
        await using var app = await fixture.OpenAppAsync();
        fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        fixture.Imap.SeedMessages("INBOX", Message(1, "Match") with { IsRead = false, IsFlagged = true });
        var account = await AddAsync(app, "Filter");
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.SelectAccountAsync(account);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single().Id);
        var query = read ? "is:unread" : "is:starred";
        await shell.SearchAsync(query);
        var id = shell.Threads.Single().Latest.Id;
        fixture.Imap.FailWith = new IOException("offline");
        if (read)
        {
            await shell.OpenListedThreadAsync(id);
            Assert.AreEqual(id, shell.SelectedMessageId);
            Assert.AreEqual("Body 1", shell.BodyText);
        }
        else
        {
            await shell.ToggleFlagAsync(id);
        }
        Assert.IsEmpty(await app.SearchUnifiedInboxAsync(query));
        if (shell.BeginBatch()) shell.SelectBatchThreads([id]);
        Assert.AreEqual(0, shell.BatchMessageCount);
        Assert.IsEmpty(shell.Threads);
        Assert.IsEmpty(shell.Messages);
        Assert.AreEqual(query, shell.SearchQuery);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task First_sync_after_account_added_shows_the_first_page_unless_the_user_navigates_away(bool navigate) =>
        ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
            fixture.Imap.SeedMessages("INBOX", Enumerable.Range(1, 340)
                .Select(i => Message(i, $"Subject {i}") with { IsRead = false }).ToArray());
            await using var app = await fixture.OpenAppAsync();
            var browse = new BrowseShell(app);
            var compose = new ComposeOutboxShell(app);
            var view = new MailShellView(browse, compose);
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var account = await browse.AddManualAccountAsync(
                    new("First", "first@example.invalid", "imap.example.invalid", 993, "smtp.example.invalid", 465, "stub"));
                await browse.SelectAccountAsync(account.Id);
                await compose.SelectAccountAsync(account.Id);
                Assert.IsEmpty(browse.Mailboxes);
                var list = view.FindControl<ListBox>("ThreadsList")!;
                int VisibleConversations() => list.Items.OfType<ThreadRow>().Count(r => r.Thread is not null);
                var first = new TaskCompletionSource<MailboxProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                app.SyncProgress += (_, progress) =>
                {
                    if (!progress.Complete && first.TrySetResult(progress))
                        release.Wait(TimeSpan.FromSeconds(30));
                };
                var pending = Task.Run(() => browse.SyncCurrentScopeAsync());
                try
                {
                    var page = await first.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    var local = await app.ListUnifiedInboxAsync();
                    Assert.AreEqual(page.Processed, local.Count);
                    Assert.IsTrue(local.Count is > 0 and < 340);
                    if (navigate) await browse.ShowOutboxAsync(account.Id);
                    await view.RefreshAfterAccountWorkAsync();
                    if (navigate)
                    {
                        Assert.IsTrue(browse.ShowingOutbox);
                        Assert.IsNull(browse.SelectedMailboxId);
                        Assert.AreEqual(0, VisibleConversations());
                    }
                    else
                    {
                        Assert.AreEqual(local[0].MailboxId, browse.SelectedMailboxId);
                        Assert.AreEqual(local.Count, VisibleConversations());
                        Assert.IsFalse(view.FindControl<TextBlock>("EmptyListText")!.IsVisible);
                    }
                }
                finally
                {
                    release.Set();
                    await pending;
                }
                await view.RefreshAfterAccountWorkAsync();
                Assert.AreEqual(navigate, browse.ShowingOutbox);
                Assert.AreEqual(navigate ? 0 : 340, VisibleConversations());
            }
            finally
            {
                window.Close();
            }
        });

    [TestMethod]
    public Task Rapid_search_in_the_rendered_shell_opens_the_matching_sibling_and_escape_restores_the_reader() =>
        ShellHost.RunAsync(async () =>
        {
            using var fixture = new DesktopAppFixture();
            await using var app = await fixture.OpenAppAsync();
            fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
            fixture.Imap.SeedMessages("INBOX", Message(1, "Original"),
                Message(2, "Older") with { BodyText = "project 中文 report" }, Message(3, "Latest", 2));
            await AddAsync(app, "Search");
            var shell = new BrowseShell(app);
            var view = new MailShellView(shell, new ComposeOutboxShell(app));
            var window = ShellHost.Show(view);
            try
            {
                await view.InitializeBrowseAsync();
                var list = view.FindControl<ListBox>("ThreadsList")!;
                var input = view.FindControl<TextBox>("MessageSearchBox")!;
                var body = view.FindControl<TextBox>("MessageBodyBox")!;
                var original = list.Items.OfType<ThreadRow>().Single(r => r.Subject == "Original");
                await ShellHost.WaitForRowsAsync(list, () => list.SelectedItem = original);
                Assert.AreEqual("Body 1", body.Text);
                input.Focus();
                await ShellHost.WaitForRowsAsync(list, () =>
                {
                    window.KeyTextInput("Original");
                    input.SelectAll();
                    window.KeyTextInput("中文");
                });
                Assert.AreEqual("中文", input.Text);
                var hit = list.Items.OfType<ThreadRow>().Single(r => !r.IsGroupHeader);
                Assert.AreEqual("Latest", hit.Subject);
                Assert.Contains("中文", hit.Preview);
                await ShellHost.WaitForRowsAsync(list, () => list.SelectedItem = hit);
                Assert.AreEqual("project 中文 report", body.Text);
                Assert.AreEqual("Older", shell.Conversation.Single(card => card.IsSelected).Message.Subject);
                input.Focus();
                await ShellHost.WaitForRowsAsync(list,
                    () => window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null));
                Assert.AreEqual("", shell.SearchQuery);
                Assert.AreEqual(original.Id, shell.SelectedMessageId);
                Assert.AreEqual("Body 1", body.Text);
                input.Focus();
                await ShellHost.WaitForRowsAsync(list, () => window.KeyTextInput("no-local-match"));
                Assert.IsEmpty(list.Items);
                Assert.IsTrue(view.FindControl<TextBlock>("EmptyListText")!.IsEffectivelyVisible);
                Assert.IsFalse(view.FindControl<Button>("BatchModeButton")!.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        });

    [TestMethod]
    public async Task Reading_an_unread_hit_remains_possible_after_background_flags_remove_it_from_results()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", Message(1, "Read me") with { IsRead = false });
        var account = await AddAsync(app, "A");
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.ShowUnifiedInboxAsync();
        await shell.SearchAsync("is:unread");
        var message = shell.Threads.Single().Latest;
        await shell.OpenListedThreadAsync(message.Id);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.IsEmpty(shell.Threads);
        Assert.IsEmpty(shell.Messages);
        Assert.AreEqual(message.Id, shell.SelectedMessageId);
        Assert.AreEqual("Body 1", shell.BodyText);
        Assert.IsTrue(shell.Conversation.Single().Message.IsRead);

        f.Imap.SeedMessages("INBOX");
        await app.SyncNowAsync(account);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.IsNull(shell.SelectedMessageId);
        Assert.IsNull(shell.BodyText);
        Assert.IsEmpty(shell.Conversation);
    }

    [TestMethod]
    public async Task Offline_star_reports_pending_without_a_refresh_and_sync_preserves_the_query()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", Message(1, "Only"), Message(2, "Other"));
        var name = new string('A', 48);
        var account = await AddAsync(app, name);
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.ShowUnifiedInboxAsync();
        await shell.SearchAsync("subject:Only");
        f.Imap.FailWith = new IOException("offline");
        await shell.ToggleFlagAsync(shell.Threads.Single().Latest.Id);
        var row = shell.BuildNavItems().Single(item => item.AccountId == account);
        Assert.AreEqual(name, row.Title);
        Assert.IsTrue(row.ShowFlagStatus);
        Assert.AreEqual("1 pending sync", row.FlagStatus);
        Assert.IsTrue(shell.Threads.Single().Latest.IsFlagged);
        f.Imap.FailWith = null;
        await shell.SyncAccountAsync(account);
        Assert.IsFalse(shell.BuildNavItems().Single(item => item.AccountId == account).ShowFlagStatus);
        Assert.AreEqual("subject:Only", shell.SearchQuery);
        Assert.AreEqual("Only", shell.Threads.Single().Latest.Subject);
        await shell.MarkCurrentReadAsync();
        Assert.AreEqual("Only", shell.Threads.Single().Latest.Subject);
    }

    [TestMethod]
    public async Task Search_groups_matching_messages_in_their_own_mailboxes_and_restores_the_exact_reading_target()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX", Message(1, "Keep"), Message(2, "Keep reply", 1),
            Message(3, "Hit") with { BodyText = "first 中文" },
            Message(4, "Follow-up", 3) with
            {
                BodyText = "",
                BodyHtml = "<p>" + new string('x', 130) + "查找中文短词</p>",
                Attachments = [new RemoteAttachment("report.pdf", "application/pdf", [3])],
            },
            Message(5, "Latest", 3));
        var first = await AddAsync(app, "A");
        f.Imap.SeedMessages("INBOX", Message(6, "Other") with
        {
            InternetMessageId = "<3@example.org>", BodyText = "other 中文", IsFlagged = true,
        });
        var second = await AddAsync(app, "B");

        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.ShowUnifiedInboxAsync();
        var keep = shell.Threads.Single(t => t.Latest.Subject == "Keep reply");
        await shell.OpenListedThreadAsync(keep.Latest.Id);
        var original = keep.Messages.Single(m => m.Subject == "Keep");
        await shell.SelectMessageAsync(original.Id);
        await shell.SearchAsync("中文 -subject:excluded");
        Assert.IsNull(shell.SelectedThreadId);
        Assert.IsNull(shell.SelectedMessageId);
        Assert.IsNull(shell.BodyText);
        Assert.HasCount(3, shell.Messages);
        CollectionAssert.AreEqual(new[] { second, first }, shell.Threads.Select(t => t.Latest.AccountId).ToArray());
        var thread = shell.Threads[1];
        Assert.AreEqual("Latest", thread.Latest.Subject);
        var selected = shell.MatchingSearchMessage(thread)!;
        Assert.AreEqual("Follow-up", selected.Subject);
        Assert.Contains("查找中文", selected.Preview);
        await shell.OpenListedThreadAsync(thread.Latest.Id);
        Assert.AreEqual(selected.Id, shell.SelectedMessageId);
        Assert.Contains("查找中文", shell.BodyText!);
        Assert.HasCount(3, shell.Conversation);
        Assert.AreEqual("report.pdf", shell.Attachments.Single().FileName);

        await shell.SearchAsync("中文 has:attachment filename:pdf -is:flagged");
        Assert.AreEqual(selected.Id, shell.Messages.Single().Id);
        await shell.RefreshAfterAccountWorkAsync();
        Assert.AreEqual(selected.Id, shell.Messages.Single().Id);
        await shell.SearchAsync("");
        Assert.AreEqual(original.Id, shell.SelectedMessageId);
        Assert.AreEqual("Body 1", shell.BodyText);
        Assert.IsNull(shell.MatchingSearchMessage(keep));
    }

    [TestMethod]
    public async Task Search_completed_after_another_query_clear_or_navigation_cannot_publish()
    {
        using var f = new DesktopAppFixture();
        await using var app = await f.OpenAppAsync();
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Sent", "Sent", MailboxRole.Sent));
        f.Imap.SeedMessages("INBOX", Message(1, "First"), Message(2, "Second"));
        f.Imap.SeedMessages("Sent", Message(3, "Sent only"));
        var first = await AddAsync(app, "A");
        f.Imap.SeedMessages("INBOX", Message(4, "Other"));
        var second = await AddAsync(app, "B");
        var shell = new BrowseShell(app);
        await shell.LoadAccountsAsync();
        await shell.ShowUnifiedInboxAsync();

        await RaceAsync(() => shell.SearchAsync("Second"));
        Assert.AreEqual("Second", shell.Messages.Single().Subject);
        await RaceAsync(() => shell.SearchAsync(""));
        Assert.HasCount(3, shell.Threads);
        await RaceAsync(() => shell.SelectAccountAsync(first));
        Assert.IsEmpty(shell.Threads);
        var sent = shell.Mailboxes.Single(m => m.Role == MailboxRole.Sent);
        await shell.SelectMailboxAsync(shell.Mailboxes.Single(m => m.Role == MailboxRole.Inbox).Id);
        await RaceAsync(() => shell.SelectMailboxAsync(sent.Id));
        Assert.AreEqual("Sent only", shell.Messages.Single().Subject);
        var selected = shell.Messages.Single().Id;
        await shell.ToggleFlagAsync(selected);
        await shell.SearchAsync("is:starred");
        await RaceAsync(() => shell.ToggleFlagAsync(selected), "is:starred");
        Assert.IsEmpty(shell.Threads);
        Assert.IsFalse(shell.BeginBatch());
        await RaceAsync(() => shell.ShowOutboxAsync(second));
        Assert.IsTrue(shell.ShowingOutbox);
        Assert.IsEmpty(shell.Threads);
        Assert.AreEqual("", shell.SearchQuery);

        async Task RaceAsync(Func<Task> competing, string text = "First")
        {
            // Hold the dispatcher continuation after the old query completes, allowing
            // navigation to win without relying on clock delays or thread priorities.
            var paused = new PausedContext();
            var old = SynchronizationContext.Current;
            Task query;
            try
            {
                SynchronizationContext.SetSynchronizationContext(paused);
                query = shell.SearchAsync(text);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(old);
            }
            var resume = await paused.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await competing();
            resume();
            await query;
        }
    }

    private sealed class PausedContext : SynchronizationContext
    {
        public TaskCompletionSource<Action> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!Ready.TrySetResult(() => d(state))) base.Post(d, state);
        }
    }

    private static RemoteMessage Message(int uid, string subject, int? root = null) =>
        new(uid.ToString(), subject, "sender@example.org", DateTimeOffset.UnixEpoch.AddMinutes(uid), true, $"Body {uid}")
        {
            InternetMessageId = $"<{uid}@example.org>",
            References = root is null ? [] : [$"<{root}@example.org>"],
        };

    private static async Task<Guid> AddAsync(MailtideApp app, string name)
    {
        var account = await app.AddManualAccountAsync(
            new(name, name + "@example.org", "imap.example.org", 993, "smtp.example.org", 587, "stub"));
        await app.SyncNowAsync(account.Id);
        return account.Id;
    }
}
