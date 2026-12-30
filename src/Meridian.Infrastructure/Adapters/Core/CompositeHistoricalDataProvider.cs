using System.Collections.Immutable;
using System.Net;
using System.Threading;
using Meridian.Core.Exceptions;
using Meridian.Core.Config;
using DataSourceType = Meridian.Infrastructure.DataSources.DataSourceType;
using Meridian.Core.Logging;
using Meridian.Execution.Logging;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.ProviderSdk;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Composite provider that chains multiple data providers with automatic failover.
/// Supports symbol resolution, provider health tracking, rate-limit aware rotation,
/// and cross-provider validation.
/// </summary>
[DataSource("composite", "Multi-Source (Auto-Failover)", DataSourceType.Historical, DataSourceCategory.Aggregator,
    Priority = 0,
    EnabledByDefault = false,
    Description = "Composite provider with automatic failover across multiple historical data sources")]
[ImplementsAdr("ADR-001", "Composite historical data provider with failover")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
public sealed class CompositeHistoricalDataProvider : IHistoricalDataProvider, IHistoricalAggregateBarProvider, IDisposable
{
    private readonly List<IHistoricalDataProvider> _providers;
    private readonly ISymbolResolver? _symbolResolver;
    private readonly ProviderRotationStrategy _rotation;
    private readonly ProviderHealthTracker _health;
    private readonly CrossProviderValidator _validator;
    private readonly bool _enableCrossValidation;
    private readonly TimeSpan _maxRateLimitRetryBudget;
    private readonly TimeSpan _failureBackoffDuration;
    private readonly BackfillProgressTracker _progressTracker;
    private readonly bool _ownsProgressTracker;
    private readonly bool _ownsProviders;
    private readonly ILogger _log;
    private readonly IReadOnlyDictionary<string, ProviderValidationProfile>? _validationProfiles;
    private readonly BackfillRoutingAdmission? _routingAdmission;
    private readonly Action<BackfillRoutingAttempt>? _captureAttempt;
    private readonly IReadOnlyList<string> _unavailablePreferences;
    private readonly IReadOnlyDictionary<string, int>? _routingPriorities;
    private bool _disposed;

    // Maximum number of times the whole provider chain is retried after every candidate has
    // been rate limited. Kept small so a persistent rate limit cannot wedge a single request.
    private const int MaxRateLimitRetries = 3;

    internal bool ResolvesSymbols => _symbolResolver is not null;
    internal bool CrossValidates => _enableCrossValidation;
    internal CrossProviderTolerancePolicy? CrossValidationPolicy => _enableCrossValidation ? _validator.CurrentPolicy : null;
    internal bool RotatesProviders => _rotation.Enabled;
    internal double RotationThreshold => _rotation.ApproachingThreshold;
    internal int RateLimitRetries => MaxRateLimitRetries;
    internal double RateLimitRetryBudgetSeconds => _maxRateLimitRetryBudget.TotalSeconds;
    internal double FailureBackoffSeconds => _failureBackoffDuration.TotalSeconds;

    /// <summary>Provider candidates in captured order before capacity-based rotation.</summary>
    public ImmutableArray<IHistoricalDataProvider> GetCandidates(DataGranularity granularity) =>
        _providers.Where(p => !granularity.IsIntraday() || SupportsAggregateBars(p, granularity)).ToImmutableArray();

    internal int GetReceiptPriority(IHistoricalDataProvider provider) =>
        _routingPriorities?.GetValueOrDefault(provider.Name, provider.Priority) ?? provider.Priority;

    /// <summary>
    /// Event raised as a request progresses through the provider chain: when a provider
    /// attempt starts, succeeds, fails, is rate limited, or all providers are exhausted.
    /// Notifications flow through a bounded drop-oldest dispatcher, so slow or failing
    /// subscribers never interrupt the data path.
    /// </summary>
    public event Action<ProviderBackfillProgress>? OnProgressUpdate
    {
        add => _progressTracker.ProgressPublished += value;
        remove => _progressTracker.ProgressPublished -= value;
    }

    /// <summary>Coherent provider-attempt snapshot used by workers and API projections.</summary>
    public BackfillProgressTracker ProgressTracker => _progressTracker;

    public string Name => "composite";
    public string DisplayName => "Multi-Source (Auto-Failover)";
    public string Description => $"Automatically tries multiple providers ({string.Join(", ", _providers.Select(p => p.Name))}) with failover support.";

    public int Priority => 0;
    public TimeSpan RateLimitDelay => TimeSpan.Zero;
    public int MaxRequestsPerWindow => int.MaxValue;
    public TimeSpan RateLimitWindow => TimeSpan.FromHours(1);

    /// <summary>
    /// Aggregated capabilities from all child providers.
    /// A capability is supported if ANY child provider supports it.
    /// </summary>
    public HistoricalDataCapabilities Capabilities => new()
    {
        AdjustedPrices = _providers.Any(p => p.Capabilities.AdjustedPrices),
        Intraday = _providers.Any(p => p.Capabilities.Intraday),
        Dividends = _providers.Any(p => p.Capabilities.Dividends),
        Splits = _providers.Any(p => p.Capabilities.Splits),
        Quotes = _providers.Any(p => p.Capabilities.Quotes),
        Trades = _providers.Any(p => p.Capabilities.Trades),
        Auctions = _providers.Any(p => p.Capabilities.Auctions),
        SupportedMarkets = _providers
            .SelectMany(p => p.Capabilities.SupportedMarkets)
            .Distinct()
            .ToList()
    };

    /// <summary>
    /// Get current health status of all providers.
    /// </summary>
    public IReadOnlyDictionary<string, ProviderHealthStatus> ProviderHealth => _health.Health;

    /// <summary>
    /// Get current rate limit status for all providers.
    /// </summary>
    public IReadOnlyDictionary<string, RateLimitStatus> RateLimitStatus => _rotation.GetAllStatus();

    public IReadOnlyList<DataGranularity> SupportedGranularities =>
        _providers
            .OfType<IHistoricalAggregateBarProvider>()
            .SelectMany(p => p.SupportedGranularities)
            .Distinct()
            .OrderBy(g => g)
            .ToArray();

    public CompositeHistoricalDataProvider(
        IEnumerable<IHistoricalDataProvider> providers,
        ISymbolResolver? symbolResolver = null,
        TimeSpan? failureBackoffDuration = null,
        bool enableCrossValidation = false,
        bool enableRateLimitRotation = true,
        double rateLimitRotationThreshold = 0.8,
        TimeSpan? maxRateLimitRetryBudget = null,
        ILogger? log = null,
        BackfillProgressTracker? progressTracker = null,
        IReadOnlyDictionary<string, ProviderValidationProfile>? validationProfiles = null,
        ProviderRateLimitHistory? rateLimitHistory = null,
        Func<CrossProviderTolerancePolicy>? crossValidationPolicy = null,
        bool ownsProviders = true,
        BackfillRoutingAdmission? routingAdmission = null,
        Action<BackfillRoutingAttempt>? captureAttempt = null,
        IReadOnlyList<string>? unavailablePreferences = null,
        IReadOnlyDictionary<string, int>? routingPriorities = null)
    {
        // Fabricated bars are a last resort even when their numeric priority is lower.
        _providers = routingAdmission is null
            ? BackfillRoutingSnapshot.Order(providers.Select(p => new BackfillRoutingProvider(p, p.Priority)))
                .Select(entry => entry.Provider).ToList()
            : providers.ToList();

        if (_providers.Count == 0 && routingAdmission is null)
            throw new ArgumentException("At least one provider is required", nameof(providers));

        _routingAdmission = routingAdmission;
        _captureAttempt = captureAttempt;
        _unavailablePreferences = unavailablePreferences ?? [];
        _routingPriorities = routingPriorities;
        _symbolResolver = symbolResolver;
        _validationProfiles = validationProfiles;
        foreach (var profile in validationProfiles?.Values ?? Enumerable.Empty<ProviderValidationProfile>())
            profile.Validate();
        _enableCrossValidation = enableCrossValidation;
        // Overall wall-clock budget for waiting out rate limits across all retry attempts.
        // Bounds the worst case (previously ~15 min: 3 retries x 5 min) to a single knob.
        _maxRateLimitRetryBudget = maxRateLimitRetryBudget ?? TimeSpan.FromMinutes(5);
        _log = log ?? LoggingSetup.ForContext<CompositeHistoricalDataProvider>();
        _progressTracker = progressTracker ?? new BackfillProgressTracker();
        _ownsProgressTracker = progressTracker is null;
        _ownsProviders = ownsProviders && routingAdmission is null;

        // Rate-limit aware rotation policy, backed by a per-provider rate-limit state tracker.
        var rateLimitTracker = routingAdmission?.Tracker ?? new ProviderRateLimitTracker(_log);
        if (routingAdmission is null)
        {
            foreach (var provider in _providers)
                rateLimitTracker.RegisterProvider(provider);
        }
        _rotation = new ProviderRotationStrategy(rateLimitTracker, enableRateLimitRotation, rateLimitRotationThreshold, rateLimitHistory);

        // Per-provider health status and failure backoff bookkeeping.
        _failureBackoffDuration = failureBackoffDuration ?? TimeSpan.FromMinutes(5);
        _health = routingAdmission?.Health ?? new ProviderHealthTracker(_providers.Select(p => p.Name), _failureBackoffDuration);

        // Best-effort cross-provider validation (only invoked when enabled).
        _validator = new CrossProviderValidator(_providers, ResolveSymbolForProviderAsync, _log, crossValidationPolicy,
            AdmitComparisonAsync, RecordComparisonFailure);
    }

    internal ProviderValidationProfile ResolveValidationProfile(string provider) =>
        ProviderValidationProfile.ResolveProfiles(_validationProfiles, provider);

    /// <summary>The underlying providers this composite routes between.</summary>
    public IReadOnlyList<IHistoricalDataProvider> Providers => _providers;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        // Available if any provider is available
        foreach (var provider in _providers)
        {
            if (await provider.IsAvailableAsync(ct).ConfigureAwait(false))
                return true;
        }
        return false;
    }

    public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => GetDailyBarsAsync(symbol, from, to, capture: null, ct);

    /// <param name="symbol">Canonical symbol.</param>
    /// <param name="from">First session, when bounded.</param>
    /// <param name="to">Last session, when bounded.</param>
    /// <param name="capture">Provenance capture for the run.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="captureAttempt">Routing attempt observer; replaces the composite's own for this call.</param>
    /// <param name="expectedSessions">Calendar sessions used solely for observed coverage.</param>
    /// <param name="observeAcquisition">
    /// Receives the evidence of the acquisition whose bars were accepted, for this call only.
    /// Providers without evidence capability are reported as unattested.
    /// </param>
    /// <remarks>
    /// Routing here has no stated purpose, so an explicitly partial acquisition is still accepted
    /// (as before), but it is reported as <c>completed-partial</c> with its refusals rather than
    /// <c>completed</c>. Consumers that need complete acquisitions use a source policy.
    /// </remarks>
    public async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to,
        BackfillProvenanceCapture? capture, CancellationToken ct, Action<BackfillRoutingAttempt>? captureAttempt = null,
        Action<HistoricalAcquisitionAttestation>? observeAcquisition = null, IReadOnlyCollection<DateOnly>? expectedSessions = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(symbol))
            throw new ArgumentException("Symbol is required", nameof(symbol));

        // Evidence is held per call and per returned result, never on the provider instance, so a
        // retried provider cannot overwrite the evidence of a result held back as stale. Keys are
        // weak: a discarded result is collectible together with its evidence.
        var acquisitions = new System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<HistoricalBar>, HistoricalAcquisitionAttestation>();
        return await ExecuteWithFailoverAsync<HistoricalBar>(
            symbol,
            operationLabel: "bars",
            candidateSelector: GetOrderedProviders,
            fetchAsync: async (provider, resolved, token) =>
            {
                HistoricalDailyBarAcquisition acquired;
                try
                {
                    acquired = provider is Polygon.PolygonHistoricalDataProvider polygon
                        ? await polygon.AcquireResolvedDailyAsync(symbol, resolved, from, to, token).ConfigureAwait(false)
                        : await HistoricalAcquisitionEvidence.AcquireAsync(provider, resolved, from, to, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    capture?.RecordFailure(provider, symbol, from, to, ex);
                    throw;
                }
                capture?.RecordAcquisition(ResolvedHistoricalSourceReader.Describe(provider), symbol, from, to,
                    acquired.Attestation, acquired.Bars.Count == 0 ? "empty" : "returned",
                    expectedSessions is null ? null : HistoricalSessionCoverage.Of(expectedSessions, acquired.Bars));
                var bound = BindDailyBars(acquired.Bars, symbol, resolved, provider.Name);
                acquisitions.AddOrUpdate(bound, acquired.Attestation);
                return bound;
            },
            describeAccepted: (_, accepted) =>
            {
                if (!acquisitions.TryGetValue(accepted, out var attestation))
                    return null;
                observeAcquisition?.Invoke(attestation);
                return attestation.Completeness == HistoricalAcquisitionCompleteness.Partial ? attestation.Describe() : null;
            },
            onSuccessAsync: _enableCrossValidation
                ? (bars, provider, token) => CrossValidateAsync(bars, symbol, from, to, provider, capture, token)
                : null,
            allFailedMessageFactory: summary => $"All providers failed for {symbol}: {summary}",
            rangeStart: from,
            rangeEnd: to,
            recencyEvaluator: (bars, provider) => BackfillBarValidation.EvaluateDailyRecency(bars, to,
                staleToleranceDays: ResolveValidationProfile(provider).StaleToleranceDays),
            capture: capture,
            ct: ct,
            captureAttempt: captureAttempt).ConfigureAwait(false);
    }

    // A comparison request obeys the same provider state as a serving request: failure backoff, the
    // shared rate-limit tracker, admission slots and the unmetered-request quota. It only ever takes a
    // free slot (never waits for one) because the serving request still holds its own slot, and two
    // jobs waiting on each other's provider would deadlock.
    private async ValueTask<IDisposable?> AdmitComparisonAsync(IHistoricalDataProvider provider, CancellationToken ct)
    {
        bool Unavailable() => _health.IsInBackoffPeriod(provider.Name) ||
            ((_rotation.Enabled || _routingAdmission is not null) && _rotation.IsRateLimited(provider.Name));

        if (Unavailable())
            return null;
        var slot = _routingAdmission?.TryAcquire(provider.Name);
        if (_routingAdmission is not null && slot is null)
            return null;
        try
        {
            if (provider is not IBackfillRequestMeteredProvider && HistoricalBackfillRequestScope.Current is { } observation)
            {
                await observation.BeforeUnmeteredFetch(provider, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (Unavailable())
                {
                    slot?.Dispose();
                    return null;
                }
                observation.UnmeteredFetchStarted?.Invoke(provider.Name);
            }
            _rotation.RecordRequest(provider.Name);
            return slot ?? new ComparisonLease();
        }
        catch
        {
            slot?.Dispose();
            throw;
        }
    }

    private void RecordComparisonFailure(IHistoricalDataProvider provider, Exception ex)
    {
        if (!IsRateLimitException(ex))
            return;
        HistoricalBackfillRequestScope.Current?.Throttled(provider.Name, "provider-rate-limit", null);
        _rotation.RecordRateLimitHit(provider.Name, ExtractRetryAfter(ex), ex, HasHttpTooManyRequestsStatus(ex) ? 429 : null);
    }

    private sealed class ComparisonLease : IDisposable
    {
        public void Dispose() { }
    }

    // Best-effort: the validator never throws except for caller cancellation. The typed outcome is
    // retained on the run's provenance capture so a receipt shows what the comparison found.
    private async Task CrossValidateAsync(IReadOnlyList<HistoricalBar> bars, string symbol, DateOnly? from, DateOnly? to,
        IHistoricalDataProvider provider, BackfillProvenanceCapture? capture, CancellationToken ct)
    {
        var outcome = await _validator.ValidateAsync(bars, symbol, from, to, provider.Name, ct).ConfigureAwait(false);
        capture?.RecordCrossValidation(outcome);
    }

    public Task<IReadOnlyList<AggregateBar>> GetAggregateBarsAsync(
        string symbol,
        DataGranularity granularity,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default) => GetAggregateBarsAsync(symbol, granularity, from, to, capture: null, ct);

    public async Task<IReadOnlyList<AggregateBar>> GetAggregateBarsAsync(
        string symbol, DataGranularity granularity, DateOnly? from, DateOnly? to,
        BackfillProvenanceCapture? capture, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(symbol))
            throw new ArgumentException("Symbol is required", nameof(symbol));

        if (!SupportedGranularities.Contains(granularity))
            throw new InvalidOperationException($"Composite provider does not support {granularity.ToDisplayName()} backfill.");

        return await ExecuteWithFailoverAsync<AggregateBar>(
            symbol,
            operationLabel: $"{granularity.ToDisplayName()} aggregate bars",
            candidateSelector: () => GetOrderedProviders().Where(p => SupportsAggregateBars(p, granularity)),
            fetchAsync: async (provider, resolved, token) =>
            {
                var bars = await ((IHistoricalAggregateBarProvider)provider)
                    .GetAggregateBarsAsync(resolved, granularity, from, to, token).ConfigureAwait(false);
                return BindAggregateBars(bars, symbol, resolved, provider.Name);
            },
            onSuccessAsync: null,
            allFailedMessageFactory: summary =>
                $"All aggregate-capable providers failed for {symbol} ({granularity.ToDisplayName()}): {summary}",
            rangeStart: from,
            rangeEnd: to,
            recencyEvaluator: null,
            capture: capture,
            ct: ct).ConfigureAwait(false);
    }

    // A vendor receives a provider-specific symbol. Restore the request identity when the row
    // names that verified alias, and attribute unstamped rows to the adapter that returned them.
    private static IReadOnlyList<HistoricalBar> BindDailyBars(
        IReadOnlyList<HistoricalBar> bars, string symbol, string resolved, string provider)
    {
        if (!bars.Any(bar => NeedsSource(bar.Source) || NeedsSymbol(bar.Symbol, symbol, resolved)))
            return bars;

        return bars.Select(bar => new HistoricalBar(
            NeedsSymbol(bar.Symbol, symbol, resolved) ? symbol : bar.Symbol,
            bar.SessionDate, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume,
            NeedsSource(bar.Source) ? provider : bar.Source, bar.SequenceNumber, bar.IsAdjusted, bar.PriceBasis)
        { AggregateWindow = bar.AggregateWindow, VolumeStatus = bar.VolumeStatus, ExactVolume = bar.ExactVolume }).ToArray();
    }

    private static IReadOnlyList<AggregateBar> BindAggregateBars(
        IReadOnlyList<AggregateBar> bars, string symbol, string resolved, string provider)
    {
        if (!bars.Any(bar => NeedsSource(bar.Source) || NeedsSymbol(bar.Symbol, symbol, resolved)))
            return bars;

        return bars.Select(bar => new AggregateBar(
            NeedsSymbol(bar.Symbol, symbol, resolved) ? symbol : bar.Symbol, bar.StartTime, bar.EndTime,
            bar.Open, bar.High, bar.Low, bar.Close, bar.Volume, bar.Vwap, bar.TradeCount, bar.Timeframe,
            NeedsSource(bar.Source) ? provider : bar.Source, bar.SequenceNumber)
        {
            VolumeStatus = bar.VolumeStatus,
            ExactVolume = bar.ExactVolume,
            ExactAccumulatedVolume = bar.ExactAccumulatedVolume,
            AccumulatedVolume = bar.AccumulatedVolume,
            QuoteActivity = bar.QuoteActivity,
            EndTimeDerived = bar.EndTimeDerived,
            VwapUnavailable = bar.VwapUnavailable,
            TradeCountUnavailable = bar.TradeCountUnavailable,
            Feed = bar.Feed,
            IsPartial = bar.IsPartial,
            ProviderRevision = bar.ProviderRevision
        }).ToArray();
    }

    private static bool NeedsSource(string? source) => string.IsNullOrWhiteSpace(source) ||
        string.Equals(source, "composite", StringComparison.OrdinalIgnoreCase);

    private static bool NeedsSymbol(string value, string symbol, string resolved) =>
        !string.Equals(value, symbol, StringComparison.Ordinal) &&
        string.Equals(value, resolved, StringComparison.OrdinalIgnoreCase);

    private static bool SupportsAggregateBars(IHistoricalDataProvider provider, DataGranularity granularity) =>
        provider is IHistoricalAggregateBarProvider aggregate && aggregate.SupportedGranularities.Contains(granularity);

    /// <summary>
    /// Shared failover skeleton for the daily-bar and aggregate-bar paths: iterate the ordered
    /// candidate providers, skipping backed-off and rate-limited ones, and return the first
    /// non-empty result that passes the optional recency evaluation. A stale result (e.g. a
    /// frozen dataset ending years before the requested range end) is held as a last-resort
    /// fallback while fresher providers are tried; if only stale data exists it is returned
    /// with an error-level log so consumers cannot mistake it for fresh coverage. If every
    /// candidate is rate limited it waits (bounded by <see cref="_maxRateLimitRetryBudget"/>,
    /// with jitter) for the earliest reset and retries. When all providers fail it raises the
    /// exhausted progress event and throws an <see cref="AggregateException"/>. Skipped
    /// candidates remain unavailable coverage; an empty list requires every candidate to
    /// have successfully returned no data.
    /// </summary>
    private async Task<IReadOnlyList<TResult>> ExecuteWithFailoverAsync<TResult>(
        string symbol,
        string operationLabel,
        Func<IEnumerable<IHistoricalDataProvider>> candidateSelector,
        Func<IHistoricalDataProvider, string, CancellationToken, Task<IReadOnlyList<TResult>>> fetchAsync,
        Func<IReadOnlyList<TResult>, IHistoricalDataProvider, CancellationToken, Task>? onSuccessAsync,
        Func<string, string> allFailedMessageFactory,
        DateOnly? rangeStart,
        DateOnly? rangeEnd,
        Func<IReadOnlyList<TResult>, string, StaleBarsVerdict?>? recencyEvaluator,
        BackfillProvenanceCapture? capture,
        CancellationToken ct,
        Action<BackfillRoutingAttempt>? captureAttempt = null,
        Func<IHistoricalDataProvider, IReadOnlyList<TResult>, string?>? describeAccepted = null)
    {
        using var historyScope = _rotation.ObserveRequests();
        var requestStartedAt = DateTimeOffset.UtcNow;
        var retryDeadline = requestStartedAt + _maxRateLimitRetryBudget;
        var providerAttempt = 0;
        IReadOnlyList<TResult>? freshestStaleResult = null;
        StaleBarsVerdict? freshestStaleVerdict = null;
        IHistoricalDataProvider? freshestStaleProvider = null;
        string? throttledProvider = null;
        var captureRouting = captureAttempt ?? _captureAttempt;
        if (captureRouting is not null)
        {
            foreach (var unavailable in _unavailablePreferences)
                captureRouting(new BackfillRoutingAttempt(symbol, unavailable, "provider-unavailable", 0, false));
        }

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = candidateSelector().ToArray();
            if (captureRouting is not null && candidates.Length > 1)
            {
                var preferred = _providers.FirstOrDefault(candidates.Contains);
                if (preferred is not null && !ReferenceEquals(candidates[0], preferred))
                    captureRouting(new BackfillRoutingAttempt(symbol, preferred.Name, "rotated-for-capacity", 0, false));
            }
            List<(string Provider, Exception Error)> errors = [];
            List<IHistoricalDataProvider> rateLimitedCandidates = [];
            var hasNonRateLimitFailure = false;

            void Report(
                string providerName,
                string status,
                int barsDownloaded = 0,
                string? error = null) =>
                RaiseProgress(
                    symbol,
                    providerName,
                    requestStartedAt,
                    barsDownloaded,
                    status,
                    error,
                    rangeStart,
                    rangeEnd,
                    providerAttempt,
                    attempt,
                    operationLabel);

            foreach (var provider in candidates)
            {
                ct.ThrowIfCancellationRequested();

                void Capture(string reason, int bars = 0, bool attempted = false) =>
                    captureRouting?.Invoke(new BackfillRoutingAttempt(symbol, provider.Name, reason, bars, attempted));

                bool SkipUnavailable()
                {
                    if (_health.IsInBackoffPeriod(provider.Name))
                    {
                        var unavailable = new DataProviderException(
                            "Provider is unavailable during failure backoff; coverage was not checked.",
                            provider: provider.Name, symbol: symbol);
                        capture?.Observe(provider, BackfillProviderObservation.Unavailable);
                        errors.Add((provider.Name, unavailable));
                        Report(provider.Name, "skipped-backoff", error: unavailable.Message);
                        Capture("skipped-backoff");
                        return true;
                    }
                    if ((_rotation.Enabled || _routingAdmission is not null) && _rotation.IsRateLimited(provider.Name))
                    {
                        var resetTime = _rotation.GetTimeUntilReset(provider.Name);
                        var unavailable = new RateLimitException(
                            "Provider is rate limited; coverage was not checked.",
                            provider: provider.Name, symbol: symbol, retryAfter: resetTime);
                        capture?.Observe(provider, BackfillProviderObservation.Unavailable);
                        errors.Add((provider.Name, unavailable));
                        rateLimitedCandidates.Add(provider);
                        HistoricalBackfillRequestScope.Current?.Throttled(provider.Name, "provider-rotation", null);
                        Report(provider.Name, "skipped-rate-limited", error: unavailable.Message);
                        Capture("skipped-rate-limited");
                        return true;
                    }
                    return false;
                }

                if (SkipUnavailable())
                    continue;

                var resolvedSymbol = await ResolveSymbolForProviderAsync(symbol, provider.Name, ct).ConfigureAwait(false);
                using var slot = _routingAdmission is null
                    ? null
                    : await _routingAdmission.AcquireAsync(provider.Name, ct).ConfigureAwait(false);
                // A caller ahead of us can establish a cooldown while we wait. Keep the
                // slot through outcome handling so that state is visible to the next waiter.
                ct.ThrowIfCancellationRequested();
                if (slot is not null && SkipUnavailable())
                    continue;
                var called = false;
                try
                {
                    _log.Information("Trying {Provider} for {Symbol} {Operation} (resolved: {Resolved})",
                        provider.Name, symbol, operationLabel, resolvedSymbol);
                    var validationProfile = ResolveValidationProfile(provider.Name);
                    _log.Debug("Applying provider validation profile {Provider} {StaleToleranceDays} {FutureSkewSeconds} {StaleThresholdSeconds} {MaxLatencyMs}",
                        provider.Name, validationProfile.StaleToleranceDays, validationProfile.FutureSkewSeconds, validationProfile.StaleThresholdSeconds, validationProfile.MaxLatencyMs);
                    if (provider is not IBackfillRequestMeteredProvider && HistoricalBackfillRequestScope.Current is { } observation)
                    {
                        await observation.BeforeUnmeteredFetch(provider, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if (slot is not null && SkipUnavailable())
                            continue;
                        observation.UnmeteredFetchStarted?.Invoke(provider.Name);
                    }

                    // The adapter about to receive the request determines the observed fallback.
                    if (throttledProvider is not null && throttledProvider != provider.Name)
                    {
                        _rotation.RecordRotation(throttledProvider, provider.Name);
                        throttledProvider = null;
                    }
                    providerAttempt++;
                    Report(provider.Name, "trying");
                    _rotation.RecordRequest(provider.Name);
                    capture?.Observe(provider, BackfillProviderObservation.Requested);
                    var startTime = DateTimeOffset.UtcNow;
                    called = true;
                    var results = await fetchAsync(provider, resolvedSymbol, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    var elapsed = DateTimeOffset.UtcNow - startTime;

                    if (results is { Count: > 0 })
                    {
                        // Update health status and clear any rate limit state
                        _health.UpdateHealth(provider.Name, true, $"Retrieved {results.Count} {operationLabel}", elapsed);
                        _health.ClearFailure(provider.Name);
                        if (_routingAdmission is null)
                            _rotation.ClearRateLimitState(provider.Name);

                        var staleVerdict = recencyEvaluator?.Invoke(results, provider.Name);
                        if (staleVerdict is not null)
                        {
                            capture?.Observe(provider, BackfillProviderObservation.Stale);
                            _log.Warning(
                                "Provider {Provider} returned stale {Operation} for {Symbol}: {StaleReason}. Trying fresher providers before accepting.",
                                provider.Name, operationLabel, symbol, staleVerdict.Description);
                            Report(provider.Name, "stale-data", results.Count, error: staleVerdict.Description);
                            Capture("stale-data", results.Count, attempted: true);

                            if (freshestStaleVerdict is null ||
                                staleVerdict.LatestSessionDate > freshestStaleVerdict.LatestSessionDate)
                            {
                                freshestStaleResult = results;
                                freshestStaleVerdict = staleVerdict;
                                freshestStaleProvider = provider;
                            }

                            continue;
                        }

                        WarnIfSimulated(provider, symbol, operationLabel);
                        // A nonempty answer is not a complete one: an acquisition the provider
                        // attests partial is accepted here but reported as partial.
                        var partialDetail = describeAccepted?.Invoke(provider, results);
                        var completedStatus = partialDetail is null ? "completed" : "completed-partial";
                        if (partialDetail is null)
                            _log.Information("Successfully retrieved {Count} {Operation} from {Provider} for {Symbol}",
                                results.Count, operationLabel, provider.Name, LogSanitizer.Sanitize(symbol));
                        else
                            _log.Warning("Retrieved an explicitly partial acquisition of {Count} {Operation} from {Provider} for {Symbol}: {Detail}",
                                results.Count, operationLabel, provider.Name, LogSanitizer.Sanitize(symbol), LogSanitizer.Sanitize(partialDetail));
                        Report(provider.Name, completedStatus, results.Count, error: partialDetail);

                        // Optionally validate against other providers
                        if (onSuccessAsync is not null)
                        {
                            await onSuccessAsync(results, provider, ct).ConfigureAwait(false);
                        }

                        capture?.Observe(provider, BackfillProviderObservation.Data);
                        Capture(completedStatus, results.Count, attempted: true);
                        return results;
                    }

                    _log.Debug("No {Operation} returned from {Provider} for {Symbol}, trying next", operationLabel, provider.Name, symbol);
                    Report(provider.Name, "no-data");
                    capture?.Observe(provider, BackfillProviderObservation.Empty);
                    Capture("no-data", attempted: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (called)
                        Capture("cancelled", attempted: true);
                    throw;
                }
                catch (Exception ex)
                {
                    capture?.Observe(provider, BackfillProviderObservation.Unavailable);
                    // Check if this is a rate limit error
                    if (called && IsRateLimitException(ex))
                    {
                        var retryAfter = ExtractRetryAfter(ex);
                        HistoricalBackfillRequestScope.Current?.Throttled(provider.Name, "provider-rate-limit", null);
                        _rotation.RecordRateLimitHit(provider.Name, retryAfter, ex,
                            HasHttpTooManyRequestsStatus(ex) ? 429 : null);
                        throttledProvider = provider.Name;
                        rateLimitedCandidates.Add(provider);
                        _log.Warning("Provider {Provider} hit rate limit for {Symbol} {Operation}, rotating to next provider",
                            provider.Name, symbol, operationLabel);
                        Report(provider.Name, "rate-limited", error: ex.Message);
                        Capture("rate-limited", attempted: true);
                    }
                    else
                    {
                        hasNonRateLimitFailure = true;
                        _log.Warning(ex, "Provider {Provider} failed for {Symbol} {Operation}", provider.Name, symbol, operationLabel);
                        if (called)
                            _health.RecordFailure(provider.Name, ex.Message);
                        Report(provider.Name, "failed", error: ex.Message);
                        Capture("failed", attempted: called);
                    }
                    errors.Add((provider.Name, ex));
                }
            }

            ct.ThrowIfCancellationRequested();

            // A throttled candidate can still recover even when another candidate is already
            // backed off. Preserve the retry policy for fresh failures and the shared time budget.
            if (_rotation.Enabled
                && rateLimitedCandidates.Count > 0
                && !hasNonRateLimitFailure
                && attempt < MaxRateLimitRetries)
            {
                var wait = _rotation.ComputeRateLimitWait(rateLimitedCandidates, retryDeadline);
                if (wait.HasValue)
                {
                    _log.Information(
                        "Waiting for rate-limited coverage for {Symbol} {Operation} (attempt {Attempt}/{MaxRetries}). Waiting {WaitTime} for rate limit reset...",
                        symbol, operationLabel, attempt + 1, MaxRateLimitRetries, wait.Value);
                    Report(Name, "waiting-for-rate-limit");
                    HistoricalBackfillRequestScope.Current?.Throttled(throttledProvider ?? rateLimitedCandidates[0].Name,
                        "provider-rate-limit", wait.Value);
                    await Task.Delay(wait.Value, ct).ConfigureAwait(false);
                    continue;
                }
            }

            // No provider produced a fresh result. If a stale result was held back, return it
            // loudly rather than failing outright — old data with an error-level signal beats
            // no data — but never let it masquerade as fresh coverage.
            if (freshestStaleResult is not null && freshestStaleProvider is not null)
            {
                _log.Error(
                    "All providers returned stale {Operation} for {Symbol}; accepting freshest stale result from {Provider} ({StaleReason})",
                    operationLabel, symbol, freshestStaleProvider.Name, freshestStaleVerdict!.Description);
                // The held result is the one returned, so its acquisition evidence is reported too.
                var stalePartialDetail = describeAccepted?.Invoke(freshestStaleProvider, freshestStaleResult);
                if (stalePartialDetail is not null)
                    _log.Warning("The accepted stale {Operation} for {Symbol} from {Provider} was also an explicitly partial acquisition: {Detail}",
                        operationLabel, LogSanitizer.Sanitize(symbol), freshestStaleProvider.Name, LogSanitizer.Sanitize(stalePartialDetail));
                Report(freshestStaleProvider.Name, "stale-data-accepted", freshestStaleResult.Count,
                    error: stalePartialDetail is null ? freshestStaleVerdict.Description : $"{freshestStaleVerdict.Description}; {stalePartialDetail}");
                capture?.Observe(freshestStaleProvider, BackfillProviderObservation.StaleAccepted);
                captureRouting?.Invoke(new BackfillRoutingAttempt(symbol, freshestStaleProvider.Name,
                    "stale-data-accepted", freshestStaleResult.Count, false));
                return freshestStaleResult;
            }

            // All providers failed
            if (errors.Count > 0)
            {
                var errorSummary = string.Join("; ", errors.Select(e => $"{e.Provider}: {e.Error.Message}"));
                Report(Name, "all-providers-failed", error: errorSummary);
                throw new AggregateException(allFailedMessageFactory(errorSummary), errors.Select(e => e.Error));
            }

            if (candidates.Length == 0)
            {
                const string error = "No eligible providers are available; coverage was not checked.";
                Report(Name, "all-providers-failed", error: error);
                throw new AggregateException(allFailedMessageFactory(error),
                    new DataProviderException(error, provider: Name, symbol: symbol));
            }

            _log.Warning("No data found from any provider for {Symbol} {Operation}", symbol, operationLabel);
            Report(Name, "no-data");
            return Array.Empty<TResult>();
        }
    }

    /// <summary>
    /// Publish a provider-attempt observation without letting subscriber latency or failures
    /// interrupt the data path.
    /// </summary>
    private void RaiseProgress(
        string symbol,
        string provider,
        DateTimeOffset startedAt,
        int barsDownloaded = 0,
        string? status = null,
        string? error = null,
        DateOnly? rangeStart = null,
        DateOnly? rangeEnd = null,
        int providerAttempt = 0,
        int retryRound = 0,
        string? operation = null)
    {
        var progress = new ProviderBackfillProgress(
            symbol,
            provider,
            barsDownloaded,
            TotalSymbols: 1,
            CurrentSymbolIndex: 1,
            startedAt,
            status,
            error,
            RangeStart: rangeStart,
            RangeEnd: rangeEnd,
            ProviderAttempt: providerAttempt,
            RetryRound: retryRound,
            Operation: operation,
            ObservedAt: DateTimeOffset.UtcNow);

        if (!_progressTracker.Publish(progress))
        {
            _log.Debug(
                "Provider progress tracker is closed; skipping {Status} observation for {Symbol} via {Provider}",
                status,
                symbol,
                provider);
        }
    }

    /// <summary>
    /// Get all providers ordered by rate limit capacity when rotation is enabled.
    /// </summary>
    private void WarnIfSimulated(IHistoricalDataProvider provider, string symbol, string operation)
    {
        if (provider.IsSimulated)
            _log.Warning("FABRICATED data fallback selected {Provider} for {Symbol} {Operation}; Sample={Sample}. Source provenance is retained.",
                provider.Name, symbol, operation, true);
    }

    private IEnumerable<IHistoricalDataProvider> GetOrderedProviders()
        => _rotation.OrderByAvailability(_providers);

    /// <summary>
    /// Check if an exception indicates a rate limit error from structured provider metadata.
    /// Adapters should map HTTP 429 responses to <see cref="RateLimitException"/>; raw
    /// <see cref="HttpRequestException.StatusCode"/> is accepted as a fallback for transport
    /// seams that preserve the status code without wrapping it.
    /// </summary>
    private static bool IsRateLimitException(Exception ex) =>
        FindRateLimitException(ex) is not null || HasHttpTooManyRequestsStatus(ex);

    /// <summary>
    /// Extract Retry-After duration from a structured <see cref="RateLimitException"/>, if available.
    /// </summary>
    private static TimeSpan? ExtractRetryAfter(Exception ex)
        => FindRateLimitException(ex)?.RetryAfter;

    internal static RateLimitException? FindRateLimitException(Exception ex)
    {
        if (ex is RateLimitException rateLimit)
            return rateLimit;

        if (ex is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                var match = FindRateLimitException(inner);
                if (match is not null)
                    return match;
            }
        }

        return ex.InnerException is null ? null : FindRateLimitException(ex.InnerException);
    }

    internal static bool HasHttpTooManyRequestsStatus(Exception ex)
    {
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
            return true;

        if (ex is AggregateException aggregate)
            return aggregate.Flatten().InnerExceptions.Any(HasHttpTooManyRequestsStatus);

        return ex.InnerException is not null && HasHttpTooManyRequestsStatus(ex.InnerException);
    }

    public async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        // A real-data chain must not conceal missing adjusted coverage with fabricated prices.
        // An explicitly synthetic-only development chain remains usable and is logged as simulated.
        var hasRealProvider = _providers.Any(provider => !provider.IsSimulated);
        bool CanServeAdjusted(IHistoricalDataProvider provider) => provider.Capabilities.AdjustedPrices &&
            (!hasRealProvider || !provider.IsSimulated);
        ct.ThrowIfCancellationRequested();
        if (!_providers.Any(CanServeAdjusted))
            throw new DataProviderException("No eligible provider can supply adjusted history. Raw bars were not substituted.",
                provider: Name, symbol: symbol);
        var bars = await ExecuteWithFailoverAsync<AdjustedHistoricalBar>(
            symbol,
            operationLabel: "adjusted daily bars",
            candidateSelector: () => GetOrderedProviders().Where(CanServeAdjusted),
            fetchAsync: (provider, resolved, token) => provider is Polygon.PolygonHistoricalDataProvider polygon
                ? polygon.GetResolvedAdjustedDailyAsync(symbol, resolved, from, to, token)
                : provider.GetAdjustedDailyBarsAsync(resolved, from, to, token),
            onSuccessAsync: null,
            allFailedMessageFactory: summary => $"Adjusted history is unavailable for {symbol}; raw bars were not substituted: {summary}",
            rangeStart: from,
            rangeEnd: to,
            recencyEvaluator: (result, provider) => BackfillBarValidation.EvaluateAdjustedDailyRecency(result, to,
                staleToleranceDays: ResolveValidationProfile(provider).StaleToleranceDays),
            capture: null,
            ct: ct).ConfigureAwait(false);
        if (bars.Count == 0)
            throw new DataProviderException("No provider could supply adjusted history. Raw bars were not substituted.",
                provider: Name, symbol: symbol);
        return bars;
    }

    /// <summary>
    /// Check health of all providers.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ProviderHealthStatus>> CheckAllProvidersHealthAsync(CancellationToken ct = default)
    {
        var tasks = _providers.Select(async p =>
        {
            var startTime = DateTimeOffset.UtcNow;
            try
            {
                var available = await p.IsAvailableAsync(ct).ConfigureAwait(false);
                var elapsed = DateTimeOffset.UtcNow - startTime;
                _health.UpdateHealth(p.Name, available, available ? "Healthy" : "Unavailable", elapsed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // A cancelled probe is not an unhealthy provider; record nothing.
                throw;
            }
            catch (Exception ex)
            {
                _health.UpdateHealth(p.Name, false, ex.Message);
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return _health.Health;
    }

    private async Task<string> ResolveSymbolForProviderAsync(string symbol, string providerName, CancellationToken ct)
    {
        if (_symbolResolver is null)
            return symbol;

        try
        {
            var mapped = await _symbolResolver.MapSymbolAsync(symbol, "input", providerName, ct).ConfigureAwait(false);
            return mapped ?? symbol;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Symbol resolution failed for {Symbol} -> {Provider}", symbol, providerName);
            return symbol;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var failures = new List<Exception>();

        if (_routingAdmission is null)
        {
            CaptureDisposalFailure(
                failures,
                _rotation.Dispose,
                "Failed to dispose the provider rotation strategy.");
        }

        if (_ownsProgressTracker)
        {
            CaptureDisposalFailure(
                failures,
                _progressTracker.Dispose,
                "Failed to dispose the owned backfill progress tracker.");
        }

        if (_ownsProviders)
        {
            foreach (var provider in _providers)
            {
                CaptureDisposalFailure(
                    failures,
                    provider.Dispose,
                    $"Failed to dispose historical provider '{provider.Name}'.");
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(
                "Composite historical provider disposal completed with failures.",
                failures);
        }
    }

    private static void CaptureDisposalFailure(
        ICollection<Exception> failures,
        Action dispose,
        string message)
    {
        try
        {
            dispose();
        }
        catch (Exception ex)
        {
            failures.Add(new InvalidOperationException(message, ex));
        }
    }
}

/// <summary>
/// Configuration for composite provider behavior.
/// </summary>
public sealed record CompositeProviderOptions
{
    /// <summary>
    /// Duration to skip a provider after failure.
    /// </summary>
    public TimeSpan FailureBackoffDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Enable cross-validation of data between providers.
    /// </summary>
    public bool EnableCrossValidation { get; init; } = false;

    /// <summary>
    /// Maximum number of retries per provider.
    /// </summary>
    public int MaxRetriesPerProvider { get; init; } = 2;

    /// <summary>
    /// Prefer providers that support adjusted prices.
    /// </summary>
    public bool PreferAdjustedPrices { get; init; } = true;

    /// <summary>
    /// Enable rate-limit aware provider rotation.
    /// When enabled, providers approaching their rate limit will be deprioritized
    /// and rate-limited providers will be skipped until their limit resets.
    /// </summary>
    public bool EnableRateLimitRotation { get; init; } = true;

    /// <summary>
    /// Threshold (0.0 to 1.0) at which a provider is considered "approaching" its rate limit.
    /// Providers exceeding this threshold will be deprioritized in favor of providers with more capacity.
    /// Default: 0.8 (80% of rate limit used).
    /// </summary>
    public double RateLimitRotationThreshold { get; init; } = 0.8;

    /// <summary>
    /// Overall wall-clock budget for waiting out provider rate limits across all retry attempts
    /// for a single request. Bounds the worst-case blocking time (jitter is applied to each wait).
    /// Default: 5 minutes.
    /// </summary>
    public TimeSpan MaxRateLimitRetryBudget { get; init; } = TimeSpan.FromMinutes(5);
}
