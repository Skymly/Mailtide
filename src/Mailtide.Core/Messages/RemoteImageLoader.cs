using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace Mailtide.Core;

public sealed record RemoteImagePreview(string DisplayHtml, bool Incomplete, bool HasImages);

/// <summary>One explicit preview. No shared HTTP state, credentials, redirects or disk cache.</summary>
public sealed class RemoteImageLoader
{
    private const int MaxRequests = 12;
    private const int MaxImage = 1024 * 1024;
    private const int MaxTotal = 4 * MaxImage;
    private readonly HttpMessageInvoker? _transport;

    public RemoteImageLoader() { }

    public RemoteImageLoader(HttpMessageInvoker transport) =>
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));

    public async Task<RemoteImagePreview> LoadOnceAsync(string html, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var local = _transport is null ? new HttpMessageInvoker(new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync, AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            ActivityHeadersPropagator = null, MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0
        }) : null;
        var fetched = new Dictionary<string, string?>(StringComparer.Ordinal);
        var budget = MaxTotal;
        var incomplete = false;
        foreach (var source in HtmlImages.Sources(html))
        {
            token.ThrowIfCancellationRequested();
            if (!IsRemote(source)) continue;
            if (Endpoint(source) is not { } url)
            {
                incomplete = true;
                continue;
            }
            if (fetched.ContainsKey(url)) continue;
            if (fetched.Count >= MaxRequests || budget == 0) { incomplete = true; break; }

            fetched.Add(url, null);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await (_transport ?? local!).SendAsync(request, token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK ||
                    response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not { } type ||
                    !HtmlImages.IsRaster(type) || response.Content.Headers.ContentLength > Math.Min(MaxImage, budget))
                {
                    incomplete = true;
                    continue;
                }
                var bytes = ArrayPool<byte>.Shared.Rent(Math.Min(MaxImage, budget) + 1);
                try
                {
                    var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    var limit = Math.Min(MaxImage, budget);
                    var count = 0;
                    while (count <= limit)
                    {
                        var read = await stream.ReadAsync(bytes.AsMemory(count, limit + 1 - count), token).ConfigureAwait(false);
                        if (read == 0) break;
                        count += read;
                        budget = Math.Max(0, budget - read);
                    }
                    if (count > limit || !Matches(type, bytes.AsSpan(0, count)))
                    {
                        incomplete = true;
                        continue;
                    }
                    fetched[url] = $"data:{type};base64,{Convert.ToBase64String(bytes, 0, count)}";
                }
                finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException)
            {
                incomplete = true;
            }
        }
        token.ThrowIfCancellationRequested();
        var remaining = MaxTotal * 2;
        var visible = false;
        var display = HtmlImages.Rewrite(html, source =>
        {
            if (Endpoint(source) is not { } url || fetched.GetValueOrDefault(url) is not { } value) return null;
            if (value.Length > remaining)
            {
                incomplete = true;
                return null;
            }
            remaining -= value.Length;
            visible = true;
            return value;
        });
        token.ThrowIfCancellationRequested();
        return new(display, incomplete, visible);
    }

    internal static bool IsRemote(string value) =>
        value.StartsWith("//", StringComparison.Ordinal) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string? Endpoint(string value)
    {
        if (value.Length > 4096 || !IsRemote(value)) return null;
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback)
            return null;
        var host = uri.IdnHost.TrimEnd('.');
        if (!host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out _))
            return null;
        return uri.GetLeftPart(UriPartial.Query);
    }

    private static bool Matches(string type, ReadOnlySpan<byte> data) => type switch
    {
        "image/png" => data.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]),
        "image/jpeg" => data.StartsWith((ReadOnlySpan<byte>)[255, 216, 255]),
        "image/gif" => data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8),
        "image/webp" => data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8),
        "image/bmp" => data.StartsWith("BM"u8),
        _ => false
    };

    private static readonly IPNetwork[] Excluded = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(IPNetwork.Parse).ToArray();

    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    internal static bool IsPublicAddress(IPAddress ip) =>
        (ip.AddressFamily == AddressFamily.InterNetwork || GlobalV6.Contains(ip))
        && !Excluded.Any(network => network.Contains(ip));

    // Check the exact endpoint used by the socket. TLS still authenticates the original host.
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var address = context.DnsEndPoint;
        var resolved = await Dns.GetHostAddressesAsync(address.Host.TrimEnd('.') + ".", token).ConfigureAwait(false);
        if (address.Port != 443 || resolved.Length == 0 || !resolved.All(IsPublicAddress))
            throw new HttpRequestException("Image host is unavailable.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(resolved, address.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
