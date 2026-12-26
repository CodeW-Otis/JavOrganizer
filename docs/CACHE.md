[← Back to README](../README.md)

## 💾 How metadata is cached

- Successful scrapes are saved as one JSON record per normalized product code under `{data}/plugins/Jellyfin.Plugin.JavOrganizer/cache/`. The `profiles/` subfolder holds cached performer profile data. Display padding is separate from the normalized cache/search key (see [Filename conventions](CONFIGURATION.md)).
- **Successful-scrape cache** lifetime is `CacheHours` (default 720 hours = 30 days). `0` means records never expire on their own; they are still replaced by a deep re-scrape or removed as orphans by cleanup when no current library item has that code.
- **Not-found markers** are stored per code and honor `NegativeCacheHours` (default 168 hours = 7 days). Fresh markers make normal scans skip network requests; normal scans clear only expired markers; a deep pass purges markers for each code. `NegativeCacheHours = 0` disables negative caching completely (no markers written; existing markers are ignored/deleted; cleanup removes them).
- Title-only/thin records, CJK titles (when English is preferred) and castless records are retried only within the bounded budgets described in [How it works](ARCHITECTURE.md): thin max 3 after a 6-hour grace, language max 3 (only counting when JavLibrary answered), cast repair max 2. Spending a budget does not delete the record; it stops normal scans from requeueing that item until a deep pass or cache TTL expiry. A substantive cached record is preserved against a thinner refresh result.
- Writes are atomic (unique temporary file in the same directory, then replace/move) and serialized by per-code locks shared with purge/sweep; readers open files with shared-delete access. A corrupt or unparseable record is treated as absent and rewritten by the next successful scrape. Negative-marker sweeps and expiry/orphan cleanup re-check the expiry condition under lock before deleting.
- Deleting the cache folder, running **Deep Re-scrape Everything**, or letting records expire forces fresh network requests. A normal library scan does not delete cache records; see [Automatic cache cleanup](CACHE.md) for the daily maintenance task.

## 🧹 Automatic cache cleanup

The daily scheduled task **Clean JavOrganizer Cache** (default about 04:00 local time) runs independently of library scans and removes:

- successful cache records older than the configured **Successful-scrape cache** lifetime (removed records/markers expire; `0` hours keeps records until they become orphans); stale or corrupt entries are ignored safely,
- not-found markers past their **Not-found cache** lifetime, and **all** not-found markers when negative caching is disabled (`0`),
- orphaned cache records whose code no longer appears in any current library video,
- stale crash-leftover temporary files (`*.tmp` and legacy `~RF*.TMP`, matched case-insensitively) **older than one hour** directly under `cache/` and `cache/profiles/`. Fresh temp files from an in-progress atomic write are never touched, and non-temp files/subdirectories are left alone. Jellyfin metadata folders (collection/Person copies) and plugin-data `person-images` temp leftovers are outside this bounded sweep.

It logs how many expired records, not-found markers, orphaned records, expired performer profiles and stale temporary files it removed. Removing cache files manually, running **Deep Re-scrape Everything**, or letting records expire forces fresh network requests. The cache (and the `profiles` cache) lives under `{data}/plugins/Jellyfin.Plugin.JavOrganizer/cache/`; writes are atomic and serialized per code.
