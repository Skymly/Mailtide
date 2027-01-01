using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.DraftConflictTests;

namespace Mailtide.Desktop.Tests;

public sealed partial class ComposeJourneyTests
{
    [TestMethod]
    public async Task A_definite_rejection_can_be_edited_then_sent_once_with_the_same_file() =>
        await ShellHost.RunAsync(async () =>
        {
            var evidence = new JourneyEvidence("failed");
            await using var scene = new Scene();
            await scene.SeedAsync();
            scene.Smtp.RejectMessage = true;
            await using (var app = await scene.OpenAsync())
            using (var ui = new JourneyWindow(app))
            {
                await ui.OpenAsync(scene.A);
                await PrepareAsync(ui, "failed");
                await ui.SendAsync();
                await ui.SyncAsync();
                Assert.AreEqual(OutboxItemState.Failed, (await app.ListOutboxAsync(scene.A)).Single().State);
                Assert.HasCount(1, scene.Smtp.EnvelopeSenders);
                Assert.AreEqual(1, scene.Smtp.CompleteData);
                Assert.IsEmpty(scene.Smtp.AcceptedMessages);
                await ui.CloseAndPersistAsync();
            }
            scene.Audit(0, 1);
            scene.Smtp.RejectMessage = false;
            Guid draft;
            await using (var app = await scene.OpenAsync())
            using (var ui = new JourneyWindow(app))
            {
                await ui.OpenAsync(scene.A);
                await ui.NavigateAsync(scene.A, ShellNavKind.Outbox);
                var edit = ui.Get<Button>("EditFailedOutboxButton");
                await ui.WaitAsync(() => edit.IsEffectivelyVisible && edit.IsEffectivelyEnabled, "edit failed");
                evidence.Frame(ui, "failed");
                ui.Press("EditFailedOutboxButton");
                await ui.WaitAsync(() => ui.Editor.IsVisible && ui.Editor.IsEnabled, "editing");
                Assert.IsEmpty(await app.ListOutboxAsync(scene.A));
                draft = ui.Compose.SelectedDraftId!.Value;
                Assert.AreEqual("same.bin", ui.Compose.DraftAttachments.Single().FileName);
                ui.Body.Text = "Edited after rejection\n" + ui.Body.Text;
                evidence.Frame(ui, "edited");
                await ui.CloseAndPersistAsync();
            }
            scene.Audit(1, 0);
            await ReopenAndSendAsync(scene, evidence, "failed", draft);
        }, typeof(ReselectPicker));
}
