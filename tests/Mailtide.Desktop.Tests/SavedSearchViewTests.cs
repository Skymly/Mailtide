using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class SavedSearchViewTests
{
    internal const string Query = "中文 from:ada has:attachment";
    internal const string Name = "Project 中文";

    internal static RemoteMessage Letter(string owner, int uid, string subject = "Match", int? parent = null) =>
        new(uid.ToString(), subject, "Ada <ada@host.invalid>", DateTimeOffset.UnixEpoch.AddMinutes(uid),
            true, subject == "Match" ? "中文 body " + owner : "reply " + owner)
        {
            InternetMessageId = $"<{uid}@host.invalid>",
            References = parent.HasValue ? [$"<{parent}@host.invalid>"] : [],
            Attachments = [new("same.txt", "text/plain", [(byte)uid, (byte)owner[0]])],
        };

    internal static async Task<MailboxInfo> AddAsync(DesktopAppFixture f, MailtideApp app, string owner)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Lab", "Lab", null));
        foreach (var path in new[] { "INBOX", "Lab" })
            f.Imap.SeedMessages(path, Letter(owner, 1), Letter(owner, 2, "Reply", 1), Letter(owner, 3, "Other"));
        var a = await app.AddManualAccountAsync(Login(owner) with { DisplayName = "Same" });
        await app.SyncNowAsync(a.Id);
        return (await app.ListMailboxesAsync(a.Id)).Single(m => m.Role == MailboxRole.Inbox);
    }

    internal static T Find<T>(JourneyWindow ui, string name) where T : Control =>
        ui.Window.GetVisualDescendants().OfType<T>().Single(t => t.Name == name);

    internal static bool Open(JourneyWindow ui) =>
        ui.Window.GetVisualDescendants().OfType<ComboBox>().Any(t => t.Name == "SavedPicker");

    internal static async Task ManagerAsync(JourneyWindow ui)
    {
        ui.Press("SavedSearchButton");
        await ui.WaitAsync(() => Open(ui), "open saved searches");
        Assert.IsFalse(ui.View.IsEffectivelyEnabled);
    }

    internal static void Press(JourneyWindow ui, string name) => JourneyWindow.Press(Find<Button>(ui, name));
    internal static void Escape(JourneyWindow ui) =>
        ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

    internal static async Task SaveAsync(JourneyWindow ui, string name)
    {
        Find<TextBox>(ui, "SavedName").Text = name;
        Press(ui, "SaveSearch");
        await ui.WaitAsync(() => Find<Button>(ui, "RunSearch").IsEffectivelyVisible
            && Find<Button>(ui, "RunSearch").IsEffectivelyEnabled, "save");
    }

    [TestMethod]
    public Task Named_search_is_independent_of_recent_history_and_survives_rename_edit_reopen_and_delete() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            var proof = new JourneyEvidence("saved-lifecycle");
            MailboxInfo a, b;
            SavedSearch original;
            Guid hit;
            await using (var app = await f.OpenAppAsync())
            {
                b = await AddAsync(f, app, "bravo");
                a = await AddAsync(f, app, "alpha");
                hit = (await app.ListMessagesAsync(a.AccountId, a.Id)).Single(m => m.RemoteId == "1").Id;
                using var ui = new JourneyWindow(app);
                await ui.OpenAsync(a.AccountId);
                await ui.Browse.RememberRecentSearchAsync("ordinary");
                ui.Get<TextBox>("MessageSearchBox").Text = Query;
                await ManagerAsync(ui);
                Assert.AreEqual(Query, Find<TextBox>(ui, "SavedQuery").Text);
                var scope = Find<ComboBox>(ui, "SavedMailbox").SelectedItem!.ToString()!;
                Assert.Contains("alpha@example.invalid", scope);
                Assert.Contains("INBOX", scope);
                await SaveAsync(ui, Name);
                original = (await app.ListSavedSearchesAsync(a.AccountId)).Items.Single();
                Assert.AreEqual(Query, original.Query);
                Assert.AreEqual(Name, original.Name);
                Assert.AreEqual(a.Id, original.MailboxId);
                Assert.IsFalse(Find<ComboBox>(ui, "SavedMailbox").IsEnabled);
                proof.Frame(ui, "created");
                Find<TextBox>(ui, "SavedName").Text = "Revised";
                Press(ui, "RenameSearch");
                await ui.WaitAsync(() => Find<ComboBox>(ui, "SavedPicker").SelectedItem!.ToString()!.Contains("Revised"), "rename");
                Find<TextBox>(ui, "SavedQuery").Text = "subject:Other";
                Press(ui, "UpdateSearch");
                await ui.WaitAsync(() => Find<Button>(ui, "RunSearch").IsEffectivelyEnabled, "update");
                var next = (await app.ListSavedSearchesAsync(a.AccountId)).Items.Single();
                Assert.AreEqual(original.Id, next.Id);
                Assert.AreEqual("Revised", next.Name);
                Assert.AreEqual("subject:Other", next.Query);
                Find<TextBox>(ui, "SavedQuery").Text = Query;
                Press(ui, "UpdateSearch");
                await ui.WaitAsync(() => Find<Button>(ui, "RunSearch").IsEffectivelyEnabled, "restore");
                Press(ui, "CloseSearch");
                await ui.WaitAsync(() => !Open(ui), "close");
                CollectionAssert.AreEqual(new[] { "ordinary" }, ui.Browse.RecentSearches.ToArray());
                Assert.IsEmpty((await app.ListSavedSearchesAsync(b.AccountId)).Items);
                await ui.CloseAndPersistAsync();
            }

            await using var reopened = await f.OpenAppAsync();
            f.Imap.FailWith = new IOException("Offline");
            using var other = new JourneyWindow(reopened);
            await other.OpenAsync(b.AccountId);
            await ManagerAsync(other);
            var choice = Find<ComboBox>(other, "SavedPicker");
            Assert.AreEqual(2, choice.ItemCount);
            choice.SelectedIndex = 1;
            Assert.AreEqual(Query, Find<TextBox>(other, "SavedQuery").Text);
            Press(other, "RunSearch");
            await other.WaitAsync(() => !Open(other) && other.Browse.SearchQuery == Query
                && other.Rows.Items.OfType<ThreadRow>().Any(t => t.OpenMessage?.Id == hit), "offline");
            Assert.AreEqual(a.AccountId, other.Browse.SelectedAccountId);
            Assert.AreEqual(a.AccountId, other.Compose.SelectedAccountId);
            Assert.AreEqual(a.Id, other.Browse.SelectedMailboxId);
            var scopeText = other.Get<TextBlock>("SavedScopeText");
            Assert.IsTrue(scopeText.IsEffectivelyVisible);
            Assert.Contains("alpha@example.invalid", scopeText.Text!);
            Assert.Contains("INBOX", scopeText.Text!);
            Assert.Contains("Revised", scopeText.Text!);
            proof.Frame(other, "offline");
            var input = other.Get<TextBox>("MessageSearchBox");
            input.Focus();
            other.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await other.WaitAsync(() => other.Browse.SelectedMailboxId == a.Id && input.Text == Query, "rerun");
            CollectionAssert.AreEqual(new[] { "ordinary" }, other.Browse.RecentSearches.ToArray());
            input.Text = string.Empty;
            await other.WaitAsync(() => other.Browse.SelectedMailboxId == b.Id && string.IsNullOrEmpty(other.Browse.SearchQuery)
                && !scopeText.IsEffectivelyVisible, "clear");
            Assert.AreEqual(b.AccountId, other.Compose.SelectedAccountId);
            Assert.HasCount(1, (await reopened.ListSavedSearchesAsync(a.AccountId)).Items);
            await ManagerAsync(other);
            Find<ComboBox>(other, "SavedPicker").SelectedIndex = 1;
            Press(other, "DeleteSearch");
            proof.Frame(other, "confirm");
            Escape(other);
            await other.WaitAsync(() => !Open(other), "cancel deletion");
            Assert.HasCount(1, (await reopened.ListSavedSearchesAsync(a.AccountId)).Items);
            await ManagerAsync(other);
            Find<ComboBox>(other, "SavedPicker").SelectedIndex = 1;
            Press(other, "DeleteSearch");
            Press(other, "ConfirmSearchDelete");
            await other.WaitAsync(() => Find<ComboBox>(other, "SavedPicker").ItemCount == 1, "deleted");
            Press(other, "CloseSearch");
            await other.WaitAsync(() => !Open(other), "done");
            Assert.IsEmpty((await reopened.ListSavedSearchesAsync(a.AccountId)).Items);
            var kept = (await reopened.ListMessagesAsync(a.AccountId, a.Id)).Select(m => m.Id).ToArray();
            Assert.HasCount(3, kept);
            Assert.Contains(hit, kept);
            CollectionAssert.AreEqual(new[] { "ordinary" }, other.Browse.RecentSearches.ToArray());
            proof.Write("evidence", new { original, hit, kept, returned = other.Browse.SelectedMailboxId,
                prior = b.Id, recent = other.Browse.RecentSearches });
        });

    [TestMethod]
    public Task Unified_requires_an_explicit_scope_and_a_stale_dialog_cannot_run_for_a_removed_account() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var b = await AddAsync(f, app, "bravo");
            var a = await AddAsync(f, app, "alpha");
            using var ui = new JourneyWindow(app);
            await ui.View.InitializeBrowseAsync();
            Assert.IsTrue(ui.Browse.ShowingUnifiedInbox);
            await ManagerAsync(ui);
            var boxes = Find<ComboBox>(ui, "SavedMailbox");
            Assert.IsNull(boxes.SelectedItem);
            Find<TextBox>(ui, "SavedName").Text = Name;
            Find<TextBox>(ui, "SavedQuery").Text = Query;
            Assert.IsFalse(Find<Button>(ui, "SaveSearch").IsEffectivelyEnabled);
            boxes.SelectedItem = boxes.Items.Cast<object>().Single(item =>
                item.ToString()!.Contains("alpha@") && item.ToString()!.Contains("INBOX"));
            await SaveAsync(ui, Name);
            await using var peer = await f.OpenAppAsync();
            await peer.RemoveAccountAsync(a.AccountId);
            Press(ui, "RunSearch");
            await ui.WaitAsync(() => !Open(ui) && ui.Get<TextBlock>("SavedScopeText").IsEffectivelyVisible,
                "lost account");
            Assert.Contains("unavailable", ui.Get<TextBlock>("SavedScopeText").Text!);
            Assert.IsEmpty(ui.Browse.Messages);
            Assert.IsFalse(ui.Browse.CanBeginBatch);
            Assert.IsTrue(string.IsNullOrEmpty(ui.Get<TextBox>("MessageSearchBox").Text));
            await ui.NavigateAsync(b.AccountId, ShellNavKind.Account);
            await ManagerAsync(ui);
            Assert.AreEqual(1, Find<ComboBox>(ui, "SavedPicker").ItemCount);
            Assert.IsTrue(Find<ComboBox>(ui, "SavedMailbox").Items.Cast<object>().All(o => !o.ToString()!.Contains("alpha@")));
            Assert.IsTrue(string.IsNullOrEmpty(Find<TextBox>(ui, "SavedQuery").Text));
            Assert.IsEmpty(ui.Browse.RecentSearches);
            Escape(ui);
            await ui.WaitAsync(() => !Open(ui), "leave");
            Assert.HasCount(3, await app.ListMessagesAsync(b.AccountId, b.Id));
        });

    internal static async Task RunFirstAsync(JourneyWindow ui, string query)
    {
        await ManagerAsync(ui);
        Find<ComboBox>(ui, "SavedPicker").SelectedIndex = 1;
        Press(ui, "RunSearch");
        await ui.WaitAsync(() => !Open(ui) && ui.Get<TextBlock>("SavedScopeText").IsEffectivelyVisible
            && ui.Browse.SearchQuery == query && ui.Editor.IsEnabled, "run first");
    }

    [TestMethod]
    [DataRow("typing")]
    [DataRow("chip")]
    [DataRow("blank")]
    public Task Temporary_changes_never_widen_the_fixed_scope_or_replace_the_stored_query(string edit) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var b = await AddAsync(f, app, "bravo");
            var a = await AddAsync(f, app, "alpha");
            const string raw = "in:anywhere 中文";
            var saved = await app.SaveSearchAsync(a.AccountId, a.Id, Name, raw);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(b.AccountId);
            await RunFirstAsync(ui, raw);
            Assert.AreEqual(a.Id, ui.Browse.Messages.Single().MailboxId);
            var input = ui.Get<TextBox>("MessageSearchBox");
            if (edit == "chip") ui.Press("AttachmentFilterButton");
            else input.Text = edit == "typing" ? "in:anywhere subject:Other" : "    ";
            await ui.WaitAsync(() => ui.Browse.SearchQuery != raw, "edited");
            if (edit != "blank")
            {
                Assert.HasCount(1, ui.Browse.Messages);
                Assert.AreEqual(a.Id, ui.Browse.Messages.Single().MailboxId);
                Assert.AreEqual(edit == "typing" ? "3" : "1", ui.Browse.Messages.Single().RemoteId);
                Assert.Contains("Edited", ui.Get<TextBlock>("SavedScopeText").Text!);
                await ui.View.RefreshAfterAccountWorkAsync();
                Assert.AreEqual(a.Id, ui.Browse.Messages.Single().MailboxId);
                await ManagerAsync(ui);
                Assert.AreEqual(ui.Browse.SearchQuery, Find<TextBox>(ui, "SavedQuery").Text);
                Escape(ui);
                await ui.WaitAsync(() => !Open(ui), "keep temporary");
                ui.Press("LeaveSavedSearch");
            }
            await ui.WaitAsync(() => ui.Browse.SelectedMailboxId == b.Id && ui.Browse.SearchQuery.Length == 0, "returned");
            Assert.AreEqual(b.AccountId, ui.Compose.SelectedAccountId);
            Assert.AreEqual(saved, (await app.ListSavedSearchesAsync(a.AccountId)).Items.Single());
            Assert.IsEmpty(ui.Browse.RecentSearches);
        });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Removing_the_active_owner_invalidates_the_panel_and_scope_before_reuse(bool manager)
        => ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var b = await AddAsync(f, app, "bravo");
            var a = await AddAsync(f, app, "alpha");
            await app.SaveSearchAsync(a.AccountId, a.Id, Name, Query);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(b.AccountId);
            await RunFirstAsync(ui, Query);
            if (manager) await ManagerAsync(ui);
            await using var peer = await f.OpenAppAsync();
            await peer.RemoveAccountAsync(a.AccountId);
            await ui.View.RefreshAfterAccountWorkAsync();
            Assert.IsFalse(Open(ui));
            Assert.IsNull(ui.Compose.SelectedAccountId);
            Assert.IsNull(ui.Browse.SelectedAccountId);
            Assert.IsEmpty(ui.Browse.Threads);
            Assert.IsFalse(ui.Browse.CanBeginBatch);
            Assert.IsEmpty(ui.Get<TextBox>("MessageSearchBox").Text!);
            Assert.Contains("unavailable", ui.Get<TextBlock>("SavedScopeText").Text!);
            ui.Press("LeaveSavedSearch");
            await ui.WaitAsync(() => ui.Browse.SelectedMailboxId == b.Id && !ui.Get<Control>("SavedScope").IsVisible, "back");
            Assert.AreEqual(b.AccountId, ui.Compose.SelectedAccountId);
            Assert.IsTrue(ui.Browse.Messages.All(m => m.AccountId == b.AccountId));
        });

    [TestMethod]
    public Task Corruption_duplicate_names_and_conflicting_writes_leave_the_valid_selection_actionable() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = await AddAsync(f, app, "alpha");
            var saved = await app.SaveSearchAsync(a.AccountId, a.Id, Name, Query);
            await app.SetPreferenceAsync($"browse.savedSearch.{a.AccountId:N}.bad", "{");
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a.AccountId);
            await ManagerAsync(ui);
            var warning = Find<TextBlock>(ui, "SavedWarning");
            Assert.IsTrue(warning.IsEffectivelyVisible);
            Assert.Contains("1", warning.Text!);
            Find<TextBox>(ui, "SavedName").Text = Name;
            Find<TextBox>(ui, "SavedQuery").Text = "replacement";
            Press(ui, "SaveSearch");
            await ui.WaitAsync(() => Find<TextBlock>(ui, "SavedStatus").Text!.Contains("already exists"), "duplicate");
            Assert.AreEqual("replacement", Find<TextBox>(ui, "SavedQuery").Text);
            Find<ComboBox>(ui, "SavedPicker").SelectedIndex = 1;
            await using var peer = await f.OpenAppAsync();
            var current = await peer.RenameSavedSearchAsync(saved, "Newer");
            Find<TextBox>(ui, "SavedQuery").Text = "stale attempt";
            Press(ui, "UpdateSearch");
            await ui.WaitAsync(() => Find<TextBlock>(ui, "SavedStatus").Text!.Contains("unavailable"), "stale");
            Assert.AreEqual(current, (await app.ListSavedSearchesAsync(a.AccountId)).Items.Single());
            new JourneyEvidence("saved-conflict").Frame(ui, "refused");
            Press(ui, "CloseSearch");
            await ui.WaitAsync(() => !Open(ui), "cancel");
            await RunFirstAsync(ui, Query);
            Assert.Contains("Newer", ui.Get<TextBlock>("SavedScopeText").Text!);
        });

    [TestMethod]
    public Task A_removed_account_cannot_supply_the_default_input_of_another_saved_search()
        => ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var b = await AddAsync(f, app, "bravo");
            var a = await AddAsync(f, app, "alpha");
            await app.SaveSearchAsync(a.AccountId, a.Id, Name, Query);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(b.AccountId);
            await RunFirstAsync(ui, Query);
            await using var peer = await f.OpenAppAsync();
            await peer.RemoveAccountAsync(a.AccountId);
            await ManagerAsync(ui);
            Assert.AreEqual(1, Find<ComboBox>(ui, "SavedPicker").ItemCount);
            Assert.IsTrue(string.IsNullOrEmpty(Find<TextBox>(ui, "SavedQuery").Text));
            Assert.IsNull(Find<ComboBox>(ui, "SavedMailbox").SelectedItem);
            Assert.IsNull(ui.Browse.SelectedAccountId);
            Assert.AreEqual(0, ui.Browse.Messages.Count);
            Assert.IsNull(ui.Compose.SelectedAccountId);
            Escape(ui);
            await ui.WaitAsync(() => !Open(ui), "close after removal");
            Assert.IsEmpty(ui.Get<TextBox>("MessageSearchBox").Text!);
            Assert.Contains("unavailable", ui.Get<TextBlock>("SavedScopeText").Text!);
        });

    [TestMethod]
    public Task Returning_to_a_removed_origin_must_not_arm_the_composer_for_a_removed_owner()
        => ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var b = await AddAsync(f, app, "bravo");
            var a = await AddAsync(f, app, "alpha");
            await app.SaveSearchAsync(a.AccountId, a.Id, Name, Query);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(b.AccountId);
            await RunFirstAsync(ui, Query);
            await using var peer = await f.OpenAppAsync();
            await peer.RemoveAccountAsync(b.AccountId);
            ui.Press("LeaveSavedSearch");
            await ui.WaitAsync(() => string.IsNullOrEmpty(ui.Browse.SearchQuery) && ui.Editor.IsEnabled, "return to lost owner");
            Assert.IsNull(ui.Browse.SelectedAccountId);
            Assert.IsNull(ui.Browse.SelectedMailboxId);
            Assert.IsNull(ui.Compose.SelectedAccountId);
            Assert.IsEmpty(ui.Browse.Messages);
            Assert.IsFalse(ui.Browse.CanBeginBatch);
            Assert.IsFalse(ui.Browse.ShowingUnifiedInbox);
            Assert.Contains("unavailable", ui.Get<TextBlock>("SavedScopeText").Text!);
            Assert.IsFalse(ui.Get<Button>("LeaveSavedSearch").IsEffectivelyVisible);
            await ui.NavigateAsync(a.AccountId, ShellNavKind.Account);
            Assert.IsFalse(ui.Get<Control>("SavedScope").IsEffectivelyVisible);
        });

    [TestMethod]
    public Task Changing_or_deleting_an_active_item_updates_only_the_saved_selection()
        => ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var b = await AddAsync(f, app, "bravo");
            var a = await AddAsync(f, app, "alpha");
            await app.SaveSearchAsync(a.AccountId, a.Id, Name, Query);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(b.AccountId);
            await RunFirstAsync(ui, Query);
            await ManagerAsync(ui);
            Assert.AreEqual(1, Find<ComboBox>(ui, "SavedPicker").SelectedIndex);
            Find<TextBox>(ui, "SavedQuery").Text = "subject:Other";
            Press(ui, "UpdateSearch");
            await ui.WaitAsync(() => Find<Button>(ui, "RunSearch").IsEffectivelyEnabled, "updated active query");
            Press(ui, "CloseSearch");
            await ui.WaitAsync(() => !Open(ui) && ui.Browse.SearchQuery == "subject:Other" && ui.Editor.IsEnabled, "changed");
            Assert.AreEqual("3", ui.Browse.Messages.Single().RemoteId);
            await ManagerAsync(ui);
            Press(ui, "DeleteSearch");
            Press(ui, "ConfirmSearchDelete");
            await ui.WaitAsync(() => Find<ComboBox>(ui, "SavedPicker").ItemCount == 1, "deleted active");
            Press(ui, "CloseSearch");
            await ui.WaitAsync(() => !Open(ui) && ui.Browse.SelectedMailboxId == b.Id && ui.Editor.IsEnabled, "return to b");
            Assert.IsEmpty((await app.ListSavedSearchesAsync(a.AccountId)).Items);
            Assert.AreEqual(b.AccountId, ui.Compose.SelectedAccountId);
            Assert.IsFalse(ui.Get<TextBlock>("SavedScopeText").IsEffectivelyVisible);
            Assert.IsEmpty(ui.Browse.RecentSearches);
            Assert.HasCount(3, await app.ListMessagesAsync(a.AccountId, a.Id));
        });
}
