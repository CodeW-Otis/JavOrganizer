using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Scheduled task that periodically runs the JavOrganizer library scan —
/// the same pass the server runs at startup and the Scan button runs on
/// demand. This is what makes scraping automatic for files that are added
/// while the server keeps running: without it, a video that failed its
/// first scrape (a transient Cloudflare block, a site being down) would
/// sit with just its file name until the next server restart.
/// </summary>
/// <remarks>
/// Runs every 6 hours by default (configurable like any scheduled task via
/// Dashboard → Scheduled Tasks). The pass itself only touches videos that
/// still lack JavOrganizer metadata or are stuck at "title only"; cached
/// videos are skipped, so a recurring run over a fully scraped library
/// costs a single cheap library query. The task awaits the pass to its real
/// end, reports the pass's own progress, and is cancelled by the scheduler's
/// token (or the manual Cancel button) instead of returning Completed while
/// the scan is still running. When another pass is already running the task
/// is skipped without starting a second one.
/// </remarks>
public sealed class JavScanScheduledTask : IScheduledTask, IConfigurableScheduledTask
{
    private readonly JavScanTrigger _scanTrigger;
    private readonly ILogger<JavScanScheduledTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="JavScanScheduledTask"/> class.
    /// </summary>
    /// <param name="scanTrigger">The shared scan trigger service.</param>
    /// <param name="logger">Logger scoped to this task.</param>
    public JavScanScheduledTask(JavScanTrigger scanTrigger, ILogger<JavScanScheduledTask> logger)
    {
        _scanTrigger = scanTrigger;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Scan JavOrganizer Library";

    /// <inheritdoc />
    public string Key => "JavOrganizerLibraryScan";

    /// <inheritdoc />
    public string Description => "Scrapes videos that are still missing JavOrganizer metadata — the same pass as the startup auto-scan and the Scan button, so files added or failed since the last pass are filled automatically.";

    /// <inheritdoc />
    public string Category => "Library";

    /// <inheritdoc />
    public bool IsHidden => false;

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public bool IsLogged => true;

    /// <summary>
    /// Runs the shared scan pass and waits for it to finish, reporting the
    /// pass's real progress (0, then the completed-item percentage, then 100
    /// only after normal completion). The task stays running for the whole
    /// pass; a cancelled token cancels the pass and the task ends canceled
    /// (never reporting 100). If another pass is already running the task is
    /// skipped (reported as complete without starting a duplicate pass).
    /// </summary>
    /// <param name="progress">Jellyfin's progress sink for the scheduled task.</param>
    /// <param name="cancellationToken">Scheduler cancellation token.</param>
    /// <returns>A task that completes when the pass completed, is skipped or is cancelled.</returns>
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(0);
        var started = await _scanTrigger.RunScheduledAsync(progress, cancellationToken).ConfigureAwait(false);
        if (started)
        {
            _logger.LogInformation("JavOrganizer scheduled scan finished");
        }
        else
        {
            _logger.LogInformation("JavOrganizer scheduled scan skipped: a scan is already running");
            progress.Report(100);
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Every 6 hours: newly added or previously failed videos get
        // picked up without waiting for a server restart.
        yield return JavApiCompat.IntervalTrigger(TimeSpan.FromHours(6));
    }
}
