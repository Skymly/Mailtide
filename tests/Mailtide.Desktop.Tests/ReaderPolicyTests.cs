using System.Net;
using Mailtide.UI;

namespace Mailtide.Desktop.Tests;

[TestClass]
public sealed class ReaderPolicyTests
{
    [TestMethod]
    [DataRow("<img sRc = 'https://img.example.invalid/one'>", true)]
    [DataRow("<img src=//img.example.invalid/two>", true)]
    [DataRow("<img alt='src=//img.example.invalid/two' src=cid:local>", false)]
    [DataRow("<img src = //img.example.invalid/two width=20>", true)]
    [DataRow("<span title='<img src=//img.example.invalid/two>'>intro</span>", false)]
    [DataRow("<img src=/assets/local.png>", false)]
    [DataRow("<img src=\"https&#58;//img.example.invalid/three\">", true)]
    [DataRow("<IMG SRC=HTTP://img.example.invalid/four>", true)]
    [DataRow("<div data-src='https://img.example.invalid/picture'>A</div>", false)]
    [DataRow("<script src='https://img.example.invalid/a.js'></script>", false)]
    [DataRow("<!-- <img src='https://img.example.invalid/c'> -->", false)]
    [DataRow("<p>src=https://img.example.invalid/a</p>", false)]
    [DataRow("<img src='cid:logo'>", false)]
    public void Detect_actual_remote_image_sources_without_triggering_on_prose_or_comments(string html, bool expected) =>
        Assert.AreEqual(expected, HtmlRemoteContentPolicy.HasRemoteImages(html));

    [TestMethod]
    public void Offline_document_contains_only_local_images_and_formatted_text()
    {
        const string html = """
            <meta http-equiv=refresh content='0; url=https://blocked.invalid'>
            <base href=//blocked.invalid/>
            <style>@import 'https://blocked.invalid/bg.css';</style>
            <link rel="preconnect" href="https://blocked.invalid">
            <p style="background:url(//blocked.invalid/c)" onclick="go()">你好 &amp; café</p>
            <script>go()</script><object data='https://blocked.invalid/o'></object>
            <body background=//blocked.invalid/i>
            <iframe srcdoc='test'></iframe><img src=//blocked.invalid/pixel onload='go()'>
            <img sRcSeT="https://blocked.invalid/img 1x" src="data:image/png;base64,AA==">
            <img src="data:text/html,external">
            <a ping='https://blocked.invalid/b' href="https://blocked.invalid/a">Link</a>
            <form action='//blocked.invalid/post'><button>hello</button></form>
            <blockquote>Quoted text</blockquote>
            """;
        var page = HtmlRemoteContentPolicy.WrapForOfflineRender(html);
        Assert.Contains(HtmlRemoteContentPolicy.OfflineContentSecurityPolicy, page);
        foreach (var item in new[] { "blocked.invalid", "go()", "<meta http-equiv=refresh", "<base", "<iframe",
            "<link ", "<object", "onload", "<script", "<form ", "data:text/html", "srcset" })
            Assert.DoesNotContain(item, page, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data:image/png;base64,AA==", page);
        Assert.Contains("你好 & café", WebUtility.HtmlDecode(page));
        Assert.Contains("Link", page);
        Assert.Contains("hello", page);
        Assert.Contains("Quoted text", page);
        Assert.AreEqual(1, page.Split("Quoted text").Length - 1);
    }
}
