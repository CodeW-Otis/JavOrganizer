using System.Diagnostics;
using System.Text.Json;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Keeps a FlareSolverr instance running exactly as long as the Jellyfin
/// server does. It launches the configured FlareSolverr executable when the
/// server starts (if an executable path is configured), watches for its HTTP
/// endpoint to become healthy in the background, and kills only the child it
/// launched when the server stops.
/// </summary>
/// <remarks>
/// <para>
/// When no executable is configured the service is inert: the plugin then
/// uses whatever FlareSolverr the user runs themselves (or none).
/// </para>
/// <para>
/// Ownership: after a child is launched, its PID, start time and executable
/// path are recorded in <see cref="FlareSolverrChildState.FileName"/> inside
/// the plugin data folder. On the next start that record is the only thing
/// that can authorize stopping a leftover child, and only while the running
/// process still matches every recorded attribute. Processes are never
/// enumerated or killed by name, so a user-managed or shared FlareSolverr
/// (or another Jellyfin's child) is never touched.
/// </para>
/// </remarks>
public sealed class FlareSolverrHostedService : IHostedService
{
    private readonly ILogger<FlareSolverrHostedService> _logger;
    private readonly IServerApplicationHost _appHost;
    private readonly Func<string?> _executablePath;
    private readonly Func<string?> _healthUrl;
    private readonly Func<string> _dataFolder;
    private readonly Func<ProcessStartInfo, IManagedFlareSolverrProcess?> _processStarter;
    private readonly Func<IManagedFlareSolverrProcess, IDisposable?> _jobBinder;
    private readonly Func<int, FlareSolverrProcessSnapshot?> _processInspector;
    private readonly Func<FlareSolverrProcessSnapshot, bool> _processKiller;
    private readonly Func<string, CancellationToken, Task<bool>> _healthProbe;

    private IManagedFlareSolverrProcess? _process;
    private IDisposable? _job;
    private CancellationTokenSource? _healthPollCancel;
    private Task? _healthPollTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="FlareSolverrHostedService"/> class.
    /// </summary>
    /// <param name="logger">Logger scoped to this service.</param>
    /// <param name="appHost">The running server host.</param>
    public FlareSolverrHostedService(ILogger<FlareSolverrHostedService> logger, IServerApplicationHost appHost)
        : this(
            logger,
            appHost,
            executablePathProvider: null,
            healthUrlProvider: null,
            dataFolderProvider: null,
            processStarter: null,
            jobBinder: null,
            processInspector: null,
            processKiller: null,
            healthProbe: null)
    {
    }

    /// <summary>
    /// Initializes the service with optional seams used by the offline test
    /// suite. Production callers use the two-argument constructor; every
    /// null seam falls back to the real plugin configuration, data folder,
    /// process API and health endpoint.
    /// </summary>
    /// <param name="logger">Logger scoped to this service.</param>
    /// <param name="appHost">The running server host.</param>
    /// <param name="executablePathProvider">Configured managed executable path, or <c>null</c>.</param>
    /// <param name="healthUrlProvider">Health endpoint URL, or <c>null</c> when unconfigured.</param>
    /// <param name="dataFolderProvider">Plugin data folder holding the child record.</param>
    /// <param name="processStarter">Starts the managed child process.</param>
    /// <param name="jobBinder">Binds the child to a kill-on-close job object.</param>
    /// <param name="processInspector">Reads the identity of a process by PID.</param>
    /// <param name="processKiller">Stops a verified orphan process.</param>
    /// <param name="healthProbe">Polls the health endpoint until healthy, timed out or cancelled.</param>
    internal FlareSolverrHostedService(
        ILogger<FlareSolverrHostedService> logger,
        IServerApplicationHost appHost,
        Func<string?>? executablePathProvider = null,
        Func<string?>? healthUrlProvider = null,
        Func<string>? dataFolderProvider = null,
        Func<ProcessStartInfo, IManagedFlareSolverrProcess?>? processStarter = null,
        Func<IManagedFlareSolverrProcess, IDisposable?>? jobBinder = null,
        Func<int, FlareSolverrProcessSnapshot?>? processInspector = null,
        Func<FlareSolverrProcessSnapshot, bool>? processKiller = null,
        Func<string, CancellationToken, Task<bool>>? healthProbe = null)
    {
        _logger = logger;
        _appHost = appHost;
        _executablePath = executablePathProvider ?? DefaultExecutablePath;
        _healthUrl = healthUrlProvider ?? (() => FlareSolverrUrls.HealthUrl);
        _dataFolder = dataFolderProvider ?? DefaultDataFolder;
        _processStarter = processStarter ?? StartSystemProcess;
        _jobBinder = jobBinder ?? BindJobObject;
        _processInspector = processInspector ?? InspectProcess;
        _processKiller = processKiller ?? KillVerifiedProcess;
        _healthProbe = healthProbe ?? ((url, ct) => WaitForHealthyAsync(url, ct));
    }

    /// <summary>
    /// Gets the background health poll started by the last managed launch,
    /// or <c>null</c> when no managed launch has happened (or no health URL
    /// was configured). Exposed for the offline test suite.
    /// </summary>
    internal Task? BackgroundHealthPollTask => _healthPollTask;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("FlareSolverr startup skipped: the server is stopping");
            return;
        }

        var exe = _executablePath();
        var fullExe = string.IsNullOrWhiteSpace(exe) ? string.Empty : FlareSolverrChildState.NormalizeExecutablePath(exe);

        try
        {
            // A previous server run that was force-killed can leave the child
            // this plugin launched behind; it locks profile files and breaks
            // the next launch. Reap it FIRST, even if the configured binary is
            // temporarily missing, so a surviving orphan cannot hold the port
            // and profile locks. Only the recorded child, and only while its
            // identity still matches, is stopped — never by process name.
            if (fullExe.Length > 0)
            {
                ReapOwnedOrphan(fullExe);
            }

            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    _logger.LogWarning("Configured FlareSolverr executable not found: {Path}", exe);
                }

                // Nothing to manage here (Docker users point at an external
                // FlareSolverr URL instead); still probe the health endpoint so
                // the log states clearly whether it answers.
                await ProbeConfiguredHealthAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            _process = _processStarter(psi);
            if (_process is null)
            {
                _logger.LogWarning("Failed to start FlareSolverr process");
                return;
            }

            // Bind the child to a kill-on-close job object so the OS kills
            // it even when this server is force-killed (StopAsync never
            // runs in that case). Software kill + job object together
            // cover graceful and abrupt termination.
            try
            {
                _job = _jobBinder(_process);
                if (_job is null)
                {
                    _logger.LogDebug("FlareSolverr is not in a job object (non-Windows); relying on software kill only");
                }
            }
            catch (Exception ex)
            {
                // The child is already running; fall back to software-only
                // lifecycle management rather than aborting.
                _job = null;
                _logger.LogWarning(ex, "Failed to bind FlareSolverr to a kill-on-close job object; abrupt server termination may leave it running");
            }

            _logger.LogInformation("FlareSolverr started (pid {Pid}) alongside the server", _process.Id);

            // Remember exactly which process this run owns. A start time that
            // cannot be read is not recorded: a later run would have no proof
            // of ownership and must not stop that process.
            var startedUtc = _process.StartTimeUtc;
            if (startedUtc == DateTime.MinValue)
            {
                FlareSolverrChildState.Delete(_dataFolder(), _logger);
                _logger.LogWarning("Could not read the FlareSolverr child start time; orphan cleanup is disabled for this run");
            }
            else
            {
                FlareSolverrChildState.TryWrite(
                    _dataFolder(),
                    new FlareSolverrChildRecord
                    {
                        Pid = _process.Id,
                        StartTimeUtc = startedUtc,
                        ExecutablePath = fullExe,
                        WrittenAtUtc = DateTime.UtcNow,
                    },
                    _logger);
            }

            // Watch for the HTTP endpoint in the background: a slow or
            // unreachable solver must never hold up server startup.
            StartBackgroundHealthPoll();
        }
        catch (Exception ex)
        {
            var hint = OperatingSystem.IsWindows()
                ? string.Empty
                : " On macOS/Linux the path must be a native executable with the execute permission set (chmod +x).";
            _logger.LogWarning(ex, "Failed to launch FlareSolverr.{Hint}", hint);
        }
    }

    /// <summary>
    /// One-shot probe of the configured FlareSolverr health endpoint,
    /// used when the plugin manages no process itself (Docker and other
    /// external deployments). Logs the outcome so operators can see at a
    /// glance whether their external FlareSolverr answers.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    private async Task ProbeConfiguredHealthAsync(CancellationToken ct)
    {
        var healthUrl = _healthUrl();
        if (healthUrl is null)
        {
            _logger.LogInformation("FlareSolverr is not configured; Cloudflare-protected sites will only work without challenge");
            return;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var response = await http.GetAsync(healthUrl, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("External FlareSolverr at {Url} is healthy and ready to bypass Cloudflare", FlareSolverrUrls.ApiUrl);
            }
            else if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
            {
                _logger.LogInformation("External FlareSolverr at {Url} is reachable (no /health route on this build; the solver works)", FlareSolverrUrls.ApiUrl);
            }
            else
            {
                _logger.LogWarning("External FlareSolverr at {Url} answered {Status} on the health endpoint", FlareSolverrUrls.ApiUrl, response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("External FlareSolverr health probe was cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("External FlareSolverr at {Url} did not answer the health endpoint: {Message}", FlareSolverrUrls.ApiUrl, ex.Message);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopBackgroundHealthPoll();

        var process = _process;
        _process = null;
        var stopped = process is null;
        if (process is not null)
        {
            try
            {
                if (process.HasExited)
                {
                    stopped = true;
                }
                else
                {
                    process.KillTree();
                    stopped = WaitForManagedExit(process, TimeSpan.FromSeconds(5));
                    if (stopped)
                    {
                        _logger.LogInformation("FlareSolverr stopped (pid {Pid}) because the server is stopping", process.Id);
                    }
                    else
                    {
                        _logger.LogWarning("FlareSolverr child (pid {Pid}) did not exit within 5 seconds; keeping its ownership record for the next start", process.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                stopped = false;
                _logger.LogWarning(ex, "Failed to stop FlareSolverr process");
            }

            process.Dispose();
        }

        // Belt-and-braces: closing the job handle makes the OS kill
        // anything that survived the software kill above (and is what
        // takes care of a force-killed server, where StopAsync never
        // runs).
        _job?.Dispose();
        _job = null;

        // Keep the record when exit was not confirmed: it is the only thing
        // that can authorize a verified reaper on the next start.
        if (stopped)
        {
            FlareSolverrChildState.Delete(_dataFolder(), _logger);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the child recorded by a previous plugin run, but only when the
    /// live process still matches the recorded PID, start time, name and
    /// executable path. Any mismatch (or an unreadable record) leaves every
    /// process untouched and discards the stale record.
    /// </summary>
    /// <param name="configuredExecutablePath">Normalized path of the executable configured now.</param>
    private void ReapOwnedOrphan(string configuredExecutablePath)
    {
        var dataFolder = _dataFolder();
        var record = FlareSolverrChildState.TryRead(dataFolder, _logger);
        if (record is null)
        {
            // No record, or an unreadable one that TryRead already discarded:
            // this run has no process it can prove it owns.
            return;
        }

        var snapshot = _processInspector(record.Pid);
        if (!FlareSolverrProcessOwnership.Matches(record, configuredExecutablePath, snapshot, out var reason))
        {
            _logger.LogWarning(
                "Not stopping the previously recorded FlareSolverr process (pid {Pid}): {Reason}. Discarding its stale record.",
                record.Pid,
                reason);
            FlareSolverrChildState.Delete(dataFolder, _logger);
            return;
        }

        bool stopped;
        try
        {
            stopped = _processKiller(snapshot!);
        }
        catch (Exception ex)
        {
            stopped = false;
            _logger.LogDebug(ex, "Failed to stop orphaned FlareSolverr (pid {Pid})", record.Pid);
        }

        if (!stopped)
        {
            _logger.LogWarning("Could not stop the orphaned FlareSolverr process (pid {Pid}) recorded from a previous run", record.Pid);
            return;
        }

        _logger.LogInformation("Stopped orphaned FlareSolverr (pid {Pid}) from a previous server run", record.Pid);
        FlareSolverrChildState.Delete(dataFolder, _logger);
    }

    /// <summary>
    /// Starts the health poll in the background and returns immediately.
    /// The poll logs once when the endpoint turns healthy, times out or
    /// fails; its own token source is cancelled by <see cref="StopAsync"/>
    /// and disposed when the poll ends.
    /// </summary>
    private void StartBackgroundHealthPoll()
    {
        var healthUrl = _healthUrl();
        if (healthUrl is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _healthPollCancel = cts;
        _healthPollTask = Task.Run(() => PollHealthAsync(healthUrl, cts));
    }

    /// <summary>
    /// Runs one background health poll. Failures are swallowed and logged so
    /// the fire-and-forget task can never surface an unobserved exception.
    /// </summary>
    /// <param name="healthUrl">Health endpoint URL.</param>
    /// <param name="cts">Token source owned by this poll.</param>
    private async Task PollHealthAsync(string healthUrl, CancellationTokenSource cts)
    {
        try
        {
            var healthy = await _healthProbe(healthUrl, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (healthy)
            {
                _logger.LogInformation("FlareSolverr is healthy and ready to bypass Cloudflare");
            }
            else
            {
                _logger.LogWarning("FlareSolverr did not become healthy within 60 seconds; scans keep running and retry direct requests");
            }
        }
        catch (OperationCanceledException)
        {
            // Server stopping or the poll was superseded; nothing to report.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The FlareSolverr health poll failed");
        }
        finally
        {
            Interlocked.CompareExchange(ref _healthPollCancel, null, cts);
            cts.Dispose();
        }
    }

    /// <summary>
    /// Cancels the background health poll without waiting for it, so a hung
    /// health HTTP call can never delay shutdown. The poll disposes its own
    /// token source when it observes the cancellation.
    /// </summary>
    private void StopBackgroundHealthPoll()
    {
        var cts = Interlocked.Exchange(ref _healthPollCancel, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The poll already finished and disposed its own token source.
        }
    }

    private static string? DefaultExecutablePath()
    {
        var path = Plugin.EffectiveConfiguration.FlaresolverrExecutablePath;
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private static string DefaultDataFolder()
        => Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "JavOrganizer");

    private static IManagedFlareSolverrProcess? StartSystemProcess(ProcessStartInfo psi)
    {
        var process = Process.Start(psi);
        return process is null ? null : new SystemFlareSolverrProcess(process, psi.FileName);
    }

    private static IDisposable? BindJobObject(IManagedFlareSolverrProcess child)
        => child is SystemFlareSolverrProcess real ? WindowsKillOnCloseJob.TryCreate(real.Process) : null;

    /// <summary>
    /// Reads what can be observed about the process with the given PID.
    /// Returns <c>null</c> when no such process is running (or it cannot be
    /// opened), which the ownership check treats as "not ours".
    /// </summary>
    /// <param name="pid">Process id from the child record.</param>
    /// <returns>The process snapshot, or <c>null</c>.</returns>
    private static FlareSolverrProcessSnapshot? InspectProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            DateTime startUtc;
            string name;
            try
            {
                startUtc = process.StartTime.ToUniversalTime();
                name = process.ProcessName;
            }
            catch (Exception)
            {
                return null;
            }

            string? path;
            try
            {
                path = process.MainModule?.FileName;
            }
            catch (Exception)
            {
                // The executable path can be unreadable for a process owned
                // by another user; without it ownership cannot be proven.
                path = null;
            }

            return new FlareSolverrProcessSnapshot(pid, startUtc, name, path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Polls a managed child until it reports exit or the short shutdown wait
    /// expires. Used so the next start does not race a still-stopping child.
    /// </summary>
    /// <param name="process">The child process wrapper.</param>
    /// <param name="timeout">Maximum wait.</param>
    /// <returns><c>true</c> when the child has exited.</returns>
    private static bool WaitForManagedExit(IManagedFlareSolverrProcess process, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            try
            {
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            System.Threading.Thread.Sleep(50);
        }
    }

    /// <summary>
    /// Kills a process that passed the ownership check a moment ago, after
    /// re-reading its start time and name so a PID reused in between is
    /// never terminated.
    /// </summary>
    /// <param name="expected">The snapshot that matched the child record.</param>
    /// <returns><c>true</c> when the process is gone (or was killed).</returns>
    private static bool KillVerifiedProcess(FlareSolverrProcessSnapshot expected)
    {
        try
        {
            using var process = Process.GetProcessById(expected.Pid);
            if (process.HasExited)
            {
                return true;
            }

            var startUtc = process.StartTime.ToUniversalTime();
            if (Math.Abs((startUtc - expected.StartTimeUtc).TotalMilliseconds)
                    > FlareSolverrProcessOwnership.StartTimeTolerance.TotalMilliseconds
                || !string.Equals(process.ProcessName, expected.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                // The PID now belongs to a different process; leave it alone.
                return false;
            }

            process.Kill(entireProcessTree: true);
            // Wait for the process to actually exit before a replacement is
            // launched: otherwise the new child races the old one for the port
            // and browser profile files.
            return process.WaitForExit(5000);
        }
        catch (ArgumentException)
        {
            // Exited between inspection and kill.
            return true;
        }
        catch (InvalidOperationException)
        {
            // Exited between inspection and kill.
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Polls the FlareSolverr health endpoint until it answers or the token
    /// is cancelled. Gives up after roughly 60 seconds.
    /// </summary>
    /// <param name="healthUrl">Health endpoint URL.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> when the endpoint answered; <c>false</c> on timeout or cancellation.</returns>
    private static async Task<bool> WaitForHealthyAsync(string healthUrl, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var deadline = DateTime.UtcNow.AddSeconds(60);

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                using var response = await http.GetAsync(healthUrl, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode
                    || response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
                {
                    // Any HTTP answer proves the process is up. 404/405
                    // just mean this FlareSolverr build has no /health
                    // route — the solver itself still works.
                    return true;
                }
            }
            catch (Exception)
            {
                // Not up yet (or cancelled — the loop condition checks that).
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return false;
    }
}

/// <summary>
/// The state file written after this plugin launches its FlareSolverr child,
/// so a later server start can recognize the child it left behind.
/// </summary>
internal sealed class FlareSolverrChildRecord
{
    /// <summary>Gets or sets the process id of the launched child.</summary>
    public int Pid { get; set; }

    /// <summary>Gets or sets the child's start time in UTC.</summary>
    public DateTime StartTimeUtc { get; set; }

    /// <summary>Gets or sets the normalized path of the executable launched.</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>Gets or sets when the record was written, in UTC.</summary>
    public DateTime WrittenAtUtc { get; set; }
}

/// <summary>What can be observed about a candidate process.</summary>
/// <param name="Pid">Process id.</param>
/// <param name="StartTimeUtc">Process start time in UTC.</param>
/// <param name="ProcessName">Process name without extension.</param>
/// <param name="ExecutablePath">Executable path, or <c>null</c> when unreadable.</param>
internal sealed record FlareSolverrProcessSnapshot(int Pid, DateTime StartTimeUtc, string ProcessName, string? ExecutablePath);

/// <summary>
/// Decides whether a live process is the child this plugin recorded. Every
/// attribute must match: PID, start time (within a small tolerance), process
/// name of the configured executable, and the recorded/configured executable
/// path. Anything else means the process is not provably ours.
/// </summary>
internal static class FlareSolverrProcessOwnership
{
    /// <summary>Tolerance when comparing a recorded process start time with the live one.</summary>
    internal static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Checks a process snapshot against the recorded and configured identity.
    /// </summary>
    /// <param name="record">The child record from the previous plugin run.</param>
    /// <param name="configuredExecutablePath">Executable path configured now.</param>
    /// <param name="snapshot">What is observable about the recorded PID now, or <c>null</c> when it is not running.</param>
    /// <param name="reason">Short explanation when the check rejects the process.</param>
    /// <returns><c>true</c> only when every attribute matches.</returns>
    internal static bool Matches(
        FlareSolverrChildRecord record,
        string configuredExecutablePath,
        FlareSolverrProcessSnapshot? snapshot,
        out string reason)
    {
        if (snapshot is null)
        {
            reason = "the recorded process is no longer running";
            return false;
        }

        if (snapshot.Pid != record.Pid)
        {
            reason = "the process id does not match the record";
            return false;
        }

        if (Math.Abs((snapshot.StartTimeUtc - record.StartTimeUtc).TotalMilliseconds) > StartTimeTolerance.TotalMilliseconds)
        {
            reason = "the process start time does not match the record";
            return false;
        }

        var configuredFull = FlareSolverrChildState.NormalizeExecutablePath(configuredExecutablePath);
        var recordedFull = FlareSolverrChildState.NormalizeExecutablePath(record.ExecutablePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var expectedName = Path.GetFileNameWithoutExtension(configuredFull);
        if (expectedName.Length == 0 || !string.Equals(snapshot.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "the process name does not match the configured executable";
            return false;
        }

        if (string.IsNullOrWhiteSpace(snapshot.ExecutablePath))
        {
            reason = "the process executable path could not be read";
            return false;
        }

        var actualFull = FlareSolverrChildState.NormalizeExecutablePath(snapshot.ExecutablePath);
        if (!string.Equals(actualFull, recordedFull, comparison))
        {
            reason = "the process executable path does not match the record";
            return false;
        }

        if (!string.Equals(recordedFull, configuredFull, comparison))
        {
            reason = "the recorded executable path does not match the configured executable";
            return false;
        }

        reason = string.Empty;
        return true;
    }
}

/// <summary>
/// Reads and writes the FlareSolverr child record. Every failure is logged
/// and swallowed: a broken state file must never prevent the plugin from
/// starting, and it never authorizes stopping a process.
/// </summary>
internal static class FlareSolverrChildState
{
    /// <summary>Name of the child record inside the plugin data folder.</summary>
    internal const string FileName = "flaresolverr-child.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Gets the absolute path of the record for a data folder.</summary>
    /// <param name="dataFolder">Plugin data folder.</param>
    /// <returns>The record path.</returns>
    internal static string FilePath(string dataFolder) => Path.Combine(dataFolder, FileName);

    /// <summary>Normalizes an executable path for storage and comparison.</summary>
    /// <param name="path">Raw path, possibly relative or with redundant segments.</param>
    /// <returns>The full path, or the trimmed input when it cannot be resolved.</returns>
    internal static string NormalizeExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (Exception)
        {
            return trimmed;
        }
    }

    /// <summary>Writes the record atomically (unique temp file, then rename over the old one).</summary>
    /// <param name="dataFolder">Plugin data folder.</param>
    /// <param name="record">Record to persist.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns><c>true</c> when the record was written.</returns>
    internal static bool TryWrite(string dataFolder, FlareSolverrChildRecord record, ILogger logger)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(dataFolder);
            var file = FilePath(dataFolder);
            temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record, JsonOptions));
            File.Move(temp, file, overwrite: true);
            temp = null;
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not persist the FlareSolverr child record in '{Folder}'", dataFolder);
            return false;
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of the temp file only.
                }
            }
        }
    }

    /// <summary>
    /// Reads the child record. A missing record returns <c>null</c>; a
    /// corrupt or invalid record is logged, discarded and also returns
    /// <c>null</c>, so it can never authorize stopping a process.
    /// </summary>
    /// <param name="dataFolder">Plugin data folder.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <returns>The valid record, or <c>null</c>.</returns>
    internal static FlareSolverrChildRecord? TryRead(string dataFolder, ILogger logger)
    {
        var file = FilePath(dataFolder);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            FlareSolverrChildRecord? record;
            using (var stream = File.OpenRead(file))
            {
                record = JsonSerializer.Deserialize<FlareSolverrChildRecord>(stream, JsonOptions);
            }

            if (record is null
                || record.Pid <= 0
                || record.StartTimeUtc == default
                || string.IsNullOrWhiteSpace(record.ExecutablePath))
            {
                logger.LogWarning("Discarding an invalid FlareSolverr child record at '{File}'", file);
                Delete(dataFolder, logger);
                return null;
            }

            return record;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Discarding an unreadable FlareSolverr child record at '{File}'", file);
            Delete(dataFolder, logger);
            return null;
        }
    }

    /// <summary>Removes the child record, if present. Failures are debug-logged only.</summary>
    /// <param name="dataFolder">Plugin data folder.</param>
    /// <param name="logger">Logger for diagnostics.</param>
    internal static void Delete(string dataFolder, ILogger logger)
    {
        try
        {
            var file = FilePath(dataFolder);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not remove the FlareSolverr child record in '{Folder}'", dataFolder);
        }
    }
}

/// <summary>
/// The managed FlareSolverr child as the service sees it: a real OS process
/// in production, a scripted fake in the offline test suite.
/// </summary>
internal interface IManagedFlareSolverrProcess : IDisposable
{
    /// <summary>Gets the process id.</summary>
    int Id { get; }

    /// <summary>Gets the process start time in UTC, or <see cref="DateTime.MinValue"/> when unreadable.</summary>
    DateTime StartTimeUtc { get; }

    /// <summary>Gets the executable path used to launch the child.</summary>
    string ExecutablePath { get; }

    /// <summary>Gets a value indicating whether the process has exited.</summary>
    bool HasExited { get; }

    /// <summary>Terminates the process and its descendants.</summary>
    void KillTree();
}

/// <summary>Wraps the <see cref="Process"/> launched for the managed child.</summary>
internal sealed class SystemFlareSolverrProcess : IManagedFlareSolverrProcess
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SystemFlareSolverrProcess"/> class.
    /// </summary>
    /// <param name="process">The started process.</param>
    /// <param name="executablePath">Executable path used to launch it.</param>
    internal SystemFlareSolverrProcess(Process process, string executablePath)
    {
        Process = process;
        ExecutablePath = executablePath;
    }

    /// <summary>Gets the underlying process, used for the Windows job object.</summary>
    internal Process Process { get; }

    /// <inheritdoc />
    public int Id => Process.Id;

    /// <inheritdoc />
    public DateTime StartTimeUtc
    {
        get
        {
            try
            {
                return Process.StartTime.ToUniversalTime();
            }
            catch (Exception)
            {
                return DateTime.MinValue;
            }
        }
    }

    /// <inheritdoc />
    public string ExecutablePath { get; }

    /// <inheritdoc />
    public bool HasExited
    {
        get
        {
            try
            {
                return Process.HasExited;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    /// <inheritdoc />
    public void KillTree() => Process.Kill(entireProcessTree: true);

    /// <inheritdoc />
    public void Dispose() => Process.Dispose();
}
