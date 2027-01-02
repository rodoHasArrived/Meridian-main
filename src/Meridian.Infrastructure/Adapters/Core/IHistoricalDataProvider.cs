using System.Threading;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.ProviderSdk;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Unified contract for fetching historical data from vendors.
/// Consolidates previous V1, V2, and Extended interfaces into a single contract
/// with optional capabilities indicated by properties.
/// </summary>
/// <remarks>
/// This interface is the core contract for ADR-001 (Provider Abstraction Pattern).
/// All historical data providers must implement this interface for backfill operations.
///
/// Capabilities are indicated via properties (SupportsXxx) rather than interface
/// inheritance, allowing consumers to check capabilities without type casting.
///
/// Implements <see cref="IProviderMetadata"/> for unified provider discovery
/// and capability reporting across all provider types.
/// </remarks>
[ImplementsAdr("ADR-001", "Core historical data provider contract")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
public interface IHistoricalDataProvider : IProviderMetadata, IDisposable
{

    /// <summary>
    /// Unique identifier for the provider (e.g., "alpaca", "tiingo").
    /// </summary>
    string Name { get; }

    /// <summary>Request typed observations over inclusive session dates. Inspect Capabilities.Measurements first.</summary>
    Task<IReadOnlyList<HistoricalObservation>> GetDailyMeasurementsAsync(HistoricalMeasurementRequest request,
        DateOnly from, DateOnly to, CancellationToken ct = default)
        => throw new NotSupportedException($"{Name} does not support typed daily history.");

    /// <summary>Request typed observations over an intraday interval.</summary>
    Task<IReadOnlyList<HistoricalObservation>> GetIntradayMeasurementsAsync(HistoricalMeasurementRequest request,
        DateTimeOffset start, DateTimeOffset end, string barSize, CancellationToken ct = default)
        => throw new NotSupportedException($"{Name} does not support typed intraday history.");

    /// <summary>
    /// Human-readable display name.
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// Description of the provider's capabilities and data coverage.
    /// </summary>
    string Description { get; }



    /// <summary>
    /// True when this provider fabricates bars instead of returning real observed market data.
    /// Mirrors <see cref="Meridian.ProviderSdk.IMarketDataClient.IsSimulated"/> for the historical
    /// lane, which feeds backfill and daily fair-value valuation. Valuation, ledger, and reporting
    /// surfaces use it to classify derived figures, so a fabricated price is never presented as an
    /// observable market input.
    /// </summary>
    /// <remarks>
    /// This is the primary, explicit signal. Consumers should also treat a bar whose own
    /// <c>Source</c> tag is a structured simulated-origin token as non-real, because an aggregator
    /// such as <see cref="CompositeHistoricalDataProvider"/> is not itself simulated yet can serve
    /// a fabricated bar from a constituent provider.
    /// </remarks>
    bool IsSimulated => false;

    /// <summary>
    /// Identifies the dataset this instance serves beyond its <see cref="Name"/>, such as the
    /// market-data feed and price adjustment. Backfill resume only treats dates as already
    /// covered when they were written from the same provider and the same value here.
    /// Default: <c>"default"</c> for providers with a single dataset.
    /// </summary>
    string CoverageFeed => "default";

    /// <summary>
    /// Priority for fallback ordering (lower = higher priority, tried first).
    /// Default: 100 for basic providers.
    /// </summary>
    int Priority => 100;

    /// <summary>
    /// Minimum delay between API calls to respect rate limits.
    /// Default: no delay.
    /// </summary>
    TimeSpan RateLimitDelay => TimeSpan.Zero;

    /// <summary>
    /// Maximum number of requests allowed per time window.
    /// Default: unlimited.
    /// </summary>
    int MaxRequestsPerWindow => int.MaxValue;

    /// <summary>
    /// Time window for rate limiting (e.g., 1 minute, 1 hour).
    /// Default: 1 hour.
    /// </summary>
    TimeSpan RateLimitWindow => TimeSpan.FromHours(1);



    /// <summary>
    /// Consolidated capability flags for this provider.
    /// Prefer using this property over the individual SupportsXxx properties.
    /// </summary>
    HistoricalDataCapabilities Capabilities => HistoricalDataCapabilities.None;

    /// <summary>
    /// The price basis this provider's <see cref="GetDailyBarsAsync(string, DateOnly?, DateOnly?, CancellationToken)"/>
    /// is expected to return, declared before any request so source resolution can exclude it when
    /// a consumer requires another basis. <see cref="HistoricalPriceBasis.Unknown"/> (the default)
    /// declares nothing. It is an expectation, not a guarantee: consumers that gate on it still
    /// check the <see cref="HistoricalBar.PriceBasis"/> of every returned bar.
    /// </summary>
    HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.Unknown;

    /// <summary>
    /// Whether this provider returns split/dividend adjusted prices.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    bool SupportsAdjustedPrices => Capabilities.AdjustedPrices;

    /// <summary>
    /// Whether this provider supports intraday bar data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    bool SupportsIntraday => Capabilities.Intraday;

    /// <summary>
    /// Whether this provider includes dividend data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    bool SupportsDividends => Capabilities.Dividends;

    /// <summary>
    /// Whether this provider includes split data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    bool SupportsSplits => Capabilities.Splits;

    /// <summary>
    /// Whether this provider supports historical quote (NBBO) data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    bool SupportsQuotes => Capabilities.Quotes;

    /// <summary>
    /// Whether this provider supports historical trade data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    bool SupportsTrades => Capabilities.Trades;

    /// <summary>
    /// Whether this provider supports historical auction data.
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    bool SupportsAuctions => Capabilities.Auctions;

    /// <summary>
    /// Market regions/countries supported (e.g., "US", "UK", "DE").
    /// </summary>
    /// <remarks>Delegates to <see cref="Capabilities"/>. Kept for backwards compatibility.</remarks>
    IReadOnlyList<string> SupportedMarkets => Capabilities.SupportedMarkets;



    /// <summary>
    /// Check if the provider is currently available and healthy.
    /// Default implementation returns true (assumes always available).
    /// </summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);



    /// <summary>
    /// Fetch daily OHLCV bars for a symbol within the specified date range.
    /// </summary>
    Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the latest explicitly raw close within the requested inclusive session window.
    /// The default is unavailable: generic OHLCV or adjusted research bars cannot establish a raw
    /// accounting price. Implementations retain actual provider/feed and original-record evidence
    /// without changing their configured research adjustment behavior.
    /// </summary>
    Task<AccountingClosePrice?> GetRawAccountingCloseAsync(
        string symbol,
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<AccountingClosePrice?>(null);
    }

    /// <summary>
    /// Get extended bar data with adjustment information when supported.
    /// Default implementation converts standard bars to adjusted bars without adjustment data.
    /// </summary>
    async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        var bars = await GetDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return ProjectPrimaryBars(bars);
    }

    internal static IReadOnlyList<AdjustedHistoricalBar> ProjectPrimaryBars(IReadOnlyList<HistoricalBar> bars)
    {
        return bars.Select(b => new AdjustedHistoricalBar(
            b.Symbol, b.SessionDate, b.Open, b.High, b.Low, b.Close, b.Volume, b.Source, b.SequenceNumber,
            PriceBasis: b.PriceBasis)
        { VolumeStatus = b.VolumeStatus, ExactVolume = b.ExactVolume, AggregateWindow = b.AggregateWindow }).ToList();
    }



    /// <summary>
    /// Fetch historical NBBO quotes for a symbol.
    /// Only call if SupportsQuotes is true.
    /// </summary>
    Task<HistoricalQuotesResult> GetHistoricalQuotesAsync(
        string symbol,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
        => Task.FromResult(new HistoricalQuotesResult(Array.Empty<HistoricalQuote>()));

    /// <summary>
    /// Fetch historical quotes for multiple symbols.
    /// Only call if SupportsQuotes is true.
    /// </summary>
    Task<HistoricalQuotesResult> GetHistoricalQuotesAsync(
        IEnumerable<string> symbols,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
        => Task.FromResult(new HistoricalQuotesResult(Array.Empty<HistoricalQuote>()));

    /// <summary>
    /// Fetch historical trades for a symbol.
    /// Only call if SupportsTrades is true.
    /// </summary>
    Task<HistoricalTradesResult> GetHistoricalTradesAsync(
        string symbol,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
        => Task.FromResult(new HistoricalTradesResult(Array.Empty<HistoricalTrade>()));

    /// <summary>
    /// Fetch historical trades for multiple symbols.
    /// Only call if SupportsTrades is true.
    /// </summary>
    Task<HistoricalTradesResult> GetHistoricalTradesAsync(
        IEnumerable<string> symbols,
        DateTimeOffset start,
        DateTimeOffset end,
        int? limit = null,
        CancellationToken ct = default)
        => Task.FromResult(new HistoricalTradesResult(Array.Empty<HistoricalTrade>()));

    /// <summary>
    /// Fetch historical auction data for a symbol.
    /// Only call if SupportsAuctions is true.
    /// </summary>
    Task<HistoricalAuctionsResult> GetHistoricalAuctionsAsync(
        string symbol,
        DateOnly start,
        DateOnly end,
        CancellationToken ct = default)
        => Task.FromResult(new HistoricalAuctionsResult(Array.Empty<HistoricalAuction>()));

    /// <summary>
    /// Fetch historical auctions for multiple symbols.
    /// Only call if SupportsAuctions is true.
    /// </summary>
    Task<HistoricalAuctionsResult> GetHistoricalAuctionsAsync(
        IEnumerable<string> symbols,
        DateOnly start,
        DateOnly end,
        CancellationToken ct = default)
        => Task.FromResult(new HistoricalAuctionsResult(Array.Empty<HistoricalAuction>()));



    /// <inheritdoc/>
    string IProviderMetadata.ProviderId => Name;

    /// <inheritdoc/>
    string IProviderMetadata.ProviderDisplayName => DisplayName;

    /// <inheritdoc/>
    string IProviderMetadata.ProviderDescription => Description;

    /// <inheritdoc/>
    int IProviderMetadata.ProviderPriority => Priority;

    /// <inheritdoc/>
    ProviderCapabilities IProviderMetadata.ProviderCapabilities =>
        ProviderCapabilities.FromHistoricalCapabilities(
            Capabilities,
            MaxRequestsPerWindow == int.MaxValue ? null : MaxRequestsPerWindow,
            RateLimitWindow,
            RateLimitDelay == TimeSpan.Zero ? null : RateLimitDelay);



    /// <summary>
    /// Disposes provider resources. Default implementation does nothing.
    /// </summary>
    void IDisposable.Dispose() { }

}

/// <summary>
/// Optional interface for providers that can report their rate limit status.
/// </summary>
public interface IRateLimitAwareProvider : IProviderRateLimitDiagnosticsSource
{
    /// <summary>
    /// Get current rate limit usage information.
    /// </summary>
    RateLimitInfo GetRateLimitInfo();

    /// <summary>
    /// Event raised when the provider hits a rate limit.
    /// </summary>
    event Action<RateLimitInfo>? OnRateLimitHit;

    /// <inheritdoc />
    ProviderRateLimitDiagnosticSnapshot IProviderRateLimitDiagnosticsSource.GetRateLimitDiagnosticsSnapshot()
    {
        var observedAt = DateTimeOffset.UtcNow;
        var info = GetRateLimitInfo();
        return new ProviderRateLimitDiagnosticSnapshot(
            info.ProviderName,
            ProviderRateLimitSurfaces.Historical,
            observedAt,
            info.RequestsMade,
            info.MaxRequests,
            info.Window,
            info.IsLimited,
            info.ResetsAt,
            info.UsageRatio,
            info.IsLimited ? "provider-response" : null);
    }
}

/// <summary>
/// Information about a provider's current rate limit status.
/// </summary>
public sealed record RateLimitInfo(
    string ProviderName,
    int RequestsMade,
    int MaxRequests,
    TimeSpan Window,
    DateTimeOffset? ResetsAt = null,
    bool IsLimited = false,
    TimeSpan? RetryAfter = null
)
{
    public int RemainingRequests => Math.Max(0, MaxRequests - RequestsMade);
    public double UsageRatio => MaxRequests > 0 ? (double)RequestsMade / MaxRequests : 0;
    public TimeSpan? TimeUntilReset => ResetsAt.HasValue ? ResetsAt.Value - DateTimeOffset.UtcNow : null;
}

/// <summary>
/// Result of a provider health check.
/// </summary>
public sealed record ProviderHealthStatus(
    string ProviderName,
    bool IsAvailable,
    string? Message = null,
    DateTimeOffset? CheckedAt = null,
    TimeSpan? ResponseTime = null
)
{
    public ProviderHealthStatus() : this("unknown", false) { }
}

/// <summary>
/// Progress information for provider-level backfill operations.
/// </summary>
public sealed record ProviderBackfillProgress(
    string Symbol,
    string Provider,
    int BarsDownloaded,
    int TotalSymbols,
    int CurrentSymbolIndex,
    DateTimeOffset StartedAt,
    string? CurrentStatus = null,
    string? Error = null,
    DateOnly? RangeStart = null,
    DateOnly? RangeEnd = null,
    int ProviderAttempt = 0,
    int RetryRound = 0,
    string? Operation = null,
    DateTimeOffset? ObservedAt = null
)
{
    public double PercentComplete => TotalSymbols > 0 ? (CurrentSymbolIndex * 100.0) / TotalSymbols : 0;
    public TimeSpan Elapsed => DateTimeOffset.UtcNow - StartedAt;

    /// <summary>
    /// Stable observation time for transport and API projections. Older callers that do not
    /// populate the additive field retain the request start time as a deterministic fallback.
    /// </summary>
    public DateTimeOffset EffectiveObservedAt => ObservedAt ?? StartedAt;
}

/// <summary>
/// Result container for historical quotes with pagination support.
/// </summary>
/// <param name="Coverage">
/// Per-instrument coverage, when the provider reports it. A bounded multi-symbol retrieval can
/// stop before reaching some requested instruments, so an absent instrument proves no activity
/// only when its coverage is <see cref="HistoricalInstrumentCoverageStatus.Complete"/>.
/// </param>
public sealed record HistoricalQuotesResult(
    IReadOnlyList<HistoricalQuote> Quotes,
    string? NextPageToken = null,
    int TotalCount = 0,
    IReadOnlyList<HistoricalInstrumentCoverage>? Coverage = null
)
{
    public bool HasMore => !string.IsNullOrEmpty(NextPageToken);
}

/// <summary>
/// Result container for historical trades with pagination support.
/// </summary>
/// <param name="Coverage">
/// Per-instrument coverage, when the provider reports it. A bounded multi-symbol retrieval can
/// stop before reaching some requested instruments, so an absent instrument proves no activity
/// only when its coverage is <see cref="HistoricalInstrumentCoverageStatus.Complete"/>.
/// </param>
public sealed record HistoricalTradesResult(
    IReadOnlyList<HistoricalTrade> Trades,
    string? NextPageToken = null,
    int TotalCount = 0,
    IReadOnlyList<HistoricalInstrumentCoverage>? Coverage = null
)
{
    public bool HasMore => !string.IsNullOrEmpty(NextPageToken);

    /// <summary>
    /// Non-executing prices returned on the same route. The provider limit and
    /// coverage count both kinds of row. Trades and TotalCount exclude reports.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EquityPriceReport>? PriceReports { get; init; }
}

/// <summary>
/// A trade endpoint can mix executions and official price reports. Apply page
/// limits, ordering and coverage to the provider rows before separating them.
/// </summary>
internal readonly record struct HistoricalTradeRow
{
    private HistoricalTrade? Trade { get; }
    private EquityPriceReport? Report { get; }
    public HistoricalTradeRow(HistoricalTrade trade) => Trade = trade;
    public HistoricalTradeRow(EquityPriceReport report) => Report = report;
    public string Symbol => Trade?.Symbol ?? Report!.Symbol;
    public DateTimeOffset Timestamp => Trade?.Timestamp ?? Report!.Timestamp;
    public byte NanosecondRemainder => Trade?.SourceNanosecondRemainder ?? Report!.NanosecondRemainder;
    public TradeOrigin? Origin => Trade?.Origin ?? Report?.Origin;
    public long? SequenceNumber => Trade?.SequenceNumber ?? Report?.SequenceNumber;

    public static HistoricalTradesResult Split(IReadOnlyList<HistoricalTradeRow> rows, string? nextPageToken,
        IReadOnlyList<HistoricalInstrumentCoverage> coverage)
    {
        var executions = new List<HistoricalTrade>(rows.Count);
        List<EquityPriceReport>? reports = null;
        foreach (var row in rows)
        {
            if (row.Report is { } report)
                (reports ??= []).Add(report);
            else
                executions.Add(row.Trade!);
        }
        return new HistoricalTradesResult(executions, nextPageToken, executions.Count, coverage)
        {
            PriceReports = reports
        };
    }
}

/// <summary>Whether a retrieval examined all of one requested instrument's observations.</summary>
public enum HistoricalInstrumentCoverageStatus
{
    /// <summary>Every observation in the window was retrieved; zero observations means no activity.</summary>
    Complete,

    /// <summary>
    /// The retrieval stopped early (a limit or a remaining continuation token). The instrument may
    /// have more observations, or may not have been reached at all, so zero proves nothing.
    /// </summary>
    Truncated
}

/// <summary>Coverage evidence for one requested instrument in a historical tick retrieval.</summary>
public sealed record HistoricalInstrumentCoverage(
    string Symbol,
    int ObservationCount,
    HistoricalInstrumentCoverageStatus Status)
{
    /// <summary>True only when the whole window was examined and it held no observations.</summary>
    public bool ProvesNoActivity => Status == HistoricalInstrumentCoverageStatus.Complete && ObservationCount == 0;
}

/// <summary>
/// Result container for historical auctions with pagination support.
/// </summary>
public sealed record HistoricalAuctionsResult(
    IReadOnlyList<HistoricalAuction> Auctions,
    string? NextPageToken = null,
    int TotalCount = 0
)
{
    public bool HasMore => !string.IsNullOrEmpty(NextPageToken);
}
