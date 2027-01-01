using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.UI;
using Microsoft.Data.Sqlite;

namespace Mailtide.Desktop.Tests;

public sealed partial class ComposeJourneyTests
{
    private static void UpdateDeliveryStore(Scene scene, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(scene.Root, "mailtide.db"), Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task<OutboxItemInfo> PrepareDeliveryAsync(Scene scene, string condition)
    {
        await scene.SeedAsync();
        await using var app = await scene.OpenAsync();
        var draft = await app.SaveDraftAsync(scene.A, new([Dest], "Check this delivery", "One reviewed message")
        {
            CcAddresses = [CopyTo], BccAddresses = [Hidden],
        });
        await app.AddDraftAttachmentAsync(scene.A, draft.Id, "file.bin", "application/octet-stream", Attached);
        await app.SendAsync(scene.A, draft.Id);
        if (condition != "queued")
        {
            scene.Smtp.DropAcknowledgement = condition == "unknown";
            scene.Smtp.RejectMessage = condition == "failed";
            if (condition == "accepted") HoldCleanup(scene);
            await app.SendNowAsync(scene.A);
            scene.Smtp.DropAcknowledgement = scene.Smtp.RejectMessage = false;
        }
        return (await app.ListOutboxAsync(scene.A)).Single();
    }

    private static void HoldCleanup(Scene scene) => UpdateDeliveryStore(scene,
        "CREATE TRIGGER hold BEFORE DELETE ON OutboxItems BEGIN SELECT RAISE(ABORT,'cleanup failed'); END");

    private static async Task InspectDeliveryAsync(JourneyWindow ui, Guid a)
    {
        await ui.OpenAsync(a);
        await ui.NavigateAsync(a, ShellNavKind.Outbox);
        await ui.WaitAsync(() => ui.Get<TextBlock>("OutboxStateText").IsEffectivelyVisible, "current delivery");
    }

    private static Button Decision(JourneyWindow ui, string label) =>
        ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content as string == label);

    [TestMethod]
    [DataRow("queued", "Sync")]
    [DataRow("failed", "Retry")]
    [DataRow("accepted", "cleanup")]
    [DataRow("unknown", "Check delivery")]
    public async Task The_outbox_shows_the_sender_available_next_step_and_the_reopened_attempts(string condition, string step) =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            var original = await PrepareDeliveryAsync(scene, condition);
            await using var app = await scene.OpenAsync();
            using var ui = new JourneyWindow(app);
            await InspectDeliveryAsync(ui, scene.A);
            var evidence = new JourneyEvidence("review-" + condition);
            evidence.Frame(ui, "initial");
            var details = ui.Get<TextBlock>("OutboxToText").Text!;
            foreach (var address in new[] { Author, Dest, CopyTo, Hidden }) StringAssert.Contains(details, address);
            StringAssert.Contains(ui.Get<TextBlock>("OutboxStateText").Text!, step);
            Assert.AreEqual(condition == "failed", ui.Get<Button>("EditFailedOutboxButton").IsEffectivelyVisible);
            Assert.AreEqual(condition == "unknown", ui.Get<Control>("OutboxCheckPanel").IsEffectivelyVisible);
            Assert.AreEqual(condition == "accepted", ui.Get<Button>("FinishOutboxCleanupButton").IsEffectivelyVisible);
            Assert.AreEqual(condition != "accepted", ui.Get<Button>("OutboxMoreButton").IsEffectivelyVisible);
            var timeline = ui.Get<TextBlock>("OutboxTimelineText").Text!;
            Assert.HasCount(original.Attempts.Count, timeline.Split('\n'));
            CollectionAssert.AreEqual(original.Attempts.ToArray(), ui.Compose.OutboxItems.Single().Attempts.ToArray());
            if (condition == "unknown")
                StringAssert.Contains(ui.Get<TextBlock>("OutboxErrorText").Text!, "duplicate");
            if (condition == "failed")
            {
                ui.Press("EditFailedOutboxButton");
                await ui.WaitAsync(() => ui.Editor.IsVisible && ui.Editor.IsEnabled, "return to drafts");
                Assert.AreEqual("One reviewed message", ui.Body.Text);
                Assert.AreEqual("file.bin", ui.Compose.DraftAttachments.Single().FileName);
            }
            await ui.CloseAndPersistAsync();
            scene.Audit(condition == "failed" ? 1 : 0, condition == "failed" ? 0 : 1);
        });

    [TestMethod]
    [DataRow("confirm")]
    [DataRow("resend")]
    [DataRow("cleanup")]
    [DataRow("stale")]
    public async Task Checking_delivery_requires_an_explicit_decision_on_the_same_attempt(string action) =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            var original = await PrepareDeliveryAsync(scene, "unknown");
            Assert.HasCount(1, scene.Smtp.AcceptedMessages);
            var evidence = new JourneyEvidence("decision-" + action);
            await using var app = await scene.OpenAsync();
            using var ui = new JourneyWindow(app);
            await InspectDeliveryAsync(ui, scene.A);
            var panel = ui.Get<WrapPanel>("OutboxCheckPanel");
            var again = action is "resend" or "stale";
            var button = panel.Children.OfType<Button>().ElementAt(again ? 1 : 0);
            var label = again ? "Queue again" : "Confirm receipt";
            JourneyWindow.Press(button);
            ui.Window.UpdateLayout();
            evidence.Frame(ui, "confirm");
            var dialog = Decision(ui, label).GetVisualAncestors().OfType<StackPanel>().Skip(1).First();
            var text = string.Join("\n", dialog.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text));
            StringAssert.Contains(text, Author);
            StringAssert.Contains(text, original.Subject);
            StringAssert.Contains(text, again ? "duplicate" : "attachments");
            JourneyWindow.Press(Decision(ui, "Cancel"));
            Assert.AreEqual(OutboxItemState.Unconfirmed, (await app.ListOutboxAsync(scene.A)).Single().State);
            Assert.HasCount(1, scene.Smtp.EnvelopeSenders);

            JourneyWindow.Press(button);
            if (action == "cleanup") HoldCleanup(scene);
            if (action == "stale")
            {
                await using var peer = await scene.OpenAsync();
                await peer.ResolveOutboxItemAsync(original, OutboxResolution.RequeueAfterChecking);
                scene.Smtp.DropAcknowledgement = true;
                await peer.SendNowAsync(scene.A);
                Assert.HasCount(2, scene.Smtp.AcceptedMessages);
            }
            JourneyWindow.Press(Decision(ui, label));
            await ui.WaitAsync(() => ui.Status?.Length > 0, "decision result");
            var rows = await app.ListOutboxAsync(scene.A);
            if (action == "stale")
            {
                StringAssert.Contains(ui.Status!, "changed");
                var current = rows.Single();
                Assert.AreEqual(OutboxItemState.Unconfirmed, current.State);
                Assert.AreEqual(2, current.Attempts.Count(x => x.Kind == OutboxAttemptKind.Attempted));
                CollectionAssert.AreEqual(current.Attempts.ToArray(), ui.Compose.OutboxItems.Single().Attempts.ToArray());
                await app.ResolveOutboxItemAsync(current, OutboxResolution.ConfirmReceived);
            }
            else if (action == "resend")
            {
                var pending = rows.Single();
                Assert.AreEqual(OutboxItemState.Queued, pending.State);
                Assert.AreEqual(OutboxAttemptKind.RequeuedByUser, pending.Attempts.Last().Kind);
                Assert.HasCount(1, scene.Smtp.EnvelopeSenders);
                Assert.IsFalse(panel.IsEffectivelyVisible);
                StringAssert.Contains(ui.Get<TextBlock>("OutboxTimelineText").Text!, "You requested a resend");
                evidence.Frame(ui, "requeued");
                await ui.SyncAsync();
            }
            else if (action == "cleanup")
            {
                Assert.AreEqual(OutboxItemState.Accepted, rows.Single().State);
                Assert.AreEqual(OutboxAttemptKind.ConfirmedByUser, rows.Single().Attempts.Last().Kind);
                StringAssert.Contains(ui.Status!, "cleanup");
                evidence.Frame(ui, "held");
                ui.Press("FinishOutboxCleanupButton");
                await ui.WaitAsync(() => ui.Status!.Contains("still pending"), "cleanup stays visible");
                UpdateDeliveryStore(scene, "DROP TRIGGER hold");
                // A cleanup action must never flush another queued item.
                var unsent = await app.SaveDraftAsync(scene.A, new([Dest], "do not flush", "independent"));
                await app.SendAsync(scene.A, unsent.Id);
                ui.Press("FinishOutboxCleanupButton");
                await ui.WaitAsync(() => ui.Status!.Contains("finished"), "local cleanup");
                var other = (await app.ListOutboxAsync(scene.A)).Single();
                Assert.AreEqual("do not flush", other.Subject);
                Assert.AreEqual(OutboxItemState.Queued, other.State);
                await app.DiscardOutboxItemAsync(other);
            }
            else Assert.IsEmpty(rows);

            await ui.CloseAndPersistAsync();
            await using var reopened = await scene.OpenAsync();
            await reopened.SendNowAsync(scene.A);
            Assert.IsEmpty(await reopened.ListOutboxAsync(scene.A));
            scene.Audit(0, 0);
            Assert.AreEqual(again ? 2 : 1, scene.Smtp.EnvelopeSenders.Count);
            Assert.AreEqual(again ? 2 : 1, scene.Smtp.AcceptedMessages.Count);
            evidence.Write("result", new { action, scene.Smtp.Phases, scene.Smtp.CompleteData, Accepted = scene.Smtp.AcceptedMessages.Count });
        });

    [TestMethod]
    [DataRow("cover")]
    [DataRow("resize")]
    [DataRow("escape")]
    [DataRow("focus")]
    [DataRow("pointer")]
    public async Task A_resend_confirmation_owns_the_window_until_cancelled(string mode) =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            await PrepareDeliveryAsync(scene, "unknown");
            await using var app = await scene.OpenAsync();
            using var ui = new JourneyWindow(app);
            await InspectDeliveryAsync(ui, scene.A);
            var origin = ui.Get<WrapPanel>("OutboxCheckPanel").Children.OfType<Button>().Last();
            origin.Focus();
            JourneyWindow.Press(origin);
            if (mode == "resize")
            {
                ui.Window.Width = 1024;
                ui.Window.Height = 768;
            }
            await ui.WaitAsync(() => Decision(ui, "Cancel").IsEffectivelyVisible, "confirm overlay");
            var cancel = Decision(ui, "Cancel");
            var dialog = cancel.GetVisualAncestors().OfType<StackPanel>().Skip(1).First();
            var center = dialog.TranslatePoint(new Point(dialog.Bounds.Width / 2, dialog.Bounds.Height / 2), ui.Window)!.Value;
            switch (mode)
            {
                case "cover":
                case "resize":
                    Assert.AreEqual(ui.Window.ClientSize.Width / 2, center.X, 2.0);
                    Assert.AreEqual(ui.Window.ClientSize.Height / 2, center.Y, 2.0);
                    Assert.IsFalse(ui.Get<Control>("SyncButton").IsEffectivelyEnabled);
                    break;
                case "escape":
                    ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    ui.Window.UpdateLayout();
                    Assert.IsTrue(origin.IsFocused);
                    Assert.IsFalse(ui.Window.GetVisualDescendants().Contains(cancel));
                    // Avalonia restores a detached control's local visibility
                    // independently of its former ancestors. Inspect the actual
                    // window, including any replacement overlay and both actions.
                    Assert.IsNull(TopLevel.GetTopLevel(cancel));
                    Assert.IsFalse(ui.Window.GetVisualDescendants().OfType<Button>()
                        .Any(b => b.IsEffectivelyVisible && b.Content as string is "Cancel" or "Queue again"));
                    break;
                case "focus":
                    Assert.IsTrue(cancel.IsFocused);
                    ui.Window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                    Assert.IsTrue(Decision(ui, "Queue again").IsFocused);
                    ui.Window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                    Assert.IsTrue(cancel.IsFocused);
                    break;
                case "pointer":
                    var compose = ui.Get<Control>("ComposeButton");
                    var where = compose.TranslatePoint(new Point(10, 10), ui.Window)!.Value;
                    ui.Window.MouseDown(where, MouseButton.Left);
                    ui.Window.MouseUp(where, MouseButton.Left);
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
                    Assert.IsFalse(ui.Editor.IsVisible);
                    break;
            }
            if (mode != "escape") JourneyWindow.Press(cancel);
            await ui.WaitAsync(() => origin.IsFocused && origin.IsEffectivelyEnabled, "return focus");
            Assert.AreEqual(OutboxItemState.Unconfirmed, (await app.ListOutboxAsync(scene.A)).Single().State);
            Assert.HasCount(1, scene.Smtp.AcceptedMessages);
        });

    [TestMethod]
    public async Task Account_confirmation_uses_the_same_cancel_default_and_never_leaves_the_shell_disabled() =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            await scene.SeedAsync();
            await using var app = await scene.OpenAsync();
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(scene.A);
            var gate = new AvaloniaConfirmAccountRemoval(() => ui.View);
            var response = gate.ConfirmAsync("Same");
            await ui.WaitAsync(() => Decision(ui, "Cancel").IsFocused, "account confirmation");
            Assert.IsFalse(ui.View.IsEffectivelyEnabled);
            ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.IsFalse(await response.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.IsTrue(ui.View.IsEffectivelyEnabled);
            using var stop = new CancellationTokenSource();
            var canceled = gate.ConfirmAsync("Same", stop.Token);
            await stop.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => canceled);
            Assert.IsTrue(ui.View.IsEffectivelyEnabled);
            Assert.HasCount(2, await app.ListAccountsAsync());
        });

    [TestMethod]
    public async Task A_long_recipient_list_keeps_delivery_actions_on_the_tablet() =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            await scene.SeedAsync();
            await using var app = await scene.OpenAsync();
            var names = Enumerable.Range(1, 84).Select(i => $"recipient-{i}@example.invalid").ToArray();
            var draft = await app.SaveDraftAsync(scene.A, new(names,
                string.Concat(Enumerable.Repeat("审核同一份附件 ", 30)), "stay readable"));
            await app.SendAsync(scene.A, draft.Id);
            scene.Smtp.DropAcknowledgement = true;
            await app.SendNowAsync(scene.A);
            using var ui = new JourneyWindow(app);
            ui.Window.Width = 1024;
            ui.Window.Height = 768;
            await InspectDeliveryAsync(ui, scene.A);
            new JourneyEvidence("review-long").Frame(ui, "tablet");
            Assert.AreEqual(84, scene.Smtp.AcceptedRecipients.Single().Length);
            var to = ui.Get<TextBlock>("OutboxToText");
            StringAssert.Contains(to.Text!, names.Last());
            var scroll = ui.Get<ScrollViewer>("OutboxRecipientScroll");
            Assert.IsTrue(scroll.Extent.Height > scroll.Viewport.Height);
            scroll.ScrollToEnd();
            ui.Window.UpdateLayout();
            Assert.IsTrue(scroll.Offset.Y > 0);
            var confirm = ui.Get<WrapPanel>("OutboxCheckPanel").Children.OfType<Button>().First();
            var pos = confirm.TranslatePoint(new Point(5, 5), ui.Window)!.Value;
            Assert.IsTrue(confirm.Bounds.Height >= 24 && pos.Y > 0 && pos.Y + 24 < ui.Window.ClientSize.Height,
                $"action y={pos.Y} height={confirm.Bounds.Height}");
            Assert.IsGreaterThan(30.0, ui.Get<TextBox>("OutboxBodyBox").Bounds.Height);
            ui.Window.MouseDown(pos, MouseButton.Left);
            ui.Window.MouseUp(pos, MouseButton.Left);
            ui.Window.UpdateLayout();
            JourneyWindow.Press(Decision(ui, "Cancel"));
            Assert.HasCount(1, scene.Smtp.AcceptedMessages);
        });

    [TestMethod]
    public async Task A_newer_row_must_not_replace_the_selected_review_during_refresh() =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            var original = await PrepareDeliveryAsync(scene, "unknown");
            await using var app = await scene.OpenAsync();
            using var ui = new JourneyWindow(app);
            await InspectDeliveryAsync(ui, scene.A);
            await using var other = await scene.OpenAsync();
            var draft = await other.SaveDraftAsync(scene.A, new([Dest], "different", "second subject"));
            await other.SendAsync(scene.A, draft.Id);
            scene.Smtp.RejectMessage = true;
            await other.SendNowAsync(scene.A);
            await ui.SyncAsync();
            Assert.HasCount(2, ui.Compose.OutboxItems);
            Assert.AreEqual(original.Id, ((ThreadRow)ui.Rows.SelectedItem!).OutboxItem!.Id);
            Assert.AreEqual(original.Subject, ui.Get<TextBlock>("OutboxSubjectText").Text);
            Assert.IsTrue(ui.Get<Control>("OutboxCheckPanel").IsEffectivelyVisible);
        });

    [TestMethod]
    public void Rapid_delivery_attempts_have_distinct_numbers_dates_and_only_one_current_warning()
    {
        var at = new DateTimeOffset(2026, 7, 28, 0, 0, 0, TimeSpan.Zero);
        var item = new OutboxItemInfo(Guid.NewGuid(), Guid.NewGuid(), OutboxItemState.Unconfirmed,
            "same", "check first", at.AddSeconds(6))
        {
            Attempts =
            [
                new(at, OutboxAttemptKind.Queued, null),
                new(at.AddSeconds(1), OutboxAttemptKind.Attempted, null),
                new(at.AddSeconds(2), OutboxAttemptKind.Failed, "denied"),
                new(at.AddSeconds(3), OutboxAttemptKind.Requeued, null),
                new(at.AddSeconds(4), OutboxAttemptKind.Attempted, null),
                new(at.AddSeconds(6), OutboxAttemptKind.Unconfirmed, "check first"),
            ],
        };
        var lines = MailShellFormatting.OutboxTimeline(item).Split('\n');
        Assert.HasCount(6, lines);
        StringAssert.Contains(lines[1], "Send attempt 1");
        StringAssert.Contains(lines[4], "Send attempt 2");
        StringAssert.Contains(lines[2], "denied");
        Assert.IsFalse(lines[5].Contains(item.ErrorMessage!, StringComparison.Ordinal));
        for (int i = 0; i < lines.Length; i++)
            StringAssert.Contains(lines[i], item.Attempts[i].At.ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task A_damaged_attempt_remains_visible_without_suggesting_a_retry_or_fabricating_history() =>
        await ShellHost.RunAsync(async () =>
        {
            await using var scene = new Scene();
            await PrepareDeliveryAsync(scene, "failed");
            UpdateDeliveryStore(scene, "UPDATE OutboxItems SET AttemptsJson='[null]'");
            await using var app = await scene.OpenAsync();
            using var ui = new JourneyWindow(app);
            await InspectDeliveryAsync(ui, scene.A);
            new JourneyEvidence("review-damaged").Frame(ui, "damaged");
            Assert.IsTrue(ui.Compose.OutboxItems.Single().HistoryDamaged);
            Assert.IsFalse(ui.Get<Button>("EditFailedOutboxButton").IsEffectivelyVisible);
            Assert.IsFalse(ui.Get<Button>("OutboxMoreButton").IsEffectivelyVisible);
            Assert.IsFalse(ui.Get<Control>("OutboxCheckPanel").IsEffectivelyVisible);
            StringAssert.Contains(ui.Get<TextBlock>("OutboxStateText").Text!, "Paused");
            Assert.IsFalse(ui.Get<TextBlock>("OutboxTimelineText").Text!.Contains("Queued"));
            Assert.AreEqual(1, ui.Browse.OutboxFailedCounts[scene.A]);
            await ui.SyncAsync();
            Assert.HasCount(1, scene.Smtp.EnvelopeSenders);
            Assert.IsEmpty(scene.Smtp.AcceptedMessages);
            scene.Audit(0, 1);
        });
}
