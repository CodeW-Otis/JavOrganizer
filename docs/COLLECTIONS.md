[← Back to README](../README.md)

## 📚 Collections

The scheduled task **Update JavOrganizer Collections** (daily by default, also runnable from **Dashboard → Scheduled Tasks**; there is no collections button on the plugin settings page) builds **flat, prefixed BoxSets** inside Jellyfin's **Collections** library. Each collection directly contains its movies; there are no nested gender/studio walls or cards anymore.

| Collection name | What it holds |
|---|---|
| `Actress - {name}` | All scraped videos crediting that actress (minimum titles per collection from settings, default 2). Members are linked newest-release first as the collection is built; Jellyfin's own sort controls determine display order. Poster: cached/performer photo when a safe, unambiguous match exists; otherwise a cover from one of her own titles. |
| `Actor - {name}` | The same for male actors. |
| `Genre - {name}` | All scraped videos carrying that genre (minimum applies). No dedicated poster is generated for grouped genre/studio/year collections; Jellyfin shows its normal collection placeholder unless you set an image. |
| `Studio - {name}` | All scraped videos from that studio (minimum applies). No dedicated poster is generated (see Genre note). |
| `Year - {year}` | All scraped videos released in that year (minimum applies). |
| `Most Viewed (JavOrganizer)` | Top 100 videos by total plays across Jellyfin users. |
| `Most Liked (JavOrganizer)` | Top 100 videos by likes/favorites across Jellyfin users. |
| `All Videos (JavOrganizer)` | All JavOrganizer-scraped videos (linked newest first during the build). |
| `Newest Releases (JavOrganizer)` | The 100 newest release dates. |

The **Collections** settings control each group independently: **Also by studio**, **Also by genre**, **Also by year**, **All Videos and Newest Releases collections**, **Performer collections per actress**, **Performer collections per male actor**, plus **Build collections** and **Min videos per person**. Turning a group off retires the JavOrganizer-owned collections for that group on the next rebuild; collections that are enabled are created or updated. The summary log reports counts (performer collections, grouped collections by genre/studio/year, system collections) and **fails the scheduled task** if a collection sync failure was swallowed; other collections still continue, and warnings identify each failure. An empty library logs a warning instead of claiming success.

**Ownership and safety.** Collections built by this plugin carry `ProviderIds["JavOrganizer"] = "collections-v1"` and a category key (`JavOrganizer.collection`, e.g. `performer:actress`, `group:Genre`, `system:MostViewed`) and are locked. The task updates/retires only its own collections. A single unowned collection whose name and overview exactly match a plugin template may be adopted (marked and persisted first), then updated; multiple owned matches and conflicting/non-template unowned collections are skipped by adoption/update with a warning. Unowned/conflicting collections are never deleted by the plugin; owned duplicates that are skipped by the update can still be retired by the normal owned-only retirement pass in the same run. User-made collections that merely start with `Actress - …`, `Genre - …` etc. are kept and warned about once. Legacy plugin-owned walls and colon-named/renamed collections from earlier versions are retired; legacy plugin-owned `Series - …`/`Series: …`/`Tag - …`/`Tag: …` collections are retired on every rebuild.

**Series and Tag are retired features.** There are no Series/Tag collection options or toggles anymore. Jellyfin `Movie` items never expose a series name here and `JavVideo` has no Series field, while item tags duplicate labels/genres already covered by Genre collections. Old configuration XML/JSON with `BuildSeriesCollections=true` or `BuildTagCollections=true` still loads but reads `false`; the backend ignores them and the settings page saves `false`. Unowned look-alike legacy collections are left untouched; pre-JAV-003 plugin collections may need manual cleanup.

**Sorting.** The task inserts performer-collection links newest-release first and builds the system collections from the intended score/newest selection, but it does **not** set BoxSet `DisplayOrder`. Jellyfin therefore displays collections using its own sort setting (the default is Release Date ascending, oldest first), and the Most Viewed/Most Liked ranking order is not enforced automatically. Use Jellyfin's **Sort by** controls (Release Date, Play Count, etc.) inside a collection to choose the display order. Collection rebuilds are daily; expect new titles to appear after the next run (or trigger **Update JavOrganizer Collections** manually from Scheduled Tasks).

**Performer identity and photos.** Names that share a scraped star ID are merged using the clearest spelling; ambiguous profile aliases are not force-merged, and photo attribution uses per-record star IDs. If a name is conflicted (appears with different star IDs) or a spelling match is ambiguous, no photo is guessed — the collection falls back to one of that performer's own title covers (or no image). This can drop a face the old loose matching showed; that is intentional to avoid giving one performer another's photo.
