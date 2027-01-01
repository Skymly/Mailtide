using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class AttachmentDisplayTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task The_reader_shows_the_omission_before_an_attempt_to_open_even_a_long_filename(bool lengthy) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            var name = "a-" + (lengthy ? new string('a', 220) : "report") + ".bin";
            var missing = new RemoteAttachment(name, "application/octet-stream", new byte[25 * 1024 * 1024 + 1]);
            var valid = new RemoteAttachment("empty.dat", "application/octet-stream", []);
            f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 51 });
            f.Imap.SeedMessages("INBOX", new RemoteMessage("1", "Report", "ada@host.invalid",
                DateTimeOffset.UnixEpoch, true, "See attached.") { Attachments = [missing, valid] });
            await using var app = await f.OpenAppAsync();
            var owner = (await app.AddManualAccountAsync(Login("alpha"))).Id;
            await app.SyncNowAsync(owner);
            var evidence = new JourneyEvidence("omission-" + lengthy);
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(owner);
            var reader = ui.Get<ListBox>("ThreadAttachmentsList");
            ui.Rows.SelectedItem = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage != null);
            await ui.WaitAsync(() => reader.IsEffectivelyVisible && reader.ItemCount == 2, "reader");
            var omitted = reader.Items.OfType<AttachmentInfo>().Single(a => a.ContentOmitted);
            var empty = reader.Items.OfType<AttachmentInfo>().Single(a => !a.ContentOmitted);
            Assert.AreEqual(name, omitted.FileName);
            Assert.AreEqual("empty.dat", empty.ListLabel);
            var zero = await app.OpenAttachmentAsync(owner, empty.Id);
            Assert.IsNotNull(zero);
            Assert.IsEmpty(zero.Content);
            reader.SelectedItem = omitted;
            ui.Window.UpdateLayout();
            var item = reader.ContainerFromItem(omitted);
            Assert.IsNotNull(item);
            var focused = reader.Focus();
            if (!reader.IsKeyboardFocusWithin) Assert.IsTrue(item.Focus());
            Assert.IsTrue(reader.IsKeyboardFocusWithin);
            var events = new List<string>();
            reader.AddHandler(InputElement.KeyDownEvent, (_, args) =>
                events.Add($"{args.Route} {args.Key} {args.Handled}"),
                RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            evidence.Frame(ui, "before");
            var label = reader.GetVisualDescendants().OfType<TextBlock>().Single(b => b.IsEffectivelyVisible
                && b.Text?.Contains("omitted", StringComparison.OrdinalIgnoreCase) == true);
            var origin = label.TranslatePoint(default, reader);
            Assert.IsNotNull(origin);
            var end = origin.Value.X + label.Bounds.Width;
            evidence.Write("geometry", new { lengthy, x = origin.Value.X, end, width = reader.Bounds.Width, label.Text });
            Assert.IsTrue(origin.Value.X >= -1 && end <= reader.Bounds.Width + 1,
                $"Omission label extends to {end} of {reader.Bounds.Width}.");
            ui.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            var error = ui.Get<TextBlock>("AttachmentOpenErrorText");
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                Avalonia.Threading.DispatcherPriority.Background);
            evidence.Write("keys", new { focused, events, error.Text, ui.Browse.AttachmentOpenError });
            Assert.Contains("omitted", error.Text ?? "", string.Join(", ", events));
            Assert.Contains("size limit", error.Text!);
            evidence.Frame(ui, "blocked");
            using var destination = new MemoryStream();
            await ui.Browse.SaveAttachmentAsync(omitted.Id, destination);
            Assert.Contains("omitted", ui.Browse.AttachmentOpenError!);
            Assert.AreEqual(0L, destination.Length);
            Assert.IsNull(await ui.Browse.MaterializeAttachmentAsync(omitted.Id));
            Assert.Contains("omitted", ui.Browse.AttachmentOpenError!);
        });
}
