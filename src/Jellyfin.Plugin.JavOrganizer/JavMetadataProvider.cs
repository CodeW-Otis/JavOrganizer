using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Remote metadata provider that resolves movie items by the JAV product
/// code found in their file name. It scrapes up to
/// <see cref="PluginConfiguration.MaxSitesPerScrape"/> websites per code —
/// ranked by priority, skipping banned and unreachable sites — merges the
/// results, and caches them so each video is scraped once and refreshed
/// only after the configured TTL (default 30 days), apart from the bounded
/// repairs counted in the record: a thin (title-only) record, a title that
/// still needs the configured language, and a substantive record with no cast.
/// </summary>
/// <remarks>
/// <para>Jellyfin requires <c>TItemType : IHasLookupInfo&lt;TLookupInfoType&gt;</c>,
/// and only <see cref="Movie"/> (a subclass of <see cref="Video"/>) implements
/// <c>IHasLookupInfo&lt;MovieInfo&gt;</c>, so the provider is registered for
/// <see cref="Movie"/> even though it fills fields of the underlying video item.</para>
/// <para>Codes that no site could match are remembered as negative cache
/// entries, so library re-scans only query the sites for genuinely new files.
/// Thin records — a scrape that produced only a title and nothing else — are
/// re-scraped after a short grace period so later scans can heal them when
/// sites recover, but only up to <see cref="MaxThinRetries"/> times: after
/// that the thin record is served as-is instead of being re-scraped on every
/// scan forever. The count is carried across cache rewrites and advances only
/// when a site actually answered.
/// A record that came back with a title and cover but no performers is
/// re-scraped the same way, bounded by <see cref="MaxCastRetries"/>, because
/// without cast the item can never join an actress collection.</para>
/// </remarks>
public sealed class JavMetadataProvider : IRemoteMetadataProvider<Movie, MovieInfo>
{
    /// <summary>
    /// A cached record older than this with no usable substance (no cover,
    /// genres, cast, date or runtime) is re-scraped instead of served, so a
    /// partial scrape from a bad moment heals itself on a later scan.
    /// </summary>
    private static readonly TimeSpan ThinRetryGrace = TimeSpan.FromHours(6);

    /// <summary>
    /// How many times a record whose title is not in the configured language
    /// is re-scraped before the plugin accepts it. Some titles have no
    /// English release on any site, so an unbounded retry would spend a full
    /// multi-site scrape on them on every scan forever.
    /// </summary>
    internal const int MaxLanguageRetries = 3;

    /// <summary>
    /// How many times a castless record is re-scraped before the plugin
    /// accepts that no site credits this title. One attempt is not enough:
    /// the first repair can land while the cast-carrying sites (MissAV,
    /// JavDB) are banned or disabled, and the second is what lets enabling
    /// one of them heal the record.
    /// </summary>
    internal const int MaxCastRetries = 2;

    /// <summary>
    /// How many times a thin (title-only) record is re-scraped, after its
    /// grace period, before the plugin accepts that no site has anything more
    /// for the code. Some sites only ever provide a title; without a bound
    /// such a record would be re-scraped across every enabled site on every
    /// scan forever.
    /// </summary>
    internal const int MaxThinRetries = 3;

    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="JavMetadataProvider"/> class.
    /// </summary>
    /// <param name="logger">Logger scoped to this provider.</param>
    public JavMetadataProvider(ILogger<JavMetadataProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;

        // All site selection happens per request through the factory, so
        // configuration saves (site toggles, language, delay, site cap)
        // take effect immediately without a server restart.
    }

    /// <summary>
    /// Gets the provider name shown in library metadata settings.
    /// </summary>
    public string Name => "JavOrganizer";

    /// <summary>
    /// Gets the well-known provider-id key this plugin writes onto items.
    /// </summary>
    public const string ProviderIdKey = "JavLibrary";

    /// <inheritdoc />
    public async Task<MetadataResult<Movie>> GetMetadata(MovieInfo info, CancellationToken ct)
    {
        var result = new MetadataResult<Movie>();

        var code = JavCodeParser.ExtractCode(info.Path) ?? JavCodeParser.ExtractCode(info.Name);
        if (code is null)
        {
            _logger.LogDebug("No JAV code found in '{Name}' / '{Path}'", info.Name, info.Path);
            return result;
        }

        var video = await GetVideoWithCacheAsync(code, ct).ConfigureAwait(false);
        if (video is null)
        {
            _logger.LogDebug("No site had metadata for code '{Code}'", code);
            return result;
        }

        result.HasMetadata = true;
        result.Item = MapToMovie(video);

        foreach (var actress in video.Actresses)
        {
            AddPerson(result, actress, isActor: true);
        }

        foreach (var actor in video.MaleActors)
        {
            AddPerson(result, actor, isActor: true);
        }

        if (!string.IsNullOrWhiteSpace(video.Director))
        {
            AddPerson(result, video.Director, isActor: false);
        }

        return result;
    }

    /// <inheritdoc />
    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(MovieInfo searchInfo, CancellationToken ct)
    {
        return Task.FromResult<IEnumerable<RemoteSearchResult>>([]);
    }

    /// <inheritdoc />
    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken ct)
    {
        return JavHttp.GetImageResponse(url, ct);
    }

    /// <summary>
    /// Adds a cast member, null-safe and deduplicated by name.
    /// </summary>
    /// <param name="result">The result receiving the person.</param>
    /// <param name="name">Person display name.</param>
    /// <param name="isActor"><c>true</c> for an actor/actress role, <c>false</c> for director.</param>
    private static void AddPerson(MetadataResult<Movie> result, string name, bool isActor)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        // People is null until the first AddPerson; treat that as "no duplicates".
        // The property's collection type changed between Jellyfin versions,
        // so it is read through the compatibility layer.
        var existing = JavApiCompat.GetPeople(result);
        if (existing.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // The person's role is stored through the property setter, whose
        // type differs across Jellyfin versions (string on 10.8, the
        // PersonKind enum from 10.9 on, and that enum itself moved
        // namespaces again in 12.1). Assigning through reflection keeps one
        // build valid on all of them.
        result.AddPerson(JavApiCompat.PersonWithRole(name, isActor));
    }

    /// <summary>
    /// Maps a merged <see cref="JavVideo"/> onto a Jellyfin movie item.
    /// </summary>
    /// <param name="video">The scraped record.</param>
    /// <returns>A new <see cref="Movie"/> with the mapped fields.</returns>
    internal static Movie MapToMovie(JavVideo video)
    {
        var item = new Movie
        {
            // Keep the JAV code in the title so items are identifiable in the
            // library ("ABP-123 Title…"); fall back to the bare code when the
            // scraped title is empty.
            Name = BuildName(video),
            Overview = BuildOverview(video),
            ProductionYear = video.ReleaseDate?.Year,
            PremiereDate = video.ReleaseDate,
            RunTimeTicks = video.RuntimeMinutes is > 0
                ? TimeSpan.FromMinutes(video.RuntimeMinutes.Value).Ticks
                : null
        };

        if (!string.IsNullOrWhiteSpace(video.Maker))
        {
            item.Studios = [video.Maker];
        }

        if (video.Genres.Count > 0)
        {
            item.Genres = [.. video.Genres];
        }

        if (!string.IsNullOrWhiteSpace(video.Label))
        {
            item.Tags = [video.Label];
        }

        if (!string.IsNullOrWhiteSpace(video.VideoId))
        {
            item.ProviderIds ??= new Dictionary<string, string>();
            item.ProviderIds[ProviderIdKey] = video.VideoId;
        }
        else if (!string.IsNullOrWhiteSpace(video.Code))
        {
            // Sites whose pages carry no per-video id (JavBus, generic
            // catalog sites) are identified by their product code — never
            // by a random query-string fragment.
            item.ProviderIds ??= new Dictionary<string, string>();
            item.ProviderIds[ProviderIdKey] = video.Code;
        }

        return item;
    }

    /// <summary>
    /// Builds the item name as "CODE Title", keeping the JAV product code
    /// visible in the library. When the scraped title already starts with the
    /// code it is used as-is; when there is no title the bare code is used.
    /// </summary>
    /// <param name="video">The scraped record.</param>
    /// <returns>The display name for the item.</returns>
    internal static string BuildName(JavVideo video)
    {
        var title = video.Title?.Trim() ?? string.Empty;
        if (SiteScraper.IsErrorTitle(title) && title.Length > 0)
        {
            // Error-page leftovers ("403 ERROR") never belong in a name.
            title = string.Empty;
        }

        if (title.Length == 0)
        {
            return video.Code;
        }

        // Some sites bracket the code ("[MIAB-492] Title…", "(MIAB-492) …").
        // Strip a leading bracketed code so the name does not repeat it, and
        // keep the separator the site used after the bracket.
        title = StripLeadingBracketedCode(title, video.Code);

        if (title.Length == 0)
        {
            return video.Code;
        }

        if (title.StartsWith(video.Code, StringComparison.OrdinalIgnoreCase))
        {
            return title;
        }

        return $"{video.Code} {title}";
    }

    /// <summary>
    /// Removes a leading bracketed product code from a title
    /// ("[MIAB-492] Title", "(miab492) Title") so a built name never carries
    /// the code twice. Untouched when the bracket holds anything else.
    /// </summary>
    /// <param name="title">The scraped title.</param>
    /// <param name="code">The canonical product code.</param>
    /// <returns>The title without a redundant leading code.</returns>
    private static string StripLeadingBracketedCode(string title, string code)
    {
        if (title.Length < 2 || code.Length == 0)
        {
            return title;
        }

        var open = title[0];
        var close = open switch
        {
            '[' => ']',
            '(' => ')',
            '{' => '}',
            '【' => '】',
            _ => '\0'
        };

        if (close == '\0')
        {
            return title;
        }

        var end = title.IndexOf(close, 1);
        if (end < 0)
        {
            return title;
        }

        var inside = title[1..end].Trim();
        if (!DenotesCode(inside, code))
        {
            return title;
        }

        return title[(end + 1)..].TrimStart(' ', '-', ':', '–', '—').TrimStart();
    }

    /// <summary>
    /// Reports whether a bracketed token denotes the product code, allowing
    /// for the edition/source suffixes sites append to the code they display
    /// ("[ADN-029-MR]" for code "ADN-029").
    /// </summary>
    /// <param name="token">The text inside the brackets.</param>
    /// <param name="code">The canonical product code.</param>
    /// <returns><c>true</c> when the token is the code, optionally suffixed.</returns>
    private static bool DenotesCode(string token, string code)
    {
        if (CodeEquals(token, code))
        {
            return true;
        }

        var compactToken = Compact(token);
        var compactCode = Compact(code);
        if (compactCode.Length == 0 || compactToken.Length <= compactCode.Length)
        {
            return false;
        }

        // The token must begin with the whole code. What follows must start a
        // new suffix group rather than extend the number, so "[ADN-0299]" is
        // not code "ADN-029" — but a suffix may itself begin with a digit
        // ("[MIAB-492-4K]"), which the dash check below separates.
        if (!compactToken.StartsWith(compactCode, StringComparison.Ordinal))
        {
            return false;
        }

        // Walk past the code's letters and digits (skipping its own dash) to
        // land on the character immediately after the code: a dash there
        // means everything remaining is a suffix.
        var consumed = 0;
        var index = 0;
        while (index < token.Length && consumed < compactCode.Length)
        {
            if (char.IsLetterOrDigit(token[index]))
            {
                consumed++;
            }

            index++;
        }

        return consumed == compactCode.Length
            && index < token.Length
            && token[index] == '-';
    }

    /// <summary>
    /// Compares two code spellings ignoring case, spacing and the dash, so
    /// "MIAB-492", "miab492" and "MIAB 492" all compare equal.
    /// </summary>
    /// <param name="a">First spelling.</param>
    /// <param name="b">Second spelling.</param>
    /// <returns><c>true</c> when both denote the same code.</returns>
    private static bool CodeEquals(string a, string b)
        => Compact(a).Length > 0 && Compact(a) == Compact(b);

    /// <summary>
    /// Lower-cases a value and drops every character that is not a letter or
    /// a digit, giving a form that ignores punctuation and spacing.
    /// </summary>
    /// <param name="value">The value to compact.</param>
    /// <returns>The compacted form.</returns>
    private static string Compact(string value)
        => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// Builds the overview block shown in the client detail view.
    /// </summary>
    /// <param name="video">The scraped record.</param>
    /// <returns>Human-readable overview text.</returns>
    internal static string BuildOverview(JavVideo video)
    {
        var builder = new StringBuilder();
        builder.Append("Provider: JavOrganizer");
        builder.Append("\nCode: ").Append(video.Code);
        if (!string.IsNullOrWhiteSpace(video.Maker))
        {
            builder.Append("\nMaker: ").Append(video.Maker);
        }

        if (!string.IsNullOrWhiteSpace(video.Director))
        {
            builder.Append("\nDirector: ").Append(video.Director);
        }

        if (!string.IsNullOrWhiteSpace(video.Label))
        {
            builder.Append("\nLabel: ").Append(video.Label);
        }

        if (video.Actresses.Count > 0)
        {
            builder.Append("\nActresses: ").Append(string.Join(", ", video.Actresses));
        }

        if (video.MaleActors.Count > 0)
        {
            builder.Append("\nActors: ").Append(string.Join(", ", video.MaleActors));
        }

        if (video.Genres.Count > 0)
        {
            builder.Append("\nGenres: ").Append(string.Join(", ", video.Genres));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Reads a cached record for the code when fresh enough, otherwise
    /// scrapes the enabled sites, merges their records, and stores the
    /// result — or a negative marker when nothing matched.
    /// </summary>
    /// <param name="code">Product code in any casing/padding.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The merged record, or <c>null</c> when not found.</returns>
    private async Task<JavVideo?> GetVideoWithCacheAsync(string code, CancellationToken ct)
    {
        var normalized = JavCodeParser.Normalize(code);
        if (normalized.Length == 0)
        {
            return null;
        }

        var cached = JavCache.TryRead(normalized, _logger);
        if (cached is not null)
        {
            // A substantive record is served from cache; a thin one (title
            // only — the state that left items at "title only" forever) is
            // re-scraped once its grace period passes, so later scans heal
            // it when sites recover or more of them are enabled — but only
            // while its bounded ThinRetries budget lasts; after that the thin
            // record is the final answer and no more requests are made. A
            // substantive record with a Japanese-only title is re-scraped
            // right away (when the configured language is English) — the
            // six-hour thin grace must not apply to it, or a rescan would
            // keep serving the Japanese title and change nothing. The same
            // applies to a substantive record with no cast at all: it looks
            // complete but cannot build actress collections, so the sites are
            // asked again. The bounded retry counters are what stop a title
            // with no English release, one no site credits, or a code whose
            // sites only provide a title, from being re-scraped on every scan
            // forever.
            var needsRetry = LanguageRetryPending(cached);
            var needsCastRepair = CastRepairPending(cached);
            if (ShouldServeCached(cached, JavCache.IsFreshFor(normalized, ThinRetryGrace)))
            {
                _logger.LogDebug("Cache hit for '{Code}'", normalized);
                return cached;
            }

            if (needsRetry)
            {
                _logger.LogInformation(
                    "Cached title for '{Code}' is not in the configured language; re-scraping (attempt {Attempt} of {Max})",
                    normalized,
                    cached.LanguageRetries + 1,
                    MaxLanguageRetries);
            }
            else if (needsCastRepair)
            {
                _logger.LogInformation(
                    "Cached record for '{Code}' has no cast; re-scraping (attempt {Attempt} of {Max})",
                    normalized,
                    cached.CastRetries + 1,
                    MaxCastRetries);
            }
            else
            {
                _logger.LogDebug("Thin cache record for '{Code}'; re-scraping for more data", normalized);
            }
        }

        // Skip the sites entirely when the code was recently looked up and
        // nothing was found, so repeated library scans stay cheap.
        if (JavCache.IsRecentlyNotFound(normalized, _logger))
        {
            _logger.LogDebug("Negative cache hit for '{Code}'; skipping scrape", normalized);
            // If a usable cached record exists, keep serving it when the fresh
            // negative marker suppresses a repair retry; returning null here
            // would discard cached metadata and requeue the item every scan.
            return cached;
        }

        var result = await ScrapeAllSitesAsync(code, ct).ConfigureAwait(false);
        if (result.Video is not null)
        {
            // Decide what replaces the cached record. A substantive cached
            // record is never downgraded to a thin (title-only) fresh result:
            // such a result is discarded, the cached record is kept (its
            // language/cast repair counters still advance when a site
            // answered) and written back. Otherwise the fresh record takes
            // the carried-forward language/cast counters and its thin-retry
            // count resolved from the cached record.
            var resolved = ResolveScrapeOutcome(cached, result.Video, result.JavLibraryReached, result.AnySiteReached);
            if (!ReferenceEquals(resolved, result.Video))
            {
                _logger.LogDebug(
                    "Thin scrape result for '{Code}' would downgrade a substantive cached record; keeping the cached record (language retries {Language}, cast retries {Cast})",
                    normalized,
                    resolved.LanguageRetries,
                    resolved.CastRetries);
            }

            JavCache.TryWrite(normalized, resolved, _logger);
            return resolved;
        }
        else if (result.AnySiteReached)
        {
            // Only a *confirmed* miss — at least one site answered and
            // genuinely had nothing — is remembered. Rate limits, bans and
            // other transient failures never poison the cache.
            JavCache.TryWriteNegative(normalized, _logger);
        }
        else
        {
            _logger.LogDebug("All sites failed transiently for '{Code}'; not caching a miss", normalized);
        }

        return result.Video;
    }

    /// <summary>
    /// Reports whether a record carries enough substance to be worth
    /// serving as-is: any of a cover, genres, cast, release date or runtime
    /// beyond the bare title.
    /// </summary>
    private static bool IsSubstantive(JavVideo video) =>
        !string.IsNullOrWhiteSpace(video.CoverUrl)
        || video.Genres.Count > 0
        || video.Actresses.Count > 0
        || video.MaleActors.Count > 0
        || video.ReleaseDate is not null
        || video.RuntimeMinutes is not null;

    /// <summary>
    /// Reports whether a cached record's title is in a different script
    /// than the configured language requests (e.g. a Japanese title while
    /// the plugin language is English), meaning one re-scrape could
    /// upgrade it. Even a single CJK character qualifies — an
    /// English-language library's titles should have none.
    /// </summary>
    private static bool NeedsLanguageRetry(JavVideo video)
    {
        var language = Plugin.EffectiveConfiguration.Language;
        if (string.IsNullOrWhiteSpace(language) || language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return CjkCount(video.Title) > 0;
        }

        return false;
    }

    /// <summary>
    /// Decides whether a cached record may be served without touching the
    /// network. A thin (title-only) record whose bounded thin-retry budget is
    /// spent is served first, whatever its age, title language or cast: more
    /// requests cannot improve it. Otherwise a record whose title still needs
    /// the configured language, or which carries no cast at all, is re-scraped
    /// even when it is fresh and substantive — the bounded retry counters are
    /// what stop a title with no English release, or one no site credits, from
    /// being retried forever. The six-hour grace applies only to thin records
    /// that still have thin-retry budget left.
    /// </summary>
    /// <param name="cached">The cached record.</param>
    /// <param name="withinThinGrace">Whether the record is still within the
    /// thin-record grace window.</param>
    /// <returns><c>true</c> when the cache is the final answer.</returns>
    internal static bool ShouldServeCached(JavVideo cached, bool withinThinGrace)
    {
        if (ThinRetryExhausted(cached))
        {
            return true;
        }

        if (LanguageRetryPending(cached))
        {
            return false;
        }

        if (CastRepairPending(cached))
        {
            return false;
        }

        return IsSubstantive(cached) || withinThinGrace;
    }

    /// <summary>
    /// Reports whether a cached record still needs a language upgrade within
    /// its bounded budget: its title is not in the configured language and
    /// fewer than <see cref="MaxLanguageRetries"/> attempts have been spent.
    /// Once the budget is spent this is <c>false</c> and the record is served
    /// as-is.
    /// </summary>
    /// <param name="video">The cached record.</param>
    /// <returns><c>true</c> when a language retry is still owed.</returns>
    internal static bool LanguageRetryPending(JavVideo video)
        => NeedsLanguageRetry(video) && video.LanguageRetries < MaxLanguageRetries;

    /// <summary>
    /// Reports whether a thin record still has thin-retry budget left. A
    /// substantive record is never pending (its thin budget is irrelevant).
    /// </summary>
    /// <param name="video">The cached record.</param>
    /// <returns><c>true</c> for a thin record with fewer than
    /// <see cref="MaxThinRetries"/> attempts spent.</returns>
    internal static bool ThinRetryPending(JavVideo video)
        => !IsSubstantive(video) && video.ThinRetries < MaxThinRetries;

    /// <summary>
    /// Reports whether a thin record has spent its bounded thin-retry budget
    /// and must now be served as-is, with no further requests for it.
    /// </summary>
    /// <param name="video">The cached record.</param>
    /// <returns><c>true</c> only for a thin record with
    /// <see cref="MaxThinRetries"/> or more attempts spent.</returns>
    internal static bool ThinRetryExhausted(JavVideo video)
        => !IsSubstantive(video) && video.ThinRetries >= MaxThinRetries;

    /// <summary>
    /// Computes the thin-retry count to carry after a re-scrape. The count
    /// advances only when the previously cached record was thin <em>and</em>
    /// at least one site genuinely answered: a round where every site timed
    /// out or was banned could not have produced more data, so it must not
    /// consume the bounded budget. The result never exceeds
    /// <see cref="MaxThinRetries"/>.
    /// </summary>
    /// <param name="cached">The previously cached record being replaced.</param>
    /// <param name="anySiteReached">Whether any site answered this round.</param>
    /// <returns>The thin-retry count to carry into the fresh record.</returns>
    internal static int NextThinRetries(JavVideo cached, bool anySiteReached)
    {
        if (IsSubstantive(cached) || !anySiteReached)
        {
            return cached.ThinRetries;
        }

        return Math.Min(cached.ThinRetries + 1, MaxThinRetries);
    }

    /// <summary>
    /// Computes the thin-retry count to store on a freshly scraped record. A
    /// fresh substantive record resets the budget to zero (it healed). A still
    /// thin record carries the bounded budget forward only when a previously
    /// cached record existed (thin — a substantive cached record is never
    /// replaced by a thin result); a first scrape starts at zero.
    /// </summary>
    /// <param name="cached">Previously cached record, or <c>null</c> on a first scrape.</param>
    /// <param name="fresh">Freshly scraped record.</param>
    /// <param name="anySiteReached">Whether any site answered this round.</param>
    /// <returns>The thin-retry count for the fresh record.</returns>
    internal static int ResolveThinRetries(JavVideo? cached, JavVideo fresh, bool anySiteReached)
    {
        if (IsSubstantive(fresh))
        {
            return 0;
        }

        return cached is null ? 0 : NextThinRetries(cached, anySiteReached);
    }

    /// <summary>
    /// Applies a scrape result to the previously cached record and returns the
    /// record to persist and serve. A substantive cached record is never
    /// downgraded to a thin (title-only) fresh result: the cached record is
    /// preserved, its bounded language/cast retry counters advance with the
    /// normal rules (so the repair that triggered the scrape still makes
    /// progress and eventually stops) and its thin-retry count stays zero.
    /// Otherwise the fresh record takes the carried-forward language/cast
    /// counters and its thin-retry count resolved from the cached budget.
    /// </summary>
    /// <param name="cached">Previously cached record, or <c>null</c> on a first scrape.</param>
    /// <param name="fresh">Freshly scraped record.</param>
    /// <param name="javLibraryReached">Whether JavLibrary answered this round.</param>
    /// <param name="anySiteReached">Whether any site answered this round.</param>
    /// <returns>The record to persist and return to Jellyfin.</returns>
    internal static JavVideo ResolveScrapeOutcome(
        JavVideo? cached,
        JavVideo fresh,
        bool javLibraryReached,
        bool anySiteReached)
    {
        if (cached is not null && IsSubstantive(cached) && !IsSubstantive(fresh))
        {
            cached.LanguageRetries = NextLanguageRetries(cached, javLibraryReached);
            cached.CastRetries = NextCastRetries(cached, anySiteReached);
            cached.ThinRetries = 0;
            return cached;
        }

        if (cached is not null)
        {
            fresh.LanguageRetries = NextLanguageRetries(cached, javLibraryReached);
            fresh.CastRetries = NextCastRetries(cached, anySiteReached);
        }

        fresh.ThinRetries = ResolveThinRetries(cached, fresh, anySiteReached);
        return fresh;
    }

    /// <summary>
    /// Computes the language-retry count to store after a re-scrape. The
    /// count advances only when the cached title still needs the configured
    /// language <em>and</em> JavLibrary — the primary English-title source —
    /// was genuinely reached this round. A re-scrape while JavLibrary is
    /// banned or unreachable could not have produced an English title, so it
    /// must not consume the bounded budget; otherwise a temporary ban would
    /// exhaust the retries and permanently lock in a Japanese title that an
    /// English release does exist for.
    /// </summary>
    /// <param name="cached">The previously cached record being replaced.</param>
    /// <param name="javLibraryReached">Whether JavLibrary answered this round.</param>
    /// <returns>The retry count to carry into the fresh record.</returns>
    internal static int NextLanguageRetries(JavVideo cached, bool javLibraryReached)
        => cached.LanguageRetries + (NeedsLanguageRetry(cached) && javLibraryReached ? 1 : 0);

    /// <summary>
    /// Reports whether a record carries no cast at all — the state that
    /// leaves an item with a title and a cover but nobody to group it under,
    /// so the library shows no actress collections for it.
    /// </summary>
    /// <param name="video">The record to inspect.</param>
    /// <returns><c>true</c> when neither actresses nor male actors are recorded.</returns>
    internal static bool NeedsCastRepair(JavVideo video)
        => video.Actresses.Count == 0 && video.MaleActors.Count == 0;

    /// <summary>
    /// Reports whether a record looks complete enough to be served as-is, yet
    /// carries no cast and still has repair attempts left. Only substantive
    /// records qualify: a thin record (title only) has its own bounded
    /// thin-retry budget, and bypassing it for every title-only scrape would
    /// hammer the sites on every scan.
    /// </summary>
    /// <param name="video">The cached record.</param>
    /// <returns><c>true</c> when a re-scrape could still add cast to a record
    /// that otherwise looks complete.</returns>
    internal static bool CastRepairPending(JavVideo video)
        => IsSubstantive(video)
        && NeedsCastRepair(video)
        && video.CastRetries < MaxCastRetries;

    /// <summary>
    /// Computes the cast-repair count to store after a re-scrape. The count
    /// advances only when the cached record still had no cast <em>and</em> at
    /// least one site genuinely answered: a round where every site timed out
    /// or was banned could not have produced cast, so it must not consume the
    /// bounded budget.
    /// </summary>
    /// <param name="cached">The previously cached record being replaced.</param>
    /// <param name="anySiteReached">Whether any site answered this round.</param>
    /// <returns>The retry count to carry into the fresh record.</returns>
    internal static int NextCastRetries(JavVideo cached, bool anySiteReached)
        => cached.CastRetries + (NeedsCastRepair(cached) && anySiteReached ? 1 : 0);

    /// <summary>
    /// Counts CJK (Japanese/Chinese) characters in a string.
    /// </summary>
    private static int CjkCount(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var count = 0;
        foreach (var ch in text)
        {
            if (ch is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF')
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// The outcome of a multi-site scrape: the merged record when any site
    /// matched, and whether at least one site was genuinely reached (as
    /// opposed to every site being blocked, banned or rate-limited away).
    /// </summary>
    /// <param name="Video">Merged record, or <c>null</c> when nothing matched.</param>
    /// <param name="AnySiteReached"><c>true</c> when at least one site answered.</param>
    /// <param name="JavLibraryReached"><c>true</c> when JavLibrary — the primary
    /// English-title source — genuinely answered (not banned or blocked away).</param>
    private readonly record struct ScrapeOutcome(JavVideo? Video, bool AnySiteReached, bool JavLibraryReached = false);

    /// <summary>
    /// Scrapes every enabled site for the code — up to the configured
    /// maximum number of sites at the same time — and merges their records.
    /// Sites are ranked by priority; banned or unreachable sites are
    /// skipped and the next site in the ranking takes their slot, so the
    /// fan-out always uses the configured budget on sites that can actually
    /// answer. All failures are tolerated per site: a site that is disabled,
    /// banned, blocked or simply missing the code costs nothing — the merge
    /// takes whatever came back.
    /// </summary>
    /// <param name="code">Product code in any casing/padding.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The merged record and whether any site was reached.</returns>
    private async Task<ScrapeOutcome> ScrapeAllSitesAsync(string code, CancellationToken ct)
    {
        // JavLibrary is the baseline (richest parsing, previews); then the
        // other hand-written scrapers; then the generic catalog sites in
        // priority order. Available (non-banned, reachable) sites fill the
        // configured per-code slots.
        var enabled = JavScraperFactory.GetEnabledScrapers();
        var library = JavScraperFactory.GetLibraryScraper();

        var sites = new List<SiteScraper> { library };
        sites.AddRange(enabled.Where(s => !ReferenceEquals(s, library)));

        var cap = Math.Clamp(Plugin.EffectiveConfiguration.MaxSitesPerScrape, 1, 20);
        var selected = sites
            .Where(s => s.IsAvailable)
            .Take(cap)
            .ToList();

        _logger.LogDebug(
            "Scraping {Selected} of {Enabled} enabled sites for '{Code}' (cap {Cap})",
            selected.Count,
            sites.Count,
            code,
            cap);

        // Fan out to every selected site simultaneously, staggered by a
        // short organic offset (0–150 ms per site, like a browser opening
        // tabs one after another) so parallel requests never leave in a
        // perfectly synchronized burst. Each site finds its page, follows
        // candidates and parses on its own. Each site also reports whether
        // it was genuinely reachable (not rate-limited, banned or blocked
        // away), which keeps transient failures from turning into cached
        // "not found" results.
        var tasks = selected
            .Select((s, i) => GuardAsync(
                StaggeredScrapeAsync(s, i, code, ct),
                SiteNameOf(s),
                code))
            .ToList();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        // Merge in priority order: the list is already ranked, so earlier
        // (richer) sites win fields and later sites fill the gaps.
        JavVideo? merged = null;
        var anySiteReached = false;
        var libraryReached = false;
        for (var i = 0; i < results.Length; i++)
        {
            merged = Merge(merged, results[i].Video);
            anySiteReached |= results[i].AnySiteReached;
            libraryReached |= ReferenceEquals(selected[i], library) && results[i].AnySiteReached;
        }

        return new ScrapeOutcome(merged, anySiteReached, libraryReached);
    }

    /// <summary>
    /// Runs one site's scrape after a short organic stagger, so the
    /// simultaneous fan-out does not fire every request at the same
    /// millisecond. The offset is randomized per site and per code —
    /// a machine-identical launch pattern is itself a bot tell.
    /// </summary>
    /// <param name="scraper">The site to scrape.</param>
    /// <param name="index">Position in the fan-out (0-based).</param>
    /// <param name="code">Product code being scraped.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The site's record and whether the site was genuinely reached.</returns>
    private static async Task<(JavVideo? Video, bool SiteReached)> StaggeredScrapeAsync(SiteScraper scraper, int index, string code, CancellationToken ct)
    {
        // 0–150 ms per position, bounded: at most ~2 s with a 20-site cap,
        // keeping the fan-out fast while organic.
        var offsetMs = Random.Shared.Next(0, 150) * (index + 1) / 2;
        if (offsetMs > 0)
        {
            await Task.Delay(offsetMs, ct).ConfigureAwait(false);
        }

        return await scraper.ScrapeWithReachAsync(code, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a scraper's display name without knowing its concrete type.
    /// </summary>
    private static string SiteNameOf(SiteScraper scraper) => scraper.GetType().Name.Replace("Scraper", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// Runs a site scrape, converting any exception into a logged miss so a
    /// single failing site never breaks the whole multi-site merge. When the
    /// site never actually answered (rate-limited, banned or failed on
    /// every request), the failure is flagged so the caller does not cache
    /// the miss.
    /// </summary>
    /// <param name="task">The site task to await.</param>
    /// <param name="site">Site name for logging.</param>
    /// <param name="code">Product code for logging.</param>
    /// <returns>The site's record and whether the site was genuinely reached.</returns>
    private async Task<ScrapeOutcome> GuardAsync(Task<(JavVideo? Video, bool SiteReached)> task, string site, string code)
    {
        try
        {
            var (video, reached) = await task.ConfigureAwait(false);
            return new ScrapeOutcome(video, reached);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{Site} scrape for '{Code}' failed; continuing with other sites", site, code);
            return new ScrapeOutcome(null, false);
        }
    }

    /// <summary>
    /// Merges two scraped records: the primary (higher-priority site) wins
    /// for fields it has; the secondary fills gaps and contributes its
    /// gender-separated cast lists when present. Text fields (title, cast,
    /// maker, director, label) additionally prefer the more Latin-script
    /// variant, so a Japanese-only record from one site is upgraded to the
    /// English form when any other site provides one. Null-safe in either
    /// direction, so a failure on one site costs nothing on the other.
    /// </summary>
    /// <param name="primary">Baseline record (may be <c>null</c>).</param>
    /// <param name="secondary">Additional record (may be <c>null</c>).</param>
    /// <returns>The merged record, or <c>null</c> when both are <c>null</c>.</returns>
    internal static JavVideo? Merge(JavVideo? primary, JavVideo? secondary)
    {
        if (primary is null)
        {
            return secondary;
        }

        if (secondary is null)
        {
            return primary;
        }

        // A title that is nothing but the product code carries no
        // information: "MIAB492" must never displace a real title from
        // another site. Such a value only stands in when no site supplied
        // anything better.
        primary.Title = PreferTitle(primary.Title, secondary.Title, primary.Code.Length > 0 ? primary.Code : secondary.Code);
        primary.VideoId = FirstNonEmpty(primary.VideoId ?? string.Empty, secondary.VideoId ?? string.Empty);
        primary.ReleaseDate ??= secondary.ReleaseDate;
        primary.RuntimeMinutes ??= secondary.RuntimeMinutes;
        primary.Maker = PreferLatinText(primary.Maker, secondary.Maker);
        primary.Director = PreferLatinText(primary.Director, secondary.Director);
        primary.Label = PreferLatinText(primary.Label, secondary.Label);
        primary.CoverUrl ??= secondary.CoverUrl;

        // Performer photos: first site to provide a photo for a name wins;
        // later sites only fill names that are still missing one.
        foreach (var (name, url) in secondary.PersonImageUrls)
        {
            primary.PersonImageUrls.TryAdd(name, url);
        }

        // The same for the fragments that map a performer onto a portrait,
        // so a record whose photo map came from another site can still be
        // resolved back to that site's image.
        foreach (var (name, hint) in secondary.PersonImageNameHints)
        {
            primary.PersonImageNameHints.TryAdd(name, hint);
        }

        foreach (var (name, starId) in secondary.CastStarIds)
        {
            primary.CastStarIds.TryAdd(name, starId);
        }

        // Profile-page links from later sources feed performer portraits and
        // alias enrichment; the primary source (JavLibrary) usually has none.
        foreach (var (name, profileUrl) in secondary.PersonProfiles)
        {
            primary.PersonProfiles.TryAdd(name, profileUrl);
        }

        if (primary.Genres.Count == 0 && secondary.Genres.Count > 0)
        {
            primary.Genres = [.. secondary.Genres];
        }

        // Gender-separated lists from gender-aware sites replace the
        // unseparated cast whenever available; otherwise keep what the
        // primary had. Names prefer the Latin-script variant, so Japanese
        // names are upgraded to romanized forms when a site has them.
        if (secondary.Actresses.Count > 0)
        {
            primary.Actresses = primary.Actresses.Count == 0 || CjkRatio(primary.Actresses) > CjkRatio(secondary.Actresses)
                ? [.. secondary.Actresses]
                : primary.Actresses;
        }

        if (secondary.MaleActors.Count > 0
            && (primary.MaleActors.Count == 0 || CjkRatio(primary.MaleActors) > CjkRatio(secondary.MaleActors)))
        {
            primary.MaleActors = [.. secondary.MaleActors];
        }

        if (primary.PreviewUrls.Count == 0 && secondary.PreviewUrls.Count > 0)
        {
            primary.PreviewUrls = [.. secondary.PreviewUrls];
        }

        return primary;

        static string FirstNonEmpty(string a, string b) =>
            string.IsNullOrWhiteSpace(a) ? b : a;

        // ---- Title preference ----

        // Picks the more useful of two scraped titles. Preference order:
        //   1. a real title beats a bare product code,
        //   2. the less Japanese of the two (an English library should not
        //      keep a Japanese-only title when another site has English),
        //   3. otherwise the existing value (earlier site = higher priority).
        static string PreferTitle(string a, string b, string code)
        {
            if (string.IsNullOrWhiteSpace(a))
            {
                return b;
            }

            if (string.IsNullOrWhiteSpace(b))
            {
                return a;
            }

            var aIsCode = IsBareCode(a, code);
            var bIsCode = IsBareCode(b, code);
            if (aIsCode != bIsCode)
            {
                return aIsCode ? b : a;
            }

            return TextCjkRatio(a) > TextCjkRatio(b) ? b : a;
        }

        // Reports whether a title carries nothing but the product code,
        // ignoring case, spacing and the dash ("MIAB492", "miab-492",
        // "MIAB 492", "MIAB-492").
        static bool IsBareCode(string title, string code)
        {
            var compactTitle = Compact(title);
            if (compactTitle.Length == 0)
            {
                return false;
            }

            var compactCode = Compact(code);
            return compactCode.Length > 0 && compactTitle == compactCode;
        }

        // Lower-cases and drops everything that is not a letter or digit.
        static string Compact(string value)
            => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        // ---- Latin-script preference ----

        static string PreferLatinText(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a))
            {
                return b;
            }

            if (string.IsNullOrWhiteSpace(b))
            {
                return a;
            }

            return TextCjkRatio(a) > TextCjkRatio(b) ? b : a;
        }

        static double TextCjkRatio(string text) =>
            CjkCount(text) / (double)Math.Max(1, text.Length);

        static double CjkRatio(IReadOnlyList<string> values)
        {
            if (values.Count == 0)
            {
                return 0;
            }

            return values.Average(v => TextCjkRatio(v));
        }

        static int CjkCount(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            var count = 0;
            foreach (var ch in text)
            {
                if (ch is >= '\u3040' and <= '\u30FF'      // Hiragana + Katakana.
                    or >= '\u3400' and <= '\u4DBF'        // CJK extension A.
                    or >= '\u4E00' and <= '\u9FFF'         // CJK unified.
                    or >= '\uFF66' and <= '\uFF9D')        // Halfwidth Katakana.
                {
                    count++;
                }
            }

            return count;
        }
    }
}
