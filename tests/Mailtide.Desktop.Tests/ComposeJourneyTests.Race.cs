using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

public sealed partial class ComposeJourneyTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Two_sync_buttons_and_a_closing_window_cannot_repeat_a_submission(bool exit) =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            await scene.SeedAsync();
            await using var first = await scene.OpenAsync();
            await using var second = await scene.OpenAsync();
            var draft = await first.SaveDraftAsync(scene.A, new([Dest], "one", "one attempt"));
            await first.SendAsync(scene.A, draft.Id);
            var reader = await second.SaveDraftAsync(scene.B, new([], "B", "still here"));
            using var owner = new JourneyWindow(first);
            using var other = new JourneyWindow(second);
            await owner.OpenAsync(scene.A);
            await other.OpenAsync(scene.A);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var evidence = new JourneyEvidence(exit ? "race-exit" : "race-normal");
            scene.Smtp.ReleaseAcknowledgement = release;
            try
            {
                owner.Press("SyncButton");
                await scene.Smtp.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await other.NavigateAsync(scene.A, ShellNavKind.Outbox);
                var state = other.Get<TextBlock>("OutboxStateText");
                await other.WaitAsync(() => state.IsEffectivelyVisible && state.Text!.Contains("Sending"), "held submission");
                await other.SyncAsync();
                Assert.IsFalse(other.Get<Button>("EditFailedOutboxButton").IsEffectivelyVisible);
                Assert.IsFalse(other.Get<Control>("OutboxCheckPanel").IsEffectivelyVisible);
                Assert.IsFalse(other.Get<Button>("OutboxMoreButton").IsEffectivelyVisible);
                Assert.AreEqual(OutboxItemState.Sending, (await second.ListOutboxAsync(scene.A)).Single().State);
                Assert.AreEqual(0, await other.Compose.RetryFailedOutboxAsync());
                evidence.Frame(other, "held");
                if (exit)
                {
                    await owner.CloseAndPersistAsync();
                    await first.DisposeAsync();
                    var interrupted = (await second.ListOutboxAsync(scene.A)).Single();
                    Assert.AreEqual(OutboxItemState.Unconfirmed, interrupted.State);
                    Assert.AreEqual(0, await second.RetryFailedOutboxAsync(scene.A));
                }
            }
            finally { release.TrySetResult(); }
            if (!exit)
            {
                await first.SendNowAsync(scene.A);
                await owner.CloseAndPersistAsync();
            }
            await other.SyncAsync();
            var remaining = await second.ListOutboxAsync(scene.A);
            if (exit)
            {
                var target = remaining.Single();
                Assert.AreEqual(OutboxItemState.Unconfirmed, target.State);
                await other.WaitAsync(() => other.Get<Control>("OutboxCheckPanel").IsEffectivelyVisible,
                    "secondary window reviews the interrupted attempt");
                evidence.Frame(other, "unconfirmed");
                await second.ResolveOutboxItemAsync(target, OutboxResolution.ConfirmReceived);
            }
            else Assert.IsEmpty(remaining);
            await other.CloseAndPersistAsync();
            await using var check = await scene.OpenAsync();
            await check.SendNowAsync(scene.A);
            Assert.IsEmpty(await check.ListOutboxAsync(scene.A));
            Assert.AreEqual(reader.Id, (await check.ListDraftsAsync(scene.B)).Single().Id);
            Assert.HasCount(1, scene.Smtp.EnvelopeSenders);
            Assert.AreEqual(1, scene.Smtp.CompleteData);
            Assert.HasCount(1, scene.Smtp.AcceptedMessages);
            Assert.IsEmpty(scene.PeerSmtp.EnvelopeSenders);
            evidence.Write("result", new { exit, scene.Smtp.Phases, scene.Smtp.CompleteData, Accepted = scene.Smtp.AcceptedMessages.Count });
        });
}
