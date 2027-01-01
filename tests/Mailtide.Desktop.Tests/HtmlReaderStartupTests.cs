using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class HtmlReaderStartupTests
{
    private const int Busy = unchecked((int)0x800700AA);
    private const string ControllerStack =
        "   at Avalonia.Controls.Win.WebView2.WebView2HwndAdapter.<CreateBuilder>g__InitializeAsync|8_1()\n" +
        "   at Avalonia.Controls.NativeWebViewControlHost.<>c__DisplayClass12_0.<<CreateNativeControlCore>g__CompleteAdapter|1>d.MoveNext()";

    [TestMethod]
    public void Only_webview_controller_or_environment_initialization_can_trigger_recovery()
    {
        var busy = new COMException("busy", Busy);
        Assert.IsFalse(MessageHtmlHost.IsWebViewStartupError(busy));
        ExceptionDispatchInfo.SetRemoteStackTrace(busy, ControllerStack);
        Assert.IsTrue(MessageHtmlHost.IsWebViewStartupError(busy));

        var other = new COMException("busy", Busy);
        ExceptionDispatchInfo.SetRemoteStackTrace(other, "   at AnotherControl.InitializeAsync()");
        Assert.IsFalse(MessageHtmlHost.IsWebViewStartupError(other));

        var programmingError = new NullReferenceException();
        ExceptionDispatchInfo.SetRemoteStackTrace(programmingError, ControllerStack);
        Assert.IsFalse(MessageHtmlHost.IsWebViewStartupError(programmingError));
    }

    [TestMethod]
    public Task Empty_shell_attaches_no_native_reader_and_detached_html_cannot_start_one() =>
        ShellHost.RunAsync(() =>
        {
            var shell = new MailShellView();
            var window = new Window { Content = shell };
            var reader = shell.FindControl<MessageHtmlHost>("MessageHtmlView")!;
            try
            {
                window.Show();
                Assert.IsEmpty(reader.Children);
                Assert.IsFalse(reader.TryShow("", false));
                Assert.IsFalse(reader.IsVisible);
                Assert.IsEmpty(reader.Children);
            }
            finally { window.Close(); }

            Assert.IsFalse(reader.TryShow("<p>late</p>", false));
            Assert.IsEmpty(reader.Children);
            return Task.CompletedTask;
        });
}
