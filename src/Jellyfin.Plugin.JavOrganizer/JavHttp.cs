using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Thrown when a scraped image URL must not be fetched: an invalid or
/// non-public URL, a host that resolves to a non-public address, a redirect
/// to such a target, or a connection attempted to a non-public address.
/// Derives from <see cref="HttpRequestException"/> so existing callers still
/// see a request failure; the message never contains the URL or its query.
/// </summary>
public sealed class ImageUrlBlockedException : HttpRequestException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ImageUrlBlockedException"/> class.
    /// </summary>
    /// <param name="message">Safe diagnostic message; never contains the URL or its query.</param>
    public ImageUrlBlockedException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ImageUrlBlockedException"/> class.
    /// </summary>
    /// <param name="message">Safe diagnostic message; never contains the URL or its query.</param>
    /// <param name="inner">The wrapped exception.</param>
    public ImageUrlBlockedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Shared HTTP plumbing for the plugin's outbound requests.
/// </summary>
/// <remarks>
/// <para><see cref="HttpClient"/> instances are deliberately long-lived and reused.
/// Creating one per request (the previous behaviour of the image and metadata
/// providers) leaves sockets in <c>TIME_WAIT</c> and can exhaust the ephemeral
/// port range on a server that fetches covers for a large library.</para>
/// <para>Scraped image URLs are untrusted input. <see cref="GetImageResponse"/>
/// validates the URL (scheme, user info, backslashes, public literal, obvious
/// loopback names), resolves the host and requires every address to be public,
/// follows redirects manually validating every hop before any request is sent
/// to it, and uses a dedicated guarded client whose <c>ConnectCallback</c>
/// re-resolves and re-validates the addresses it opens a socket to (DNS
/// rebinding defence). The page-fetch client <see cref="JavLibrary"/> keeps
/// its existing behaviour.</para>
/// </remarks>
internal static class JavHttp
{
    /// <summary>
    /// Browser-like user agent; the sites reject default client agents.
    /// </summary>
    internal const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    /// <summary>
    /// Maximum number of redirects followed for one image request. A longer
    /// chain fails with an <see cref="HttpRequestException"/>.
    /// </summary>
    internal const int MaxImageRedirects = 5;

    /// <summary>
    /// Maximum buffered decompressed image body. ResponseContentRead buffers
    /// in memory, so a huge or hostile response must fail instead of growing
    /// the server heap without bound.
    /// </summary>
    private const long MaxImageBytes = 32L * 1024 * 1024;

    /// <summary>
    /// The budget for one whole image request chain: preflight DNS, every
    /// redirect hop and buffering the final response body share this deadline.
    /// </summary>
    private static readonly TimeSpan ImageRequestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Accept-encoding gzip/br plus automatic decompression: the sites serve
    /// compressed HTML and images, which cuts bandwidth roughly fourfold.
    /// </summary>
    private static readonly Lazy<HttpClient> GuardedImageClient = new(CreateGuardedImageClient);

    /// <summary>
    /// Test seam: replaces DNS resolution for image validation and for the
    /// guarded client's connect callback. Restored to <c>null</c> by tests;
    /// production always uses <see cref="Dns.GetHostAddressesAsync(string)"/>.
    /// </summary>
    internal static Func<string, CancellationToken, Task<IPAddress[]>>? DnsResolverOverride { get; set; }

    /// <summary>
    /// Test seam: replaces the guarded image <see cref="HttpClient"/> used by
    /// <see cref="GetImageResponse"/>. Restored to <c>null</c> by tests;
    /// production always uses the guarded client with
    /// <c>AllowAutoRedirect=false</c> and the public-address ConnectCallback.
    /// </summary>
    internal static HttpClient? ImageClientOverride { get; set; }

    /// <summary>
    /// Gets the shared client for page and cover-image requests.
    /// </summary>
    /// <remarks>
    /// Accept-encoding gzip/br plus automatic decompression: the sites serve
    /// compressed HTML and images, which cuts bandwidth roughly fourfold.
    /// No Referer is pinned on the client itself — image CDNs validate the
    /// Referer against the image's own host, so it is supplied per request
    /// by <see cref="GetImageResponse"/>. This client fetches pages for the
    /// scrapers only; scraped image URLs never go through it.
    /// </remarks>
    internal static HttpClient JavLibrary { get; } = CreateImageClient();

    /// <summary>
    /// Gets the shared client for FlareSolverr, which needs a longer timeout
    /// than page fetches because it drives a real browser session.
    /// </summary>
    internal static HttpClient FlareSolverr { get; } = new()
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    /// <summary>
    /// Reports whether an exception is, or wraps, an
    /// <see cref="ImageUrlBlockedException"/>. The guarded client's connect
    /// callback throws it inside the handler and <see cref="HttpClient"/> may
    /// wrap handler exceptions, so callers inspect the whole chain.
    /// </summary>
    /// <param name="exception">The exception to inspect.</param>
    /// <returns><c>true</c> when the chain contains an <see cref="ImageUrlBlockedException"/>.</returns>
    internal static bool IsImageUrlBlocked(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ImageUrlBlockedException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a scraped image URL can actually be downloaded. Lazy-loaded
    /// pages often expose a <c>data:</c> pixel placeholder or a
    /// <c>javascript:</c> stub where the real <c>src</c> should be; handing
    /// one of those to Jellyfin makes the image refresh fail with
    /// "The 'data' scheme is not supported" and discards the item's other
    /// image candidates.
    /// </summary>
    /// <remarks>
    /// This synchronous check only covers what can be judged without the
    /// network: absolute HTTP(S) URLs, no embedded credentials, no raw
    /// backslash, no non-public IP literal and no obvious loopback hostname
    /// (<c>localhost</c>, <c>localhost.</c>, <c>*.localhost</c>). Generic
    /// single-label hostnames such as <c>x</c> stay allowed here; DNS
    /// resolution and address validation happen when the image is requested
    /// (<see cref="GetImageResponse"/> and the collections task's preflight).
    /// </remarks>
    /// <param name="url">Candidate image URL.</param>
    /// <returns><c>true</c> for absolute HTTP(S) URLs with a sync-valid public-shaped host.</returns>
    internal static bool IsUsableImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (trimmed.Contains('\\'))
        {
            return false;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && IsAllowedHttpUri(uri);
    }

    /// <summary>
    /// Reports whether an IP address is a public unicast address that a
    /// scraped image URL may point at. Rejected: loopback, RFC 1918 private
    /// ranges, link-local, unspecified/"this network", CGNAT, benchmarking,
    /// documentation, multicast, reserved and broadcast ranges, IPv6 ULA,
    /// link-local and site-local, scoped (zoned) IPv6 addresses and every IPv6
    /// address outside global unicast <c>2000::/3</c> (which also covers NAT64
    /// <c>64:ff9b::/96</c>, IPv4-compatible <c>::/96</c>, <c>::</c> and
    /// <c>::1</c>). IPv4-mapped IPv6 addresses (<c>::ffff:0:0/96</c>) are
    /// judged as the IPv4 address they map to.
    /// </summary>
    /// <param name="address">The address to classify.</param>
    /// <returns><c>true</c> only for a public unicast address.</returns>
    internal static bool IsPublicIpAddress(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsPublicIPv4(address);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return IsPublicIPv6(address);
        }

        return false;
    }

    /// <summary>
    /// Performs the asynchronous public validation of an image URL: the
    /// synchronous rules of <see cref="IsUsableImageUrl"/>, then resolution of
    /// the host with every resolved address required to be public. Used by
    /// the collections task before it persists a remote image URL.
    /// </summary>
    /// <param name="url">Candidate image URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> when the URL is usable and every resolved address is public; <c>false</c> otherwise.</returns>
    internal static async Task<bool> IsPubliclyResolvableImageUrlAsync(string? url, CancellationToken ct)
    {
        try
        {
            await ValidateImageUriAsync(url, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ImageUrlBlockedException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Downloads an image with the headers its CDN expects: a browser user
    /// agent and a Referer matching the image's own host (javbus.com covers
    /// return 403 when the Referer points at a different site). The URL and
    /// every redirect hop are validated before a request is sent to them, the
    /// whole chain — including buffering the response body — shares one
    /// 60-second deadline, and redirects are followed manually (at most
    /// <see cref="MaxImageRedirects"/>). The body is buffered before this
    /// method returns, so callers read it from memory after the deadline CTS
    /// has been disposed.
    /// </summary>
    /// <param name="url">Absolute image URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The final HTTP response containing the image bytes.</returns>
    /// <exception cref="ImageUrlBlockedException">The URL, its host, a redirect hop or the resolved connection address is not public.</exception>
    /// <exception cref="HttpRequestException">Too many redirects or the request timed out.</exception>
    internal static async Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken ct)
    {
        // One 60-second budget for the whole chain: preflight DNS, every hop
        // and buffering the response body (ResponseContentRead below keeps the
        // deadline alive until the body has been read into memory). Caller
        // cancellation is distinguished from this deadline so a timeout
        // surfaces as an ordinary request failure.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ImageRequestTimeout);
        var deadline = timeoutCts.Token;

        try
        {
            var current = await ValidateImageUriAsync(url, deadline).ConfigureAwait(false);
            var client = ImageClientOverride ?? GuardedImageClient.Value;
            var redirects = 0;

            for (;;)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
                request.Headers.TryAddWithoutValidation("Referer", RefererFor(current.AbsoluteUri));

                HttpResponseMessage response;
                try
                {
                    // ResponseContentRead: the response body is buffered inside
                    // SendAsync while the linked deadline token is still alive,
                    // so the 60-second budget covers the entire download, not
                    // just the headers. The returned content is therefore
                    // readable from memory after this method returns and its
                    // timeout CTS is disposed.
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsImageUrlBlocked(ex))
                {
                    // The guarded handler's connect callback refused the target
                    // (DNS rebinding to a non-public address, or a literal it
                    // had to resolve itself).
                    throw new ImageUrlBlockedException("Blocked image request: the connection target is not a public address.", ex);
                }

                var status = (int)response.StatusCode;
                var isRedirect = status is 301 or 302 or 303 or 307 or 308;
                if (!isRedirect)
                {
                    return response;
                }

                // Manual redirect handling: find the Location value (single
                // value), resolve relative locations against the current URI,
                // validate the next hop, and only then send a request to it.
                Uri? location = response.Headers.Location;
                if (location is null)
                {
                    if (!response.Headers.TryGetValues("Location", out var locationValues))
                    {
                        // Redirect status without a Location: hand the response back as-is.
                        return response;
                    }

                    var rawLocation = locationValues.FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(rawLocation))
                    {
                        return response; // an empty Location is as unusable as none
                    }

                    if (rawLocation.Contains('\\'))
                    {
                        response.Dispose();
                        throw new ImageUrlBlockedException("Blocked image redirect: backslashes are not allowed in a redirect location.");
                    }

                    if (!Uri.TryCreate(rawLocation.Trim(), UriKind.RelativeOrAbsolute, out location))
                    {
                        response.Dispose();
                        throw new ImageUrlBlockedException("Blocked image redirect: the Location header is not a valid URL.");
                    }
                }
                else if (location.OriginalString.Contains('\\'))
                {
                    response.Dispose();
                    throw new ImageUrlBlockedException("Blocked image redirect: backslashes are not allowed in a redirect location.");
                }

                Uri next;
                try
                {
                    next = location.IsAbsoluteUri ? location : new Uri(current, location);
                }
                catch (UriFormatException ex)
                {
                    response.Dispose();
                    throw new ImageUrlBlockedException("Blocked image redirect: the Location header is not a valid URL.", ex);
                }

                response.Dispose();

                // Validate the next hop (scheme, user info, literal, loopback
                // name and a full public-DNS check of every resolved address)
                // BEFORE sending any request to it.
                current = await ValidateImageUriAsync(next, deadline).ConfigureAwait(false);

                if (redirects >= MaxImageRedirects)
                {
                    throw new HttpRequestException("Too many redirects while downloading an image.");
                }

                redirects++;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our shared deadline fired (not the caller's token): report a
            // transient request failure so callers keep their normal fallback
            // instead of treating it as cancellation.
            throw new HttpRequestException("Timed out downloading an image.");
        }
    }

    /// <summary>
    /// Derives a Referer the image's own CDN accepts: the site root of the
    /// image host (javbus.com images want a javbus.com Referer, DMM images
    /// a dmm.co.jp one, and so on). Recomputed for every redirect hop from
    /// that hop's own URI, never carried across hosts.
    /// </summary>
    /// <param name="url">Absolute image URL.</param>
    /// <returns>The Referer to send, or the JavLibrary root for unknown hosts.</returns>
    private static string RefererFor(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return $"{uri.Scheme}://{uri.Host}/";
            }
        }
        catch
        {
            // Fall through to the default.
        }

        return "https://www.javlibrary.com/";
    }

    /// <summary>
    /// Validates a raw URL string: non-empty, no raw backslash, absolute
    /// HTTP(S) URI, then the URI rules and the public DNS preflight.
    /// </summary>
    /// <param name="url">Raw URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The validated URI.</returns>
    private static async Task<Uri> ValidateImageUriAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ImageUrlBlockedException("Blocked image URL: the URL is empty.");
        }

        var trimmed = url.Trim();
        if (trimmed.Contains('\\'))
        {
            throw new ImageUrlBlockedException("Blocked image URL: backslashes are not allowed.");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            throw new ImageUrlBlockedException("Blocked image URL: not an absolute HTTP(S) URL.");
        }

        return await ValidateImageUriAsync(uri, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates a URI before a request is sent to it: static rules (scheme,
    /// user info, backslash, non-public literal, loopback name, zone id) and
    /// then DNS resolution requiring at least one address with every address
    /// public. The resolved addresses are pinned by the guarded client's
    /// connect callback, which validates again at connect time.
    /// </summary>
    /// <param name="uri">URI to validate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The validated URI.</returns>
    private static async Task<Uri> ValidateImageUriAsync(Uri uri, CancellationToken ct)
    {
        if (!IsAllowedHttpUri(uri))
        {
            throw new ImageUrlBlockedException("Blocked image URL: the scheme, user info or host is not allowed.");
        }

        var host = GetHostKey(uri);
        if (IPAddress.TryParse(host, out var literal))
        {
            if (!IsPublicIpAddress(literal))
            {
                throw new ImageUrlBlockedException("Blocked image URL: the host is a non-public IP address.");
            }

            return uri;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await ResolveImageHostAsync(host, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ImageUrlBlockedException("Blocked image URL: the host could not be resolved.", ex);
        }

        if (addresses is null || addresses.Length == 0)
        {
            throw new ImageUrlBlockedException("Blocked image URL: the host resolved to no address.");
        }

        foreach (var address in addresses)
        {
            if (address is null || !IsPublicIpAddress(address))
            {
                throw new ImageUrlBlockedException("Blocked image URL: the host resolves to a non-public address.");
            }
        }

        return uri;
    }

    /// <summary>
    /// The synchronous URI rules shared by <see cref="IsUsableImageUrl"/> and
    /// the async validation: absolute HTTP(S) only, no user info, no
    /// backslash, a host whose literal IP is public (or whose name is not an
    /// obvious loopback name) and no IPv6 zone id.
    /// </summary>
    /// <param name="uri">The URI to inspect.</param>
    /// <returns><c>true</c> when the URI passes the static rules.</returns>
    private static bool IsAllowedHttpUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false; // embedded credentials are never legitimate image URLs
        }

        if (uri.OriginalString.Contains('\\'))
        {
            return false;
        }

        var host = GetHostKey(uri);
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (host.Contains('%'))
        {
            return false; // scoped IPv6 literal (zone id), never public
        }

        if (IPAddress.TryParse(host, out var literal))
        {
            return IsPublicIpAddress(literal);
        }

        return !IsLoopbackHostName(host);
    }

    /// <summary>
    /// Extracts the host used for classification and DNS: <see cref="Uri.IdnHost"/>
    /// (unbracketed for IPv6 literals, canonical for numeric IPv4 forms),
    /// with brackets removed and trailing dots stripped.
    /// </summary>
    /// <param name="uri">The URI.</param>
    /// <returns>The host key.</returns>
    private static string GetHostKey(Uri uri)
    {
        var host = string.IsNullOrEmpty(uri.IdnHost) ? uri.DnsSafeHost : uri.IdnHost;
        return host.Trim('[', ']').TrimEnd('.');
    }

    /// <summary>
    /// Reports whether a host is an obvious loopback name: <c>localhost</c>,
    /// <c>localhost.</c> (and any number of trailing dots) or any subdomain
    /// ending in <c>.localhost</c>, case-insensitive.
    /// </summary>
    /// <param name="host">Host key without brackets.</param>
    /// <returns><c>true</c> for obvious loopback names.</returns>
    private static bool IsLoopbackHostName(string host)
    {
        var trimmed = host.TrimEnd('.');
        return trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves an image host: the test override when set, otherwise the
    /// system resolver (with the caller's cancellation token applied).
    /// </summary>
    /// <param name="host">Host key to resolve.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resolved addresses.</returns>
    private static async Task<IPAddress[]> ResolveImageHostAsync(string host, CancellationToken ct)
    {
        var resolver = DnsResolverOverride;
        if (resolver is not null)
        {
            return await resolver(host, ct).ConfigureAwait(false) ?? [];
        }

        return await Dns.GetHostAddressesAsync(host).WaitAsync(ct).ConfigureAwait(false);
    }

    private static bool IsPublicIPv4(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length != 4)
        {
            return false;
        }

        var first = b[0];
        var second = b[1];

        if (first == 0 || first == 10 || first == 127)
        {
            return false; // 0.0.0.0/8 this network, 10.0.0.0/8, 127.0.0.0/8 loopback
        }

        if (first == 100 && second is >= 64 and <= 127)
        {
            return false; // 100.64.0.0/10 CGNAT
        }

        if (first == 169 && second == 254)
        {
            return false; // 169.254.0.0/16 link-local (cloud metadata)
        }

        if (first == 172 && second is >= 16 and <= 31)
        {
            return false; // 172.16.0.0/12
        }

        if (first == 192)
        {
            if (second == 168)
            {
                return false; // 192.168.0.0/16
            }

            if (second == 0 && (b[2] == 0 || b[2] == 2))
            {
                return false; // 192.0.0.0/24 IETF protocol assignments, 192.0.2.0/24 documentation
            }

            if (second == 88 && b[2] == 99)
            {
                return false; // 192.88.99.0/24 deprecated 6to4 relay anycast
            }
        }

        if (first == 198 && (second == 18 || second == 19))
        {
            return false; // 198.18.0.0/15 benchmarking
        }

        if (first == 198 && second == 51 && b[2] == 100)
        {
            return false; // 198.51.100.0/24 documentation
        }

        if (first == 203 && second == 0 && b[2] == 113)
        {
            return false; // 203.0.113.0/24 documentation
        }

        if (first >= 224)
        {
            return false; // 224.0.0.0/4 multicast, 240.0.0.0/4 reserved, 255.255.255.255 broadcast
        }

        return true;
    }

    private static bool IsPublicIPv6(IPAddress address)
    {
        if (address.ScopeId != 0)
        {
            return false; // scoped / zoned IPv6 addresses are never public targets
        }

        var b = address.GetAddressBytes();
        if (b.Length != 16)
        {
            return false;
        }

        // Only global unicast (2000::/3). This rejects unspecified ::, loopback
        // ::1, IPv4-compatible ::/96, NAT64 64:ff9b::/96 and 64:ff9b:1::/48,
        // ULA fc00::/7, link-local fe80::/10, site-local fec0::/10, multicast
        // ff00::/8 and every other non-global range.
        if ((b[0] & 0xE0) != 0x20)
        {
            return false;
        }

        if (b[0] == 0x20 && b[1] == 0x01)
        {
            if ((b[2] == 0x0D && b[3] == 0xB8)   // 2001:db8::/32 documentation
                || (b[2] == 0x00 && b[3] == 0x00) // 2001::/32 Teredo
                || (b[2] == 0x00 && b[3] == 0x02 && b[4] == 0x00 && b[5] == 0x00) // 2001:2::/48 benchmarking
                || (b[2] == 0x00 && (b[3] & 0xF0) == 0x10)   // 2001:10::/28 ORCHID
                || (b[2] == 0x00 && (b[3] & 0xF0) == 0x20))  // 2001:20::/28 ORCHIDv2
            {
                return false;
            }
        }

        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return false; // 2002::/16 6to4 (deprecated; may embed a private IPv4 address)
        }

        if (b[0] == 0x3F && b[1] == 0xFF && (b[2] & 0xF0) == 0x00)
        {
            return false; // 3fff::/20 documentation
        }

        return true;
    }

    private static HttpClient CreateImageClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = MaxImageBytes,
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    private static HttpClient CreateGuardedImageClient()
    {
        var handler = new SocketsHttpHandler
        {
            // Redirects are followed manually by GetImageResponse so that every
            // hop is validated before a request goes to it.
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            // A proxy would make ConnectCallback see the proxy endpoint rather
            // than the target, bypassing the address validation.
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            // Bound how long one validated connection is reused, so a DNS
            // answer that was public at validation time cannot pin that
            // address for the lifetime of the client.
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = ConnectToPublicAddressAsync,
        };

        var client = new HttpClient(handler)
        {
            // The 60-second budget is applied by GetImageResponse across the
            // whole chain through a linked CTS; there is no per-hop timeout.
            Timeout = Timeout.InfiniteTimeSpan,
            // ResponseContentRead buffers the decompressed body in memory.
            // Keep a hostile/huge URL from exhausting the server heap.
            MaxResponseContentBufferSize = MaxImageBytes,
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    /// <summary>
    /// Opens a connection for the guarded image client. The target host is
    /// resolved (or parsed as an IP literal) at connect time, every address
    /// must be public, and the socket is opened to one of those validated
    /// addresses. The Host header and TLS SNI stay the URL's hostname; only
    /// the socket endpoint is the validated IP. Throws
    /// <see cref="ImageUrlBlockedException"/> for a non-public target (the
    /// exception may be wrapped by HttpClient).
    /// </summary>
    /// <param name="context">Connection context (host and port).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The connected stream.</returns>
    private static async ValueTask<Stream> ConnectToPublicAddressAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']').TrimEnd('.');
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await ResolveImageHostAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new HttpRequestException("The image host could not be resolved.", ex);
            }
        }

        if (addresses.Length == 0)
        {
            throw new HttpRequestException("The image host resolved to no address.");
        }

        // Validate every address before opening any socket: a host that
        // resolves to a mix of public and private addresses is refused.
        foreach (var address in addresses)
        {
            if (!IsPublicIpAddress(address))
            {
                throw new ImageUrlBlockedException("Blocked image connection: the host resolves to a non-public address.");
            }
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.NoDelay = true;
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }

        throw new HttpRequestException("Could not connect to any public image address.", lastError);
    }
}
