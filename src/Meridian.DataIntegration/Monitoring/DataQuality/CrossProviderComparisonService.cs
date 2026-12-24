using System.Collections.Concurrent;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Compares data across multiple providers to identify discrepancies and recommend best sources.
/// </summary>
public sealed class CrossProviderComparisonService : IDisposable
{
    private readonly ILogger _log = LoggingSetup.ForContext<CrossProviderComparisonService>();
    private readonly ConcurrentDictionary<string, ProviderDataTracker> _providerData = new();
    private readonly CrossProviderConfig _config;
    private readonly Func<string, string?>? _assetClassResolver;
    private volatile CrossProviderTolerancePolicy _policy;
    private readonly Timer _cleanupTimer;
    private volatile bool _isDisposed;

    /// <summary>
    /// Event raised when a significant discrepancy is detected.
    /// </summary>
    public event Action<ProviderDiscrepancy>? OnDiscrepancyDetected;

    public CrossProviderComparisonService(
        CrossProviderConfig? config = null,
        CrossProviderTolerancePolicy? policy = null,
        Func<string, string?>? assetClassResolver = null)
    {
        _config = config ?? CrossProviderConfig.Default;
        _policy = policy ?? _config.ToPolicy();
        _assetClassResolver = assetClassResolver;
        _cleanupTimer = new Timer(CleanupOldData, null,
            TimeSpan.FromHours(1), TimeSpan.FromHours(1));

        _log.Information("CrossProviderComparisonService initialized with {PriceThreshold}% price threshold",
            _config.PriceDiscrepancyThresholdPercent);
    }

    /// <summary>Comparison window and retention settings this monitor was created with.</summary>
    public CrossProviderConfig Config => _config;

    /// <summary>The tolerance policy currently used for new comparisons.</summary>
    public CrossProviderTolerancePolicy Policy => _policy;

    /// <summary>
    /// Replaces the tolerance policy. Takes effect for the next recorded event; already recorded
    /// discrepancies are kept as they were classified.
    /// </summary>
    public void UpdatePolicy(CrossProviderTolerancePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();
        _policy = policy;
        _log.Information(
            "Cross-provider tolerances updated: price {PricePercent}%, quote {QuotePercent}%, volume {VolumePercent}% ({VolumeMode}), {OverrideCount} asset-class overrides",
            policy.PriceTolerancePercent, policy.QuoteTolerancePercent, policy.VolumeTolerancePercent,
            policy.VolumeMode, policy.AssetClassOverrides?.Count ?? 0);
    }

    /// <summary>Resolves the live or proposed policy against this monitor's symbol lookup.</summary>
    public CrossProviderToleranceResolution ResolvePolicy(string symbol, CrossProviderTolerancePolicy? proposed = null)
        => CrossProviderToleranceResolver.Resolve(symbol, proposed ?? _policy, _assetClassResolver);

    /// <summary>
    /// Records a trade event from a provider for comparison.
    /// </summary>
    public void RecordTrade(
        string symbol,
        string provider,
        DateTimeOffset timestamp,
        decimal price,
        decimal volume,
        long? sequence = null)
    {
        if (_isDisposed)
            return;

        var key = GetKey(symbol, "Trade");
        var tracker = _providerData.GetOrAdd(key, _ => new ProviderDataTracker(symbol, "Trade"));
        tracker.RecordEvent(provider, timestamp, price, volume, sequence);

        // Check for cross-provider discrepancies
        CheckForDiscrepancies(tracker, timestamp, provider);
    }

    /// <summary>
    /// Records a quote event from a provider for comparison.
    /// </summary>
    public void RecordQuote(
        string symbol,
        string provider,
        DateTimeOffset timestamp,
        decimal bidPrice,
        decimal askPrice,
        decimal bidSize,
        decimal askSize)
    {
        if (_isDisposed)
            return;

        var key = GetKey(symbol, "Quote");
        var tracker = _providerData.GetOrAdd(key, _ => new ProviderDataTracker(symbol, "Quote"));
        tracker.RecordQuote(provider, timestamp, bidPrice, askPrice, bidSize, askSize);

        CheckForQuoteDiscrepancies(tracker, timestamp, provider);
    }

    /// <summary>
    /// Compares data from all providers for a symbol/date.
    /// </summary>
    public CrossProviderComparison Compare(string symbol, DateOnly date, string eventType = "Trade")
    {
        var key = GetKey(symbol, eventType);
        if (!_providerData.TryGetValue(key, out var tracker))
        {
            return CreateEmptyComparison(symbol, date, eventType);
        }

        var summaries = tracker.GetProviderSummaries(date);
        var discrepancies = tracker.GetDiscrepancies(date);

        // Determine recommended provider based on completeness and accuracy
        var recommended = summaries
            .OrderByDescending(s => s.CompletenessScore)
            .ThenByDescending(s => s.EventCount)
            .ThenBy(s => s.GapCount)
            .FirstOrDefault()?.Provider ?? "unknown";

        // Mark the recommended provider
        summaries = summaries.Select(s => s with { IsRecommended = s.Provider == recommended }).ToList();

        return new CrossProviderComparison(
            Symbol: symbol,
            Date: date,
            EventType: eventType,
            Providers: summaries,
            Discrepancies: discrepancies,
            RecommendedProvider: recommended,
            ComparedAt: DateTimeOffset.UtcNow
        )
        {
            ComparisonCount = tracker.GetComparisonCount(date)
        };
    }

    /// <summary>
    /// The latest price checks of <paramref name="provider"/> against each other provider, taken
    /// within the comparison window of <paramref name="at"/>. Volume is left out. Empty when the
    /// provider was not compared then, which is not agreement.
    /// </summary>
    /// <param name="eventType"><c>Trade</c> or <c>Quote</c>.</param>
    public IReadOnlyList<ProviderPriceVerdict> GetPriceVerdicts(string symbol, string eventType, string provider, DateTimeOffset at)
        => _providerData.TryGetValue(GetKey(symbol, eventType), out var tracker)
            ? tracker.GetVerdicts(provider, at, TimeSpan.FromSeconds(_config.ComparisonWindowSeconds))
            : [];

    /// <summary>
    /// Gets all providers tracking a symbol.
    /// </summary>
    public IReadOnlyList<string> GetProvidersForSymbol(string symbol, string eventType = "Trade")
    {
        var key = GetKey(symbol, eventType);
        if (!_providerData.TryGetValue(key, out var tracker))
        {
            return Array.Empty<string>();
        }
        return tracker.GetProviders();
    }

    /// <summary>
    /// Gets discrepancies for a date across all symbols.
    /// </summary>
    public IReadOnlyList<ProviderDiscrepancy> GetDiscrepanciesForDate(DateOnly date)
    {
        return _providerData.Values
            .SelectMany(t => t.GetDiscrepancies(date))
            .OrderByDescending(d => d.Timestamp)
            .ToList();
    }

    /// <summary>
    /// Gets recent discrepancies.
    /// </summary>
    public IReadOnlyList<ProviderDiscrepancy> GetRecentDiscrepancies(int count = 100)
    {
        return _providerData.Values
            .SelectMany(t => t.GetRecentDiscrepancies(count))
            .OrderByDescending(d => d.Timestamp)
            .Take(count)
            .ToList();
    }

    /// <summary>
    /// Gets provider comparison statistics.
    /// </summary>
    public ProviderComparisonStatistics GetStatistics()
    {
        // Informational discrepancies (volume in Informational mode) stay visible in discrepancy
        // lists but are not alerts, so they are excluded from the statistics' alert counts.
        var allDiscrepancies = _providerData.Values
            .SelectMany(t => t.GetRecentDiscrepancies(1000))
            .Where(d => !d.IsInformational)
            .ToList();

        var providerCounts = _providerData.Values
            .SelectMany(t => t.GetProviders())
            .GroupBy(p => p)
            .ToDictionary(g => g.Key, g => g.Count());

        var discrepanciesBySeverity = allDiscrepancies
            .GroupBy(d => d.Severity)
            .ToDictionary(g => g.Key, g => g.Count());

        var discrepanciesByType = allDiscrepancies
            .GroupBy(d => d.DiscrepancyType)
            .ToDictionary(g => g.Key, g => g.Count());

        return new ProviderComparisonStatistics(
            SymbolsTracked: _providerData.Count,
            ProvidersActive: providerCounts.Keys.Count,
            TotalDiscrepancies: allDiscrepancies.Count,
            DiscrepanciesBySeverity: discrepanciesBySeverity,
            DiscrepanciesByType: discrepanciesByType,
            MostDiscrepantProviderPairs: GetMostDiscrepantPairs(allDiscrepancies),
            CalculatedAt: DateTimeOffset.UtcNow
        );
    }

    private void CheckForDiscrepancies(ProviderDataTracker tracker, DateTimeOffset timestamp, string triggerProvider)
    {
        var recentData = tracker.GetRecentDataByProvider(TimeSpan.FromSeconds(_config.ComparisonWindowSeconds));
        if (recentData.Count < 2)
            return;

        var resolution = ResolvePolicy(tracker.Symbol);
        var tolerances = resolution.Tolerances;

        var providers = recentData.Keys.ToList();
        for (int i = 0; i < providers.Count - 1; i++)
        {
            for (int j = i + 1; j < providers.Count; j++)
            {
                var p1Data = recentData[providers[i]];
                var p2Data = recentData[providers[j]];

                if (p1Data.Count == 0 || p2Data.Count == 0)
                    continue;

                tracker.RecordComparison(timestamp);

                var latestP1 = p1Data[^1];
                var latestP2 = p2Data[^1];

                // Check price discrepancy
                if (latestP1.Price > 0 && latestP2.Price > 0)
                {
                    var priceDiff = Math.Abs(latestP1.Price - latestP2.Price);
                    var priceDiffPercent = priceDiff / Math.Max(latestP1.Price, latestP2.Price) * 100;

                    if ((double)priceDiffPercent <= tolerances.PriceTolerancePercent)
                    {
                        tracker.RecordVerdict(new(providers[i], providers[j], "Price", timestamp, latestP1.Price, latestP2.Price, null));
                    }
                    else
                    {
                        var discrepancy = new ProviderDiscrepancy(
                            Timestamp: timestamp,
                            DiscrepancyType: "PriceDifference",
                            Provider1: providers[i],
                            Provider2: providers[j],
                            Field: "Price",
                            Value1: latestP1.Price.ToString("F4"),
                            Value2: latestP2.Price.ToString("F4"),
                            Difference: (double)priceDiff,
                            Severity: ClassifyDiscrepancySeverity(priceDiffPercent)
                        )
                        {
                            Inputs = new ComparisonInputs(triggerProvider, latestP1.Timestamp, latestP2.Timestamp, latestP1.Price, latestP2.Price),
                            PolicyResolution = resolution,
                            RelativeDifferencePercent = priceDiffPercent
                        };

                        Publish(tracker, discrepancy);
                    }
                }

                if (tolerances.VolumeMode != CrossProviderVolumeMode.Off &&
                    latestP1.Volume > 0 && latestP2.Volume > 0)
                {
                    var volumeDiff = Math.Abs(latestP1.Volume - latestP2.Volume);
                    var volumeDiffPercent = volumeDiff / Math.Max(latestP1.Volume, latestP2.Volume) * 100;

                    if ((double)volumeDiffPercent > tolerances.VolumeTolerancePercent)
                    {
                        var informational = tolerances.VolumeMode == CrossProviderVolumeMode.Informational;
                        var discrepancy = new ProviderDiscrepancy(
                            Timestamp: timestamp,
                            DiscrepancyType: "VolumeDifference",
                            Provider1: providers[i],
                            Provider2: providers[j],
                            Field: "Volume",
                            Value1: latestP1.Volume.ToString("F4"),
                            Value2: latestP2.Volume.ToString("F4"),
                            Difference: (double)volumeDiff,
                            Severity: informational ? DiscrepancySeverity.Low : ClassifyDiscrepancySeverity(volumeDiffPercent)
                        )
                        {
                            IsInformational = informational,
                            Inputs = new ComparisonInputs(triggerProvider, latestP1.Timestamp, latestP2.Timestamp, latestP1.Volume, latestP2.Volume),
                            PolicyResolution = resolution,
                            RelativeDifferencePercent = volumeDiffPercent
                        };

                        Publish(tracker, discrepancy);
                    }
                }
            }
        }
    }

    private void CheckForQuoteDiscrepancies(ProviderDataTracker tracker, DateTimeOffset timestamp, string triggerProvider)
    {
        var recentQuotes = tracker.GetRecentQuotesByProvider(TimeSpan.FromSeconds(_config.ComparisonWindowSeconds));
        if (recentQuotes.Count < 2)
            return;

        var resolution = ResolvePolicy(tracker.Symbol);
        var tolerances = resolution.Tolerances;

        var providers = recentQuotes.Keys.ToList();
        for (int i = 0; i < providers.Count - 1; i++)
        {
            for (int j = i + 1; j < providers.Count; j++)
            {
                var q1List = recentQuotes[providers[i]];
                var q2List = recentQuotes[providers[j]];

                if (q1List.Count == 0 || q2List.Count == 0)
                    continue;

                tracker.RecordComparison(timestamp);

                var q1 = q1List[^1];
                var q2 = q2List[^1];

                // Check bid price discrepancy
                if (q1.BidPrice > 0 && q2.BidPrice > 0)
                {
                    var bidDiff = Math.Abs(q1.BidPrice - q2.BidPrice);
                    var bidDiffPercent = bidDiff / Math.Max(q1.BidPrice, q2.BidPrice) * 100;

                    if ((double)bidDiffPercent <= tolerances.QuoteTolerancePercent)
                    {
                        tracker.RecordVerdict(new(providers[i], providers[j], "BidPrice", timestamp, q1.BidPrice, q2.BidPrice, null));
                    }
                    else
                    {
                        var discrepancy = new ProviderDiscrepancy(
                            Timestamp: timestamp,
                            DiscrepancyType: "BidPriceDifference",
                            Provider1: providers[i],
                            Provider2: providers[j],
                            Field: "BidPrice",
                            Value1: q1.BidPrice.ToString("F4"),
                            Value2: q2.BidPrice.ToString("F4"),
                            Difference: (double)bidDiff,
                            Severity: ClassifyDiscrepancySeverity(bidDiffPercent)
                        )
                        {
                            Inputs = new ComparisonInputs(triggerProvider, q1.Timestamp, q2.Timestamp, q1.BidPrice, q2.BidPrice),
                            PolicyResolution = resolution,
                            RelativeDifferencePercent = bidDiffPercent
                        };

                        Publish(tracker, discrepancy);
                    }
                }

                if (q1.AskPrice > 0 && q2.AskPrice > 0)
                {
                    var askDiff = Math.Abs(q1.AskPrice - q2.AskPrice);
                    var askDiffPercent = askDiff / Math.Max(q1.AskPrice, q2.AskPrice) * 100;

                    if ((double)askDiffPercent <= tolerances.QuoteTolerancePercent)
                    {
                        tracker.RecordVerdict(new(providers[i], providers[j], "AskPrice", timestamp, q1.AskPrice, q2.AskPrice, null));
                    }
                    else
                    {
                        var discrepancy = new ProviderDiscrepancy(
                            Timestamp: timestamp,
                            DiscrepancyType: "AskPriceDifference",
                            Provider1: providers[i],
                            Provider2: providers[j],
                            Field: "AskPrice",
                            Value1: q1.AskPrice.ToString("F4"),
                            Value2: q2.AskPrice.ToString("F4"),
                            Difference: (double)askDiff,
                            Severity: ClassifyDiscrepancySeverity(askDiffPercent)
                        )
                        {
                            Inputs = new ComparisonInputs(triggerProvider, q1.Timestamp, q2.Timestamp, q1.AskPrice, q2.AskPrice),
                            PolicyResolution = resolution,
                            RelativeDifferencePercent = askDiffPercent
                        };

                        Publish(tracker, discrepancy);
                    }
                }
            }
        }
    }

    private void Publish(ProviderDataTracker tracker, ProviderDiscrepancy discrepancy)
    {
        discrepancy = discrepancy with { Symbol = tracker.Symbol };
        tracker.RecordDiscrepancy(discrepancy);
        if (discrepancy.Field != "Volume" && discrepancy.Inputs is { } pair)
        {
            tracker.RecordVerdict(new(discrepancy.Provider1, discrepancy.Provider2, discrepancy.Field, discrepancy.Timestamp,
                pair.FirstValue, pair.SecondValue, discrepancy));
        }

        RaiseDiscrepancyEvent(discrepancy);
    }

    private void RaiseDiscrepancyEvent(ProviderDiscrepancy discrepancy)
    {
        try
        {
            OnDiscrepancyDetected?.Invoke(discrepancy);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error in discrepancy detected event handler");
        }
    }

    private static DiscrepancySeverity ClassifyDiscrepancySeverity(decimal differencePercent)
    {
        return differencePercent switch
        {
            < 0.5m => DiscrepancySeverity.Low,
            < 1.0m => DiscrepancySeverity.Medium,
            < 5.0m => DiscrepancySeverity.High,
            _ => DiscrepancySeverity.Critical
        };
    }

    private static IReadOnlyList<(string Pair, int Count)> GetMostDiscrepantPairs(List<ProviderDiscrepancy> discrepancies)
    {
        return discrepancies
            .GroupBy(d => $"{d.Provider1}/{d.Provider2}")
            .Select(g => (Pair: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .Take(5)
            .ToList();
    }

    private static CrossProviderComparison CreateEmptyComparison(string symbol, DateOnly date, string eventType)
    {
        return new CrossProviderComparison(
            Symbol: symbol,
            Date: date,
            EventType: eventType,
            Providers: Array.Empty<ProviderDataSummary>(),
            Discrepancies: Array.Empty<ProviderDiscrepancy>(),
            RecommendedProvider: "none",
            ComparedAt: DateTimeOffset.UtcNow
        );
    }

    private static string GetKey(string symbol, string eventType) => $"{symbol.ToUpperInvariant()}:{eventType}";

    private void CleanupOldData(object? state)
    {
        if (_isDisposed)
            return;

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-_config.RetentionDays);
            foreach (var tracker in _providerData.Values)
            {
                tracker.Cleanup(cutoff);
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error during cross-provider comparison cleanup");
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _cleanupTimer.Dispose();
        _providerData.Clear();
    }

    /// <summary>
    /// Tracks data from multiple providers for a single symbol/event type.
    /// </summary>
    private sealed class ProviderDataTracker
    {
        private readonly object _lock = new();
        private readonly string _symbol;
        private readonly string _eventType;
        private readonly Dictionary<string, List<ProviderDataPoint>> _dataByProvider = new();
        private readonly Dictionary<string, List<QuoteDataPoint>> _quotesByProvider = new();
        private readonly List<ProviderDiscrepancy> _discrepancies = new();
        private readonly Dictionary<DateOnly, int> _comparisonsByUtcDate = new();
        // Read while a strategy places an order, so it does not share the observation lock.
        private readonly ConcurrentDictionary<(string, string, string), ProviderPriceVerdict> _verdicts = new();

        public ProviderDataTracker(string symbol, string eventType)
        {
            _symbol = symbol;
            _eventType = eventType;
        }

        public string Symbol => _symbol;

        public void RecordEvent(string provider, DateTimeOffset timestamp, decimal price, decimal volume, long? sequence)
        {
            lock (_lock)
            {
                if (!_dataByProvider.TryGetValue(provider, out var list))
                {
                    list = new List<ProviderDataPoint>();
                    _dataByProvider[provider] = list;
                }

                list.Add(new ProviderDataPoint(timestamp, price, volume, sequence));

                // Keep only recent data
                while (list.Count > 10000)
                {
                    list.RemoveAt(0);
                }
            }
        }

        public void RecordQuote(string provider, DateTimeOffset timestamp, decimal bidPrice, decimal askPrice, decimal bidSize, decimal askSize)
        {
            lock (_lock)
            {
                if (!_quotesByProvider.TryGetValue(provider, out var list))
                {
                    list = new List<QuoteDataPoint>();
                    _quotesByProvider[provider] = list;
                }

                list.Add(new QuoteDataPoint(timestamp, bidPrice, askPrice, bidSize, askSize));

                while (list.Count > 10000)
                {
                    list.RemoveAt(0);
                }
            }
        }

        public void RecordDiscrepancy(ProviderDiscrepancy discrepancy)
        {
            lock (_lock)
            {
                _discrepancies.Add(discrepancy);
                while (_discrepancies.Count > 1000)
                {
                    _discrepancies.RemoveAt(0);
                }
            }
        }

        public void RecordVerdict(ProviderPriceVerdict verdict)
            => _verdicts[(verdict.Provider1, verdict.Provider2, verdict.Field)] = verdict;

        public IReadOnlyList<ProviderPriceVerdict> GetVerdicts(string provider, DateTimeOffset at, TimeSpan window)
            => _verdicts.Values
                .Where(verdict => (verdict.At - at).Duration() <= window &&
                    (string.Equals(verdict.Provider1, provider, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(verdict.Provider2, provider, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

        public void RecordComparison(DateTimeOffset timestamp)
        {
            var date = DateOnly.FromDateTime(timestamp.UtcDateTime);
            lock (_lock)
            {
                _comparisonsByUtcDate[date] = _comparisonsByUtcDate.GetValueOrDefault(date) + 1;
            }
        }

        public int GetComparisonCount(DateOnly date)
        {
            lock (_lock)
            {
                return _comparisonsByUtcDate.GetValueOrDefault(date);
            }
        }

        public IReadOnlyList<string> GetProviders()
        {
            lock (_lock)
            {
                return _dataByProvider.Keys.Union(_quotesByProvider.Keys).ToList();
            }
        }

        public Dictionary<string, List<ProviderDataPoint>> GetRecentDataByProvider(TimeSpan window)
        {
            var cutoff = DateTimeOffset.UtcNow - window;
            lock (_lock)
            {
                return _dataByProvider.ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value.Where(p => p.Timestamp >= cutoff).ToList()
                );
            }
        }

        public Dictionary<string, List<QuoteDataPoint>> GetRecentQuotesByProvider(TimeSpan window)
        {
            var cutoff = DateTimeOffset.UtcNow - window;
            lock (_lock)
            {
                return _quotesByProvider.ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value.Where(p => p.Timestamp >= cutoff).ToList()
                );
            }
        }

        public IReadOnlyList<ProviderDataSummary> GetProviderSummaries(DateOnly date)
        {
            lock (_lock)
            {
                var summaries = new List<ProviderDataSummary>();

                // A tracker holds either trades or quotes (the key includes the event type), so
                // quote trackers must be summarized from their quote observations.
                var observationsByProvider = _dataByProvider
                    .Select(kvp => (Provider: kvp.Key, Timestamps: kvp.Value.Select(d => d.Timestamp)))
                    .Concat(_quotesByProvider.Select(kvp => (Provider: kvp.Key, Timestamps: kvp.Value.Select(q => q.Timestamp))));

                foreach (var (provider, timestamps) in observationsByProvider)
                {
                    var dateData = timestamps
                        .Where(t => DateOnly.FromDateTime(t.UtcDateTime) == date)
                        .Select(t => new { Timestamp = t })
                        .ToList();
                    if (dateData.Count == 0)
                        continue;

                    var firstEvent = dateData.Min(d => d.Timestamp);
                    var lastEvent = dateData.Max(d => d.Timestamp);
                    var coverage = lastEvent - firstEvent;

                    // Calculate gaps
                    var gapCount = 0;
                    for (int i = 1; i < dateData.Count; i++)
                    {
                        if ((dateData[i].Timestamp - dateData[i - 1].Timestamp).TotalSeconds > 60)
                        {
                            gapCount++;
                        }
                    }

                    var completeness = Math.Max(0, 1.0 - (gapCount * 0.05)); // 5% penalty per gap

                    summaries.Add(new ProviderDataSummary(
                        Provider: provider,
                        EventCount: dateData.Count,
                        FirstEvent: firstEvent,
                        LastEvent: lastEvent,
                        Coverage: coverage,
                        GapCount: gapCount,
                        CompletenessScore: Math.Round(completeness, 4),
                        Latency: 0, // Would need latency tracking
                        IsRecommended: false
                    ));
                }

                return summaries;
            }
        }

        public IReadOnlyList<ProviderDiscrepancy> GetDiscrepancies(DateOnly date)
        {
            lock (_lock)
            {
                return _discrepancies
                    .Where(d => DateOnly.FromDateTime(d.Timestamp.UtcDateTime) == date)
                    .ToList();
            }
        }

        public IReadOnlyList<ProviderDiscrepancy> GetRecentDiscrepancies(int count)
        {
            lock (_lock)
            {
                return _discrepancies
                    .OrderByDescending(d => d.Timestamp)
                    .Take(count)
                    .ToList();
            }
        }

        public void Cleanup(DateTimeOffset cutoff)
        {
            lock (_lock)
            {
                foreach (var list in _dataByProvider.Values)
                {
                    list.RemoveAll(d => d.Timestamp < cutoff);
                }

                foreach (var list in _quotesByProvider.Values)
                {
                    list.RemoveAll(d => d.Timestamp < cutoff);
                }

                _discrepancies.RemoveAll(d => d.Timestamp < cutoff);

                var cutoffDate = DateOnly.FromDateTime(cutoff.UtcDateTime);
                foreach (var date in _comparisonsByUtcDate.Keys.Where(d => d < cutoffDate).ToList())
                {
                    _comparisonsByUtcDate.Remove(date);
                }
            }
        }
    }

    private readonly record struct ProviderDataPoint(
        DateTimeOffset Timestamp,
        decimal Price,
        decimal Volume,
        long? Sequence
    );

    private readonly record struct QuoteDataPoint(
        DateTimeOffset Timestamp,
        decimal BidPrice,
        decimal AskPrice,
        decimal BidSize,
        decimal AskSize
    );
}

/// <summary>The latest check of one price field between two providers.</summary>
/// <param name="At">Event time that prompted the check.</param>
/// <param name="Discrepancy">The difference above tolerance; null when they were within it.</param>
public sealed record ProviderPriceVerdict(
    string Provider1, string Provider2, string Field, DateTimeOffset At, decimal Value1, decimal Value2,
    ProviderDiscrepancy? Discrepancy);

/// <summary>
/// Configuration for cross-provider comparison.
/// </summary>
public sealed record CrossProviderConfig
{
    public double PriceDiscrepancyThresholdPercent { get; init; } = 0.5;
    public double QuoteDiscrepancyThresholdPercent { get; init; } = 0.5;
    public double VolumeDiscrepancyThresholdPercent { get; init; } = 10.0;
    public int ComparisonWindowSeconds { get; init; } = 5;
    public int RetentionDays { get; init; } = 7;

    public static CrossProviderConfig Default => new();

    /// <summary>The equivalent tolerance policy for these thresholds (volume alerts, no overrides).</summary>
    public CrossProviderTolerancePolicy ToPolicy() => new(
        PriceTolerancePercent: PriceDiscrepancyThresholdPercent,
        QuoteTolerancePercent: QuoteDiscrepancyThresholdPercent,
        VolumeTolerancePercent: VolumeDiscrepancyThresholdPercent);
}

/// <summary>
/// Provider comparison statistics.
/// </summary>
public sealed record ProviderComparisonStatistics(
    int SymbolsTracked,
    int ProvidersActive,
    int TotalDiscrepancies,
    Dictionary<DiscrepancySeverity, int> DiscrepanciesBySeverity,
    Dictionary<string, int> DiscrepanciesByType,
    IReadOnlyList<(string Pair, int Count)> MostDiscrepantProviderPairs,
    DateTimeOffset CalculatedAt
);
