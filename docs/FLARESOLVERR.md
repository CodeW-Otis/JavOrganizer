[← Back to README](../README.md)

## ☁️ Setting up FlareSolverr

> **Note:** **FlareSolverr is mandatory for a complete JavOrganizer setup.** It is a separate program and is **not** bundled with the plugin. JavLibrary (the always-on baseline) and JavDB, OneJAV and MissAV sit behind Cloudflare; without a configured solver those sites are skipped and metadata/collections will be incomplete.

### What it is

FlareSolverr runs a headless browser, solves the Cloudflare challenge once, and returns the clearance cookie. The plugin reuses that cookie for later requests. You can either run FlareSolverr yourself (Docker, NAS, another machine) and point the plugin at it, or let the plugin start and stop a local executable alongside Jellyfin.

### Step 1 — Get FlareSolverr

**Windows (standalone):**

1. Download `flaresolverr_windows_x64.zip` from the [FlareSolverr releases page](https://github.com/FlareSolverr/FlareSolverr/releases).
2. Extract it somewhere permanent (e.g. `%LOCALAPPDATA%\FlareSolverr\`).
3. **Don't start it.** The plugin can manage it (Step 2).

**Linux (standalone):**

1. Download `flaresolverr_linux_x64.tar.gz` from the same releases page.
2. Extract it (e.g. `tar -xzf flaresolverr_linux_x64.tar.gz -C ~/flaresolverr`).
3. Make it executable: `chmod +x ~/flaresolverr/flaresolverr`.
4. **Don't start it.** The plugin can manage it (Step 2).

**macOS:**

FlareSolverr publishes no native macOS build. Use **Docker** (recommended), or build it from source, `chmod +x` the resulting binary, and let the plugin manage that binary.

**Docker (any OS):**

```bash
docker run -d \
  --name flaresolverr \
  -p 8191:8191 \
  -e LOG_LEVEL=info \
  --restart unless-stopped \
  ghcr.io/flaresolverr/flaresolverr:latest
```

> [!TIP]
> If Jellyfin itself runs in a container, `localhost` inside that container is not your host. Publish port 8191 and use the host's LAN IP (or `host.docker.internal` on Docker Desktop) as the plugin's **FlareSolverr URL**.

### Step 2 — Configure the plugin

Open **Dashboard → Plugins → JavOrganizer** and use the **FlareSolverr** section:

| Field | What to enter |
|---|---|
| **FlareSolverr URL** | `http://localhost:8191` or `http://localhost:8191/v1` — both are accepted; the plugin normalizes the value to exactly one `/v1`. Use the host IP when FlareSolverr runs on another machine or in Docker. **Leave empty and set only the executable path** to use the plugin-managed local instance on port 8191. |
| **FlareSolverr Executable Path** | Optional, any OS. Full path to the binary the plugin should start and stop with the server — `…\flaresolverr.exe` on Windows, `…/flaresolverr` on Linux/macOS (execute bit required). Leave empty when using Docker or a remote instance. An empty URL plus a valid path implies `http://localhost:8191/v1`. |

**Choose one mode:**

- **Managed local process** — set the executable path (URL optional). The plugin starts its own child immediately (launch does not block server startup) and polls `/health` in the background, logging healthy / not healthy once. It records the child identity (`flaresolverr-child.json`: PID, start time, executable path); on shutdown or a later startup it stops/reaps only that verified owned child (PID, start time, name and path must match). On Windows the owned child is also bound to a kill-on-close Job Object. External or unknown `flaresolverr.exe` processes are never killed by name.
- **External instance** — set only the URL (Docker, NAS, another host). At startup the plugin performs a bounded `/health` probe and logs whether it answered; it never starts, stops or kills that instance.

Save the page. The **FlareSolverr** panel shows a live health badge (green = healthy) and a **Test FlareSolverr Connection** button. The test works for both modes. A `404`/`405` on `/health` only means that FlareSolverr build has no health route — the solver itself still works.

### Step 3 — Verify

Click **Test FlareSolverr Connection** and confirm the success message. During a scan, the plugin log shows lines such as:

```text
"JavLibrary": FlareSolverr fetched '…' and granted direct access
```

**Troubleshooting**

| Symptom | Fix |
|---|---|
| Health badge red, `connection refused` | Wrong host/port, container not running, or Docker networking — use the host IP / `host.docker.internal`, not `localhost`, from inside a Jellyfin container. |
| Managed process exits immediately | The path must point at the binary itself, not the folder. On Linux/macOS run `chmod +x` and start it once manually to see the error; FlareSolverr needs a Chrome/Chromium installation. |
| Health test returns `404` | Old FlareSolverr build without `/health`. The API still works; the badge may report it as reachable rather than healthy. |
| Sites still blocked | The challenge could not be solved (IP reputation, rate limiting). Check FlareSolverr's own log; retry later or lower parallel scrapes. |
| FlareSolverr missing after a crash | Restart Jellyfin. On Windows the owned child is tied to the Job Object. The plugin never kills processes by name and never cleans up unrelated `chromedriver` processes; a stale ownership record is discarded with a warning. If you run FlareSolverr externally, manage that instance yourself. |

## ☁️ FlareSolverr lifecycle (auto start/stop)

Managed mode is ownership-based, not name-based:

- On startup the plugin reads its child-state record and only stops the previously recorded process if it is still the same process (matching PID, start time, executable name and path). A dead, stale or mismatched record is logged and discarded; unrelated processes are never touched.
- When configured for managed mode, the plugin launches its own child and writes the ownership record atomically. Launch returns immediately; a background poll checks `/health` and logs healthy / not healthy / failed once without blocking the server.
- On shutdown/stop it cancels the health poll, stops only its own verified child, disposes the job object and deletes the record. On Windows the owned child is placed in a kill-on-close Job Object so it does not survive Jellyfin.
- External mode only health-probes the configured URL (bounded probe at startup); the plugin never starts, stops or kills that instance. Unknown `flaresolverr.exe` processes (including other installations or manually started solvers) are never managed.
