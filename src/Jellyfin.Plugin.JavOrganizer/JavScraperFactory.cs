using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Creates and caches scraper instances for every site in the catalog.
/// </summary>
/// <remarks>
/// <para>Instances are keyed by site + language. Changing the language in the
/// configuration builds fresh scrapers on the next lookup and removes/retires
/// the old-language entries from the cache: retirement is cooperative — scrape
/// calls already in flight on a removed instance finish, its HTTP client is
/// disposed when the last one exits, and new calls through a stale reference
/// fail fast with <see cref="ObjectDisposedException"/>. The expensive
/// resources (<see cref="System.Net.Http.HttpClient"/>, Cloudflare clearances)
/// stay cached for unchanged combinations.</para>
/// <para>All scrapers share one <see cref="PerSiteRateLimiter"/>, whose
/// spacing reads the live configuration, so changing the request delay also
/// takes effect without a restart.</para>
/// <para>The four hand-written scrapers (JavLibrary, JavDB, JavBus and the
/// MissAV template family) get fixed priorities 10–40; generic catalog
/// sites follow with 50+.</para>
/// </remarks>
internal static class JavScraperFactory
{
    private static readonly ConcurrentDictionary<string, SiteScraper> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object LimiterLock = new();
    private static PerSiteRateLimiter _limiter = new(() => TimeSpan.FromMilliseconds(
        Math.Max(250, Plugin.EffectiveConfiguration.RequestDelayMs)));

    /// <summary>
    /// Gets the shared per-site rate limiter smoothing requests across all
    /// parallel workers and all sites.
    /// </summary>
    internal static PerSiteRateLimiter Limiter
    {
        get
        {
            lock (LimiterLock)
            {
                return _limiter;
            }
        }
    }

    /// <summary>
    /// Removes and retires cached scrapers built for any language other than
    /// <paramref name="currentLang"/>. Called at the start of every factory
    /// entry that hands out cached scrapers.
    /// </summary>
    /// <remarks>
    /// Each stale entry is removed from the cache first and then handed to
    /// <see cref="SiteScraper.Retire"/> (not disposed directly): in-flight
    /// scrape calls on the removed instance are allowed to finish and its
    /// HTTP client is disposed when the last one exits; new calls through a
    /// held reference throw <see cref="ObjectDisposedException"/>, which the
    /// metadata provider's site guard records as a site miss for that code.
    /// Entries for the current language are left untouched, so an unchanged
    /// language keeps the same instances (and their clearances) cached. A
    /// racing re-insert of an old-language key, if one ever happened, is
    /// pruned on the next call.
    /// </remarks>
    /// <param name="currentLang">The configured language; its cached entries are kept.</param>
    internal static void PruneStaleLanguages(string currentLang)
    {
        foreach (var entry in Cache.ToArray())
        {
            var separator = entry.Key.LastIndexOf(':');
            var language = separator >= 0 ? entry.Key[(separator + 1)..] : string.Empty;
            if (string.Equals(language, currentLang, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Cache.TryRemove(entry.Key, out var stale))
            {
                stale.Retire();
            }
        }
    }

    /// <summary>
    /// Test hook: removes every cached scraper and retires the removed
    /// instances so a test starts from a clean cache. Production never calls it.
    /// </summary>
    internal static void ResetForTests()
    {
        foreach (var entry in Cache.ToArray())
        {
            if (Cache.TryRemove(entry.Key, out var scraper))
            {
                scraper.Retire();
            }
        }
    }

    /// <summary>Gets the cached scraper keys, for the offline tests.</summary>
    /// <returns>The cached keys in ordinal order.</returns>
    internal static string[] CachedKeysForTests()
        => Cache.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// The set of currently enabled scrapers, ranked by priority: JavLibrary,
    /// JavDB, JavBus and the MissAV family first (hand-written, richest
    /// parsing), then the generic catalog sites. Banned and unreachable
    /// sites are skipped and their slots pass to the next site down the
    /// ranking.
    /// </summary>
    /// <returns>Scrapers sorted by ascending priority.</returns>
    internal static List<SiteScraper> GetEnabledScrapers()
    {
        var config = Plugin.EffectiveConfiguration;
        PruneStaleLanguages(config.Language);
        var scrapers = new List<(SiteScraper Scraper, int Priority)>();

        if (config.UseJavBus)
        {
            scrapers.Add((GetOrCreate<JavBusScraper>("javbus"), 30));
        }

        if (config.UseMissAv)
        {
            scrapers.Add((GetMissAv("missav", "https://missav.ws/"), 40));
        }

        if (config.UseMissAvMirror)
        {
            scrapers.Add((GetMissAv("missav-mirror", "https://missav.ai/"), 41));
        }

        if (config.UseJavDb)
        {
            scrapers.Add((GetOrCreate<JavDbScraper>("javdb"), 20));
        }

        if (config.UseAvDanYu)
        {
            // Male-actor wiki: contributes the male cast other sites omit.
            scrapers.Add((GetOrCreate<AvDanYuScraper>("avdanyuwiki"), 65));
        }

        if (config.UseStashDb && StashDbScraper.ResolveApiKey(config).Length > 0)
        {
            // stash-box needs an API key (setting or env); without one the
            // source is inert.
            scrapers.Add((GetOrCreate<StashDbScraper>("stashdb"), 45));
        }

        foreach (var site in JavSiteCatalog.Sites)
        {
            if (!JavSiteCatalog.IsEnabled(site.Key))
            {
                continue;
            }

            scrapers.Add((GetOrCreateGeneric(site), site.Priority));
        }

        return scrapers
            .OrderBy(entry => entry.Priority)
            .Select(entry => entry.Scraper)
            .ToList();
    }

    /// <summary>
    /// Reads or creates the shared JavLibrary scraper (priority 10 — always
    /// the baseline when enabled; it is permanently enabled as the primary
    /// source).
    /// </summary>
    internal static JavLibraryScraper GetLibraryScraper()
    {
        var lang = Plugin.EffectiveConfiguration.Language;
        PruneStaleLanguages(lang);
        return (JavLibraryScraper)Cache.GetOrAdd($"javlibrary:{lang}", _ =>
        {
            var scraper = new JavLibraryScraper(PluginLogger.Logger, lang);
            scraper.AttachRateLimiter(Limiter);
            return scraper;
        });
    }

    /// <summary>
    /// Reads or creates a scraper by key, building it with the supplied
    /// factory on a cache miss.
    /// </summary>
    private static SiteScraper GetOrCreate<T>(string key)
        where T : SiteScraper
        => Cache.GetOrAdd($"{key}:{Plugin.EffectiveConfiguration.Language}", _ => Build<T>(key));

    /// <summary>
    /// A single site's current health as seen by the scraping engine:
    /// whether it is enabled in the configuration, and whether the engine
    /// is currently skipping it (temporary ban or repeated transport
    /// failures) with the reason and when it will be retried.
    /// </summary>
    /// <param name="Key">Stable site key.</param>
    /// <param name="Name">Display name.</param>
    /// <param name="Enabled">Whether the site is enabled in the configuration.</param>
    /// <param name="Priority">Scrape priority (lower = earlier).</param>
    /// <param name="Available">Whether the site can be scraped right now.</param>
    /// <param name="Reason">When unavailable: "banned" or "unreachable".</param>
    /// <param name="RetryAt">When the site will be contacted again (UTC), when known.</param>
    // camelCase JSON names are required: the settings page reads s.enabled /
    // s.name / s.reason, and a record otherwise serializes PascalCase, which
    // made every site read as disabled in the live status panel.
    public sealed record SiteHealth(
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("priority")] int Priority,
        [property: JsonPropertyName("available")] bool Available,
        [property: JsonPropertyName("reason")] string? Reason,
        [property: JsonPropertyName("retryAt")] DateTime? RetryAt);

    /// <summary>
    /// Captures the health state of every known site — enabled ones plus
    /// any cached scraper instances currently cooling off — for the
    /// configuration page's live status panel. Cheap: no network work,
    /// just in-memory state snapshots.
    /// </summary>
    /// <returns>Site health records, ordered by priority then name.</returns>
    internal static List<SiteHealth> GetSiteHealth()
    {
        var config = Plugin.EffectiveConfiguration;

        // Every known site: key, display name and scrape priority.
        var known = new List<(string Key, string Name, int Priority)>
        {
            ("javlibrary", "JavLibrary", 10),
            ("javdb", "JavDB", 20),
            ("javbus", "JavBus", 30),
            ("missav", "MissAV", 40),
            ("missav-mirror", "MissAV mirror", 41),
            ("stashdb", "StashDB", 45),
            ("avdanyuwiki", "AvDanYuWiki", 65)
        };

        foreach (var site in JavSiteCatalog.Sites)
        {
            known.Add((site.Key, site.DisplayName, site.Priority));
        }

        var result = new List<SiteHealth>(known.Count);
        foreach (var (key, name, priority) in known)
        {
            var enabled = key switch
            {
                "javlibrary" => true, // The primary source is always on.
                "javdb" => config.UseJavDb,
                "javbus" => config.UseJavBus,
                "missav" => config.UseMissAv,
                "missav-mirror" => config.UseMissAvMirror,
                "avdanyuwiki" => config.UseAvDanYu,
                "stashdb" => config.UseStashDb && StashDbScraper.ResolveApiKey(config).Length > 0,
                _ => JavSiteCatalog.IsEnabled(key)
            };

            // A cached scraper instance carries the live engine state;
            // without one (never scraped this session) the site is simply
            // available whenever it is enabled.
            string? reason = null;
            DateTime? retryAt = null;
            if (Cache.TryGetValue($"{key}:{config.Language}", out var cached))
            {
                var (why, when) = cached.SkipState;
                reason = why;
                retryAt = when;
            }

            result.Add(new SiteHealth(
                key,
                name,
                enabled,
                priority,
                enabled && reason is null,
                reason,
                retryAt));
        }

        return result
            .OrderBy(s => s.Priority)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Reads or creates a MissAV-template scraper bound to a specific
    /// domain (main site or mirror).
    /// </summary>
    private static SiteScraper GetMissAv(string key, string baseUrl)
    {
        var lang = Plugin.EffectiveConfiguration.Language;
        return Cache.GetOrAdd($"{key}:{lang}", _ =>
        {
            var scraper = new MissAvScraper(PluginLogger.Logger, lang, baseUrl);
            scraper.AttachRateLimiter(Limiter);
            return scraper;
        });
    }

    private static SiteScraper GetOrCreateGeneric(SiteDefinition site)
        => Cache.GetOrAdd($"{site.Key}:{Plugin.EffectiveConfiguration.Language}", _ =>
        {
            var scraper = new GenericSiteScraper(site, PluginLogger.Logger);
            scraper.AttachRateLimiter(Limiter);
            return scraper;
        });

    private static SiteScraper Build<T>(string key)
        where T : SiteScraper
    {
        SiteScraper scraper = key switch
        {
            "javbus" => new JavBusScraper(PluginLogger.Logger, Plugin.EffectiveConfiguration.Language),
            "javdb" => new JavDbScraper(PluginLogger.Logger),
            "avdanyuwiki" => new AvDanYuScraper(PluginLogger.Logger),
            "stashdb" => new StashDbScraper(PluginLogger.Logger),
            _ => throw new InvalidOperationException($"Unknown scraper key '{key}'.")
        };
        scraper.AttachRateLimiter(Limiter);
        return scraper;
    }
}

/// <summary>
/// Lazy process-wide logger fallback used when building scrapers outside a
/// Jellyfin DI scope (unit tests, manual runs). Inside the server, the
/// plugin instance's logger factory supplies the real one.
/// </summary>
internal static class PluginLogger
{
    private static Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>
    /// Sets the logger used by factory-built scrapers; called once when the
    /// plugin instance is constructed.
    /// </summary>
    internal static void Initialize(Microsoft.Extensions.Logging.ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Test hook: gets or sets the logger used by factory-built scrapers so a
    /// test can capture warnings and restore the previous value. Production
    /// code uses <see cref="Initialize"/> and <see cref="Logger"/>.
    /// </summary>
    internal static Microsoft.Extensions.Logging.ILogger? LoggerForTests
    {
        get => _logger;
        set => _logger = value;
    }

    /// <summary>
    /// Gets a usable logger: the real one when initialized, otherwise a
    /// null logger that swallows output.
    /// </summary>
    internal static Microsoft.Extensions.Logging.ILogger Logger =>
        _logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
}
