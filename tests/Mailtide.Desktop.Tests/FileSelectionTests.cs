using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class FileSelectionTests
{
    public class SavePicker : DispatchProxy, IStorageProviderFactory
    {
        public static Avalonia.AppBuilder BuildAvaloniaApp() =>
            ShellHost.BuildAvaloniaApp().With<IStorageProviderFactory>(new SavePicker());
        public IStorageProvider CreateProvider(TopLevel topLevel) => Create<IStorageProvider, SavePicker>();
        public TaskCompletionSource<IStorageFile?> Single { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<IStorageFolder>> All { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests { get; private set; }
        public string? Suggestion { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Requests++;
            switch (method!.Name)
            {
                case nameof(IStorageProvider.SaveFilePickerAsync):
                    Suggestion = ((FilePickerSaveOptions)args![0]!).SuggestedFileName;
                    return Single.Task;
                case nameof(IStorageProvider.OpenFolderPickerAsync): return All.Task;
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    public class Picked : DispatchProxy
    {
        public static T At<T>(string path) where T : class, IStorageItem
        {
            var item = Create<T, Picked>();
            ((Picked)(object)item)._path = path;
            return item;
        }

        private string _path = "";
        public int Writes { get; private set; }
        public int Disposals { get; private set; }
        public bool Provider { get; set; }
        public bool Fails { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Name": return Path.GetFileName(_path);
                case "get_Path": return Provider ? new Uri("content://synthetic.invalid/document") : new Uri(_path);
                case "OpenReadAsync": return Task.FromResult<Stream>(File.OpenRead(_path));
                case "OpenWriteAsync":
                    Writes++;
                    return Task.FromResult<Stream>(Fails ? new FailAfterOne(_path) : File.Create(_path));
                case "Dispose": Disposals++; return null;
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    private sealed class FailAfterOne(string path) : FileStream(path, FileMode.Create, FileAccess.Write)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            await base.WriteAsync(bytes[..1], token);
            throw new IOException("injected private path");
        }
    }

    private static async Task<Guid> SelectAsync(JourneyWindow ui, string uid)
    {
        var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage?.RemoteId == uid);
        var id = row.OpenMessage!.Id;
        ui.Rows.SelectedItem = row;
        await ui.WaitAsync(() => ui.Browse.SelectedMessageId == id && ui.Editor.IsEnabled &&
            ui.Browse.Conversation.Any(c => c.IsSelected && c.Message.Id == id), "open " + uid);
        return id;
    }

    private static async Task<Guid> SeedAsync(DesktopAppFixture f, MailtideApp app)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox));
        f.Imap.SeedMessages("INBOX",
            new RemoteMessage("1", "Original", "a@example.invalid", DateTimeOffset.UnixEpoch, true, "First message")
            {
                Attachments = [new("selected.dat", "application/octet-stream", [1, 2, 3]),
                    new("other.dat", "application/octet-stream", [4, 5])]
            },
            new RemoteMessage("2", "Other", "b@example.invalid", DateTimeOffset.UnixEpoch.AddHours(1), true, "Second message")
            {
                Attachments = [new("other.dat", "application/octet-stream", [77])]
            });
        var account = (await app.AddManualAccountAsync(new("A", "alpha@example.invalid", "127.0.0.1", 993,
            "127.0.0.1", 465, "synthetic"))).Id;
        await app.SyncNowAsync(account);
        return account;
    }

    private static async Task BeginAsync(JourneyWindow ui, string kind)
    {
        if (kind == "message")
        {
            var more = ui.Get<Button>("ReadingMoreButton");
            more.Focus();
            var menu = (MenuFlyout)more.Flyout!;
            menu.ShowAt(more);
            await ui.WaitAsync(() => menu.IsOpen, "open reading menu");
            var save = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == "Save as .eml");
            Assert.IsTrue(save.IsVisible && save.IsEnabled);
            save.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
        }
        else
        {
            var list = ui.Get<ListBox>("ThreadAttachmentsList");
            list.SelectedItem = list.Items.OfType<AttachmentInfo>().Single(a => a.FileName == "selected.dat");
            list.Focus();
            ui.Window.UpdateLayout();
            var menu = list.ContextMenu!;
            menu.Open(list);
            await ui.WaitAsync(() => menu.IsOpen, "files menu");
            var header = kind == "all" ? "Save All" : "Save As";
            var save = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == header);
            Assert.IsTrue(save.IsVisible && save.IsEnabled);
            save.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
        }
    }

    [TestMethod]
    [DataRow("file", "success")]
    [DataRow("file", "changed")]
    [DataRow("file", "cancel")]
    [DataRow("file", "exists")]
    [DataRow("file", "missing")]
    [DataRow("file", "provider")]
    [DataRow("file", "provider-exists")]
    [DataRow("file", "provider-fail")]
    [DataRow("message", "success")]
    [DataRow("message", "changed")]
    [DataRow("message", "cancel")]
    [DataRow("message", "exists")]
    [DataRow("message", "missing")]
    [DataRow("all", "success")]
    [DataRow("all", "changed")]
    [DataRow("all", "cancel")]
    [DataRow("all", "missing")]
    public Task Save_menu_keeps_the_original_scope_and_does_not_truncate(string kind, string mode) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var owner = await SeedAsync(f, app);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(owner);
            var first = await SelectAsync(ui, "1");
            var picker = (SavePicker)ui.Window.StorageProvider;
            var root = Directory.CreateDirectory(Path.Combine(f.AppDataDirectory, "result")).FullName;
            var path = Path.Combine(root, kind == "message" ? "out.eml" : "out.bin");
            var existing = mode is "exists" or "provider-exists";
            var content = mode.StartsWith("provider", StringComparison.Ordinal);
            if (existing || content) await File.WriteAllBytesAsync(path, existing ? [99, 98] : []);
            if (mode == "missing")
            {
                var id = ui.Browse.Attachments.Single(a => a.FileName == "selected.dat").Id;
                var blob = Path.Combine(f.AppDataDirectory, "accounts", owner.ToString("D"), "blobs", id.ToString("D"));
                File.Move(blob, blob + ".busy");
            }

            await BeginAsync(ui, kind);
            await ui.WaitAsync(() => picker.Requests == 1, "request");
            if (kind != "all") Assert.AreEqual(kind == "message" ? "Original.eml" : "selected.dat", picker.Suggestion);
            if (mode == "changed") Assert.AreNotEqual(first, await SelectAsync(ui, "2"));
            var file = Picked.At<IStorageFile>(path);
            var folder = Picked.At<IStorageFolder>(root);
            var probe = (Picked)(kind == "all" ? (object)folder : file);
            probe.Provider = content;
            probe.Fails = mode == "provider-fail";
            if (kind == "all") picker.All.SetResult(mode == "cancel" ? [] : [folder]);
            else picker.Single.SetResult(mode == "cancel" ? null : file);
            if (mode != "cancel")
                await ui.WaitAsync(() => probe.Disposals > 0 || !string.IsNullOrWhiteSpace(ui.Status)
                    || probe.Writes > 0 && !string.IsNullOrWhiteSpace(ui.Browse.AttachmentOpenError)
                    || probe.Writes > 0 && File.Exists(path) && new FileInfo(path).Length > 0, "selection handled");
            else await ui.WaitAsync(() => ui.Editor.IsEnabled, "picker cancelled");
            var evidence = new JourneyEvidence("picker-" + kind + "-" + mode);
            evidence.Frame(ui, "after");
            var files = Directory.GetFiles(root);
            var problem = ui.Get<TextBlock>("AttachmentOpenErrorText").Text + " " + ui.Status;
            Assert.DoesNotContain(f.AppDataDirectory, problem);
            Assert.DoesNotContain("injected", problem);
            if (existing)
            {
                CollectionAssert.AreEqual(new byte[] { 99, 98 }, await File.ReadAllBytesAsync(path));
                Assert.AreEqual(0, probe.Writes);
                Assert.Contains("new", problem, StringComparison.OrdinalIgnoreCase);
            }
            else if (mode == "provider-fail")
            {
                Assert.IsEmpty(await File.ReadAllBytesAsync(path));
                Assert.Contains("could not", problem, StringComparison.OrdinalIgnoreCase);
            }
            else if (kind == "all" && mode is "success" or "missing")
            {
                Assert.HasCount(mode == "missing" ? 1 : 2, files);
                CollectionAssert.AreEqual(new byte[] { 4, 5 }, await File.ReadAllBytesAsync(Path.Combine(root, "other.dat")));
                if (mode == "missing") Assert.Contains("1 of 2", problem);
                else CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(root, "selected.dat")));
            }
            else if (mode is "success" or "provider")
            {
                Assert.HasCount(1, files);
                var data = await File.ReadAllBytesAsync(path);
                if (kind == "message")
                {
                    using var message = MimeKit.MimeMessage.Load(path);
                    Assert.AreEqual("Original", message.Subject);
                    Assert.HasCount(2, message.Attachments.ToArray());
                }
                else CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, data);
            }
            else
            {
                Assert.IsEmpty(files);
                if (mode == "missing") Assert.Contains("unavailable", problem, StringComparison.OrdinalIgnoreCase);
            }
            Assert.AreEqual(mode == "cancel" ? 0 : 1, probe.Disposals);
            Assert.AreEqual(1, picker.Requests);
            evidence.Write("result", new
            {
                kind, mode, probe.Disposals, probe.Writes, picker.Requests,
                files = files.ToDictionary(p => Path.GetFileName(p), p => Convert.ToBase64String(File.ReadAllBytes(p)))
            });
        }, typeof(SavePicker));
}
