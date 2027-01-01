using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Platform.Storage;
using Mailtide.Core;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

public sealed partial class DraftConflictTests
{
    public class ReselectPicker : DispatchProxy, IStorageProviderFactory
    {
        public static Avalonia.AppBuilder BuildAvaloniaApp() =>
            ShellHost.BuildAvaloniaApp().With<IStorageProviderFactory>(new ReselectPicker());
        public IStorageProvider CreateProvider(TopLevel topLevel) => Create<IStorageProvider, ReselectPicker>();
        public Queue<IReadOnlyList<IStorageFile>> Results { get; } = new();
        public int Requests { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IStorageProvider.OpenFilePickerAsync))
                throw new NotSupportedException(method.Name);
            Requests++;
            return Task.FromResult(Results.Dequeue());
        }
    }

    public class OriginalFile : DispatchProxy
    {
        public static IStorageFile Make(Func<Task<Stream>> open)
        {
            var file = Create<IStorageFile, OriginalFile>();
            ((OriginalFile)file)._open = open;
            return file;
        }

        public int Disposals { get; private set; }
        private object? Release()
        {
            Disposals++;
            return null;
        }

        private Func<Task<Stream>> _open = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_Name" => "same.bin",
            "OpenReadAsync" => _open(),
            "Dispose" => Release(),
            _ => throw new NotSupportedException(method.Name),
        };
    }

    private static async Task CopyAsync(Editor e)
    {
        var button = e.Action("SaveDraftCopyButton");
        Assert.IsTrue(button.IsEffectivelyVisible);
        Assert.IsTrue(button.IsEffectivelyEnabled);
        Click(button);
        await ShellHost.UntilAsync(() => e.Pane.IsEnabled);
    }

    [TestMethod]
    public async Task Two_windows_keep_two_versions_and_never_adopt_an_unreviewed_file() =>
        await ExerciseAsync(async e =>
        {
            var b = (await e.Other.AddManualAccountAsync(Login("beta"))).Id;
            var otherShell = new ComposeOutboxShell(e.Other);
            var otherView = new MailShellView(new BrowseShell(e.Other), otherShell);
            var window = ShellHost.Show(otherView);
            try
            {
                await otherShell.RememberLastFromAsync(e.Account);
                await otherView.InitializeBrowseAsync();
                otherView.FindControl<ComboBox>("DraftsCombo")!.SelectedIndex = 0;
                var otherBody = otherView.FindControl<TextBox>("ComposeBodyBox")!;
                await ShellHost.UntilAsync(() => otherBody.Text == "original");
                var original = otherShell.DraftAttachments.Single();
                otherBody.Text = "other writer";
                var save = typeof(MailShellView).GetMethod("SaveComposeDraftAsync", Private)!;
                await (Task)save.Invoke(otherView, null)!;
                await otherShell.AddDraftAttachmentAsync("same.bin", "application/octet-stream", [8,9]);

                e.Get<TextBox>("ComposeToBox").Text = "to@example.invalid";
                e.Get<TextBox>("ComposeCcBox").Text = "cc@example.invalid";
                e.Get<TextBox>("ComposeBccBox").Text = "blind@example.invalid";
                e.Get<TextBox>("ComposeHtmlBox").Text = "<p>local</p>";
                await e.TrySendAsync();
                await CopyAsync(e);
                Assert.IsFalse(e.Conflict.IsVisible);
                Assert.AreEqual(Local, e.Body.Text);
                Assert.AreEqual(e.Account, e.Compose.SelectedAccountId);
                var copy = e.Compose.SelectedDraftId!.Value;
                Assert.AreNotEqual(e.Original.Id, copy);
                Assert.AreEqual(e.Original.Id, otherShell.SelectedDraftId);
                await otherView.RefreshAfterAccountWorkAsync();
                Assert.AreEqual("other writer", otherBody.Text);
                await using var left = await e.Fixture.OpenAppAsync();
                await using var right = await e.Fixture.OpenAppAsync();
                Assert.HasCount(2, await left.ListDraftsAsync(e.Account));
                Assert.IsEmpty(await right.ListDraftsAsync(b));
                var first = (await left.ReviewDraftAsync(e.Account, e.Original.Id))!;
                var second = (await right.ReviewDraftAsync(e.Account, copy))!;
                Assert.IsTrue(first.FilesIntact && second.FilesIntact);
                Assert.AreEqual("other writer", first.Draft.BodyText);
                Assert.HasCount(2, first.Attachments);
                Assert.AreEqual(Local, second.Draft.BodyText);
                Assert.AreEqual("<p>local</p>", second.Draft.BodyHtml);
                Assert.AreEqual("to@example.invalid", second.Draft.ToAddresses.Single());
                Assert.AreEqual("cc@example.invalid", second.Draft.CcAddresses.Single());
                Assert.AreEqual("blind@example.invalid", second.Draft.BccAddresses.Single());
                var file = second.Attachments.Single();
                Assert.AreNotEqual(original.Id, file.Id);
                Assert.AreEqual(original.FileName, file.FileName);
                Assert.AreEqual(original.ContentType, file.ContentType);
                await left.DiscardDraftAsync(first.Draft, first.Attachments.Select(x => x.Id).ToArray());
                var disk = Path.Combine(e.Fixture.AppDataDirectory, "accounts", e.Account.ToString(), "blobs", file.Id.ToString());
                CollectionAssert.AreEqual(new byte[] { 1, 2 }, File.ReadAllBytes(disk));
                Assert.IsEmpty(await right.ListOutboxAsync(e.Account));
            }
            finally { window.Close(); }
        }, attachment: true);

    [TestMethod]
    public async Task A_missing_original_requires_explicit_reselection_and_rejects_even_a_same_name_replacement() =>
        await ExerciseAsync(async e =>
        {
            var picker = (ReselectPicker)e.Window.StorageProvider;
            picker.Results.Enqueue([]);
            picker.Results.Enqueue([OriginalFile.Make(() => Task.FromResult<Stream>(new MemoryStream([7, 8])))]);
            picker.Results.Enqueue([OriginalFile.Make(() => Task.FromResult<Stream>(new MemoryStream([1, 2])))]);
            var old = e.Compose.DraftAttachments.Single();
            await e.Other.RemoveDraftAttachmentAsync(e.Account, old.Id);
            var foreign = await e.Other.AddDraftAttachmentAsync(e.Account, e.Original.Id, old.FileName, old.ContentType, [7,8]);
            await e.TrySendAsync();
            await CopyAsync(e);
            Assert.AreEqual(0, picker.Requests);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                Assert.IsTrue(e.Conflict.IsVisible);
                Assert.AreEqual(Local, e.Body.Text);
                Assert.HasCount(1, await e.Other.ListDraftsAsync(e.Account));
                Assert.AreEqual(foreign.Id, (await e.Other.ListDraftAttachmentsAsync(e.Account, e.Original.Id)).Single().Id);
                StringAssert.Contains(e.Explanation, "same.bin");
                var reselect = e.Action("ReselectDraftFileButton");
                Assert.IsTrue(reselect.IsEffectivelyVisible);
                Click(reselect);
                await ShellHost.UntilAsync(() => picker.Requests == attempt && e.Pane.IsEnabled);
                Assert.HasCount(1, await e.Other.ListDraftsAsync(e.Account));
                if (attempt > 1) await CopyAsync(e);
            }
            Assert.IsFalse(e.Conflict.IsVisible);
            await using var reopened = await e.Fixture.OpenAppAsync();
            var drafts = await reopened.ListDraftsAsync(e.Account);
            Assert.HasCount(2, drafts);
            foreach (var draft in drafts)
            {
                var part = (await reopened.ListDraftAttachmentsAsync(e.Account, draft.Id)).Single();
                var disk = Path.Combine(e.Fixture.AppDataDirectory, "accounts", e.Account.ToString(), "blobs", part.Id.ToString());
                var first = draft.Id == e.Original.Id;
                Assert.AreEqual(first ? "original" : Local, draft.BodyText);
                CollectionAssert.AreEqual(first ? new byte[] { 7, 8 } : [1, 2], File.ReadAllBytes(disk));
            }
            Assert.IsEmpty(Directory.EnumerateFiles(e.Fixture.AppDataDirectory, ".sync-*.journal"));
        }, attachment: true, host: typeof(ReselectPicker));

    [TestMethod]
    public async Task A_deleted_text_only_draft_can_be_saved_once_under_a_new_identity_in_the_original_account() =>
        await ExerciseAsync(async e =>
        {
            var b = (await e.Other.AddManualAccountAsync(Login("beta"))).Id;
            await e.Other.DiscardDraftAsync(e.Account, e.Original.Id);
            await e.TrySendAsync();
            await CopyAsync(e);
            Assert.IsFalse(e.Conflict.IsVisible);
            await using var reopened = await e.Fixture.OpenAppAsync();
            var saved = (await reopened.ListDraftsAsync(e.Account)).Single();
            Assert.AreEqual(Local, saved.BodyText);
            Assert.AreNotEqual(e.Original.Id, saved.Id);
            Assert.IsEmpty(await reopened.ListDraftsAsync(b));
            Assert.IsEmpty(await reopened.ListOutboxAsync(e.Account));
        });
}
