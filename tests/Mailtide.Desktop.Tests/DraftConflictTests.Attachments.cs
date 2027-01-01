using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Mailtide.Core;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

public sealed partial class DraftConflictTests
{
    private static async Task BeginFilesAsync(Editor e, string entry, params IStorageFile[] files)
    {
        e.Window.UpdateLayout();
        if (entry == "picker")
        {
            var picker = (ReselectPicker)e.Window.StorageProvider;
            picker.Results.Enqueue(files);
            Click(e.Action("AttachDraftButton"));
            return;
        }
        var data = new DataTransfer();
        foreach (var file in files) data.Add(DataTransferItem.CreateFile(file));
        if (entry == "drop")
            e.Pane.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, e.Body, default, KeyModifiers.None));
        else
        {
            await e.Window.Clipboard!.SetDataAsync(data);
            Assert.AreEqual(files.Length, (await e.Window.Clipboard!.TryGetFilesAsync())!.Length);
            e.Body.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.V, KeyModifiers = KeyModifiers.Control,
            });
        }
    }

    [TestMethod]
    [DataRow("picker")]
    [DataRow("paste")]
    [DataRow("drop")]
    public async Task A_failed_selection_never_sends_a_hidden_subset_and_can_be_retried(string entry) =>
        await ExerciseAsync(async e =>
        {
            var original = e.Compose.DraftAttachments.Single();
            var list = e.Get<ListBox>("DraftAttachmentsList");
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int opens = 0;
            var first = OriginalFile.Make(() =>
            {
                opens++;
                return Task.FromResult<Stream>(new MemoryStream([3, 4]));
            });
            var second = OriginalFile.Make(() =>
            {
                failed.TrySetResult();
                throw new IOException("synthetic second selection error");
            });
            await BeginFilesAsync(e, entry, first, second);
            try { await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                Assert.Fail($"Selection {entry}, opened {opens}, visible {list.ItemCount}, banner {e.Get<TextBlock>("AccountActionStatus").Text}");
            }
            await ShellHost.UntilAsync(() => e.Get<TextBlock>("AccountActionStatus").IsVisible);
            Assert.AreEqual(1, opens);
            Assert.AreEqual(Local, e.Body.Text);
            Assert.AreEqual(1, list.ItemCount);
            var onDisk = await e.Other.ListDraftAttachmentsAsync(e.Account, e.Original.Id);
            Assert.AreEqual(list.ItemCount, onDisk.Count, "The visible file list and the database disagree.");
            Assert.AreEqual(original.Id, onDisk.Single().Id);
            Assert.AreEqual(original.Id, e.Compose.DraftAttachments.Single().Id);
            Assert.IsTrue(e.Get<Control>("DraftAttachmentIssue").IsEffectivelyVisible);
            Click(e.Action("SendDraftButton"));
            await ShellHost.UntilAsync(() => e.Pane.IsEnabled);
            Assert.IsEmpty(await e.Other.ListOutboxAsync(e.Account));
            Assert.IsTrue(e.Pane.IsVisible);

            await BeginFilesAsync(e, entry, first, OriginalFile.Make(() =>
                Task.FromResult<Stream>(new MemoryStream([5, 6]))));
            await ShellHost.UntilAsync(() => list.ItemCount == 3);
            Assert.AreEqual(2, opens);
            Assert.IsFalse(e.Get<Control>("DraftAttachmentIssue").IsEffectivelyVisible);
            e.Window.UpdateLayout();
            var button = list.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Remove"
                && b.DataContext is DraftAttachmentInfo f && f.Id == original.Id);
            Click(button);
            await ShellHost.UntilAsync(() => list.ItemCount == 2);
            Assert.IsFalse(e.Compose.DraftAttachments.Any(x => x.Id == original.Id));
            Click(e.Action("SendDraftButton"));
            await ShellHost.UntilAsync(() => !e.Pane.IsVisible && e.Pane.IsEnabled);
            await e.App.SendNowAsync(e.Account);
            var message = e.Fixture.Smtp.Submitted.Single();
            Assert.AreEqual(Local, message.BodyText);
            Assert.AreEqual("recipient@example.invalid", message.ToAddresses.Single());
            CollectionAssert.AreEquivalent(new[] { "0304", "0506" },
                message.Attachments.Select(x => Convert.ToHexString(x.Content)).ToArray());
            await using var check = await e.Fixture.OpenAppAsync();
            Assert.IsEmpty(await check.ListOutboxAsync(e.Account));
            Assert.IsEmpty(await check.ListDraftsAsync(e.Account));
            Assert.IsEmpty(Directory.GetFiles(e.Fixture.AppDataDirectory, ".sync-*.journal"));
        }, attachment: true, host: typeof(ReselectPicker));

    [TestMethod]
    public async Task Confirming_a_failed_selection_leaves_only_the_listed_file_and_releases_picker_items() =>
        await ExerciseAsync(async e =>
        {
            var good = OriginalFile.Make(() => Task.FromResult<Stream>(new MemoryStream([4, 3])));
            var bad = OriginalFile.Make(() => throw new IOException("unavailable"));
            var unused = OriginalFile.Make(() => throw new AssertFailedException("Read past failure."));
            await BeginFilesAsync(e, "picker", good, bad, unused);
            await ShellHost.UntilAsync(() => e.Get<Control>("DraftAttachmentIssue").IsVisible);
            Assert.IsFalse(e.Action("SendDraftButton").IsEffectivelyEnabled);
            foreach (var item in new[] { good, bad, unused }) Assert.AreEqual(1, ((OriginalFile)item).Disposals);
            Click(e.Action("ConfirmAttachmentListButton"));
            Assert.IsTrue(e.Action("SendDraftButton").IsEffectivelyEnabled);
            Click(e.Action("SendDraftButton"));
            await ShellHost.UntilAsync(() => e.Pane.IsEnabled && !e.Pane.IsVisible);
            await e.App.SendNowAsync(e.Account);
            var sent = e.Fixture.Smtp.Submitted.Single();
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, sent.Attachments.Single().Content);
        }, attachment: true, host: typeof(ReselectPicker));

    [TestMethod]
    public async Task Selecting_multiple_same_name_files_keeps_all_bytes_and_disposes_the_input_streams() =>
        await ExerciseAsync(async e =>
        {
            const int part = 4 * 1024 * 1024;
            var payload = Enumerable.Range(1, 3).Select(i =>
            {
                var buffer = new byte[part];
                new Random(1229 + i).NextBytes(buffer);
                return buffer;
            }).ToArray();
            var streams = payload.Select(bytes => new MemoryStream(bytes, writable: false)).ToArray();
            var selected = streams.Select(s => OriginalFile.Make(() => Task.FromResult<Stream>(s))).ToArray();
            var list = e.Get<ListBox>("DraftAttachmentsList");
            var allocated = GC.GetTotalAllocatedBytes(true);
            long start = TimeProvider.System.GetTimestamp();
            await BeginFilesAsync(e, "picker", selected);
            await ShellHost.UntilAsync(() => list.ItemCount == 3);
            var elapsed = TimeProvider.System.GetElapsedTime(start);
            var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
            Console.WriteLine($"selection seed=1229 files=3 part={part} allocated={bytes} ms={elapsed.TotalMilliseconds:F3}");
            Assert.IsTrue(streams.All(s => !s.CanRead));
            await using var check = await e.Fixture.OpenAppAsync();
            var saved = (await check.ReviewDraftAsync(e.Account, e.Original.Id))!;
            Assert.IsTrue(saved.FilesIntact);
            Assert.HasCount(3, saved.Attachments);
            var matches = new HashSet<int>();
            foreach (var file in saved.Attachments)
            {
                Assert.AreEqual("same.bin", file.FileName);
                var data = File.ReadAllBytes(Path.Combine(e.Fixture.AppDataDirectory, "accounts",
                    e.Account.ToString(), "blobs", file.Id.ToString()));
                int match = Array.FindIndex(payload, p => p.SequenceEqual(data));
                Assert.IsTrue(match >= 0 && matches.Add(match));
            }
        }, host: typeof(ReselectPicker));
}
