using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// What a performer profile page actually gave up: the canonical name, a
/// portrait, and the aliases/readings that let name variants be merged.
/// </summary>
/// <param name="Name">Canonical name as the profile page spells it.</param>
/// <param name="PhotoUrl">Portrait URL, when the profile carries one.</param>
/// <param name="Aliases">Other names the page lists for this performer.</param>
/// <param name="FetchedAtUtc">When the profile was read.</param>
/// <param name="Negative">
/// True when the page turned out to be a different performer (or a 404). Such
/// an entry is kept only briefly, so a corrected slug guess is retried soon
/// instead of being suppressed for months.
/// </param>
internal sealed record PersonProfile(
    string Name,
    string? PhotoUrl,
    List<string> Aliases,
    DateTime FetchedAtUtc,
    bool Negative = false);

/// <summary>
/// Lazily fetches and caches performer profile pages. One fetch per performer,
/// reused for months, instead of expanding every title scrape by a dozen
/// profile requests.
/// </summary>
internal static class JavPersonProfiles
{
    // Profile mutations for the same file are serialized through these
    // stripes (keyed by the resolved profile file name): TryWrite, TryRead's
    // expiry cleanup and PruneExpired all take the same lock for a file. Two
    // writers therefore never race a replace on one destination (on Windows
    // concurrent ReplaceFile calls on the same file can fail and leave
    // "~RF*.TMP" artifacts), and an expiry delete cannot remove a profile a
    // writer just refreshed. Normal reads stay lock-free: they open with
    // shared delete and see either the previous or the new complete document.
    private const int ProfileLockStripeCount = 32;
    private static readonly object[] ProfileLocks = CreateProfileLocks();

    /// <summary>How long a fetched profile is trusted.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(180);

    /// <summary>How long a rejected (wrong-page) guess is remembered.</summary>
    internal static readonly TimeSpan NegativeMaxAge = TimeSpan.FromDays(3);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Title suffix the theme appends to every &lt;title&gt;.</summary>
    private static readonly Regex HeadingSuffix = new(
        @"\s*(?:['’]s\s+videos?|videos|jav)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Name/reading pairs such as "林太一(はやしたいち)", which AvDanYuWiki
    /// prints in every tag page description.
    /// </summary>
    private static readonly Regex AliasPair = new(
        @"(?<name>[^\s(（]{2,24})\s*[（(](?<reading>[^)）]{2,24})[)）]",
        RegexOptions.Compiled);

    /// <summary>Gets the cache directory holding fetched profiles.</summary>
    private static string ProfilesDirectory => Path.Combine(JavCache.CacheDir, "profiles");

    /// <summary>
    /// Returns the profile for a performer, from the on-disk cache when fresh
    /// and from the site otherwise.
    /// </summary>
    /// <param name="name">Performer name the credit used.</param>
    /// <param name="url">Profile-page URL.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The profile, or <c>null</c> when the page could not be read.</returns>
    internal static async Task<PersonProfile?> GetAsync(string name, string url, ILogger logger, CancellationToken ct)
    {
        if (TryRead(url, logger) is { } cached)
        {
            return cached.Negative ? null : cached;
        }

        var html = await FetchAsync(url, logger, ct).ConfigureAwait(false);
        if (html is null)
        {
            return null;
        }

        var profile = Parse(name, url, html);
        if (profile is null)
        {
            return null;
        }

        if (!NamesSamePerson(name, profile.Name))
        {
            // Cache the rejection for a few days only: a guess can become
            // right after a site update, and a permanently cached 404 would
            // hide that forever.
            TryWrite(
                url,
                profile with { PhotoUrl = null, Aliases = [], Negative = true },
                logger);
            return null;
        }

        TryWrite(url, profile, logger);
        return profile;
    }

    /// <summary>
    /// Reads an already-fetched profile from disk without touching the network.
    /// Rejected (negative) entries are reported as missing so the caller can
    /// try another candidate; <see cref="GetAsync"/> still suppresses a refetch.
    /// </summary>
    /// <param name="url">Profile-page URL.</param>
    /// <param name="logger">Logger for unreadable files.</param>
    /// <returns>The cached profile, or <c>null</c> when not fetched yet.</returns>
    internal static PersonProfile? TryGetCached(string url, ILogger logger)
        => TryRead(url, logger) is { Negative: false } cached ? cached : null;

    /// <summary>
    /// Compares two spellings for identity: letters, digits and CJK only,
    /// case-folded, so a page for a different performer is rejected instead
    /// of contributing the wrong face or alias.
    /// </summary>
    /// <param name="left">Credit name.</param>
    /// <param name="right">Profile-page name.</param>
    /// <returns><c>true</c> when both reduce to the same key.</returns>
    internal static bool NamesSamePerson(string left, string right)
    {
        var a = HeadingSuffix.Replace(left, string.Empty).Trim();
        var b = HeadingSuffix.Replace(right, string.Empty).Trim();
        if (Key(a) is not { Length: > 0 } keyA || Key(b) is not { Length: > 0 } keyB)
        {
            return false;
        }

        if (keyA == keyB)
        {
            return true;
        }

        // Cast pages spell names in Western order ("Satsuki Nao" →
        // "Nao Satsuki"); the same two Latin tokens swapped are the same
        // person. CJK or mixed spellings must match exactly — swapping those
        // is a different name, not a different word order.
        var leftParts = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rightParts = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return leftParts.Length == 2
            && rightParts.Length == 2
            && IsLatinWord(leftParts[0])
            && IsLatinWord(leftParts[1])
            && IsLatinWord(rightParts[0])
            && IsLatinWord(rightParts[1])
            && Key(leftParts[0]) == Key(rightParts[1])
            && Key(leftParts[1]) == Key(rightParts[0]);
    }

    /// <summary>
    /// Resolves the photo URL for a person by identity, never by "first name
    /// that looks similar". Exact full-name match first (only when that name
    /// is not conflicted between different star ids), then an alias's
    /// canonical name, then a letters/digits fragment fallback that is allowed
    /// only when every known name sharing the fragment belongs to one
    /// identity (the same firm star id, or exactly one unknown name). Two
    /// different performers sharing a romanized fragment — different star ids,
    /// two names with no star id, or a name conflicted between star ids —
    /// resolve to <c>null</c> instead of each other's photo.
    /// </summary>
    /// <param name="person">The person name to find a photo for.</param>
    /// <param name="identity">Provenance-aware cache identity index, or <c>null</c>.</param>
    /// <param name="extraExactPhotos">Additional photos verified for exact names (profile pages, stale cache recovery, alias propagation); never used for conflicted names.</param>
    /// <param name="aliasByPerson">Raw spelling → canonical name map; defaults to the identity index's alias map.</param>
    /// <returns>The photo URL, or <c>null</c> when no photo can be attributed safely.</returns>
    internal static string? ResolvePersonPhoto(
        string? person,
        JavCache.PersonIdentityIndex? identity,
        IReadOnlyDictionary<string, string>? extraExactPhotos = null,
        IReadOnlyDictionary<string, string>? aliasByPerson = null)
    {
        if (string.IsNullOrWhiteSpace(person))
        {
            return null;
        }

        var target = person.Trim();
        var hasCache = identity is not null
            && (identity.Photos.Count > 0
                || identity.StarIdsByName.Count > 0
                || identity.ConflictedNames.Count > 0
                || identity.Observations.Count > 0);
        var hasExtra = extraExactPhotos is { Count: > 0 };
        if (!hasCache && !hasExtra)
        {
            return null;
        }

        bool IsConflicted(string name)
            => identity is not null && identity.ConflictedNames.Contains(name.Trim());

        string? ExactPhoto(IReadOnlyDictionary<string, string>? map, string name)
        {
            if (map is null || map.Count == 0)
            {
                return null;
            }

            if (map.TryGetValue(name, out var direct) && !string.IsNullOrWhiteSpace(direct))
            {
                return direct.Trim();
            }

            var trimmed = name.Trim();
            foreach (var (key, url) in map)
            {
                if (!string.IsNullOrWhiteSpace(url) && string.Equals(key.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return url.Trim();
                }
            }

            return null;
        }

        // (b) Exact full name: only for a name that is not conflicted between
        // different star ids. The cache photo map is already provenance-aware
        // and omits conflicted names; extra photos (profile pages, stale
        // recovery) are trusted only for non-conflicted names too.
        if (!IsConflicted(target))
        {
            var exact = ExactPhoto(identity?.Photos, target) ?? ExactPhoto(extraExactPhotos, target);
            if (exact is not null)
            {
                return exact;
            }
        }

        string? FirmStarId(string name)
        {
            if (identity is null || IsConflicted(name))
            {
                return null;
            }

            var trimmed = name.Trim();
            if (identity.StarIdsByName.TryGetValue(trimmed, out var id) && !string.IsNullOrWhiteSpace(id))
            {
                return id.Trim();
            }

            foreach (var (key, value) in identity.StarIdsByName)
            {
                if (string.Equals(key.Trim(), trimmed, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            return null;
        }

        // (c) Alias: raw spelling → canonical display name, only when neither
        // spelling is conflicted. The canonical name's own (validated) photo
        // is returned.
        string? FindAlias(string name)
        {
            var trimmed = name.Trim();
            foreach (var map in new[] { aliasByPerson, identity?.Aliases })
            {
                if (map is null || map.Count == 0)
                {
                    continue;
                }

                if (map.TryGetValue(trimmed, out var canonical) && !string.IsNullOrWhiteSpace(canonical))
                {
                    return canonical.Trim();
                }

                foreach (var (key, value) in map)
                {
                    if (string.Equals(key.Trim(), trimmed, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }
            }

            return null;
        }

        var canonical = FindAlias(target);
        if (canonical is not null && !IsConflicted(target) && !IsConflicted(canonical))
        {
            var fromCanonical = ExactPhoto(identity?.Photos, canonical) ?? ExactPhoto(extraExactPhotos, canonical);
            if (fromCanonical is not null)
            {
                return fromCanonical;
            }
        }

        // (d) Fragment fallback: only the known names sharing the fragment.
        var wanted = SiteScraper.LabelFragment(target);
        if (wanted.Length == 0)
        {
            return null;
        }

        var knownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (identity is not null)
        {
            foreach (var key in identity.Photos.Keys)
            {
                knownNames.Add(key);
            }

            foreach (var key in identity.StarIdsByName.Keys)
            {
                knownNames.Add(key);
            }

            foreach (var name in identity.ConflictedNames)
            {
                knownNames.Add(name);
            }

            foreach (var observation in identity.Observations)
            {
                if (!string.IsNullOrWhiteSpace(observation.Name))
                {
                    knownNames.Add(observation.Name);
                }
            }

            foreach (var (key, value) in identity.Aliases)
            {
                knownNames.Add(key);
                knownNames.Add(value);
            }
        }

        if (extraExactPhotos is not null)
        {
            foreach (var key in extraExactPhotos.Keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    knownNames.Add(key);
                }
            }
        }

        if (aliasByPerson is not null)
        {
            foreach (var (key, value) in aliasByPerson)
            {
                knownNames.Add(key);
                knownNames.Add(value);
            }
        }

        var candidates = knownNames
            .Select(n => n.Trim())
            .Where(n => n.Length > 0 && string.Equals(SiteScraper.LabelFragment(n), wanted, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n, StringComparer.Ordinal)
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        // Photos attributable to one candidate name: observations compatible
        // with the name's firm star id (a carrying observation must match or
        // carry none), plus verified extra photos for non-conflicted names.
        // A conflicted name contributes no photo at all.
        List<string> PhotosFor(string name)
        {
            var photos = new List<string>();
            if (IsConflicted(name))
            {
                return photos;
            }

            var firm = FirmStarId(name);
            if (identity is not null)
            {
                foreach (var observation in identity.Observations)
                {
                    if (string.IsNullOrWhiteSpace(observation.Url)
                        || !string.Equals(observation.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var compatible = firm is not null
                        ? observation.StarId is null || string.Equals(observation.StarId.Trim(), firm, StringComparison.Ordinal)
                        : observation.StarId is null;
                    if (compatible)
                    {
                        photos.Add(observation.Url.Trim());
                    }
                }
            }

            var extra = ExactPhoto(extraExactPhotos, name);
            if (extra is not null)
            {
                photos.Add(extra);
            }

            return photos;
        }

        // A known name's identity: its firm star id, or its own case-folded
        // name when no star id is known. A conflicted name is its own distinct
        // identity marker: it never yields a photo and its presence blocks
        // fallbacks that would need to assume there is only one person.
        string IdentityOf(string name)
        {
            if (IsConflicted(name))
            {
                return "conflicted:" + name.Trim().ToLowerInvariant();
            }

            var firm = FirmStarId(name);
            return firm is not null ? "star:" + firm : "name:" + name.Trim().ToLowerInvariant();
        }

        List<string> DistinctPhotos(IEnumerable<string> urls)
            => urls.Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(u => u, StringComparer.Ordinal)
                .ToList();

        var targetStar = FirmStarId(target);

        if (targetStar is not null)
        {
            // The target has a firm star id: a photo from any fragment
            // candidate sharing that star id is proven to be the same person,
            // even when another namesake also matches the fragment.
            var sameStarPhotos = DistinctPhotos(candidates
                .Where(n => !IsConflicted(n) && string.Equals(FirmStarId(n), targetStar, StringComparison.Ordinal))
                .SelectMany(PhotosFor));
            if (sameStarPhotos.Count > 0)
            {
                return sameStarPhotos[0];
            }

            // No same-star photo: a namesake with a different firm star id, or
            // any conflicted candidate, makes the fragment ambiguous.
            if (candidates.Any(n => IsConflicted(n)
                || (FirmStarId(n) is { } other && !string.Equals(other, targetStar, StringComparison.Ordinal))))
            {
                return null;
            }

            // Legacy drift: only allowed when the sole remaining candidate is
            // exactly one unknown name (no star id) with a compatible photo.
            var unknownCandidates = candidates
                .Where(n => FirmStarId(n) is null && !IsConflicted(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (unknownCandidates.Count != 1)
            {
                return null;
            }

            var unknownPhotos = DistinctPhotos(PhotosFor(unknownCandidates[0]));
            return unknownPhotos.Count > 0 ? unknownPhotos[0] : null;
        }

        // Target has no firm star id (unknown, or conflicted): allow a photo
        // only when every fragment candidate belongs to exactly one identity.
        var identities = candidates.Select(IdentityOf).Distinct(StringComparer.Ordinal).ToList();
        if (identities.Count != 1 || candidates.Any(IsConflicted))
        {
            return null;
        }

        var singleIdentityPhotos = DistinctPhotos(candidates.SelectMany(PhotosFor));
        return singleIdentityPhotos.Count > 0 ? singleIdentityPhotos[0] : null;
    }

    /// <summary>Reports whether a token is pure ASCII letters.</summary>
    /// <param name="value">Name token.</param>
    /// <returns><c>true</c> for romanized name parts.</returns>
    private static bool IsLatinWord(string value)
        => value.Length > 0
           && value.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'));

    /// <summary>Reduces a name to letters, digits and CJK, case-folded.</summary>
    /// <param name="value">Name.</param>
    /// <returns>The identity key.</returns>
    private static string Key(string value)
        => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// Parses a profile page. The two sites carry different value: JavTrailers
    /// a portrait, AvDanYuWiki the aliases and reading.
    /// </summary>
    /// <param name="name">Performer name from the credit.</param>
    /// <param name="url">Profile-page URL.</param>
    /// <param name="html">Page HTML.</param>
    /// <returns>The profile, or <c>null</c> when the page has no performer data.</returns>
    internal static PersonProfile? Parse(string name, string url, string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
        var heading = Select(doc, "//h1[1]");
        if (heading.Length == 0)
        {
            // No heading means a 404 shell or a page with no performer data.
            // Never fall back to the requested name: that would make a wrong
            // page look like a verified profile.
            return null;
        }

        string? photo = null;
        var aliases = new List<string>();

        if (host.Contains("javtrailers", StringComparison.OrdinalIgnoreCase))
        {
            // The cast page's h1 is "<name> JAV"; strip the site's suffix.
            heading = HeadingSuffix.Replace(heading, string.Empty).Trim();
            photo = MetaPhoto(doc);
        }
        else if (host.Contains("avdanyuwiki", StringComparison.OrdinalIgnoreCase))
        {
            // Tag pages describe the performer as "漢字(よみ)" in the leading
            // sentence of the meta description. Only that first segment is
            // read: the rest of the description names titles, whose own
            // readings must not become aliases.
            var meta = doc.DocumentNode.SelectSingleNode("//meta[@name='description']")
                ?.GetAttributeValue("content", string.Empty) ?? string.Empty;
            var aliasSource = meta.Split(" - ", StringSplitOptions.None)[0];
            foreach (Match match in AliasPair.Matches(aliasSource))
            {
                foreach (var candidate in new[] { match.Groups["name"].Value, match.Groups["reading"].Value })
                {
                    var value = candidate.Trim();
                    if (value.Length == 0
                        || string.Equals(value, heading, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(value, name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    aliases.Add(value);
                }
            }

            photo = MetaPhoto(doc);
        }

        if (heading.Length == 0 && photo is null && aliases.Count == 0)
        {
            return null;
        }

        return new PersonProfile(
            heading.Trim(),
            photo,
            aliases.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            DateTime.UtcNow);
    }

    /// <summary>Reads a fresh cached profile, deleting an expired one.</summary>
    /// <param name="url">Profile-page URL.</param>
    /// <param name="logger">Logger for unreadable files.</param>
    /// <returns>The cached profile, or <c>null</c>.</returns>
    private static PersonProfile? TryRead(string url, ILogger logger)
    {
        try
        {
            var file = CacheFile(url);
            if (!File.Exists(file))
            {
                return null;
            }

            // Shared delete: a concurrent writer replaces the profile file
            // atomically (temp + rename) and must not be blocked by this read.
            // Readers see either the previous or the new complete document.
            var stored = ReadProfileFile(file);
            if (stored is null)
            {
                return null;
            }

            // Wrong-page entries expire fast; real profiles live for months.
            var ttl = stored.Negative ? NegativeMaxAge : MaxAge;
            if (!IsProfileExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, ttl))
            {
                // Cached entries written before heading cleanup still carry the
                // site suffix; normalize on read so they match the credit name.
                return NormalizeProfileName(stored);
            }

            // Expired: decide and delete under the per-file lock, re-checking
            // there. A writer that refreshed the profile while we waited for
            // the lock must not lose its fresh file: return the fresh profile.
            lock (ProfileLock(file))
            {
                var refreshed = RecheckExpiredProfileLocked(file, out _);
                return refreshed is null ? null : NormalizeProfileName(refreshed);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read cached performer profile for '{Url}'", url);
            return null;
        }
    }

    /// <summary>Writes a profile to the cache (best effort, atomically).</summary>
    /// <param name="url">Profile-page URL.</param>
    /// <param name="profile">Profile to store.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    private static void TryWrite(string url, PersonProfile profile, ILogger logger)
    {
        string? temp = null;
        try
        {
            System.IO.Directory.CreateDirectory(ProfilesDirectory);
            var file = CacheFile(url);
            var json = JsonSerializer.Serialize(profile, JsonOptions);
            // A unique temp name per write: concurrent writers for the same
            // profile never collide on one fixed ".tmp" file, and the rename
            // still swaps in a complete document atomically.
            lock (ProfileLock(file))
            {
                temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, json);

                // Replace so a concurrent reader never sees half a JSON document.
                // On Windows File.Move(overwrite) cannot swap over a file a
                // shared-delete reader currently holds; File.Replace can. Elsewhere
                // the POSIX rename replaces atomically over open files.
                if (OperatingSystem.IsWindows() && File.Exists(file))
                {
                    File.Replace(temp, file, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(temp, file, overwrite: true);
                }

                temp = null;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not cache performer profile for '{Url}'", url);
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

    /// <summary>Creates the striped per-profile write locks.</summary>
    /// <returns>One monitor object per stripe.</returns>
    private static object[] CreateProfileLocks()
    {
        var locks = new object[ProfileLockStripeCount];
        for (var i = 0; i < locks.Length; i++)
        {
            locks[i] = new object();
        }

        return locks;
    }

    /// <summary>
    /// Gets the striped mutation lock for a profile file (keyed by its file
    /// name, so TryWrite, TryRead's expiry cleanup and PruneExpired always
    /// agree on the lock for one profile). Different profiles normally use
    /// different stripes.
    /// </summary>
    /// <param name="file">Profile cache file path.</param>
    /// <returns>The monitor object for this file's stripe.</returns>
    private static object ProfileLock(string file)
    {
        var hash = Path.GetFileName(file).ToLowerInvariant().GetHashCode(StringComparison.Ordinal);
        return ProfileLocks[(hash & int.MaxValue) % ProfileLocks.Length];
    }

    /// <summary>
    /// Deletes profile files past their TTL. Reads self-expire, but nothing
    /// else sweeps the folder, so the cleanup task calls this.
    /// </summary>
    /// <param name="logger">Logger for unreadable files.</param>
    /// <returns>Number of files removed.</returns>
    internal static int PruneExpired(ILogger logger)
    {
        if (!System.IO.Directory.Exists(ProfilesDirectory))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(ProfilesDirectory, "*.json"))
        {
            try
            {
                lock (ProfileLock(file))
                {
                    // Re-read and re-check under the per-file lock, the same
                    // lock TryWrite takes: a profile refreshed while this
                    // prune waited is kept, never deleted as "expired".
                    RecheckExpiredProfileLocked(file, out var deleted);
                    if (deleted)
                    {
                        removed++;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not prune performer profile '{File}'", file);
            }
        }

        return removed;
    }

    /// <summary>Reads one profile file with a shared-delete handle.</summary>
    /// <param name="file">Profile file path.</param>
    /// <returns>The stored profile, or <c>null</c> for JSON <c>null</c>.</returns>
    private static PersonProfile? ReadProfileFile(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<PersonProfile>(stream, JsonOptions);
    }

    /// <summary>
    /// Reports whether a profile last written at <paramref name="lastWriteUtc"/>
    /// is expired at <paramref name="nowUtc"/>: the same strict boundary the
    /// cache has always used (expired once its age is strictly greater than
    /// its TTL).
    /// </summary>
    /// <param name="lastWriteUtc">Profile write time in UTC.</param>
    /// <param name="nowUtc">Current time in UTC.</param>
    /// <param name="ttl">Lifetime of this profile entry.</param>
    /// <returns><c>true</c> when the profile is expired.</returns>
    private static bool IsProfileExpired(DateTime lastWriteUtc, DateTime nowUtc, TimeSpan ttl)
        => nowUtc - lastWriteUtc > ttl;

    /// <summary>Strips the site's title suffix from a cached profile name.</summary>
    /// <param name="stored">Profile as stored.</param>
    /// <returns>The profile with its normalized name.</returns>
    private static PersonProfile NormalizeProfileName(PersonProfile stored)
        => stored with { Name = HeadingSuffix.Replace(stored.Name, string.Empty).Trim() };

    /// <summary>
    /// Under the per-profile lock, re-reads the profile file and deletes it
    /// only when it is still expired at this moment. Returns the fresh profile
    /// when a writer refreshed it while the caller was waiting for the lock, or
    /// <c>null</c> when the file was deleted, missing or unreadable. The caller
    /// must hold <see cref="ProfileLock"/> for <paramref name="file"/>.
    /// </summary>
    /// <param name="file">Resolved profile file path.</param>
    /// <param name="deleted">Set to <c>true</c> only when this call deleted the file.</param>
    /// <returns>The fresh profile, or <c>null</c>.</returns>
    private static PersonProfile? RecheckExpiredProfileLocked(string file, out bool deleted)
    {
        deleted = false;
        if (!File.Exists(file))
        {
            return null;
        }

        PersonProfile? stored;
        try
        {
            stored = ReadProfileFile(file);
        }
        catch (Exception)
        {
            // Unreadable profile: leave it alone, as the prune always has.
            return null;
        }

        if (stored is null)
        {
            return null;
        }

        var ttl = stored.Negative ? NegativeMaxAge : MaxAge;
        if (!IsProfileExpired(File.GetLastWriteTimeUtc(file), DateTime.UtcNow, ttl))
        {
            return stored;
        }

        try
        {
            File.Delete(file);
            deleted = true;
        }
        catch (Exception)
        {
            // Could not delete (held without delete sharing); leave it in place.
        }

        return null;
    }

    /// <summary>Stable per-URL cache file path.</summary>
    /// <param name="url">Profile-page URL.</param>
    /// <returns>Absolute file path.</returns>
    private static string CacheFile(string url)
        => Path.Combine(
            ProfilesDirectory,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..24] + ".json");

    /// <summary>
    /// Fetches a profile page with the shared scraper plumbing, so Cloudflare
    /// and the per-site pacing behave exactly like a title scrape.
    /// </summary>
    /// <param name="url">Profile-page URL.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Page HTML, or <c>null</c>.</returns>
    private static async Task<string?> FetchAsync(string url, ILogger logger, CancellationToken ct)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
        var fetcher = host.Contains("avdanyuwiki", StringComparison.OrdinalIgnoreCase)
            ? AvDanYuFetcher.Value
            : TrailersFetcher.Value;

        return await fetcher.FetchAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the og:image portrait, ignoring placeholder art.</summary>
    /// <param name="doc">Profile document.</param>
    /// <returns>The portrait URL, or <c>null</c>.</returns>
    private static string? MetaPhoto(HtmlDocument doc)
    {
        var value = doc.DocumentNode.SelectSingleNode("//meta[@property='og:image']")
            ?.GetAttributeValue("content", string.Empty);
        return string.IsNullOrWhiteSpace(value) || value.Contains("no-image", StringComparison.OrdinalIgnoreCase)
            ? null
            : value;
    }

    /// <summary>Reads a node's text (trimmed), or an empty string.</summary>
    /// <param name="doc">Document.</param>
    /// <param name="xpath">XPath.</param>
    /// <returns>The text.</returns>
    private static string Select(HtmlDocument doc, string xpath)
        => doc.DocumentNode.SelectSingleNode(xpath)?.InnerText.Trim() ?? string.Empty;

    private static readonly Lazy<ProfilePageScraper> TrailersFetcher = new(
        () => new ProfilePageScraper(PluginLogger.Logger, "https://javtrailers.com/", "javtrailers"));

    private static readonly Lazy<ProfilePageScraper> AvDanYuFetcher = new(
        () => new ProfilePageScraper(PluginLogger.Logger, "https://avdanyuwiki.com/", "avdanyuwiki"));
}

/// <summary>
/// A scraper that only exists to fetch a page through the shared plumbing.
/// It shares the site key and the rate limiter with the real scrapers, so
/// profile reads count against the same politeness and ban state.
/// </summary>
internal sealed class ProfilePageScraper : SiteScraper
{
    private readonly string _siteName;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProfilePageScraper"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="baseUrl">Site root used to resolve relative links.</param>
    /// <param name="siteName">Site key shared with the title scraper.</param>
    internal ProfilePageScraper(ILogger logger, string baseUrl, string siteName)
        : base(logger, baseUrl)
    {
        _siteName = siteName;
        AttachRateLimiter(JavScraperFactory.Limiter);
    }

    /// <inheritdoc />
    protected override string SiteName => _siteName;

    /// <inheritdoc />
    public override Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct)
        => Task.FromResult<JavVideo?>(null);

    /// <summary>Fetches one page with the scraper's headers and fallbacks.</summary>
    /// <param name="url">Absolute URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Page HTML, or <c>null</c>.</returns>
    internal Task<string?> FetchAsync(string url, CancellationToken ct) => GetHtmlAsync(url, ct);
}
