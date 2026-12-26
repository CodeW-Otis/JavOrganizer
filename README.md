<div align="center">

<img src="docs/assets/logo.png" alt="JavOrganizer logo" width="180" />

# JavOrganizer

**Multi-site JAV metadata, artwork and performer-collection plugin for Jellyfin.**

[![Release](https://img.shields.io/badge/release-1.5.7-2496ed?style=for-the-badge&logo=dotnet&logoColor=white)](#release-notice)
[![Jellyfin](https://img.shields.io/badge/Jellyfin-10.8%2B-00a4dc?style=for-the-badge&logo=jellyfin&logoColor=white)](docs/DEVELOPMENT.md)
[![.NET](https://img.shields.io/badge/.NET-6%20%7C%208-512bd4?style=for-the-badge&logo=dotnet&logoColor=white)](docs/DEVELOPMENT.md)
[![Offline checks](https://img.shields.io/badge/offline%20checks-1%2C091%20passing-2ea44f?style=for-the-badge)](#verified)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow?style=for-the-badge)](LICENSE)
[![Upstream](https://img.shields.io/badge/upstream-CodeW--Otis%2FJavOrganizer-181717?style=for-the-badge&logo=github)](https://github.com/CodeW-Otis/JavOrganizer)

[**Quick start**](#quick-start) · [**Why JavOrganizer**](#why) · [**How it works**](#how-it-works) · [**22 sources**](#sources) · [**Collections**](#collections) · [**Settings**](#settings)
<br>
[**Security**](#security) · [**Verified**](#verified) · [**Troubleshooting**](#quick-troubleshooting) · [**Documentation**](#documentation) · [**Project layout**](#project-layout) · [**Changelog**](#changelog) · [**Support**](#support)

</div>

---

<a id="release-notice"></a>

> [!IMPORTANT]
> **JavOrganizer 1.5.7 release.** This repository now ships **1.5.7**, built on JavOrganizer **1.5.6** with reliability, security and UX improvements. Historic `v1.5.6` and earlier upstream releases remain available for reference.
>
> The 1.5.7 release assets are published on this repository's **v1.5.7** GitHub release and described by [manifest.json](manifest.json). Build from source with `scripts/build.ps1` or `scripts/build.sh` if you prefer — see [Quick start](#quick-start) and [Development](docs/DEVELOPMENT.md).

<a id="quick-start"></a>

## ⚡ Quick start

Two install routes: the **Jellyfin catalog** is fastest (it installs **1.5.7**), or build and deploy the **1.5.7 release** from source. Target lines and build commands are listed below.

> **Mandatory companion — FlareSolverr:** install and connect **FlareSolverr** before your first real scan. It is a separate program (not bundled) and is **required** for JavLibrary (the always-on baseline) and the Cloudflare-protected sources JavDB, OneJAV and MissAV. Without it those sources are skipped and metadata/collections will be incomplete. Full install and configuration steps are in the collapsible guide below.

**Option A — Install from the Jellyfin catalog** (fastest; installs **JavOrganizer 1.5.7**):

```text
https://raw.githubusercontent.com/CodeW-Otis/JavOrganizer/main/manifest.json
```

In Jellyfin: **Dashboard → Plugins → Repositories → ➕**, paste the URL, save, then install **JavOrganizer 1.5.7** from the Catalog. The manifest and release assets are maintained in this repository; see [docs/CHANGELOG.md](docs/CHANGELOG.md) for the 1.5.7 changes.

**Which release zip do I download?** — manual downloads from the [v1.5.7 release](https://github.com/CodeW-Otis/JavOrganizer/releases/tag/v1.5.7):

| Your Jellyfin | File |
|---|---|
| 12.4.x | `JavOrganizer-124-v1.5.7.0.zip` |
| 12.3.x | `JavOrganizer-123-v1.5.7.0.zip` |
| 12.2.x | `JavOrganizer-122-v1.5.7.0.zip` |
| 12.1.x | `JavOrganizer-121-v1.5.7.0.zip` |
| 12.0.x | `JavOrganizer-120-v1.5.7.0.zip` |
| 10.11.x | `JavOrganizer-1011-v1.5.7.0.zip` |
| 10.10.x | `JavOrganizer-1010-v1.5.7.0.zip` |
| 10.9.x | `JavOrganizer-109-v1.5.7.0.zip` |
| 10.8.x | `JavOrganizer-108-v1.5.7.0.zip` |
| Anything later | the newest zip (forward-compatible) |

**Option B — Build the 1.5.7 release for both target lines from source:**

| Jellyfin line | Build flag | Target framework | Status |
|---|---|---|---|
| 10.8.x | `-p:JellyfinVersion=10.8` | `net6.0` | Compile-verified |
| 10.9+ including 12.x | `-p:JellyfinVersion=10.9` | `net8.0` | Compile-verified; live-verified on Jellyfin **12.4.0** (Windows) |

`scripts/build.ps1` and `scripts/build.sh` publish both lines plus nine per-Jellyfin-line `v1.5.7.0` zip bundles under `dist/` (zip + `.zip.sha256` release assets; local `.md5` / `.sha256` sidecars). The 1.5.7 assets are published on the repository's `v1.5.7` GitHub release and `manifest.json` source URLs point at them. Concrete build/deploy commands are in the collapsible section below; release steps are in [Release checklist](docs/DEVELOPMENT.md#release-checklist) and platform notes in [Development](docs/DEVELOPMENT.md).

<details>
<summary><strong>Other ways to install &amp; supported Jellyfin builds</strong></summary>

**Build and deploy this local checkout from source:**

Run these commands from the repository root:

```powershell
# Build the Jellyfin 10.9+ (net8.0) plugin
dotnet build src/Jellyfin.Plugin.JavOrganizer/Jellyfin.Plugin.JavOrganizer.csproj -c Release -p:JellyfinVersion=10.9 --nologo -warnaserror

# Run the offline verification suite (no Jellyfin or network required; ~30-36 s)
dotnet run --project tests/SmokeTest -c Release -p:TargetFramework=net8.0
```

Deploy the plugin into Jellyfin:

1. Stop Jellyfin.
2. Copy the required files from `src/Jellyfin.Plugin.JavOrganizer/bin/Release/net8.0/` (use `net6.0` when building with `-p:JellyfinVersion=10.8`) into your plugins folder:
   - `Jellyfin.Plugin.JavOrganizer.dll` — plugin
   - `HtmlAgilityPack.dll` — required dependency
   - `Jellyfin.Plugin.JavOrganizer.pdb` — optional debugging symbols
3. Start Jellyfin and confirm **JavOrganizer 1.5.7** is listed as **Active** under **Dashboard → Plugins**.
4. Open **Dashboard → Plugins → JavOrganizer**, choose your sources, and run **Scan Library Now** (startup auto-scan and the 6-hour scheduled scan also run automatically).

**Windows paths:** standard installer uses `C:\ProgramData\Jellyfin\Server\plugins\JavOrganizer\`; custom `--datadir` installs use `<datadir>\plugins\JavOrganizer\` (for example `%LOCALAPPDATA%\jellyfin\plugins\JavOrganizer\`). Linux/macOS equivalents and the full walkthrough are in [docs/QUICKSTART.md](docs/QUICKSTART.md).

> **What you get:** 22 metadata sources, merged cast/studio/genre/date/runtime metadata, SSRF-guarded artwork downloads, identity-safe performer photos, and flat `Actress - …` / `Actor - …` / `Genre - …` / `Studio - …` / `Year - …` Jellyfin collections — with honest bounded retries, negative caching and an offline 1,100-check regression suite.

</details>

<details>
<summary><strong>☁️ FlareSolverr install &amp; setup</strong></summary>

**FlareSolverr is mandatory for a complete JavOrganizer setup.** It is a separate program (not bundled with the plugin). JavLibrary is the always-on baseline, and JavDB, OneJAV and MissAV sit behind Cloudflare; without a configured solver those sites are skipped and metadata/collections will be incomplete. Follow the steps below before your first real scan.

### What you need

- **A FlareSolverr instance** — either the official Docker image (recommended on every OS, including macOS) or a standalone x64 binary managed by the plugin. The Docker image includes its own browser; a standalone binary needs Chrome/Chromium available in its environment.
- **Network reachability** from the Jellyfin server to FlareSolverr on port `8191` (or the port you publish). Keep FlareSolverr on localhost/LAN and never expose it to the public internet.
- **A few minutes** to configure the plugin, run the connection test, and confirm one scan.

### Step 1 — Start FlareSolverr

#### Option A — Docker (recommended; Windows, Linux, macOS, NAS)

1. Install and start Docker Desktop (Windows/macOS) or Docker Engine (Linux/NAS).
2. Pull and start the container in the background:

   ```bash
   docker run -d \
     --name flaresolverr \
     --restart unless-stopped \
     -p 8191:8191 \
     -e LOG_LEVEL=info \
     ghcr.io/flaresolverr/flaresolverr:latest
   ```

3. Confirm the container is running and the health endpoint answers:

   ```bash
   docker ps --filter name=flaresolverr
   curl http://localhost:8191/health
   ```

   PowerShell equivalent:

   ```powershell
   docker ps --filter name=flaresolverr
   Invoke-RestMethod http://localhost:8191/health
   ```

   An OK JSON response means the solver is ready. If `/health` returns `404`/`405`, the container is running but uses an older FlareSolverr build without that endpoint; the API can still work, but upgrading to the latest image is recommended.

4. **If Jellyfin also runs in Docker**, `localhost` inside the Jellyfin container is not the host. Publish port `8191` and use the host LAN IP (e.g. `http://192.168.1.10:8191`) or `http://host.docker.internal:8191` on Docker Desktop; make sure the firewall allows it from the Jellyfin container.
5. Keep the container running across reboots (`--restart unless-stopped`). To update later: `docker pull ghcr.io/flaresolverr/flaresolverr:latest`, remove the old container, and run the `docker run` command again.

#### Option B — Managed standalone binary (Windows / Linux)

The plugin can start and stop its own child process with Jellyfin. **Do not start the binary manually** in this mode, and do not run another instance on the same port.

- **Windows:**
  1. Download `flaresolverr_windows_x64.zip` from [FlareSolverr releases](https://github.com/FlareSolverr/FlareSolverr/releases).
  2. Extract it to a permanent folder, for example `%LOCALAPPDATA%\FlareSolverr\`.
  3. Ensure Chrome/Chromium is installed and available to the Windows account running Jellyfin.
  4. Keep the full path to the executable itself (e.g. `C:\Users\you\AppData\Local\FlareSolverr\flaresolverr.exe`) for Step 2.
- **Linux:**
  1. Download `flaresolverr_linux_x64.tar.gz` from the same releases page.
  2. Extract it to a permanent folder: `mkdir -p ~/flaresolverr && tar -xzf flaresolverr_linux_x64.tar.gz -C ~/flaresolverr`.
  3. Make the binary executable: `chmod +x ~/flaresolverr/flaresolverr`.
  4. Ensure Chrome/Chromium is installed for the Jellyfin service account.
  5. Use the full path to the binary itself (e.g. `/home/you/flaresolverr/flaresolverr`) in Step 2.
- **macOS:** FlareSolverr publishes no native macOS build. Use **Docker (Option A)**, or build it from source, `chmod +x` the resulting binary, and use that full path in managed mode.

#### Option C — Existing external instance

If FlareSolverr already runs on a NAS, another host or another container, just confirm `/health` answers from the Jellyfin server, then enter its URL in Step 2. In this mode the plugin only health-probes the instance; it never starts, stops or kills it.

### Step 2 — Configure JavOrganizer

1. Open **Dashboard → Plugins → JavOrganizer** (the **JavOrganizer** entry in the main menu opens the same settings page).
2. In the **FlareSolverr** section choose exactly one mode:

   | Mode | What to enter |
   |---|---|
   | **External instance** (Docker/NAS/another host) | **FlareSolverr URL** only: `http://host:8191` or `http://host:8191/v1` — both are accepted and normalized to one `/v1`. Leave the executable path empty. |
   | **Managed local process** | **Executable path** to the binary itself, not its folder (`…\flaresolverr.exe` or `…/flaresolverr`; execute permission is required on Linux/macOS). Leave the URL empty/optional. |

3. Click **Save**. In managed mode the plugin launches its own child as Jellyfin starts, records the child identity (PID, start time and executable path), and health-polls it in the background. On shutdown it stops only that verified child (on Windows it also uses a kill-on-close Job Object). In external mode it performs a bounded `/health` probe and leaves lifecycle management to you.
4. Click **Test FlareSolverr Connection**. The **FlareSolverr** panel should show a green/healthy badge and a success message. The test works in both modes.

### Step 3 — Verify a real scan

1. Confirm the library contains files with standard product codes (e.g. `SSIS-406.mp4`).
2. Run **Scan Library Now** on the plugin settings page.
3. In the Jellyfin log or plugin status board, look for FlareSolverr-granted access, for example:

   ```text
   "JavLibrary": FlareSolverr fetched '…' and granted direct access
   ```

   A successful scan should fill metadata/cast from the Cloudflare-protected sources; if only local/other sources populate, recheck Steps 1–2 and the troubleshooting table below.

### Troubleshooting

| Symptom | Fix |
|---|---|
| Health badge red, `connection refused` | The container/binary is not running, the host or port is wrong, or Jellyfin is in a container using `localhost` to reach the host. Use the host LAN IP / `host.docker.internal`; verify `curl http://HOST:8191/health` from the Jellyfin machine/container. |
| Managed process exits immediately | The path must point at the executable itself, not the folder. On Linux/macOS run `chmod +x`; ensure Chrome/Chromium is installed; run the binary once manually to see its startup error; verify the Jellyfin service account can read and execute it. |
| Port already in use (`8191`) | Stop any manually started `flaresolverr`/old container, or publish Docker on another port (`-p 8192:8191`) and use `http://host:8192` as the URL. |
| Health test returns `404`/`405` | Older FlareSolverr build without `/health`. The API still works and the badge may show reachable; upgrade the image/binary if possible. |
| Sites are still challenged or return no results | The challenge could not be solved (IP reputation, rate limiting or missing Chrome). Check FlareSolverr's own log, retry later, and lower parallel scrapes in JavOrganizer. |
| FlareSolverr missing after a crash | Restart Jellyfin. Managed mode reaps only its own verified stale child; it never kills processes by name or touches unrelated `chromedriver`/`flaresolverr` processes. |
| Changed a setting and it did not take effect | Save the page, click **Test FlareSolverr Connection**, then restart Jellyfin if you switched between external and managed mode. |

Full lifecycle details, health behavior and additional troubleshooting: [docs/FLARESOLVERR.md](docs/FLARESOLVERR.md).

</details>

<p align="center">
  <img src="docs/assets/readme-tour.gif" alt="Frame-by-frame JavOrganizer tour: builds succeed with 0 warnings and 0 errors, 1,100 offline checks pass, 22 sources merge metadata, and flat owned collections are organized." width="720" />
</p>

---

<a id="why"></a>

## ✨ Why JavOrganizer

JavOrganizer identifies Japanese adult videos by a product code in the file name or item name (e.g. `SSIS-406.mp4` or `[IPX-177] Title.mp4`), queries multiple enabled sources, merges the metadata, and maintains a clean, owned collection structure in Jellyfin.

| Capability | What it does |
|---|---|
| 🌐 **22 scraping sources** | JavLibrary, JavDB, JavBus, MissAV (+ mirror), OneJAV, FANZA digital/DVD, JavLand, 123AV, SEXTB, six WordPress catalog sites, jav.guru, MGStage, JavTrailers, AvDanYuWiki and optional StashDB — each toggleable, with priority-based slot filling. |
| 🧬 **Merged metadata** | Prefers English/Latin-script titles, separates actresses and male actors using gender-aware sites, and fills studio, genre, release date, runtime and label gaps from whichever enabled source has the data. |
| 🖼️ **Guarded artwork** | Covers and backdrops are offered to Jellyfin from public CDNs through an SSRF-guarded image client: DNS/connect validation, every redirect re-validated (max 5), one 60-second deadline, and no persistence of blocked URLs. |
| 👤 **Identity-safe performer photos** | Per-record `(name, star ID, photo)` observations prevent namesake performers with different identities from sharing a photo. Conflicted or ambiguous names fall back to cover/no photo instead of guessing. |
| 📚 **Flat, owned collections** | `Actress - {name}`, `Actor - {name}`, `Genre - {name}`, `Studio - {name}`, `Year - {year}` plus Most Viewed, Most Liked, All Videos and Newest Releases. Only JavOrganizer-owned BoxSets are updated or retired. |
| 💾 **Honest cache & retries** | 30-day successful cache, 7-day negative cache (`0` truly disables it), bounded thin/language/cast retries, atomic writes, shared-delete readers, per-code locks and daily cleanup including stale crash-leftover temp files. |
| 🔄 **Reliable scanning** | Startup auto-scan (~30 s delay), 6-hour scheduled scan that awaits the pass with real progress and cancellation, manual Scan / Deep Re-scrape / Cancel, per-code dedupe and deep purge once per code. |
| ☁️ **FlareSolverr ownership &amp; required setup** | **Mandatory** for the baseline/Cloudflare-protected sources. External mode only health-probes; managed mode starts **its own child**, records PID/start time/path, health-polls in the background, and stops only that verified child (Windows Job Object on close). Never kills by process name. |
| 🧪 **Deterministic verification** | Offline suite of **1,100 checks** (0 failed) including golden fixtures for JavDB, JavLibrary and JavTrailers; builds with `-warnaserror` on Jellyfin 10.8 and 10.9+ targets; live-verified on Jellyfin 12.4.0. |

---

<a id="how-it-works"></a>

## 🧭 How it works

```text
Jellyfin video / item name
        │
        ▼
JavCodeParser.ExtractCode ──► product code (e.g. ABP-123)
        │
        ▼
JavMetadataProvider
   ├─ fresh successful cache? ──► serve it (TTL default 720 h / 30 days; 0 = no expiry)
   ├─ bounded retry gates? ─────► thin (max 3 after 6 h grace) · language (max 3, JavLibrary reached) · cast (max 2)
   ├─ fresh negative marker? ───► skip without contacting sites (default 7 days; 0 disables negative caching)
   ├─ JavScraperFactory ────────► enabled sources by priority, capped by "Sites per video"
   │      └─ 22 scrapers: JavLibrary · JavDB · JavBus · MissAV family · catalog sites · StashDB
   └─ merge + atomic cache write (per-code lock, unique temp + replace)
        │
        ├─► JavMetadataProvider  → Title / Overview / Date / Runtime / Studio / Genres / Cast
        ├─► JavImageProvider      → cover/backdrop URLs fetched via guarded GetImageResponse
        └─► JavPersonImageProvider → identity-safe cached performer photos

JavCollectionsTask (daily or Scheduled Tasks)
   ├─ flat prefixed BoxSets with ownership markers (JavOrganizer=collections-v1 + category)
   ├─ per-performer photos or own-title cover fallback; person-owned image copies
   └─ retires owned legacy walls / colon names / Series-Tag collections; never deletes unowned collections
```

Deep dive: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

---

<a id="sources"></a>

## 🌐 The 22 sources

Sources are queried in ascending priority order; **Sites per video** (default 8) caps how many are asked per code. **JavLibrary** is always the baseline (no toggle); every other source has a switch. StashDB requires an API key.

| Group | Sources |
|---|---|
| **Primary / hand-written** | JavLibrary (10) · JavDB (20) · JavBus (30) · MissAV (40) · MissAV mirror (41) |
| **Catalog** | OneJAV (50) · FANZA digital (60) · FANZA DVD (61) · JavLand (70) · 123AV (75) · SEXTB (80) · jav.guru (85) · SupJav / JavGG / JavSeen / JavMix / JavQuick / JavTube (90) · MGStage (150) |
| **Specialist** | StashDB (45, API key) · JavTrailers (50) · AvDanYuWiki (65) |

Full field/priority table and rate-limiting behavior: [docs/SOURCES.md](docs/SOURCES.md).

---

<a id="collections"></a>

## 📚 Collections at a glance

All collections are **flat, prefixed BoxSets** in Jellyfin's **Collections** library — no nested gender/studio walls or cards. They are rebuilt by **Update JavOrganizer Collections** (daily at ~04:30 local; run manually from **Dashboard → Scheduled Tasks** — there is no collections button on the settings page).

| Collection | Holds |
|---|---|
| `Actress - {name}` / `Actor - {name}` | Videos crediting that performer (min titles default 2). Poster: safe identity-matched photo, else an own-title cover. |
| `Genre - {name}` / `Studio - {name}` / `Year - {year}` | Grouped videos (optional — default **off**). No dedicated poster is generated for grouped collections. |
| `Most Viewed (JavOrganizer)` / `Most Liked (JavOrganizer)` | Top 100 by plays / likes across Jellyfin users. |
| `All Videos (JavOrganizer)` / `Newest Releases (JavOrganizer)` | All scraped videos / the 100 newest release dates. |

The task inserts links newest-first for performer collections and selects system collections by score/recency, but does **not** set `BoxSet.DisplayOrder`: Jellyfin's own sort (default release date ascending) applies inside collections. Use Jellyfin's **Sort by** controls for display order.

**Series and Tag collections are retired features.** The settings page offers no toggles for them; old config values `BuildSeriesCollections`/`BuildTagCollections` still load but are ignored and read `false`. Owned legacy `Series - …`/`Tag - …` collections are retired on rebuild; unowned look-alikes — including older unmarked plugin-era Tag collections — are kept and warned about, so remove unwanted ones manually.

Ownership, adoption rules, photo identity behavior and upgrade notes: [docs/COLLECTIONS.md](docs/COLLECTIONS.md).

---

<a id="settings"></a>

## ⚙️ Essential settings

Open **Dashboard → Plugins → JavOrganizer**. Full reference: [docs/CONFIGURATION.md](docs/CONFIGURATION.md).

| Setting | Default | Notes |
|---|---|---|
| Auto-scan on server start | On | Waits ~30 s after boot; delay is cancelled on shutdown |
| Language | `en` | `en` / `ja` / `zh` / `tw`; English prefers Latin-script titles |
| Sites | On | JavLibrary always on (no toggle); StashDB also needs endpoint + API key |
| Sites per video | 8 (1–20) | Enabled sources queried per code; slots pass to the next source on ban/failure |
| Parallel scrapes | 4 (1–32) | Normalized-code groups processed concurrently |
| Request spacing | 500 ms | Per-source pause between page fetches (minimum 250 ms enforced) |
| Successful-scrape cache | 720 h (30 days) | `0` = records do not expire on their own |
| Not-found cache | 168 h (7 days) | `0` **disables negative caching** |
| Build collections | On | Master switch for the collections task |
| Also by studio / genre / year | **Off** | Optional flat grouped collections |
| All Videos and Newest Releases collections | On | Library-wide collections |
| Performer collections per actress / per male actor | On | `Actress - …` / `Actor - …` flat collections |
| Min videos per person | 2 | Minimum titles for performer, genre, studio and year collections |
| FlareSolverr URL / Executable path | empty | **Mandatory** — external URL and/or managed child binary (see [FlareSolverr](docs/FLARESOLVERR.md)) |

> [!WARNING]
> **Image downloads & proxies:** the guarded image client uses `UseProxy=false` so validation sees the real destination. If your Jellyfin server can only reach the internet through a **mandatory outbound HTTP proxy**, plugin image downloads will fail (metadata page scraping through the separate client still works). Configure direct outbound access or expect missing images.

---

<a id="security"></a>

## 🛡️ Reliability & security highlights

- **SSRF-guarded image pipeline:** rejects loopback, private, link-local/cloud-metadata, CGNAT, documentation/benchmark, multicast, ULA/site-local, unspecified, IPv4-mapped and NAT64/Teredo/6to4 targets before any request; every resolved address must be public; redirects are followed manually (max 5) with re-validation per hop; 60 s whole-chain deadline; the guarded client connects only to validated public IPs.
- **FlareSolverr safety:** the plugin records and verifies its own child (PID, start time, executable name and path), reaps/stops only that verified child, discards stale records, and never kills by name. External instances are never started, stopped or killed.
- **Cache integrity:** atomic unique-temp + replace writes under per-code locks; readers open with shared-delete access; sweeps and expiry cleanup re-check under lock; corrupt entries are treated as absent; `FindByVideoId` repairs stale index mappings on the slow path.
- **Person image lifetime:** images are copied atomically into the Person's own metadata folder (`images/`, or plugin data `person-images/<id>/`) so retiring a collection no longer breaks the Person's photo. Person updates are fully async; a `.source` URL sidecar detects portrait URL changes (legacy images refresh once; same-URL byte rotation is not detected).
- **Bounded work:** thin/title-only records retry at most 3 times after a 6 h grace; language retries at most 3 (only counting when JavLibrary answered); cast repair at most 2. Exhausted items are served from cache and normal scans stop requeueing them until TTL expiry or a deep pass.
- **Operational honesty:** scheduled scans await the pass, report real progress, honour cancellation and fail on unexpected errors; throwing progress observers no longer break or mask a scan; collections failures fail the scheduled task instead of being swallowed.

More: [docs/IMAGES_AND_SECURITY.md](docs/IMAGES_AND_SECURITY.md) · [docs/CACHE.md](docs/CACHE.md) · [docs/FLARESOLVERR.md](docs/FLARESOLVERR.md).

---

<a id="verified"></a>

## ✅ Verified in production

Live verification was recorded on a Windows **Jellyfin 12.4.0** server against this source tree before the version bump (**1.5.6.0** assembly, source-identical to the **1.5.7** release build):

- **Plugin lifecycle:** plugin loaded **Active**; settings page returned HTTP 200; the managed FlareSolverr child was healthy; **0 API-compatibility warnings, 0 JavOrganizer errors** after deployment (only the expected stale-child-record warning at boot).
- **Library & scan:** the startup auto-scan completed with **0 items needing JavOrganizer metadata**.
- **Collections:** owned flat collections rebuilt with stable results on an immediate second rebuild; a scheduled run completed with **0 failures**.
- **Cache:** atomic-write and stale-temp checks remained clean (**0** temp/`~RF` artifacts).
- **Offline checks & release build:** **1,100 passed / 0 failed**, identical across repeated runs. The `1.5.7` release builds for Jellyfin 10.9 (`net8.0`) and 10.8 (`net6.0`) succeed with **0 warnings / 0 errors** (`-warnaserror`), and nine release zips are generated under `dist/`.

**Scope & known limits**

- Runtime-tested only on Jellyfin **12.4.0** (Windows); the 10.8 and 10.9+ builds are compile-verified with `-warnaserror`.
- The Jellyfin 12.4 batch user-data path, cooperative stale-language retirement and person-owned image copy/rotation are covered by offline/reflection tests but have not yet been exercised by real scheduled activity.
- Stale-temp cleanup excludes Jellyfin metadata and person-images temp leftovers; a mandatory outbound HTTP proxy blocks plugin image downloads (see the warning under [Essential settings](#settings)).

Full verification notes and test commands: [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

---

<a id="quick-troubleshooting"></a>

## 🩺 Quick troubleshooting

| Symptom | First thing to check |
|---|---|
| Plugin is not listed as **Active** after copying files | Copy the plugin DLL and required `HtmlAgilityPack.dll` (`.pdb` optional) into `plugins/JavOrganizer/`, restart Jellyfin, and confirm the version under **Dashboard → Plugins**. |
| Scan finishes quickly but nothing gets metadata | Check the product code in the file name (`ABC-123` pattern), confirm the source is enabled, and check whether the site needs FlareSolverr. See [Configuration](docs/CONFIGURATION.md) and [Troubleshooting](docs/TROUBLESHOOTING.md). |
| Covers or backdrops are missing | Confirm Jellyfin has direct outbound internet access; mandatory outbound HTTP proxies block the guarded image client (`UseProxy=false`). See [Images & Security](docs/IMAGES_AND_SECURITY.md). |
| Collections are missing or outdated | Run **Update JavOrganizer Collections** from **Dashboard → Scheduled Tasks**, confirm **Build collections** is enabled, and remember grouped Studio/Genre/Year collections are off by default. See [Collections](docs/COLLECTIONS.md). |
| Cloudflare-protected sources (JavLibrary, JavDB, OneJAV, MissAV) return no results or are skipped | Configure the mandatory FlareSolverr companion as above; without it those sites are unavailable. See [FlareSolverr](docs/FLARESOLVERR.md). |

More fixes: [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md).

---

<a id="documentation"></a>

## 📖 Documentation

| Guide | When to read it |
|---|---|
| **[Quick Start](docs/QUICKSTART.md)** | Install, create the library, set up FlareSolverr, run your first scan |
| **[Configuration](docs/CONFIGURATION.md)** | Every setting, scanning modes, filename conventions and library setup |
| **[Sources](docs/SOURCES.md)** | The 22 sources, priorities, rate limiting and anti-ban behavior |
| **[FlareSolverr](docs/FLARESOLVERR.md)** | External vs managed setup, lifecycle and troubleshooting |
| **[Collections](docs/COLLECTIONS.md)** | Flat collection names, ownership, Series/Tag retirement, sorting and photo identity |
| **[Cache](docs/CACHE.md)** | Cache/negative-cache semantics, retry budgets and daily cleanup |
| **[Images & Security](docs/IMAGES_AND_SECURITY.md)** | Guarded cover/backdrop downloads, performer photos, `.source` rotation and proxy limits |
| **[Architecture](docs/ARCHITECTURE.md)** | End-to-end pipeline and retry/cache flow |
| **[Troubleshooting](docs/TROUBLESHOOTING.md)** | Missing metadata, wrong titles, absent collections, failed tasks and images |
| **[Development](docs/DEVELOPMENT.md)** | Build/test commands, project layout, platform support, compatibility and verification |
| **[Changelog](docs/CHANGELOG.md)** | 1.5.7 release notes, upgrade notes and archived upstream history |

[**Contributing**](CONTRIBUTING.md) · [**Security policy**](SECURITY.md) · [**Code of conduct**](CODE_OF_CONDUCT.md) · [**License (MIT)**](LICENSE)

---

<a id="project-layout"></a>

## 🗂️ Project layout

```text
JavOrganizer/
├── README.md                     # this landing page
├── LICENSE / SECURITY.md / CONTRIBUTING.md / CODE_OF_CONDUCT.md
├── manifest.json                 # upstream-compatible release manifest
├── src/
│   └── Jellyfin.Plugin.JavOrganizer/
│       ├── Jellyfin.Plugin.JavOrganizer.csproj
│       ├── *.cs                  # plugin, scrapers, cache, images, scans, collections
│       └── Configuration/configPage.html
├── tests/
│   └── SmokeTest/                # offline regression suite (1,100 checks) + Fixtures/
├── tools/
│   └── LiveScrape/               # optional manual live-network harness
├── scripts/
│   ├── build.ps1                 # Windows publish + per-line release zips
│   └── build.sh                  # macOS/Linux build twin
├── docs/                         # user, operator and developer guides + assets/
└── .github/workflows/build.yml   # CI build, compatibility matrix and offline tests
```

---

<a id="changelog"></a>

## 📋 Local changelog snapshot

The detailed 1.5.7 changelog, upgrade notes and archived upstream history live in [docs/CHANGELOG.md](docs/CHANGELOG.md). Highlights of the **1.5.7** release:

- **FlareSolverr ownership & URL-scoped solves:** verified own-child lifecycle, background health polling, no by-name kills; shared solves no longer hand one URL's page to another URL's waiter.
- **Collections:** ownership markers, unique-template adoption only, owned-only retirement and restoration, failure reporting, Series/Tag retirement, legacy wall/colon cleanup.
- **Cache & scans:** negative-cache fixes (`0` disables), bounded thin/language/cast retries, atomic writes/locks/index hygiene, per-code dedupe, scheduled-scan awaiting, real progress, cancellation and auto-scan stop safety.
- **Images & performers:** SSRF guard, async person-owned image copies, `.source` portrait rotation markers, provenance-aware namesake-safe photos.
- **Hygiene:** `Random.Shared` jitter, cooperative stale-language scraper retirement, one-time `JavApiCompat` warnings + exception unwrapping, Jellyfin 12.4 batch user data with exact fallback, stale index repair, progress observer hardening, deterministic 1,100-check suite with golden fixtures and age-guarded stale-temp cleanup.

**Upgrade notes in brief:** legacy collection images refresh once after upgrade; mandatory outbound proxies block plugin image downloads (`UseProxy=false`); owned legacy Series/Tag collections are retired while unmarked older Tag collections are kept with a warning; stricter namesake photo matching may replace some photos with covers; legacy retry/negative markers keep their existing TTL until deep-scanned or expired; release zips are published on the `v1.5.7` GitHub release and mirrored under `dist/` after a local build.

---

<a id="support"></a>

## 🤝 Support & contributing

- **Bugs / ideas:** open an issue on the [upstream repository](https://github.com/CodeW-Otis/JavOrganizer/issues) for upstream behavior, or keep local changes in this repository. Include logs, plugin version, Jellyfin version and the failing product code (never include API keys or cookies).
- **Contributing:** read [CONTRIBUTING.md](CONTRIBUTING.md) and run `dotnet run --project tests/SmokeTest -c Release -p:TargetFramework=net8.0` plus both target builds before proposing changes.
- **Security:** report vulnerabilities privately as described in [SECURITY.md](SECURITY.md).

## 📄 License

MIT — see [LICENSE](LICENSE). Upstream JavOrganizer by [CodeW-Otis](https://github.com/CodeW-Otis/JavOrganizer); this 1.5.7 fork preserves the upstream license and history.

<div align="center">

---

[⬆ Back to top](#javorganizer) · [Upstream issues](https://github.com/CodeW-Otis/JavOrganizer/issues) · [Upstream repository](https://github.com/CodeW-Otis/JavOrganizer)

<sub>JavOrganizer is an unofficial metadata scraper for Jellyfin. Not affiliated with Jellyfin or any scraped site. Scrape responsibly and respect each site's terms.</sub>

<sub>Made with ❤️ for the Jellyfin community · MIT licensed</sub>

</div>
