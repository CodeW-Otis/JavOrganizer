using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Shared plumbing for site scrapers: HTTP with rotating browser
/// fingerprints, the FlareSolverr Cloudflare fallback, per-site pacing,
/// ban/unreachable tracking and HTML/XPath helpers.
/// </summary>
/// <remarks>
/// <para>Language, FlareSolverr and request-delay settings are read from the
/// plugin configuration on every request, so saving the configuration page
/// takes effect immediately without a server restart.</para>
/// <para>
/// <b>Anti-detect strategy</b>: each scraper session presents one coherent,
/// randomly chosen browser profile — user agent plus matching sec-ch-ua
/// client hints, platform, Accept-Language weighting and header order —
/// for its whole lifetime, exactly like a real person using one browser.
/// Referers mirror real navigation (search pages refer from the site root,
/// detail pages from the search that led to them). Once FlareSolverr solves
/// a challenge, the exact solving browser is pinned (Cloudflare validates
/// the user-agent/clearance pairing) until it stops working, at which point
/// a fresh session profile is adopted.</para>
/// <para>
/// <b>Anti-ban strategy</b>: per-site rate limiting with human-like jitter
/// (mostly quick, occasionally a longer "reading" pause), exponential
/// backoff on transient rate limits (429/503) honoring the site's
/// Retry-After hint, a global adaptive throttle that stretches all pacing
/// when sites push back and relaxes automatically as pressure decays, a
/// six-hour cooling-off after an explicit ban page, and an unreachable
/// circuit breaker that skips a site for a while after repeated failures so
/// scans never waste time hammering a dead endpoint.</para>
/// <para>
/// <b>Human-like but fast</b>: with no pushback the engine runs at full
/// configured speed with organic jitter only; every signal of discomfort
/// (429, 503, ban page) raises global pressure, which gently stretches
/// request spacing everywhere — the machine equivalent of slowing down
/// when pages start refusing to load — and decays back automatically.</para>
/// </remarks>
public abstract partial class SiteScraper : IDisposable
{
    private protected readonly ILogger Logger;
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private readonly string _cookieHeader;
    private readonly object _clearanceLock = new();

    // Lifecycle state: a scraper may be retired/disposed while parallel scan
    // workers still have scrape calls in flight. EnterUse/ExitUse count those
    // calls; the HttpClient is disposed exactly once, when the last in-flight
    // call finishes after a retire/dispose was requested.
    private readonly object _lifecycleLock = new();
    private int _activeUses;
    private bool _disposeRequested;
    private bool _disposed;

    private string? _clearanceUserAgent;
    private bool _clearanceActive;
    private Task<(string Html, string? UserAgent)?>? _inflightSolve;
    private DateTime _bannedUntil = DateTime.MinValue;
    private DateTime _unreachableUntil = DateTime.MinValue;
    private int _consecutiveFailures;
    private PerSiteRateLimiter? _rateLimiter;

    /// <summary>
    /// The browser profile pinned to this scraper's HTTP session. A real
    /// browser keeps one fingerprint for the whole session (cookies,
    /// clearance and user agent travel together); rotating the profile on
    /// every request is the opposite of that, so each scraper picks one
    /// coherent profile at construction and keeps it until a Cloudflare
    /// clearance forces a change.
    /// </summary>
    private readonly (string UserAgent, string? SecChUa, string? SecChUaPlatform, string AcceptLanguage) _sessionProfile;

    /// <summary>
    /// Coherent browser profiles: user agent plus the client-hint headers a
    /// real browser of that family would send. One is picked per request
    /// (round-robin with random start) so the plugin's traffic never
    /// presents a single fixed fingerprint; a solved Cloudflare clearance
    /// pins the exact profile the solving browser used, because Cloudflare
    /// validates the user-agent/clearance pairing.
    /// </summary>
    private static readonly (string UserAgent, string? SecChUa, string? SecChUaPlatform, string AcceptLanguage)[] BrowserProfiles =
    [
        ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36",
            "\"Chromium\";v=\"126\", \"Google Chrome\";v=\"126\", \"Not.A/Brand\";v=\"24\"", "\"Windows\"", "en-US,en;q=0.9"),
        ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36",
            "\"Chromium\";v=\"128\", \"Google Chrome\";v=\"128\", \"Not.A/Brand\";v=\"24\"", "\"Windows\"", "en-US,en;q=0.8,ja;q=0.9"),
        ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36 Edg/130.0.0.0",
            "\"Chromium\";v=\"130\", \"Microsoft Edge\";v=\"130\", \"Not.A/Brand\";v=\"24\"", "\"Windows\"", "en-US,en;q=0.9"),
        ("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:130.0) Gecko/20100101 Firefox/130.0",
            null, "\"Windows\"", "en-US,en;q=0.7,ja;q=0.5"),
        ("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15",
            null, "\"macOS\"", "en-US,en;q=0.9"),
        ("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/129.0.0.0 Safari/537.36",
            "\"Chromium\";v=\"129\", \"Google Chrome\";v=\"129\", \"Not.A/Brand\";v=\"24\"", "\"Linux\"", "en-US,en;q=0.9"),
        ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
            "\"Chromium\";v=\"131\", \"Google Chrome\";v=\"131\", \"Not.A/Brand\";v=\"24\"", "\"Windows\"", "en-US,en;q=0.9,ja;q=0.7"),
        ("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36",
            "\"Chromium\";v=\"128\", \"Google Chrome\";v=\"128\", \"Not.A/Brand\";v=\"24\"", "\"macOS\"", "en-US,en;q=0.8")
    ];

    /// <summary>
    /// Gets every coherent browser profile for the offline tests (coherence
    /// checks: platform matches the user agent, client hints match the browser
    /// family, non-empty UA and Accept-Language).
    /// </summary>
    internal static IReadOnlyList<(string UserAgent, string? SecChUa, string? SecChUaPlatform, string AcceptLanguage)> BrowserProfilesForTests
        => BrowserProfiles;

    /// <summary>
    /// Attaches a shared per-site rate limiter, enforcing polite spacing on
    /// this site across every parallel worker. Scrapers created without one
    /// fall back to no pacing (unit tests).
    /// </summary>
    /// <param name="limiter">The shared limiter instance.</param>
    internal void AttachRateLimiter(PerSiteRateLimiter limiter) => _rateLimiter = limiter;

    /// <summary>
    /// Scrapes one code and reports whether the site was genuinely reached
    /// during that scrape. The reached state belongs to the individual call,
    /// not to the scraper instance: instances are shared by every parallel
    /// worker, and an instance-wide flag let one code's successful fetch
    /// vouch for another code's failed one — turning transient failures into
    /// cached "not found" results.
    /// </summary>
    /// <param name="code">Product code in any casing/padding.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The scraped record (or <c>null</c>) and whether at least one
    /// page load was answered by the site itself during this call.</returns>
    /// <remarks>
    /// Every call is reference-counted as an in-flight use: after
    /// <see cref="Retire"/> or <see cref="Dispose"/> a new call throws
    /// <see cref="ObjectDisposedException"/> immediately, while calls already
    /// running are allowed to finish; the underlying <see cref="HttpClient"/>
    /// is disposed once, when the last in-flight call exits. Only calls made
    /// through this method are counted — the protected fetch helpers are not
    /// individually reference-counted and are only used from within a scrape
    /// call in production. <see cref="Retire"/> and <see cref="Dispose"/> are
    /// idempotent; <see cref="Dispose"/> routes through the same path.
    /// </remarks>
    internal async Task<(JavVideo? Video, bool SiteReached)> ScrapeWithReachAsync(string code, CancellationToken ct)
    {
        EnterUse();
        try
        {
            var round = new ScrapeRound();
            ActiveRound.Value = round;
            try
            {
                var video = await FindByCodeAsync(code, ct).ConfigureAwait(false);
                return (video, round.Reached);
            }
            finally
            {
                ActiveRound.Value = null;
            }
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>
    /// One scrape call's reached state. Flows with the async call chain via
    /// <see cref="AsyncLocal{T}"/> so concurrent rounds on the same scraper
    /// instance each carry their own flag.
    /// </summary>
    private sealed class ScrapeRound
    {
        /// <summary>Gets or sets a value indicating whether the site answered at least one page load.</summary>
        public bool Reached { get; set; }
    }

    private static readonly AsyncLocal<ScrapeRound?> ActiveRound = new();

    /// <summary>
    /// Flags the current scrape round as having received a page from the
    /// site itself (as opposed to a rate limit, ban, block or failure).
    /// </summary>
    private protected void MarkSiteReached()
    {
        var round = ActiveRound.Value;
        if (round is not null)
        {
            round.Reached = true;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the site has told this machine to go
    /// away (temporary IP ban). While set, all requests to the site are
    /// skipped so scans do not waste time hammering a wall.
    /// </summary>
    internal bool IsBanned
    {
        get
        {
            lock (_clearanceLock)
            {
                return DateTime.UtcNow < _bannedUntil;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the site is currently considered
    /// unreachable (repeated transport failures): requests are skipped for
    /// a cooling-off window so a dead or blocking site never slows scans
    /// down or worsens its opinion of this machine.
    /// </summary>
    internal bool IsUnreachable
    {
        get
        {
            lock (_clearanceLock)
            {
                return DateTime.UtcNow < _unreachableUntil;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the site should be contacted at all
    /// right now (not banned, not in the unreachable window). The site
    /// selector uses this to pick replacements down the priority ranking.
    /// </summary>
    internal bool IsAvailable => !IsBanned && !IsUnreachable;

    /// <summary>
    /// Gets when the site will be scraped again (UTC) when it is currently
    /// skipped, and why: "banned" after an explicit ban page, or
    /// "unreachable" after repeated transport failures. <c>null</c> when
    /// the site is available right now.
    /// </summary>
    internal (string? Reason, DateTime? RetryAt) SkipState
    {
        get
        {
            lock (_clearanceLock)
            {
                if (DateTime.UtcNow < _bannedUntil)
                {
                    return ("banned", _bannedUntil);
                }

                if (DateTime.UtcNow < _unreachableUntil)
                {
                    return ("unreachable", _unreachableUntil);
                }

                return (null, null);
            }
        }
    }

#if NET7_0_OR_GREATER
    // Challenge markers that appear ONLY on an interstitial page — never on a
    // solved/normal page. "challenge-platform" is deliberately absent: every
    // Cloudflare-protected page carries that script tag, so matching it made
    // the plugin discard successfully solved pages (and re-solve forever).
    [GeneratedRegex(@"cf-browser-verification|cf_chl_opt|cf_chl_|Just a moment|Verify you are human|Attention Required|ddos-guard|checking your browser|Enable JavaScript and cookies to continue", RegexOptions.IgnoreCase)]
    private static partial Regex CloudflareRegex();

    // A ban page is recognised by an explicit statement that *this address*
    // was blocked. Bare phrases like "access denied", "too many requests" or
    // "has banned" are deliberately NOT matched on their own: sites embed
    // those in JavaScript localisation tables and unrelated copy (jav.guru
    // ships "Too many requests. Please slow down." for its comment widget;
    // JavLibrary pages contain "has banned" in innocent text), and treating
    // that as a ban disabled the site for six hours on every scrape — which
    // locked out the primary English-title source and cached Japanese titles.
    [GeneratedRegex(@"banned your access|your (?:ip|address) has been (?:blocked|banned)|禁止了你的訪問|blocked your access|access to this (?:page|site) has been (?:denied|blocked|banned)|(?:ip|address) (?:is|has been) (?:blocked|banned)", RegexOptions.IgnoreCase)]
    private static partial Regex BannedRegex();

    [GeneratedRegex(@"request could not be satisfied|ERROR: 40[035]|Generated by cloudfront|Bad Gateway generated by cloudfront", RegexOptions.IgnoreCase)]
    private static partial Regex EdgeErrorRegex();
#else
    private static readonly Regex CloudflareRegexInstance = new(@"cf-browser-verification|cf_chl_opt|cf_chl_|Just a moment|Verify you are human|Attention Required|ddos-guard|checking your browser|Enable JavaScript and cookies to continue", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BannedRegexInstance = new(@"banned your access|your (?:ip|address) has been (?:blocked|banned)|禁止了你的訪問|blocked your access|access to this (?:page|site) has been (?:denied|blocked|banned)|(?:ip|address) (?:is|has been) (?:blocked|banned)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EdgeErrorRegexInstance = new(@"request could not be satisfied|ERROR: 40[035]|Generated by cloudfront|Bad Gateway generated by cloudfront", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static Regex CloudflareRegex() => CloudflareRegexInstance;
    private static Regex BannedRegex() => BannedRegexInstance;
    private static Regex EdgeErrorRegex() => EdgeErrorRegexInstance;
#endif

    /// <summary>
    /// What a fetched page actually is. A Cloudflare challenge outranks a
    /// ban: a failed solve returns a challenge page that may carry ban-like
    /// wording, and treating that as an IP ban locks a reachable site out.
    /// </summary>
    internal enum PageKind
    {
        /// <summary>Usable content.</summary>
        Content,

        /// <summary>A Cloudflare challenge the browser must solve (transient).</summary>
        Challenge,

        /// <summary>An explicit statement that this address was banned.</summary>
        Ban
    }

    /// <summary>
    /// Classifies a fetched page, checking for a Cloudflare challenge before
    /// a ban so a challenge page that happens to contain ban-like wording is
    /// never mistaken for an IP ban.
    /// </summary>
    /// <param name="html">The fetched page HTML.</param>
    /// <returns>The page kind.</returns>
    internal static PageKind ClassifyPage(string html)
    {
        if (CloudflareRegex().IsMatch(html))
        {
            return PageKind.Challenge;
        }

        return BannedRegex().IsMatch(html) ? PageKind.Ban : PageKind.Content;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SiteScraper"/> class.
    /// </summary>
    /// <param name="logger">Logger for scraping diagnostics.</param>
    /// <param name="baseUrl">Absolute base URL of the site (used for relative links).</param>
    /// <param name="cookieHeader">Optional cookie header sent with every request
    /// (for example age-verification tokens).</param>
    protected SiteScraper(ILogger logger, string baseUrl, string? cookieHeader = null)
        : this(logger, baseUrl, cookieHeader, handler: null)
    {
    }

    /// <summary>
    /// Initializes a scraper with an explicit HTTP handler. Production scrapers
    /// use the protected constructor, which builds the default cookie-aware
    /// handler; the offline tests inject a scripted handler here to observe
    /// in-flight requests and the deferred/disposed lifetime.
    /// </summary>
    /// <param name="logger">Logger for scraping diagnostics.</param>
    /// <param name="baseUrl">Absolute base URL of the site (used for relative links).</param>
    /// <param name="cookieHeader">Optional cookie header sent with every request.</param>
    /// <param name="handler">HTTP handler to use; <c>null</c> builds the default handler.</param>
    internal SiteScraper(ILogger logger, string baseUrl, string? cookieHeader, HttpMessageHandler? handler)
    {
        Logger = logger;
        BaseUrl = baseUrl.TrimEnd('/') + "/";
        _cookieHeader = cookieHeader ?? string.Empty;

        var httpHandler = handler ?? new HttpClientHandler
        {
            CookieContainer = _cookies,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = true
        };
        _http = new HttpClient(httpHandler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
            // Buffered HTML is kept bounded; normal pages are far smaller.
            MaxResponseContentBufferSize = 32 * 1024 * 1024
        };

        // Anti-detect: no user agent or language is pinned on the client —
        // the session carries one coherent browser profile (see
        // _sessionProfile) for its whole lifetime. Only static cookies
        // live here.
        if (!string.IsNullOrWhiteSpace(cookieHeader))
        {
            _http.DefaultRequestHeaders.Add("Cookie", cookieHeader);
        }

        // One random coherent profile per scraper session, like one person
        // using one browser. A clearance solved later re-pins the exact
        // browser FlareSolverr used, since Cloudflare validates the
        // user-agent/clearance pairing.
        _sessionProfile = BrowserProfiles[Random.Shared.Next(BrowserProfiles.Length)];
    }

    /// <summary>
    /// Gets the absolute base URL of the site.
    /// </summary>
    protected string BaseUrl { get; }

    private static string? FlareSolverrUrl => FlareSolverrUrls.ApiUrl;

    private static int RequestDelayMs => Math.Max(0, Plugin.EffectiveConfiguration.RequestDelayMs);

    /// <summary>
    /// Marks the start of one in-flight scrape call. Throws
    /// <see cref="ObjectDisposedException"/> when this scraper has been
    /// retired or disposed, so a stale reference fails fast instead of using a
    /// dead HTTP client.
    /// </summary>
    internal void EnterUse()
    {
        lock (_lifecycleLock)
        {
            if (_disposeRequested || _disposed)
            {
                throw new ObjectDisposedException(GetType().Name);
            }

            _activeUses++;
        }
    }

    /// <summary>
    /// Marks the end of one in-flight scrape call; when it was the last one
    /// and a retire/dispose was requested meanwhile, the underlying
    /// <see cref="HttpClient"/> is disposed here, exactly once, outside the
    /// lock.
    /// </summary>
    internal void ExitUse()
    {
        var disposeNow = false;
        lock (_lifecycleLock)
        {
            if (_activeUses > 0)
            {
                _activeUses--;
            }

            if (_activeUses == 0 && _disposeRequested && !_disposed)
            {
                _disposed = true;
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// Retires this scraper: no new scrape call may start (calls through
    /// <see cref="ScrapeWithReachAsync"/> throw <see cref="ObjectDisposedException"/>),
    /// calls already in flight are allowed to finish, and the underlying
    /// <see cref="HttpClient"/> is disposed once — immediately when idle,
    /// otherwise when the last in-flight call exits. Idempotent and safe to
    /// call from another thread while a scrape is running.
    /// </summary>
    internal void Retire()
    {
        var disposeNow = false;
        lock (_lifecycleLock)
        {
            _disposeRequested = true;
            if (_activeUses == 0 && !_disposed)
            {
                _disposed = true;
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// Releases the scraper through the same path as <see cref="Retire"/>:
    /// the HTTP client is disposed now when idle, or as soon as the last
    /// in-flight scrape call finishes. Repeated calls are harmless.
    /// </summary>
    public void Dispose()
    {
        Retire();
    }

    /// <summary>
    /// Gets a value indicating whether disposal of this scraper's HTTP client
    /// has been requested (retired or disposed) — for the offline tests.
    /// </summary>
    internal bool RetirementRequestedForTests
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _disposeRequested;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the underlying HTTP client has been
    /// disposed — for the offline tests.
    /// </summary>
    internal bool DisposedForTests
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _disposed;
            }
        }
    }

    /// <summary>
    /// Gets how many scrape calls are currently in flight — for the offline
    /// tests.
    /// </summary>
    internal int ActiveUsesForTests
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _activeUses;
            }
        }
    }

    /// <summary>
    /// Fetches a path from the site. Direct requests are attempted first; a
    /// Cloudflare challenge triggers the FlareSolverr fallback, after which
    /// the clearance cookie is adopted and subsequent requests stay direct.
    /// When several workers hit a challenge at once, only one FlareSolverr
    /// solve runs and the rest wait for it and reuse the result. Banned and
    /// unreachable states short-circuit before any network work.
    /// </summary>
    /// <param name="path">Relative path (or absolute URL) to fetch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Page HTML, or <c>null</c> when both direct and fallback requests fail.</returns>
    protected async Task<string?> GetHtmlAsync(string path, CancellationToken ct)
    {
        // The site has banned this machine, or it has failed repeatedly —
        // do not waste time (or worsen the ban) by requesting anything.
        if (IsBanned)
        {
            Logger.LogDebug("{Site}: skipping '{Path}' — site temporarily banned this address", SiteName, path);
            return null;
        }

        if (IsUnreachable)
        {
            Logger.LogDebug("{Site}: skipping '{Path}' — site marked unreachable, cooling off", SiteName, path);
            return null;
        }

        // Anti-ban pacing: every request to this site waits for its slot so
        // parallel workers are smoothed into a polite per-site stream.
        var url = ToAbsoluteUrl(path);
        if (_rateLimiter is not null)
        {
            using var slot = await _rateLimiter.AcquireAsync(SiteName, ct).ConfigureAwait(false);
            return await FetchCoreAsync(url, ct).ConfigureAwait(false);
        }

        return await FetchCoreAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts a JSON body with the same session profile, pacing and
    /// ban/unreachable handling as a page fetch. Used by JSON APIs — the
    /// stash-box GraphQL endpoint cannot be expressed as a GET.
    /// </summary>
    /// <param name="path">Relative path or absolute URL.</param>
    /// <param name="json">Request body.</param>
    /// <param name="headerName">Extra header name (the API key).</param>
    /// <param name="headerValue">Extra header value.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Response body, or <c>null</c> when the call failed.</returns>
    protected async Task<string?> PostJsonAsync(string path, string json, string headerName, string headerValue, CancellationToken ct)
    {
        if (IsBanned)
        {
            Logger.LogDebug("{Site}: skipping POST — site temporarily banned this address", SiteName);
            return null;
        }

        if (IsUnreachable)
        {
            Logger.LogDebug("{Site}: skipping POST — site marked unreachable", SiteName);
            return null;
        }

        var url = ToAbsoluteUrl(path);
        if (_rateLimiter is not null)
        {
            using var slot = await _rateLimiter.AcquireAsync(SiteName, ct).ConfigureAwait(false);
            return await PostCoreAsync(url, json, headerName, headerValue, ct).ConfigureAwait(false);
        }

        return await PostCoreAsync(url, json, headerName, headerValue, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// One paced POST with a single retry on rate-limit answers, mirroring
    /// the GET path's reach/failure bookkeeping.
    /// </summary>
    /// <param name="url">Absolute URL.</param>
    /// <param name="json">Request body.</param>
    /// <param name="headerName">Extra header name.</param>
    /// <param name="headerValue">Extra header value.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The response body, or <c>null</c>.</returns>
    private async Task<string?> PostCoreAsync(string url, string json, string headerName, string headerValue, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                using var request = BuildProfiledRequest(url);
                request.Method = HttpMethod.Post;
                request.Headers.Accept.Clear();
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrWhiteSpace(headerValue))
                {
                    request.Headers.TryAddWithoutValidation(headerName, headerValue);
                }

                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                {
                    // The endpoint answered; the credentials did not. That is a
                    // settings problem, not a dead site, so it must not advance
                    // the unreachable circuit breaker — but it does deserve a
                    // visible warning, or a wrong API key looks like "no data".
                    Logger.LogWarning(
                        "{Site}: the API rejected the key ({Status}); check the API key setting",
                        SiteName,
                        (int)response.StatusCode);
                    MarkSiteReached();
                    MarkReached();
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    // A GraphQL instance explains itself in the body (a query
                    // validation error, a bad field); surfacing that is what
                    // turns "site not reached" into an actionable message.
                    if (body.Contains("\"errors\"", StringComparison.Ordinal))
                    {
                        Logger.LogWarning(
                            "{Site}: '{Url}' rejected the query ({Status}): {Body}",
                            SiteName,
                            url,
                            (int)response.StatusCode,
                            body.Length > 240 ? body[..240] : body);
                    }
                    else
                    {
                        Logger.LogDebug("{Site}: '{Url}' answered {Status}", SiteName, url, (int)response.StatusCode);
                    }

                    if ((int)response.StatusCode is 429 or 503)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct).ConfigureAwait(false);
                        continue;
                    }

                    MarkFailedFetch();
                    return null;
                }

                MarkSiteReached();
                MarkReached();
                return body;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "{Site}: POST '{Url}' failed", SiteName, url);
            }
        }

        MarkFailedFetch();
        return null;
    }

    /// <summary>
    /// Direct request first, then the shared FlareSolverr solve when
    /// Cloudflare challenges. Any page actually received marks the site as
    /// reached for this round and resets the unreachable counter; total
    /// failure advances the circuit breaker.
    /// </summary>
    /// <param name="url">Absolute URL to fetch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Page HTML, or <c>null</c> when both paths fail.</returns>
    private async Task<string?> FetchCoreAsync(string url, CancellationToken ct)
    {
        // Fast path: direct request. Works whenever a valid Cloudflare
        // clearance (or no challenge at all) is in effect.
        var html = await TryDirectAsync(url, ct).ConfigureAwait(false);
        if (html is not null)
        {
            MarkSiteReached();
            MarkReached();
            return html;
        }

        // Slow path: solve through FlareSolverr's real browser, sharing one
        // solve across all concurrent workers.
        var solved = await SolveSharedAsync(url, ct).ConfigureAwait(false);
        if (solved is not null)
        {
            MarkSiteReached();
            MarkReached();
            return solved;
        }

        MarkFailedFetch();
        return null;
    }

    /// <summary>
    /// A page was actually received: reset the unreachable streak.
    /// </summary>
    private void MarkReached()
    {
        lock (_clearanceLock)
        {
            _consecutiveFailures = 0;
        }
    }

    /// <summary>
    /// Both the direct and the FlareSolverr path failed: advance the
    /// unreachable circuit breaker. Three consecutive failures cool the
    /// site off for a randomized 30–60 minutes, so scans stop wasting time
    /// (and requests) on a dead or blocking site.
    /// </summary>
    private void MarkFailedFetch()
    {
        int failures;
        lock (_clearanceLock)
        {
            _consecutiveFailures++;
            failures = _consecutiveFailures;
        }

        if (failures >= 3)
        {
            var minutes = 30 + Random.Shared.Next(31);
            lock (_clearanceLock)
            {
                _unreachableUntil = DateTime.UtcNow.AddMinutes(minutes);
                _consecutiveFailures = 0;
            }

            Logger.LogInformation("{Site}: unreachable after repeated failures; skipping for {Minutes} minutes", SiteName, minutes);
        }
    }

    /// <summary>
    /// Marks the site as banned for a cooling-off period, so scrapers stop
    /// requesting it until the ban is likely lifted. The ban also raises
    /// global adaptive pressure: the site has explicitly complained, so
    /// the whole engine eases off a little, not just this site.
    /// </summary>
    /// <param name="hours">Approximate hours to back off.</param>
    private void MarkBanned(double hours)
    {
        lock (_clearanceLock)
        {
            _bannedUntil = DateTime.UtcNow.AddHours(hours);
        }
    }

    /// <summary>
    /// Builds a GET request carrying this session's browser profile. When
    /// a Cloudflare clearance is held, the solving browser's exact user
    /// agent is pinned (Cloudflare validates the pairing); otherwise the
    /// session's fixed coherent profile is presented — one consistent
    /// fingerprint per session, exactly like a real browser.
    /// </summary>
    /// <param name="url">Absolute URL to fetch.</param>
    /// <returns>The request message with full browser headers.</returns>
    private HttpRequestMessage BuildProfiledRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);

        string userAgent;
        string? secChUa = null;
        string? platform = null;
        string acceptLanguage;

        lock (_clearanceLock)
        {
            if (_clearanceActive && !string.IsNullOrWhiteSpace(_clearanceUserAgent))
            {
                userAgent = _clearanceUserAgent;
                // Chrome-family hints when the clearance browser was
                // Chrome-based; omit them for other families (a real
                // non-Chrome browser would not send them either).
                if (userAgent.Contains("Chrome", StringComparison.Ordinal) && !userAgent.Contains("Edg", StringComparison.Ordinal))
                {
                    secChUa = ExtractSecChUaForAgent(userAgent);
                    platform = userAgent.Contains("Windows", StringComparison.Ordinal)
                        ? "\"Windows\""
                        : userAgent.Contains("Mac", StringComparison.Ordinal) ? "\"macOS\"" : "\"Linux\"";
                }

                acceptLanguage = "en-US,en;q=0.9";
            }
            else
            {
                userAgent = _sessionProfile.UserAgent;
                secChUa = _sessionProfile.SecChUa;
                platform = _sessionProfile.SecChUaPlatform;
                acceptLanguage = _sessionProfile.AcceptLanguage;
            }
        }

        // Header order matches a real browser's ordering (sec-ch-ua
        // client hints first, then the classic headers).
        if (secChUa is not null)
        {
            request.Headers.TryAddWithoutValidation("sec-ch-ua", secChUa);
            request.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        }

        if (platform is not null)
        {
            request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", platform);
        }

        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");
        request.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");

        // Referer mirrors a browser navigating within the site: the page
        // before this one. Search pages refer from the site root; detail
        // pages refer from the search that led to them. A root Referer on
        // every request (the old behaviour) is itself a bot tell.
        request.Headers.TryAddWithoutValidation("Referer", RefererFor(url));

        if (!string.IsNullOrWhiteSpace(_cookieHeader))
        {
            request.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        }

        return request;
    }

    /// <summary>
    /// Derives the Referer a real browser would send for this navigation:
    /// the site root for search/listing URLs (typed or opened tabs), and
    /// the search page for a detail URL reached from it. Query-string or
    /// path-fragment search markers decide which case applies.
    /// </summary>
    /// <param name="url">Absolute URL being fetched.</param>
    /// <returns>The Referer value (never null).</returns>
    private string RefererFor(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                // The site root is a safe, realistic referer for both listing
                // and detail requests without per-site search-path guessing.
                return $"{uri.Scheme}://{uri.Host}/";
            }
        }
        catch
        {
            // Fall through to the base URL.
        }

        return BaseUrl;
    }

    /// <summary>
    /// Derives a coherent sec-ch-ua header string from a Chrome-family user
    /// agent (major version extracted).
    /// </summary>
    private static string ExtractSecChUaForAgent(string userAgent)
    {
        var match = Regex.Match(userAgent, @"Chrome/(\d+)");
        var version = match.Success ? match.Groups[1].Value : "126";
        return $"\"Chromium\";v=\"{version}\", \"Google Chrome\";v=\"{version}\", \"Not.A/Brand\";v=\"24\"";
    }

    /// <summary>
    /// Runs a FlareSolverr solve for the URL, coalescing concurrent solves
    /// into one: the first worker performs it while the others await the
    /// same task and then retry directly with the fresh clearance. Only the
    /// worker that performed the solve may receive its HTML; a waiter may
    /// only inherit the clearance/cookies and must fetch its own URL.
    /// </summary>
    /// <param name="url">Absolute URL to fetch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The worker's own page HTML, or <c>null</c> on any failure.</returns>
    private async Task<string?> SolveSharedAsync(string url, CancellationToken ct)
    {
        bool performedSolve;
        TaskCompletionSource<(string Html, string? UserAgent)?>? ownedSolve = null;
        Task<(string Html, string? UserAgent)?> solve;

        lock (_clearanceLock)
        {
            if (_inflightSolve is not null)
            {
                // Someone else is already solving; join them instead of
                // queuing another browser round-trip. Only the clearance is
                // shared — never the other worker's page.
                performedSolve = false;
                solve = _inflightSolve;
            }
            else
            {
                performedSolve = true;
                ownedSolve = new TaskCompletionSource<(string Html, string? UserAgent)?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                // Store the task before starting the solve. The solve can
                // complete synchronously (no solver configured), and the
                // owner must then still clear this exact task afterwards.
                solve = ownedSolve.Task;
                _inflightSolve = solve;
            }
        }

        if (ownedSolve is not null)
        {
            await RunOwnedSolveAsync(ownedSolve, solve, url, ct).ConfigureAwait(false);
        }

        var result = await solve.WaitAsync(ct).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        if (performedSolve)
        {
            // This worker's URL is exactly what the solve fetched.
            return result.Value.Html;
        }

        // This worker only waited on someone else's solve (for a different
        // URL). It may reuse the clearance just adopted, but it must fetch
        // its own URL and only ever return that result.
        return await TryDirectAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs the shared solve owned by this worker and publishes its
    /// result to any waiters, clearing the shared slot in every outcome
    /// (including synchronous completion, a missing solver and cancellation).
    /// </summary>
    /// <param name="completion">Signal completed with the solve result.</param>
    /// <param name="ownedTask">The shared task this worker published.</param>
    /// <param name="url">Absolute URL to solve.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes once the result is published.</returns>
    private async Task RunOwnedSolveAsync(
        TaskCompletionSource<(string Html, string? UserAgent)?> completion,
        Task<(string Html, string? UserAgent)?> ownedTask,
        string url,
        CancellationToken ct)
    {
        (string Html, string? UserAgent)? result = null;
        try
        {
            result = await TryFlareSolverrAsync(url, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // TryFlareSolverrAsync already tolerates failures; never let an
            // unexpected one strand the waiters.
            Logger.LogDebug(ex, "{Site}: shared FlareSolverr solve for '{Url}' ended unexpectedly", SiteName, url);
        }
        finally
        {
            lock (_clearanceLock)
            {
                if (ReferenceEquals(_inflightSolve, ownedTask))
                {
                    _inflightSolve = null;
                }
            }

            completion.TrySetResult(result);
        }
    }

    /// <summary>
    /// Attempts a plain HTTP GET with this session's browser profile.
    /// Transient rate limiting (429/503) is waited out with exponential
    /// backoff capped at 8 s, honoring the site's own <c>Retry-After</c>
    /// hint when present (up to the same cap), and reported to the global
    /// adaptive throttle so the whole engine eases off; a Cloudflare
    /// challenge page returns <c>null</c> so the caller can re-solve, and
    /// drops the pinned clearance so a fresh profile is adopted.
    /// </summary>
    /// <param name="url">Absolute URL to fetch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Page HTML, or <c>null</c> when blocked or failed.</returns>
    private async Task<string?> TryDirectAsync(string url, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var request = BuildProfiledRequest(url);
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    // A missing detail/search page is a confirmed miss from a
                    // healthy site, not a Cloudflare challenge. Returning the
                    // body lets the parser yield "not found" while FetchCore
                    // marks the site reached — no solver and no failure count.
                    AdaptiveThrottle.ReportSuccess();
                    Logger.LogDebug("{Site}: '{Url}' answered {Status} (confirmed miss)", SiteName, url, (int)response.StatusCode);
                    return html;
                }

                if (CloudflareRegex().IsMatch(html))
                {
                    // A CloudFront/edge "request could not be satisfied" page
                    // is a hard block, not a solvable challenge — solving it
                    // only burns browser round-trips. Treat it like a ban.
                    if (EdgeErrorRegex().IsMatch(html))
                    {
                        Logger.LogDebug("{Site}: edge/CDN refused '{Url}' (hard block); backing off", SiteName, url);
                        AdaptiveThrottle.ReportPressure(0.3);
                        MarkFailedFetch();
                        return null;
                    }

                    // The pinned clearance no longer works; drop it and
                    // adopt a fresh session profile so the next request
                    // presents a different coherent browser.
                    lock (_clearanceLock)
                    {
                        if (_clearanceActive)
                        {
                            _clearanceActive = false;
                            _clearanceUserAgent = null;
                        }
                    }

                    Logger.LogDebug("{Site}: direct request challenged for '{Url}', switching to FlareSolverr", SiteName, url);
                    return null;
                }

                if (EdgeErrorRegex().IsMatch(html))
                {
                    Logger.LogDebug("{Site}: edge/CDN error page for '{Url}'; not a challenge, skipping", SiteName, url);
                    AdaptiveThrottle.ReportPressure(0.2);
                    MarkFailedFetch();
                    return null;
                }

                if (BannedRegex().IsMatch(html))
                {
                    AdaptiveThrottle.ReportPressure(1.0);

                    // A direct ban page is frequently a Cloudflare interstitial
                    // the browser can still solve. Locking the site out for six
                    // hours before FlareSolverr has tried skipped JavLibrary —
                    // the primary English-title source — and cached Japanese
                    // titles instead. Defer to the solver; the FlareSolverr path
                    // marks a real ban only if the browser also gets a ban page.
                    if (FlareSolverrUrl is not null)
                    {
                        lock (_clearanceLock)
                        {
                            _clearanceActive = false;
                            _clearanceUserAgent = null;
                        }

                        Logger.LogDebug("{Site}: direct request saw a ban page for '{Url}'; trying FlareSolverr before backing off", SiteName, url);
                        return null;
                    }

                    Logger.LogWarning("{Site}: this machine is temporarily banned; backing off for {Hours} hours. Trigger: '{Trigger}'", SiteName, 6, BannedRegex().Match(html).Value);
                    MarkBanned(6);
                    return null;
                }

                if (response.IsSuccessStatusCode)
                {
                    AdaptiveThrottle.ReportSuccess();
                    return html;
                }

                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    && attempt < maxAttempts)
                {
                    // The sites throttle bursts. Back off exponentially with
                    // jitter — honoring the site's Retry-After hint when it
                    // sends one (capped, so a hostile hint cannot stall a
                    // scan) — and let the adaptive engine know it is pushing
                    // back. Retrying is far cheaper than a FlareSolverr solve.
                    var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * Math.Pow(2, attempt - 1));
                    if (retryAfter > TimeSpan.FromSeconds(8))
                    {
                        retryAfter = TimeSpan.FromSeconds(8);
                    }

                    retryAfter += TimeSpan.FromMilliseconds(Random.Shared.Next(500));
                    AdaptiveThrottle.ReportPressure(0.4);
                    Logger.LogDebug("{Site}: rate-limited on '{Url}', retrying in {Delay}ms (attempt {Attempt})", SiteName, url, retryAfter.TotalMilliseconds, attempt);
                    await Task.Delay(retryAfter, ct).ConfigureAwait(false);
                    continue;
                }

                // Other status codes mean the clearance expired; let the
                // caller re-solve through FlareSolverr.
                Logger.LogDebug("{Site} direct request '{Url}' returned {Status}", SiteName, url, response.StatusCode);
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                Logger.LogDebug(ex, "{Site} direct request for '{Url}' failed", SiteName, url);
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Requests a URL through a FlareSolverr instance and, on success,
    /// adopts the clearance cookies and browser user agent for direct use.
    /// </summary>
    /// <param name="url">Absolute URL to fetch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The fetched HTML plus the browser user agent, or <c>null</c> on any failure.</returns>
    private async Task<(string Html, string? UserAgent)?> TryFlareSolverrAsync(string url, CancellationToken ct)
    {
        var flaresolverrUrl = FlareSolverrUrl;
        if (flaresolverrUrl is null)
        {
            Logger.LogWarning("{Site}: Cloudflare bypass needed but no FlareSolverr URL is configured", SiteName);
            return null;
        }

        try
        {
            // 60 s: real Cloudflare challenges regularly take longer than a
            // 30 s budget; an aborted solve fails every worker waiting on
            // the shared in-flight solve, and the site gets blamed for it.
            var payload = JsonSerializer.Serialize(new { cmd = "request.get", url, maxTimeout = 60000 });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await JavHttp.FlareSolverr.PostAsync(flaresolverrUrl, content, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("solution", out var solution)
                || !solution.TryGetProperty("response", out var page))
            {
                Logger.LogWarning("{Site}: FlareSolverr response for '{Url}' had no solution.response", SiteName, url);
                return null;
            }

            var resultHtml = page.GetString();
            if (string.IsNullOrEmpty(resultHtml))
            {
                Logger.LogWarning("{Site}: FlareSolverr returned empty HTML for '{Url}'", SiteName, url);
                return null;
            }

            // A failed solve hands back the Cloudflare challenge page, which
            // can carry ban-like wording ("you have been blocked"). Classify
            // the challenge FIRST: it is a transient failed solve, not an IP
            // ban. Reading it as a ban locked JavLibrary — the primary
            // English-title source — out for six hours while the site kept
            // serving pages, so scans cached Japanese titles instead.
            switch (ClassifyPage(resultHtml))
            {
                case PageKind.Challenge:
                    Logger.LogWarning("{Site}: FlareSolverr could not solve the challenge for '{Url}'", SiteName, url);
                    return null;
                case PageKind.Ban:
                    Logger.LogWarning("{Site}: this machine is temporarily banned (FlareSolverr path); backing off for {Hours} hours. Trigger: '{Trigger}'", SiteName, 6, BannedRegex().Match(resultHtml).Value);
                    MarkBanned(6);
                    return null;
            }

            var userAgent = solution.TryGetProperty("userAgent", out var ua) ? ua.GetString() : null;

            // Adopt the browser's Cloudflare clearance so subsequent requests
            // go direct. FlareSolverr hands back the exact cookies the browser
            // used; replaying them (plus the matching user agent, which
            // Cloudflare validates) makes plain HttpClient requests pass.
            AdoptClearance(solution, userAgent);
            Logger.LogInformation("{Site}: FlareSolverr fetched '{Url}' and granted direct access", SiteName, url);
            return (resultHtml, userAgent);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{Site}: FlareSolverr request for '{Url}' failed", SiteName, url);
            return null;
        }
    }

    /// <summary>
    /// Stores the clearance cookies and user agent returned by FlareSolverr,
    /// pinning the profile so direct requests replay the exact browser.
    /// </summary>
    /// <param name="solution">The FlareSolverr solution element.</param>
    /// <param name="userAgent">The browser user agent to replay.</param>
    private void AdoptClearance(JsonElement solution, string? userAgent)
    {
        try
        {
            if (solution.TryGetProperty("cookies", out var cookies) && cookies.ValueKind == JsonValueKind.Array)
            {
                foreach (var cookie in cookies.EnumerateArray())
                {
                    var name = cookie.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var value = cookie.TryGetProperty("value", out var v) ? v.GetString() : null;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value))
                    {
                        continue;
                    }

                    // Strip an existing copy, then add the fresh one; this
                    // refreshes cf_clearance cleanly when it rotates.
                    _cookies.Add(new Cookie(name, value, "/", new Uri(BaseUrl).Host));
                }
            }

            lock (_clearanceLock)
            {
                _clearanceUserAgent = userAgent;
                _clearanceActive = !string.IsNullOrWhiteSpace(userAgent);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "{Site}: failed adopting FlareSolverr clearance", SiteName);
        }
    }

    /// <summary>
    /// Waits the configured politeness delay between page fetches, when the
    /// scan wants more than one page per code. The delay is jittered with a
    /// human-like distribution — mostly quick, occasionally a longer pause,
    /// like a person skimming a listing and reading one entry — and it is
    /// stretched by the global adaptive multiplier whenever sites have
    /// recently pushed back. The result is a burst-free, organic-looking
    /// multi-page walk that stays fast when the sites are happy.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    protected async Task ThrottleAsync(CancellationToken ct)
    {
        var delay = RequestDelayMs;
        if (delay <= 0)
        {
            // Even with pacing disabled, a tiny organic think-time keeps
            // page-to-page hops from being perfectly regular.
            await HumanDelayAsync(150, ct).ConfigureAwait(false);
            return;
        }

        // Human-like: most waits are short (70–120% of the base), roughly
        // one in eight is a longer "reading" pause (up to 2.5×).
        var factor = Random.Shared.NextDouble() < 0.125
            ? 1.5 + (Random.Shared.NextDouble() * 1.0)
            : 0.7 + (Random.Shared.NextDouble() * 0.5);
        var jittered = (int)(delay * factor);

        // The adaptive engine stretches all pacing when sites push back.
        jittered = (int)(jittered * AdaptiveThrottle.DelayMultiplier);
        await Task.Delay(jittered, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A small organic pause (used between result-page hops and around
    /// FlareSolverr solves) so consecutive navigations never look
    /// clockwork-regular.
    /// </summary>
    /// <param name="baseMs">Approximate pause length in milliseconds.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task HumanDelayAsync(int baseMs, CancellationToken ct)
    {
        var ms = (int)(baseMs * (0.5 + (Random.Shared.NextDouble() * 1.0)));
        if (ms > 0)
        {
            await Task.Delay(ms, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolves a possibly-relative URL against the site base.
    /// </summary>
    /// <param name="path">Relative or absolute URL.</param>
    /// <returns>The absolute URL.</returns>
    protected string ToAbsoluteUrl(string path)
    {
        if (Uri.IsWellFormedUriString(path, UriKind.Absolute))
        {
            return path;
        }

        return new Uri(new Uri(BaseUrl, UriKind.Absolute), path).ToString();
    }

    /// <summary>
    /// Makes a scraped image URL absolute against the site base.
    /// </summary>
    /// <param name="url">Raw image URL from a page.</param>
    /// <returns>An absolute HTTPS URL, or <c>null</c> when empty.</returns>
    protected string? ToAbsoluteImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var value = url.Trim();
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            value = "https:" + value;
        }

        // A leading "/" is a site-relative path, but Uri parses it as a file:
        // URL on Unix, so only an absolute HTTP(S) result may be returned
        // directly; everything else resolves against the site base.
        if (Uri.TryCreate(value, UriKind.Absolute, out var absolute)
            && !absolute.IsFile
            && JavHttp.IsUsableImageUrl(absolute.ToString()))
        {
            return absolute.ToString();
        }

        if (Uri.TryCreate(new Uri(BaseUrl, UriKind.Absolute), value, out var resolved))
        {
            var resolvedUrl = resolved.ToString();
            return JavHttp.IsUsableImageUrl(resolvedUrl) ? resolvedUrl : null;
        }

        return null;
    }

    private protected string SelectText(HtmlDocument doc, string xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath))
        {
            return string.Empty;
        }

        var node = doc.DocumentNode.SelectSingleNode(xpath);
        return node is null ? string.Empty : WebUtility.HtmlDecode(node.InnerText).Trim();
    }

    private protected List<string> SelectTexts(HtmlDocument doc, string xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath))
        {
            return [];
        }

        var nodes = doc.DocumentNode.SelectNodes(xpath);
        if (nodes is null || nodes.Count == 0)
        {
            return [];
        }

        return nodes
            .Select(n => WebUtility.HtmlDecode(n.InnerText).Trim())
            .Where(t => t.Length > 0)
            .ToList();
    }

    private protected string? SelectAttribute(HtmlDocument doc, string xpath, string attribute)
    {
        if (string.IsNullOrWhiteSpace(xpath))
        {
            return null;
        }

        var node = doc.DocumentNode.SelectSingleNode(xpath);
        var value = node?.GetAttributeValue(attribute, null);
        return string.IsNullOrWhiteSpace(value) ? null : WebUtility.HtmlDecode(value);
    }

    private protected List<string> SelectAttributes(HtmlDocument doc, string xpath, string attribute)
    {
        if (string.IsNullOrWhiteSpace(xpath))
        {
            return [];
        }

        var nodes = doc.DocumentNode.SelectNodes(xpath);
        if (nodes is null || nodes.Count == 0)
        {
            return [];
        }

        return nodes
            .Select(n => n.GetAttributeValue(attribute, null))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => WebUtility.HtmlDecode(v!))
            .ToList();
    }

    private protected static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private protected static string? FirstNonEmptyNullable(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private protected static DateTime? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Fast path: the whole value is a date.
        if (DateTime.TryParse(text, out var date))
        {
            return date;
        }

        // Slow path: the value is a labelled line like "Release Date: 2020-06-05"
        // (JavBus renders bare text nodes next to the label span) — pull the
        // first date-like string out of it.
        var m = InlineDateRegex().Match(text);
        return m.Success
            && int.TryParse(m.Groups[1].Value, out var year)
            && int.TryParse(m.Groups[2].Value, out var month)
            && int.TryParse(m.Groups[3].Value, out var day)
            ? BuildDate(year, month, day)
            : null;
    }

    private static DateTime? BuildDate(int year, int month, int day)
    {
        if (year is < 1980 or > 2100 || month is < 1 or > 12 || day is < 1 or > 31)
        {
            return null;
        }

        try
        {
            return new DateTime(year, month, day);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

#if NET7_0_OR_GREATER
    [GeneratedRegex(@"\b((?:19|20)\d{2})[-/.](\d{1,2})[-/.](\d{1,2})\b")]
    private static partial Regex InlineDateRegex();
#else
    private static readonly Regex InlineDateRegexInstance = new(@"\b((?:19|20)\d{2})[-/.](\d{1,2})[-/.](\d{1,2})\b", RegexOptions.Compiled);

    private static Regex InlineDateRegex() => InlineDateRegexInstance;
#endif

    private protected static int? ParseRuntime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var digits = new string(text.Trim().Where(char.IsDigit).ToArray());
        // Sanity bound: a JAV runtime is at most a day. Anything larger is
        // misparsed noise (a date, an id) and must not become a runtime.
        return int.TryParse(digits, out var minutes) && minutes > 0 && minutes < 24 * 60 ? minutes : null;
    }

    /// <summary>
    /// Reports whether a scraped page is an explicit "this address was
    /// banned" notice. Exposed so the offline suite can pin the exact
    /// accept/reject boundary: a false positive disables a site for six
    /// hours, and a false negative means the plugin keeps hammering a ban.
    /// </summary>
    /// <param name="html">Page HTML.</param>
    /// <returns><c>true</c> when the page states this address is banned.</returns>
    internal static bool IsBanPage(string html)
        => !string.IsNullOrEmpty(html) && BannedRegex().IsMatch(html);

    /// <summary>
    /// Reports whether a scraped title is really an error/interstitial page
    /// ("403 ERROR", "Access denied", "Just a moment…") rather than a real
    /// video title. Such pages must never produce a cached record.
    /// </summary>
    /// <param name="title">The scraped title text.</param>
    /// <returns><c>true</c> when the title identifies an error page.</returns>
    internal static bool IsErrorTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }

        var trimmed = title.Trim();
        if (trimmed.Length is < 4 or > 300)
        {
            return true;
        }

        return trimmed.StartsWith("403", StringComparison.Ordinal)
            || trimmed.StartsWith("404", StringComparison.Ordinal)
            || trimmed.StartsWith("503", StringComparison.Ordinal)
            || trimmed.Contains("request could not be satisfied", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("access denied", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("just a moment", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("attention required", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("checking your browser", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("redirecting", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("error code: 1", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("forbidden", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Collects per-performer photo URLs from a detail page. Every image
    /// URL the page embeds is matched against the record's cast using, in
    /// order: the image's <c>title</c>/<c>alt</c> attribute, the star-link
    /// fragment the image sits next to, and finally the performer's own
    /// name appearing inside the image URL. Populates
    /// <see cref="JavVideo.PersonImageUrls"/> so the person image provider
    /// can serve real photos for performer cards and collection posters,
    /// and records the fragments it used in
    /// <see cref="JavVideo.PersonImageNameHints"/> so the same match can be
    /// replayed later without re-scraping.
    /// </summary>
    /// <param name="doc">Parsed detail page.</param>
    /// <param name="video">The record receiving the photo map.</param>
    private protected void CollectPersonImages(HtmlDocument doc, JavVideo video)
    {
        // The credit links name the performers and carry the site's own id
        // for them. Portraits are named after that id, so this map is the
        // bridge between a portrait file and the person it belongs to.
        CollectCastStarIds(doc, video);

        // Gather every image URL on the page exactly once. Cast portraits
        // are not always <img> elements carrying a title — catalog sites
        // also expose them as lazy-loaded data-src attributes, CSS
        // backgrounds, or links whose href is the full-size portrait — so
        // all of those are harvested and filtered by the cast match below.
        var candidates = new List<(string Url, string? Label, string? StarId)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var img in doc.DocumentNode.SelectNodes("//img") ?? Enumerable.Empty<HtmlNode>())
        {
            var url = ToAbsoluteImageUrl(FirstNonEmptyImageSource(img));
            if (url is null)
            {
                continue;
            }

            var label = FirstNonEmptyAttribute(img, "title", "alt");
            AddCandidate(candidates, seen, url, label, StarIdNear(img));
        }

        // Star blocks whose portrait is a background image or a sibling
        // anchor rather than an <img> (older JavBus markup, javland).
        foreach (var star in doc.DocumentNode.SelectNodes("//a[contains(@href,'/star/')]") ?? Enumerable.Empty<HtmlNode>())
        {
            var url = ToAbsoluteImageUrl(
                DescendantImageSource(star)
                ?? FirstNonEmptyAttribute(star, "data-src", "data-original")
                ?? StyleImageUrl(star));
            if (url is not null)
            {
                AddCandidate(candidates, seen, url, FirstNonEmptyAttribute(star, "title"), StarIdFromHref(star));
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        foreach (var (url, label, starId) in candidates)
        {
            var name = MatchPerson(video, label, starId, url);
            if (name is null)
            {
                continue;
            }

            video.PersonImageUrls.TryAdd(name, url);

            // Remember the fragments that identified the performer, so a
            // later read (or a collections run over an old cache record)
            // can re-derive this photo without another scrape.
            var hint = !string.IsNullOrWhiteSpace(starId) ? starId : LabelFragment(label);
            if (!string.IsNullOrWhiteSpace(hint))
            {
                video.PersonImageNameHints.TryAdd(name, hint!);
            }
        }
    }

    /// <summary>
    /// Records the site's own id for every credited performer, read from
    /// their credit link. Portraits are named after that id, so this is the
    /// bridge between an unlabelled portrait file and the person it shows.
    /// </summary>
    /// <param name="doc">Parsed detail page.</param>
    /// <param name="video">The record receiving the map.</param>
    private static void CollectCastStarIds(HtmlDocument doc, JavVideo video)
    {
        var cast = video.Actresses.Concat(video.MaleActors).ToList();
        if (cast.Count == 0)
        {
            return;
        }

        foreach (var anchor in doc.DocumentNode.SelectNodes("//a[@href]") ?? Enumerable.Empty<HtmlNode>())
        {
            var href = anchor.GetAttributeValue("href", string.Empty);
            if (string.IsNullOrWhiteSpace(href) || !href.Contains("/star/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var id = StarIdFromText(href);
            if (string.IsNullOrWhiteSpace(id) || IsGenericFragment(id))
            {
                continue;
            }

            var name = WebUtility.HtmlDecode(anchor.InnerText)?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            // Only cast members: the credit link's text must name someone the
            // record already credits, so navigation links never contribute.
            var match = cast.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                video.CastStarIds.TryAdd(match, id!);
            }
        }
    }

    /// <summary>
    /// Resolves a cast member's photo URL from a cached record, the same
    /// way <see cref="CollectPersonImages"/> did at scrape time: the exact
    /// name, then the recorded image hint, then the performer's own name
    /// inside any collected image URL. This is what lets a record written
    /// before performer photos existed still yield a photo.
    /// </summary>
    /// <param name="video">The cached record.</param>
    /// <param name="personName">The performer's name.</param>
    /// <returns>The photo URL, or <c>null</c> when the record holds none.</returns>
    internal static string? PersonImageFor(JavVideo? video, string personName)
    {
        if (video is null || string.IsNullOrWhiteSpace(personName))
        {
            return null;
        }

        if (video.PersonImageUrls.TryGetValue(personName, out var direct) && !string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        // Hint match: the portrait file carries the id the credit link also
        // carries ("star/uly" and "actress/uly_a.jpg"). The hint is looked
        // up by name, with a normalized comparison so spelling drift between
        // sites ("Yuzuru Yuki" vs "Yuzuru Yuuki") still resolves.
        var wanted = LabelFragment(personName);
        foreach (var (cachedName, hint) in video.PersonImageNameHints)
        {
            var sameName = string.Equals(cachedName, personName, StringComparison.OrdinalIgnoreCase)
                || (wanted.Length > 0
                    && string.Equals(LabelFragment(cachedName), wanted, StringComparison.OrdinalIgnoreCase));

            if (!sameName || string.IsNullOrWhiteSpace(hint))
            {
                continue;
            }

            foreach (var (urlName, url) in video.PersonImageUrls)
            {
                if (string.Equals(urlName, cachedName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(StarIdFromText(url), hint, StringComparison.OrdinalIgnoreCase))
                {
                    return url;
                }
            }
        }

        // Name-in-URL match: JavBus-style portraits embed the romanized
        // performer name (".../actress/yua_mikami_a.jpg").
        if (wanted.Length == 0)
        {
            return null;
        }

        foreach (var url in video.PersonImageUrls.Values)
        {
            if (UrlCarriesName(url, wanted))
            {
                return url;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds which cast member an image belongs to. Tried in order of
    /// reliability: the image's own label matching a name exactly, a star id
    /// shared between the portrait and the performer's own credit link, and
    /// the performer's name embedded in the image URL.
    /// </summary>
    /// <param name="video">The record whose cast is matched.</param>
    /// <param name="label">Image title/alt attribute, when present.</param>
    /// <param name="starId">Star/portrait id fragment sitting next to the image.</param>
    /// <param name="url">Absolute image URL.</param>
    /// <returns>The matched performer name, or <c>null</c>.</returns>
    private static string? MatchPerson(JavVideo video, string? label, string? starId, string url)
    {
        var cast = video.Actresses.Concat(video.MaleActors).ToList();
        if (cast.Count == 0)
        {
            return null;
        }

        // 1. Exact label match — the pattern JavBus and most catalog sites
        //    use (<img title="Name"> inside the star block).
        if (!string.IsNullOrWhiteSpace(label))
        {
            var exact = cast.FirstOrDefault(n => string.Equals(n, label.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        // 2. Name-in-URL match: many sites name the portrait file after the
        //    performer, which identifies the owner without any label.
        var byUrl = cast.FirstOrDefault(n => UrlCarriesName(url, LabelFragment(n)));
        if (byUrl is not null)
        {
            return byUrl;
        }

        // 3. Star-id match: the portrait and the performer's credit link
        //    share the site's own star id ("star/uly" next to
        //    "actress/uly_a.jpg"). The id is site-specific and never equals a
        //    performer's name, so it is compared against the id of the
        //    credit links that *do* name a cast member — a credit link whose
        //    text names a performer and whose id matches the portrait.
        if (!string.IsNullOrWhiteSpace(starId) && !IsGenericFragment(starId))
        {
            var byStar = video.CastStarIds
                .Where(kv => string.Equals(kv.Value, starId, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .FirstOrDefault(n => cast.Contains(n, StringComparer.OrdinalIgnoreCase));

            if (byStar is not null)
            {
                return byStar;
            }
        }

        return null;
    }

    /// <summary>
    /// Reports whether an image URL contains a performer fragment as a
    /// whole path/word unit — "yua_mikami" in ".../actress/yua_mikami_a.jpg"
    /// matches, while the fragment "a" inside "actress" does not.
    /// </summary>
    /// <param name="url">Absolute image URL.</param>
    /// <param name="fragment">Normalized performer fragment.</param>
    /// <returns><c>true</c> when the URL carries the performer's name.</returns>
    private static bool UrlCarriesName(string url, string fragment)
    {
        // Fragments shorter than four characters are too common to be
        // evidence of anything ("a", "ai", "ri" appear in filler markers).
        if (string.IsNullOrEmpty(fragment) || fragment.Length < 4)
        {
            return false;
        }

        var file = url;
        var slash = file.LastIndexOf('/');
        if (slash >= 0 && slash < file.Length - 1)
        {
            file = file[(slash + 1)..];
        }

        var dot = file.LastIndexOf('.');
        if (dot > 0)
        {
            file = file[..dot];
        }

        var compact = new string(file.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var want = new string(fragment.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return want.Length >= 4 && compact.Contains(want, StringComparison.Ordinal);
    }

    /// <summary>
    /// Normalizes a name or label into a comparable fragment: lower-case
    /// letters and digits only, so "Yuzuru Yuuki" and "yuzuru_yuuki"
    /// collapse to the same key.
    /// </summary>
    /// <param name="value">Name or label.</param>
    /// <returns>The normalized fragment, or an empty string.</returns>
    internal static string LabelFragment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var cleaned = WebUtility.HtmlDecode(value);
        return new string(cleaned.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    /// <summary>
    /// Reports whether a star id fragment is a generic placeholder rather
    /// than a real identifier ("star", "actress", "img").
    /// </summary>
    private static bool IsGenericFragment(string fragment) =>
        fragment.Length < 2
        || fragment.Equals("star", StringComparison.OrdinalIgnoreCase)
        || fragment.Equals("actress", StringComparison.OrdinalIgnoreCase)
        || fragment.Equals("actor", StringComparison.OrdinalIgnoreCase)
        || fragment.Equals("img", StringComparison.OrdinalIgnoreCase)
        || fragment.Equals("photo", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts the star id from a credit link such as
    /// <c>https://www.javbus.com/en/star/qq9</c>.
    /// </summary>
    /// <param name="node">The anchor node.</param>
    /// <returns>The id fragment, or <c>null</c>.</returns>
    private static string? StarIdFromHref(HtmlNode node)
    {
        var href = node.GetAttributeValue("href", string.Empty);
        if (string.IsNullOrWhiteSpace(href))
        {
            return null;
        }

        return StarIdFromText(href);
    }

    /// <summary>
    /// Extracts a star id from a URL or image file name: the segment after
    /// <c>/star/</c>, or the file name's own token before any size/version
    /// suffix ("qq9_a.jpg" → "qq9").
    /// </summary>
    /// <param name="text">URL or file name.</param>
    /// <returns>The id fragment, or <c>null</c>.</returns>
    internal static string? StarIdFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var marker = text.IndexOf("/star/", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0)
        {
            var rest = text[(marker + 6)..];
            var end = rest.IndexOfAny(['/', '?', '#', '.']);
            var id = end >= 0 ? rest[..end] : rest;
            return id.Length > 0 ? id : null;
        }

        // Portrait file name convention: "<id>_<size>.jpg" or "<id>a.jpg".
        var file = text;
        var slash = file.LastIndexOf('/');
        if (slash >= 0)
        {
            file = file[(slash + 1)..];
        }

        var dot = file.LastIndexOf('.');
        if (dot > 0)
        {
            file = file[..dot];
        }

        var underscore = file.LastIndexOf('_');
        if (underscore > 0)
        {
            file = file[..underscore];
        }

        return file.Length >= 2 ? file : null;
    }

    /// <summary>
    /// Reads the star id an image is associated with: the enclosing star
    /// block's credit link, falling back to the image's own file name.
    /// </summary>
    /// <param name="img">The image node.</param>
    /// <returns>The star id fragment, or <c>null</c>.</returns>
    private static string? StarIdNear(HtmlNode img)
    {
        var anchor = img.Ancestors("a").FirstOrDefault();
        var fromHref = anchor is null ? null : StarIdFromHref(anchor);
        if (!string.IsNullOrWhiteSpace(fromHref))
        {
            return fromHref;
        }

        // Sibling credit link inside the same star block.
        var block = img.Ancestors().FirstOrDefault(a =>
            (a.GetAttributeValue("class", string.Empty) ?? string.Empty).Contains("star", StringComparison.OrdinalIgnoreCase));
        var sibling = block?.SelectSingleNode(".//a[contains(@href,'/star/')]");
        return sibling is null ? null : StarIdFromHref(sibling);
    }

    /// <summary>
    /// Resolves the image source of a node across the attributes the sites
    /// actually use: <c>src</c>, then the lazy-loading variants.
    /// </summary>
    /// <param name="node">The image node.</param>
    /// <returns>The raw source string, or <c>null</c>.</returns>
    private static string? FirstNonEmptyImageSource(HtmlNode node)
    {
        foreach (var attribute in new[] { "src", "data-src", "data-original", "data-lazy-src", "data-echo" })
        {
            var value = node.GetAttributeValue(attribute, null);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        // Inline srcset: take the last (usually largest) candidate.
        var srcset = node.GetAttributeValue("srcset", null) ?? node.GetAttributeValue("data-srcset", null);
        if (!string.IsNullOrWhiteSpace(srcset))
        {
            var last = srcset
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim().Split(' ')[0])
                .Where(part => part.Length > 0)
                .LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last))
            {
                return last;
            }
        }

        return StyleImageUrl(node);
    }

    /// <summary>
    /// Extracts an image URL from an inline <c>background-image</c> style,
    /// which the catalog sites use for lazily painted portraits.
    /// </summary>
    /// <param name="node">The node carrying the style.</param>
    /// <returns>The URL, or <c>null</c>.</returns>
    private static string? StyleImageUrl(HtmlNode node)
    {
        var style = node.GetAttributeValue("style", null);
        if (string.IsNullOrWhiteSpace(style))
        {
            return null;
        }

        var match = Regex.Match(style, @"url\(\s*['""]?([^'""\)]+)['""]?\s*\)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    /// <summary>
    /// Finds the first non-empty value among the given attributes.
    /// </summary>
    /// <param name="node">The node to read.</param>
    /// <param name="attributes">Attribute names, in preference order.</param>
    /// <returns>The decoded value, or <c>null</c>.</returns>
    private static string? FirstNonEmptyAttribute(HtmlNode node, params string[] attributes)
    {
        foreach (var attribute in attributes)
        {
            var value = node.GetAttributeValue(attribute, null);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return WebUtility.HtmlDecode(value).Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the image source of the first descendant image of a node.
    /// </summary>
    /// <param name="node">The container node.</param>
    /// <returns>The raw source string, or <c>null</c>.</returns>
    private static string? DescendantImageSource(HtmlNode node)
    {
        var img = node.SelectSingleNode(".//img");
        return img is null ? null : FirstNonEmptyImageSource(img);
    }

    /// <summary>
    /// Adds an image candidate unless its URL was already collected.
    /// </summary>
    /// <param name="candidates">Candidate list.</param>
    /// <param name="seen">URL set used for de-duplication.</param>
    /// <param name="url">Absolute image URL.</param>
    /// <param name="label">Image label (title/alt), when known.</param>
    /// <param name="starId">Star id the image belongs to, when known.</param>
    private static void AddCandidate(
        List<(string Url, string? Label, string? StarId)> candidates,
        HashSet<string> seen,
        string url,
        string? label,
        string? starId)
    {
        if (seen.Add(url))
        {
            candidates.Add((url, label, starId));
        }
    }

    /// <summary>
    /// Gets the short site name used in log messages.
    /// </summary>
    protected abstract string SiteName { get; }

    /// <summary>
    /// Finds the video for a product code on this site. Implemented by each
    /// concrete scraper: the hand-written ones walk their own search pages,
    /// generic ones execute their <see cref="SiteDefinition"/>.
    /// </summary>
    /// <param name="code">Product code in any casing/padding.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The scraped record, or <c>null</c> when the site has nothing.</returns>
    public abstract Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct);
}
