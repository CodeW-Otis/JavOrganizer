[← Back to README](../README.md)

## 📋 Changelog

### 1.5.7 — local fork release

This release is a local fork built on upstream JavOrganizer 1.5.6 and versioned **1.5.7**. It bundles the reliability, security and UX changes below; release zips and MD5/SHA-256 checksums are produced by `scripts/build.ps1` / `scripts/build.sh`, and `manifest.json` describes this 1.5.7 release. Upstream release entries below are historical.

**Reliability, correctness and security**

- **FlareSolverr ownership:** the plugin now records and verifies the identity of the child it starts (PID, start time, executable path), stops/reaps only that verified child, discards stale records safely and never kills processes by name. Managed launch is non-blocking with background health polling; external instances are never started or stopped. On Windows the owned child is placed in a kill-on-close Job Object.
- **URL-scoped solve results:** shared FlareSolverr solves no longer hand one URL's page to waiters for a different URL; waiters fetch their own URL after clearance or return no result, and JavDB detail pages are rejected when their parsed code does not match the requested code.
- **Collection ownership and restoration:** owned collections carry `ProviderIds["JavOrganizer"]="collections-v1"` plus a category marker; the collections task adopts only unambiguous legacy template matches, refuses to delete/modify unowned collections, removes legacy walls/renamed owned collections, recreates the Collections library when needed, and reports swallowed sync failures by failing the scheduled task.
- **Series and Tag collections retired:** `Also by series`/`Also by tag` options were removed from the settings page. `BuildSeriesCollections`/`BuildTagCollections` remain as forced-false compatibility properties so old XML/JSON still loads. Owned (marked) legacy `Series - …`/`Series: …`/`Tag - …`/`Tag: …` collections are retired on the next rebuild; unowned look-alike collections are untouched. Older/upstream plugin-era Tag collections created before ownership markers existed are treated as unowned and kept with a warning, so remove those manually if unwanted.
- **Negative cache fixed:** normal scans no longer clear fresh not-found markers (only expired pending markers are swept); deep scans still bypass/purge per code. `Not-found cache = 0` now truly disables negative caching (no markers written; existing markers ignored/deleted; cleanup removes them). Old markers naturally expire with their TTL.
- **Bounded retries:** title-only/thin records get at most 3 thin retries after their 6-hour grace (advancing only when a site was reached); language retries are capped at 3 and only advance when JavLibrary answered; cast-repair retries are capped at 2. Exhausted records are served from cache and normal scans stop requeueing them. A substantive cached record is never overwritten/served as a thin refresh result. Deep scans (or TTL expiry) reset budgets.
- **Cache/concurrency hardening:** cache records and markers are written atomically (unique temp + replace) under per-code locks shared with purge; readers share delete access; negative-marker sweeps and expiry/orphan cleanup re-check under lock; the video-id index is cleaned on rewrite/expiry/purge and lookups verify the record's current id. Person profile cache files use unique temp files and per-file locks. Legacy `~RF*.TMP`/`*.tmp` files are ignored.
- **Scan dedupe and scheduled-task honesty:** scans group work by normalized code — one scrape per code in the normal success path, one deep purge per code before its first item, every item still refreshed/counted; progress is measured per item. **Scan JavOrganizer Library** now waits for the pass, reports real intermediate progress, surfaces unexpected failures as Failed, cancels with the task token and returns to idle; manual scan/cancel behavior is preserved. The startup auto-scan's 30-second delay is cancelled on shutdown and cannot fire after stop.
- **Image URL SSRF guard:** scraped image URLs that point at loopback/private/link-local/unspecified IPv4/IPv6 (including IPv4-mapped, CGNAT, documentation/benchmark/reserved, ULA/site-local, NAT64/Teredo/6to4, scoped addresses), localhost names, userinfo or backslashes are rejected before any request. Hostnames must resolve only to public addresses; every redirect hop (max 5) is validated before it is requested; one 60-second deadline covers preflight, redirects and body; the guarded image client connects only to validated public IPs. Blocked URLs are never persisted as remote fallbacks on collections or Person items. `ImageUrlBlockedException` is the new typed failure.
- **Person image lifetime and identity safety:** downloaded portraits are copied atomically into the Person's own metadata folder (`images/`, or plugin data `person-images/<id>/` fallback) so retiring a collection no longer breaks the Person's photo. Person updates are fully async (no `.GetResult()` sync-over-async anywhere in production). Portrait rotation is detected when the source URL changes via a `.source` sidecar (legacy images without it refresh once; same-URL byte changes are not detected). Photo attribution now uses per-record `(name, star id, photo)` observations: conflicted names (multiple star IDs) get no photo instead of first-wins, namesakes with different star IDs never share a photo, and ambiguous spellings fall back to cover/no photo rather than guessing.
- **Hygiene, compatibility diagnostics and test determinism:** all scraper timing jitter now uses thread-safe `Random.Shared` (previously one non-thread-safe `Random` instance shared by parallel workers). Changing the preferred language cooperatively retires cached scrapers for the old language — in-flight calls finish, their clients are disposed once when the last call exits, and new calls on a stale reference fail fast — instead of leaving old-language clients cached indefinitely. `JavApiCompat` now logs one warning per distinct reflection fallback miss (type and member names only, never request data) so a future Jellyfin API change is visible instead of silently producing empty results; reflection invocations surface the real inner exception. On Jellyfin 12.4, collections prefer the batch user-data API (`GetUserDataBatch`, one read per user instead of one per user and item) and fall back to per-item reads when it is unavailable (10.8/10.9) or fails. `FindByVideoId` repairs stale video-id→file index mappings found via the slow path; a throwing scheduled-scan progress observer no longer fails or masks the pass and the polling cancellation source is always disposed. The offline smoke suite is deterministic: **1,068 checks** passed with 0 failed on every run.
- **Scraper golden fixtures and stale-temp cleanup:** nine synthetic, sanitized HTML fixtures under `tests/SmokeTest/Fixtures/` exercise the real JavDB, JavLibrary and JavTrailers `FindByCodeAsync` flows — search result/decoy selection, candidate walk (including a rejected wrong first JavLibrary candidate), detail fields/cast/previews/portraits/VideoIds, and wrong-code rejection — through a routing handler that records exact request paths and never falls back to the network. Daily cache cleanup now also removes crash-leftover `*.tmp` / legacy `~RF*.TMP` files older than one hour directly under `cache/` and `cache/profiles/`; fresh temps, non-temp files and subdirectories are untouched, and Jellyfin metadata/`person-images` temp leftovers remain outside this bounded sweep. The offline suite is deterministic at **1,100 checks** passed with 0 failed on every run.
- **Documentation:** README/QUICKSTART/settings copy updated for flat collections, 22 sources, bounded retries, cache semantics, FlareSolverr ownership and the 1.5.7 release.
- **Repository organization:** README rebuilt as a project landing page; detailed guides moved under `docs/`; runtime sources moved under `src/Jellyfin.Plugin.JavOrganizer/`; offline suite moved to `tests/SmokeTest/`; build scripts moved to `scripts/` with `build.sh` release metadata aligned to 1.5.6.0; logo moved to `docs/assets/`; generated build outputs and internal working documents removed.

**Pre-release review fixes**

- **Cache/orphan safety:** library enumeration now uses a Try-shaped compat helper and skips orphan removal on reflection failure or an empty library snapshot; records written after the snapshot are spared; extreme cleanup ages are clamped.
- **FlareSolverr lifecycle:** orphan reaping runs before the binary-exists guard; kill operations wait for exit before replacement; ownership records are retained when termination cannot be confirmed.
- **Fetching and parsing:** buffered image/HTML responses are capped at 32 MB; 404/410 pages count as confirmed misses (no solver/failure penalty); MissAV rejects a parsed code that differs from the requested one; AvDanYu reconciles spaced names from tag anchors; metadata merge keeps performer profile URLs.
- **Collections/scans:** stale grouped/system collections retire when groups disappear or counts drop to zero; per-collection sync/delete failures are visible and no longer abort the remaining run; overview-only updates persist; thin/language/title repairs respect fresh negative markers and keep cached records.
- **Release hygiene:** version **1.5.7** is read from the project file by both build scripts; README/docs no longer expose library inventory counts; release checklist, manifest and CI artifact inputs cover the 1.5.7 publish flow.

**Upgrade notes**

1. **Legacy images refresh once:** collection images created before this build have no `.source` sidecar, so the first collections rebuild re-downloads them once (subject to the SSRF guard and `UseProxy=false` rules) and then tracks their URLs.
2. **Mandatory outbound proxy:** plugin image downloads use `UseProxy=false` so target validation is honest. If your Jellyfin server can only reach the internet through a mandatory HTTP proxy, collection/person image downloads will fail; metadata page scraping through the separate client still works. Configure direct outbound access or expect missing images.
3. **Series/Tag collections removed:** owned legacy `Series -`/`Tag -` collections are retired on the next collections rebuild; unowned look-alike collections are left alone. Old config values `BuildSeriesCollections`/`BuildTagCollections` still load but are ignored and always read `false`; the settings page saves `false`.
4. **Stricter photo matching:** ambiguous or star-ID-conflicted names may lose a previously shown photo and fall back to an own-title cover. This is intentional identity safety.
5. **Person-owned images:** Person image paths are repaired to the Person's own folder on the next people rebuild; existing person photos remain available until a person is removed. A portrait is stored twice (collection folder + Person folder) while the collection exists.
6. **Retry budgets:** old negative markers suppress retries until their TTL ends unless cleared by a deep scan; spent thin/language/cast budgets are reset by a deep scan or cache TTL expiry.
7. **Release status:** assembly/package version is **1.5.7** (1.5.7.0). `manifest.json` describes the release with MD5 checksums for nine `v1.5.7.0` zip assets (each with a `.zip.sha256` asset) published on the `CodeW-Otis/JavOrganizer` `v1.5.7` GitHub release; `dist/` holds the same locally built zips and sidecars. FlareSolverr is a mandatory companion for a complete setup.

### Upstream release history (archived entries below)

The entries below are upstream JavOrganizer release history for reference. Earlier walls/cards, Series/Tag collection options and old retry behavior described there were changed or retired by the 1.5.7 local fork release above.

### 1.5.6

**Localized cast, castless-record repair, and collections that survive Jellyfin 12.**

**Localized metadata.** MissAV labels cast — and maker, label, genre and release
date — in the page's own language, so a `zh`/`tw` library used to come back with a
title and cover but no performers. The parser now matches the localized labels
(女優 / 男優 and friends) and keeps every credited performer, not just the first.

**Castless records heal themselves.** A cached scrape that came back with a title
and cover but no cast counted as complete, so the scan never revisited it and the
actress groups stayed empty. Those records are re-scraped automatically — up to
twice per code, and a retry only counts when a site actually answered — so an
existing library fixes itself on a normal scan, without a manual re-scrape.

**Collections on Jellyfin 12.** The collections task wrote each member's parent
back to the repository, which makes Jellyfin 12 delete the member box set, so a
performer card could log "9 performers linked" and still open empty. That write is
gone, retired collections are deleted durably (folder included, so they no longer
come back after a restart), and retirement matches by id as well as by name.

**New collection options.** All Videos / Newest Releases, actress collections and
male-actor collections each have their own switch next to the existing studio,
genre and year ones, and switching a group off removes what it used to build.
Studio collections are grouped by a **Studios (JavOrganizer)** card with the same
card → studio → videos shape as the performer walls. Performer spellings that share
a site star id are merged onto one card ("Yua Mikami" and "Yua Mikami（三上悠亜）"),
while different star ids are never merged on name similarity alone.

**Faster collections.** One cache pass builds the gender, alias and photo indexes
(three full passes before), so the task finishes in about a second on a 74-title
library.

### 1.5.5

**A redesigned settings page, a batch of correctness fixes, and Jellyfin
12.3 / 12.4 support.**

**The settings page, rebuilt.** The page is now a clean, sectioned console:
a sticky section nav (Scan · Sites · Engine · Cache · Collections ·
FlareSolverr) with scroll-spy, custom toggle switches, a live site-status
board mirrored into a header pill, a slim animated progress bar with a
"now scraping" ticker, and a sticky save bar that flags unsaved changes.
Every control is a native element styled with page-scoped CSS that adapts
to dark and light themes — no `emby-*` web component is required, so the
page keeps working on future web clients that drop those components. All
fields, endpoints and polling behavior are unchanged.

**Correctness fixes.**
- The scan endpoints now require an **administrator** session
  (`RequiresElevation`), like Jellyfin's own scheduled-task endpoints —
  previously any signed-in user could start a deep re-scrape or cancel a
  running pass.
- A video that a user both **favorited and liked** now scores 3 + 2 = 5 in
  the Most Liked ranking; the like used to overwrite the favorite.
- The "site was reached" flag is now **per scrape call** instead of per
  scraper instance, so one code's successful fetch can no longer vouch for
  a concurrent code's failed one and get its miss cached as "not found".
- Parallel scrapes are clamped to 1–32, and the All Videos collection diff
  is now set-based instead of quadratic in the library size.
- English-title retries are no longer wasted while JavLibrary is banned. A
  Japanese-titled item is re-scraped up to three times to find an English
  release, but an attempt now only counts when JavLibrary — the primary
  English-title source — actually answered. Re-scrapes during a temporary
  ban keep the budget intact, so a ban can no longer lock in a Japanese
  title that an English release does exist for.
- **A rescan now fixes a Japanese title immediately.** The provider used to
  serve a fresh Japanese-titled cache record for up to six hours even when
  the scan had just queued that item, so every rescan was a no-op and the
  Japanese title stayed. The bounded three-attempt retry counter is now the
  only limiter: a queued item is re-scraped on that pass, and only a title
  with no English release anywhere is accepted after the third attempt.
- **Placeholder image URLs no longer fail the image refresh.** Lazy-loaded
  pages can expose a `data:` pixel (or `javascript:` stub) where the real
  cover belongs. Jellyfin cannot download those, and one such URL aborted
  the whole image pass for that item with *The 'data' scheme is not
  supported*. Scrapers now reject non-HTTP(S) image URLs, and the metadata,
  person-image and collection paths ignore any such URL already in the cache.

**Jellyfin 12.3 and 12.4** join the supported range. The same two builds
still cover everything; the source was compiled against each server
version's own assemblies (now through 12.4.0) and the CI compile matrix
runs every one of them on each push.

### 1.5.4

**The settings page is reachable again, and Jellyfin 12.2 is supported.**

**What was wrong.** The plugin registered two configuration pages: the
settings page and a separate Scan page. The Jellyfin 12.x web client picks
the page that is enabled in the main menu when a plugin has more than one —
so *Plugins → JavOrganizer → Settings* opened the **Scan** page, and the
settings (FlareSolverr URL, language, parallel scrapes, per-site switches,
collection options) were never shown at all. The page itself was fine; it
simply was not the page the client linked to.

**The fix.** The scan controls now live on the settings page and the plugin
registers that one page only. The main-menu entry and the Settings button
open the same page on every Jellyfin version, old and new.

**Jellyfin 12.2** (released October 2026) joins the supported range. The
same two builds as before still cover everything:

- **10.8** — its own build, on net6.0.
- **10.9 and every later version** — one net8.0 build that covers 10.9,
  10.10, 10.11, 12.0, 12.1, 12.2 **and any future release**.

Every member the shipped assembly binds to was compared against each
server version's own `MediaBrowser.Controller` / `MediaBrowser.Model`
assemblies — 72 bindings, all present with identical signatures on 10.9.11,
10.10.7, 10.11.11, 12.0.0, 12.1.0 and 12.2.0. A compile job now runs
against every one of those versions on each push, so a new Jellyfin release
is caught in CI instead of on a user's server.

### 1.5.3

**Universal version support — two builds instead of six, and no rebuild for
new Jellyfin releases.**

Until now every Jellyfin line needed its own build: 10.8, 10.9, 10.10,
10.11, 12.0 and 12.1 each produced a separate archive, and a new Jellyfin
release meant adding a target before anyone on it could install anything.

Now there are two builds:

- **10.8** — its own build, on net6.0.
- **10.9 and every later version** — one net8.0 build that covers 10.9, 10.10,
  10.11, 12.0, 12.1, 12.2 **and any future release**, with no rebuild needed.

**Why two and not one.** Jellyfin 10.9 moved `IPluginServiceRegistrator` from
`MediaBrowser.Common.Plugins` to `MediaBrowser.Controller.Plugins` and added
the host parameter to `RegisterServices`. A plugin has to implement whichever
interface the running server exposes, and that choice is made at compile time,
so 10.8 cannot share a build with anything later. Everything else that changed
afterwards is resolved at runtime instead:

- `TaskTriggerInfo.Type` — a string through 10.10, the
  `TaskTriggerInfoType` enum from 10.11.
- `IUserManager.Users` — a property through 10.10, replaced by `GetUsers()`.
- `ILibraryManager.GetItemList` and `GetPeople` — returned `List<T>` through
  10.11 and `IReadOnlyList<T>` from 12.0. A return-type change compiles fine
  against the old assemblies but throws `MissingMethodException` at runtime.
- `MetadataResult.People` — same collection-type change.
- `PersonKind` — the enum itself moved namespaces again in 12.1, so it is
  never named directly.

All of these go through `JavApiCompat`, which reads or writes the member
through reflection and accepts whichever shape the running server has. A
net8.0 assembly also loads on the net9.0 and net10.0 runtimes later Jellyfin
versions use, which is what lets one build span them.

**Verified on a live Jellyfin 12.1.0 server running the 10.9 build**: the
plugin loads and registers, FlareSolverr starts alongside the server, both
scheduled tasks arm, the startup auto-scan runs, and a metadata scrape
completes with no `MissingMethodException`. Both builds compile with zero
warnings and the offline suite passes.

### 1.5.2

Two changes, both driven by testing against the live library.

- **The normal scan no longer re-fetches metadata that has already been
  scraped.** An item whose cached scrape is still within its cache TTL is
  now skipped outright. Before this, an item that came back sparse — a site
  answered with a title and a cast but no genres, studio or overview, which
  is what the item kept showing — was re-queued on **every** scan, because
  it already had a provider id and therefore matched no other heal
  condition. On a library where the sites simply have no genres for a code,
  that meant re-scraping already-fetched metadata on every pass, forever.
  Queued now: never-scraped items, title-only items, sparse items *only
  once their cached scrape has aged out*, and Japanese-titled items (when
  the plugin language is English, bounded by the provider's retry counter).
  Left alone: everything whose cached scrape is still valid. The deep
  pass remains the explicit escape hatch that ignores all of this.

- **Removed a dead asset**: `docs/logo_optimized.png` was tracked but
  referenced nowhere.

Verified on a live Jellyfin 12.0.0 server mid-way through a large heal
pass: the scan skips completed work and only touches what is genuinely
unscraped. Offline suite: **251 checks**, all five Jellyfin targets build
with zero warnings.

### 1.5.1

Two automation defects found by testing every background path end-to-end.

- **The collections task re-downloaded every poster on every run.** A guard
  that skipped the download when a collection already carried the right image
  was lost in the 1.4.0 rewrite, so each daily pass re-fetched all ~198
  performer portraits from the remote CDNs. Measured on a live server: a run
  took **over five minutes** instead of seconds, for bytes already on disk.
  The download is now skipped when the item already holds the image that
  source would produce (matched by the stored file name, or by the remote URL
  when only a URL could be attached). Repeat runs measured at **5.1 seconds**,
  with all 197 posters intact.

- **A title with no English release was re-scraped forever.** When the
  configured language is English, a cached record whose title is still
  Japanese is retried so an English variant can replace it — but nothing
  bounded that retry, and a *substantive* record was excluded from the
  6-hour grace gate. Any title with no English release anywhere (for example
  `SDMF-010`) therefore triggered a full multi-site scrape on every scan,
  indefinitely, for no possible gain. The retry is now capped at **3
  attempts**, and the count is carried across the cache rewrite — without
  that, the counter reset each time and the bound would never have held.

Verified on a live Jellyfin 12.0.0 server: startup auto-scan fires on every
boot; FlareSolverr starts as a child of Jellyfin and reports healthy; all
three scheduled tasks carry the expected triggers (6-hourly scan, daily
cache clean at 04:00, daily collections at 04:30); all three manual buttons
work and the concurrency guard refuses a second scan while one runs; and
cache cleanup removed exactly one expired record, one expired not-found
marker and one orphan, with no over-deletion.

### 1.5.0

This release came out of an exhaustive end-to-end test of every function
against the live sites. Six real defects were found and fixed, and
**jav.guru** joined the site list.

- **New site: jav.guru** — labels its cast by gender (*Actress:* /
  *Actor:*) and serves English titles, so it both fills gaps and refines the
  gender split the performer collections rely on. Verified live: it supplies
  the male actor for titles where JavBus alone has none.
- **Zero-padded codes now match everywhere.** Sites disagree about padding:
  the canonical code is zero-free (`ADN-29`) while permalinks and search
  indexes use the padded spelling (`adn-029`). Three separate places compared
  them literally, so a correct page was downloaded and then thrown away.
  Result-link matching, the search keyword, and page-code verification all
  accept every spelling now.
- **Ban detection no longer fires on innocent text.** The ban pattern matched
  the bare phrases `access denied` and `too many requests`, which sites embed
  in JavaScript localisation tables. jav.guru ships `"Too many requests.
  Please slow down."` for its comment widget, so it was marked banned and
  skipped for six hours on *every* scrape. The pattern now requires an
  explicit statement that this address was blocked, and a regression test
  pins both directions (8 real ban phrasings accepted, 5 innocent strings
  rejected).
- **OneJAV and javquick returned nothing at all.** Both had result-link
  selectors that could not match their real markup: OneJAV serves
  `<div class="card">` tiles with no `<article>` element anywhere, and
  javquick wraps results in an `<article>` whose anchor is a bare child
  rather than nested in an `<h2>`. Each matched zero links and reported
  "no match" for every code while still looking healthy.
- **A bare product code no longer beats a real title.** OneJAV publishes no
  descriptive title — its `og:title` is the literal string `OneJAV` and its
  only heading is the code — so `MIAB492` could win the merge over a real
  English title from JavDB. Titles that are only the code now lose to any
  real title, and a page whose only title is the site's own name is rejected.
- **Bracketed codes with edition suffixes.** Sites head pages with
  `[ADN-029-MR] Title`; the name builder added the code again, producing
  `ADN-029 [ADN-029-MR] Title`. A leading bracket that denotes the code —
  including a suffixed edition — is now stripped, while a *different*
  video's code in brackets (`[ADN-0299]`) is left alone.
- **Test suite grown from 117 to 212 checks**, adding ban-detection
  boundaries, result-link extraction for the markup shapes that broke, code
  normalisation edge cases (null, empty, malformed, 15-digit padding), the
  bracket/edition cases, and zero-padding agreement.
- **New live-network harness** (`tools/LiveScrape`) that scrapes real sites
  and reports per-site reachability and parsed fields. It reads the server's
  own FlareSolverr setting, so it reproduces what the plugin actually does
  rather than reporting every Cloudflare site as blocked.

Verified on a live Jellyfin 12.0.0 server: 18 sites reachable and 9
returning data for a sample code, with the collections (191 actress cards,
7 actor cards, 198/198 performer posters) and all three nesting levels
intact after the changes.

### 1.4.0

- **Actor and actress cards now actually show their photos.** The cover fix
  in full:
  - Portraits are collected from *every* image a detail page embeds, not
    just `<img title="…">` — lazy-loaded `data-src`, `srcset`, CSS
    backgrounds, and portraits linked from the star block are all
    harvested.
  - Each image is matched to the right performer through the star id shared
    with their credit link (`star/uly` ↔ `actress/uly_a.jpg`), the
    performer's own name inside the portrait file name, or the image's
    label.
  - Records scraped *before* this feature existed now yield photos too: the
    match is replayed at read time, so no re-scrape is needed.
  - The person image provider caches its index (5-minute window) instead of
    re-reading the whole scrape cache on every request — a library-wide
    image refresh is no longer hundreds of full cache scans.
  - **No card is ever blank**: a performer with no published portrait falls
    back to a cover from one of their own titles.
- **Nested collections rebuilt as a real Jellyfin hierarchy.**
  *Female Actresses (JavOrganizer)* and *Male Actors (JavOrganizer)* hold
  **one card per performer** — not loose videos — and each performer card
  opens that performer's videos, newest first. The old flat build had left
  907 and 744 stray videos inside the two cards; those are removed
  automatically on the next run, along with performer collections that no
  longer meet the minimum. (Technically: membership is written as linked
  children, because the collection manager's add path only accepts movies
  and silently flattened the nesting.)
- **UI polish.** Site names are escaped before rendering; the FlareSolverr
  check no longer fires on page load (it is what the button is for);
  polling timers are torn down when leaving a page so navigating back and
  forth can no longer stack intervals; and every button restores itself
  with a toast when a request fails, instead of leaving the page stuck
  behind a loading overlay or a button permanently disabled.
- **Repository hygiene.** Release archives and checksums are no longer
  committed (they are build output), and the tree carries no absolute
  paths from a developer machine.

### 1.3.2

- **Performer photos** — actor and actress cards (and their collections)
  now show real photos. Portraits are collected from the sites' cast
  images during scrapes, cached with each record, and served through a
  new **person image provider**, so both the performer card in the library
  and the collection poster carry a face.
- **Nested gender collections** — *Female Actresses (JavOrganizer)* and
  *Male Actors (JavOrganizer)* now contain each performer's own
  collection as a card: gender card → performer cards (poster = the
  performer's photo, ordered by total views) → that performer's videos
  (newest first).
- **Adaptive human-like pacing engine** — request spacing stretches
  politely (up to 4×) when sites push back with 429/503/bans and relaxes
  back to full speed automatically; a live pacing indicator is shown in
  the plugin settings.
- **Anti-detect upgrades** — one coherent browser profile per site
  session (UA + client hints + platform), realistic per-page Referers,
  staggered parallel fan-out, Retry-After-honoring backoff.
- **Site status panel + FlareSolverr test** — the settings page shows
  every site's live state (active / banned cooling off / unreachable) and
  a button that verifies the FlareSolverr connection.
- **Cross-platform FlareSolverr** — URL handling unified for Windows,
  Linux, macOS and Docker; health checks work everywhere, and on Windows
  a kill-on-close job object keeps the managed FlareSolverr tied to the
  server even on force-kill.

### 1.3.1

- **Main-menu "Scan" page** — the manual scan buttons (Scan / Deep
  Re-scrape / Cancel with live progress bar, elapsed time and ETA) are now
  one click from anywhere in Jellyfin, not only inside the plugin settings.
- **Gender browse cards** — two new collections, *Female Actresses
  (JavOrganizer)* and *Male Actors (JavOrganizer)*, each chaining every
  performer of that gender: performers ordered by **total views**, each
  performer's titles by **release date**. One "browse everyone" entry
  point per gender.
- **Japanese-title self-healing** — items whose scraped title came back
  Japanese-heavy are automatically re-scraped by the normal scan (and by
  the 6-hourly scheduled pass) until an English variant replaces them.

### 1.3.0

- Added multi-site concurrent scraping.
- Improved title selection (prioritizes English/Latin text).
- Better Cloudflare handling and FlareSolverr management.
- Fixed CDN image download issues.
- Added scheduled scanning tasks and deep re-scrape options.
- Included 82 offline tests.

### 1.2.0

- Added UI configuration page.
- Hot-reload of settings.
- Jellyfin 10.8–12.0 support.

---

<div align="center">

<img src="https://raw.githubusercontent.com/CodeW-Otis/JavOrganizer/main/Logo.png" alt="JavOrganizer" width="60">

**[📖 Quick Start](QUICKSTART.md)** · **[🤝 Contributing](../CONTRIBUTING.md)** · **[🛡️ Security](../SECURITY.md)** · **[📜 Code of Conduct](../CODE_OF_CONDUCT.md)** · **[⚖️ License](../LICENSE)**

<sub>JavOrganizer is a metadata scraper and is not affiliated with Jellyfin or any of the scraped sites.<br>Scrape responsibly: keep the request delay enabled for large libraries, and respect each site's terms.</sub>

<sub>Made with ❤️ for the Jellyfin community</sub>

<a href="../README.md">⬆ Back to top</a>

</div>
