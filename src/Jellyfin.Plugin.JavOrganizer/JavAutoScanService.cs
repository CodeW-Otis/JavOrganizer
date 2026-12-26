using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Starts a library scrape a moment after the server boots, so a freshly
/// installed or updated plugin begins filling the library automatically.
/// The actual scan logic lives in <see cref="JavScanTrigger"/>, shared
/// with the manual Scan button.
/// </summary>
/// <remarks>
/// The delayed start owns a CTS linked to the startup token and to this
/// service's own stop signal: cancelling either one cancels the 30-second
/// delay, and <see cref="StopAsync"/> waits for the delayed task to finish so
/// no scan is requested after the stop began. A scan that had already started
/// before <see cref="StopAsync"/> was called is not cancelled by this service
/// (use the scan trigger's cancel path for that).
/// </remarks>
public sealed class JavAutoScanService : IHostedService
{
    /// <summary>The default delay between server startup and the auto-scan.</summary>
    private static readonly TimeSpan DefaultStartupDelay = TimeSpan.FromSeconds(30);

    private readonly JavScanTrigger _scanTrigger;
    private readonly ILogger<JavAutoScanService> _logger;
    private readonly Func<bool> _autoScanEnabled;
    private readonly TimeSpan _startupDelay;
    private readonly object _gate = new();
    private CancellationTokenSource? _delayCts;
    private Task? _startupTask;
    private bool _stopped;

    /// <summary>
    /// Initializes a new instance of the <see cref="JavAutoScanService"/> class.
    /// </summary>
    /// <param name="scanTrigger">The shared scan trigger service.</param>
    /// <param name="logger">Logger scoped to this service.</param>
    public JavAutoScanService(JavScanTrigger scanTrigger, ILogger<JavAutoScanService> logger)
        : this(scanTrigger, logger, autoScanEnabled: null, startupDelay: null)
    {
    }

    /// <summary>
    /// Initializes the service with optional test seams. Production callers use
    /// the two-argument constructor: the configuration switch is read from
    /// <see cref="Plugin.EffectiveConfiguration"/> and the delay is 30 seconds.
    /// </summary>
    /// <param name="scanTrigger">The shared scan trigger service.</param>
    /// <param name="logger">Logger scoped to this service.</param>
    /// <param name="autoScanEnabled">Overrides the <c>AutoScanOnStartup</c> switch in tests.</param>
    /// <param name="startupDelay">Overrides the startup delay in tests.</param>
    internal JavAutoScanService(
        JavScanTrigger scanTrigger,
        ILogger<JavAutoScanService> logger,
        Func<bool>? autoScanEnabled = null,
        TimeSpan? startupDelay = null)
    {
        _scanTrigger = scanTrigger;
        _logger = logger;
        _autoScanEnabled = autoScanEnabled ?? (() => Plugin.EffectiveConfiguration.AutoScanOnStartup);
        _startupDelay = startupDelay ?? DefaultStartupDelay;
    }

    /// <summary>
    /// Gets the delayed startup task, for the offline tests. <c>null</c> when
    /// the auto-scan is disabled or the service has not been started (or has
    /// been stopped and cleaned up).
    /// </summary>
    internal Task? StartupTaskForTest
    {
        get
        {
            lock (_gate)
            {
                return _startupTask;
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_autoScanEnabled())
        {
            _logger.LogInformation("JavOrganizer auto-scan on startup is disabled");
            return Task.CompletedTask;
        }

        lock (_gate)
        {
            // A fresh start (StartAsync after StopAsync) clears any earlier
            // delayed task and its stop flag.
            if (_delayCts is not null)
            {
                try
                {
                    _delayCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                _delayCts.Dispose();
            }

            _delayCts = null;
            _stopped = false;

            // Linked to the startup token so existing host-shutdown behaviour
            // still applies, and our own CTS so StopAsync can cancel the delay
            // immediately.
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _delayCts = cts;
            var token = cts.Token;
            var delay = _startupDelay;

            // Give the server a moment to finish its own startup work before
            // piling metadata refreshes on top of it.
            _startupTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Server shutting down (or StopAsync) during the delay; nothing to do.
                    return;
                }

                // Gate: the decision to start the scan happens under the same
                // lock StopAsync uses to set _stopped. Once StopAsync has run,
                // the delayed start can no longer call RequestScan.
                lock (_gate)
                {
                    if (_stopped || token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (_scanTrigger.RequestScan())
                    {
                        _logger.LogInformation("JavOrganizer auto-scan started after server startup");
                    }
                }
            }, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_gate)
        {
            _stopped = true;
            cts = _delayCts;
            task = _startupTask;
            _delayCts = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // Await outside the lock: the delayed task may be waiting for the gate.
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The delayed start was cancelled, as intended.
            }
        }

        cts?.Dispose();

        lock (_gate)
        {
            if (ReferenceEquals(_startupTask, task))
            {
                _startupTask = null;
            }
        }
    }
}
