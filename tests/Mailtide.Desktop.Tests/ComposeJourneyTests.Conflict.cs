using Avalonia.Controls;
using Avalonia.VisualTree;
using Mailtide.Core;
using static Mailtide.Desktop.Tests.DraftConflictTests;

namespace Mailtide.Desktop.Tests;

public sealed partial class ComposeJourneyTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Two_windows_keep_both_replies_and_send_only_the_explicit_copy(bool holdPeer) =>
        await ShellHost.RunAsync(async () =>
        {
            var evidence = new JourneyEvidence(holdPeer ? "conflict-peer" : "conflict");
            await using var scene = new Scene();
            await scene.SeedAsync();
            await using var background = await scene.OpenAsync();
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scene.Fixture.SecureStorage.BeforeRead = (key, ct) =>
            {
                if (key != scene.BHandle) return Task.CompletedTask;
                blocked.TrySetResult();
                return resume.Task.WaitAsync(ct);
            };
            var peer = holdPeer ? background.SyncNowAsync(scene.B) : Task.CompletedTask;
            try
            {
                if (holdPeer) await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await RunConflictAsync(scene, evidence);
                Assert.AreEqual(holdPeer, blocked.Task.IsCompleted);
                Assert.AreEqual(!holdPeer, peer.IsCompleted);
            }
            finally
            {
                resume.TrySetResult();
                await peer;
            }
        }, typeof(ReselectPicker));

    private static async Task RunConflictAsync(Scene scene, JourneyEvidence evidence)
    {
        Guid original;
        Guid copy;
        byte[] replacement = [1, 2, 3, 9];
        await using (var app = await scene.OpenAsync())
        using (var ui = new JourneyWindow(app))
        {
            await ui.OpenAsync(scene.A);
            await PrepareAsync(ui, "conflict");
            original = ui.Compose.SelectedDraftId!.Value;
            await ui.CloseAndPersistAsync();
        }

        await using (var app = await scene.OpenAsync())
        using (var left = new JourneyWindow(app))
        {
            await left.OpenAsync(scene.A);
            await left.SelectDraftAsync(original);
            var reviewed = left.Compose.DraftAttachments.Single();
            await using (var writer = await scene.OpenAsync())
            using (var right = new JourneyWindow(writer))
            {
                await right.OpenAsync(scene.A);
                await right.SelectDraftAsync(original);
                Assert.AreEqual(reviewed.Id, right.Compose.DraftAttachments.Single().Id);
                var list = right.Get<ListBox>("DraftAttachmentsList");
                list.BringIntoView();
                right.Window.UpdateLayout();
                JourneyWindow.Press(list.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Remove"));
                await right.WaitAsync(() => list.ItemCount == 0, "remove original");
                right.Body.Text = "Second window\n" + right.Body.Text;
                await AttachAsync(right, replacement);
                Assert.AreNotEqual(reviewed.Id, right.Compose.DraftAttachments.Single().Id);
                evidence.Frame(right, "other-window");
                await right.CloseAndPersistAsync();
            }
            left.Body.Text = "First window\n" + left.Body.Text;
            var local = left.Body.Text;
            left.Press("SendDraftButton");
            var banner = left.Get<Control>("DraftConflictBar");
            await left.WaitAsync(() => left.Editor.IsEnabled && banner.IsEffectivelyVisible, "conflict");
            Assert.AreEqual(local, left.Body.Text);
            Assert.IsEmpty(await app.ListOutboxAsync(scene.A));
            evidence.Frame(left, "conflict");
            left.Press("SaveDraftCopyButton");
            var picker = (ReselectPicker)left.Window.StorageProvider;
            await left.WaitAsync(() => left.Editor.IsEnabled && left.Get<Button>("ReselectDraftFileButton").IsVisible,
                "require original");
            Assert.HasCount(1, await app.ListDraftsAsync(scene.A));
            evidence.Frame(left, "missing");
            picker.Results.Enqueue([OriginalFile.Make(() => Task.FromResult<Stream>(new MemoryStream(Attached)))]);
            left.Press("ReselectDraftFileButton");
            await left.WaitAsync(() => left.Editor.IsEnabled && picker.Requests == 1, "reselect");
            left.Press("SaveDraftCopyButton");
            await left.WaitAsync(() => left.Editor.IsEnabled && !banner.IsVisible, "saved copy");
            Assert.AreEqual(local, left.Body.Text);
            copy = left.Compose.SelectedDraftId!.Value;
            Assert.AreNotEqual(original, copy);
            evidence.Frame(left, "saved-copy");
            await left.CloseAndPersistAsync();
        }
        scene.Audit(2, 0);
        await CheckAsync(original, "Second window", replacement);
        await CheckAsync(copy, "First window", Attached);
        await ReopenAndSendAsync(scene, evidence, "conflict", copy);
        await CheckAsync(original, "Second window", replacement);

        async Task CheckAsync(Guid id, string prefix, byte[] bytes)
        {
            await using var check = await scene.OpenAsync();
            var state = (await check.ReviewDraftAsync(scene.A, id))!;
            Assert.IsTrue(state.FilesIntact);
            Assert.AreEqual("<source@example.invalid>", state.Draft.InReplyTo);
            StringAssert.StartsWith(state.Draft.BodyText, prefix);
            var file = state.Attachments.Single();
            Assert.AreEqual("same.bin", file.FileName);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Path.Combine(scene.Root,
                "accounts", scene.A.ToString(), "blobs", file.Id.ToString())));
        }
    }
}
