[← Back to README](../README.md)

## ⚙️ How it works

```
filename / item name ──► JavCodeParser.ExtractCode ──► normalized code (e.g. ABP-123)
                                   │
                                   ▼
      1. Fresh successful cache entry?  ── yes ──► serve it (TTL default 720 h / 30 days;
         │                                         CacheHours=0 means records do not expire on their own)
         │ no / record needs a bounded retry
         ▼
      2. Retry gates (all bounded):
         • title-only/thin record: re-scrape after a 6 h grace only while ThinRetries < 3
         • CJK title with English configured: language retries < 3 (advance only when JavLibrary answered)
         • substantive record with no cast: cast-repair retries < 2
         • exhausted budgets are served from cache and are not re-queued by normal scans
         ▼
      3. Fresh negative-cache marker? ── yes ──► skip without contacting sites
         (default 168 h; NegativeCacheHours=0 disables negative caching)
         Normal scans keep fresh markers and clear only expired ones; deep scans purge per code.
         ▼
      4. Query enabled sources, up to "Sites per video" concurrently.
         JavLibrary is always the baseline; other sources fill gaps; unreachable/banned sites are skipped.
         ▼
      5. Merge into JavVideo (richer data wins, preserving substantive cached data over thin results).
         Write atomically to the per-code JSON cache (per-code lock, unique temp + replace).
         ▼
      6. Jellyfin metadata: Title, Overview, Release Date, Runtime, Studio, Genres, Cast.
         Cover/backdrop URLs are offered through the guarded image providers; collection posters are saved locally.
```

Scan passes group queue items by normalized code: one worker handles each code's items sequentially, the first scrape fills the cache and duplicates refresh from it; deep scans purge that code once immediately before its first item. Every item is still refreshed and counted once. If the first scrape fails transiently (no cache, no negative marker), later same-code items may attempt the scrape again.
