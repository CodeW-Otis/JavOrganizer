using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Runs the "scrape everything" pass on demand. The startup auto-scan, the
/// periodic scheduled scan and the manual Scan buttons all go through this
/// one service, so only one pass ever runs at a time and all of them report
/// the same progress state.
/// </summary>
/// <remarks>
/// Two modes:
/// <list type="bullet">
/// <item><b>Normal</b> — refreshes videos that are missing JavOrganizer
/// metadata (no provider id), or whose scrape produced too little (no
/// date and no cover — the "title only" state) or is missing genres/studio/
/// overview after its cache has aged out. Title-only, language and cast
/// repairs are queued only while their bounded retry budgets in the cached
/// record are unspent: once a budget is spent the record is served as-is and
/// the item is left alone. A fresh negative marker is honored until it
/// expires (or immediately when negative caching is disabled); only expired
/// markers are cleared for another attempt, so unmatched codes are not
/// re-scraped on every pass. Cached codes cost nothing.</item>
/// <item><b>Deep</b> — purges each distinct code's cache once — including its
/// negative marker — and re-scrapes it from the sites, with full metadata and
/// image replacement. The manual "Deep Re-scrape Everything" button is the
/// explicit bypass of every budget and of a fresh negative entry.</item>
/// </list>
/// <para>In both modes, library items that share one normalized product code
/// are handled as a single group by one worker: the code is scraped (and in a
/// deep pass purged) once, and every item of the group is still refreshed and
/// counted individually, so progress stays in items.</para>
/// </remarks>
public sealed class JavScanTrigger
{
    private readonly ILibraryManager _libraryManager;
    private readonly IDirectoryService _directoryService;
    private readonly ILogger<JavScanTrigger> _logger;
    private readonly Func<List<(BaseItem Item, string Code)>>? _videoListerOverride;
    private readonly Func<BaseItem, MetadataRefreshOptions, CancellationToken, Task>? _refreshItemOverride;
    private readonly Action<string>? _purgeObserver;
    private readonly object _runLock = new();
    private Task<PassOutcome>? _running;
    private CancellationTokenSource? _cts;

    // Per-pass outcome flags of the active/last pass, set under _runLock and
    // reset when a pass starts. RunAsync catches cancellation and unexpected
    // exceptions itself, so the scheduled caller inspects these (and the pass
    // outcome) instead of relying on the pass task faulting.
    private bool _lastPassCancelled;
    private bool _lastPassFailed;

    /// <summary>How a pass ended, as seen by a caller that awaited it.</summary>
    private enum PassOutcome
    {
        /// <summary>The pass processed its queue normally.</summary>
        Completed,

        /// <summary>The pass stopped because its token was cancelled.</summary>
        Cancelled,

        /// <summary>The pass stopped on an unexpected exception.</summary>
        Failed,
    }

    /// <summary>Pending items that share one normalized product code.</summary>
    /// <param name="Code">Normalized cache key, or an empty string when the code cannot be normalized.</param>
    /// <param name="Items">Items in queue order.</param>
    private sealed record ScanGroup(string Code, IReadOnlyList<BaseItem> Items);

    /// <summary>
    /// Initializes a new instance of the <see cref="JavScanTrigger"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager used to find videos.</param>
    /// <param name="directoryService">Directory service required by refresh options.</param>
    /// <param name="logger">Logger scoped to this service.</param>
    public JavScanTrigger(ILibraryManager libraryManager, IDirectoryService directoryService, ILogger<JavScanTrigger> logger)
        : this(
            libraryManager,
            directoryService,
            logger,
            videoLister: null,
            refreshItem: null,
            purgeObserver: null)
    {
    }

    /// <summary>
    /// Initializes the trigger with optional test seams. Production callers use
    /// the public constructor; every null seam falls back to the real library
    /// query, metadata refresh and cache purge.
    /// </summary>
    /// <param name="libraryManager">Library manager used to find videos.</param>
    /// <param name="directoryService">Directory service required by refresh options.</param>
    /// <param name="logger">Logger scoped to this service.</param>
    /// <param name="videoLister">Replaces the library video query in tests.</param>
    /// <param name="refreshItem">Replaces <c>item.RefreshMetadata</c> in tests.</param>
    /// <param name="purgeObserver">Called after each deep-pass cache purge, for tests.</param>
    internal JavScanTrigger(
        ILibraryManager libraryManager,
        IDirectoryService directoryService,
        ILogger<JavScanTrigger> logger,
        Func<List<(BaseItem Item, string Code)>>? videoLister = null,
        Func<BaseItem, MetadataRefreshOptions, CancellationToken, Task>? refreshItem = null,
        Action<string>? purgeObserver = null)
    {
        _libraryManager = libraryManager;
        _directoryService = directoryService;
        _logger = logger;
        _videoListerOverride = videoLister;
        _refreshItemOverride = refreshItem;
        _purgeObserver = purgeObserver;
    }

    /// <summary>
    /// Gets a value indicating whether a scan pass is currently running.
    /// </summary>
    public bool IsRunning
    {
        get
        {
            lock (_runLock)
            {
                return _running is { IsCompleted: false };
            }
        }
    }

    /// <summary>
    /// Gets the UTC time the current or last scan started, when known.
    /// </summary>
    public DateTime? StartedAt { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the current/last pass was a deep
    /// re-scrape (cache-busting full pass).
    /// </summary>
    public bool IsDeepScan { get; private set; }

    /// <summary>
    /// Gets the number of videos this pass set out to refresh.
    /// </summary>
    public int TotalPending { get; private set; }

    /// <summary>
    /// Gets how many videos this pass has finished so far (any outcome).
    /// </summary>
    public int Completed => Volatile.Read(ref _completedField);

    /// <summary>
    /// Gets how many of the finished videos received metadata.
    /// </summary>
    public int Refreshed => Volatile.Read(ref _refreshedField);

    /// <summary>
    /// Gets how many of the finished videos still ended without JavOrganizer
    /// metadata after the refresh attempt.
    /// </summary>
    public int StillMissing => Volatile.Read(ref _stillMissingField);

    private string? _currentItem;

    /// <summary>
    /// Gets the display name of the item a worker is scraping right now, for
    /// the live progress indicator. A long pass over a large library can look
    /// frozen from the outside; this shows it is moving and where it is.
    /// Cleared when the pass ends.
    /// </summary>
    public string? CurrentItem => _currentItem;

    private int _completedField;
    private int _refreshedField;
    private int _stillMissingField;

    /// <summary>
    /// Requests a normal scan pass: refreshes videos missing JavOrganizer
    /// metadata or stuck with title-only data. Returns false when a pass is
    /// already running.
    /// </summary>
    /// <returns><c>true</c> when this call started a new scan.</returns>
    public bool RequestScan() => RequestScan(deep: false);

    /// <summary>
    /// Requests a scan pass. Returns false when one is already running.
    /// The deep pass purges each code's cache once, right before its first
    /// item is refreshed, so every video is re-scraped with fresh data while
    /// an unreached code keeps its cache when the pass is cancelled.
    /// </summary>
    /// <param name="deep"><c>true</c> to re-scrape everything, cache-busting.</param>
    /// <returns><c>true</c> when this call started a new scan.</returns>
    public bool RequestScan(bool deep)
    {
        lock (_runLock)
        {
            return StartPassLocked(deep, callerToken: null) is not null;
        }
    }

    /// <summary>
    /// Starts a pass for a caller that wants to wait for it (the scheduled
    /// task): returns <c>false</c> without starting anything when a pass is
    /// already running. Otherwise the pass gets its own CTS linked to
    /// <paramref name="cancellationToken"/>, coarse progress (0, then
    /// Completed/TotalPending capped below 100, then 100 only on normal
    /// completion) is reported to <paramref name="progress"/>, and the call
    /// returns <c>true</c> once the pass completed normally. A pass that ends
    /// cancelled (through the caller's token or the manual Cancel button)
    /// throws <see cref="OperationCanceledException"/>; a pass that stopped on
    /// an unexpected error throws <see cref="InvalidOperationException"/> so
    /// the scheduled task is marked failed instead of completed.
    /// </summary>
    /// <param name="progress">Progress sink, or <c>null</c> for no progress reports.</param>
    /// <param name="cancellationToken">Token that cancels the pass when cancelled; a pre-cancelled token starts nothing.</param>
    /// <param name="deep"><c>true</c> for a deep (cache-busting) pass; the scheduled task uses the normal pass.</param>
    /// <returns><c>true</c> when this call ran a pass to normal completion; <c>false</c> when a pass was already running.</returns>
    internal async Task<bool> RunScheduledAsync(IProgress<double>? progress, CancellationToken cancellationToken, bool deep = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Task<PassOutcome> pass;
        lock (_runLock)
        {
            var started = StartPassLocked(deep, cancellationToken);
            if (started is null)
            {
                return false;
            }

            pass = started.Value.Pass;
        }

        SafeReport(progress, 0);

        var pollStop = new CancellationTokenSource();
        var poller = progress is null ? null : PollProgressAsync(pass, progress, pollStop.Token);
        PassOutcome outcome;
        try
        {
            outcome = await pass.ConfigureAwait(false);
        }
        finally
        {
            pollStop.Cancel();
            try
            {
                if (poller is not null)
                {
                    try
                    {
                        await poller.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
            finally
            {
                pollStop.Dispose();
            }
        }

        // A cancelled caller token always wins, even when the pass happened to
        // finish its last item at the same moment.
        cancellationToken.ThrowIfCancellationRequested();

        // The per-pass flags are set under the run lock (only for the active
        // pass). They are read only while this awaited pass is still the last
        // one; if a newer pass already started and reset them, the awaited
        // outcome (which is atomic with the pass) stays authoritative.
        bool flaggedCancelled;
        bool flaggedFailed;
        lock (_runLock)
        {
            var stillLast = ReferenceEquals(_running, pass);
            flaggedCancelled = stillLast && _lastPassCancelled;
            flaggedFailed = stillLast && _lastPassFailed;
        }

        if (outcome == PassOutcome.Cancelled || flaggedCancelled)
        {
            throw new OperationCanceledException("JavOrganizer scan was cancelled.", cancellationToken);
        }

        if (outcome == PassOutcome.Failed || flaggedFailed)
        {
            _logger.LogWarning("JavOrganizer scan finished with an unexpected failure; failing the scheduled task");
            throw new InvalidOperationException("JavOrganizer scan stopped unexpectedly; see the plugin log for details.");
        }

        // 100 is reported only after the pass completed normally.
        SafeReport(progress, 100);
        return true;
    }

    /// <summary>
    /// Starts a pass. The caller must hold <see cref="_runLock"/>.
    /// </summary>
    /// <param name="deep"><c>true</c> for a deep pass.</param>
    /// <param name="callerToken">Optional caller token the pass CTS is linked to; <c>null</c> for a manual pass.</param>
    /// <returns>The pass CTS and task, or <c>null</c> when a pass is already running.</returns>
    private (CancellationTokenSource Cts, Task<PassOutcome> Pass)? StartPassLocked(bool deep, CancellationToken? callerToken)
    {
        if (_running is { IsCompleted: false })
        {
            return null;
        }

        // A completed pass normally cleared and disposed its own CTS in
        // RunPassAsync; dispose defensively if anything is left.
        _cts?.Dispose();

        var passCts = callerToken is { } linked
            ? CancellationTokenSource.CreateLinkedTokenSource(linked)
            : new CancellationTokenSource();
        _cts = passCts;

        StartedAt = DateTime.UtcNow;
        IsDeepScan = deep;
        TotalPending = 0;
        Volatile.Write(ref _completedField, 0);
        Volatile.Write(ref _refreshedField, 0);
        Volatile.Write(ref _stillMissingField, 0);
        _lastPassCancelled = false;
        _lastPassFailed = false;

        // No cancellation token on Task.Run: the wrapper must always run so it
        // can clear and dispose this pass's CTS in its finally (even when the
        // caller's token was cancelled right after the pre-check).
        var pass = Task.Run(() => RunPassAsync(deep, passCts), CancellationToken.None);
        _running = pass;
        return (passCts, pass);
    }

    /// <summary>
    /// Runs one pass and then releases this pass's CTS: under the run lock,
    /// only when it is still the current pass, the field is cleared and the
    /// CTS disposed. A newer pass's CTS is never touched.
    /// </summary>
    /// <param name="deep"><c>true</c> for a deep pass.</param>
    /// <param name="passCts">CTS owned by this pass.</param>
    /// <returns>The pass outcome.</returns>
    private async Task<PassOutcome> RunPassAsync(bool deep, CancellationTokenSource passCts)
    {
        try
        {
            return await RunAsync(deep, passCts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_runLock)
            {
                if (ReferenceEquals(_cts, passCts))
                {
                    _cts = null;
                    passCts.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Reports coarse progress for a pass being awaited by the scheduled task:
    /// every 200 ms while the pass runs, percentage = Completed/TotalPending
    /// capped below 100. Never called after the pass completed; 100 is the
    /// scheduled caller's final report.
    /// </summary>
    /// <param name="pass">The pass task being awaited.</param>
    /// <param name="progress">Progress sink.</param>
    /// <param name="stop">Stops the poller when the pass finished.</param>
    /// <returns>A task that completes once polling stops.</returns>
    private async Task PollProgressAsync(Task pass, IProgress<double> progress, CancellationToken stop)
    {
        while (!pass.IsCompleted && !stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(200, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (pass.IsCompleted)
            {
                return;
            }

            var total = TotalPending;
            var percent = total > 0 ? Math.Min(99.0, Completed * 100.0 / total) : 0.0;
            try
            {
                progress.Report(percent);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // A broken progress sink must never fault the poller or mask
                // the pass outcome: stop polling and note it once.
                _logger.LogDebug(ex, "Scheduled scan progress observer failed; progress reporting stopped");
                return;
            }
        }
    }

    /// <summary>
    /// Reports one progress value to an observer, swallowing observer
    /// failures (including a throwing <see cref="IProgress{T}.Report"/>
    /// implementation) so a bad sink can never fail or mask the awaited pass.
    /// </summary>
    /// <param name="progress">Progress sink, or <c>null</c>.</param>
    /// <param name="value">Percentage to report.</param>
    private void SafeReport(IProgress<double>? progress, double value)
    {
        if (progress is null)
        {
            return;
        }

        try
        {
            progress.Report(value);
        }
        catch (OperationCanceledException)
        {
            // Observer-driven cancellation is ignored: the pass outcome and
            // the caller's token decide.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Scheduled scan progress observer failed");
        }
    }

    /// <summary>
    /// Cancels the running scan, if any. The CTS is read under the run lock
    /// and cancelled outside it, so cancellation callbacks can never run while
    /// the lock is held.
    /// </summary>
    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_runLock)
        {
            cts = _cts;
        }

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
            // The pass finished and disposed its CTS in between; nothing to do.
        }
    }

    /// <summary>
    /// Lists every video in the library together with its parseable
    /// product code (path first, item name as fallback — items without a
    /// usable path were silently skipped before, which is one reason some
    /// videos never scraped).
    /// </summary>
    /// <returns>Videos with their extracted codes; videos without codes are absent.</returns>
    private List<(BaseItem Item, string Code)> ListVideosWithCodes()
    {
        if (_videoListerOverride is not null)
        {
            return _videoListerOverride();
        }

        var query = new InternalItemsQuery
        {
            Recursive = true,
            IsFolder = false,
            IncludeItemTypes = [BaseItemKind.Video, BaseItemKind.Movie]
        };

        var items = JavApiCompat.GetItemList(_libraryManager, query).ToList();
        var result = new List<(BaseItem, string)>(items.Count);
        foreach (var item in items)
        {
            if (item is null)
            {
                continue;
            }

            var code = JavCodeParser.ExtractCode(item.Path) ?? JavCodeParser.ExtractCode(item.Name);
            if (code is not null)
            {
                result.Add((item, code));
            }
        }

        return result;
    }

    /// <summary>
    /// Scans the library for videos that need a metadata refresh and
    /// refreshes them in parallel. Mirrors the startup auto-scan exactly.
    /// </summary>
    /// <param name="deep"><c>true</c> to purge caches and re-scrape everything.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<PassOutcome> RunAsync(bool deep, CancellationToken ct)
    {
        var outcome = PassOutcome.Completed;
        try
        {
            var videos = ListVideosWithCodes();
            if (videos.Count == 0)
            {
                _logger.LogInformation("JavOrganizer scan: no videos with parseable JAV codes found in the library");
                return PassOutcome.Completed;
            }

            List<(BaseItem Item, string Code)> pendingVideos;
            if (deep)
            {
                // Deep pass: every video with a code. Each code's cache is
                // purged once, right before its first item's refresh (not
                // upfront), so cancelling the pass keeps the cache — and the
                // library — fully intact for everything not yet reached.
                pendingVideos = videos;
            }
            else
            {
                // Normal pass — deliberately the *only* pass that respects
                // existing work. See <see cref="NeedsScrape"/> for exactly
                // what gets queued and, just as importantly, what does not.
                var wantEnglish = Plugin.EffectiveConfiguration.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
                pendingVideos = videos
                    .Where(v => NeedsScrape(v.Item, v.Code, wantEnglish, _logger))
                    .ToList();

                if (wantEnglish)
                {
                    // Fix the visible problem first: a library backlog can hold
                    // hundreds of never-scraped items, and in library order the
                    // Japanese-titled ones that a rescan is meant to fix would
                    // wait behind all of them. Stable sort keeps the rest in
                    // library order.
                    pendingVideos = pendingVideos
                        .OrderByDescending(v => IsJapaneseTitled(v.Item))
                        .ToList();
                }

                _logger.LogInformation(
                    "JavOrganizer scan: {Total} videos in the library, {Pending} need JavOrganizer metadata",
                    videos.Count,
                    pendingVideos.Count);
            }

            var pending = pendingVideos.Select(v => v.Item).ToList();
            TotalPending = pending.Count;
            if (TotalPending == 0)
            {
                return PassOutcome.Completed;
            }

            // One group per normalized code: every item sharing a code is
            // handled by the same worker in order, so the code is scraped once
            // (the first item fills the cache, the rest refresh from it) and a
            // deep pass purges it once. TotalPending stays the number of items
            // so progress is measured in items, not codes.
            var groups = GroupByCode(pendingVideos);
            if (deep)
            {
                _logger.LogInformation(
                    "JavOrganizer deep scan: re-scraping all {Count} videos across {Codes} codes (cache purged once per code)",
                    TotalPending,
                    groups.Count);
            }
            else
            {
                _logger.LogInformation(
                    "JavOrganizer scan: {Pending} videos across {Codes} distinct codes queued",
                    TotalPending,
                    groups.Count);
            }

            // Negative-cache sweep (normal pass only). A normal scan clears
            // only expired markers: a fresh "not found" stays honored until
            // NegativeCacheHours ends (zero hours disables negative caching,
            // so markers are cleared). A deep pass never sweeps upfront: each
            // worker purges its group's code and marker just before the first
            // item's refresh, so cancelling the pass leaves the cache and
            // negative markers of unreached codes intact.
            if (!deep)
            {
                var swept = JavCache.SweepNegativeMarkersFor(pending, _logger, includeFresh: false);
                if (swept > 0)
                {
                    _logger.LogInformation("JavOrganizer scan: cleared {Count} stale not-found markers for another attempt", swept);
                }
            }

            // The refresh options need the directory service; the offline test
            // seam replaces the whole refresh call, so they are only built when
            // the real refresh is used.
            var options = _refreshItemOverride is null ? CreateRefreshOptions() : null!;

            var maxConcurrent = Math.Clamp(Plugin.EffectiveConfiguration.MaxConcurrentScrapes, 1, 32);
            var workerCount = Math.Min(maxConcurrent, groups.Count);
            _logger.LogInformation(
                "JavOrganizer {Mode}scan running with {Workers} parallel workers, up to {Sites} sites per code",
                deep ? "deep" : "normal",
                workerCount,
                Math.Clamp(Plugin.EffectiveConfiguration.MaxSitesPerScrape, 1, 20));

            var queue = new ConcurrentQueue<ScanGroup>(groups);
            var workers = Enumerable.Range(0, workerCount)
                .Select(_ => WorkerAsync(queue, options, ct, deep))
                .ToArray();

            await Task.WhenAll(workers).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                outcome = PassOutcome.Cancelled;
            }
            else
            {
                _logger.LogInformation(
                    "JavOrganizer {Mode}scan finished: {Total} items processed, {Refreshed} refreshed with metadata, {Missing} still without",
                    deep ? "deep" : "normal",
                    Completed,
                    Refreshed,
                    StillMissing);
            }
        }
        catch (OperationCanceledException)
        {
            outcome = PassOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            outcome = PassOutcome.Failed;
            _logger.LogWarning(ex, "JavOrganizer scan stopped unexpectedly");
        }
        finally
        {
            // The indicator must not point at a stale item once the pass ends.
            _currentItem = null;
        }

        if (outcome == PassOutcome.Cancelled)
        {
            lock (_runLock)
            {
                _lastPassCancelled = true;
            }

            _logger.LogInformation("JavOrganizer scan cancelled after {Completed}/{Total} items", Completed, TotalPending);
        }
        else if (outcome == PassOutcome.Failed)
        {
            lock (_runLock)
            {
                _lastPassFailed = true;
            }
        }

        return outcome;
    }

    /// <summary>
    /// Groups pending videos by normalized product code, preserving the
    /// first-occurrence order of codes and the order of items inside each
    /// group. Variants such as "dup-001", "DUP-001" and "DUP-0001" normalize
    /// to the same key and share one group. An item whose code cannot be
    /// normalized gets its own group keyed by its item id, so distinct
    /// unparseable items are never merged.
    /// </summary>
    /// <param name="pending">Pending videos with their extracted codes.</param>
    /// <returns>The scan groups in queue order.</returns>
    private static List<ScanGroup> GroupByCode(IEnumerable<(BaseItem Item, string Code)> pending)
    {
        var groups = new List<ScanGroup>();
        var byKey = new Dictionary<string, List<BaseItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, code) in pending)
        {
            var normalized = JavCodeParser.Normalize(code);
            var key = normalized.Length > 0 ? normalized : "item:" + item.Id.ToString("N");
            if (!byKey.TryGetValue(key, out var items))
            {
                items = [];
                byKey[key] = items;
                groups.Add(new ScanGroup(normalized, items));
            }

            items.Add(item);
        }

        return groups;
    }

    /// <summary>Builds the refresh options for a real pass.</summary>
    /// <returns>The metadata refresh options.</returns>
    private MetadataRefreshOptions CreateRefreshOptions()
        => new(_directoryService)
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
            ReplaceAllMetadata = true,
            ReplaceAllImages = true,
            IsAutomated = true,
            ForceSave = false
        };

    /// <summary>Refreshes one item, through the test seam when one was supplied.</summary>
    /// <param name="item">Item to refresh.</param>
    /// <param name="options">Refresh options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The refresh task.</returns>
    private Task RefreshItemAsync(BaseItem item, MetadataRefreshOptions options, CancellationToken ct)
        => _refreshItemOverride is not null
            ? _refreshItemOverride(item, options, ct)
            : item.RefreshMetadata(options, ct);

    /// <summary>
    /// Decides whether an item needs a metadata scrape in a normal pass —
    /// and, just as importantly, which items are left alone.
    /// </summary>
    /// <remarks>
    /// Queued:
    /// <list type="bullet">
    /// <item>never scraped by the plugin (no provider id),</item>
    /// <item>scraped so thinly that it shows no date and no cover, while the
    /// cached record's bounded thin-retry budget is unspent (a spent thin
    /// budget is decided here and does not fall through to any other check),</item>
    /// <item>scraped with a title and cover but no cast at all, while its
    /// bounded cast-repair budget is unspent — such a record looks complete,
    /// so nothing else would ever ask the sites for the performers again,</item>
    /// <item>missing genres, a studio or the overview, but only once its
    /// cached scrape has aged out — if the sites were asked recently and had
    /// no genres for the code, the cached record is still the answer and
    /// queueing again would re-scrape already-fetched metadata,</item>
    /// <item>titled in Japanese while the plugin language is English, so one
    /// refresh can upgrade it — only while the cached record's bounded
    /// language-retry budget is unspent.</item>
    /// </list>
    /// Left alone: an item whose cached scrape is still within its TTL. That
    /// record is the authoritative answer for the code, whatever the item
    /// currently shows, so it is never re-fetched until it ages out — except
    /// for the three bounded repairs above: a thin record, a title that still
    /// needs the configured language, and a record whose cast-repair budget
    /// is not yet spent. Each repair is queued only while its counter in the
    /// cached record is below its bound. The deep pass is the explicit escape
    /// hatch that ignores all of this.
    /// </remarks>
    /// <param name="item">The library item.</param>
    /// <param name="code">The product code parsed from the item.</param>
    /// <param name="wantEnglish">Whether the plugin language is English.</param>
    /// <param name="logger">Logger for cache diagnostics; <c>null</c> is fine.</param>
    /// <returns><c>true</c> when the item should be scraped now.</returns>
    internal static bool NeedsScrape(BaseItem item, string code, bool wantEnglish, ILogger? logger = null)
    {
        if (!item.ProviderIds.TryGetValue(JavMetadataProvider.ProviderIdKey, out _))
        {
            // Never scraped by the plugin.
            return true;
        }

        if (IsTitleOnly(item))
        {
            // Title-only items are re-queued only while the cached record's
            // thin-retry budget is unspent. Once spent, the thin record is
            // served as-is and the decision ends here: falling through to the
            // language/cast/sparse checks would queue the item again on every
            // scan (or as soon as the cache TTL lapses), defeating the bound.
            return ThinRepairDue(code, logger);
        }

        if (wantEnglish && IsJapaneseTitled(item))
        {
            // Queue for a language upgrade only while that bounded budget is
            // unspent. A spent (or no-longer-needed) language retry must not
            // re-queue the item on every scan.
            if (LanguageRepairDue(code, logger))
            {
                return true;
            }
        }

        if (IsCastRepairDue(code, logger))
        {
            return true;
        }

        return IsSparselyScraped(item)
            && !JavCache.IsStillValid(JavCodeParser.Normalize(code));
    }

    /// <summary>
    /// Reports whether a title-only item should be queued again: its cached
    /// record still has thin-retry budget left, or the cached record is
    /// substantive (a refresh can apply it to the item), or no cached record
    /// exists to judge (a refresh can rebuild it; a fresh negative marker
    /// makes the provider skip the sites without network). A thin record whose
    /// budget is spent, or an item with no parseable code, is left alone.
    /// </summary>
    /// <param name="code">The product code parsed from the item.</param>
    /// <param name="logger">Logger for cache diagnostics, or <c>null</c>.</param>
    /// <returns><c>true</c> when the thin repair should be queued.</returns>
    private static bool ThinRepairDue(string code, ILogger? logger)
    {
        var normalized = JavCodeParser.Normalize(code);
        if (normalized.Length == 0)
        {
            // A provider id with no parseable code cannot be matched to a
            // cached record; queueing it every scan would never heal it.
            return false;
        }

        var diagnostics = logger ?? NullLogger.Instance;
        if (JavCache.IsRecentlyNotFound(normalized, diagnostics))
        {
            return false;
        }

        var cached = JavCache.TryRead(normalized, diagnostics);
        return cached is null || !JavMetadataProvider.ThinRetryExhausted(cached);
    }

    /// <summary>
    /// Reports whether a CJK-titled item should be queued for a language
    /// upgrade: its cached record still owes a language retry within the
    /// bounded budget, or no cached record exists to judge (a refresh can
    /// rebuild it). A spent budget, or a cached record whose title already
    /// satisfies the configured language, is not queued.
    /// </summary>
    /// <param name="code">The product code parsed from the item.</param>
    /// <param name="logger">Logger for cache diagnostics, or <c>null</c>.</param>
    /// <returns><c>true</c> when a language retry should be queued.</returns>
    private static bool LanguageRepairDue(string code, ILogger? logger)
    {
        var normalized = JavCodeParser.Normalize(code);
        if (normalized.Length == 0)
        {
            return false;
        }

        var diagnostics = logger ?? NullLogger.Instance;
        if (JavCache.IsRecentlyNotFound(normalized, diagnostics))
        {
            return false;
        }

        var cached = JavCache.TryRead(normalized, diagnostics);
        return cached is null || JavMetadataProvider.LanguageRetryPending(cached);
    }

    /// <summary>
    /// Reports whether the cached record for the code carries no cast even
    /// though its bounded repair budget is unspent. Such a record has a
    /// title, a cover and genres, so every other condition treats it as
    /// complete and the item is never queued again — which is how a library
    /// ends up with titles but no actress collections. The counter in the
    /// record stops a title no site credits from being re-fetched forever.
    /// </summary>
    /// <param name="code">The product code parsed from the item.</param>
    /// <param name="logger">Logger for cache diagnostics, or <c>null</c>.</param>
    /// <returns><c>true</c> when the sites should be asked for the cast again.</returns>
    private static bool IsCastRepairDue(string code, ILogger? logger)
    {
        var normalized = JavCodeParser.Normalize(code);
        if (normalized.Length == 0)
        {
            return false;
        }

        var diagnostics = logger ?? NullLogger.Instance;

        // A fresh not-found marker means the sites were asked recently and had
        // nothing at all for the code, so queueing it again would only make the
        // refresh re-read that marker. The repair resumes once it expires.
        return !JavCache.IsRecentlyNotFound(normalized, diagnostics)
            && JavCache.TryRead(normalized, diagnostics) is { } cached
            && JavMetadataProvider.CastRepairPending(cached);
    }

    /// <summary>
    /// Reports whether an item carries a JavOrganizer scrape that produced
    /// nothing but a name — the "shows only title" state. Such items are
    /// re-scraped by the normal scan so they heal automatically.
    /// </summary>
    private static bool IsTitleOnly(BaseItem item)
    {
        // Items without the provider id are already pending by the first
        // condition; this is about scraped-but-empty items.
        if (!item.ProviderIds.TryGetValue(JavMetadataProvider.ProviderIdKey, out _))
        {
            return false;
        }

        try
        {
            return !item.PremiereDate.HasValue && !item.HasImage(ImageType.Primary);
        }
        catch (Exception)
        {
            // Image inspection may fail for exotic items; treat as fine.
            return false;
        }
    }

    /// <summary>
    /// Reports whether an item carries a JavOrganizer scrape that is missing
    /// the fields a complete scrape always produces — genres, studios and the
    /// overview block. A scrape can come back partial (a site answers with a
    /// title and cast but nothing else), and because such an item already has
    /// a provider id neither of the other conditions ever revisits it, so the
    /// gaps persisted forever even though the sites still hold the data.
    /// </summary>
    /// <remarks>
    /// Re-scraping these is cheap and self-limiting: the metadata provider
    /// serves a substantive cached record without touching the network, so an
    /// item the sites genuinely have no genres for is looked up once and then
    /// answered from cache on every later pass.
    /// </remarks>
    /// <param name="item">The library item to inspect.</param>
    /// <returns><c>true</c> when the scraped metadata is incomplete.</returns>
    internal static bool IsSparselyScraped(BaseItem item)
    {
        // Items without the provider id are already pending by the first
        // condition; this is about items that were scraped but thinly.
        if (!item.ProviderIds.TryGetValue(JavMetadataProvider.ProviderIdKey, out _))
        {
            return false;
        }

        try
        {
            // Genres are the reliable signal: the plugin always writes the
            // overview and a studio when a scrape provides them, but a site
            // that only knows a title and a cast yields none of the three.
            return item.Genres.Length == 0
                || item.Studios.Length == 0
                || string.IsNullOrWhiteSpace(item.Overview);
        }
        catch (Exception)
        {
            // Metadata inspection may fail for exotic items; treat as fine.
            return false;
        }
    }

    /// <summary>
    /// Reports whether an item's display name contains any Japanese (CJK)
    /// characters while the plugin language is English. A fully-English
    /// library has none, so even one CJK character — a short "同棲 LOVE
    /// STORY" style title is mostly Latin — marks the item for one English
    /// retry on the scheduled scans.
    /// </summary>
    private static bool IsJapaneseTitled(BaseItem item)
    {
        var name = item.Name;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var ch in name)
        {
            if (ch is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// One worker of the parallel scan pool: pulls code groups off the shared
    /// queue and refreshes every item of a group sequentially, updating the
    /// shared progress counters per item as it goes. Between items the worker
    /// honors the global adaptive pressure: when sites have been pushing back
    /// (429s, bans), the worker pauses briefly so the engine as a whole eases
    /// off; when everything is healthy it moves at full speed with no added
    /// delay. In a deep pass the group's cache (and negative marker) is
    /// purged once, immediately before the group's first item is refreshed,
    /// so a cancelled pass leaves every code not yet reached untouched.
    /// </summary>
    /// <param name="queue">Shared queue of code groups awaiting refresh.</param>
    /// <param name="options">Refresh options shared by all workers.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="deep"><c>true</c> to purge each group's code once before its first item.</param>
    /// <returns>The number of items this worker refreshed.</returns>
    private async Task<int> WorkerAsync(ConcurrentQueue<ScanGroup> queue, MetadataRefreshOptions options, CancellationToken ct, bool deep)
    {
        var refreshed = 0;
        while (!ct.IsCancellationRequested && queue.TryDequeue(out var group))
        {
            // Deep pass: purge this code's cache and negative marker once,
            // right before its first item is refreshed. A group the pass never
            // reaches keeps its cache and marker (cancellation safety).
            var deepCode = group.Code;
            if (deep && deepCode.Length > 0)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                JavCache.Purge(deepCode);
                _purgeObserver?.Invoke(deepCode);
            }

            foreach (var item in group.Items)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    // Ease off when the sites have recently pushed back; a no-op
                    // at full speed when everything is healthy.
                    await AdaptiveThrottle.MaybePauseAsync(ct).ConfigureAwait(false);

                    // Publish where the pass is, for the live progress indicator.
                    _currentItem = item.Name;

                    await RefreshItemAsync(item, options, ct).ConfigureAwait(false);
                    refreshed++;

                    // A successful refresh leaves the provider id behind;
                    // anything without it stays counted as missing.
                    if (item.ProviderIds.TryGetValue(JavMetadataProvider.ProviderIdKey, out _))
                    {
                        Interlocked.Increment(ref _refreshedField);
                    }
                    else
                    {
                        Interlocked.Increment(ref _stillMissingField);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Scan refresh failed for '{Name}'", item.Name);
                    Interlocked.Increment(ref _stillMissingField);
                }
                finally
                {
                    Interlocked.Increment(ref _completedField);
                }
            }
        }

        return refreshed;
    }
}
