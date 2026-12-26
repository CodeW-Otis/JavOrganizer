using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Scheduled task that maintains the JavOrganizer collections from the
/// scraped library:
/// <list type="bullet">
/// <item>flat, prefixed box sets in Jellyfin's Collections library — one per
/// performer (<c>Actress - {name}</c> for female performers,
/// <c>Actor - {name}</c> for male performers), per genre
/// (<c>Genre - {name}</c>), per studio (<c>Studio - {name}</c>) and per
/// release year (<c>Year - {year}</c>), each group switched on
/// independently in the plugin settings,</item>
/// <item>each <b>performer collection</b> holds that performer's own videos
/// and carries their photo (or a cover from their own titles) as its
/// poster,</item>
/// <item>the system collections <c>Most Viewed (JavOrganizer)</c> and
/// <c>Most Liked (JavOrganizer)</c> (top 100 by plays or by likes/favorites
/// across every user) and <c>All Videos (JavOrganizer)</c> /
/// <c>Newest Releases (JavOrganizer)</c> (the whole scraped library or its
/// 100 most recent releases, newest first),</item>
/// <item>cleanup of legacy structure: wall cards and the retired
/// Series/Tag collections that earlier versions created are retired when
/// owned; nothing of that kind is generated any more.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>
/// The collections are flat: every collection is a top-level box set in
/// Jellyfin's Collections library, holding movies directly and recognisable
/// by its prefix. Nothing is nested under gender or studio "walls" — those
/// earlier cards are inert in the web UI and are only recognised so old ones
/// can be retired. Series and Tag collections are retired features and are
/// never built or adopted; owned legacy ones are cleaned up on each rebuild.
/// </para>
/// <para>
/// Only box sets carrying JavOrganizer's ownership marker (or a unique
/// unmarked box set whose name and overview exactly match a current plugin
/// template, which is adopted and marked first) are ever modified or
/// deleted. User-owned collections — including ones whose names merely look
/// like plugin collections — are left untouched and warned about; switching
/// a group off removes only its owned collections.
/// </para>
/// <para>
    /// Runs daily (default trigger 04:30) so the collections reflect fresh
/// scrapes; it can also be run on demand from Dashboard → Scheduled Tasks.
/// </para>
/// </remarks>
public sealed class JavCollectionsTask : IScheduledTask, IConfigurableScheduledTask
{
    private const string MostViewedName = "Most Viewed (JavOrganizer)";
    private const string MostLikedName = "Most Liked (JavOrganizer)";
    private const string AllVideosName = "All Videos (JavOrganizer)";
    private const string NewestReleasesName = "Newest Releases (JavOrganizer)";

    // Ownership marker stored in a collection's ProviderIds. Only a BoxSet
    // carrying this exact value may be modified or deleted by this task after
    // it is recognized (newly created or legacy-adopted) as ours; everything
    // else in the library is treated as user-owned and left untouched.
    private const string OwnershipKey = "JavOrganizer";
    private const string OwnershipValue = "collections-v1";
    private const string OwnershipCategoryKey = "JavOrganizer.collection";
    private const string CategoryActress = "performer:actress";
    private const string CategoryActor = "performer:actor";
    private const string CategoryMostViewed = "system:MostViewed";
    private const string CategoryMostLiked = "system:MostLiked";
    private const string CategoryAllVideos = "system:AllVideos";
    private const string CategoryNewestReleases = "system:NewestReleases";
    private const string CategoryGenre = "group:Genre";
    private const string CategoryStudio = "group:Studio";
    private const string CategoryYear = "group:Year";
    private const string CategoryWall = "wall";
    /// <summary>
    /// The exact overview strings this task wrote onto the browse walls. Walls
    /// are matched by name *and* overview, so a user's own collection with a
    /// generic name like "Genres" is never deleted.
    /// </summary>
    /// <remarks>
    /// Legacy-only keys: no wall is generated any more (they are inert in the
    /// web UI), these entries exist solely so
    /// <see cref="RetireWallCardsAsync"/> can still recognise and retire the
    /// wall cards older versions created. The "Series", "Tags" and "Other"
    /// entries refer to retired features and must be kept here for that
    /// clean-up — they are never used to build anything.
    /// </remarks>
    private static readonly Dictionary<string, string> WallOverviews = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Actresses"] = "Every actress in this library, each with her own collection inside this card — most watched first. Open one to see her videos.",
        ["Actors"] = "Every male actor in this library, each with his own collection inside this card — most watched first. Open one to see his videos.",
        ["Genres"] = "Every genre in this library, each with its own collection inside this card.",
        ["Studios"] = "Every studio in this library, each with its own collection inside this card. Open one to browse that studio's videos.",
        ["Series"] = "Every series in this library, each with its own collection inside this card.",
        ["Tags"] = "Every tag in this library, each with its own collection inside this card.",
        ["Other"] = "Optional groupings: studios, series and tags, each with its own card inside."
    };

    /// <summary>
    /// Name prefixes that mark a collection as belonging to one performer.
    /// </summary>
    private static readonly string[] PersonPrefixes = ["Actress - ", "Actor - "];

    /// <summary>
    /// Prefixes used by earlier releases; their collections are retired once
    /// so the renamed structure does not leave duplicates behind.
    /// </summary>
    private static readonly string[] LegacyPersonPrefixes = ["Actress: ", "Actor: "];

    private readonly ILibraryManager _libraryManager;
    private readonly ICollectionManager _collectionManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<JavCollectionsTask> _logger;

    // Collections observed once at the start of a run. Every ownership,
    // adoption and retirement decision uses this snapshot (plus the ids this
    // run created or adopted), never a fresh name-only lookup.
    private List<BoxSet> _collectionSnapshot = [];
    private HashSet<Guid> _ownedThisRun = [];
    private HashSet<string> _warnedCollections = new(StringComparer.OrdinalIgnoreCase);

    // Number of collection syncs that failed during the current run (swallowed
    // inside EnsureCollectionAsync). Zero means the run behaved as before; any
    // failure turns the run into a Failed scheduled task at the end.
    private int _collectionFailures;

    /// <summary>
    /// Initializes a new instance of the <see cref="JavCollectionsTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager used to query items and people.</param>
    /// <param name="collectionManager">Collection manager used to create and update collections.</param>
    /// <param name="userDataManager">User data manager providing play and like state.</param>
    /// <param name="userManager">User manager enumerating users to aggregate over.</param>
    /// <param name="logger">Logger scoped to this task.</param>
    public JavCollectionsTask(
        ILibraryManager libraryManager,
        ICollectionManager collectionManager,
        IUserDataManager userDataManager,
        IUserManager userManager,
        ILogger<JavCollectionsTask> logger)
    {
        _libraryManager = libraryManager;
        _collectionManager = collectionManager;
        _userDataManager = userDataManager;
        _userManager = userManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Update JavOrganizer Collections";

    /// <inheritdoc />
    public string Key => "JavOrganizerCollectionsUpdate";

    /// <inheritdoc />
    public string Description => "Rebuilds the selected JavOrganizer collections as flat, prefixed collections: performer collections (Actress - / Actor - names, with a photo as the poster), genre, studio and year collections, and the Most Viewed, Most Liked, All Videos and Newest Releases system collections. Each group has its own switch in the plugin settings; a group that is switched off has its owned collections removed. Legacy wall cards and the retired Series/Tag collections are retired when owned.";

    /// <inheritdoc />
    public string Category => "Library";

    /// <inheritdoc />
    public bool IsHidden => false;

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public bool IsLogged => true;

    /// <summary>
    /// One performer's credit: the videos they appear in, their gender, the
    /// role label shown on their collection, and the collection id once
    /// it exists.
    /// </summary>
    private sealed class PerformerEntry
    {
        /// <summary>Gets the ids of the videos this performer appears in.</summary>
        public List<Guid> Items { get; } = [];

        /// <summary>Gets or sets the performer's gender ("female" or "male").</summary>
        public string Gender { get; set; } = string.Empty;

        /// <summary>Gets or sets the role label ("Actress", "Male actor", "Director").</summary>
        public string Role { get; set; } = string.Empty;

        /// <summary>Gets or sets the id of the performer's collection, once synced.</summary>
        public Guid CollectionId { get; set; }

        /// <summary>Gets or sets the total play count across the performer's titles.</summary>
        public int TotalViews { get; set; }

        /// <summary>Gets or sets the poster source used for the performer's card and collection.</summary>
        public ImageSource? Poster { get; set; }
    }

    /// <summary>
    /// Where a card or collection poster comes from: the performer's own
    /// photo when a site published one, otherwise a cover from one of their
    /// titles — so no performer card is ever left blank.
    /// </summary>
    private sealed class ImageSource
    {
        /// <summary>Gets or sets the remote image URL.</summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>Gets or sets the row id used to make the cached file name stable per source.</summary>
        public string CacheKey { get; set; } = string.Empty;

        /// <summary>Gets or sets a value indicating whether this is the performer's own photo.</summary>
        public bool IsPortrait { get; set; }
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _collectionFailures = 0;

        var config = Plugin.EffectiveConfiguration;
        if (!config.BuildCollections)
        {
            _logger.LogInformation("JavOrganizer collections are disabled in the plugin settings");
            return;
        }

        var items = ListScrapedVideos();
        if (items.Count == 0)
        {
            // Still a normal (non-failed) return, but visible: an empty library
            // must not look like a successful collections rebuild.
            _logger.LogWarning("No JavOrganizer-scraped videos found; nothing to collect");
            return;
        }

        // One snapshot of the library's collections for the whole run. All
        // ownership, adoption and retirement decisions are made against it,
        // so a collection created or adopted earlier in this run is still
        // recognized later on even if a repository read lags behind.
        _collectionSnapshot = ListCollections();
        _ownedThisRun = [];
        _warnedCollections = new(StringComparer.OrdinalIgnoreCase);

        // Retire legacy cards and names only where they are provably ours;
        // unowned collections are kept and warned about.
        RetireLegacyStructure();

        // The item map backs release-date ordering and per-video lookups.
        var byId = items.ToDictionary(i => i.Id);

        // Gender knowledge and performer photos come from the plugin's own
        // scrape cache: each cached record holds separated female/male cast
        // lists and the portraits the site embedded, which is the only
        // reliable source (Jellyfin people carry no gender and often no
        // image).
        var indexes = JavCache.LoadIndexes(_logger);
        var genderByPerson = indexes.Gender;
        var aliasByPerson = indexes.Alias;
        var photoByPerson = LoadPersonPhotos(items, indexes.Photos);

        // A performer written two ways ("Yua Mikami" / "Yua Mikami（三上悠亜）")
        // is one person: the sites' star ids say so. Carry the photo across to
        // the name that will be displayed, or the merged card loses its face.
        foreach (var (rawName, canonicalName) in aliasByPerson)
        {
            if (!photoByPerson.ContainsKey(canonicalName) && photoByPerson.TryGetValue(rawName, out var photo))
            {
                photoByPerson[canonicalName] = photo;
            }
        }

        var byPerson = CollectPerformers(items, genderByPerson, aliasByPerson);
        if (aliasByPerson.Count > 0)
        {
            _logger.LogInformation(
                "JavOrganizer collections: merged {Count} performer name spellings that share a star id",
                aliasByPerson.Count);
        }

        // Real performer data lives on the profile pages the scrapers linked
        // but never fetched: JavTrailers carries a portrait, AvDanYuWiki the
        // aliases and reading. Read a bounded number per run (cached for
        // months) so cards get faces and name variants fold together.
        await EnrichPerformersFromProfilesAsync(byPerson, indexes.Profiles, photoByPerson, cancellationToken)
            .ConfigureAwait(false);
        _logger.LogInformation(
            "JavOrganizer collections: {Videos} videos, {Performers} credited people, {Photos} with a cached photo",
            items.Count,
            byPerson.Count,
            photoByPerson.Count);
        progress.Report(15);

        // ---- Per-performer collections (movies inside) ----
        var peopleBuilt = 0;
        foreach (var (person, entry) in byPerson)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Items.Count < Math.Max(1, config.MinVideosPerCollection))
            {
                continue;
            }

            if (!IsPerformerGroupEnabled(entry.Gender, config))
            {
                // The person's wall is switched off, so no per-person
                // collection is built for them this run.
                continue;
            }

            var ordered = OrderByRelease(byId, entry.Items);
            var collectionName = PrefixFor(entry.Gender) + person;
            var overview = $"{entry.Role} — appears in {entry.Items.Count} videos in this library.";
            var category = entry.Gender == "female" ? CategoryActress : CategoryActor;

            var collection = await SyncMovieCollectionAsync(collectionName, ordered, overview, category, cancellationToken)
                .ConfigureAwait(false);
            if (collection is null)
            {
                continue;
            }

            entry.CollectionId = collection.Id;
            peopleBuilt++;

            // The performer's poster: their own photo when a site published
            // one, otherwise a cover from one of their own titles. Applied
            // to both the person item (the face shown on cast rows) and the
            // collection card.
            entry.Poster = ResolvePoster(person, entry.Items, byId, photoByPerson, indexes.Identity, aliasByPerson);
            if (entry.Poster is not null)
            {
                var stored = await StoreImageAsync(collection, person, entry.Poster, cancellationToken).ConfigureAwait(false);
                await TrySetPersonItemImageAsync(person, entry.Poster, stored, cancellationToken).ConfigureAwait(false);
            }

            progress.Report(15 + (25.0 * peopleBuilt / Math.Max(1, byPerson.Count)));
        }

        // Retire performer collections left over from earlier runs that are
        // no longer warranted (a re-scraped library can drop a person below
        // the minimum, or split one name into two spellings).
        var retiredPeople = RetireStalePersonCollections(byPerson, config.MinVideosPerCollection);

        // ---- Library-wide play / like stats, aggregated over all users ----
        progress.Report(45);
        var (playCounts, likeScores) = await AggregateUserDataAsync(items, cancellationToken).ConfigureAwait(false);

        foreach (var (person, entry) in byPerson)
        {
            var views = 0;
            foreach (var id in entry.Items)
            {
                playCounts.TryGetValue(id, out var plays);
                views += plays;
            }

            entry.TotalViews = views;
        }

        // ---- Most Viewed / Most Liked ----
        progress.Report(60);
        var mostViewed = playCounts
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Take(100)
            .Select(kv => kv.Key)
            .ToList();
        if (mostViewed.Count > 0)
        {
            await SyncMovieCollectionAsync(MostViewedName, mostViewed, "Top 100 most played videos across all users.", CategoryMostViewed, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RetireOwnedByName(MostViewedName);
        }

        progress.Report(65);
        var mostLiked = likeScores
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Take(100)
            .Select(kv => kv.Key)
            .ToList();
        if (mostLiked.Count > 0)
        {
            await SyncMovieCollectionAsync(MostLikedName, mostLiked, "Top 100 videos by likes and favorites across all users.", CategoryMostLiked, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RetireOwnedByName(MostLikedName);
        }

        // ---- Performer walls ----
        // Jellyfin's box-set library lists every collection recursively in one
        // flat grid and ignores a collection's ParentId (verified on 12.1: the
        // API accepts parentId but stores children at the library root, nested
        // [boxset] folders are skipped by the scanner, and tapping a card is a
        // no-op). Nested walls therefore cannot render, so the groups are
        // expressed through the "Actor - …" / "Actress - …" / "Genre - …" /
        // "Studio - …" names, which sort into contiguous blocks in that grid.
        progress.Report(70);
        var femaleMembers = config.BuildActressCollections
            ? GenderMembers(byPerson, "female", config.MinVideosPerCollection)
            : [];
        var maleMembers = config.BuildActorCollections
            ? GenderMembers(byPerson, "male", config.MinVideosPerCollection)
            : [];

        // ---- All Videos / Newest Releases ----
        progress.Report(78);
        var allOrdered = OrderByRelease(byId, [.. byId.Keys]);
        if (config.BuildAllVideosCollection)
        {
            await SyncMovieCollectionAsync(AllVideosName, allOrdered, $"Every scraped video in this library ({allOrdered.Count} titles), newest first.", CategoryAllVideos, cancellationToken).ConfigureAwait(false);

            progress.Report(82);
            await SyncMovieCollectionAsync(NewestReleasesName, allOrdered.Take(100).ToList(), "The 100 most recently released videos in this library.", CategoryNewestReleases, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RetireOwnedByName(AllVideosName);
            RetireOwnedByName(NewestReleasesName);
        }

        // ---- Optional grouped collections: genre / studio / year ----
        var genreCollections = new List<(string Name, List<Guid> Ids, Guid CollectionId)>();
        var studioCollections = new List<(string Name, List<Guid> Ids, Guid CollectionId)>();
        var yearCollections = new List<(string Name, List<Guid> Ids, Guid CollectionId)>();

        if (config.BuildGenreCollections)
        {
            progress.Report(86);
            genreCollections = await SyncGroupedCollectionsAsync(
                items,
                item => item.Genres,
                "Genre - {0}",
                (name, ids) => $"{ids.Count} {name} videos in this library.",
                config.MinVideosPerCollection,
                CategoryGenre,
                ["Genre - ", "Genre: "],
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RetireGroupedCollections("Genre - ");
            RetireGroupedCollections("Genre: ");
        }

        if (config.BuildStudioCollections)
        {
            progress.Report(88);
            studioCollections = await SyncGroupedCollectionsAsync(
                items,
                item => item.Studios,
                "Studio - {0}",
                (name, ids) => $"All {ids.Count} videos from studio {name} in this library.",
                config.MinVideosPerCollection,
                CategoryStudio,
                ["Studio - ", "Studio: "],
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RetireGroupedCollections("Studio - ");
            RetireGroupedCollections("Studio: ");
        }

        // Series and Tag collections are retired features, never generated or
        // adopted any more: Jellyfin's Movie items never carry a series name,
        // and item Tags mirror labels/genres that the genre collections
        // already carry. Any legacy owned collections in those groups are
        // retired on every run, regardless of the old BuildSeriesCollections /
        // BuildTagCollections flags (which the task ignores). Unowned
        // look-alike collections are kept and warned about once.
        RetireGroupedCollections("Series - ");
        RetireGroupedCollections("Series: ");
        RetireGroupedCollections("Tag - ");
        RetireGroupedCollections("Tag: ");

        if (config.BuildYearCollections)
        {
            progress.Report(94);
            yearCollections = await SyncGroupedCollectionsAsync(
                items,
                item => item.ProductionYear is > 1900 ? [item.ProductionYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)] : [],
                "Year - {0}",
                (name, ids) => $"{ids.Count} videos released in {name}.",
                config.MinVideosPerCollection,
                CategoryYear,
                ["Year - ", "Year: "],
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RetireGroupedCollections("Year - ");
            RetireGroupedCollections("Year: ");
        }

        // ---- Retire the walls earlier builds created ----
        // They are inert in the web UI: the grid lists the library
        // recursively, so a card opens nothing. Their presence only added
        // unclickable rows, so they are removed; the grouped collections stay
        // flat and are recognisable by their name prefixes.
        await RetireWallCardsAsync(cancellationToken).ConfigureAwait(false);

        var groupsBuilt = genreCollections.Count + studioCollections.Count + yearCollections.Count;
        var collectionsBuilt = peopleBuilt + groupsBuilt
            + (mostViewed.Count > 0 ? 1 : 0)
            + (mostLiked.Count > 0 ? 1 : 0)
            + (config.BuildAllVideosCollection ? 2 : 0);

        _logger.LogInformation(
            "JavOrganizer collections updated: {People} performer collections ({Female} female / {Male} male), {Groups} grouped collections (genre/studio/year), {Viewed} most-viewed, {Liked} most-liked, {Total} all-videos, {Retired} stale performer collections retired, {Failed} failed",
            peopleBuilt,
            femaleMembers.Count,
            maleMembers.Count,
            groupsBuilt,
            mostViewed.Count,
            mostLiked.Count,
            config.BuildAllVideosCollection ? allOrdered.Count : 0,
            retiredPeople,
            _collectionFailures);

        // A swallowed sync failure must not look like a completed run: log a
        // clear error summary and fail the task so Jellyfin records it as
        // Failed with this message. A run with zero failures reports Completed
        // exactly as before.
        if (_collectionFailures > 0)
        {
            _logger.LogError("{Summary}", FormatCollectionFailureSummary(_collectionFailures, collectionsBuilt));
        }

        progress.Report(100);
        ThrowIfCollectionFailures(_collectionFailures, collectionsBuilt);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // After the cache cleanup, so people from fresh scrapes are in.
        yield return JavApiCompat.DailyTrigger(TimeSpan.FromHours(4).Add(TimeSpan.FromMinutes(30)));
    }

    // -----------------------------------------------------------------
    // Performer discovery
    // -----------------------------------------------------------------

    /// <summary>
    /// Groups every credited performer by the videos they appear in.
    /// Directors are grouped too, but a credit whose gender cannot be
    /// resolved belongs to no wall and therefore gets no collection — it
    /// still shows on the movie's cast row, which is where Jellyfin reads it.
    /// </summary>
    /// <param name="items">All scraped videos.</param>
    /// <param name="genderByPerson">Performer → gender index from the scrape cache.</param>
    /// <param name="aliasByPerson">Performer spelling → the display name kept for it.</param>
    /// <returns>Performer name → credit entry.</returns>
    private Dictionary<string, PerformerEntry> CollectPerformers(
        List<Movie> items,
        Dictionary<string, string> genderByPerson,
        Dictionary<string, string> aliasByPerson)
    {
        var byPerson = new Dictionary<string, PerformerEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            foreach (var person in JavApiCompat.GetPeople(_libraryManager, item))
            {
                if (string.IsNullOrWhiteSpace(person.Name))
                {
                    continue;
                }

                // One performer, one key: the sites' shared star ids decide
                // which spellings mean the same person, so "Yua Mikami" and
                // "Yua Mikami（三上悠亜）" end up on a single card.
                var name = aliasByPerson.TryGetValue(person.Name, out var canonical)
                    ? canonical
                    : person.Name;

                if (!byPerson.TryGetValue(name, out var entry))
                {
                    var gender = genderByPerson.TryGetValue(person.Name, out var known)
                        ? known
                        : genderByPerson.TryGetValue(name, out known)
                            ? known
                            : GuessGender(person.Name, item);
                    entry = new PerformerEntry
                    {
                        Gender = gender,
                        Role = DescribeRole(person, gender)
                    };
                    byPerson[name] = entry;
                }

                if (!entry.Items.Contains(item.Id))
                {
                    entry.Items.Add(item.Id);
                }
            }
        }

        return byPerson;
    }

    /// <summary>
    /// Guesses a person's gender from an item's cached scrape record when
    /// the global index has no entry yet. Directors stay ungendered.
    /// </summary>
    /// <param name="personName">The person to look up.</param>
    /// <param name="item">An item the person appears in.</param>
    /// <returns>"female", "male" or an empty string.</returns>
    private static string GuessGender(string personName, Movie item)
    {
        var record = JavCache.TryReadForItem(item.Path, item.Name, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        if (record is null)
        {
            return string.Empty;
        }

        if (record.Actresses.Any(a => string.Equals(a, personName, StringComparison.OrdinalIgnoreCase)))
        {
            return "female";
        }

        if (record.MaleActors.Any(a => string.Equals(a, personName, StringComparison.OrdinalIgnoreCase)))
        {
            return "male";
        }

        return string.Empty;
    }

    /// <summary>
    /// Describes a person's credited role for the collection overview,
    /// gender-aware where the gender is known.
    /// </summary>
    /// <param name="person">The credited person.</param>
    /// <param name="gender">Known gender: "female", "male" or empty.</param>
    /// <returns>A short role label, e.g. "Actress" or "Male actor".</returns>
    private static string DescribeRole(PersonInfo person, string gender)
    {
        var isDirector = JavApiCompat.IsDirector(person);
        if (isDirector)
        {
            return "Director";
        }

        return gender switch
        {
            "female" => "Actress",
            "male" => "Male actor",
            _ => "Actress/Actor"
        };
    }

    /// <summary>
    /// Maps a gender to the collection-name prefix used for that person's own
    /// collection, matching the library hierarchy ("Actress - …" / "Actor - …").
    /// </summary>
    /// <param name="gender">"female", "male" or empty.</param>
    /// <returns>The name prefix.</returns>
    internal static string PrefixFor(string gender) => gender switch
    {
        "female" => "Actress - ",
        "male" => "Actor - ",
        _ => string.Empty
    };

    /// <summary>
    /// Orders item ids by their release date, newest first, so every
    /// collection is browsable chronologically. Items without a date sink
    /// to the end in name order.
    /// </summary>
    /// <param name="byId">Item id → movie map.</param>
    /// <param name="ids">The ids to order.</param>
    /// <returns>Release-date-ordered ids.</returns>
    private static List<Guid> OrderByRelease(Dictionary<Guid, Movie> byId, IEnumerable<Guid> ids)
    {
        return ids
            .Where(byId.ContainsKey)
            .OrderByDescending(id => byId[id].PremiereDate ?? DateTime.MinValue)
            .ThenBy(id => byId[id].SortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Picks the performers that belong on one gender card, most watched
    /// first, each with the collection id built earlier in this run.
    /// </summary>
    /// <param name="byPerson">Performer entries.</param>
    /// <param name="gender">"female" or "male".</param>
    /// <param name="minVideos">Minimum videos a performer needs for a collection.</param>
    /// <returns>Ordered (performer, entry) pairs that have a collection.</returns>
    private static List<(string Name, PerformerEntry Entry)> GenderMembers(
        Dictionary<string, PerformerEntry> byPerson,
        string gender,
        int minVideos)
    {
        var minimum = Math.Max(1, minVideos);
        return byPerson
            .Where(kv => kv.Value.Gender == gender
                && kv.Value.CollectionId != Guid.Empty
                && kv.Value.Items.Count >= minimum)
            .OrderByDescending(kv => kv.Value.TotalViews)
            .ThenByDescending(kv => kv.Value.Items.Count)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    // -----------------------------------------------------------------
    // Poster resolution
    // -----------------------------------------------------------------

    /// <summary>
    /// Builds the performer-name → photo-URL map, preferring fresh cached
    /// records and falling back to stale ones so a photo cached months ago
    /// still puts a face on the card.
    /// </summary>
    /// <param name="items">All scraped videos.</param>
    /// <param name="photos">Photo index from the cache pass this run already made.</param>
    /// <returns>Performer name → portrait URL.</returns>
    private Dictionary<string, string> LoadPersonPhotos(List<Movie> items, Dictionary<string, string> photos)
    {
        if (photos.Count > 0)
        {
            return photos;
        }

        // Nothing fresh in the cache: every cached record has aged out of
        // its TTL, but the URLs are still perfectly good image sources.
        _logger.LogInformation("JavOrganizer: no fresh cached performer photos; reading expired cache records for portraits");

        foreach (var item in items)
        {
            var stale = JavCache.TryReadStaleForItem(item.Path, item.Name, _logger);
            if (stale is null)
            {
                continue;
            }

            foreach (var (name, url) in stale.PersonImageUrls)
            {
                if (!string.IsNullOrWhiteSpace(url))
                {
                    photos.TryAdd(name, url);
                }
            }
        }

        _logger.LogInformation(
            "JavOrganizer: recovered {Count} performer portraits from expired cache records",
            photos.Count);
        return photos;
    }

    /// <summary>
    /// Resolves the image that should appear on a performer's collection
    /// card and person item: their own photo when a site published one,
    /// otherwise a still from the cover of one of their own titles — so a
    /// performer with videos never shows an empty card.
    /// </summary>
    /// <param name="person">Performer name.</param>
    /// <param name="itemIds">The performer's video ids.</param>
    /// <param name="byId">Item id → movie map.</param>
    /// <param name="photoByPerson">Performer name → portrait URL (cache photos, profile photos, stale recovery, alias propagation).</param>
    /// <param name="identity">Provenance-aware identity index for safe attribution.</param>
    /// <param name="aliasByPerson">Performer spelling → the display name kept for it.</param>
    /// <returns>The poster source, or <c>null</c> when neither exists.</returns>
    private static ImageSource? ResolvePoster(
        string person,
        List<Guid> itemIds,
        Dictionary<Guid, Movie> byId,
        Dictionary<string, string> photoByPerson,
        JavCache.PersonIdentityIndex identity,
        Dictionary<string, string> aliasByPerson)
    {
        // Identity-safe attribution: exact name, alias canonical name, or a
        // fragment match only when every candidate belongs to one identity.
        // Two namesakes sharing a romanized fragment never get each other's
        // photo — the resolver returns null and the cover fallback applies.
        var portrait = JavPersonProfiles.ResolvePersonPhoto(person, identity, photoByPerson, aliasByPerson);
        if (!string.IsNullOrWhiteSpace(portrait))
        {
            return new ImageSource { Url = portrait, CacheKey = "portrait", IsPortrait = true };
        }

        // Fallback: the cover of the performer's most recent scraped title.
        foreach (var id in itemIds)
        {
            if (byId.TryGetValue(id, out var item)
                && item.ProviderIds.TryGetValue(JavMetadataProvider.ProviderIdKey, out var videoId))
            {
                var record = JavCache.FindByVideoId(videoId, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                if (record?.CoverUrl is { Length: > 0 } cover && JavHttp.IsUsableImageUrl(cover))
                {
                    return new ImageSource { Url = cover, CacheKey = id.ToString("N"), IsPortrait = false };
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Outcome of storing an image for an item: the local file when it was
    /// stored, and whether attaching the remote URL as a fallback is allowed.
    /// The fallback is allowed only when the URL passed the synchronous and
    /// public-DNS validation and the download failed transiently; it is never
    /// allowed for an invalid or blocked URL (or a blocked download), so a
    /// non-public remote URL is never persisted on an item.
    /// </summary>
    /// <param name="StoredPath">Local image file path when the image was stored, otherwise <c>null</c>.</param>
    /// <param name="AllowRemoteFallback">Whether the caller may attach the validated remote URL as a fallback.</param>
    internal readonly record struct ImageStoreResult(string? StoredPath, bool AllowRemoteFallback)
    {
        /// <summary>Gets the outcome for "nothing stored and no remote fallback allowed".</summary>
        public static ImageStoreResult None => new(null, false);
    }

    /// <summary>
    /// Decides whether the remote URL of an image source may be attached to an
    /// item as a fallback: only when <see cref="ImageStoreResult.AllowRemoteFallback"/>
    /// is set (validated public URL, transient download failure) and nothing
    /// was stored locally. A blocked or invalid URL is never attached.
    /// </summary>
    /// <param name="outcome">The outcome of the store attempt.</param>
    /// <returns><c>true</c> when attaching the remote URL is allowed.</returns>
    internal static bool AllowsRemoteFallback(ImageStoreResult outcome)
        => outcome.AllowRemoteFallback && outcome.StoredPath is null;

    /// <summary>
    /// Gets the sidecar path recording which source URL produced a stored
    /// collection image: <c>{CacheKey}.source</c> next to <c>{CacheKey}.jpg</c>.
    /// </summary>
    /// <param name="imagePath">Stored image file path.</param>
    /// <returns>The sidecar marker path.</returns>
    internal static string SourceMarkerPathFor(string imagePath)
        => Path.ChangeExtension(imagePath, ".source");

    /// <summary>
    /// Reports whether a stored collection image is still the current image
    /// for <paramref name="sourceUrl"/>: the image file must exist together
    /// with its sidecar marker, and the marker content must equal the URL.
    /// Missing, unreadable or mismatching markers make a legacy/mismatched
    /// image refresh once (then it is tracked). Same-URL server-side byte
    /// rotation (ETag/Last-Modified) is out of scope.
    /// </summary>
    /// <param name="imagePath">Stored image file path.</param>
    /// <param name="sourceUrl">The current source URL.</param>
    /// <returns><c>true</c> when the local image may be reused without downloading.</returns>
    internal static bool StoredImageMatchesSource(string? imagePath, string? sourceUrl)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(imagePath) || string.IsNullOrWhiteSpace(sourceUrl) || !File.Exists(imagePath))
            {
                return false;
            }

            var marker = SourceMarkerPathFor(imagePath);
            if (!File.Exists(marker))
            {
                return false;
            }

            return string.Equals(File.ReadAllText(marker).Trim(), sourceUrl.Trim(), StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes all bytes to <paramref name="target"/> atomically: a unique
    /// temporary file in the same directory is written first and then renamed
    /// over the target (replacing an existing file); the temporary file is
    /// removed on failure.
    /// </summary>
    /// <param name="target">Final file path.</param>
    /// <param name="bytes">Bytes to write.</param>
    internal static void WriteBytesAtomic(string target, byte[] bytes)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            MoveReplacing(temp, target);
        }
        finally
        {
            if (File.Exists(temp))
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
    /// Writes text to <paramref name="target"/> atomically through a unique
    /// temporary file in the same directory (see <see cref="WriteBytesAtomic"/>).
    /// </summary>
    /// <param name="target">Final file path.</param>
    /// <param name="text">Text to write.</param>
    internal static void WriteTextAtomic(string target, string text)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            MoveReplacing(temp, target);
        }
        finally
        {
            if (File.Exists(temp))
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
    /// Moves a temporary file over its target: <see cref="File.Replace(string, string, string)"/>
    /// on Windows when the target exists (works while a shared-delete reader
    /// holds it), a plain overwriting move otherwise.
    /// </summary>
    /// <param name="temp">Temporary file in the target's directory.</param>
    /// <param name="target">Final path.</param>
    private static void MoveReplacing(string temp, string target)
    {
        if (OperatingSystem.IsWindows() && File.Exists(target))
        {
            File.Replace(temp, target, destinationBackupFileName: null);
        }
        else
        {
            File.Move(temp, target, overwrite: true);
        }
    }

    /// <summary>
    /// Computes the directory a Person owns for its stored image copies: the
    /// Person's own internal metadata folder when available, otherwise a
    /// stable directory under the plugin data folder (falling back to the
    /// temp directory only when no plugin instance exists, e.g. offline tools).
    /// </summary>
    /// <param name="internalMetadataPath">The Person's internal metadata folder, or <c>null</c>.</param>
    /// <param name="personId">The Person's item id.</param>
    /// <param name="pluginDataFolderPath">The plugin data folder, or <c>null</c>.</param>
    /// <returns>The person-owned image directory.</returns>
    internal static string PersonImageDirectoryFor(string? internalMetadataPath, Guid personId, string? pluginDataFolderPath)
    {
        if (!string.IsNullOrWhiteSpace(internalMetadataPath))
        {
            return Path.Combine(internalMetadataPath, "images");
        }

        var root = string.IsNullOrWhiteSpace(pluginDataFolderPath)
            ? Path.Combine(Path.GetTempPath(), "JavOrganizer")
            : pluginDataFolderPath;
        return Path.Combine(root, "person-images", personId.ToString("N"));
    }

    /// <summary>
    /// Resolves the person-owned image directory for a Person item. Jellyfin
    /// does not guarantee an internal metadata path for every Person instance,
    /// so a throwing or empty result falls back to a stable plugin data
    /// directory (never the collection's folder).
    /// </summary>
    /// <param name="person">The person item.</param>
    /// <returns>The person-owned image directory.</returns>
    internal static string ResolvePersonImageDirectory(BaseItem person)
    {
        string? internalPath;
        try
        {
            internalPath = person.GetInternalMetadataPath();
        }
        catch (Exception)
        {
            internalPath = null;
        }

        return PersonImageDirectoryFor(internalPath, person.Id, Plugin.Instance?.DataFolderPath);
    }

    /// <summary>
    /// Copies a downloaded collection image into the Person's own directory so
    /// the person's image survives retirement/deletion of the collection whose
    /// folder held the original download. The copy keeps the source file name,
    /// preserves the bytes, is written atomically (unique temp file in the
    /// destination directory, then moved over the target; temp cleaned up on
    /// failure), and overwrites an older copy (rotation). If the source already
    /// is the destination path it is returned without copying. Returns the
    /// destination path, or <c>null</c> when the source is missing or the copy
    /// failed.
    /// </summary>
    /// <param name="sourcePath">Downloaded collection image file path.</param>
    /// <param name="personInternalMetadataDir">Person-owned destination directory.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The person-owned file path, or <c>null</c> on failure.</returns>
    internal static async Task<string?> StorePersonImageFileAsync(string? sourcePath, string? personInternalMetadataDir, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(personInternalMetadataDir))
            {
                return null;
            }

            var sourceFull = Path.GetFullPath(sourcePath);
            if (!File.Exists(sourceFull))
            {
                return null;
            }

            var fileName = Path.GetFileName(sourceFull);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            var directory = Path.GetFullPath(personInternalMetadataDir);
            var destination = Path.GetFullPath(Path.Combine(directory, fileName));
            if (string.Equals(sourceFull, destination, StringComparison.OrdinalIgnoreCase))
            {
                return destination;
            }

            Directory.CreateDirectory(directory);
            var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var input = new FileStream(sourceFull, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                MoveReplacing(temp, destination);
                return destination;
            }
            finally
            {
                if (File.Exists(temp))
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Downloads a poster through the shared image pipeline and attaches it
    /// to the collection. The image is stored on disk (so Jellyfin can also
    /// generate the landscape/backdrop crops it needs) and referenced by
    /// path; if the download fails transiently, the remote URL is attached
    /// instead so the card still renders — but only after the URL passed the
    /// public-address validation. An invalid or blocked URL is never attached
    /// as a remote image.
    /// </summary>
    /// <remarks>
    /// The download is skipped when the item already carries the image this
    /// source would produce. Without that check every run re-fetched every
    /// performer's portrait from the remote CDNs — minutes of pointless
    /// traffic and repository churn on each daily pass, for bytes that are
    /// already on disk. The skip only trusts a local file with this cache
    /// key or a remote URL equal to the validated source URL; any other
    /// existing path is re-downloaded/re-validated instead of being kept as
    /// the answer.
    /// </remarks>
    /// <param name="item">The collection receiving the poster.</param>
    /// <param name="ownerName">The performer the image belongs to.</param>
    /// <param name="source">Where the image comes from.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The store outcome (stored file and whether a remote fallback is allowed).</returns>
    private async Task<ImageStoreResult> StoreImageAsync(BaseItem item, string ownerName, ImageSource source, CancellationToken ct)
    {
        try
        {
            // Untrusted scraped URL: reject it synchronously (scheme, literal
            // IP, localhost names, credentials, backslashes) before touching
            // the item, then resolve the host and require every address to be
            // public. A blocked URL is neither downloaded nor attached.
            if (!JavHttp.IsUsableImageUrl(source.Url))
            {
                _logger.LogDebug("Skipping an image for '{Name}': the URL is not a usable public HTTP(S) image URL", ownerName);
                return ImageStoreResult.None;
            }

            if (!await JavHttp.IsPubliclyResolvableImageUrlAsync(source.Url, ct).ConfigureAwait(false))
            {
                _logger.LogDebug("Skipping an image for '{Name}': the host does not resolve exclusively to public addresses", ownerName);
                return ImageStoreResult.None;
            }

            var existing = item.GetImageInfo(ImageType.Primary, 0);
            if (existing is not null && !string.IsNullOrWhiteSpace(existing.Path))
            {
                // Already showing this exact source: the file for this cache
                // key is present, or the remote URL matches the source that has
                // just passed the public validation above. Any other existing
                // path (including a remote URL that would not pass validation)
                // is not treated as the answer: fall through to re-download and
                // re-validate.
                var sameFile = existing.Path.EndsWith($"{source.CacheKey}.jpg", StringComparison.OrdinalIgnoreCase)
                    && StoredImageMatchesSource(existing.Path, source.Url);
                if (sameFile)
                {
                    return new ImageStoreResult(existing.Path, AllowRemoteFallback: false);
                }

                var sameUrl = string.Equals(existing.Path, source.Url, StringComparison.OrdinalIgnoreCase);
                if (sameUrl)
                {
                    return new ImageStoreResult(null, AllowRemoteFallback: true);
                }
            }

            var stored = await DownloadImageAsync(item, ownerName, source, ct).ConfigureAwait(false);
            if (stored is not null)
            {
                item.SetImagePath(ImageType.Primary, stored);
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                return new ImageStoreResult(stored, AllowRemoteFallback: false);
            }

            // Transient download failure (or the CDN refused this server): the
            // URL itself passed public validation, so attach it as a remote
            // fallback for Jellyfin's own image pipeline to retry through the
            // guarded provider. Blocked URLs never reach this point.
            item.SetImage(new ItemImageInfo
            {
                Path = source.Url,
                Type = ImageType.Primary,
                DateModified = DateTime.UtcNow
            }, 0);
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            return new ImageStoreResult(null, AllowRemoteFallback: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ImageUrlBlockedException)
        {
            // Blocked during the download (DNS rebinding, a redirect to a
            // non-public target, a blocked literal): leave the item untouched
            // and never attach the remote URL.
            _logger.LogDebug("Refusing an image for '{Name}': the URL, its host or a redirect is not public", ownerName);
            return ImageStoreResult.None;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not apply an image to '{Name}'", ownerName);
            return ImageStoreResult.None;
        }
    }

    /// <summary>
    /// Downloads an image to the item's own image folder. The file name is
    /// stable per source, so re-running the task overwrites the same file
    /// instead of accumulating copies.
    /// </summary>
    /// <param name="item">The item that will own the file.</param>
    /// <param name="ownerName">The performer the image belongs to.</param>
    /// <param name="source">Where the image comes from.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored file path, or <c>null</c> on failure.</returns>
    private async Task<string?> DownloadImageAsync(BaseItem item, string ownerName, ImageSource source, CancellationToken ct)
    {
        if (!JavHttp.IsUsableImageUrl(source.Url))
        {
            return null;
        }

        try
        {
            using var response = await JavHttp.GetImageResponse(source.Url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "Image for '{Name}' answered HTTP {Status}",
                    ownerName,
                    (int)response.StatusCode);
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length < 512)
            {
                // Anything this small is an error page or a spacer, not a photo.
                return null;
            }

            var dir = item.GetInternalMetadataPath();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{source.CacheKey}.jpg");
            ct.ThrowIfCancellationRequested();

            // Atomic image write plus a sidecar marker recording the source
            // URL: the stored file is reused only while that URL is unchanged,
            // so a changed portrait URL re-downloads instead of keeping the
            // old face forever. Legacy images without a marker refresh once.
            WriteBytesAtomic(path, bytes);
            WriteTextAtomic(SourceMarkerPathFor(path), source.Url);
            return path;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ImageUrlBlockedException)
        {
            // A blocked URL/host/redirect is not a transient failure: let it
            // reach StoreImageAsync, which refuses the remote fallback too.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Downloading the image for '{Name}' failed", ownerName);
            return null;
        }
    }

    /// <summary>
    /// Gives the person item its own copy of the photo, so performer cards
    /// show a face in the library, in cast rows and in search results — and
    /// keep it when the collection whose folder held the download is retired
    /// or deleted. The downloaded collection file is copied into the person's
    /// own directory, and only that person-owned path is set on the person.
    /// The remote-URL fallback stays guarded by JAV-009: never for a blocked
    /// or invalid URL. Everything is awaited (no sync-over-async); caller
    /// cancellation propagates, any other failure is logged and leaves the
    /// person's existing image untouched (one person never fails the task).
    /// </summary>
    /// <param name="personName">The performer to decorate.</param>
    /// <param name="source">The image to apply.</param>
    /// <param name="outcome">The outcome of storing the image for the collection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the person was handled (or skipped).</returns>
    private async Task TrySetPersonItemImageAsync(string personName, ImageSource source, ImageStoreResult outcome, CancellationToken ct)
    {
        try
        {
            var person = _libraryManager.GetPerson(personName);
            if (person is null)
            {
                return;
            }

            if (outcome.StoredPath is not null)
            {
                // Copy the downloaded collection file into the Person's own
                // directory and point the person at that copy — never at the
                // collection's folder, which disappears with the collection.
                var personDirectory = ResolvePersonImageDirectory(person);
                var ownedPath = await StorePersonImageFileAsync(outcome.StoredPath, personDirectory, ct).ConfigureAwait(false);
                if (ownedPath is null)
                {
                    _logger.LogDebug(
                        "Could not copy the photo for '{Person}' into the person's own image folder; keeping any existing person image",
                        personName);
                    return;
                }

                // SetImage with a fresh DateModified updates the stored image
                // info and mtime/tag so clients invalidate cached copies after
                // a rotation.
                person.SetImage(new ItemImageInfo
                {
                    Path = ownedPath,
                    Type = ImageType.Primary,
                    DateModified = DateTime.UtcNow
                }, 0);
                await person.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                return;
            }

            // Persist the remote URL on the person only when the store outcome
            // allows it (validated public URL, transient failure). A blocked
            // or invalid URL — or a blocked download — is never attached here.
            if (!AllowsRemoteFallback(outcome) || !JavHttp.IsUsableImageUrl(source.Url))
            {
                return;
            }

            if (person.HasImage(ImageType.Primary, 0))
            {
                return;
            }

            person.SetImage(new ItemImageInfo
            {
                Path = source.Url,
                Type = ImageType.Primary,
                DateModified = DateTime.UtcNow
            }, 0);
            await person.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not set the library photo for '{Person}'", personName);
        }
    }

    // -----------------------------------------------------------------
    // Collection syncing
    // -----------------------------------------------------------------

    /// <summary>
    /// Creates the named collection when missing and replaces its content so
    /// it exactly mirrors the given movie ids, newest first. A box set that
    /// previously held nested collections (a gender card, or a person whose
    /// collection once contained links) is cleared first, so switching a
    /// collection between shapes never leaves stale members behind.
    /// </summary>
    /// <param name="name">Collection display name.</param>
    /// <param name="ids">Ordered movie ids for the collection.</param>
    /// <param name="overview">Overview text describing the collection.</param>
    /// <param name="category">Ownership category recorded on a new or adopted collection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The synced box set, or <c>null</c> when it was skipped (conflict) or creation failed.</returns>
    private async Task<BoxSet?> SyncMovieCollectionAsync(
        string name,
        IReadOnlyList<Guid> ids,
        string overview,
        string category,
        CancellationToken ct)
    {
        var collection = await EnsureCollectionAsync(name, overview, category, ct).ConfigureAwait(false);
        if (collection is null)
        {
            return null;
        }

        try
        {
            await ClearNestedLinksAsync(collection, ct).ConfigureAwait(false);

            // Set-based diff: the All Videos collection holds the whole library,
            // and list-contains checks there are quadratic in the library size.
            var current = collection.GetLinkedChildren().Select(c => c.Id).ToHashSet();
            var wantedSet = ids.ToHashSet();
            var wanted = ids.Where(id => !current.Contains(id)).ToList();
            var removal = current.Where(id => !wantedSet.Contains(id)).ToList();

            if (removal.Count > 0)
            {
                await _collectionManager.RemoveFromCollectionAsync(collection.Id, removal).ConfigureAwait(false);
            }

            if (wanted.Count > 0)
            {
                await _collectionManager.AddToCollectionAsync(collection.Id, wanted).ConfigureAwait(false);
            }

            _logger.LogDebug("Synced collection '{Name}' to {Count} videos", name, ids.Count);
            return collection;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One failed collection must not abort every remaining collection;
            // the final failure count still fails the scheduled task visibly.
            RecordCollectionFailure();
            _logger.LogWarning(ex, "Could not sync collection '{Name}'; continuing with remaining collections", name);
            return null;
        }
    }

    /// <summary>
    /// Builds the optional studio / genre / year collections from a
    /// grouping selector.
    /// </summary>
    /// <param name="items">All scraped videos.</param>
    /// <param name="groupSelector">Maps a video to its group names.</param>
    /// <param name="nameFormat">Composite name format, e.g. "Studio: {0}".</param>
    /// <param name="overviewFactory">Builds the overview from the group name and its ids.</param>
    /// <param name="minVideos">Minimum videos for the collection to exist.</param>
    /// <param name="category">Ownership category recorded on created/adopted collections.</param>
    /// <param name="ownedPrefixes">Owned name prefixes that this grouping manages (new and legacy formats).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The collections written: display name, member ids and id.</returns>
    private async Task<List<(string Name, List<Guid> Ids, Guid CollectionId)>> SyncGroupedCollectionsAsync(
        List<Movie> items,
        Func<Movie, IEnumerable<string>> groupSelector,
        string nameFormat,
        Func<string, List<Guid>, string> overviewFactory,
        int minVideos,
        string category,
        IReadOnlyList<string> ownedPrefixes,
        CancellationToken ct)
    {
        var byId = items.ToDictionary(i => i.Id);
        var groups = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            foreach (var group in groupSelector(item))
            {
                if (string.IsNullOrWhiteSpace(group))
                {
                    continue;
                }

                if (!groups.TryGetValue(group, out var list))
                {
                    list = [];
                    groups[group] = list;
                }

                list.Add(item.Id);
            }
        }

        var built = new List<(string Name, List<Guid> Ids, Guid CollectionId)>();
        var attemptedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var minimum = Math.Max(1, minVideos);
        foreach (var (group, ids) in groups)
        {
            ct.ThrowIfCancellationRequested();
            if (ids.Count < minimum)
            {
                continue;
            }

            var name = string.Format(System.Globalization.CultureInfo.InvariantCulture, nameFormat, group);
            attemptedNames.Add(name);
            var ordered = OrderByRelease(byId, ids);
            var collection = await SyncMovieCollectionAsync(name, ordered, overviewFactory(group, ids), category, ct).ConfigureAwait(false);
            if (collection is not null)
            {
                built.Add((name, ordered, collection.Id));
            }
        }

        // Retire owned collections for groups that vanished or fell below the
        // minimum (and legacy colon names). Names whose sync was attempted stay
        // protected even if that sync failed, so a transient error never
        // deletes the last good collection.
        RetireStaleGroupedCollections(attemptedNames, ownedPrefixes);
        return built;
    }

    /// <summary>
    /// Reports whether a collection is a performer collection that this run
    /// did not rebuild, and is therefore stale.
    /// </summary>
    /// <remarks>
    /// A collection this run created or reused is never retired, whatever its
    /// name looks like. The name check alone is not safe on a Jellyfin version
    /// that stores or reports collection names differently from the string the
    /// plugin passed in: the retirement pass then deleted collections the same
    /// run had just linked into a card, leaving the card pointing at nothing.
    /// </remarks>
    /// <param name="name">Collection display name.</param>
    /// <param name="id">Collection item id.</param>
    /// <param name="wantedNames">Performer collections this run rebuilt.</param>
    /// <param name="wantedIds">Their item ids.</param>
    /// <param name="knownPerformers">Names credited anywhere in the library.</param>
    /// <param name="isOwned">Whether the collection carries the JavOrganizer ownership marker (or was created/adopted by this run).</param>
    /// <returns><c>true</c> when the collection is stale and should be deleted.</returns>
    internal static bool ShouldRetireCollection(
        string? name,
        Guid id,
        HashSet<string> wantedNames,
        HashSet<Guid> wantedIds,
        HashSet<string> knownPerformers,
        bool isOwned)
        => isOwned
        && !string.IsNullOrWhiteSpace(name)
        && !wantedIds.Contains(id)
        && !wantedNames.Contains(name)
        && (PersonPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || knownPerformers.Contains(name));

    /// <summary>
    /// Reports whether a performer's group has its own wall switched on. A
    /// credit whose gender cannot be resolved (typically a director) belongs
    /// to no wall, so it gets no collection: a prefix-less one would show up
    /// in neither browse card and look like an orphan.
    /// </summary>
    /// <param name="gender">"female", "male" or an empty string.</param>
    /// <param name="config">Current plugin configuration.</param>
    /// <returns><c>true</c> when a per-performer collection should be built.</returns>
    internal static bool IsPerformerGroupEnabled(string gender, PluginConfiguration config) => gender switch
    {
        "female" => config.BuildActressCollections,
        "male" => config.BuildActorCollections,
        _ => false
    };

    /// <summary>
    /// Reads the profile pages the scrapers linked for each performer, so the
    /// cards get a real portrait and the aliases that fold name variants into
    /// one card. Bounded per run and cached on disk for months: the first
    /// collections run after a scrape pays for the fetches, later runs are
    /// free.
    /// </summary>
    /// <param name="byPerson">Performer entries (aliases are merged into it).</param>
    /// <param name="profileByPerson">Performer name → profile-page URL.</param>
    /// <param name="photos">Performer name → portrait URL (filled in place).</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task EnrichPerformersFromProfilesAsync(
        Dictionary<string, PerformerEntry> byPerson,
        Dictionary<string, string> profileByPerson,
        Dictionary<string, string> photos,
        CancellationToken ct)
    {
        const int maxFetchesPerRun = 40;
        var delay = Math.Max(0, Plugin.EffectiveConfiguration.RequestDelayMs);
        var fetched = 0;
        var aliasPairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in byPerson.Keys.ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (fetched >= maxFetchesPerRun)
            {
                break;
            }

            var entry = byPerson[name];
            // Fetch when the card has no face yet, or when the profile can
            // carry aliases (the male-cast wiki is the alias source).
            var wantsPhoto = !photos.ContainsKey(name);
            var wantsAliases = entry.Gender == "male";
            if (!wantsPhoto && !wantsAliases)
            {
                continue;
            }

            var candidates = profileByPerson.TryGetValue(name, out var knownUrl)
                ? new[] { knownUrl }
                : DeriveProfileUrls(name, entry.Gender).ToArray();

            PersonProfile? profile = null;
            foreach (var candidate in candidates)
            {
                // Already-fetched profiles are free: only real network work
                // counts against the per-run budget, so the second run walks
                // past the first run's 40 and continues where it stopped.
                profile = JavPersonProfiles.TryGetCached(candidate, _logger);
                if (profile is null)
                {
                    if (fetched >= maxFetchesPerRun)
                    {
                        break;
                    }

                    if (fetched > 0 && delay > 0)
                    {
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }

                    profile = await JavPersonProfiles.GetAsync(name, candidate, _logger, ct).ConfigureAwait(false);
                    fetched++;
                }

                // A guessed URL can land on another performer; GetAsync already
                // rejects that, so a cached wrong page yields no profile here.
                if (profile is not null && JavPersonProfiles.NamesSamePerson(name, profile.Name))
                {
                    break;
                }

                profile = null;
            }

            if (profile is null)
            {
                continue;
            }

            if (profile.PhotoUrl is not null && !photos.ContainsKey(name))
            {
                photos[name] = profile.PhotoUrl;
            }

            foreach (var alias in profile.Aliases)
            {
                if (!string.Equals(alias, name, StringComparison.OrdinalIgnoreCase)
                    && byPerson.ContainsKey(alias))
                {
                    aliasPairs[alias] = name;
                }
            }
        }

        var merged = 0;
        foreach (var (alias, canonical) in aliasPairs)
        {
            if (MergePerformerEntries(byPerson, alias, canonical))
            {
                if (!photos.ContainsKey(canonical) && photos.TryGetValue(alias, out var photo))
                {
                    photos[canonical] = photo;
                }

                merged++;
            }
        }

        if (fetched > 0 || merged > 0)
        {
            _logger.LogInformation(
                "JavOrganizer: {Fetched} performer profiles read, {Merged} name variants merged",
                fetched,
                merged);
        }
    }

    /// <summary>
    /// Folds one performer entry into another: the videos are unioned and the
    /// richer gender/role labels win. Used when a profile page names an alias
    /// that also appears as a credit in this library.
    /// </summary>
    /// <param name="byPerson">Performer entries.</param>
    /// <param name="alias">Entry to fold in and remove.</param>
    /// <param name="canonical">Entry to keep.</param>
    /// <returns><c>true</c> when an entry was merged.</returns>
    private static bool MergePerformerEntries(
        Dictionary<string, PerformerEntry> byPerson,
        string alias,
        string canonical)
    {
        if (string.Equals(alias, canonical, StringComparison.OrdinalIgnoreCase)
            || !byPerson.TryGetValue(alias, out var from)
            || !byPerson.TryGetValue(canonical, out var to))
        {
            return false;
        }

        foreach (var id in from.Items)
        {
            if (!to.Items.Contains(id))
            {
                to.Items.Add(id);
            }
        }

        if (string.IsNullOrEmpty(to.Gender))
        {
            to.Gender = from.Gender;
        }

        if (string.IsNullOrEmpty(to.Role))
        {
            to.Role = from.Role;
        }

        byPerson.Remove(alias);
        return true;
    }

    /// <summary>
    /// Guesses candidate profile URLs from the sites' URL shapes, so records
    /// cached before profiles existed still benefit. Both name orders are
    /// tried for JavTrailers cast slugs ("Fukada Eimi" → fukada-eimi and
    /// eimi-fukada); every guess is verified against the page's own name.
    /// </summary>
    /// <param name="name">Performer name.</param>
    /// <param name="gender">"female"/"male" (male cast comes from AvDanYuWiki).</param>
    /// <returns>Candidate profile URLs, most likely first.</returns>
    private static IEnumerable<string> DeriveProfileUrls(string name, string gender)
    {
        var trimmed = Regex.Replace(name, @"\s+", " ").Trim();
        if (trimmed.Length == 0)
        {
            yield break;
        }

        if (gender == "male")
        {
            // AvDanYuWiki tags the Japanese name (percent-encoded), and some
            // entries under a romanized slug.
            yield return "https://avdanyuwiki.com/tag/" + Uri.EscapeDataString(trimmed).ToLowerInvariant() + "/";
            var latinSlug = Regex.Replace(trimmed.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
            if (latinSlug.Length > 0)
            {
                yield return "https://avdanyuwiki.com/tag/" + latinSlug + "/";
            }

            // JavTrailers occasionally carries a male performer's cast page
            // too, and that page is the only one with a portrait.
            if (latinSlug.Length > 0)
            {
                yield return $"https://javtrailers.com/casts/{latinSlug}";
            }

            yield break;
        }

        var asIs = Regex.Replace(trimmed.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (asIs.Length > 0)
        {
            yield return $"https://javtrailers.com/casts/{asIs}";
        }

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            var swapped = Regex.Replace((parts[1] + " " + parts[0]).ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
            if (swapped.Length > 0 && swapped != asIs)
            {
                yield return $"https://javtrailers.com/casts/{swapped}";
            }
        }
    }

    /// <summary>
    /// Deletes the browse-wall cards earlier builds created. They cannot work:
    /// Jellyfin's collection library lists every box set recursively in one
    /// flat grid, ignores a collection's ParentId and does not scan nested
    /// [boxset] folders, so a card opens nothing. Only our own walls are
    /// touched: an owned wall is retired, and a single unowned wall whose
    /// explanatory overview is exactly the text this task wrote is first
    /// marked as owned (persisted) and then deleted through the same final
    /// guard as every other deletion. Duplicates or a mismatched overview
    /// keep every candidate.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the wall pass is done.</returns>
    private async Task RetireWallCardsAsync(CancellationToken ct)
    {
        foreach (var (name, expectedOverview) in WallOverviews)
        {
            var sameName = _collectionSnapshot
                .Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (sameName.Count == 0)
            {
                continue;
            }

            var decision = DecideWallRetirement(
                name,
                expectedOverview,
                sameName.Select(ToCandidate).ToList(),
                _ownedThisRun);
            if (decision.Kind == CollectionDecisionKind.Keep)
            {
                if (sameName.Count > 1)
                {
                    WarnCollectionOnce("wall:" + name, "Leaving wall-named collections untouched: {Reason}", decision.Reason);
                }
                else
                {
                    _logger.LogDebug("Leaving wall-named collection '{Name}' untouched: {Reason}", name, decision.Reason);
                }

                continue;
            }

            var existing = sameName.FirstOrDefault(c => c.Id == decision.CandidateId);
            if (existing is null)
            {
                continue;
            }

            if (decision.Kind == CollectionDecisionKind.DeleteLegacy)
            {
                // Mark the legacy wall as ours first so the final delete
                // guard (which refuses unowned collections) can never be
                // bypassed, even here.
                existing.ProviderIds[OwnershipKey] = OwnershipValue;
                existing.ProviderIds[OwnershipCategoryKey] = CategoryWall;
                try
                {
                    await existing.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                    _ownedThisRun.Add(existing.Id);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    existing.ProviderIds.Remove(OwnershipKey);
                    existing.ProviderIds.Remove(OwnershipCategoryKey);
                    _logger.LogWarning(ex, "Could not mark legacy wall card '{Name}' as JavOrganizer-owned; leaving it untouched", name);
                    continue;
                }
            }

            DeleteCollection(existing);
        }
    }

    /// <summary>
    /// Deletes exact-name collections only when they are provably ours; an
    /// unowned collection with that name is kept and warned about once.
    /// </summary>
    /// <param name="name">Collection display name.</param>
    private void RetireOwnedByName(string name)
    {
        foreach (var collection in _collectionSnapshot.ToList())
        {
            if (!string.Equals(collection.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsOwned(ToCandidate(collection), _ownedThisRun))
            {
                DeleteCollection(collection);
            }
            else
            {
                WarnCollectionOnce(
                    "keep:" + name,
                    "Keeping collection '{Name}': it is not marked as JavOrganizer-owned, so it is never retired",
                    name);
            }
        }
    }

    /// <summary>
    /// Removes the collection structure earlier releases created — the
    /// suffixed wall cards and the colon-separated collection names — but
    /// only where those collections carry the ownership marker. Earlier
    /// releases did not write a marker and their names/overviews cannot be
    /// verified against what this version writes, so unowned legacy-looking
    /// collections are left alone with a warning and are never adopted.
    /// </summary>
    private void RetireLegacyStructure()
    {
        foreach (var legacyCard in new[]
        {
            "Female Actresses (JavOrganizer)",
            "Male Actors (JavOrganizer)",
            "Studios (JavOrganizer)"
        })
        {
            RetireOwnedByName(legacyCard);
        }

        foreach (var prefix in LegacyPersonPrefixes)
        {
            RetireGroupedCollections(prefix);
        }

        foreach (var prefix in new[] { "Studio: ", "Genre: ", "Year: " })
        {
            RetireGroupedCollections(prefix);
        }
    }

    /// <summary>
    /// Deletes the grouped collections of a switched-off or retired group
    /// (genre, studio, year, or the retired series/tag groups) — only owned
    /// ones. Unowned collections that merely start with the prefix (including
    /// old colon-prefixed names) are kept and warned about once.
    /// </summary>
    /// <param name="prefix">The group's collection-name prefix.</param>
    private void RetireGroupedCollections(string prefix)
    {
        foreach (var collection in _collectionSnapshot.ToList())
        {
            if (collection.Name is { } name
                && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (IsOwned(ToCandidate(collection), _ownedThisRun))
                {
                    DeleteCollection(collection);
                }
                else
                {
                    WarnCollectionOnce(
                        "keep:" + name,
                        "Keeping collection '{Name}': it is not marked as JavOrganizer-owned, so it is never retired",
                        name);
                }
            }
        }
    }

    /// <summary>
    /// Retires owned collections under the given prefixes that are not in the
    /// current run's wanted set, while leaving unowned look-alikes untouched.
    /// </summary>
    /// <param name="wantedNames">Collection names this grouping built or attempted to build.</param>
    /// <param name="prefixes">Owned name prefixes managed by this grouping.</param>
    private void RetireStaleGroupedCollections(HashSet<string> wantedNames, IReadOnlyList<string> prefixes)
    {
        foreach (var collection in _collectionSnapshot.ToList())
        {
            if (collection.Name is not { } name
                || wantedNames.Contains(name)
                || !prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (IsOwned(ToCandidate(collection), _ownedThisRun))
            {
                DeleteCollection(collection);
            }
            else
            {
                WarnCollectionOnce(
                    "keep:" + name,
                    "Keeping collection '{Name}': it is not marked as JavOrganizer-owned, so it is never retired",
                    name);
            }
        }
    }

    /// <summary>
    /// Resolves the collection with the given name against the run's snapshot.
    /// An owned collection is updated; a single unmarked collection whose
    /// name and existing overview exactly match the plugin's own template is
    /// adopted (marked, persisted) and then updated; a missing collection is
    /// created with the ownership marker. Any conflicting or unowned
    /// collection is left untouched and skipped — no duplicate is created.
    /// </summary>
    /// <param name="name">Collection display name.</param>
    /// <param name="overview">Overview applied when the collection is created.</param>
    /// <param name="category">Ownership category recorded on created/adopted collections.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The owned box set to update, or <c>null</c> when skipped or creation failed.</returns>
    private async Task<BoxSet?> EnsureCollectionAsync(string name, string overview, string category, CancellationToken ct)
    {
        var sameName = _collectionSnapshot
            .Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var decision = DecideCollection(
            name,
            sameName.Select(ToCandidate).ToList(),
            _ownedThisRun);

        if (decision.Kind == CollectionDecisionKind.UpdateOwned)
        {
            var existing = sameName.FirstOrDefault(c => c.Id == decision.CandidateId);
            if (existing is null)
            {
                RecordCollectionFailure();
                _logger.LogWarning(
                    "Owned collection '{Name}' ({Id}) was not found in the run snapshot; skipping",
                    name,
                    decision.CandidateId);
                return null;
            }

            var previousOverview = existing.Overview;
            StripeUnchanged(existing, overview);
            if (!string.Equals(previousOverview, existing.Overview, StringComparison.Ordinal))
            {
                try
                {
                    await existing.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    existing.Overview = previousOverview;
                    RecordCollectionFailure();
                    _logger.LogWarning(ex, "Could not persist overview for owned collection '{Name}'", name);
                    return null;
                }
            }

            return existing;
        }

        if (decision.Kind == CollectionDecisionKind.AdoptLegacy)
        {
            var existing = sameName.FirstOrDefault(c => c.Id == decision.CandidateId);
            if (existing is null)
            {
                RecordCollectionFailure();
                _logger.LogWarning(
                    "Legacy collection '{Name}' ({Id}) was not found in the run snapshot; skipping",
                    name,
                    decision.CandidateId);
                return null;
            }

            // Legacy collections from earlier plugin versions carry no marker.
            // They are adopted only because their name and existing overview
            // exactly match the template this task wrote for that category.
            var previousOverview = existing.Overview;
            StripeUnchanged(existing, overview);
            existing.ProviderIds[OwnershipKey] = OwnershipValue;
            existing.ProviderIds[OwnershipCategoryKey] = category;
            try
            {
                await existing.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The marker was not persisted: the collection is not ours,
                // so restore what was there and leave it untouched.
                existing.Overview = previousOverview;
                existing.ProviderIds.Remove(OwnershipKey);
                existing.ProviderIds.Remove(OwnershipCategoryKey);
                RecordCollectionFailure();
                _logger.LogWarning(ex, "Could not mark legacy collection '{Name}' as JavOrganizer-owned; leaving it untouched", name);
                return null;
            }

            _ownedThisRun.Add(existing.Id);
            _logger.LogInformation("Adopted legacy JavOrganizer collection '{Name}' ({Id})", name, existing.Id);
            return existing;
        }

        if (decision.Kind == CollectionDecisionKind.Create)
        {
            try
            {
                var options = new CollectionCreationOptions
                {
                    Name = name,
                    IsLocked = true,
                };
                options.ProviderIds[OwnershipKey] = OwnershipValue;
                options.ProviderIds[OwnershipCategoryKey] = category;

                var created = await _collectionManager.CreateCollectionAsync(options).ConfigureAwait(false);
                if (created is null)
                {
                    RecordCollectionFailure();
                    _logger.LogWarning("CreateCollectionAsync returned no collection for '{Name}'", name);
                    return null;
                }

                // Set the marker on the item itself too, before the update
                // that already follows creation: not every Jellyfin version
                // copies options.ProviderIds onto the returned BoxSet.
                created.ProviderIds[OwnershipKey] = OwnershipValue;
                created.ProviderIds[OwnershipCategoryKey] = category;
                StripeUnchanged(created, overview);
                await created.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                _ownedThisRun.Add(created.Id);
                _collectionSnapshot.Add(created);
                return created;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordCollectionFailure();
                _logger.LogWarning(ex, "Could not create collection '{Name}'", name);
                return null;
            }
        }

        // Conflict: multiple owned, an unowned collection with this name, or
        // multiple unowned candidates. Warn once per name and leave every
        // candidate untouched; the skipped collection is not counted as built.
        WarnCollectionOnce(
            "skip:" + name,
            "Skipping collection '{Name}': {Reason}. Existing collections were left untouched.",
            name,
            decision.Reason);
        return null;
    }

    /// <summary>
    /// Logs a collection warning at most once per run for the given key.
    /// </summary>
    /// <param name="key">Deduplication key (usually the collection name).</param>
    /// <param name="message">Log message template.</param>
    /// <param name="args">Log message arguments.</param>
    private void WarnCollectionOnce(string key, string message, params object?[] args)
    {
        if (_warnedCollections.Add(key))
        {
            _logger.LogWarning(message, args);
        }
    }

    /// <summary>
    /// Counts one swallowed collection sync failure for this run. The run
    /// continues with the remaining collections; the final count decides
    /// whether the scheduled task reports Failed instead of Completed.
    /// </summary>
    private void RecordCollectionFailure() => _collectionFailures++;

    /// <summary>
    /// Applies the overview text only when it actually changed, so a
    /// recurring run does not churn the repository.
    /// </summary>
    /// <param name="collection">The collection.</param>
    /// <param name="overview">Desired overview text.</param>
    private static void StripeUnchanged(BoxSet collection, string overview)
    {
        if (!string.Equals(collection.Overview, overview, StringComparison.Ordinal))
        {
            collection.Overview = overview;
        }
    }

    /// <summary>
    /// Drops linked <i>collections</i> from a box set's link list, leaving
    /// movies alone. Used when a card is rebuilt: its previous performer links
    /// are replaced wholesale rather than diffed, because the wanted member
    /// list is the ordered set of performer collections.
    /// </summary>
    /// <remarks>
    /// Only the link list is rewritten. Writing a child's ParentId back is
    /// what made Jellyfin 12 delete the child box set, so the children are
    /// never touched here.
    /// </remarks>
    /// <param name="collection">The collection being cleared.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task ClearNestedLinksAsync(BoxSet collection, CancellationToken ct)
    {
        var nestedIds = collection.GetLinkedChildren()
            .Where(c => c is not Movie)
            .Select(c => c.Id)
            .ToHashSet();
        if (nestedIds.Count == 0)
        {
            return;
        }

        collection.LinkedChildren = collection.LinkedChildren
            .Where(l => l.ItemId is null || !nestedIds.Contains(l.ItemId.Value))
            .ToArray();
        await collection.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes performer collections that no longer meet the configured
    /// minimum, so a re-scrape that changed a performer's name or dropped
    /// their videos does not leave an orphan card behind.
    /// </summary>
    /// <param name="byPerson">This run's performer entries.</param>
    /// <param name="minVideos">Configured minimum videos per collection.</param>
    /// <returns>The number of collections retired.</returns>
    private int RetireStalePersonCollections(Dictionary<string, PerformerEntry> byPerson, int minVideos)
    {
        var minimum = Math.Max(1, minVideos);
        var wanted = new HashSet<string>(
            byPerson
                .Where(kv => kv.Value.Items.Count >= minimum && kv.Value.CollectionId != Guid.Empty)
                .Select(kv => PrefixFor(kv.Value.Gender) + kv.Key),
            StringComparer.OrdinalIgnoreCase);

        var retired = 0;
        var wantedIds = new HashSet<Guid>(
            byPerson.Values
                .Where(kv => kv.Items.Count >= minimum && kv.CollectionId != Guid.Empty)
                .Select(kv => kv.CollectionId));

        // Names credited in this library, whatever their gender. Older builds
        // created prefix-less collections for credits with no resolvable
        // gender (mostly directors); only ones this plugin owns are retired
        // here like any other stale performer collection.
        var knownPerformers = new HashSet<string>(byPerson.Keys, StringComparer.OrdinalIgnoreCase);

        foreach (var collection in _collectionSnapshot.ToList())
        {
            if (!ShouldRetireCollection(
                    collection.Name,
                    collection.Id,
                    wanted,
                    wantedIds,
                    knownPerformers,
                    IsOwned(ToCandidate(collection), _ownedThisRun)))
            {
                continue;
            }

            DeleteCollection(collection);
            retired++;
        }

        if (retired > 0)
        {
            _logger.LogInformation("Retired {Count} performer collections that no longer meet the minimum", retired);
        }

        return retired;
    }

    // -----------------------------------------------------------------
    // Library queries
    // -----------------------------------------------------------------

    /// <summary>
    /// Lists every movie that carries JavOrganizer metadata.
    /// </summary>
    /// <returns>All scraped movies in the library.</returns>
    private List<Movie> ListScrapedVideos()
    {
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.Movie],
            IsFolder = false
        };

        var all = JavApiCompat.GetItemList(_libraryManager, query).ToList();
        return all
            .OfType<Movie>()
            .Where(m => m.ProviderIds.ContainsKey(JavMetadataProvider.ProviderIdKey))
            .ToList();
    }

    /// <summary>
    /// Lists every collection in the library in one query. Box-set collapsing
    /// is switched off so the snapshot sees every collection exactly once.
    /// </summary>
    /// <returns>The box sets.</returns>
    private List<BoxSet> ListCollections()
    {
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.BoxSet],
            CollapseBoxSetItems = false
        };

        return JavApiCompat.GetItemList(_libraryManager, query).OfType<BoxSet>().ToList();
    }

    /// <summary>
    /// Aggregates play counts and like scores for every scraped video across
    /// every user on the server. User-item data is read in one batch per user
    /// where the server exposes <c>GetUserDataBatch</c> (Jellyfin 12.4+,
    /// resolved at runtime — no compile-time binding to that API) and falls
    /// back to per-item reads on servers without it.
    /// </summary>
    /// <param name="items">The scraped videos.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Per-item play counts and like scores.</returns>
    private Task<(Dictionary<Guid, int> Plays, Dictionary<Guid, double> Likes)> AggregateUserDataAsync(
        List<Movie> items,
        CancellationToken ct)
    {
        var users = JavApiCompat.GetUsers(_userManager).ToList();
        var result = AggregateUserDataCore(
            users,
            items,
            ct,
            (raw, item) =>
            {
                // Bound at runtime: the user type's name and namespace are
                // not spelled out so the assembly stays valid on every
                // Jellyfin version the plugin supports.
                dynamic user = raw;
                return _userDataManager.GetUserData(user, item);
            },
            (raw, batchItems) => JavApiCompat.TryGetUserDataBatch(_userDataManager, raw, batchItems));
        return Task.FromResult(result);
    }

    /// <summary>
    /// Pure aggregation core shared by the production run and the offline
    /// tests. For each user it prefers one batch read (<paramref name="getBatch"/>,
    /// one call for all items) and falls back to per-item reads
    /// (<paramref name="getOne"/>) when the batch API is unavailable. Items are
    /// visited in their original order, missing/null user data is skipped,
    /// play counts are summed, and like scores add favorite (3) + like (2) per
    /// user exactly as <see cref="LikeScore"/> does.
    /// </summary>
    /// <param name="users">Raw user objects.</param>
    /// <param name="items">Scraped videos, in their original order.</param>
    /// <param name="ct">Cancellation token; checked before each user.</param>
    /// <param name="getOne">Per-item user-data lookup.</param>
    /// <param name="getBatch">Batch user-data lookup; <c>null</c> means "not available, use getOne".</param>
    /// <returns>Per-item play counts and like scores.</returns>
    internal static (Dictionary<Guid, int> Plays, Dictionary<Guid, double> Likes) AggregateUserDataCore(
        IEnumerable<object> users,
        IReadOnlyList<Movie> items,
        CancellationToken ct,
        Func<object, BaseItem, UserItemData?> getOne,
        Func<object, IReadOnlyList<BaseItem>, IReadOnlyDictionary<Guid, UserItemData>?> getBatch)
    {
        var playCounts = new Dictionary<Guid, int>();
        var likeScores = new Dictionary<Guid, double>();
        var batchItems = items.Cast<BaseItem>().ToList().AsReadOnly();

        foreach (var raw in users)
        {
            ct.ThrowIfCancellationRequested();

            IReadOnlyDictionary<Guid, UserItemData>? batch = null;
            try
            {
                batch = getBatch(raw, batchItems);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // A failing batch read is not fatal: fall back to per-item
                // reads for this user. (The batch helper already logs its own
                // one-time warning; OCE is always rethrown above.)
                batch = null;
            }

            if (batch is not null)
            {
                // Batch path: visit the items in their original order and read
                // each id from the map. Missing ids and null data are skipped.
                foreach (var item in items)
                {
                    if (batch.TryGetValue(item.Id, out var data) && data is not null)
                    {
                        Accumulate(item, data);
                    }
                }

                continue;
            }

            foreach (var item in items)
            {
                var data = getOne(raw, item);
                if (data is null)
                {
                    continue;
                }

                Accumulate(item, data);
            }
        }

        return (playCounts, likeScores);

        void Accumulate(Movie item, UserItemData data)
        {
            playCounts.TryGetValue(item.Id, out var plays);
            playCounts[item.Id] = plays + data.PlayCount;

            var add = LikeScore(data.IsFavorite, data.Likes);
            if (add > 0)
            {
                likeScores.TryGetValue(item.Id, out var score);
                likeScores[item.Id] = score + add;
            }
        }
    }

    /// <summary>
    /// Scores one user's affinity for a video: a favorite counts 3, a like
    /// counts 2, and a user who did both contributes the sum. The two
    /// signals must be added together before writing — writing them one
    /// after the other let the like overwrite the favorite.
    /// </summary>
    /// <param name="isFavorite">Whether the user favorited the video.</param>
    /// <param name="likes">The user's like state, when set.</param>
    /// <returns>The combined score (0, 2, 3 or 5).</returns>
    internal static int LikeScore(bool isFavorite, bool? likes)
    {
        var score = 0;
        if (isFavorite)
        {
            score += 3;
        }

        if (likes == true)
        {
            score += 2;
        }

        return score;
    }

    /// <summary>
    /// Deletes a collection. Box sets carry no media of their own, so the
    /// delete target is the collection's own folder under the server's
    /// collections directory — never a movie. That folder is removed too:
    /// leaving it behind lets the library scan resurrect the collection on
    /// the next server start, which made switched-off groups come back.
    /// This is the final safety guard: a collection that is not provably
    /// JavOrganizer-owned is refused and left completely untouched.
    /// </summary>
    /// <param name="collection">The collection to delete.</param>
    private void DeleteCollection(BoxSet collection)
    {
        if (!IsOwned(ToCandidate(collection), _ownedThisRun))
        {
            _logger.LogWarning(
                "Refusing to delete collection '{Name}' ({Id}): it is not marked as JavOrganizer-owned",
                collection.Name,
                collection.Id);
            return;
        }

        try
        {
            _libraryManager.DeleteItem(collection, new DeleteOptions
            {
                DeleteFileLocation = true
            });
            _collectionSnapshot.Remove(collection);
            _ownedThisRun.Remove(collection.Id);
            _logger.LogDebug("Deleted collection '{Name}'", collection.Name);
        }
        catch (Exception ex)
        {
            RecordCollectionFailure();
            _logger.LogWarning(ex, "Could not delete collection '{Name}'; it will be retried on the next run", collection.Name);
        }
    }

    // -----------------------------------------------------------------
    // Run failure reporting (pure, so the offline suite can pin it)
    // -----------------------------------------------------------------

    /// <summary>
    /// Builds the summary used when a run ended with swallowed collection
    /// sync failures. The same text is logged as an error and carried by the
    /// exception that fails the scheduled task.
    /// </summary>
    /// <param name="failureCount">Number of collection syncs that failed.</param>
    /// <param name="builtCount">Collections that were successfully synced this run.</param>
    /// <returns>The failure summary.</returns>
    internal static string FormatCollectionFailureSummary(int failureCount, int builtCount)
        => $"JavOrganizer collections finished with {failureCount} failure(s); {builtCount} collections were built; see warnings above";

    /// <summary>
    /// Throws when a run recorded one or more collection sync failures, so
    /// Jellyfin marks the scheduled task Failed (with the count in the
    /// message) instead of Completed. Zero failures never throws.
    /// </summary>
    /// <param name="failureCount">Number of collection syncs that failed.</param>
    /// <param name="builtCount">Collections that were successfully synced this run.</param>
    internal static void ThrowIfCollectionFailures(int failureCount, int builtCount)
    {
        if (failureCount > 0)
        {
            throw new InvalidOperationException(FormatCollectionFailureSummary(failureCount, builtCount));
        }
    }

    // -----------------------------------------------------------------
    // Collection ownership rules (pure, so the offline suite can pin them)
    // -----------------------------------------------------------------

    /// <summary>What the task should do with a collection name it is about to sync.</summary>
    internal enum CollectionDecisionKind
    {
        /// <summary>No collection has the name; create a marked one.</summary>
        Create,

        /// <summary>Exactly one owned collection has the name; update it.</summary>
        UpdateOwned,

        /// <summary>One unmarked collection matches the plugin's legacy template; mark and update it.</summary>
        AdoptLegacy,

        /// <summary>More than one owned collection has the name; skip all.</summary>
        SkipMultipleOwned,

        /// <summary>An unowned collection has the name and does not match the template; skip.</summary>
        SkipUnowned,

        /// <summary>Several unowned collections have the name; skip all.</summary>
        SkipMultipleUnowned,

        /// <summary>A retirement target that is owned and may be deleted.</summary>
        DeleteOwned,

        /// <summary>A unique unowned wall card with the exact plugin overview; may be deleted as legacy.</summary>
        DeleteLegacy,

        /// <summary>Leave the collection untouched.</summary>
        Keep,
    }

    /// <summary>A collection observed in the library, detached from the live item for pure decisions.</summary>
    /// <param name="Id">Collection item id.</param>
    /// <param name="Name">Display name.</param>
    /// <param name="Overview">Existing overview text.</param>
    /// <param name="ProviderIds">Existing provider ids.</param>
    internal sealed record CollectionCandidate(
        Guid Id,
        string? Name,
        string? Overview,
        IReadOnlyDictionary<string, string>? ProviderIds);

    /// <summary>The outcome of a pure collection decision.</summary>
    /// <param name="Kind">What to do.</param>
    /// <param name="CandidateId">The candidate the decision refers to, or <see cref="Guid.Empty"/>.</param>
    /// <param name="Reason">Short explanation for logs.</param>
    internal readonly record struct CollectionDecision(CollectionDecisionKind Kind, Guid CandidateId, string Reason);

    /// <summary>Builds the detached candidate view of a live collection.</summary>
    /// <param name="item">Live box set.</param>
    /// <returns>The candidate.</returns>
    internal static CollectionCandidate ToCandidate(BoxSet item)
        => new(item.Id, item.Name, item.Overview, item.ProviderIds);

    /// <summary>Reports whether a provider-id map carries the exact JavOrganizer ownership marker.</summary>
    /// <param name="providerIds">Provider ids of a collection, or <c>null</c>.</param>
    /// <returns><c>true</c> for the exact marker value.</returns>
    internal static bool IsOwnedProviderIds(IReadOnlyDictionary<string, string>? providerIds)
        => providerIds is not null
            && providerIds.TryGetValue(OwnershipKey, out var value)
            && string.Equals(value, OwnershipValue, StringComparison.Ordinal);

    /// <summary>
    /// Reports whether a candidate is JavOrganizer-owned: it carries the
    /// marker, or it was created/adopted earlier in this run (tracked in
    /// memory so a lagging repository read cannot lose our own new item).
    /// </summary>
    /// <param name="candidate">Collection candidate.</param>
    /// <param name="ownedThisRun">Ids created or adopted earlier in this run.</param>
    /// <returns><c>true</c> only when ownership is proven.</returns>
    internal static bool IsOwned(CollectionCandidate candidate, HashSet<Guid>? ownedThisRun = null)
        => (ownedThisRun is not null && ownedThisRun.Contains(candidate.Id))
            || IsOwnedProviderIds(candidate.ProviderIds);

    /// <summary>
    /// Reports whether a name and its existing overview exactly match one of
    /// the collection templates earlier plugin versions wrote. Only these
    /// unmarked collections may be adopted. Names that are not one of the
    /// current templates (old colon prefixes, wall cards, user collections,
    /// and the retired "Series - …" / "Tag - …" groups) never match.
    /// </summary>
    /// <param name="desiredName">Collection name in the plugin's current format.</param>
    /// <param name="existingOverview">Overview already stored on the collection.</param>
    /// <returns><c>true</c> when the name has a known template and the overview matches it exactly.</returns>
    internal static bool MatchesLegacyTemplate(string desiredName, string? existingOverview)
    {
        if (string.IsNullOrEmpty(existingOverview))
        {
            return false;
        }

        string pattern;
        if (desiredName.StartsWith("Actress - ", StringComparison.Ordinal))
        {
            if (desiredName.Length == "Actress - ".Length)
            {
                return false;
            }

            pattern = @"^Actress — appears in \d+ videos in this library\.$";
        }
        else if (desiredName.StartsWith("Actor - ", StringComparison.Ordinal))
        {
            if (desiredName.Length == "Actor - ".Length)
            {
                return false;
            }

            pattern = @"^Male actor — appears in \d+ videos in this library\.$";
        }
        else if (string.Equals(desiredName, MostViewedName, StringComparison.Ordinal))
        {
            pattern = @"^Top 100 most played videos across all users\.$";
        }
        else if (string.Equals(desiredName, MostLikedName, StringComparison.Ordinal))
        {
            pattern = @"^Top 100 videos by likes and favorites across all users\.$";
        }
        else if (string.Equals(desiredName, AllVideosName, StringComparison.Ordinal))
        {
            pattern = @"^Every scraped video in this library \(\d+ titles\), newest first\.$";
        }
        else if (string.Equals(desiredName, NewestReleasesName, StringComparison.Ordinal))
        {
            pattern = @"^The 100 most recently released videos in this library\.$";
        }
        else if (TryGroupSuffix(desiredName, "Genre - ", out var genre))
        {
            pattern = @"^\d+ " + Regex.Escape(genre) + @" videos in this library\.$";
        }
        else if (TryGroupSuffix(desiredName, "Studio - ", out var studio))
        {
            pattern = @"^All \d+ videos from studio " + Regex.Escape(studio) + @" in this library\.$";
        }
        else if (TryGroupSuffix(desiredName, "Year - ", out var year))
        {
            pattern = @"^\d+ videos released in " + Regex.Escape(year) + @"\.$";
        }
        else
        {
            return false;
        }

        return Regex.IsMatch(existingOverview, pattern, RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Decides how to handle the collections that already carry a wanted
    /// name. Owned means marked (or created/adopted earlier this run).
    /// </summary>
    /// <param name="name">Wanted collection name.</param>
    /// <param name="candidates">Collections in the snapshot whose name matches.</param>
    /// <param name="ownedThisRun">Ids created or adopted earlier in this run.</param>
    /// <returns>The decision.</returns>
    internal static CollectionDecision DecideCollection(
        string name,
        IReadOnlyList<CollectionCandidate> candidates,
        HashSet<Guid>? ownedThisRun = null)
    {
        var owned = candidates.Where(c => IsOwned(c, ownedThisRun)).ToList();
        if (owned.Count > 1)
        {
            return new CollectionDecision(
                CollectionDecisionKind.SkipMultipleOwned,
                Guid.Empty,
                $"multiple owned collections match: {string.Join(", ", owned.Select(c => c.Id))}");
        }

        if (owned.Count == 1)
        {
            return new CollectionDecision(CollectionDecisionKind.UpdateOwned, owned[0].Id, "owned collection");
        }

        if (candidates.Count == 0)
        {
            return new CollectionDecision(CollectionDecisionKind.Create, Guid.Empty, "no collection has this name");
        }

        if (candidates.Count > 1)
        {
            return new CollectionDecision(
                CollectionDecisionKind.SkipMultipleUnowned,
                Guid.Empty,
                $"multiple unowned collections match: {string.Join(", ", candidates.Select(c => c.Id))}");
        }

        var only = candidates[0];
        if (only.Name is not null && MatchesLegacyTemplate(only.Name, only.Overview))
        {
            return new CollectionDecision(CollectionDecisionKind.AdoptLegacy, only.Id, "legacy plugin collection template matched");
        }

        return new CollectionDecision(
            CollectionDecisionKind.SkipUnowned,
            Guid.Empty,
            "an unowned collection has this name and does not match the plugin's legacy template");
    }

    /// <summary>
    /// Decides whether a legacy wall card may be retired. Only a unique
    /// exact-name candidate is considered: an owned one may be deleted, an
    /// unowned one only when its overview is exactly the plugin's wall text.
    /// Duplicates or a mismatching overview keep every candidate.
    /// </summary>
    /// <param name="wallName">Wall name (for diagnostics).</param>
    /// <param name="expectedOverview">Exact overview text the plugin wrote for the wall.</param>
    /// <param name="candidates">Collections in the snapshot whose name matches the wall.</param>
    /// <param name="ownedThisRun">Ids created or adopted earlier in this run.</param>
    /// <returns>The decision (DeleteOwned, DeleteLegacy or Keep).</returns>
    internal static CollectionDecision DecideWallRetirement(
        string wallName,
        string expectedOverview,
        IReadOnlyList<CollectionCandidate> candidates,
        HashSet<Guid>? ownedThisRun = null)
    {
        if (candidates.Count == 0)
        {
            return new CollectionDecision(CollectionDecisionKind.Keep, Guid.Empty, "no wall card with this name");
        }

        if (candidates.Count > 1)
        {
            return new CollectionDecision(
                CollectionDecisionKind.Keep,
                Guid.Empty,
                $"multiple collections share the wall name '{wallName}'; none is touched");
        }

        var only = candidates[0];
        if (IsOwned(only, ownedThisRun))
        {
            return new CollectionDecision(CollectionDecisionKind.DeleteOwned, only.Id, "owned wall card");
        }

        if (string.Equals(only.Overview, expectedOverview, StringComparison.Ordinal))
        {
            return new CollectionDecision(
                CollectionDecisionKind.DeleteLegacy,
                only.Id,
                "unique unowned wall card carrying the exact plugin overview");
        }

        return new CollectionDecision(
            CollectionDecisionKind.Keep,
            Guid.Empty,
            "unowned collection with the wall name has a different overview");
    }

    /// <summary>
    /// Reports whether a collection with the given name may be retired by a
    /// prefix sweep: it must be owned and its name must start with the prefix.
    /// </summary>
    /// <param name="name">Collection name.</param>
    /// <param name="prefix">Retired prefix.</param>
    /// <param name="isOwned">Whether the collection is JavOrganizer-owned.</param>
    /// <returns><c>true</c> only for an owned collection matching the prefix.</returns>
    internal static bool ShouldRetireGroupedCollection(string? name, string prefix, bool isOwned)
        => isOwned && !string.IsNullOrWhiteSpace(name) && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Splits a group collection name ("Genre - Drama") into its suffix after
    /// the exact prefix, rejecting empty suffixes.
    /// </summary>
    /// <param name="name">Collection name.</param>
    /// <param name="prefix">Exact prefix including its trailing space.</param>
    /// <param name="value">The group value (genre, studio, ...).</param>
    /// <returns><c>true</c> when the name has the prefix and a non-empty suffix.</returns>
    private static bool TryGroupSuffix(string name, string prefix, out string value)
    {
        if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length)
        {
            value = name[prefix.Length..];
            return true;
        }

        value = string.Empty;
        return false;
    }
}
