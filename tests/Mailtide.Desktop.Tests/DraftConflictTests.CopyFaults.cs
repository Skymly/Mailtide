using Avalonia.Controls;
using Mailtide.Core;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

public sealed partial class DraftConflictTests
{
    [TestMethod]
    [DataRow("cancel")]
    [DataRow("remove")]
    [DataRow("remove-read-error")]
    [DataRow("double")]
    public async Task Saving_a_copy_while_reading_the_selected_original_is_a_single_cancelable_action(string action) =>
        await ExerciseAsync(async e =>
        {
            bool remove = action.StartsWith("remove", StringComparison.Ordinal);
            var picker = (ReselectPicker)e.Window.StorageProvider;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int opens = 0;
            picker.Results.Enqueue([OriginalFile.Make(async () =>
            {
                opens++;
                entered.TrySetResult();
                await release.Task;
                if (action == "remove-read-error") throw new IOException("selection vanished");
                return new MemoryStream([1, 2]);
            })]);
            var b = (await e.Other.AddManualAccountAsync(Login("beta"))).Id;
            await e.Other.RemoveDraftAttachmentAsync(e.Account, e.Compose.DraftAttachments.Single().Id);
            await e.TrySendAsync();
            await CopyAsync(e);
            Click(e.Action("ReselectDraftFileButton"));
            await ShellHost.UntilAsync(() => picker.Requests == 1 && e.Pane.IsEnabled);
            var save = e.Action("SaveDraftCopyButton");
            Click(save);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                Assert.IsFalse(e.Pane.IsEffectivelyEnabled);
                Click(save);
                Assert.AreEqual(1, opens);
                if (remove) await e.Other.RemoveAccountAsync(e.Account);
                if (action == "cancel")
                {
                    var cancel = e.Action("CancelDraftCopyButton");
                    Assert.IsTrue(cancel.IsEffectivelyVisible && cancel.IsEffectivelyEnabled);
                    Click(cancel);
                }
            }
            finally
            {
                release.TrySetResult();
                await ShellHost.UntilAsync(() => e.Pane.IsEnabled);
            }
            if (remove)
            {
                await ShellHost.UntilAsync(() => e.Explanation.Contains("Account removed", StringComparison.Ordinal)
                    || e.Action("ReselectDraftFileButton").IsVisible && e.Explanation.StartsWith("Could not verify", StringComparison.Ordinal));
                StringAssert.Contains(e.Explanation, "Account removed");
            }
            Assert.AreEqual(Local, e.Body.Text);
            Assert.IsTrue(e.Body.IsEffectivelyEnabled);
            Assert.AreEqual(1, opens);
            Assert.AreEqual(action != "double", e.Conflict.IsVisible);
            await using var reopened = await e.Fixture.OpenAppAsync();
            Assert.IsEmpty(await reopened.ListDraftsAsync(b));
            Assert.IsEmpty(await reopened.ListOutboxAsync(b));
            if (remove)
            {
                Assert.IsFalse(save.IsEffectivelyVisible);
                Assert.HasCount(1, await reopened.ListAccountsAsync());
            }
            else
            {
                var drafts = await reopened.ListDraftsAsync(e.Account);
                Assert.AreEqual(action == "cancel" ? 1 : 2, drafts.Count);
                Assert.AreEqual("original", drafts.Single(x => x.Id == e.Original.Id).BodyText);
                if (action == "double")
                {
                    var copy = drafts.Single(x => x.Id != e.Original.Id);
                    Assert.AreEqual(Local, copy.BodyText);
                    Assert.IsTrue((await reopened.ReviewDraftAsync(e.Account, copy.Id))!.FilesIntact);
                }
            }
            Assert.IsEmpty(Directory.EnumerateFiles(e.Fixture.AppDataDirectory, ".sync-*.journal"));
        }, attachment: true, host: typeof(ReselectPicker));
}
