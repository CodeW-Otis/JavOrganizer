using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// File-backed JSON cache of scraped <see cref="JavVideo"/> records, stored
/// under the plugin data folder. Failures are logged at debug level and never
/// thrown, so a broken cache never breaks a metadata refresh.
/// </summary>
/// <remarks>
/// <para>An in-memory <c>videoId → file</c> index is built lazily on first use
/// and refreshed when a write adds a record the index has not seen. This keeps
/// the image provider's per-request lookup at O(1) instead of deserializing
/// the whole cache directory each time.</para>
/// <para>Successful scrapes stay fresh for <see cref="PluginConfiguration.CacheHours"/>
/// (default 30 days). "Not found" results are remembered in marker files for
/// <see cref="PluginConfiguration.NegativeCacheHours"/> (default 7 days), so
/// a library full of unmatched files does not hammer the sites on every
/// library scan — only genuinely new files trigger new lookups.</para>
/// <para>Every cache file is written to a unique temporary file in the cache
/// directory and then renamed over the target, so readers only ever see a
/// complete record. Mutations for one code (record write, negative marker,
/// purge, expired-file cleanup) are serialized by a striped per-code lock;
/// readers open files with shared delete so an atomic replace is never
/// blocked. Lock order is always code lock first, then the index lock briefly
/// — never the other way round, and never while doing network IO.</para>
/// </remarks>
internal static class JavCache
{
    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = false };

    // Per-code stripes serialize cache-file mutations for the same normalized
    // code. The same code always maps to the same stripe; unrelated codes
    // normally use different stripes and proceed concurrently.
    private const int CodeLockStripeCount = 64;
    private static readonly object[] CodeLocks = CreateCodeLocks();
    private static readonly object IndexLock = new();
    private static Dictionary<string, string> _videoIdIndex = new(StringComparer.OrdinalIgnoreCase);

    private const string NegativeMarker = "-";

    /// <summary>
    /// Minimum age before a leftover temporary file in the cache folder (or
    /// its <c>profiles</c> subfolder) is considered crash debris that the
    /// scheduled cleanup may delete. Real atomic writes finish in seconds, so
    /// an hour-old temporary file cannot belong to a live write; fresh
    /// temporary files are always kept so a concurrent write is safe.
    /// </summary>
    internal static readonly TimeSpan StaleTempMaxAge = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets the directory holding cached <see cref="JavVideo"/> JSON files.
    /// </summary>
    internal static string CacheDir => Plugin.Instance?.CacheDirectory
        ?? Path.Combine(Path.GetTempPath(), "JavOrganizer", "cache");

    /// <summary>
    /// Reads a fresh cached record for the code; stale entries are removed.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The cached record, or <c>null</c> when missing or stale.</returns>
    internal static JavVideo? TryRead(string normalizedCode, ILogger logger)
    {
        try
        {
            var file = CacheFile(normalizedCode);
            if (!File.Exists(file))
            {
                return null;
            }

            var maxAge = MaxAge;
            if (IsCacheRecordExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, maxAge))
            {
                DeleteRecordFileIfExpired(file, normalizedCode, maxAge);
                if (!File.Exists(file))
                {
                    return null;
                }

                // A writer refreshed the record while we waited for the code
                // lock; fall through and read the fresh record instead.
            }

            using var stream = OpenForSharedRead(file);
            return JsonSerializer.Deserialize<JavVideo>(stream, ReadOptions);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed reading cache entry for '{Code}'", normalizedCode);
            return null;
        }
    }

    /// <summary>
    /// Persists a scraped record to the cache directory as compact JSON and
    /// records its video id in the lookup index.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <param name="video">The record to store.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    internal static void TryWrite(string normalizedCode, JavVideo video, ILogger logger)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var file = CacheFile(normalizedCode);
            var json = JsonSerializer.Serialize(video, WriteOptions);

            // Serialize all mutations of this code, then replace the record
            // atomically and refresh this file's video-id entries under the
            // same code lock (code lock first, IndexLock only briefly).
            lock (CodeLock(normalizedCode))
            {
                WriteAllTextAtomic(file, json);
                DeleteNegativeMarkerUnlocked(normalizedCode);

                lock (IndexLock)
                {
                    // An overwritten record may have a different (or empty)
                    // video id: old ids pointing at this file must stop
                    // resolving, so drop them before adding the new one.
                    RemoveIndexEntriesForFileLocked(file);
                    if (!string.IsNullOrWhiteSpace(video.VideoId))
                    {
                        _videoIdIndex[video.VideoId] = file;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed writing cache entry for '{Code}'", normalizedCode);
        }
    }

    /// <summary>
    /// Remembers that no site had data for the code, so repeated library
    /// scans skip it until the negative entry expires.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    internal static void TryWriteNegative(string normalizedCode, ILogger logger)
        => TryWriteNegative(normalizedCode, logger, NegativeMaxAge);

    /// <summary>
    /// Records a "not found" marker for the code using the supplied lifetime.
    /// A non-positive lifetime disables negative caching: no marker is written
    /// and any existing marker for the code is removed.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="maxAge">How long the marker stays fresh; zero or less disables negative caching.</param>
    internal static void TryWriteNegative(string normalizedCode, ILogger logger, TimeSpan maxAge)
    {
        try
        {
            lock (CodeLock(normalizedCode))
            {
                if (maxAge <= TimeSpan.Zero)
                {
                    // Negative caching is disabled: a marker would be
                    // meaningless, so make sure no earlier marker survives.
                    DeleteNegativeMarkerUnlocked(normalizedCode);
                    return;
                }

                Directory.CreateDirectory(CacheDir);
                WriteAllTextAtomic(NegativeFile(normalizedCode), DateTime.UtcNow.ToString("O"));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed writing negative cache entry for '{Code}'", normalizedCode);
        }
    }

    /// <summary>
    /// Reports whether a recent "not found" marker exists for the code.
    /// Expired markers are removed.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns><c>true</c> when the code was recently looked up and not found.</returns>
    internal static bool IsRecentlyNotFound(string normalizedCode, ILogger logger)
        => IsRecentlyNotFound(normalizedCode, logger, NegativeMaxAge);

    /// <summary>
    /// Reports whether a fresh "not found" marker exists for the code using
    /// the supplied lifetime. Markers that have reached the end of their
    /// lifetime are removed. A non-positive lifetime disables negative
    /// caching: the result is always <c>false</c> and any existing marker for
    /// the code is removed (cleaning up markers left by an earlier setting).
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="maxAge">How long a marker stays fresh; zero or less disables negative caching.</param>
    /// <returns><c>true</c> only when negative caching is enabled and the marker is still fresh.</returns>
    internal static bool IsRecentlyNotFound(string normalizedCode, ILogger logger, TimeSpan maxAge)
    {
        try
        {
            if (maxAge <= TimeSpan.Zero)
            {
                // Disabled: never honor (or leave behind) a negative marker.
                lock (CodeLock(normalizedCode))
                {
                    DeleteNegativeMarkerUnlocked(normalizedCode);
                }

                return false;
            }

            var file = NegativeFile(normalizedCode);
            if (!File.Exists(file))
            {
                return false;
            }

            if (!IsNegativeMarkerExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, maxAge))
            {
                return true;
            }

            // Expired (or being replaced): decide and delete under the code
            // lock, re-checking there so a marker refreshed by a concurrent
            // writer between the first check and the lock is never removed.
            lock (CodeLock(normalizedCode))
            {
                if (File.Exists(file) && !IsNegativeMarkerExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, maxAge))
                {
                    return true;
                }

                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                return false;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed reading negative cache entry for '{Code}'", normalizedCode);
            return false;
        }
    }

    /// <summary>
    /// Reports whether a negative marker last written at
    /// <paramref name="lastWriteUtc"/> has reached the end of its lifetime at
    /// <paramref name="nowUtc"/>: a marker is fresh while its age is at most
    /// <paramref name="maxAge"/> and expired once its age is strictly greater
    /// than that (the same strict boundary the cleanup task has always used).
    /// A non-positive lifetime disables negative caching, so every marker
    /// counts as expired and is cleaned up.
    /// </summary>
    /// <param name="lastWriteUtc">Marker write time in UTC.</param>
    /// <param name="nowUtc">Current time in UTC.</param>
    /// <param name="maxAge">How long a marker stays fresh; zero or less disables negative caching.</param>
    /// <returns><c>true</c> when the marker is expired or negative caching is disabled.</returns>
    internal static bool IsNegativeMarkerExpired(DateTime lastWriteUtc, DateTime nowUtc, TimeSpan maxAge)
        => maxAge <= TimeSpan.Zero || nowUtc - lastWriteUtc > maxAge;

    /// <summary>
    /// Finds the cached record with the given site video id, used by the
    /// image provider to resolve cover URLs. O(1) via the in-memory index,
    /// with a one-time directory scan as fallback.
    /// </summary>
    /// <param name="videoId">Site internal video id.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The cached record, or <c>null</c> when not present.</returns>
    internal static JavVideo? FindByVideoId(string? videoId, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return null;
        }

        try
        {
            // Fast path: the id is already indexed. Take the file path under
            // the index lock, then read the file outside it (IndexLock is
            // never held during IO).
            string? indexed;
            lock (IndexLock)
            {
                _videoIdIndex.TryGetValue(videoId, out indexed);
            }

            if (indexed is not null)
            {
                var cached = TryReadFileFresh(indexed, logger);

                // The index can lag behind a concurrent replace/purge: only
                // trust the indexed file when the record read from it still
                // carries the requested video id.
                if (cached is not null && string.Equals(cached.VideoId, videoId, StringComparison.OrdinalIgnoreCase))
                {
                    return cached;
                }
            }

            // Slow path (first lookup after a server restart, or a stale or
            // missing index entry): scan the directory to find the record, then
            // repair the in-memory index for this id so subsequent lookups take
            // the fast path instead of scanning again.
            var file = FindFileByVideoId(videoId, logger);
            if (file is null)
            {
                return null;
            }

            var result = TryReadFileFresh(file, logger);
            if (result is null || !string.Equals(result.VideoId, videoId, StringComparison.OrdinalIgnoreCase))
            {
                // The scanned file is unreadable, expired or no longer carries
                // this id: never repair the index from a record that cannot be
                // served.
                return null;
            }

            lock (IndexLock)
            {
                _videoIdIndex[videoId] = file;
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed cache lookup for video id '{Id}'", videoId);
            return null;
        }
    }

    /// <summary>
    /// Scans the cache directory once and builds the videoId → file index.
    /// Only the header of each record is deserialized; expired records are
    /// skipped so a cover is never served from a stale entry.
    /// </summary>
    /// <param name="videoId">The video id being looked up.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The file holding the record, or <c>null</c> when absent.</returns>
    private static string? FindFileByVideoId(string videoId, ILogger logger)
    {
        if (!Directory.Exists(CacheDir))
        {
            return null;
        }

        var maxAge = MaxAge;
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? found = null;

        foreach (var file in Directory.EnumerateFiles(CacheDir, "*.json"))
        {
            try
            {
                if (maxAge > TimeSpan.Zero && File.GetLastWriteTimeUtc(file) + maxAge < DateTime.UtcNow)
                {
                    continue;
                }

                using var stream = OpenForSharedRead(file);
                var candidate = JsonSerializer.Deserialize<JavVideo>(stream, ReadOptions);
                if (candidate is null || string.IsNullOrWhiteSpace(candidate.VideoId))
                {
                    continue;
                }

                index[candidate.VideoId] = file;
                if (string.Equals(candidate.VideoId, videoId, StringComparison.OrdinalIgnoreCase))
                {
                    found = file;
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Skipping unreadable cache file '{File}'", file);
            }
        }

        lock (IndexLock)
        {
            // Merge into the live dictionary instead of replacing it: an
            // entry a concurrent TryWrite added while this scan was running
            // must not be lost. TryAdd only fills ids the live index does not
            // know yet; existing entries are kept (the VideoId verification in
            // FindByVideoId guards against any stale mapping).
            foreach (var (id, file) in index)
            {
                _videoIdIndex.TryAdd(id, file);
            }
        }

        return found;
    }

    /// <summary>
    /// Reads one cache file if it exists and is not expired.
    /// </summary>
    /// <param name="file">Absolute path of the cache file.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="ignoreAge">When set, an expired record is still returned.</param>
    /// <returns>The record, or <c>null</c> when missing or stale.</returns>
    private static JavVideo? TryReadFileFresh(string file, ILogger logger, bool ignoreAge = false)
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            var maxAge = MaxAge;
            if (!ignoreAge && maxAge > TimeSpan.Zero && File.GetLastWriteTimeUtc(file) + maxAge < DateTime.UtcNow)
            {
                return null;
            }

            using var stream = OpenForSharedRead(file);
            return JsonSerializer.Deserialize<JavVideo>(stream, ReadOptions);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed reading cache file '{File}'", file);
            return null;
        }
    }

    /// <summary>
    /// Clears negative "not found" markers belonging to the given items.
    /// With <paramref name="includeFresh"/> false (a normal scan) only
    /// expired markers are removed, so a fresh miss keeps being honored until
    /// its lifetime ends. With <paramref name="includeFresh"/> true
    /// (clear-all mode) every marker for a pending code is removed; the scan
    /// trigger's deep path does not use this sweep, it purges each item's
    /// cache and marker individually. When negative caching is disabled
    /// (<c>NegativeCacheHours &lt;= 0</c>) markers are meaningless, so every
    /// matching marker is removed either way.
    /// </summary>
    /// <param name="items">Library items still missing metadata.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="includeFresh"><c>true</c> to remove fresh markers too (clear-all mode); <c>false</c> to keep fresh markers (normal scan).</param>
    /// <returns>The number of markers removed.</returns>
    internal static int SweepNegativeMarkersFor(
        IEnumerable<MediaBrowser.Controller.Entities.BaseItem> items,
        ILogger logger,
        bool includeFresh)
        => SweepNegativeMarkersFor(items, logger, includeFresh, NegativeMaxAge);

    /// <summary>
    /// Clears negative markers for pending items using an explicit
    /// negative-marker lifetime. A non-positive lifetime disables negative
    /// caching, so every matching marker is removed even when
    /// <paramref name="includeFresh"/> is false.
    /// </summary>
    /// <param name="items">Library items still missing metadata.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="includeFresh"><c>true</c> to remove fresh markers too; <c>false</c> to keep fresh markers.</param>
    /// <param name="negativeMaxAge">How long a marker stays fresh; zero or less disables negative caching.</param>
    /// <returns>The number of markers removed.</returns>
    internal static int SweepNegativeMarkersFor(
        IEnumerable<MediaBrowser.Controller.Entities.BaseItem> items,
        ILogger logger,
        bool includeFresh,
        TimeSpan negativeMaxAge)
    {
        var swept = 0;
        try
        {
            if (!Directory.Exists(CacheDir))
            {
                return 0;
            }

            // Collect the normalized codes of every pending item once.
            var pendingCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var code = JavCodeParser.ExtractCode(item.Path) ?? JavCodeParser.ExtractCode(item.Name);
                if (code is null)
                {
                    continue;
                }

                var normalized = JavCodeParser.Normalize(code);
                if (normalized.Length > 0)
                {
                    pendingCodes.Add(normalized);
                }
            }

            var removeAll = includeFresh || negativeMaxAge <= TimeSpan.Zero;

            foreach (var file in Directory.EnumerateFiles(CacheDir, "-*.missing"))
            {
                var code = Path.GetFileNameWithoutExtension(file).TrimStart('-');
                if (!pendingCodes.Contains(code))
                {
                    continue;
                }

                try
                {
                    // Decide and delete per marker under that code's lock:
                    // a marker refreshed by a concurrent TryWriteNegative
                    // between the scan and the lock is re-checked and kept
                    // by a non-clear sweep. Locks are never held while
                    // enumerating unrelated files.
                    if (SweepMarkerUnderLock(file, code, negativeMaxAge, removeAll))
                    {
                        swept++;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed sweeping negative marker '{File}'", file);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed sweeping negative markers");
        }

        return swept;
    }

    /// <summary>
    /// Deletes one negative marker file only if the decision still holds once
    /// the code lock is held, so a marker refreshed by a concurrent
    /// <see cref="TryWriteNegative(string, ILogger, TimeSpan)"/> is never
    /// removed by a non-clear sweep. Clear-all mode
    /// (<paramref name="removeAll"/>) removes any marker that exists when the
    /// lock is acquired; a later write waits for the lock and then writes a
    /// fresh marker that survives.
    /// </summary>
    /// <param name="file">Marker file path.</param>
    /// <param name="normalizedCode">Cache key of the marker (selects the code lock).</param>
    /// <param name="negativeMaxAge">Marker lifetime; zero or less disables negative caching.</param>
    /// <param name="removeAll"><c>true</c> for clear-all mode; <c>false</c> to remove only expired markers.</param>
    /// <returns><c>true</c> when this call actually deleted the marker.</returns>
    internal static bool SweepMarkerUnderLock(string file, string normalizedCode, TimeSpan negativeMaxAge, bool removeAll)
    {
        lock (CodeLock(normalizedCode))
        {
            if (!File.Exists(file))
            {
                return false;
            }

            if (!removeAll && !IsNegativeMarkerExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, negativeMaxAge))
            {
                // Fresh miss: a normal scan keeps honoring the negative cache;
                // only clear-all mode or expiry removes it.
                return false;
            }

            File.Delete(file);
            return true;
        }
    }

    /// <summary>One observed (name, star id, photo URL) triple from a cached record.</summary>
    /// <param name="Name">Performer credit name as stored in the record.</param>
    /// <param name="StarId">The record's star id for this name, or <c>null</c> when the record carries none.</param>
    /// <param name="Url">Photo URL observed for the name.</param>
    internal readonly record struct PersonPhotoObservation(string Name, string? StarId, string Url);

    /// <summary>
    /// Provenance-aware performer identity index built from cached records:
    /// which names map to a single star id (<see cref="StarIdsByName"/>), which
    /// names were seen with conflicting star ids (<see cref="ConflictedNames"/>),
    /// every photo observation with the star id of the record it came from
    /// (<see cref="Observations"/>), a deterministic photo per non-conflicted
    /// name (<see cref="Photos"/>) and the star-id-based alias map.
    /// </summary>
    internal sealed class PersonIdentityIndex
    {
        /// <summary>Initializes a new instance of the <see cref="PersonIdentityIndex"/> class.</summary>
        /// <param name="photos">Name → deterministic photo URL; conflicted names are absent.</param>
        /// <param name="starIdsByName">Name → the single star id observed for it; conflicted names are absent.</param>
        /// <param name="conflictedNames">Names observed with more than one distinct star id.</param>
        /// <param name="aliases">Raw spelling → canonical name (conflicted names excluded).</param>
        /// <param name="observations">Every photo observation with its record's star id.</param>
        public PersonIdentityIndex(
            Dictionary<string, string> photos,
            Dictionary<string, string> starIdsByName,
            HashSet<string> conflictedNames,
            Dictionary<string, string> aliases,
            List<PersonPhotoObservation> observations)
        {
            Photos = photos;
            StarIdsByName = starIdsByName;
            ConflictedNames = conflictedNames;
            Aliases = aliases;
            Observations = observations;
        }

        /// <summary>Gets a deterministic photo URL per name; conflicted names are absent.</summary>
        public Dictionary<string, string> Photos { get; }

        /// <summary>Gets the single star id per unambiguous name; conflicted names are absent.</summary>
        public Dictionary<string, string> StarIdsByName { get; }

        /// <summary>Gets names observed with more than one distinct star id.</summary>
        public HashSet<string> ConflictedNames { get; }

        /// <summary>Gets the raw spelling → canonical display name alias map.</summary>
        public Dictionary<string, string> Aliases { get; }

        /// <summary>Gets every photo observation together with its record's star id.</summary>
        public List<PersonPhotoObservation> Observations { get; }
    }

    /// <summary>
    /// All performer indexes the collections task needs, built from a single
    /// pass over the cache directory.
    /// </summary>
    /// <param name="Gender">Person name → "female"/"male".</param>
    /// <param name="Alias">Performer spelling → the display name kept for it.</param>
    /// <param name="Photos">Person name → portrait URL (provenance-aware, conflicted names absent).</param>
    /// <param name="Profiles">Performer name → profile-page URL.</param>
    /// <param name="StarIds">Performer name → its single star id (conflicted names absent).</param>
    /// <param name="Identity">The full provenance-aware identity index.</param>
    internal readonly record struct PerformerIndexes(
        Dictionary<string, string> Gender,
        Dictionary<string, string> Alias,
        Dictionary<string, string> Photos,
        Dictionary<string, string> Profiles,
        Dictionary<string, string> StarIds,
        PersonIdentityIndex Identity);

    /// <summary>
    /// Builds every performer index the collections task needs in one cache
    /// pass: gender, name aliases, star ids and portrait URLs all come from
    /// the same records, and reading a few hundred of them three times
    /// dominated the task's startup.
    /// </summary>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>All performer indexes.</returns>
    internal static PerformerIndexes LoadIndexes(ILogger logger)
    {
        var records = ReadAllRecords(logger);
        var identity = BuildPersonIdentityIndex(records);
        return new PerformerIndexes(
            BuildGenderIndex(records),
            identity.Aliases,
            identity.Photos,
            BuildProfileIndex(records),
            identity.StarIdsByName,
            identity);
    }

    /// <summary>
    /// Builds a performer name → profile-page URL index. When two sites list
    /// the same spelling, the one matching the record's own gender wins:
    /// AvDanYuWiki for male cast, JavTrailers for female cast.
    /// </summary>
    /// <param name="records">Cached records.</param>
    /// <returns>One profile URL per performer name.</returns>
    internal static Dictionary<string, string> BuildProfileIndex(IEnumerable<JavVideo> records)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            var maleNames = new HashSet<string>(record.MaleActors, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, url) in record.PersonProfiles)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                var preferredHost = maleNames.Contains(name) ? "avdanyuwiki" : "javtrailers";
                if (!index.TryGetValue(name, out var existing))
                {
                    index[name] = url;
                    continue;
                }

                // Never let a profile from the site that does not label this
                // performer's gender overwrite one from the site that does.
                if (!existing.Contains(preferredHost, StringComparison.OrdinalIgnoreCase)
                    && url.Contains(preferredHost, StringComparison.OrdinalIgnoreCase))
                {
                    index[name] = url;
                }
            }
        }

        return index;
    }

    /// <summary>Reads every cached scrape record once.</summary>
    /// <param name="logger">Logger for unreadable files.</param>
    /// <returns>The readable records.</returns>
    private static List<JavVideo> ReadAllRecords(ILogger logger)
    {
        var records = new List<JavVideo>();
        try
        {
            if (!Directory.Exists(CacheDir))
            {
                return records;
            }

            foreach (var file in Directory.EnumerateFiles(CacheDir, "*.json"))
            {
                try
                {
                    using var stream = OpenForSharedRead(file);
                    if (JsonSerializer.Deserialize<JavVideo>(stream, ReadOptions) is { } record)
                    {
                        records.Add(record);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Skipping unreadable cache file '{File}'", file);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed reading the scrape cache");
        }

        return records;
    }

    /// <summary>
    /// Builds a person-name → gender index ("female"/"male") from every
    /// cached scrape record. Used by the collections task, which needs gender
    /// knowledge for the entire library at once.
    /// </summary>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>Person name to gender mapping; names of unclear gender are absent.</returns>
    internal static Dictionary<string, string> LoadGenderIndex(ILogger logger)
        => BuildGenderIndex(ReadAllRecords(logger));

    /// <summary>Builds the gender index from already-read records.</summary>
    /// <param name="records">Cached records.</param>
    /// <returns>Person name to gender mapping.</returns>
    internal static Dictionary<string, string> BuildGenderIndex(IEnumerable<JavVideo> records)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            foreach (var actress in record.Actresses)
            {
                index.TryAdd(actress, "female");
            }

            foreach (var actor in record.MaleActors)
            {
                index.TryAdd(actor, "male");
            }
        }

        return index;
    }

    /// <summary>Builds the person-image index from already-read records.</summary>
    /// <param name="records">Cached records.</param>
    /// <returns>Person name → portrait URL.</returns>
    internal static Dictionary<string, string> BuildPersonImageIndex(IEnumerable<JavVideo> records)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            foreach (var (name, url) in record.PersonImageUrls)
            {
                if (!string.IsNullOrWhiteSpace(url))
                {
                    index.TryAdd(name, url);
                }
            }

            // Records written before performer photos existed carry no photo
            // map of their own, but they do name their cast — and the
            // portraits the page embedded were kept. Replay the match for
            // every performer so those records give up their photos too.
            foreach (var name in record.Actresses.Concat(record.MaleActors))
            {
                if (index.ContainsKey(name))
                {
                    continue;
                }

                var url = SiteScraper.PersonImageFor(record, name);
                if (!string.IsNullOrWhiteSpace(url))
                {
                    index[name] = url!;
                }
            }
        }

        return index;
    }

    /// <summary>
    /// Builds a raw-name → canonical-name index from every cached scrape
    /// record, joining spellings the sites themselves identify as one
    /// performer: two names that share a star-page id are one person, such as
    /// "Yua Mikami" and "Yua Mikami（三上悠亜）".
    /// </summary>
    /// <remarks>
    /// Only a shared star id joins two names. Text similarity alone would weld
    /// different performers together whenever they share a romanization
    /// ("Aoi（葵）" and "Aoi（あおい）" are the case the site's own ids separate).
    /// </remarks>
    /// <param name="logger">Logger for unreadable cache files.</param>
    /// <returns>Mergeable name → the display name kept for the group.</returns>
    internal static Dictionary<string, string> LoadAliasIndex(ILogger logger)
        => BuildAliasIndex(ReadAllRecords(logger));

    /// <summary>
    /// Computes the name → canonical-name map from the records' cast star ids.
    /// </summary>
    /// <param name="records">Cached scrape records.</param>
    /// <returns>Only names that have at least one alias; others are absent.</returns>
    internal static Dictionary<string, string> BuildAliasIndex(IEnumerable<JavVideo> records)
    {
        // A name seen with more than one distinct star id credits different
        // performers (two people sharing a romanized spelling): it must never
        // join a star group, become an alias of either identity, or be chosen
        // as a canonical name.
        var conflicted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var firstStarByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            foreach (var (name, starId) in record.CastStarIds)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(starId))
                {
                    continue;
                }

                var trimmedName = name.Trim();
                var trimmedStar = starId.Trim();
                if (firstStarByName.TryGetValue(trimmedName, out var knownStar))
                {
                    if (!string.Equals(knownStar, trimmedStar, StringComparison.Ordinal))
                    {
                        conflicted.Add(trimmedName);
                    }
                }
                else
                {
                    firstStarByName[trimmedName] = trimmedStar;
                }
            }
        }

        var namesByStar = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            foreach (var (name, starId) in record.CastStarIds)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(starId))
                {
                    continue;
                }

                var trimmedName = name.Trim();
                var trimmedStar = starId.Trim();
                if (conflicted.Contains(trimmedName))
                {
                    continue;
                }

                if (!namesByStar.TryGetValue(trimmedStar, out var names))
                {
                    namesByStar[trimmedStar] = names = [];
                }

                if (!names.Contains(trimmedName, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(trimmedName);
                }
            }
        }

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var names in namesByStar.Values)
        {
            if (names.Count < 2)
            {
                continue;
            }

            // Keep the plainest spelling as the visible name: fewest CJK
            // characters first (a Latin credit over the same name with an
            // alternate script), then the shortest, then a stable tie-break.
            var canonical = names
                .OrderBy(CjkRatio)
                .ThenBy(n => n.Length)
                .ThenBy(n => n, StringComparer.Ordinal)
                .First();

            foreach (var name in names)
            {
                if (!string.Equals(name, canonical, StringComparison.Ordinal))
                {
                    aliases[name] = canonical;
                }
            }
        }

        return aliases;
    }

    /// <summary>
    /// Counts CJK characters as a fraction of the name's length, so a Latin
    /// credit sorts ahead of the same name carrying a Japanese or Chinese
    /// alternate script.
    /// </summary>
    /// <param name="name">Performer name.</param>
    /// <returns>0 for a Latin-only name, up to 1 for an all-CJK one.</returns>
    private static double CjkRatio(string name)
    {
        if (name.Length == 0)
        {
            return 0;
        }

        var cjk = 0;
        foreach (var ch in name)
        {
            if (ch is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF')
            {
                cjk++;
            }
        }

        return (double)cjk / name.Length;
    }

    /// <summary>
    /// Builds a person-name → photo-URL index from every cached scrape
    /// record, in one directory pass. Used by the person image provider to
    /// serve performer photos for people whose items Jellyfin has no image
    /// for, and by the collections task to poster the person collections.
    /// </summary>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>Person name to photo URL mapping; names without a known
    /// photo are absent.</returns>
    internal static Dictionary<string, string> LoadPersonImageIndex(ILogger logger)
        => BuildPersonImageIndex(ReadAllRecords(logger));

    /// <summary>
    /// Loads the provenance-aware performer identity index (photos with their
    /// record's star id, firm star ids, conflicted names and aliases) from
    /// every cached scrape record in one directory pass. Used by the person
    /// image provider so a photo is never served for a namesake.
    /// </summary>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The identity index.</returns>
    internal static PersonIdentityIndex LoadPersonIdentityIndex(ILogger logger)
        => BuildPersonIdentityIndex(ReadAllRecords(logger));

    /// <summary>
    /// Builds the provenance-aware performer identity index from cached
    /// records. Every photo observation carries the star id its own record
    /// assigned to that name (or <c>null</c> when the record carried none), so
    /// a photo can never be attributed to a different star id. A name observed
    /// with more than one distinct star id is conflicted: it gets no photo in
    /// <see cref="PersonIdentityIndex.Photos"/>, no firm star id, no alias, and
    /// is still reported in <see cref="PersonIdentityIndex.ConflictedNames"/> so
    /// callers treat it as an ambiguity rather than picking a photo.
    /// </summary>
    /// <param name="records">Cached scrape records.</param>
    /// <returns>The identity index.</returns>
    internal static PersonIdentityIndex BuildPersonIdentityIndex(IEnumerable<JavVideo> records)
    {
        var list = records as IReadOnlyList<JavVideo> ?? records.ToList();

        // Pass 1: which star ids has each name been credited with?
        var starIdsByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var conflictedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in list)
        {
            foreach (var (rawName, rawStarId) in record.CastStarIds)
            {
                if (string.IsNullOrWhiteSpace(rawName) || string.IsNullOrWhiteSpace(rawStarId))
                {
                    continue;
                }

                var name = rawName.Trim();
                var starId = rawStarId.Trim();
                if (starIdsByName.TryGetValue(name, out var knownStar))
                {
                    if (!string.Equals(knownStar, starId, StringComparison.Ordinal))
                    {
                        conflictedNames.Add(name);
                    }
                }
                else
                {
                    starIdsByName[name] = starId;
                }
            }
        }

        foreach (var name in conflictedNames)
        {
            starIdsByName.Remove(name);
        }

        // Pass 2: every photo observation with its own record's star id.
        var observations = new List<PersonPhotoObservation>();
        foreach (var record in list)
        {
            string? StarFor(string name)
                => record.CastStarIds.TryGetValue(name, out var starId) && !string.IsNullOrWhiteSpace(starId)
                    ? starId.Trim()
                    : null;

            var namesWithMappedPhoto = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawName, rawUrl) in record.PersonImageUrls)
            {
                if (string.IsNullOrWhiteSpace(rawName) || string.IsNullOrWhiteSpace(rawUrl))
                {
                    continue;
                }

                var name = rawName.Trim();
                namesWithMappedPhoto.Add(name);
                observations.Add(new PersonPhotoObservation(name, StarFor(rawName), rawUrl.Trim()));
            }

            // Records written before performer photos existed carry no photo
            // map of their own, but they do name their cast — and the
            // portraits the page embedded were kept. Replay the match for
            // every performer so those records give up their photos too.
            foreach (var rawName in record.Actresses.Concat(record.MaleActors))
            {
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    continue;
                }

                var name = rawName.Trim();
                if (namesWithMappedPhoto.Contains(name))
                {
                    continue;
                }

                var url = SiteScraper.PersonImageFor(record, rawName);
                if (!string.IsNullOrWhiteSpace(url))
                {
                    observations.Add(new PersonPhotoObservation(name, StarFor(rawName), url.Trim()));
                }
            }
        }

        // Pass 3: a deterministic photo per non-conflicted name, taken only
        // from observations compatible with that name's firm star id (an
        // observation carrying no star id is compatible; one carrying a
        // different star id never is). Prefer an observation that carries the
        // firm star id, then the ordinal-smallest URL for determinism.
        var photos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var observationsByName = observations
            .Where(o => !conflictedNames.Contains(o.Name))
            .GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in observationsByName)
        {
            var name = group.Key;
            var firmStar = starIdsByName.TryGetValue(name, out var starId) ? starId : null;
            var chosen = group
                .Where(o => firmStar is null
                    ? o.StarId is null
                    : o.StarId is null || string.Equals(o.StarId, firmStar, StringComparison.Ordinal))
                .OrderBy(o => o.StarId is null ? 1 : 0)
                .ThenBy(o => o.Url, StringComparer.Ordinal)
                .Select(o => o.Url)
                .FirstOrDefault();
            if (chosen is not null)
            {
                photos[name] = chosen;
            }
        }

        return new PersonIdentityIndex(
            photos,
            starIdsByName,
            conflictedNames,
            BuildAliasIndex(list),
            observations);
    }

    /// <summary>
    /// Reads the cached scrape record for a library item, used by the
    /// collections task to look up a video's cast and covers without
    /// knowing the cache key up front.
    /// </summary>
    /// <param name="itemPath">The library item's file path.</param>
    /// <param name="itemName">Fallback name when the path has no code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The record, or <c>null</c> when the item has no cached scrape.</returns>
    internal static JavVideo? TryReadForItem(string? itemPath, string? itemName, ILogger logger)
        => ReadForItem(itemPath, itemName, logger, ignoreAge: false);

    /// <summary>
    /// Reads the cached scrape record for a library item regardless of the
    /// cache TTL, used as a last-resort source of performer photos. A
    /// record that is too old to serve as metadata still names the cast and
    /// carries their portrait URLs, which is all the collections task needs
    /// to give an actor or actress card a face.
    /// </summary>
    /// <param name="itemPath">The library item's file path.</param>
    /// <param name="itemName">Fallback name when the path has no code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The stale record, or <c>null</c> when none exists.</returns>
    internal static JavVideo? TryReadStaleForItem(string? itemPath, string? itemName, ILogger logger)
        => ReadForItem(itemPath, itemName, logger, ignoreAge: true);

    /// <summary>
    /// Resolves a cached record for an item by its product code.
    /// </summary>
    /// <param name="itemPath">The library item's file path.</param>
    /// <param name="itemName">Fallback name when the path has no code.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="ignoreAge">When set, an expired record is still returned.</param>
    /// <returns>The record, or <c>null</c>.</returns>
    private static JavVideo? ReadForItem(string? itemPath, string? itemName, ILogger logger, bool ignoreAge)
    {
        var code = JavCodeParser.ExtractCode(itemPath) ?? JavCodeParser.ExtractCode(itemName);
        if (code is null)
        {
            return null;
        }

        var normalized = JavCodeParser.Normalize(code);
        if (normalized.Length == 0)
        {
            return null;
        }

        return ignoreAge ? TryReadFileFresh(CacheFile(normalized), logger, ignoreAge: true) : TryRead(normalized, logger);
    }

    /// <summary>
    /// Reports whether the cache record for the code was written within the
    /// given age window — used to throttle re-scrapes of thin records.
    /// Missing records count as not fresh.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <param name="window">Maximum age that counts as fresh.</param>
    /// <returns><c>true</c> when a record exists and is at most that old.</returns>
    internal static bool IsFreshFor(string normalizedCode, TimeSpan window)
    {
        try
        {
            var file = CacheFile(normalizedCode);
            return File.Exists(file)
                && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) <= window;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Reports whether a cached scrape for the code exists and has not yet
    /// reached the configured cache TTL — that is, it is still the
    /// authoritative answer for that code and the sites need not be asked
    /// again. Missing records count as not valid.
    /// </summary>
    /// <remarks>
    /// This is what lets a scan honour "never re-scrape metadata that has
    /// already been fetched": an item whose cached record is still valid was
    /// already scraped, whatever the item currently shows, so it is skipped
    /// until the record ages out. The bounded repairs are the exception —
    /// a title that still needs the configured language, and a record that
    /// looks complete but has no cast — because those records are missing
    /// something a later scrape can still supply; each repair is counted in
    /// the record so it cannot repeat forever.
    /// </remarks>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <returns><c>true</c> when a record exists and is within its TTL.</returns>
    internal static bool IsStillValid(string normalizedCode) => IsFreshFor(normalizedCode, MaxAge);

    /// <summary>
    /// Deletes the cached record and any negative marker for the code, so
    /// the next scrape goes back to the sites. Used by the deep scan to
    /// force a fresh, complete multi-site scrape.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <returns><c>true</c> when anything was removed.</returns>
    internal static bool Purge(string normalizedCode)
    {
        var removed = false;
        try
        {
            var file = CacheFile(normalizedCode);
            lock (CodeLock(normalizedCode))
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    removed = true;
                }

                var marker = NegativeFile(normalizedCode);
                if (File.Exists(marker))
                {
                    File.Delete(marker);
                    removed = true;
                }

                // Always drop this file's index entries: the record no longer
                // exists, so no video id may resolve to it any more — even if
                // the file was already missing when Purge ran.
                lock (IndexLock)
                {
                    RemoveIndexEntriesForFileLocked(file);
                }
            }
        }
        catch (Exception ex)
        {
            // Best-effort purge only.
            System.Diagnostics.Debug.WriteLine($"JavCache.Purge failed: {ex.Message}");
        }
        return removed;
    }

    /// <summary>
    /// Deletes the negative marker for the code. The caller must hold the
    /// code lock for <paramref name="normalizedCode"/>.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    private static void DeleteNegativeMarkerUnlocked(string normalizedCode)
    {
        try
        {
            var file = NegativeFile(normalizedCode);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    /// <summary>
    /// Deletes every expired cache record and expired negative marker,
    /// regardless of library content. Used by the scheduled cleanup task.
    /// When negative caching is disabled (NegativeCacheHours &lt;= 0) every
    /// marker is treated as expired, so stale markers cannot resurrect if the
    /// setting is later re-enabled.
    /// </summary>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The number of expired records and markers removed.</returns>
    internal static (int Records, int Negatives) RemoveExpired(ILogger logger)
        => RemoveExpired(CacheDir, logger, NegativeMaxAge);

    /// <summary>
    /// Deletes expired records and markers inside an explicit directory.
    /// The production path uses the plugin cache folder; tests pass their own.
    /// </summary>
    /// <param name="cacheDir">Directory holding the cache files.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The number of expired records and markers removed.</returns>
    internal static (int Records, int Negatives) RemoveExpired(string cacheDir, ILogger logger)
        => RemoveExpired(cacheDir, logger, NegativeMaxAge);

    /// <summary>
    /// Deletes expired records and markers inside an explicit directory using
    /// an explicit negative-marker lifetime. A non-positive lifetime disables
    /// negative caching, which makes every <c>.missing</c> marker expired.
    /// </summary>
    /// <param name="cacheDir">Directory holding the cache files.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="negativeMaxAge">How long a negative marker stays fresh; zero or less marks them all expired.</param>
    /// <returns>The number of expired records and markers removed.</returns>
    internal static (int Records, int Negatives) RemoveExpired(string cacheDir, ILogger logger, TimeSpan negativeMaxAge)
    {
        var removedRecords = 0;
        var removedNegatives = 0;

        try
        {
            if (!Directory.Exists(cacheDir))
            {
                return (0, 0);
            }

            var maxAge = MaxAge;

            foreach (var file in Directory.EnumerateFiles(cacheDir))
            {
                try
                {
                    if (file.EndsWith(".missing", StringComparison.OrdinalIgnoreCase))
                    {
                        // The marker's code is its name without the "-" prefix
                        // and the ".missing" suffix.
                        var markerCode = Path.GetFileNameWithoutExtension(file).TrimStart('-');
                        if (DeleteMarkerFileIfExpired(file, markerCode, negativeMaxAge))
                        {
                            removedNegatives++;
                        }
                    }
                    else if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        // A zero TTL means records never expire on their own;
                        // they are then only removed by orphan cleanup. The
                        // per-code lock and re-check keep a freshly written
                        // record safe from a concurrent cleanup pass.
                        var recordCode = Path.GetFileNameWithoutExtension(file);
                        if (DeleteRecordFileIfExpired(file, recordCode, maxAge))
                        {
                            removedRecords++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed cleaning cache file '{File}'", file);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed scanning cache directory for expired entries");
        }

        if (removedRecords + removedNegatives > 0)
        {
            logger.LogInformation("Removed {Records} expired records and {Negatives} expired not-found markers", removedRecords, removedNegatives);
        }

        return (removedRecords, removedNegatives);
    }

    /// <summary>
    /// Deletes stale temporary files left behind by interrupted atomic writes
    /// (crash, power loss, force-kill) in the cache folder and its
    /// <c>profiles</c> subfolder.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Scope is deliberately narrow: only files directly under
    /// <paramref name="cacheDir"/> and directly under
    /// <c>Path.Combine(cacheDir, "profiles")</c> are considered. Nothing is
    /// recursed into, directories are ignored, and no other cache files are
    /// touched: <c>.json</c> records, <c>.missing</c> markers, profile
    /// records, <c>.source</c> sidecars and any other file are never deleted
    /// by this helper, whatever their age. Jellyfin's own metadata folders
    /// (collection/Person image copies) and the plugin-data
    /// <c>person-images</c> folder are outside this scope: temporary leftovers
    /// there are not touched by this cleanup.
    /// </para>
    /// <para>
    /// A file is matched by extension only: <c>.tmp</c> compared
    /// case-insensitively, which covers the plugin's own
    /// <c>{target}.{guid}.tmp</c> temporary files and legacy
    /// <c>~RF*.TMP</c> artifacts on every platform (an extension filter
    /// pattern such as <c>*.tmp</c> would miss uppercase <c>.TMP</c> on
    /// case-sensitive filesystems, so every top-level file is enumerated and
    /// tested here instead). The file is deleted only when its last write
    /// time is older than <paramref name="minAge"/>; fresh temporary files are
    /// kept so an atomic write in progress is never disturbed. Files that
    /// cannot be deleted (locked or in use) or inspected are skipped quietly
    /// (Debug log at most), unreadable directories are skipped, and the
    /// helper returns how many files it actually removed.
    /// </para>
    /// </remarks>
    /// <param name="cacheDir">Cache folder to clean: its root and its <c>profiles</c> subfolder.</param>
    /// <param name="minAge">Minimum age before a temporary file is stale; must be positive.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The number of stale temporary files deleted.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minAge"/> is zero or negative.</exception>
    internal static int CleanupStaleTempFiles(string cacheDir, TimeSpan minAge, ILogger logger)
    {
        if (minAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minAge), minAge, "A positive minimum age is required to delete stale temporary cache files safely.");
        }

        if (string.IsNullOrWhiteSpace(cacheDir))
        {
            return 0;
        }

        var nowUtc = DateTime.UtcNow;
        // Clamp extreme positive values instead of letting DateTime subtraction
        // throw for a tiny caller-supplied threshold near TimeSpan.MaxValue.
        var cutoffUtc = minAge >= nowUtc - DateTime.MinValue ? DateTime.MinValue : nowUtc - minAge;
        var removed = 0;
        var directories = new[] { cacheDir, Path.Combine(cacheDir, "profiles") };

        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                // Enumerate every top-level file (no pattern and no recursion)
                // and match the extension ourselves: "*.tmp" would miss an
                // uppercase ".TMP" legacy artifact on Linux/macOS.
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    if (!string.Equals(Path.GetExtension(file), ".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) >= cutoffUtc)
                        {
                            // Fresh: most likely an atomic write in progress.
                            continue;
                        }

                        File.Delete(file);
                        removed++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException)
                    {
                        // Locked/in use, vanished or inaccessible: leave it for
                        // a later run and never fail the cleanup.
                        logger.LogDebug(ex, "Skipping stale temporary file '{File}'", file);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // A directory that cannot be enumerated is skipped; cleanup is
                // best-effort and must never fail the scheduled task.
                logger.LogDebug(ex, "Skipping stale temporary cleanup for '{Directory}'", directory);
            }
        }

        if (removed > 0)
        {
            logger.LogInformation("Removed {Temps} stale temporary files from the cache and profiles folders", removed);
        }

        return removed;
    }

    /// <summary>
    /// Deletes records whose normalized code is not present in
    /// <paramref name="liveCodes"/> — cached metadata left behind by videos
    /// that were renamed, moved or deleted from the library.
    /// </summary>
    /// <param name="liveCodes">Normalized codes of every video currently in the library.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The number of orphaned cache files removed.</returns>
    internal static int RemoveOrphans(HashSet<string> liveCodes, ILogger logger)
        => RemoveOrphans(CacheDir, liveCodes, logger, null);

    /// <summary>
    /// Deletes orphaned records inside an explicit directory. The production
    /// path uses the plugin cache folder; tests pass their own.
    /// </summary>
    /// <param name="cacheDir">Directory holding the cache files.</param>
    /// <param name="liveCodes">Normalized codes of every video currently in the library.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="snapshotUtc">When the liveness snapshot was taken; records written after it are spared.</param>
    /// <returns>The number of orphaned cache files removed.</returns>
    internal static int RemoveOrphans(string cacheDir, HashSet<string> liveCodes, ILogger logger, DateTime? snapshotUtc = null)
    {
        var removed = 0;

        try
        {
            if (!Directory.Exists(cacheDir))
            {
                return 0;
            }

            foreach (var file in Directory.EnumerateFiles(cacheDir, "*.json"))
            {
                try
                {
                    var code = Path.GetFileNameWithoutExtension(file);
                    if (liveCodes.Contains(code))
                    {
                        continue;
                    }

                    lock (CodeLock(code))
                    {
                        if (!File.Exists(file))
                        {
                            continue;
                        }

                        // A scan that started after our snapshot may have just
                        // written a record for a newly added video; do not
                        // delete it based on the older snapshot.
                        if (snapshotUtc is not null && File.GetLastWriteTimeUtc(file) > snapshotUtc.Value)
                        {
                            continue;
                        }

                        File.Delete(file);
                        lock (IndexLock)
                        {
                            RemoveIndexEntriesForFileLocked(file);
                        }
                    }

                    removed++;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed orphan-checking cache file '{File}'", file);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed scanning cache directory for orphaned entries");
        }

        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} orphaned cache records (videos no longer in the library)", removed);
        }

        return removed;
    }

    // -----------------------------------------------------------------
    // Locking, atomic writes, shared-delete reads and index hygiene
    // -----------------------------------------------------------------

    /// <summary>Creates the striped per-code locks.</summary>
    /// <returns>One plain monitor object per stripe.</returns>
    private static object[] CreateCodeLocks()
    {
        var locks = new object[CodeLockStripeCount];
        for (var i = 0; i < locks.Length; i++)
        {
            locks[i] = new object();
        }

        return locks;
    }

    /// <summary>
    /// Gets the striped lock that serializes cache-file mutations for one
    /// normalized code. The same code always maps to the same lock; different
    /// codes normally map to different stripes and proceed concurrently.
    /// Lock order is always code lock first, then <see cref="IndexLock"/>
    /// briefly; neither is ever held during network or unrelated IO.
    /// </summary>
    /// <param name="normalizedCode">Cache-key form of the product code.</param>
    /// <returns>The monitor object for this code's stripe.</returns>
    private static object CodeLock(string normalizedCode)
    {
        var hash = normalizedCode.ToLowerInvariant().GetHashCode(StringComparison.Ordinal);
        return CodeLocks[(hash & int.MaxValue) % CodeLocks.Length];
    }

    /// <summary>
    /// Reports whether a cache record last written at
    /// <paramref name="lastWriteUtc"/> is expired at <paramref name="nowUtc"/>.
    /// The boundary is the strict one the cache has always used: a record is
    /// fresh while its age is at most <paramref name="maxAge"/> and expired
    /// once its age is greater. A non-positive lifetime never expires.
    /// </summary>
    /// <param name="lastWriteUtc">Record write time in UTC.</param>
    /// <param name="nowUtc">Current time in UTC.</param>
    /// <param name="maxAge">Configured record lifetime; zero or less never expires.</param>
    /// <returns><c>true</c> when the record is expired.</returns>
    private static bool IsCacheRecordExpired(DateTime lastWriteUtc, DateTime nowUtc, TimeSpan maxAge)
        => maxAge > TimeSpan.Zero && nowUtc - lastWriteUtc > maxAge;

    /// <summary>
    /// Opens a cache file for reading while allowing concurrent writers to
    /// replace or delete it (atomic rename) on every platform. Readers either
    /// keep the previous complete file or open the new one.
    /// </summary>
    /// <param name="file">Cache file path.</param>
    /// <returns>The open read stream.</returns>
    private static FileStream OpenForSharedRead(string file)
        => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Writes <paramref name="content"/> to a unique temporary file next to
    /// <paramref name="target"/> and renames it over the target, so readers
    /// only ever see a complete file. The temporary file is removed on any
    /// failure and never left behind on success.
    /// </summary>
    /// <param name="target">Final file path.</param>
    /// <param name="content">Complete file content.</param>
    private static void WriteAllTextAtomic(string target, string content)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            ReplaceFile(temp, target);
            temp = null;
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of the temporary file only.
                }
            }
        }
    }

    /// <summary>
    /// Moves a fully written temporary file over <paramref name="target"/> so
    /// readers only ever see a complete file. On Windows
    /// <c>File.Move(overwrite: true)</c> cannot replace a file that another
    /// handle currently has open (even a shared-delete reader), while
    /// <see cref="File.Replace(string, string, string?)"/> can — as long as
    /// those readers share delete, which <see cref="OpenForSharedRead"/>
    /// does. Elsewhere the POSIX rename replaces atomically over open files.
    /// </summary>
    /// <param name="temp">Fully written temporary file in the target directory.</param>
    /// <param name="target">Final file path.</param>
    private static void ReplaceFile(string temp, string target)
    {
        if (OperatingSystem.IsWindows() && File.Exists(target))
        {
            File.Replace(temp, target, destinationBackupFileName: null);
            return;
        }

        File.Move(temp, target, overwrite: true);
    }

    /// <summary>
    /// Drops every video-id index entry that points at the given cache file.
    /// The caller must hold <see cref="IndexLock"/>.
    /// </summary>
    /// <param name="file">Cache file path.</param>
    private static void RemoveIndexEntriesForFileLocked(string file)
    {
        foreach (var key in _videoIdIndex
            .Where(kv => string.Equals(kv.Value, file, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList())
        {
            _videoIdIndex.Remove(key);
        }
    }

    /// <summary>
    /// Deletes a cache record file only if it is still expired once the
    /// per-code lock is held (a writer may have refreshed it in between), and
    /// drops its video-id index entries under the same code lock.
    /// </summary>
    /// <param name="file">Cache record file path.</param>
    /// <param name="normalizedCode">Cache key of the record.</param>
    /// <param name="maxAge">Record lifetime; zero or less never expires.</param>
    /// <returns><c>true</c> when the file was deleted.</returns>
    private static bool DeleteRecordFileIfExpired(string file, string normalizedCode, TimeSpan maxAge)
    {
        lock (CodeLock(normalizedCode))
        {
            if (!File.Exists(file) || !IsCacheRecordExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, maxAge))
            {
                return false;
            }

            File.Delete(file);
            lock (IndexLock)
            {
                RemoveIndexEntriesForFileLocked(file);
            }

            return true;
        }
    }

    /// <summary>
    /// Deletes a negative marker file only if it is still expired once the
    /// per-code lock is held, so a concurrently refreshed marker is never
    /// removed by a cleanup pass.
    /// </summary>
    /// <param name="file">Marker file path.</param>
    /// <param name="normalizedCode">Cache key of the marker.</param>
    /// <param name="negativeMaxAge">Marker lifetime; zero or less disables negative caching.</param>
    /// <returns><c>true</c> when the marker was deleted.</returns>
    private static bool DeleteMarkerFileIfExpired(string file, string normalizedCode, TimeSpan negativeMaxAge)
    {
        lock (CodeLock(normalizedCode))
        {
            if (!File.Exists(file) || !IsNegativeMarkerExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, negativeMaxAge))
            {
                return false;
            }

            File.Delete(file);
            return true;
        }
    }

    private static TimeSpan MaxAge =>
        TimeSpan.FromHours(Math.Max(0, Plugin.EffectiveConfiguration.CacheHours));

    private static TimeSpan NegativeMaxAge =>
        TimeSpan.FromHours(Math.Max(0, Plugin.EffectiveConfiguration.NegativeCacheHours));

    private static string CacheFile(string normalizedCode) => Path.Combine(CacheDir, $"{normalizedCode}.json");

    private static string NegativeFile(string normalizedCode) => Path.Combine(CacheDir, $"{NegativeMarker}{normalizedCode}.missing");
}
