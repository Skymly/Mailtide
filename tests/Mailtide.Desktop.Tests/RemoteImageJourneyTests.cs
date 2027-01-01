using Avalonia.Controls;
using Mailtide.Core;
using Mailtide.Core.Imap;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class RemoteImageJourneyTests
{
    private const string Source = "<p>Hello</p><img src='https://photo.example.invalid/one'><blockquote>Quote</blockquote>";
    private const string ButtonName = "LoadImagesButton";

    private static async Task<Guid> SeedAsync(DesktopAppFixture f, MailtideApp app, string login)
    {
        f.Imap.SeedMailboxes(new RemoteMailbox("INBOX", "INBOX", MailboxRole.Inbox) { UidValidity = 17 });
        var first = new RemoteMessage("1", "First", "ada@example.invalid",
            DateTimeOffset.UnixEpoch, true, "Hello Quote") { BodyHtml = Source, InternetMessageId = "<img@example.invalid>" };
        f.Imap.SeedMessages("INBOX", first, first with
        {
            RemoteId = "2", Subject = "Next", InternetMessageId = "<next@example.invalid>",
            ReceivedAt = first.ReceivedAt.AddHours(1)
        }, first with
        {
            RemoteId = "3", Subject = "Plain", InternetMessageId = "<plain@example.invalid>",
            ReceivedAt = first.ReceivedAt.AddHours(2), BodyHtml = null
        });
        var a = (await app.AddManualAccountAsync(new("Same", login, "127.0.0.1", 993,
            "127.0.0.1", 465, "synthetic"))).Id;
        await app.SyncNowAsync(a);
        return a;
    }

    private static async Task<Guid> SelectAsync(JourneyWindow ui, string uid)
    {
        var row = ui.Rows.Items.OfType<ThreadRow>().Single(r => r.OpenMessage?.RemoteId == uid);
        var id = row.OpenMessage!.Id;
        ui.Rows.SelectedItem = row;
        await ui.WaitAsync(() => ui.Browse.SelectedMessageId == id && ui.Editor.IsEnabled &&
            ui.Browse.Conversation.Any(c => c.IsSelected && c.Message.Id == id), "select " + uid);
        return id;
    }

    [TestMethod]
    public Task Ask_only_on_html_with_remote_images_and_explain_the_consequence() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = await SeedAsync(f, app, "alpha@example.invalid");
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            await SelectAsync(ui, "1");
            var button = ui.Get<Button>(ButtonName);
            Assert.IsTrue(button.IsEffectivelyVisible);
            Assert.AreEqual("Load images once", button.Content);
            Assert.Contains("sender", ui.Get<TextBlock>("RemoteImageNotice").Text!);
            await SelectAsync(ui, "3");
            Assert.IsFalse(button.IsEffectivelyVisible);
        });

    [TestMethod]
    public Task Reader_failure_keeps_the_selected_body_readable_until_an_explicit_retry() =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            await using var app = await f.OpenAppAsync();
            var a = await SeedAsync(f, app, "alpha@example.invalid");
            using var ui = new JourneyWindow(app);
            await ui.OpenAsync(a);
            var reader = ui.Get<MessageHtmlHost>("MessageHtmlView");
            reader.ReportFailure(new System.Runtime.InteropServices.COMException("busy", unchecked((int)0x800700AA)));
            await SelectAsync(ui, "1");
            var retry = ui.Get<Button>("RetryHtmlButton");
            var text = ui.Get<TextBox>("MessageBodyBox");
            Assert.IsTrue(text.IsEffectivelyVisible);
            Assert.Contains("Hello", text.Text!);
            Assert.IsTrue(retry.IsEffectivelyVisible);
            await SelectAsync(ui, "3");
            Assert.IsFalse(retry.IsEffectivelyVisible);
            await SelectAsync(ui, "2");
            Assert.IsTrue(retry.IsEffectivelyVisible);
            ui.Press("RetryHtmlButton");
            Assert.IsFalse(reader.Failed);
            Assert.IsFalse(retry.IsEffectivelyVisible);
            Assert.IsTrue(text.IsEffectivelyVisible);
            Assert.IsEmpty(reader.Children);
        });

    private sealed class Recorder : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Allow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Fail { get; set; }
        internal int Calls;
        internal CancellationToken Pending;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("https://photo.example.invalid/one", request.RequestUri!.AbsoluteUri);
            Assert.IsEmpty(request.Headers);
            Interlocked.Increment(ref Calls);
            Pending = token;
            Started.TrySetResult();
            await Allow.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Returned.TrySetResult();
            if (Fail) throw new IOException("private-transport-detail");
            var reply = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            reply.Content = new ByteArrayContent(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/w8AAwMCAO+jRZkAAAAASUVORK5CYII="));
            reply.Content.Headers.ContentType = new("image/png");
            return reply;
        }
    }

    [TestMethod]
    [DataRow("mail")]
    [DataRow("account")]
    [DataRow("cancel")]
    [DataRow("close")]
    [DataRow("success")]
    [DataRow("retry")]
    public Task Loading_is_explicit_and_late_results_cannot_grant_permission_again(string mode) =>
        ShellHost.RunAsync(async () =>
        {
            using var f = new DesktopAppFixture();
            using var recorder = new Recorder { Fail = mode == "retry" };
            using var client = new HttpMessageInvoker(recorder);
            var loader = new RemoteImageLoader(client);
            var evidence = new JourneyEvidence("images-" + mode);
            Guid a, b, original;
            await using (var app = await f.OpenAppAsync())
            {
                a = await SeedAsync(f, app, "alpha@example.invalid");
                b = await SeedAsync(f, app, "beta@example.invalid");
                using var ui = new JourneyWindow(app, images: loader);
                await ui.OpenAsync(a);
                original = await SelectAsync(ui, "1");
                var action = ui.Get<Button>(ButtonName);
                string? Button() => action.Content as string;
                Assert.AreEqual(0, recorder.Calls);
                Assert.AreEqual("Load images once", Button());
                evidence.Frame(ui, "blocked");
                ui.Press(ButtonName);
                try
                {
                    await recorder.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.AreEqual(1, recorder.Calls);
                    Assert.AreEqual("Cancel", Button());
                    evidence.Frame(ui, "loading");
                    switch (mode)
                    {
                        case "cancel": ui.Press(ButtonName); break;
                        case "mail": Assert.AreNotEqual(original, await SelectAsync(ui, "2")); break;
                        case "account":
                            await ui.NavigateAsync(b, ShellNavKind.Account);
                            Assert.AreNotEqual(original, await SelectAsync(ui, "1"));
                            Assert.AreEqual(b, ui.Browse.Conversation.Single(c => c.IsSelected).Message.AccountId);
                            break;
                        case "close": ui.Dispose(); break;
                    }
                    if (mode is not ("retry" or "success"))
                        Assert.IsTrue(recorder.Pending.IsCancellationRequested);
                }
                finally { recorder.Allow.TrySetResult(); }
                await recorder.Returned.Task.WaitAsync(TimeSpan.FromSeconds(20));
                if (mode != "close")
                {
                    if (mode == "retry")
                    {
                        await ui.WaitAsync(() => Button() == "Try again", "failure");
                        Assert.DoesNotContain("private-", ui.Get<TextBlock>("RemoteImageNotice").Text!);
                        evidence.Frame(ui, "failed");
                        recorder.Fail = false;
                        ui.Press(ButtonName);
                    }
                    if (mode is "success" or "retry")
                    {
                        await ui.WaitAsync(() => Button() == "Hide images", "authorized preview");
                        evidence.Frame(ui, "permitted");
                        Assert.AreEqual(Source, ui.Browse.BodyHtml);
                        if (mode == "success") await SelectAsync(ui, "2");
                        else ui.Press(ButtonName);
                    }
                    await ui.WaitAsync(() => Button() == "Load images once", "revoked");
                    Assert.AreEqual(Source, ui.Browse.BodyHtml);
                    evidence.Frame(ui, "revoked");
                }
                Assert.AreEqual(Source, await app.GetMessageHtmlAsync(a, original));
            }

            await using var reopened = await f.OpenAppAsync();
            using var again = new JourneyWindow(reopened, images: loader);
            await again.OpenAsync(a);
            Assert.AreEqual(original, await SelectAsync(again, "1"));
            Assert.AreEqual("Load images once", again.Get<Button>(ButtonName).Content);
            Assert.AreEqual(Source, again.Browse.BodyHtml);
            Assert.AreEqual(mode == "retry" ? 2 : 1, recorder.Calls);
            evidence.Frame(again, "reopen");
            evidence.Write("calls", new { mode, recorder.Calls, a, b, original });
        });
}
