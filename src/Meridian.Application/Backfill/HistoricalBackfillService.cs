using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Threading;
using Meridian.Core.Config;
using Meridian.Core.Exceptions;
using Meridian.Core.Logging;
using Meridian.Application.Monitoring;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Platform.Tracing;
using Meridian.ProviderSdk;
using Serilog;
using Meridian.Contracts.Monitoring;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Pipeline;
using Meridian.Storage.Backfill;

namespace Meridian.Application.Backfill;

/// <summary>
/// Orchestrates historical backfills from free/public data providers into the storage pipeline.
/// </summary>
public sealed class HistoricalBackfillService : IDisposable
{
    private readonly IReadOnlyDictionary<string, IHistoricalDataProvider> _providers;
    private readonly ILogger _log;
    private readonly IEventMetrics _metrics;
    private readonly BackfillJobsConfig _jobsConfig;
    private readonly BackfillStatusStore? _checkpointStore;
    private readonly Meridian.Contracts.SecurityMaster.IHistoricalSymbolTimelineResolver? _symbolTimelineResolver;
    private readonly TimeZoneInfo _intradaySessionTimeZone;
    private readonly IReadOnlyDictionary<string, ProviderValidationProfile>? _validationProfiles;
    private readonly IDisposable? _ownedProvider;

    public HistoricalBackfillService(
        IEnumerable<IHistoricalDataProvider> providers,
        ILogger? logger = null,
        IEventMetrics? metrics = null,
        BackfillJobsConfig? jobsConfig = null,
        BackfillStatusStore? checkpointStore = null,
        Meridian.Contracts.SecurityMaster.IHistoricalSymbolTimelineResolver? symbolTimelineResolver = null,
        TimeZoneInfo? intradaySessionTimeZone = null,
        IReadOnlyDictionary<string, ProviderValidationProfile>? validationProfiles = null,
        IDisposable? ownedProvider = null)
    {
        _providers = providers.ToDictionary(p => p.Name.ToLowerInvariant());
        _log = logger ?? LoggingSetup.ForContext<HistoricalBackfillService>();
        _metrics = metrics ?? new DefaultEventMetrics();
        _jobsConfig = jobsConfig ?? new BackfillJobsConfig();
        _checkpointStore = checkpointStore;
        _symbolTimelineResolver = symbolTimelineResolver;
        _validationProfiles = validationProfiles;
        // The current intraday backfill providers serve US equity sessions. Keep the
        // session zone explicit so other markets can supply their own date convention.
        _intradaySessionTimeZone = intradaySessionTimeZone ?? TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        _ownedProvider = ownedProvider;
    }

    public IReadOnlyCollection<IHistoricalDataProvider> Providers => _providers.Values.ToList();

    /// <summary>
    /// On-demand, read-only reconciliation of one closed range of US stock minutes.
    /// Does not advance coverage checkpoints, issue repairs or change a sealed dataset.
    /// </summary>
    public async Task<StreamingReconciliationReceipt> ReconcilePolygonMinutesAsync(
        Meridian.Storage.StorageOptions storage, string symbol, DateTimeOffset from, DateTimeOffset toExclusive,
        bool delayedFeed = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (!_providers.TryGetValue("polygon", out var selected) || selected is not PolygonHistoricalDataProvider provider)
            throw new InvalidOperationException("Polygon historical data is not configured.");
        var session = StreamingMinuteReconciliation.ValidateRange(from, toExclusive, ObservationClock.GetUtcNow());
        return await ReconcileMinutesAsync(storage, provider, symbol, from, toExclusive, delayedFeed,
            token => provider.AcquireRawMinutesAsync(symbol, session, token), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Compare stored Alpaca stock bars to explicit raw historical reads on the same feed.
    /// A delayed SIP stream must be requested explicitly and must have had time to arrive.
    /// </summary>
    public async Task<StreamingReconciliationReceipt> ReconcileAlpacaMinutesAsync(
        Meridian.Storage.StorageOptions storage, string symbol, DateTimeOffset from, DateTimeOffset toExclusive,
        bool delayedSip = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (!_providers.TryGetValue("alpaca", out var selected) || selected is not AlpacaHistoricalDataProvider provider)
            throw new InvalidOperationException("Alpaca historical data is not configured.");
        var now = ObservationClock.GetUtcNow();
        HistoricalMinuteRequest.ValidateRange(from, toExclusive, now, UsEquityTradeDate.ResolveAlpaca);
        if (provider.HistoricalFeed is not ("iex" or "sip") || delayedSip && provider.HistoricalFeed != "sip")
            throw new InvalidOperationException("The configured historical feed cannot reconcile this Alpaca stream.");
        if (delayedSip && now - toExclusive < TimeSpan.FromMinutes(15))
            throw new ArgumentException("Delayed SIP requires a range that ended at least 15 minutes ago.", nameof(toExclusive));
        return await ReconcileMinutesAsync(storage, provider, symbol, from, toExclusive, delayedSip,
            token => provider.AcquireRawMinutesAsync(symbol, from, toExclusive, token), ct).ConfigureAwait(false);
    }

    private async Task<StreamingReconciliationReceipt> ReconcileMinutesAsync(
        Meridian.Storage.StorageOptions storage, IHistoricalDataProvider provider, string symbol,
        DateTimeOffset from, DateTimeOffset toExclusive, bool delayedFeed,
        Func<CancellationToken, Task<(IReadOnlyList<AdjustedHistoricalBar> Bars, HistoricalAcquisitionAttestation Attestation)>> acquire,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        HistoricalAcquisitionAttestation? acquisition = null;
        async Task<IReadOnlyList<AdjustedHistoricalBar>> Fetch(CancellationToken token)
        {
            var result = await acquire(token).ConfigureAwait(false);
            acquisition = result.Attestation;
            return result.Bars;
        }
        var admission = DirectRoutingAdmission;
        var bars = await FetchWithQuotaAsync(provider, () => admission is null ? Fetch(ct) :
            admission.FetchPinnedAsync(provider, symbol, Fetch, CaptureRoutingAttempt, ct), admission is null, ct)
            .ConfigureAwait(false);
        if (provider is AlpacaHistoricalDataProvider alpaca)
            return await StreamingMinuteReconciliation.CompareAlpacaAndRetainAsync(storage, symbol.Trim().ToUpperInvariant(),
                from, toExclusive, delayedFeed ? "delayed_sip" : alpaca.HistoricalFeed, bars, acquisition!, ct).ConfigureAwait(false);
        return await StreamingMinuteReconciliation.CompareAndRetainAsync(storage, symbol.Trim().ToUpperInvariant(),
            from, toExclusive, delayedFeed, bars, acquisition!, ct).ConfigureAwait(false);
    }

    /// <summary>Calendar evidence for instruments whose listing is known to the host.</summary>
    public Func<string, DateOnly, DateOnly, CancellationToken, Task<HistoricalSessionSchedule?>>? ResolveSessionsAsync { get; init; }
    public Func<string, MarketDataInputEvidence?>? CaptureInputEvidence { get; init; }

    internal BackfillRoutingAdmission? DirectRoutingAdmission { get; init; }
    internal Action<BackfillRoutingAttempt>? CaptureRoutingAttempt { get; init; }
    internal Func<IHistoricalDataProvider, int>? ResolveRoutingPriority { get; init; }

    // Queued work shares durable coverage, while progress belongs to its own job receipt.
    internal bool PublishCheckpointStatus { get; init; } = true;

    internal TimeProvider ObservationClock { get; init; } = TimeProvider.System;

    private static string SanitizeLogText(string? value) =>
        (value ?? string.Empty).Replace('\r', '_').Replace('\n', '_');

    private static string? FormatLogDate(DateOnly? value) =>
        value is { } date ? SanitizeLogText(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) : null;

    public void Dispose() => _ownedProvider?.Dispose();

    /// <summary>Operator declarations for compiled providers, used when a request carries a source policy.</summary>
    public IReadOnlyList<HistoricalSourceDeclarationConfig>? SourceDeclarations { get; init; }

    /// <summary>
    /// The provider a run uses: the named provider, or — when the request carries a
    /// <see cref="BackfillRequest.SourcePolicy"/> — a gate over the sources the policy may use.
    /// A named composite contributes its underlying providers; any other named provider is the only
    /// candidate, so the policy confirms or refuses it.
    /// </summary>
    internal IHistoricalDataProvider ResolveRunProvider(BackfillRequest request)
    {
        var provider = _providers[request.Provider.ToLowerInvariant()];
        if (request.SourcePolicy is not { } policy)
            return provider;

        IReadOnlyCollection<IHistoricalDataProvider> sources = provider is CompositeHistoricalDataProvider composite
            ? composite.Providers
            : [provider];
        return new SourcePolicyHistoricalDataProvider(provider.Name, sources, policy, SourceDeclarations, _log)
        {
            ResolveExpectedSessionsAsync = ResolveSessionsAsync is { } resolve
                ? async (symbol, from, to, ct) => (await resolve(symbol, from, to, ct).ConfigureAwait(false))?.Sessions
                : null
        };
    }

    // Budget planning keeps the adapter's quota, but must count the same
    // missing sessions as policy routing and interruption recovery.
    internal string ResolveCheckpointFeed(BackfillRequest request) =>
        IntradayBackfillCoverage.CheckpointFeed(request.Granularity, ResolveRunProvider(request));

    internal BackfillProvenanceCapture DescribeRoute(BackfillRequest request) => DescribeRoute(request, ResolveRunProvider(request));

    private BackfillProvenanceCapture DescribeRoute(BackfillRequest request, IHistoricalDataProvider routed) => new(
        routed, request.Granularity,
        !request.Granularity.IsIntraday() && request.From.HasValue && _symbolTimelineResolver is not null,
        resolveStaleToleranceDays: ResolveStaleToleranceDays, resolvePriority: ResolveRoutingPriority)
    { SourceDeclarations = SourceDeclarations };

    private int ResolveStaleToleranceDays(string provider) =>
        ProviderValidationProfile.ResolveProfiles(_validationProfiles, provider).StaleToleranceDays;

    public void ValidateRequest(BackfillRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var symbols = BackfillSymbolNormalizer.Normalize(request.Symbols);
        if (symbols.Length == 0)
            throw new InvalidOperationException("At least one symbol is required for backfill.");

        if (!_providers.TryGetValue(request.Provider.ToLowerInvariant(), out var provider))
            throw new InvalidOperationException($"Unknown backfill provider '{request.Provider}'.");

        if (request.SourcePolicy is { } policy)
        {
            var problems = policy.Validate();
            if (problems.Count > 0)
                throw new InvalidOperationException($"Invalid source policy: {string.Join(" ", problems)}");
            if (request.Granularity != DataGranularity.Daily)
                throw new InvalidOperationException("A source policy applies to daily bars only.");
        }

        if (!request.Granularity.IsIntraday())
            return;

        if (provider is not IHistoricalAggregateBarProvider aggregateProvider)
        {
            throw new InvalidOperationException(
                $"Provider '{provider.DisplayName}' does not support {request.Granularity.ToDisplayName()} intraday backfill.");
        }

        if (!aggregateProvider.SupportedGranularities.Contains(request.Granularity))
        {
            var supported = string.Join(", ", aggregateProvider.SupportedGranularities.Select(g => g.ToDisplayName()));
            throw new InvalidOperationException(
                $"Provider '{provider.DisplayName}' does not support {request.Granularity.ToDisplayName()} backfill. " +
                $"Supported granularities: {supported}.");
        }
    }

    public async Task<BackfillResult> RunAsync(BackfillRequest request, EventPipeline pipeline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(pipeline);

        var started = ObservationClock.GetUtcNow();
        var symbols = BackfillSymbolNormalizer.Normalize(request.Symbols);
        ValidateRequest(request);
        var provider = ResolveRunProvider(request);
        var aggregateProvider = provider as IHistoricalAggregateBarProvider;
        var observation = HistoricalBackfillRequestScope.Current;
        var composite = provider as CompositeHistoricalDataProvider;
        var provenance = DescribeRoute(request, provider);
        if (provider is SourcePolicyHistoricalDataProvider gate)
            gate.Resolved += result => provenance.RecordResolution(gate, result);
        await using var receiptLease = _checkpointStore is not null
            ? await _checkpointStore.Batches.AcquireRunLeaseAsync(ct).ConfigureAwait(false)
            : null;
        var pipelineAtStart = pipeline.GetStatistics();

        // Resume skips only dates recorded as durably written by this provider and feed. A
        // date-only checkpoint (symbol + granularity) cannot say which provider wrote it or where
        // its range started, so it is never used to skip or advance.
        var coverageFeed = provider.CoverageFeed;
        var isIntraday = request.Granularity.IsIntraday();
        var checkpointFeed = IntradayBackfillCoverage.CheckpointFeed(request.Granularity, provider);
        var retainedCoverage = _checkpointStore?.TryReadSymbolCoverage(request.Granularity, provider.Name, checkpointFeed);
        var checksDailyWindows = request.Granularity == DataGranularity.Daily && checkpointFeed != coverageFeed;
        var unverifiedCoverage = checksDailyWindows
            ? _checkpointStore?.TryReadSymbolCoverage(request.Granularity, provider.Name, coverageFeed)
            : null;
        if (request.ResumeFromCheckpoint && _checkpointStore is not null)
        {
            if (retainedCoverage is { Count: > 0 })
            {
                _log.Information(
                    "Resume mode: verified coverage loaded for {Count} symbols ({Granularity}, {Provider}, feed {Feed})",
                    retainedCoverage.Count,
                    request.Granularity.ToDisplayName(),
                    provider.Name,
                    coverageFeed);
            }
            else if (_checkpointStore.TryReadSymbolCheckpoints(request.Granularity) is { Count: > 0 } legacyCheckpoints)
            {
                _log.Information(
                    "Resume mode: {Count} date-only checkpoints exist for {Granularity} but no verified coverage for {Provider} (feed {Feed}); the requested range will be fetched",
                    legacyCheckpoints.Count,
                    request.Granularity.ToDisplayName(),
                    provider.Name,
                    coverageFeed);
            }
        }
        else if (_checkpointStore is not null && PublishCheckpointStatus)
        {
            await _checkpointStore.ResetSymbolCheckpointStatusAsync(request.Granularity, ct).ConfigureAwait(false);
        }

        // Determine concurrency: per-request override → config default (floor: 1)
        int maxConcurrent = Math.Max(1, request.MaxConcurrentSymbols ?? _jobsConfig.MaxConcurrentRequests);

        // Normalise the priority map once (case-insensitive keys)
        Dictionary<string, int>? normalizedPriorities = null;
        if (request.SymbolPriorities is { Count: > 0 })
        {
            normalizedPriorities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in request.SymbolPriorities)
                normalizedPriorities[k] = v;
        }

        // Sort by priority when a map is supplied; otherwise preserve input order
        IEnumerable<string> ordered = normalizedPriorities is not null
            ? symbols.OrderBy(s => normalizedPriorities.TryGetValue(s, out var p) ? p : 0)
            : symbols;
        var sortedSymbols = ordered.ToArray();

        // Thread-safe accumulators
        long barsWritten = 0;
        var failedSymbols = new ConcurrentBag<string>();
        var errorMessages = new ConcurrentBag<string>();
        var skippedSymbols = new ConcurrentBag<string>();
        var validationSignals = new ConcurrentBag<SymbolValidationSignal>();
        var retainedBatches = new ConcurrentBag<BackfillBatchReceipt>();
        // Fetches remain concurrent. Keep a receipt's admission and flush together so a later
        // interrupted fetch cannot erase an earlier durable batch or share its pipeline counters.
        using var batchCommit = new SemaphoreSlim(1);

        // The sorted array is the queue. Admission and throttle updates share
        // a short lock. Surplus workers retire after completing in-flight work.
        var admission = new object();
        int workerCount = Math.Min(maxConcurrent, sortedSymbols.Length);
        int currentConcurrency = workerCount;
        int activeWorkers = 0;
        int nextSymbol = 0;

        async Task RunWorkerAsync()
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string symbol;
                lock (admission)
                {
                    if (activeWorkers >= currentConcurrency || nextSymbol == sortedSymbols.Length)
                        return;
                    activeWorkers++;
                    symbol = sortedSymbols[nextSymbol++];
                }

                try
                {
                    await ProcessSymbolAsync(symbol, ct).ConfigureAwait(false);
                }
                finally
                {
                    lock (admission)
                        activeWorkers--;
                }
            }
        }

        async Task ProcessSymbolAsync(string symbol, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var schedule = ResolveSessionsAsync is { } resolve && request.From is { } start && request.To is { } end
                    ? await resolve(symbol, start, end, ct).ConfigureAwait(false)
                    : null;

                // Fetch only the parts of the requested range that verified coverage does not
                // contain: dates before it, gaps inside it, and dates after it.
                var coveredRanges = retainedCoverage?.GetValueOrDefault(symbol) ?? [];
                var priorCoverage = coveredRanges;
                var pending = BackfillQuotaPlanner.PendingRepricing(request, provider, _checkpointStore, symbol, ct);
                IReadOnlyList<(DateOnly? From, DateOnly? To)> fetchRanges = [(request.From, request.To)];
                DateOnly? newestCoveredDate = null;
                if (request.ResumeFromCheckpoint && coveredRanges.Count > 0 && pending is null)
                {
                    fetchRanges = BackfillCoverageMath.Missing(request.From, request.To, coveredRanges);
                    var coveredInRequest = coveredRanges
                        .Where(range => (!request.To.HasValue || range.From <= request.To.Value) &&
                                        (!request.From.HasValue || range.To >= request.From.Value))
                        .ToArray();
                    if (coveredInRequest.Length > 0)
                        newestCoveredDate = coveredInRequest.Max(static range => range.To);

                    if (fetchRanges.Count == 0)
                    {
                        var coveredBars = coveredInRequest.Sum(static range => range.Bars);
                        _log.Debug("Skipping {Symbol}: requested range is fully covered through {CoveredThrough}", symbol, newestCoveredDate);
                        skippedSymbols.Add(symbol);
                        if (coveredBars > 0)
                        {
                            validationSignals.Add(SymbolValidationSignal.PassSkipped(symbol, coveredBars, newestCoveredDate));
                        }
                        else
                        {
                            validationSignals.Add(SymbolValidationSignal.Warn(
                                symbol,
                                null,
                                newestCoveredDate,
                                "Checkpoint coverage exists but bar-count evidence is missing; cannot assert completeness."));
                        }
                        return;
                    }

                    _log.Information(
                        "Resuming {Symbol} via {Provider}: {RangeCount} uncovered range(s), first from {ResumeFrom} (covered through {CoveredThrough})",
                        SanitizeLogText(symbol), SanitizeLogText(provider.DisplayName), fetchRanges.Count,
                        FormatLogDate(fetchRanges[0].From), FormatLogDate(newestCoveredDate));
                }
                else
                {
                    _log.Information("Starting backfill for {Symbol} via {Provider}", symbol, provider.DisplayName);
                }

                // Outer bounds of what this run fetches, for the validation signal.
                var effectiveFrom = fetchRanges[0].From;
                var effectiveTo = fetchRanges[^1].To;

                DateOnly? firstBarDate = null;
                DateOnly? lastBarDate = null;
                long symbolBars = 0;
                // Per-range trackers: each fetched range records its own written session range.
                var rangeSessions = new Dictionary<DateOnly, long>();
                var unknownIntradayCoverage = false;
                var writtenRanges = new List<BackfillCoverageRange>();
                var servedBy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Acquisitions their source attested partial on expected sessions. Bars stay
                // published (coverage records only observed sessions), but the symbol never passes.
                // Each is kept with the window it was requested for, so a refusal never reaches
                // sessions another acquisition served.
                var partialAcquisitions = new ConcurrentQueue<PartialAcquisition>();
                // Daily bars by source, to record that this run fetched a whole adjusted series again.
                var fetchedDaily = new ConcurrentQueue<MarketEvent>();
                // Mutated only inside the batch commit lock. A receipt is durable before
                // coverage, and an adjusted replacement must also be durable before a skip.
                var openDates = new HashSet<DateOnly>();
                var pendingCoverage = new List<BackfillCoverageUpdate>();
                var fullDailyRequest = checksDailyWindows && fetchRanges.Count == 1 &&
                    fetchRanges[0].From == request.From && fetchRanges[0].To == request.To;
                var legacy = unverifiedCoverage?.GetValueOrDefault(symbol) ?? [];
                // A successful migration leaves the old receipt intact. A
                // later gap fill only needs to recheck dates it fetched.
                var recheckingLegacy = legacy.Any(range => fetchRanges.Any(fetch =>
                    (fetch.To is null || range.From <= fetch.To) && (fetch.From is null || range.To >= fetch.From)));
                DateOnly? lastClosed = null;
                long closedBars = 0;
                var incompleteRefresh = false;

                // Resolve all daily chunks before the first provider call. A later ambiguous
                // partition must not leave a partial acquisition behind.
                var plans = fetchRanges.Select(range => (range.From, range.To,
                    Partitions: BuildExecutionPartitions(provider, request.Granularity, range.From, range.To))).ToArray();
                var identities = new Dictionary<(DateOnly?, DateOnly?), BackfillTickerWindow?>();
                if (!request.Granularity.IsIntraday()
                    && _symbolTimelineResolver is Meridian.Contracts.SecurityMaster.IHistoricalTickerWindowResolver resolver)
                {
                    async Task Preflight(DateOnly? from, DateOnly? to)
                    {
                        var start = from ?? DateOnly.MinValue;
                        var window = await resolver.ResolveWindowAsync(symbol, start,
                            to ?? DateOnly.FromDateTime(DateTime.UtcNow), ct).ConfigureAwait(false);
                        if (identities.Values.Any(other => other?.SecurityId != window?.SecurityId
                            || other?.SecurityVersion != window?.SecurityVersion))
                            throw new InvalidOperationException("Ticker ownership or revision changed across the acquisition.");
                        identities[(from, to)] = window;
                    }
                    foreach (var plan in plans)
                    {
                        if (plan.Partitions is { Count: > 0 })
                        {
                            foreach (var partition in plan.Partitions)
                                await Preflight(partition.From, BackfillPartitionPlanner.ToInclusiveEnd(partition)).ConfigureAwait(false);
                        }
                        else
                            await Preflight(plan.From, plan.To).ConfigureAwait(false);
                    }
                }

                async Task<string> Ticker(DateOnly from, DateOnly? to) =>
                    identities.TryGetValue((from, to), out var window) ? window?.Ticker ?? symbol
                        : await ResolveEraSymbolAsync(symbol, from, ct).ConfigureAwait(false);

                foreach (var (rangeFrom, rangeTo, executionPartitions) in plans)
                {
                    rangeSessions.Clear();
                    if (request.Granularity.IsIntraday())
                    {
                        if (aggregateProvider is null)
                        {
                            throw new InvalidOperationException(
                                $"Provider '{provider.DisplayName}' does not support {request.Granularity.ToDisplayName()} intraday backfill.");
                        }

                        if (executionPartitions is { Count: > 0 })
                        {
                            foreach (var partition in executionPartitions)
                            {
                                var bars = await FetchAggregateAsync(partition.From, BackfillPartitionPlanner.ToInclusiveEnd(partition))
                                    .ConfigureAwait(false);

                                await PublishAggregateBarsAsync(bars, partition.From, BackfillPartitionPlanner.ToInclusiveEnd(partition)).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            var bars = await FetchAggregateAsync(rangeFrom, rangeTo).ConfigureAwait(false);
                            await PublishAggregateBarsAsync(bars, rangeFrom, rangeTo).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        if (executionPartitions is { Count: > 0 })
                        {
                            foreach (var partition in executionPartitions)
                            {
                                // A range spanning a ticker rename must query the provider with the
                                // era-correct symbol per chunk, then land under the requested symbol.
                                var eraSymbol = await Ticker(partition.From, BackfillPartitionPlanner.ToInclusiveEnd(partition)).ConfigureAwait(false);
                                var bars = await FetchDailyAsync(eraSymbol, partition.From, BackfillPartitionPlanner.ToInclusiveEnd(partition))
                                    .ConfigureAwait(false);

                                await PublishHistoricalBarsAsync(RetagBars(bars, symbol, eraSymbol),
                                    partition.From, BackfillPartitionPlanner.ToInclusiveEnd(partition)).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            var eraSymbol = rangeFrom.HasValue
                                ? await Ticker(rangeFrom.Value, rangeTo).ConfigureAwait(false)
                                : identities.GetValueOrDefault((rangeFrom, rangeTo))?.Ticker ?? symbol;
                            var bars = await FetchDailyAsync(eraSymbol, rangeFrom, rangeTo).ConfigureAwait(false);
                            await PublishHistoricalBarsAsync(RetagBars(bars, symbol, eraSymbol), rangeFrom, rangeTo).ConfigureAwait(false);
                        }
                    }

                    writtenRanges.AddRange(BackfillCoverageMath.ObservedRanges(rangeFrom, rangeTo, rangeSessions,
                        RequiredSessions(schedule, rangeFrom, rangeTo, openDates)));
                }

                // Emit validation signal. Recency comes first: a provider whose dataset is
                // frozen (e.g. Nasdaq WIKI ended March 2018) can return plenty of bars that
                // still end years before the requested range end, and an open-ended request
                // (To == null) implicitly expects data through today.
                var utcToday = DateOnly.FromDateTime(ObservationClock.GetUtcNow().UtcDateTime);
                var expectedThrough = request.To is { } requestedTo && requestedTo < utcToday ? requestedTo : utcToday;
                // A run that only filled an earlier gap is not stale when later dates are already covered.
                var newestKnownDate = lastBarDate.HasValue && newestCoveredDate.HasValue && newestCoveredDate.Value > lastBarDate.Value
                    ? newestCoveredDate
                    : lastBarDate;
                var toleranceDays = ResolveStaleToleranceDays(servedBy.Count == 1 ? servedBy.First() : provider.Name);
                var staleDays = newestKnownDate.HasValue ? expectedThrough.DayNumber - newestKnownDate.Value.DayNumber : 0;
                // Only requests that expect data through (roughly) now can be "stale"; an
                // explicitly historical range that falls short is partial coverage, not staleness.
                var requestExpectsFreshData = request.To is null ||
                    request.To.Value.DayNumber >= utcToday.DayNumber - toleranceDays;
                var isStale = requestExpectsFreshData && symbolBars > 0 && lastBarDate.HasValue &&
                    staleDays > toleranceDays;

                var coversRequestedRange = schedule is not null
                    ? (!isIntraday || !unknownIntradayCoverage) && fetchRanges.All(range => ExpectedSessions(schedule, range.From, range.To)!.All(date => BackfillCoverageMath.Covers(writtenRanges, date)))
                    : !isIntraday && symbolBars > 0 && firstBarDate.HasValue &&
                      (effectiveFrom is null || firstBarDate.Value <= effectiveFrom.Value) &&
                      (!effectiveTo.HasValue || (lastBarDate.HasValue && lastBarDate.Value >= effectiveTo.Value));

                // Resolve the returned extent even on open-ended retries.
                // Preserve incomplete evidence for a gap inside a pending refresh.
                var needsRefresh = false;
                var adjusted = checksDailyWindows && fetchedDaily.Any(HistoricalBarVersions.RequiresSeriesEvidence);
                var refreshing = !request.ResumeFromCheckpoint || fullDailyRequest || pending is not null || recheckingLegacy;
                if (_checkpointStore is not null && request.Granularity == DataGranularity.Daily && refreshing
                    && (effectiveFrom ?? firstBarDate) is { } downloadFrom && (effectiveTo ?? lastBarDate) is { } downloadTo
                    && !fetchedDaily.IsEmpty)
                {
                    // An unbounded acquisition has a finite observed extent now.
                    // Resolve holidays for this replacement only. The original
                    // receipts and checkpoint ranges retain their actual scope.
                    if (adjusted && schedule is null && (request.From is null || request.To is null)
                        && ResolveSessionsAsync is { } resolveClosed)
                    {
                        schedule = await resolveClosed(symbol, downloadFrom, downloadTo, ct).ConfigureAwait(false);
                        if (schedule is not null)
                            coversRequestedRange = ExpectedSessions(schedule, downloadFrom, downloadTo)!
                                .All(date => BackfillCoverageMath.Covers(writtenRanges, date));
                    }
                    await RecordDailyDownloadAsync(_checkpointStore.SeriesDownloads, downloadFrom, downloadTo)
                        .ConfigureAwait(false);
                }
                // An old checkpoint might have accepted a non-final adjusted
                // close. Do not split the retry into smaller gap requests until
                // one confirmed download can replace the old series.
                if (_checkpointStore is not null && adjusted && (recheckingLegacy || pending is not null))
                {
                    var earliest = recheckingLegacy ? legacy.Min(static range => range.From) : pending!.From;
                    if (pending is not null && pending.From < earliest)
                        earliest = pending.From;
                    needsRefresh |= openDates.Count != 0 || !fullDailyRequest ||
                        !await _checkpointStore.SeriesDownloads.ConfirmsAdjustedRefreshAsync(earliest, fetchedDaily, ct)
                            .ConfigureAwait(false);
                }
                if (_checkpointStore is not null && !needsRefresh && pendingCoverage.Count > 0)
                {
                    await _checkpointStore.WriteSymbolCoverageAsync(request.Granularity, provider.Name, checkpointFeed,
                        pendingCoverage, ct).ConfigureAwait(false);
                    if (PublishCheckpointStatus && lastClosed.HasValue)
                        await _checkpointStore.WriteSymbolCheckpointAsync(symbol, request.Granularity, lastClosed.Value, closedBars, ct)
                            .ConfigureAwait(false);
                }

                if (isStale)
                {
                    var staleReason =
                        $"Backfilled data is stale: newest bar {lastBarDate:yyyy-MM-dd} is {staleDays} calendar days " +
                        $"short of the expected range end {expectedThrough:yyyy-MM-dd}. The provider's dataset may be frozen or paywalled.";
                    _log.Warning(
                        "Stale backfill for {Symbol} via {Provider}: newest bar {LastBarDate} vs expected {ExpectedThrough} ({StaleDays} days)",
                        SanitizeLogText(symbol), SanitizeLogText(provider.DisplayName),
                        FormatLogDate(lastBarDate), FormatLogDate(expectedThrough), staleDays);
                    validationSignals.Add(SymbolValidationSignal.Warn(symbol, effectiveFrom, effectiveTo, staleReason));
                }
                else if (openDates.Count > 0)
                    validationSignals.Add(SymbolValidationSignal.Warn(symbol, effectiveFrom, effectiveTo,
                        "Daily observations were retained while the source window was open. Resume after the window closes."));
                else if (!partialAcquisitions.IsEmpty)
                    validationSignals.Add(SymbolValidationSignal.Warn(symbol, effectiveFrom, effectiveTo,
                        "Provider acquisition was explicitly partial: " +
                        string.Join("; ", partialAcquisitions.Select(static a => $"{a.Attestation.SourceId} {a.Attestation.Describe()}").Distinct())));
                else if (needsRefresh)
                    validationSignals.Add(SymbolValidationSignal.Warn(symbol, effectiveFrom, effectiveTo,
                        "Adjusted prices were retained without confirming a complete replacement. Refresh the full adjusted history through the latest closed session."));
                else if (coversRequestedRange)
                    validationSignals.Add(SymbolValidationSignal.Pass(symbol, symbolBars, effectiveFrom, lastBarDate));
                else if (isIntraday)
                    validationSignals.Add(SymbolValidationSignal.Warn(symbol, effectiveFrom, effectiveTo,
                        unknownIntradayCoverage || schedule is null
                            ? "Intraday interval coverage could not be verified."
                            : "Provider bars did not cover every expected intraday interval."));
                else if (symbolBars > 0)
                    validationSignals.Add(SymbolValidationSignal.Warn(symbol, effectiveFrom, effectiveTo, "Provider returned partial bars that do not cover the requested date range"));
                else
                    validationSignals.Add(SymbolValidationSignal.Warn(symbol, effectiveFrom, effectiveTo, "Provider returned zero bars for the requested date range"));

                Task<IReadOnlyList<HistoricalBar>> FetchDailyAsync(string eraSymbol, DateOnly? from, DateOnly? to) =>
                    composite is not null
                        ? composite.GetDailyBarsAsync(eraSymbol, from, to, provenance, ct,
                            CaptureRoutingAttempt is { } capture ? attempt => capture(attempt with { Symbol = symbol }) : null,
                            attestation => ObserveAcquisition(attestation, from, to), ExpectedSessions(schedule, from, to))
                        : FetchDirectAsync(async token =>
                        {
                            HistoricalDailyBarAcquisition acquired;
                            try
                            {
                                acquired = await HistoricalAcquisitionEvidence.AcquireAsync(provider, eraSymbol, from, to, token).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (provider is not SourcePolicyHistoricalDataProvider && !token.IsCancellationRequested)
                            {
                                provenance.RecordFailure(provider, eraSymbol, from, to, ex);
                                throw;
                            }
                            if (provider is not SourcePolicyHistoricalDataProvider)
                            {
                                var expected = ExpectedSessions(schedule, from, to);
                                provenance.RecordAcquisition(ResolvedHistoricalSourceReader.Describe(provider), eraSymbol, from, to,
                                    acquired.Attestation, acquired.Bars.Count == 0 ? "empty" : "served",
                                    expected is null ? null : HistoricalSessionCoverage.Of(expected, acquired.Bars));
                            }
                            ObserveAcquisition(acquired.Attestation, from, to);
                            return acquired.Bars;
                        });

                void ObserveAcquisition(HistoricalAcquisitionAttestation attestation, DateOnly? from, DateOnly? to)
                {
                    if (attestation.Completeness == HistoricalAcquisitionCompleteness.Partial &&
                        (attestation.Gaps.Count == 0 ||
                         HistoricalAcquisitionAdmission.AffectsExpectedSessions(attestation.Gaps, ExpectedSessions(schedule, from, to))))
                    {
                        partialAcquisitions.Enqueue(new PartialAcquisition(attestation, from, to));
                    }
                }

                Task<IReadOnlyList<AggregateBar>> FetchAggregateAsync(DateOnly? from, DateOnly? to) =>
                    composite is not null
                        ? composite.GetAggregateBarsAsync(symbol, request.Granularity, from, to, provenance, ct)
                        : FetchDirectAsync(token => aggregateProvider!.GetAggregateBarsAsync(symbol, request.Granularity, from, to, token));

                Task<IReadOnlyList<T>> FetchDirectAsync<T>(Func<CancellationToken, Task<IReadOnlyList<T>>> fetch)
                {
                    var admission = DirectRoutingAdmission;
                    return FetchWithQuotaAsync(provider, () => admission is null
                        ? provenance.ObserveDirectAsync(provider, () => fetch(ct))
                        : admission.FetchPinnedAsync(provider, symbol, fetch, CaptureRoutingAttempt, ct, provenance),
                        observeUnmeteredFetch: admission is null, ct);
                }

                async Task PublishAggregateBarsAsync(IReadOnlyList<AggregateBar> bars, DateOnly? from, DateOnly? to)
                {
                    var futureCutoff = DateTimeOffset.UtcNow.AddDays(BackfillBarValidation.FutureToleranceDays);
                    var futureDropped = 0;
                    var events = new List<(MarketEvent Event, DateOnly Date)>(bars.Count);
                    foreach (var bar in bars)
                    {
                        // A bar ending in the future is provider garbage, not history.
                        if (bar.EndTime > futureCutoff)
                        {
                            futureDropped++;
                            continue;
                        }

                        // Attribute the event to the inner provider that actually served the
                        // bar (each provider stamps bar.Source with its own name), not to the
                        // top-level provider — which is "composite" on the failover path and
                        // would erase the winning vendor from the envelope and disk layout.
                        var eventSource = ResolveEventSource(bar.Source, provider.Name);
                        var evt = MarketEvent.AggregateBar(bar.EndTime, bar.Symbol, bar, eventSource, bar.SequenceNumber);
                        // Coverage belongs to the session containing the start of the bar.
                        // The exclusive end may already be in the following UTC day.
                        var sessionDate = string.Equals(eventSource, "polygon", StringComparison.OrdinalIgnoreCase)
                            ? UsEquityTradeDate.Resolve(bar.StartTime)
                            : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.StartTime, _intradaySessionTimeZone).DateTime);
                        events.Add((evt, sessionDate));
                    }

                    if (futureDropped > 0)
                    {
                        _log.Warning(
                            "Dropped {FutureDropped} future-dated aggregate bars for {Symbol} from {Provider}",
                            futureDropped, symbol, provider.Name);
                    }

                    await PublishBatchAsync(events, from, to).ConfigureAwait(false);
                }

                async Task PublishHistoricalBarsAsync(IReadOnlyList<HistoricalBar> bars, DateOnly? from, DateOnly? to)
                {
                    bars = BackfillBarValidation.RemoveFutureDatedBars(bars, out var futureDropped);
                    if (futureDropped > 0)
                    {
                        incompleteRefresh = true;
                        _log.Warning(
                            "Dropped {FutureDropped} future-dated daily bars for {Symbol} from {Provider}",
                            futureDropped, symbol, provider.Name);
                    }

                    var events = new List<(MarketEvent Event, DateOnly Date)>(bars.Count);
                    foreach (var bar in bars)
                    {
                        // Attribute the event to the inner provider that actually served the
                        // bar; "composite" must never appear as a durable Source value.
                        var eventSource = ResolveEventSource(bar.Source, provider.Name);
                        var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, eventSource, bar.SequenceNumber);
                        events.Add((evt, bar.SessionDate));
                    }

                    await PublishBatchAsync(events, from, to).ConfigureAwait(false);
                    foreach (var (item, date) in events)
                    {
                        if ((from is null || date >= from) && (to is null || date <= to))
                            fetchedDaily.Enqueue(item);
                    }
                }

                async Task PublishBatchAsync(IReadOnlyList<(MarketEvent Event, DateOnly Date)> events, DateOnly? from, DateOnly? to)
                {
                    var groups = events.Where(row => (from is null || row.Date >= from) && (to is null || row.Date <= to))
                        .GroupBy(static row => (string?)row.Event.Source, StringComparer.OrdinalIgnoreCase)
                        .Select(group => (Provider: group.Key, Rows: group.AsEnumerable())).ToList();
                    if (groups.Count == 0)
                        groups.Add((null, []));

                    await batchCommit.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        foreach (var (servingProvider, rows) in groups)
                        {
                            var batchRows = rows.ToArray();
                            var expected = ExpectedSessions(schedule, from, to);
                            var observed = batchRows.GroupBy(static row => row.Date)
                                .ToDictionary(static group => group.Key, static group => group.LongCount());
                            var verified = observed;
                            var partial = batchRows.Where(static row => row.Event.Payload is HistoricalBar { AggregateWindow.IsPartial: true })
                                .Select(static row => row.Date).ToHashSet();
                            if (partial.Count != 0)
                            {
                                openDates.UnionWith(partial);
                                verified = observed.Where(pair => !partial.Contains(pair.Key)).ToDictionary();
                            }
                            BackfillIntradayCoverage? intervalEvidence = null;
                            if (isIntraday)
                            {
                                var servingAdapter = composite is null
                                    ? provider
                                    : composite.Providers.FirstOrDefault(candidate =>
                                        string.Equals(candidate.Name, servingProvider, StringComparison.OrdinalIgnoreCase));
                                intervalEvidence = IntradayBackfillCoverage.Assess(
                                    request.Granularity,
                                    servingAdapter as IHistoricalAggregateBarProvider,
                                    schedule, expected, batchRows, started);
                                unknownIntradayCoverage |= intervalEvidence.Status == "Unknown";
                                verified = intervalEvidence.CompleteSessions.ToDictionary(date => date, date => observed[date]);
                            }

                            BackfillBatchRevision? batch = null;
                            BackfillBatchReceipt? receipt = null;
                            if (_checkpointStore is not null)
                            {
                                batch = BackfillBatchRevision.Create(provider.Name, servingProvider, coverageFeed, symbol,
                                    request.Granularity.ToUiValue(), from, to, schedule?.Calendar, expected,
                                    observed.Keys, batchRows.Select(static row => BackfillBatchRevision.HashRow(row.Event)),
                                    intervalEvidence, identities.GetValueOrDefault((from, to)));
                                if (partial.Count != 0)
                                    batch = batch.WithPartialSessions(partial);
                                var sourceEvidence = CaptureInputEvidence?.Invoke(symbol);
                                if (!string.IsNullOrWhiteSpace(request.GapRepairReference))
                                    sourceEvidence = (sourceEvidence ?? new MarketDataInputEvidence()) with
                                    { Repaired = true, GapFilled = true, RepairReceiptId = request.GapRepairReference };
                                if (sourceEvidence is not null)
                                    batch = batch.WithInputEvidence(sourceEvidence with
                                    {
                                        ProviderId = string.IsNullOrWhiteSpace(servingProvider)
                                            || string.Equals(servingProvider.Trim(), ProviderProvenanceLabels.Unknown, StringComparison.OrdinalIgnoreCase)
                                            ? null : ProviderProvenanceLabels.ProviderId(servingProvider),
                                        DatasetId = coverageFeed
                                    });
                                receipt = (await _checkpointStore.Batches.ReadAsync(batch.Receipt.RevisionId, ct).ConfigureAwait(false))?.Receipt;
                            }

                            if (receipt is null)
                            {
                                var before = pipeline.GetStatistics();
                                // The receipt time orders versions when a source reports a session again.
                                var receivedAt = ObservationClock.GetUtcNow();
                                foreach (var (item, _) in batchRows)
                                {
                                    var versionedRow = item with { BackfillRevisionId = batch?.Receipt.RevisionId, ReceivedAtUtc = receivedAt };
                                    if (batch is not null && await pipeline.HasDurableBackfillRowAsync(versionedRow, ct).ConfigureAwait(false))
                                        continue;
                                    await pipeline.PublishAsync(versionedRow, ct).ConfigureAwait(false);
                                    _metrics.IncHistoricalBars();
                                    Interlocked.Increment(ref barsWritten);
                                }

                                if (batch is not null)
                                {
                                    await pipeline.FlushAsync(ct).ConfigureAwait(false);
                                    if (!PipelineConfirmed(before))
                                        throw new IOException("The pipeline did not confirm all backfill rows in storage.");
                                    receipt = await _checkpointStore!.Batches.PublishAsync(batch, ct).ConfigureAwait(false);
                                }
                            }

                            foreach (var (item, date) in batchRows)
                                TrackRetainedBar(date, item.Source);
                            foreach (var (date, count) in verified)
                                rangeSessions[date] = rangeSessions.GetValueOrDefault(date) + count;

                            if (receipt is not null)
                            {
                                retainedBatches.Add(receipt);
                                // An explicit refresh may replace prices for previously covered
                                // dates. Retain its revision but count those dates only once.
                                // Sessions on which an explicitly partial acquisition refused rows are
                                // not recorded as covered, so resuming reacquires them and reports
                                // the refusal again instead of skipping the symbol as passed.
                                var (withheldSessions, withholdAll) = WithheldSessions(partialAcquisitions, from, to);
                                var coverable = withheldSessions.Count == 0
                                    ? verified
                                    : verified.Where(pair => !withheldSessions.Contains(pair.Key)).ToDictionary();
                                var coverage = withholdAll
                                    ? []
                                    : BackfillCoverageMath.Missing(from, to, coveredRanges)
                                        .SelectMany(range => BackfillCoverageMath.ObservedRanges(range.From, range.To, coverable,
                                            RequiredSessions(schedule, range.From, range.To, partial)))
                                        .ToArray();
                                var update = new BackfillCoverageUpdate(symbol, coverage, servingProvider is null ? [] : [servingProvider]);
                                coveredRanges = BackfillCoverageMath.Merge(coveredRanges.Concat(coverage));
                                if (checksDailyWindows || partial.Count > 0)
                                {
                                    pendingCoverage.Add(update);
                                    foreach (var (date, count) in verified)
                                    {
                                        if (lastClosed is null || date > lastClosed)
                                            lastClosed = date;
                                        closedBars += count;
                                    }
                                }
                                else
                                {
                                    await _checkpointStore!.WriteSymbolCoverageAsync(request.Granularity, provider.Name, checkpointFeed,
                                        [update], ct).ConfigureAwait(false);
                                    if (PublishCheckpointStatus && lastBarDate.HasValue)
                                        await _checkpointStore.WriteSymbolCheckpointAsync(symbol, request.Granularity, lastBarDate.Value, symbolBars, ct)
                                            .ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    finally
                    {
                        batchCommit.Release();
                    }
                }

                Task RecordDailyDownloadAsync(SeriesDownloads downloads, DateOnly from, DateOnly to)
                {
                    var id = Guid.NewGuid().ToString("N");
                    var now = ObservationClock.GetUtcNow();
                    async Task SaveWindowsAsync(DailyRefreshScope? scope = null)
                    {
                        var outcome = scope is null
                            ? await downloads.RecordClosedDailyAsync(id, from, to, started, now, fetchedDaily, ct).ConfigureAwait(false)
                            : await downloads.RecordClosedDailyAsync(id, from, to, started, now, fetchedDaily, scope, ct).ConfigureAwait(false);
                        needsRefresh |= outcome == DailyRefreshOutcome.FullRefreshRequired;
                    }

                    var incomplete = isStale || incompleteRefresh;
                    if (adjusted && (pending is not null && (!fullDailyRequest || from > pending.From || pending.HasWeekdayAfter(to)) ||
                        recheckingLegacy && legacy.Any(range => range.To > to)))
                        incomplete = true;
                    bool Covers(DateOnly through, IEnumerable<MarketEvent> closed) =>
                        HistoricalAcquisitionEvidence.CoversDailySessions(from, through,
                            closed.Select(static item => ((HistoricalBar)item.Payload).SessionDate), schedule);

                    if (openDates.Count > 0)
                    {
                        // Only a proven, contiguous prefix of closed observations
                        // can stand alone. An open session cannot imply a deletion.
                        var closed = fetchedDaily.Where(static item => item.Payload is HistoricalBar bar &&
                            bar.AggregateWindow is not { IsPartial: true }).ToArray();
                        if (closed.Length == 0)
                            return Task.CompletedTask;

                        var firstOpen = openDates.Min();
                        var onlyOpen = partialAcquisitions.All(acquisition =>
                            acquisition.Attestation.Gaps.Count > 0 && acquisition.Attestation.Gaps.All(gap =>
                                gap.Code == HistoricalAcquisitionGap.OpenDailyWindow && gap.Dated &&
                                gap.From is { } day && day == gap.To && openDates.Contains(day)));
                        if (!incomplete && onlyOpen && !recheckingLegacy && firstOpen > from &&
                            closed.All(item => ((HistoricalBar)item.Payload).SessionDate < firstOpen) &&
                            Covers(firstOpen.AddDays(-1), closed))
                        {
                            // An earlier confirmed price may be on a different
                            // scale. A retry of the open day alone cannot resolve
                            // this overlap, even if the earlier checkpoint survives.
                            if (adjusted && priorCoverage.Any(range => range.To >= from && range.From < firstOpen))
                            {
                                needsRefresh = true;
                                var earliest = priorCoverage.Min(static range => range.From);
                                var scope = new DailyRefreshScope(earliest < from ? earliest : from, to);
                                return SaveWindowsAsync(scope);
                            }
                            return SaveWindowsAsync();
                        }
                        needsRefresh = adjusted;
                        // The open date must survive a legacy migration or
                        // incomplete prefix so a narrower retry stays blocked.
                        return downloads.RecordIncompleteAsync(id, symbol, from, to, started, now, fetchedDaily, ct);
                    }

                    if (incomplete || !partialAcquisitions.IsEmpty || (schedule is not null && !coversRequestedRange) ||
                        (adjusted && !Covers(to, fetchedDaily)))
                    {
                        needsRefresh = adjusted;
                        return downloads.RecordIncompleteAsync(id, symbol, from, to, started, now, fetchedDaily, ct);
                    }
                    if (fullDailyRequest && adjusted)
                        return SaveWindowsAsync();
                    if (request.ResumeFromCheckpoint)
                        return Task.CompletedTask;
                    return coversRequestedRange
                        ? downloads.RecordAsync(id, from, to, started, now, fetchedDaily, ct)
                        : Task.CompletedTask;
                }

                void TrackRetainedBar(DateOnly barDate, string eventSource)
                {
                    symbolBars++;
                    if (servedBy.Add(eventSource))
                        observation?.BarsPublished(eventSource);
                    if (firstBarDate is null || barDate < firstBarDate.Value)
                        firstBarDate = barDate;
                    if (lastBarDate is null || barDate > lastBarDate.Value)
                        lastBarDate = barDate;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (RateLimitException ex)
            {
                int reduced;
                lock (admission)
                {
                    currentConcurrency = Math.Max(1, currentConcurrency - 1);
                    reduced = currentConcurrency;
                }

                _log.Warning(ex, "Rate limit hit for {Symbol} via {Provider}; active concurrency reduced to {Concurrency}",
                    symbol, provider.Name, reduced);
                failedSymbols.Add(symbol);
                errorMessages.Add($"{symbol}: {ex.Message}");
                validationSignals.Add(SymbolValidationSignal.Fail(symbol, request.From, request.To, $"Rate limit exceeded: {ex.Message}"));
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Backfill failed for symbol {Symbol} via {Provider}, continuing with remaining symbols", symbol, provider.Name);
                failedSymbols.Add(symbol);
                errorMessages.Add($"{symbol}: {ex.Message}");
                validationSignals.Add(SymbolValidationSignal.Fail(symbol, request.From, request.To, ex.Message));
            }
        }

        var tasks = new Task[workerCount];
        for (var i = 0; i < tasks.Length; i++)
            tasks[i] = RunWorkerAsync();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        string? flushError = null;
        try
        {
            await pipeline.FlushAsync(ct).ConfigureAwait(false);
            if (!PipelineConfirmed(pipelineAtStart))
                flushError = "The pipeline did not confirm all backfill rows in storage.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "Pipeline flush failed after backfill; resume checkpoints were not advanced");
            flushError = $"Pipeline flush failed: {ex.Message}";
        }

        var batchReceipts = retainedBatches.DistinctBy(static receipt => receipt.RevisionId)
            .OrderBy(static receipt => receipt.Instrument, StringComparer.Ordinal)
            .ThenBy(static receipt => receipt.From).ThenBy(static receipt => receipt.RevisionId, StringComparer.Ordinal).ToArray();
        var completed = ObservationClock.GetUtcNow();
        var failedList = failedSymbols.ToArray();
        var allSucceeded = failedList.Length == 0 && flushError is null;
        var errorParts = new List<string>(2);
        if (failedList.Length > 0)
            errorParts.Add($"Failed symbols ({failedList.Length}/{symbols.Length}): {string.Join("; ", errorMessages)}");
        if (flushError is not null)
            errorParts.Add(flushError);
        var errorSummary = errorParts.Count > 0 ? string.Join(" | ", errorParts) : null;

        _log.Information("Backfill complete: {Count} bars written across {Total} symbols ({Failed} failed, {Skipped} skipped)",
            barsWritten, symbols.Length, failedList.Length, skippedSymbols.Count);

        return new BackfillResult(
            allSucceeded, provider.Name, symbols, request.From, request.To, barsWritten, started, completed,
            Error: errorSummary,
            SkippedSymbols: skippedSymbols.ToArray(),
            SymbolValidationSignals: validationSignals.ToArray())
        {
            ProvenanceAccess = provenance.Access,
            ProviderProvenance = provenance.Complete(BackfillProvenanceCapture.DescribeRequest(
                request.From, request.To, symbols, request.Granularity, maxConcurrent, normalizedPriorities,
                request.ResumeFromCheckpoint), started, completed,
                request.SourcePolicy is null ? null : "Resolve the source policy again before running another acquisition."),
            BatchReceipts = batchReceipts.Length > 0 ? batchReceipts : null
        };

        bool PipelineConfirmed(PipelineStatistics before)
        {
            var after = pipeline.GetStatistics();
            return after.DroppedCount == before.DroppedCount && after.RejectedCount == before.RejectedCount
                && after.DeduplicatedCount == before.DeduplicatedCount
                && after.FaultedConsumers == before.FaultedConsumers
                && after.ConsumerIterationFailures == before.ConsumerIterationFailures
                && after.ConsumedCount >= after.PublishedCount;
        }
    }

    private static IReadOnlyList<DateOnly>? ExpectedSessions(HistoricalSessionSchedule? schedule, DateOnly? from, DateOnly? to)
        => schedule?.Sessions.Where(date => (from is null || date >= from) && (to is null || date <= to)).ToArray();

    /// <summary>An explicitly partial acquisition and the window it was requested for.</summary>
    internal sealed record PartialAcquisition(HistoricalAcquisitionAttestation Attestation, DateOnly? From, DateOnly? To);

    private static IReadOnlyList<DateOnly>? RequiredSessions(
        HistoricalSessionSchedule? schedule, DateOnly? from, DateOnly? to, IReadOnlySet<DateOnly> partial)
    {
        // Coverage arithmetic may otherwise count an observed but unfinished
        // date as a holiday when the schedule and the source disagree.
        var expected = ExpectedSessions(schedule, from, to);
        return expected is null || partial.Count == 0 ? expected : expected.Union(partial).ToArray();
    }

    /// <summary>
    /// Dates in a batch window that explicitly partial acquisitions refused rows on, each limited to
    /// the window that acquisition was requested for. An acquisition that names no dated refusal
    /// withholds its whole requested window, because which of those sessions it affects cannot be
    /// told. <c>All</c> is true only when such a window is unbounded.
    /// </summary>
    internal static (IReadOnlySet<DateOnly> Dates, bool All) WithheldSessions(
        IEnumerable<PartialAcquisition> partialAcquisitions, DateOnly? from, DateOnly? to)
    {
        var dates = new HashSet<DateOnly>();
        foreach (var acquisition in partialAcquisitions)
        {
            var lower = Later(acquisition.From, from);
            var upper = Earlier(acquisition.To, to);
            if (lower is { } l && upper is { } u && l > u)
                continue;

            var gaps = acquisition.Attestation.Gaps;
            var spans = gaps.Count == 0 || gaps.Any(static gap => !gap.Dated)
                ? [(lower, upper)]
                : gaps.Select(gap => (Later(gap.From, lower), Earlier(gap.To, upper))).ToArray();
            foreach (var (start, end) in spans)
            {
                if (start is null || end is null)
                    return (dates, true);
                for (var day = start.Value.DayNumber; day <= end.Value.DayNumber; day++)
                    dates.Add(DateOnly.FromDayNumber(day));
            }
        }

        return (dates, false);

        static DateOnly? Later(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : a > b ? a : b;
        static DateOnly? Earlier(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : a < b ? a : b;
    }

    /// <summary>
    /// Resolves the era-correct ticker for a chunk starting at <paramref name="chunkStart"/>.
    /// Intentionally fail-open: any resolution failure falls back to the requested symbol so
    /// symbology issues can never break a backfill run. Applied to the daily path only —
    /// intraday aggregate bars cannot currently be re-tagged to the canonical symbol.
    /// </summary>
    private async Task<string> ResolveEraSymbolAsync(string symbol, DateOnly chunkStart, CancellationToken ct)
    {
        if (_symbolTimelineResolver is null)
        {
            return symbol;
        }

        try
        {
            return await _symbolTimelineResolver.ResolveTickerForDateAsync(symbol, chunkStart, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex,
                "Era-symbol resolution failed for {Symbol} at {ChunkStart}; using the requested symbol",
                symbol, chunkStart);
            return symbol;
        }
    }

    /// <summary>
    /// Re-tags bars fetched under an era ticker back to the canonical requested symbol so a
    /// rename-spanning backfill lands as one continuous series.
    /// </summary>
    private static IReadOnlyList<HistoricalBar> RetagBars(
        IReadOnlyList<HistoricalBar> bars,
        string canonicalSymbol,
        string fetchedSymbol)
    {
        if (bars.Count == 0 || string.Equals(canonicalSymbol, fetchedSymbol, StringComparison.OrdinalIgnoreCase))
        {
            return bars;
        }

        return bars
            .Select(bar => new HistoricalBar(
                canonicalSymbol,
                bar.SessionDate,
                bar.Open,
                bar.High,
                bar.Low,
                bar.Close,
                bar.Volume,
                bar.Source,
                bar.SequenceNumber,
                bar.IsAdjusted,
                bar.PriceBasis)
            { AggregateWindow = bar.AggregateWindow, ExactVolume = bar.ExactVolume })
            .ToArray();
    }

    /// <summary>
    /// Resolves the Source stamped on a published market event: the per-bar provider stamp
    /// (the inner provider that actually served the data on a composite/failover path) wins;
    /// the top-level provider name is only a fallback for bars without one. "composite" is
    /// an aggregator label, never a vendor, and must not become a durable Source value.
    /// </summary>
    internal static string ResolveEventSource(string? barSource, string providerName)
        => string.IsNullOrWhiteSpace(barSource) || string.Equals(barSource, "composite", StringComparison.OrdinalIgnoreCase)
            ? providerName
            : barSource!;

    private static async Task<IReadOnlyList<T>> FetchWithQuotaAsync<T>(
        IHistoricalDataProvider provider, Func<Task<IReadOnlyList<T>>> fetch, bool observeUnmeteredFetch, CancellationToken ct)
    {
        var scope = HistoricalBackfillRequestScope.Current;
        if (scope is null || provider is CompositeHistoricalDataProvider)
            return await fetch().ConfigureAwait(false);

        for (var attempt = 0; ; attempt++)
        {
            if (observeUnmeteredFetch && provider is not IBackfillRequestMeteredProvider)
            {
                await scope.BeforeUnmeteredFetch(provider, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                scope.UnmeteredFetchStarted?.Invoke(provider.Name);
            }

            try
            {
                return await fetch().ConfigureAwait(false);
            }
            catch (RateLimitException ex)
            {
                var retry = attempt == 0 && scope.RetryRateLimited;
                var wait = ex.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero
                    ? retryAfter : TimeSpan.FromMinutes(1);
                scope.Throttled(provider.Name, "provider-rate-limit", retry ? wait : null);
                if (!retry)
                    throw;

                // The adapter hasn't returned any bars for this partition, so retrying here
                // cannot publish the same partition twice.
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
    }

    private static IReadOnlyList<BackfillPartitionEstimate>? BuildExecutionPartitions(
        IHistoricalDataProvider provider,
        DataGranularity granularity,
        DateOnly? fromInclusive,
        DateOnly? toInclusive)
    {
        if (!fromInclusive.HasValue || !toInclusive.HasValue || toInclusive.Value < fromInclusive.Value)
        {
            return null;
        }

        return BackfillPartitionPlanner.Build(
            provider,
            granularity,
            fromInclusive.Value,
            toInclusive.Value.AddDays(1),
            symbolCount: 1);
    }
}
