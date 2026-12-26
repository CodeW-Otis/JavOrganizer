[← Back to README](../README.md)

## ⚙️ Configuration

Available in **Dashboard → Plugins → JavOrganizer** (or the main-menu **JavOrganizer** entry). The page is organized into **Library scan**, **Scraping sites**, **Speed & politeness**, **Cache**, **Collections** and **FlareSolverr**; settings take effect after **Save**.

| Setting | What it does |
|---|---|
| **Auto-scan on server start** | Run a normal scan about 30 seconds after Jellyfin starts (default on). The delay is cancelled on shutdown. |
| **Language** | Title language preference (`en`, `ja`, `zh`, `tw`); with English selected, Latin-script titles are preferred and CJK titles are retried only within the bounded language budget. |
| **Sites** | Per-source switches for the 22 sources. **JavLibrary** is permanently enabled and has no switch. StashDB also has **StashDB endpoint** and **StashDB API key** fields; without a key StashDB is skipped. |
| **Sites per video** | How many enabled sources are queried for one code (1–20, default 8). Lower it if sources push back. |
| **Parallel scrapes** | Maximum number of code groups processed at once (1–32, default 4; stored values are clamped). |
| **Request spacing** | Minimum delay between page requests to the same source in milliseconds (default 500). |
| **Successful-scrape cache** | Hours a successful cache record stays fresh (default 720 = 30 days; `0` means records do not expire on their own). |
| **Not-found cache** | Hours a confirmed "not found" marker is honored (default 168 = 7 days; `0` **disables negative caching**). |
| **Build collections** | Master switch for the collections task. When off the task logs that it is disabled and does not modify collections. |
| **Also by studio / Also by genre / Also by year** | Optional flat groupings (default **off**): `Studio - …`, `Genre - …`, `Year - …` collections. When off, JavOrganizer-owned collections for that group are retired. |
| **All Videos and Newest Releases collections** | Build `All Videos (JavOrganizer)` and `Newest Releases (JavOrganizer)` (default on). |
| **Performer collections per actress** | Build `Actress - …` collections for female performers (default on). |
| **Performer collections per male actor** | Build `Actor - …` collections for male actors (default on). |
| **Min videos per person** | Minimum titles needed for a performer, genre, studio or year collection (default 2). |
| **FlareSolverr URL** | **Mandatory** solver URL with or without `/v1`; needed for external instances and optional when using managed local mode with an executable path. |
| **Executable path** | Optional managed FlareSolverr binary the plugin starts/stops with Jellyfin. Leave empty for Docker/remote instances. |

**Retired options:** Series and Tag collection settings were removed. Old configuration XML/JSON values `BuildSeriesCollections`/`BuildTagCollections` still deserialize but are ignored and always read `false`; the settings page saves them as `false`. Owned legacy `Series - …`/`Tag - …` collections are retired on the next collections rebuild (unowned look-alike collections are kept). See [Collections](COLLECTIONS.md).

The same page hosts **Scan Library Now**, **Deep Re-scrape Everything**, **Cancel**, live scan progress, the site-status board and the FlareSolverr test. Collection rebuilds are triggered from **Dashboard → Scheduled Tasks → Update JavOrganizer Collections** (daily by default).

## 🔄 Scanning: automatic and manual

JavOrganizer has one shared scan engine used by every trigger; only one pass runs at a time.

| Trigger | Behavior |
|---|---|
| **Auto-scan on server start** | When enabled, the hosted service waits **30 seconds** after Jellyfin starts, then requests a normal pass. The delay is cancelled if the service is stopped/shut down; disabled means nothing is scheduled. |
| **Scan JavOrganizer Library** (scheduled task, default every 6 hours) | Runs a normal pass and **waits for it to finish** while reporting real progress (items completed / items pending, polled every 200 ms, capped below 100 until normal completion). Cancelling the task cancels the pass; an unexpected pass failure marks the task Failed. If another pass is already running it logs that it was skipped instead of starting a duplicate. |
| **Scan Library Now** (settings page) | Starts a normal pass in the background; the page shows live state via the state endpoint. |
| **Deep Re-scrape Everything** (settings page) | Starts a deep pass over every video with a parseable code; each code's cache and negative marker are purged once immediately before its first item is refreshed. This is the explicit escape hatch for spent retry/negative-cache budgets. |
| **Cancel** (settings page / task cancellation / stop) | Cancels the running pass. Workers stop at the next cancellation check; a deep pass leaves cache and negative markers of unreached codes intact. |

**Normal vs deep:** the normal pass queues only items that need work (never scraped, title-only with thin-retry budget left, CJK title while the language-retry budget is unspent, castless with cast-repair budget left, or sparse records whose cache TTL has lapsed). A fresh cached record costs no network. A deep pass queues every video with a parseable code and forces a refresh.

**Duplicate codes:** each pass groups queued items by normalized product code. One worker handles a group sequentially (up to **Parallel scrapes** groups at once); the first item scrapes and fills the cache, later items for the same code refresh from it. Every item is refreshed and counted exactly once, progress is measured in items, and a deep pass purges the code only once. If the first scrape fails transiently without writing cache or a negative marker, later items for that code may try again.

**Scheduling it:** see **Dashboard → Scheduled Tasks** for **Scan JavOrganizer Library** (scraping) and **Update JavOrganizer Collections** (collection rebuild, daily). There is no collections button on the plugin settings page.

## 📁 Filename conventions

The parser expects standard product codes like **2-6 letters, an optional hyphen, and 2-5 digits**.

| File name | Extracted code |
|---|---|
| `[ABC-123] Some Title.mp4` | `ABC-123` |
| `abp982.mp4` | `ABP-982` |
| `SSIS-406.mp4` | `SSIS-406` |
| `IPX-1234_uncensored.mp4` | `IPX-1234` |
| `Movie.FHD1080.ABP-123.mp4` | `ABP-123` (skips noise words) |

It intentionally ignores FC2 titles, and skips common noise words (FHD, UHD, HEVC, MP4, BLURAY, CD, EP). Extracted display codes keep their original zero padding (e.g., `abp-00123` becomes `ABP-00123`); the cache key and site search use a separate normalized form (e.g., `ABP-123`).

## 📂 Library setup

1. Create a library in Jellyfin with the content type set to **Movies**.
2. In **Library settings → Metadata**, make **JavOrganizer** the top and only enabled downloader.
3. For **Images**, let JavOrganizer handle the Primary and Backdrop images.
4. Scan the library.
