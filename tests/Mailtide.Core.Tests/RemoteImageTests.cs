using System.Net;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class RemoteImageTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/w8AAwMCAO+jRZkAAAAASUVORK5CYII=";
    private const string Host = "https://picture.example.invalid/";

    private sealed class Record(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("https", request.RequestUri!.Scheme);
            Assert.AreEqual("picture.example.invalid", request.RequestUri.Host);
            Assert.IsNull(request.Content);
            Assert.IsEmpty(request.Headers);
            Paths.Add(request.RequestUri.PathAndQuery);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Image(byte[]? data = null, string type = "image/png")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(data ?? Convert.FromBase64String(Png))
        };
        response.Content.Headers.ContentType = new(type);
        return response;
    }

    [TestMethod]
    public async Task Only_visible_https_image_sources_are_requested_once_without_message_metadata()
    {
        const string body = """
            <style>url(https://picture.example.invalid/css)</style>
            <img src=//picture.example.invalid/one>
            <img src='https://picture.example.invalid/one#another'>
            <img src="https://picture.example.invalid/two?a=1&amp;b=2">
            <img src='http://picture.example.invalid/http'>
            <img src='https://user@picture.example.invalid/private'>
            <img src='https://picture.example.invalid:8443/service'>
            <img src='https://printer/status'>
            <img src='https://intranet.local/share'>
            <img src='https://localhost/test'>
            <img src='https://[::1]/'>
            <img src='https://127.0.0.1/x'>
            <img src='file:///stub'>
            <img src='data:image/png;base64,AA=='><img src='cid:resource'>
            <template><img src='https://picture.example.invalid/hidden'></template>
            <a href="https://picture.example.invalid/link">Link</a>
            <!-- <img src='https://picture.example.invalid/comment'> -->
            """;
        using var recorder = new Record(_ => Image());
        using var client = new HttpMessageInvoker(recorder);
        var loader = new RemoteImageLoader(client);
        Assert.IsEmpty(recorder.Paths);
        var result = await loader.LoadOnceAsync(body);
        CollectionAssert.AreEqual(new[] { "/one", "/two?a=1&b=2" }, recorder.Paths);
        Assert.IsTrue(result.Incomplete);
        Assert.AreEqual(3, result.DisplayHtml.Split(Png).Length - 1);
        Assert.Contains("data:image/png;base64,AA==", result.DisplayHtml);
        Assert.AreEqual("Link", HtmlText.Strip(result.DisplayHtml));
    }

    [TestMethod]
    [DataRow("127.0.0.1", false)]
    [DataRow("100.64.2.5", false)]
    [DataRow("10.0.0.1", false)]
    [DataRow("172.31.4.2", false)]
    [DataRow("192.168.0.2", false)]
    [DataRow("169.254.1.2", false)]
    [DataRow("192.0.2.1", false)]
    [DataRow("198.18.4.1", false)]
    [DataRow("224.0.0.251", false)]
    [DataRow("::1", false)]
    [DataRow("::ffff:127.0.0.1", false)]
    [DataRow("fe80::1", false)]
    [DataRow("fd00::1", false)]
    [DataRow("2001:db8::1", false)]
    [DataRow("2002:a00:1::", false)]
    [DataRow("64:ff9b::a00:1", false)]
    [DataRow("8.8.8.8", true)]
    [DataRow("2606:4700:4700::1111", true)]
    public void Inspect_resolved_addresses_before_connecting(string ip, bool expected) =>
        Assert.AreEqual(expected, RemoteImageLoader.IsPublicAddress(IPAddress.Parse(ip)));

    [TestMethod]
    public async Task Rejected_and_failed_responses_do_not_replace_other_images_or_follow_redirects()
    {
        using var recorder = new Record(request => request.RequestUri!.AbsolutePath switch
        {
            "/0" => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new(Host + "redirect") } },
            "/1" => Image(type: "text/html"),
            "/2" => Image("<svg/>"u8.ToArray()),
            "/3" => Image(new byte[1024 * 1024 + 1]),
            "/4" => throw new HttpRequestException("private"),
            _ => Image()
        });
        using var client = new HttpMessageInvoker(recorder);
        var html = string.Concat(Enumerable.Range(0, 6).Select(i => $"<img src='{Host}{i}'>"));
        var loaded = await new RemoteImageLoader(client).LoadOnceAsync(html);
        CollectionAssert.AreEqual(Enumerable.Range(0, 6).Select(i => "/" + i).ToArray(), recorder.Paths);
        Assert.IsTrue(loaded.Incomplete);
        Assert.AreEqual(1, loaded.DisplayHtml.Split(Png).Length - 1);
        Assert.DoesNotContain("private", loaded.DisplayHtml);
    }

    [TestMethod]
    public async Task A_click_is_bounded_and_pre_cancel_does_not_start_the_first_request()
    {
        using var recorder = new Record(_ => Image());
        using var client = new HttpMessageInvoker(recorder);
        var loader = new RemoteImageLoader(client);
        var html = string.Concat(Enumerable.Range(0, 50).Select(i => $"<img src='{Host}{i}'>"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => loader.LoadOnceAsync(html, new(true)));
        Assert.IsEmpty(recorder.Paths);
        var result = await loader.LoadOnceAsync(html);
        Assert.IsTrue(result.Incomplete);
        Assert.AreEqual(12, recorder.Paths.Count);
        Assert.AreEqual(12, result.DisplayHtml.Split(Png).Length - 1);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Unannounced_response_sizes_are_bounded_even_when_a_message_repeats_one_url(bool shared)
    {
        var data = new byte[1024 * 1024];
        Convert.FromBase64String(Png).CopyTo(data, 0);
        var streams = new List<UnknownLength>();
        using var recorder = new Record(_ =>
        {
            var stream = new UnknownLength(data);
            streams.Add(stream);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new("image/png");
            Assert.IsNull(response.Content.Headers.ContentLength);
            return response;
        });
        using var client = new HttpMessageInvoker(recorder);
        var html = string.Concat(Enumerable.Range(0, 20).Select(i => $"<img src='{Host}{(shared ? 0 : i)}'>"));
        var result = await new RemoteImageLoader(client).LoadOnceAsync(html);
        Assert.IsTrue(result.Incomplete);
        Assert.AreEqual(shared ? 1 : 4, recorder.Paths.Count);
        Assert.AreEqual(shared ? 5 : 4, result.DisplayHtml.Split("data:image/png;base64,").Length - 1);
        Assert.IsTrue(streams.All(s => !s.CanRead));
    }

    private sealed class UnknownLength(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }
}
