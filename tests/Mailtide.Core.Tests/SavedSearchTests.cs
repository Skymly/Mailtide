using System.Text.Json;
using System.Text.Json.Nodes;
using Mailtide.Core.Imap;
using static Mailtide.Core.Tests.UpgradeMatrixTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SavedSearchTests
{
    private const string Raw = "  中文  from:ada has:attachment  ";
    private const string Name = "Café 项目";
    private const string Recent = "browse.recentSearch";

    private static RemoteMessage Letter(byte owner, string path, int uid = 1) =>
        new(uid.ToString(), "Same", "Ada <ada@example.invalid>", DateTimeOffset.UnixEpoch.AddMinutes(uid),
            true, $"中文 private-body-{owner}-{path}-{uid}")
        {
            InternetMessageId = $"<shared-{uid}@host.invalid>",
            Attachments = [new("report.txt", "text/plain", [owner, (byte)uid])],
        };

    private static async Task<MailboxInfo> AddAsync(CoreAppFixture f, MailtideApp app, byte seed = 1)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox),
            new RemoteMailbox("Lab", "Lab", null));
        foreach (var path in new[] { "INBOX", "Lab" })
            f.Imap.SeedMessages(path, Letter(seed, path));
        var a = await app.AddManualAccountAsync(new("Same", "user@example.invalid",
            "imap.example.invalid", 993, "smtp.example.invalid", 465, "synthetic"));
        await app.SyncNowAsync(a.Id);
        return (await app.ListMailboxesAsync(a.Id)).Single(m => m.Name == "Lab");
    }

    private static string Prefix(Guid a) => $"browse.savedSearch.{a:N}.";
    private static string Key(SavedSearch search) => Prefix(search.AccountId) + $"{search.MailboxId:N}.{search.Id:N}";

    private static string? Read(CoreAppFixture f, SavedSearch search)
    {
        using var db = Inspect(f.AppDataDirectory);
        return (string?)Query(db, $"SELECT Value FROM Preferences WHERE Key='{Key(search)}'");
    }

    [TestMethod]
    public async Task Saving_keeps_raw_conditions_but_no_hits_selection_body_or_recent_history()
    {
        using var f = new CoreAppFixture();
        SavedSearch saved;
        Guid expectedId;
        await using (var app = await f.OpenAppAsync())
        {
            var box = await AddAsync(f, app);
            await app.SetPreferenceAsync(Recent, "existing condition");
            var empty = await app.ListSavedSearchesAsync(box.AccountId);
            Assert.IsEmpty(empty.Items);
            Assert.AreEqual(0, empty.UnreadableCount);
            saved = await app.SaveSearchAsync(box.AccountId, box.Id, "  " + Name, Raw);
            expectedId = (await app.ListMessagesAsync(box.AccountId, box.Id)).Single().Id;
            var raw = Read(f, saved);
            Assert.IsNotNull(raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.AreEqual(1, doc.RootElement.GetProperty("Version").GetInt32());
            var data = doc.RootElement.GetProperty("Search");
            CollectionAssert.AreEquivalent(new[] { "Id", "Revision", "AccountId", "MailboxId",
                "Name", "Query", "OriginalName", "OriginalPath", "OriginalRole" },
                data.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.AreEqual(Raw, data.GetProperty("Query").GetString());
            Assert.DoesNotContain("private-body", raw);
            Assert.DoesNotContain(expectedId.ToString("D"), raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("report.txt", raw);
            Assert.AreEqual(Name, saved.Name);
            Assert.AreNotEqual(Guid.Empty, saved.Revision);
            Assert.AreNotEqual(Guid.Empty, saved.Id);
        }
        await using var reopened = await f.OpenAppAsync();
        f.Imap.FailWith = new IOException("Must stay offline");
        var found = (await reopened.ListSavedSearchesAsync(saved.AccountId)).Items.Single();
        Assert.AreEqual(saved, found);
        var result = await reopened.RunSavedSearchAsync(found);
        Assert.AreEqual(expectedId, result.Messages.Single().Id);
        Assert.AreEqual("existing condition", await reopened.GetPreferenceAsync(Recent));
        SyntheticEvidence.Write("search-contract", new { saved, expectedId, result.Mailbox.Id, number = result.Messages.Count });
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow("中文 from:ada has:attachment")]
    [DataRow("in:Lab 中文 OR subject:missing")]
    [DataRow("in:anywhere 中文 OR in:inbox subject:Same")]
    [DataRow("in:Lab")]
    [DataRow("label:Lab -in:archive")]
    public async Task A_saved_scope_survives_rename_and_recomputes_without_accepting_a_replacement(string query)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var other = await AddAsync(f, app, 2);
        var foreign = await app.SaveSearchAsync(other.AccountId, other.Id, Name, query);
        var box = await AddAsync(f, app);
        var a = box.AccountId;
        var saved = await app.SaveSearchAsync(a, box.Id, Name, query);
        Assert.AreNotEqual(saved.Id, foreign.Id);
        Assert.AreEqual(saved, (await app.ListSavedSearchesAsync(a)).Items.Single());
        var id = (await app.ListMessagesAsync(a, box.Id)).Single().Id;
        Assert.AreEqual(id, (await app.RunSavedSearchAsync(saved)).Messages.Single().Id);
        await app.RenameMailboxAsync(box, "Renamed");
        f.Imap.SeedMessages("Renamed", Letter(1, "Lab"), Letter(1, "Lab", 2));
        await app.SyncNowAsync(a);
        var next = await app.RunSavedSearchAsync(saved);
        Assert.AreEqual("Renamed", next.Mailbox.Name);
        Assert.AreEqual(box.Id, next.Mailbox.Id);
        Assert.AreEqual(id, next.Messages.Last().Id);
        CollectionAssert.AreEqual(new[] { "2", "1" }, next.Messages.Select(m => m.RemoteId).ToArray());
        Assert.IsTrue(next.Messages.All(m => m.AccountId == a && m.MailboxId == box.Id));
        await app.DeleteMailboxAsync(next.Mailbox);
        var replacement = await app.CreateMailboxAsync(a, "Lab");
        f.Imap.SeedMessages("Lab", Letter(3, "Lab"));
        await app.SyncNowAsync(a);
        Assert.AreNotEqual(box.Id, replacement.Id);
        Assert.HasCount(1, await app.ListMessagesAsync(a, replacement.Id));
        await using var peer = await f.OpenAppAsync();
        var unavailable = await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(
            () => peer.RunSavedSearchAsync(saved));
        Assert.Contains("mailbox", unavailable.Message, StringComparison.OrdinalIgnoreCase);
        Assert.AreEqual(saved, (await peer.ListSavedSearchesAsync(a)).Items.Single());
        var stillThere = (await peer.RunSavedSearchAsync(foreign)).Messages.Single();
        Assert.AreEqual(other.AccountId, stillThere.AccountId);
        Assert.AreEqual(other.Id, stillThere.MailboxId);
        await peer.DeleteSavedSearchAsync(saved);
        Assert.HasCount(1, await peer.ListMessagesAsync(a, replacement.Id));
        Assert.IsNull(Read(f, saved));
        SyntheticEvidence.Write("saved-scope", new
        {
            query, owner = a, original = box.Id, current = next.Mailbox.Id, replaced = replacement.Id,
            seen = next.Messages.Select(m => m.Id), foreign = other.AccountId, unaffected = stillThere.Id,
            unavailable.Message,
        });
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    public async Task Each_mailbox_owns_its_names_and_concurrent_windows_cannot_overwrite_each_other()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var box = await AddAsync(f, app);
        var a = box.AccountId;
        var inbox = (await app.ListMailboxesAsync(a)).Single(m => m.Role == MailboxRole.Inbox);
        await using var peer = await f.OpenAppAsync();
        var first = await app.SaveSearchAsync(a, box.Id, Name, Raw);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => peer.SaveSearchAsync(a, box.Id, " CAFE\u0301 项目 ", "other"));
        var second = await peer.SaveSearchAsync(a, inbox.Id, Name, "subject:Same");
        var renamed = await peer.RenameSavedSearchAsync(first, "Revised");
        Assert.AreEqual(first.Id, renamed.Id);
        Assert.AreNotEqual(first.Revision, renamed.Revision);
        Assert.AreEqual(Raw, renamed.Query);
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.UpdateSavedSearchAsync(first, "lost"));
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.DeleteSavedSearchAsync(first));
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.RunSavedSearchAsync(first));
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(
            () => app.RunSavedSearchAsync(renamed with { MailboxId = inbox.Id }));
        var updated = await app.UpdateSavedSearchAsync(renamed, "subject:missing");
        Assert.AreEqual(renamed.Name, updated.Name);
        Assert.AreEqual(renamed.Id, updated.Id);
        Assert.AreNotEqual(renamed.Revision, updated.Revision);
        Assert.IsEmpty((await peer.RunSavedSearchAsync(updated)).Messages);
        await app.DeleteSavedSearchAsync(updated);
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => peer.RenameSavedSearchAsync(updated, "late"));
        Assert.AreEqual(second, (await peer.ListSavedSearchesAsync(a)).Items.Single());
        Assert.HasCount(1, await app.ListMessagesAsync(a, box.Id));
    }

    [TestMethod]
    [DataRow("truncated")]
    [DataRow("unknown-version")]
    [DataRow("missing-scope")]
    [DataRow("wrong-owner")]
    [DataRow("wrong-mailbox")]
    [DataRow("misfiled")]
    [DataRow("duplicate-key")]
    public async Task An_unreadable_preference_is_isolated_and_never_overwritten(string fault)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var other = await AddAsync(f, app, 2);
        var box = await AddAsync(f, app);
        var a = box.AccountId;
        var saved = await app.SaveSearchAsync(a, box.Id, Name, Raw);
        var node = JsonNode.Parse(Read(f, saved)!)!.AsObject();
        var data = node["Search"]!.AsObject();
        if (fault == "unknown-version") node["Version"] = 2;
        if (fault == "missing-scope") data.Remove("MailboxId");
        if (fault == "wrong-owner") data["AccountId"] = other.AccountId;
        if (fault == "wrong-mailbox")
            data["MailboxId"] = (await app.ListMailboxesAsync(a)).Single(m => m.Role == MailboxRole.Inbox).Id;
        if (fault == "misfiled") data["Id"] = Guid.NewGuid();
        var damaged = fault switch
        {
            "truncated" => "{",
            "duplicate-key" => "{\"Version\":9," + node.ToJsonString()[1..],
            _ => node.ToJsonString(),
        };
        await app.SetPreferenceAsync(Key(saved), damaged);
        await using var peer = await f.OpenAppAsync();
        var clean = await peer.SaveSearchAsync(a, box.Id, "Other", "中文");
        var catalog = await peer.ListSavedSearchesAsync(a);
        Assert.AreEqual(1, catalog.UnreadableCount);
        Assert.AreEqual(clean, catalog.Items.Single());
        Assert.IsEmpty((await peer.ListSavedSearchesAsync(other.AccountId)).Items);
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.RunSavedSearchAsync(saved));
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.DeleteSavedSearchAsync(saved));
        Assert.AreEqual(damaged, Read(f, saved));
        Assert.HasCount(1, (await app.RunSavedSearchAsync(clean)).Messages);
        await peer.RemoveAccountAsync(a);
        Assert.IsNull(Read(f, saved));
        Assert.IsNull(Read(f, clean));
        Assert.HasCount(1, await app.ListMessagesAsync(other.AccountId, other.Id));
    }

    [TestMethod]
    public async Task A_stale_account_or_foreign_mailbox_cannot_capture_or_resurrect_a_query()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var box = await AddAsync(f, app);
        var b = await AddAsync(f, app, 2);
        await using var peer = await f.OpenAppAsync();
        var a = box.AccountId;
        var saved = await app.SaveSearchAsync(a, box.Id, Name, Raw);
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(
            () => app.SaveSearchAsync(a, b.Id, "Wrong", Raw));
        await Assert.ThrowsAsync<ArgumentException>(() => app.SaveSearchAsync(a, box.Id, "\r\n", Raw));
        await Assert.ThrowsAsync<ArgumentException>(() => app.SaveSearchAsync(a, box.Id, "Empty", " "));
        await Assert.ThrowsAsync<ArgumentException>(() => app.SaveSearchAsync(a, box.Id, "Other", "in:inbox test"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => app.DeleteSavedSearchAsync(saved, cts.Token));
        Assert.AreEqual(saved, (await peer.ListSavedSearchesAsync(a)).Items.Single());
        await peer.RemoveAccountAsync(a);
        Assert.IsNull(Read(f, saved));
        var replacement = await AddAsync(f, app, 3);
        Assert.IsEmpty((await app.ListSavedSearchesAsync(replacement.AccountId)).Items);
        Assert.IsEmpty((await app.ListSavedSearchesAsync(a)).Items);
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.RunSavedSearchAsync(saved));
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.SaveSearchAsync(a, box.Id, "old", Raw));
        await Assert.ThrowsExactlyAsync<SavedSearchUnavailableException>(() => app.UpdateSavedSearchAsync(saved, "lost"));
        Assert.IsNull(Read(f, saved));
    }

    [TestMethod]
    [DataRow("\"\"")]
    [DataRow("-\"\"")]
    [DataRow("OR OR")]
    [DataRow("is:failed")]
    [DataRow("subject:none OR is:failed")]
    [DataRow(" \"   \" ")]
    public async Task Incomplete_input_cannot_be_saved_as_a_match_all_condition(string query)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var box = await AddAsync(f, app);
        var saved = await app.SaveSearchAsync(box.AccountId, box.Id, Name, "subject:none");
        await Assert.ThrowsAsync<ArgumentException>(() => app.UpdateSavedSearchAsync(saved, query));
        Assert.IsEmpty((await app.RunSavedSearchAsync(saved)).Messages);
    }

    [TestMethod]
    [DataRow("insert")]
    [DataRow("update")]
    [DataRow("delete")]
    [DataRow("restored")]
    [DataRow("account")]
    public async Task An_uncommitted_preference_is_detected_and_can_be_retried(string operation)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var box = await AddAsync(f, app);
        var a = box.AccountId;
        var saved = await app.SaveSearchAsync(a, box.Id, Name, Raw);
        var original = Read(f, saved);
        var sql = operation switch
        {
            "insert" => "BEFORE INSERT ON Preferences BEGIN SELECT RAISE(IGNORE); END",
            "update" => "BEFORE UPDATE ON Preferences BEGIN SELECT RAISE(IGNORE); END",
            "restored" => "AFTER DELETE ON Preferences BEGIN INSERT INTO Preferences VALUES (OLD.Key, OLD.Value); END",
            _ => "BEFORE DELETE ON Preferences BEGIN SELECT RAISE(IGNORE); END",
        };
        DeliveryFaultTests.RunSql(f.AppDataDirectory, "CREATE TRIGGER block " + sql);
        if (operation == "account")
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => app.RemoveAccountAsync(a));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => operation switch
            {
                "insert" => app.SaveSearchAsync(a, box.Id, "Other", Raw),
                "update" => app.UpdateSavedSearchAsync(saved, "lost"),
                _ => app.DeleteSavedSearchAsync(saved),
            });
        DeliveryFaultTests.RunSql(f.AppDataDirectory, "DROP TRIGGER block");
        await using var peer = await f.OpenAppAsync();
        Assert.AreEqual(original, Read(f, saved));
        Assert.AreEqual(saved, (await peer.ListSavedSearchesAsync(a)).Items.Single());
        Assert.HasCount(1, (await peer.RunSavedSearchAsync(saved)).Messages);
        if (operation == "account") await peer.RemoveAccountAsync(a);
        else
        {
            var other = await peer.SaveSearchAsync(a, box.Id, "Other", "extra");
            await peer.DeleteSavedSearchAsync(await peer.RenameSavedSearchAsync(saved, "new name"));
            Assert.AreEqual(other, (await peer.ListSavedSearchesAsync(a)).Items.Single());
        }
        Assert.IsNull(Read(f, saved));
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Simultaneous_creates_or_renames_only_accept_one_writer(bool rename)
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var box = await AddAsync(f, app);
        await using var peer = await f.OpenAppAsync();
        var a = box.AccountId;
        var initial = rename ? await app.SaveSearchAsync(a, box.Id, "old", Raw) : null;
        using var barrier = new Barrier(2);
        async Task<SavedSearch?> WriteAsync(MailtideApp owner, string label)
        {
            Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(15)));
            try
            {
                return initial is null
                    ? await owner.SaveSearchAsync(a, box.Id, Name, label)
                    : await owner.RenameSavedSearchAsync(initial, label);
            }
            catch (InvalidOperationException ex)
            {
                if (rename) Assert.IsInstanceOfType<SavedSearchUnavailableException>(ex);
                else Assert.Contains("already exists", ex.Message);
                return null;
            }
        }

        var written = await Task.WhenAll(Task.Run(() => WriteAsync(peer, "left")),
            Task.Run(() => WriteAsync(app, "right")));
        var winner = written.Single(item => item != null)!;
        Assert.AreEqual(winner, (await peer.ListSavedSearchesAsync(a)).Items.Single());
        if (initial != null) Assert.AreEqual(initial.Id, winner.Id);
        SyntheticEvidence.Write("saved-race", new { rename, winner.Id, winner.Revision, winner.Name, winner.Query });
    }

    [TestMethod]
    public async Task Refining_a_bound_location_after_rename_preserves_the_label_and_allows_an_explicit_new_label()
    {
        using var f = new CoreAppFixture();
        await using var app = await f.OpenAppAsync();
        var box = await AddAsync(f, app);
        var first = await app.SaveSearchAsync(box.AccountId, box.Id, Name, "in:Lab 中文");
        await app.RenameMailboxAsync(box, "Renamed");
        var edited = await app.UpdateSavedSearchAsync(first, "in:Lab 中文 has:attachment");
        Assert.AreEqual(box.Id, (await app.RunSavedSearchAsync(edited)).Messages.Single().MailboxId);
        var newLabel = await app.UpdateSavedSearchAsync(edited, "in:Renamed 中文");
        Assert.AreEqual(box.Id, (await app.RunSavedSearchAsync(newLabel)).Messages.Single().MailboxId);
        await Assert.ThrowsAsync<ArgumentException>(() => app.UpdateSavedSearchAsync(newLabel, "in:INBOX 中文"));
        Assert.AreEqual(newLabel, (await app.ListSavedSearchesAsync(box.AccountId)).Items.Single());
    }
}
