using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.Core.Smtp;
using Mailtide.Core.Tests.Protocol;
using Microsoft.Data.Sqlite;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;
using static Mailtide.Desktop.Tests.DraftConflictTests;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed partial class ComposeJourneyTests
{
    private const string Author = "alpha@example.invalid";
    private const string Other = "beta@example.invalid";
    private const string Sender = "source@example.invalid";
    private const string CopyTo = "cc@example.invalid";
    private const string Dest = "destination@example.invalid";
    private const string Hidden = "blind@example.invalid";
    private const string Peer = "peer@example.invalid";
    private const string Sign = "Signature A";
    private const string Title = "Weekly";
    private const string SourceText = "Original text";
    private const string Local = "My local text";
    private const string Html = "<p>My local text</p>";
    private static readonly byte[] Received = [0, 31, 1, 254, 18];
    private static readonly byte[] Attached = [1, 2, 3, 4];

    private sealed class Scene : IAsyncDisposable
    {
        public DesktopAppFixture Fixture { get; } = new();
        public LoopbackSmtpServer Smtp { get; } = LoopbackSmtpServer.Start(Author, "synthetic");
        public LoopbackSmtpServer PeerSmtp { get; } = LoopbackSmtpServer.Start(Other, "synthetic");
        public Guid A { get; private set; }
        public Guid B { get; private set; }
        public string BHandle { get; private set; } = null!;
        public string Root => Fixture.AppDataDirectory;
        public Task<MailtideApp> OpenAsync() => MailtideApp.OpenAsync(Root, Fixture.SecureStorage, Fixture.OAuth,
            Fixture.Imap, new MailKitSmtpClientFactory());

        public async Task SeedAsync()
        {
            Fixture.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 42 });
            Fixture.Imap.SeedMessages("INBOX", new RemoteMessage("1", Title, Sender,
                DateTimeOffset.UnixEpoch, true, SourceText)
            {
                ToAddresses = [Author, Peer], CcAddresses = [Author, CopyTo, Peer],
                InternetMessageId = "<source@example.invalid>", References = ["<root@example.invalid>"],
                Attachments = [new("report.bin", "application/octet-stream", Received)],
            });
            await using var app = await OpenAsync();
            A = (await app.AddManualAccountAsync(Login("alpha") with { DisplayName = "Same", SmtpPort = Smtp.Port })).Id;
            var b = await app.AddManualAccountAsync(Login("beta") with { DisplayName = "Same", SmtpPort = PeerSmtp.Port });
            B = b.Id;
            BHandle = b.CredentialHandle;
            await app.SetAccountSignatureAsync(A, Sign);
            await app.SetAccountSignatureAsync(B, "Signature B");
            await app.SyncNowAsync(A);
            Assert.HasCount(1, await app.ListUnifiedInboxAsync());
        }

        public void Audit(int drafts, int queued)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(Root, "mailtide.db"), Pooling = false, Mode = SqliteOpenMode.ReadOnly,
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            object? Query(string sql)
            {
                command.CommandText = sql;
                return command.ExecuteScalar();
            }
            Assert.AreEqual("ok", Query("PRAGMA integrity_check"));
            Assert.IsNull(Query("PRAGMA foreign_key_check"));
            Assert.AreEqual((long)drafts, Query("SELECT count(*) FROM Drafts"));
            Assert.AreEqual((long)queued, Query("SELECT count(*) FROM OutboxItems"));
            Assert.AreEqual(0L, Query($"SELECT count(*) FROM Drafts WHERE AccountId != '{A:D}' COLLATE NOCASE"));
            Assert.AreEqual(0L, Query($"SELECT count(*) FROM OutboxItems WHERE AccountId != '{A:D}' COLLATE NOCASE"));
            Assert.IsEmpty(Directory.EnumerateFiles(Root, ".sync-*.journal"));
            Assert.IsEmpty(PeerSmtp.EnvelopeSenders);
        }

        public async ValueTask DisposeAsync()
        {
            await PeerSmtp.DisposeAsync();
            await Smtp.DisposeAsync();
            Fixture.Dispose();
        }
    }

    private static async Task AttachAsync(JourneyWindow ui, byte[] bytes)
    {
        var picker = (ReselectPicker)ui.Window.StorageProvider;
        int before = ui.Compose.DraftAttachments.Count;
        picker.Results.Enqueue([OriginalFile.Make(() => Task.FromResult<Stream>(new MemoryStream(bytes)))]);
        ui.Press("AttachDraftButton");
        await ui.WaitAsync(() => ui.Get<ListBox>("DraftAttachmentsList").ItemCount == before + 1, "attach");
    }

    private static async Task PrepareAsync(JourneyWindow ui, string path)
    {
        switch (path)
        {
            case "new": case "failed": await ui.NewAsync(); break;
            case "reply-all": await ui.FromMessageAsync("Reply All"); break;
            case "forward": await ui.FromMessageAsync("Forward"); break;
            case "eml": await ui.FromMessageAsync("Forward as Attachment"); break;
            case "conflict": await ui.FromMessageAsync("Reply"); break;
            default: throw new ArgumentOutOfRangeException(nameof(path));
        }
        StringAssert.Contains(ui.Body.Text!, Sign);
        if (path is "new" or "failed") ui.Get<TextBox>("ComposeSubjectBox").Text = Title;
        if (path is not ("reply-all" or "conflict")) ui.Get<TextBox>("ComposeToBox").Text = Dest;
        if (!ui.Get<TextBox>("ComposeBccBox").IsVisible) ui.Press("ShowCcBccButton");
        if (path != "reply-all") ui.Get<TextBox>("ComposeCcBox").Text = CopyTo;
        ui.Get<TextBox>("ComposeBccBox").Text = Hidden;
        ui.Body.Text = Local + ui.Body.Text;
        if (path is "new" or "conflict")
        {
            if (!ui.Get<TextBox>("ComposeHtmlBox").IsVisible) ui.Press("ShowHtmlButton");
            ui.Get<TextBox>("ComposeHtmlBox").Text = Html;
        }
        await AttachAsync(ui, Attached);
    }

    [TestMethod]
    [DataRow("new")]
    [DataRow("reply-all")]
    [DataRow("forward")]
    [DataRow("eml")]
    public async Task An_editor_journey_survives_close_queue_reopen_and_one_real_smtp_submission(string path) =>
        await ShellHost.RunAsync(async () =>
        {
            var evidence = new JourneyEvidence(path);
            await using var scene = new Scene();
            await scene.SeedAsync();
            Guid draft;
            await using (var app = await scene.OpenAsync())
            using (var ui = new JourneyWindow(app))
            {
                await ui.OpenAsync(scene.A);
                await PrepareAsync(ui, path);
                draft = ui.Compose.SelectedDraftId!.Value;
                evidence.Frame(ui, "editor");
                await ui.CloseAndPersistAsync();
            }
            scene.Audit(1, 0);
            await ReopenAndSendAsync(scene, evidence, path, draft);
        }, typeof(ReselectPicker));

    private static async Task ReopenAndSendAsync(Scene scene, JourneyEvidence evidence, string path, Guid draft)
    {
        int held = path == "conflict" ? 1 : 0;
        int initial = path == "failed" ? 1 : 0;
        await using (var app = await scene.OpenAsync())
        using (var ui = new JourneyWindow(app))
        {
            await ui.OpenAsync(scene.A);
            await ui.SelectDraftAsync(draft);
            StringAssert.Contains(ui.Body.Text!, Local);
            Assert.AreEqual(scene.A, ui.Compose.SelectedAccountId);
            Assert.AreEqual(path is "eml" or "forward" ? 2 : 1, ui.Compose.DraftAttachments.Count);
            evidence.Frame(ui, "reopened");
            await ui.SendAsync();
            Assert.AreEqual(OutboxItemState.Queued, (await app.ListOutboxAsync(scene.A)).Single().State);
            Assert.AreEqual(initial, scene.Smtp.EnvelopeSenders.Count);
            await ui.CloseAndPersistAsync();
        }
        scene.Audit(held, 1);
        await using (var app = await scene.OpenAsync())
        using (var ui = new JourneyWindow(app))
        {
            await ui.OpenAsync(scene.A);
            await ui.NavigateAsync(scene.A, ShellNavKind.Outbox);
            Assert.HasCount(1, ui.Compose.OutboxItems);
            evidence.Frame(ui, "queued");
            await ui.SyncAsync();
            Assert.IsEmpty(await app.ListOutboxAsync(scene.A));
            Assert.HasCount(1, scene.Smtp.AcceptedMessages);
            await ui.CloseAndPersistAsync();
        }
        await using var reopened = await scene.OpenAsync();
        await reopened.SendNowAsync(scene.A);
        Assert.IsEmpty(await reopened.ListOutboxAsync(scene.A));
        Assert.IsEmpty(await reopened.ListOutboxAsync(scene.B));
        Assert.HasCount(held, await reopened.ListDraftsAsync(scene.A));
        Assert.AreEqual(initial + 1, scene.Smtp.EnvelopeSenders.Count);
        Assert.AreEqual(initial + 1, scene.Smtp.CompleteData);
        Assert.IsTrue(scene.Smtp.EnvelopeSenders.All(address => address == Author));
        scene.Audit(held, 0);
        await VerifyMimeAsync(scene.Smtp, evidence, path);
    }
}
