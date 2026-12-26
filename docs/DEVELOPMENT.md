[← Back to README](../README.md)

## 🔨 Building from source and running tests

Requirements: .NET SDK able to target `net8.0` (the project builds `net6.0` for Jellyfin 10.8 and `net8.0` for 10.9+ from the same sources).

```powershell
# Build both supported target lines with warnings as errors
dotnet build src/Jellyfin.Plugin.JavOrganizer/Jellyfin.Plugin.JavOrganizer.csproj -c Release -p:JellyfinVersion=10.9 --nologo -warnaserror
dotnet build src/Jellyfin.Plugin.JavOrganizer/Jellyfin.Plugin.JavOrganizer.csproj -c Release -p:JellyfinVersion=10.8 --nologo -warnaserror

# Offline smoke suite (no real Jellyfin or network needed; ~30-36 s)
dotnet run --project tests\SmokeTest -c Release -p:TargetFramework=net8.0
```

The offline suite currently runs **1,100 checks**, deterministically on every run (the browser-profile validation covers all eight profiles in one fixed check); all must pass with exit code 0. Scraper golden fixtures are synthetic, sanitized HTML pages under `tests/SmokeTest/Fixtures/` copied next to the test binary; they pin the JavDB, JavLibrary and JavTrailers request paths, candidate walk, selectors and wrong-code rejection through the real scraper entrypoints, with a handler that refuses unmatched URLs so no real network is used. The built plugin for local deployment is `src/Jellyfin.Plugin.JavOrganizer/bin/Release/net8.0/Jellyfin.Plugin.JavOrganizer.dll` plus its required dependency `HtmlAgilityPack.dll` and `.pdb` (use the `net6.0` output for Jellyfin 10.8); copy those files into Jellyfin's `plugins/JavOrganizer/` folder and restart Jellyfin. Do not copy the whole output folder over another plugin's files unless you know the dependency layout.

`scripts/build.ps1` (Windows) and `scripts/build.sh` (Linux/macOS) produce publish folders under `dist/` for the two build configurations and nine per-Jellyfin-line **v1.5.7.0** release zips (`.meta`, local `.md5`/`.sha256` sidecars; release assets ship zip + `.zip.sha256`). The scripts read the version from the project file (`<Version>1.5.7</Version>` → `1.5.7.0`), so version bumps have one source of truth. The 1.5.7 assets are published on the `CodeW-Otis/JavOrganizer` `v1.5.7` GitHub release and referenced by `manifest.json`.

## 🗂️ Project layout

```text
JavOrganizer/
├── README.md                     # project landing page
├── LICENSE / SECURITY.md / CONTRIBUTING.md / CODE_OF_CONDUCT.md
├── manifest.json                 # upstream-compatible release manifest
├── src/
│   └── Jellyfin.Plugin.JavOrganizer/
│       ├── Jellyfin.Plugin.JavOrganizer.csproj
│       ├── *.cs                  # plugin, scraper, cache, image, scan & collection code
│       └── Configuration/
│           └── configPage.html   # embedded settings/status page
├── tests/
│   └── SmokeTest/
│       ├── JavOrganizerSmokeTest.csproj
│       ├── Program.cs            # offline regression suite (1,100 checks)
│       └── Fixtures/             # synthetic golden HTML pages
├── tools/
│   └── LiveScrape/               # manual live-network smoke harness
├── scripts/
│   ├── build.ps1                 # Windows build/publish + per-line release zips
│   └── build.sh                  # macOS/Linux build twin
├── docs/
│   ├── QUICKSTART.md
│   ├── CONFIGURATION.md
│   ├── SOURCES.md
│   ├── FLARESOLVERR.md
│   ├── COLLECTIONS.md
│   ├── CACHE.md
│   ├── IMAGES_AND_SECURITY.md
│   ├── ARCHITECTURE.md
│   ├── TROUBLESHOOTING.md
│   ├── DEVELOPMENT.md            # this guide
│   ├── CHANGELOG.md
│   └── assets/logo.png
└── .github/workflows/build.yml   # CI build / compatibility / offline tests
```

| Path | Role |
|---|---|
| `src/Jellyfin.Plugin.JavOrganizer/` | Runtime plugin project (SDK-style, `net6.0` for Jellyfin 10.8 / `net8.0` for 10.9+) |
| `tests/SmokeTest/` | Offline verification suite compiled against the real plugin sources |
| `tools/LiveScrape/` | Optional manual harness that contacts live sites |
| `scripts/` | Release build/publish scripts for Windows and POSIX shells |
| `docs/` | Detailed user, operator and developer documentation |

## 💻 Platform support

| Platform | Role | Support |
|---|---|---|
| **Windows** | Jellyfin server | Supported and live-verified with Jellyfin 12.4.0. Managed FlareSolverr child plus kill-on-close Job Object. |
| **Linux** | Jellyfin server | Supported (net6/net8 builds); managed mode starts and stops only the verified child process the plugin itself recorded. Docker deployments usually use an external FlareSolverr URL. |
| **macOS** | Jellyfin server | Supported (net6/net8 builds); managed mode starts and stops only the plugin's verified owned child. FlareSolverr itself has no native macOS build; use Docker or a self-built binary. |
| **iOS / iPadOS / Android** | Jellyfin client | The settings page is plain web UI and renders in the Jellyfin app's web view/mobile browser. The server does not run on these devices. |

The build scripts produce two platform-neutral build configurations: `net6.0` for Jellyfin 10.8 and `net8.0` for Jellyfin 10.9 and later (12.x is built from the 10.9 configuration). This round runtime-verified only Jellyfin 12.4.0 on Windows; 10.8 and 10.9/12.x builds are compile-verified with 0 warnings/0 errors. The settings page uses native HTML controls plus `-webkit-` fallbacks and supports light/dark themes.

## 📦 Release checklist

1. Bump `<Version>` in `src/Jellyfin.Plugin.JavOrganizer/Jellyfin.Plugin.JavOrganizer.csproj` (currently `1.5.7`; build/test scripts derive `1.5.7.0` from it).
2. Run both builds (`10.8` and `10.9` with `-warnaserror`) and `dotnet run --project tests/SmokeTest -c Release -p:TargetFramework=net8.0`.
3. Build release zips: `./scripts/build.ps1` (Windows) or `bash scripts/build.sh` (macOS/Linux); output goes to `dist/`.
4. Upload every `dist/JavOrganizer-*-v1.5.7.0.zip` plus its `.zip.sha256` sidecar to the matching GitHub release (`CodeW-Otis/JavOrganizer`, tag `v1.5.7` for this release). Keep `.md5` locally for the manifest checksum.
5. Confirm every newest-version `sourceUrl` in `manifest.json` uses repository `CodeW-Otis/JavOrganizer` and tag `v1.5.7`, verify each MD5 matches its uploaded zip, and commit the manifest.
6. Deploy the built DLL + `HtmlAgilityPack.dll` (+ optional PDB) to a test Jellyfin, verify plugin Active, settings, scan and collections, then publish the release notes/tag.

The `dist/` directory and generated zips are gitignored; do not commit binaries. Local `manifest.json` checksums correspond to the locally built 1.5.7 zips.

## 🔗 Compatibility notes

- **Build targets:** `net6.0` for Jellyfin 10.8 and `net8.0` for Jellyfin 10.9 and later (the 10.9+ build also runs on newer 12.x lines via runtime compatibility). Both compile with 0 warnings/0 errors under `-warnaserror`.
- **Runtime verification this round:** Jellyfin **12.4.0** on Windows only (plugin load, settings page, FlareSolverr managed child, auto-scan, scheduled scan, collections rebuild/retention). Jellyfin 10.8/10.9 and other 12.x lines are compile-verified only; run them in your environment before relying on them.
- **Jellyfin API differences:** `JavApiCompat` centralizes reflection/compat fallbacks for plugin registration and scheduled triggers; it is not a substitute for runtime testing on untested server lines.
- **Jellyfin 12.4 collection changes:** only `JavOrganizer`-owned collections are changed or retired; the task recreates a missing Collections virtual library through Jellyfin's collection manager and reports failures.
- **No upstream synchronization:** this checkout preserves local features and does not pull, reset or replace files from upstream. `manifest.json` describes the local **1.5.7** release; upstream release metadata/manifests describe upstream 1.5.6 and do not contain these local changes.

## ✅ Verified on a live server

Live verification was recorded on a real Windows Jellyfin **12.4.0** server with the pre-release **JavOrganizer 1.5.6.0** assembly (source-identical to the 1.5.7 release build):

- Plugin loaded **Active**; the settings page returned HTTP 200 and exposed no retired Series/Tag controls; plugin data resolved under the plugin data root.
- The managed FlareSolverr child started, recorded and health-checked correctly; stale/dead records were logged and discarded safely without touching external processes.
- Startup auto-scan completed after the boot delay with **0 items needing JavOrganizer metadata**.
- Owned flat collections rebuilt cleanly; an immediate second rebuild was stable; a scheduled run completed with **0 failures**; an owned Collections virtual library was restored while unowned collections were left untouched.
- Cache, atomic-write and stale-temp checks remained clean (0 temp artifacts).
- Offline smoke suite: **1,100 checks passed, 0 failed**, identical across repeated runs; 1.5.7 builds for Jellyfin 10.9 (`net8.0`) and 10.8 (`net6.0`) succeed with **0 warnings / 0 errors**; nine release zips generated under `dist/`.
