<div align="center">
  <h1>Quick Start Guide</h1>
  <p><em>Get your library organized in a few minutes.</em></p>
  <img src="https://img.shields.io/badge/Time-5%20minutes-brightgreen" alt="Estimated Time: 5 minutes" />
</div>

---

This quick guide covers setting up JavOrganizer in Jellyfin. For full details, check out the [main README](../README.md).

> [!NOTE]
> **Release notice.** This repository ships **JavOrganizer 1.5.7**, built on upstream JavOrganizer 1.5.6 plus reliability and security fixes. The repository `manifest.json` and the `v1.5.7` GitHub release publish the 1.5.7 assets; older `v1.5.6` and earlier releases remain historical.

> [!NOTE]
> **Prerequisites**
> - A running Jellyfin server.
> - For a source build: the .NET SDK (Jellyfin itself provides the runtime; no extra runtime install is needed for the plugin).
> - **Required for full metadata:** FlareSolverr for JavLibrary and the Cloudflare-protected sources (external instance or managed child).

---

## 1️⃣ Install the plugin

### Option A — Build and deploy 1.5.7 from source (includes the local changes)

From the repository root:

```powershell
dotnet build src/Jellyfin.Plugin.JavOrganizer/Jellyfin.Plugin.JavOrganizer.csproj -c Release -p:JellyfinVersion=10.9 --nologo -warnaserror
```

Use `-p:JellyfinVersion=10.8` when your server is Jellyfin 10.8 (builds `net6.0`); the 10.9 build targets `net8.0` and also runs on 10.9+ including 12.x. Then:

1. Stop Jellyfin.
2. Copy `src/Jellyfin.Plugin.JavOrganizer/bin/Release/net8.0/Jellyfin.Plugin.JavOrganizer.dll` plus its required dependency `HtmlAgilityPack.dll` (`.pdb` optional; use the `net6.0` output for 10.8) into your server's plugins folder:
   - **Windows:** `C:\ProgramData\Jellyfin\Server\plugins\JavOrganizer\` for the standard installer; with a custom `--datadir` (for example `%LOCALAPPDATA%\jellyfin`) use `<datadir>\plugins\JavOrganizer\`
   - **macOS:** `~/.local/share/jellyfin/plugins/JavOrganizer/`
   - **Linux:** `/var/lib/jellyfin/plugins/JavOrganizer/`
3. Start Jellyfin and verify in **Dashboard → Plugins** that **JavOrganizer 1.5.7** is listed and active.

`scripts/build.ps1` / `scripts/build.sh` produce publish folders and nine per-Jellyfin-line **v1.5.7.0** zip bundles under `dist/` (release assets: zip + `.zip.sha256`; local `.md5`/`.sha256` sidecars). The 1.5.7 assets are published on the repository's `v1.5.7` GitHub release and referenced by `manifest.json`.

### Option B — Install from the Jellyfin catalog (this repository manifest → 1.5.7)

The repository manifest is:

```text
https://raw.githubusercontent.com/CodeW-Otis/JavOrganizer/main/manifest.json
```

In Jellyfin: **Dashboard → Plugins → Repositories → ➕**, paste the URL, save, then install **JavOrganizer 1.5.7** from **Catalog**. You can also download the 1.5.7 zip for your Jellyfin line manually from the Releases page; catalogue installs need the manifest to list a matching targetAbi, while manual zips work on any compatible line.

> [!CAUTION]
> **Critical Step (manual install):** extract the zip **contents directly into** the `JavOrganizer` folder, not a subfolder inside it. The `.meta` sidecar and dependency DLLs must be present.

> [!TIP]
> **All settings live on one page.** Open *Dashboard → Plugins → JavOrganizer → Settings*
> (or the **JavOrganizer** entry in the main menu). The scan buttons, the live
> site status and the FlareSolverr test are on that same page.

---

## 2️⃣ Create the library

1. Go to **Dashboard → Libraries → Add Media Library**.
2. Set Content type to **Movies** and point it at your folder.
3. Under **Library settings → Metadata → Metadata downloaders**:
   - Move **JavOrganizer** to the top.
   - Disable or lower other metadata fetchers (TMDb and similar won't match these files and only slow scans).
4. Under **Images**, keep the fetchers you want. JavOrganizer provides covers (Primary) and scene previews (Backdrop); performer photos come from the person image provider.
5. Save and scan the library.

✅ **Success check:** The library appears on your Home screen and scans normally. Videos need a standard product code in the file name or item name (for example `SSIS-406.mp4` or `[IPX-177] Title.mp4`).

---

## 3️⃣ (Recommended) Set up Cloudflare bypass

Several metadata sources sit behind Cloudflare. Without a bypass those sites are skipped, which can leave missing titles, covers or cast.

> **FlareSolverr is mandatory for a complete setup and is a separate program — it is NOT included in the plugin zip.** See [FlareSolverr](FLARESOLVERR.md) for download/Docker instructions.

In **Dashboard → Plugins → JavOrganizer → FlareSolverr** choose one mode:

- **External FlareSolverr** (Docker, NAS or another host): enter its URL (`http://host:8191` or `…/v1` are both accepted). The plugin only health-probes that instance; it never starts or kills it. From inside a Jellyfin container, use the host LAN IP or `host.docker.internal`, not `localhost`.
- **Managed local process:** enter the full executable path (`…\flaresolverr.exe` or `…/flaresolverr`; leave the URL empty or optional). The plugin starts **its own child** with Jellyfin, records its identity (PID, start time, executable path), health-polls it in the background, and stops only that verified child on shutdown. On Windows the owned child is also tied to a kill-on-close Job Object. It never kills processes by name; external or manually started `flaresolverr.exe` processes are untouched.

Save and click **Test FlareSolverr Connection**. On Linux/macOS the binary needs execute permission; FlareSolverr itself needs Chrome/Chromium available.

---

## 4️⃣ Check file naming

JavOrganizer recognizes standard product codes such as `ABP-123`, `SSIS-406` or `IPX-177` in the filename or item name (path first, name fallback). No special folder structure is required.

---

## 5️⃣ Run the first scan

- **Auto-scan on server start** (default on) waits about **30 seconds** after Jellyfin starts, then runs a normal pass. The delay is cancelled on shutdown.
- **Scheduled scan:** **Scan JavOrganizer Library** runs every 6 hours by default, awaits the pass, shows real progress and can be cancelled from Scheduled Tasks. If a pass is already running, the scheduled run logs that it was skipped.
- **Manual:** on the plugin settings page use **Scan Library Now** (only items needing work), **Deep Re-scrape Everything** (all videos with a parseable code; purges each code's cache once immediately before its first item and resets retry budgets), or **Cancel**.
- **Duplicate codes:** a scan groups items by normalized code; each item is refreshed/counted once and the first scrape normally fills the cache for the others. Deep passes purge each code once. If the first attempt fails transiently without writing cache or a negative marker, later items for the same code may retry the scrape.

The first normal scan only scrapes videos that need metadata; later scans skip fresh cache entries (30-day default) and honor negative-cache markers for confirmed misses (7-day default; set **Not-found cache** to `0` to disable negative caching). Retries are bounded: title-only records get at most 3 thin retries after a 6-hour grace, language retries at most 3 (only counting rounds where JavLibrary answered), cast-repair retries at most 2. Use **Deep Re-scrape Everything** when you need to bypass spent budgets or negative markers.

### Where to find everyone

Collections are **flat, prefixed BoxSets** inside Jellyfin's **Collections** library. There are **no nested gender walls/cards** anymore:

| Collection name | What it holds |
|---|---|
| `Actress - {name}` | All scraped videos crediting that actress (members linked newest-release first; Jellyfin's own sort determines display order); poster = her photo when identity is safe/unambiguous, otherwise a cover from one of her videos |
| `Actor - {name}` | The same for male actors |
| `Genre - {name}` | Videos in that genre |
| `Studio - {name}` | Videos from that studio |
| `Year - {year}` | Videos released in that year |
| `Most Viewed (JavOrganizer)` | Top 100 videos by plays across Jellyfin users |
| `Most Liked (JavOrganizer)` | Top 100 videos by likes/favorites |
| `All Videos (JavOrganizer)` | Every JavOrganizer-scraped video (linked newest first during rebuild) |
| `Newest Releases (JavOrganizer)` | The 100 newest releases |

The collections task is **Dashboard → Scheduled Tasks → Update JavOrganizer Collections** (runs daily at about 04:30 local by default). There is no collections button on the plugin settings page. Performer/genre/studio/year groups and the system collections each have switches in the plugin's **Collections** settings; turning a group off retires only JavOrganizer-owned collections for that group. Only plugin-owned collections are updated/deleted; unowned look-alike collections are kept and warned about.

**Series and Tag collections are retired:** there are no Series/Tag options anymore (old configuration values still load but are ignored and read false). Owned legacy `Series - …`/`Series: …`/`Tag - …`/`Tag: …` collections are retired on the next rebuild; unowned collections are untouched. Old nested walls and plugin-owned colon-named collections from earlier versions are also retired. If you upgrade, the first rebuild may therefore remove old collections you were used to.

**Photos:** cached performer photos come from scraped records. Names that share a star ID are merged; conflicting names (multiple star IDs) or ambiguous spelling matches get **no photo** rather than a potentially wrong face, and the collection falls back to an own-title cover. Portrait rotation works when the source URL changes (the previous image's `.source` marker is replaced); legacy images without a marker refresh once.

---

## 6️⃣ Tune settings (optional)

Open **Dashboard → Plugins → JavOrganizer**. The page is grouped into **Library scan**, **Scraping sites**, **Speed & politeness**, **Cache**, **Collections** and **FlareSolverr**. The main controls and defaults:

| Setting | Default / meaning |
|---|---|
| **Auto-scan on server start** | On; runs a normal pass ~30 s after startup |
| **Language** | `en` / `ja` / `zh` / `tw`; English prefers Latin-script titles |
| **Sites** | 22 sources; **JavLibrary is always on** (no toggle); toggle JavDB, JavBus, MissAV (+ mirror), OneJAV, FANZA digital/DVD, JavLand, 123AV, SEXTB, SupJav, JavGG, JavSeen, JavMix, JavQuick, JavTube, jav.guru, MGStage, JavTrailers, AvDanYuWiki and StashDB (StashDB also needs endpoint/API key) |
| **Sites per video** | 8 (1–20); how many enabled sources are asked per code |
| **Parallel scrapes** | 4 (1–32); how many normalized-code groups are processed at once |
| **Request spacing** | 500 ms; delay between requests to the same source |
| **Successful-scrape cache** | 720 hours (30 days); `0` = records do not expire on their own |
| **Not-found cache** | 168 hours (7 days); `0` **disables negative caching** |
| **Build collections** | On; master switch for the collections task |
| **Also by studio / Also by genre / Also by year** | **Off** by default; optional flat `Studio - …` / `Genre - …` / `Year - …` collections |
| **All Videos and Newest Releases collections** | On; the two library-wide collections |
| **Performer collections per actress / per male actor** | On; flat `Actress - …` / `Actor - …` collections |
| **Min videos per person** | 2; minimum titles for a performer/genre/studio/year collection |
| **FlareSolverr URL / Executable path** | External URL and/or path to a managed child binary |

**Series/Tag toggles are gone.** Old config XML/JSON containing `BuildSeriesCollections=true`/`BuildTagCollections=true` still loads; the values are ignored, always read `false`, and the settings page saves `false`.

> [!IMPORTANT]
> **Image downloads and proxies:** Jellyfin downloads movie covers/backdrops and collection posters through the plugin's guarded image pipeline. Non-public image targets (loopback, private, link-local/cloud-metadata, and similar IPv4/IPv6 ranges, or redirects to them) are rejected. The guarded client uses `UseProxy=false`, so servers that can only reach the internet through a mandatory outbound HTTP proxy cannot download plugin images (metadata page scraping through the separate client still works).

For full details see the README sections on [Configuration](CONFIGURATION.md), [How metadata is cached](CACHE.md), [Collections](COLLECTIONS.md), [Cover art, backdrops and performer images](IMAGES_AND_SECURITY.md) and [FlareSolverr lifecycle](FLARESOLVERR.md).

---

## 🛠️ Troubleshooting

- **Plugin won't load / isn't listed** → Use the build matching your Jellyfin line (`net6.0` for 10.8; `net8.0` for 10.9+, including 12.x). The 1.5.7 catalog manifest/release assets include these changes; alternatively deploy the locally built `Jellyfin.Plugin.JavOrganizer.dll`, `HtmlAgilityPack.dll` and optional `.pdb` into `plugins/JavOrganizer/` and restart.
- **Japanese titles / missing covers** → FlareSolverr may not be healthy (see step 3), or the enabled sources have no English title. Language retries stop after 3 attempts that count; use **Deep Re-scrape Everything** to force a fresh attempt.
- **A few items never scrape** → The code may not exist on the enabled sites, or it is a title-only/castless record whose bounded retries are spent. Check the Jellyfin log for the code and source messages; run a deep re-scrape when sources change.
- **Collections missing / old names** → Run **Update JavOrganizer Collections** in **Dashboard → Scheduled Tasks**. Current collections are flat `Actress - …`, `Actor - …`, `Genre - …`, `Studio - …`, `Year - …` plus the system collections. Legacy walls, colon names and owned Series/Tag groups are removed on rebuild; unowned look-alike collections are intentionally kept. If **Build collections** is off or no scraped videos exist, nothing is rebuilt or retired.
- **Images fail behind a proxy** → The guarded image client uses `UseProxy=false`; provide direct outbound access or expect images not to download (page scraping still works).
- **FlareSolverr crashes / leftovers** → Restart Jellyfin. The plugin only stops its own verified child (Windows Job Object on close) and never kills by name or cleans unrelated `chromedriver` processes; manage external instances yourself.
- **Everything else** → Check the [Troubleshooting](TROUBLESHOOTING.md) section of the README.

---

<div align="center">
  <p>
    <strong>Need more details?</strong> Check out the <a href="README.md">Main README</a>.<br/>
    <strong>Want to help?</strong> Read our <a href="CONTRIBUTING.md">Contributing Guide</a>.
  </p>
</div>
