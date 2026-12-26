[← Back to README](../README.md)

## 🌐 The 22 sources

When scanning a video, the plugin queries enabled sources in ascending priority order. **Sites per video** limits how many enabled sources are asked for one code (default 8); if a source is banned, unreachable or blocked, its slot passes to the next source. **JavLibrary** (priority 10) is the permanently enabled baseline and has no toggle; every other source has a switch in the settings page. StashDB is skipped unless an API key (and endpoint) is configured.

| Source | Priority | What it provides | Default |
|---|---|---|---|
| JavLibrary | 10 | Baseline titles, genres, previews, English titles when available | always on |
| JavDB | 20 | Cast, genres, labels, metadata | on |
| JavBus | 30 | Fast direct pages; star photos and cast | on |
| MissAV | 40 | Gender-labeled cast, cover, metadata | on |
| MissAV mirror | 41 | Backup domain (`missav.ai`) | on |
| StashDB (stash-box) | 45 | Curated studio, gender-separated cast, genres/labels, date, cover — **needs an API key** | on with key |
| OneJAV | 50 | Covers, release dates, cast | on |
| JavTrailers | 50 | Streaming catalogue: cover, date, actresses, genres, performer profile links | on |
| FANZA (DMM digital) | 60 | Rich official Japanese catalogue | on |
| FANZA (DMM DVD) | 61 | Physical/DVD catalogue page | on |
| AvDanYuWiki | 65 | Male cast, director, studio, runtime, performer profiles/aliases | on |
| JavLand | 70 | JavBus-family direct pages | on |
| 123AV | 75 | MissAV-template site with gender-labeled cast | on |
| SEXTB | 80 | Streaming pages with cover and cast | on |
| jav.guru | 85 | Gender-separated cast and English titles | on |
| SupJav | 90 | WordPress-style search: title, cover, date, categories | on |
| JavGG | 90 | WordPress-style search: title, cover, date, categories | on |
| JavSeen | 90 | WordPress-style search: title, cover, date, categories | on |
| JavMix | 90 | WordPress-style search: title, cover, date, categories | on |
| JavQuick | 90 | WordPress-style search: title, cover, date, categories | on |
| JavTube | 90 | WordPress-style search: title, cover, date, categories | on |
| MGStage | 150 | Official store for amateur labels (SIRO etc.) | on |

Actual source registrations and priorities live in `JavScraperFactory.GetEnabledScrapers()` and `JavSiteCatalog.Sites`; entries sharing a priority are queried in the order they are added. StashDB speaks the stash-box GraphQL API: paste an API key from your stash-box account in the settings (the default endpoint is StashDB; another instance also works). Without a key the source is skipped.

**Suggested setups:**

- **Standard:** leave sources enabled and use the default cap of 8.
- **Lightweight:** enable only JavLibrary, JavBus and OneJAV; set **Sites per video** to 3 and **Request spacing** to 1000 ms.
- **Handling bans:** switch off a blocking source temporarily and let the others fill the gaps; never raise request aggressiveness in response to a block.

## 🛡️ Rate limiting and scraping behavior

To avoid hammering sites and getting banned, the plugin uses a few strategies:

1. **Browser profiles:** It rotates through different User-Agent strings and related headers (Chrome, Edge, Firefox, Safari) so traffic looks a bit more normal.
2. **Jittered pacing:** Requests to the same site are paced out with a random delay (60–140% of your configured delay setting).
3. **Exponential backoff:** If a site returns a 429 or 503 error, the plugin backs off before retrying.
4. **Cooldowns:** If a site sends a clear ban or block page, the plugin skips that site for 6 hours. If a site is totally unreachable, it skips it for 30–60 minutes.
5. **FlareSolverr reuse:** If FlareSolverr solves a Cloudflare check, the plugin reuses that session's cookie and User-Agent for subsequent requests to speed things up.

## 🛡️ Anti-ban, anti-detect and adaptive pacing

The scraping engine behaves like a fast, careful human — and proves it in the UI.

### Anti-detect (browser realism)

- **One coherent browser per session**: each site scraper pins a single internally-consistent profile — user agent, matching `sec-ch-ua` client hints, platform, `Accept-Language` weighting, realistic header order — for its whole lifetime, exactly like one person using one browser. A Cloudflare clearance re-pins the exact solving browser (Cloudflare validates the pairing).
- **Realistic Referers**: search pages refer from the site root; detail pages refer from the search that led to them. A root Referer on every request is a bot tell.
- **Staggered fan-out**: when many sites are scraped for one code, each request leaves after a short randomized offset — never a perfectly synchronized burst.

### Anti-ban (polite pressure)

- **Per-site pacing with human jitter**: most gaps are short, roughly one in eight is a longer "reading" pause — the request stream never looks machine-regular, at any speed.
- **Exponential backoff with Retry-After**: 429/503 responses are retried after the site's own hint (capped at 8 s) plus jitter — far cheaper than a browser solve.
- **Ban cooling-off**: an explicit ban page stops all requests to that site for 6 hours.
- **Unreachable circuit breaker**: three consecutive transport failures skip a site for 30–60 minutes, so scans never waste time on a dead endpoint.
- **Adaptive engine-wide pacing**: every pushback (429, 503, ban) raises a global pressure signal that stretches request spacing everywhere, up to 4×; pressure decays automatically (90-second half-life) and successes bleed it off, so the engine returns to full speed on its own. Scans pause briefly between items only while pressure is high.

### Watch it live

- The plugin settings page shows the current **pacing multiplier** while a scan runs (`pacing 2.5× (easing off)`) and relaxes back to `1×` when sites are happy.
- The **Site status** panel on the settings page lists every site as `active`, `banned — cooling off` or `unreachable — retrying later`, refreshing every 10 seconds.
