using System.Text.Json.Serialization;
using Meridian.Ledger;

namespace Meridian.Backtesting.Sdk;

/// <summary>Per-symbol trade attribution.</summary>
public sealed record SymbolAttribution(
    string Symbol,
    decimal RealizedPnl,
    decimal UnrealizedPnl,
    int TradeCount,
    decimal Commissions,
    decimal MarginInterestAllocated);

/// <summary>Aggregate performance statistics computed by <c>BacktestMetricsEngine</c>.</summary>
/// <remarks>
/// <see cref="NetPnl"/> is <c>FinalEquity - InitialCapital</c>: equity already reflects all
/// frictions (commissions, margin interest, short rebates) because the simulated portfolio
/// posts them through cash. <see cref="GrossPnl"/> is <see cref="NetPnl"/> with those frictions
/// added back — the hypothetical friction-free result.
/// </remarks>
/// <param name="TotalTrades">Completed account/symbol closing orders plus cash-in-lieu disposals,
/// including breakeven outcomes. Partial fills of one closing order count once.</param>
/// <param name="WinRate">Winning completed outcomes divided by all completed outcomes, after
/// allocating acquisition and closing commissions. NaN denotes unavailable closed-trade evidence
/// in summary-only live results and is retained as JSON null.</param>
/// <param name="ProfitFactor">Positive completed-outcome P&amp;L divided by absolute negative
/// completed-outcome P&amp;L, after allocating acquisition and closing commissions. Positive
/// infinity denotes gains with no losses and round-trips as the named JSON string. NaN denotes
/// unavailable closed-trade evidence in summary-only live results and is retained as JSON null.</param>
/// <param name="SortinoRatio">Positive infinity when the native return series has no downside;
/// preserved as the named JSON string rather than replacing the measured outcome.</param>
/// <param name="TotalReturn">Fraction of initial capital (0.15 = +15%), not percent units.</param>
/// <param name="AnnualizedReturn">Fraction of initial capital (0.15 = +15%), not percent units.</param>
/// <param name="MaxDrawdown">Absolute currency amount of the worst peak-to-trough decline.</param>
/// <param name="MaxDrawdownPercent">
/// Despite the name, this is a FRACTION of peak equity (0.15 = a 15% drawdown), not percent
/// units. Every producer must agree: <c>BacktestMetricsEngine</c>, <c>WalkForwardService</c>,
/// and <c>LiveRunMetricsTracker</c> all emit fractions, and the workstation multiplies by 100
/// at render time. Emitting percent units here reads as a 100x drawdown downstream.
/// </param>
/// <param name="Xirr">
/// Cash-weighted IRR, or <see cref="double.NaN"/> when unavailable. JSON preserves that
/// unavailable value as the named string <c>"NaN"</c>, rather than a measured zero return.
/// </param>
public sealed record BacktestMetrics(
    decimal InitialCapital,
    decimal FinalEquity,
    decimal GrossPnl,
    decimal NetPnl,
    decimal TotalReturn,
    decimal AnnualizedReturn,
    double SharpeRatio,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double SortinoRatio,
    double CalmarRatio,
    decimal MaxDrawdown,
    decimal MaxDrawdownPercent,
    int MaxDrawdownRecoveryDays,
    [property: JsonConverter(typeof(UnavailableMetricJsonConverter))] double ProfitFactor,
    [property: JsonConverter(typeof(UnavailableWinRateJsonConverter))] double WinRate,
    int TotalTrades,
    int WinningTrades,
    int LosingTrades,
    decimal TotalCommissions,
    decimal TotalMarginInterest,
    decimal TotalShortRebates,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double Xirr,
    IReadOnlyDictionary<string, SymbolAttribution> SymbolAttribution)
{
    /// <summary>
    /// Performance relative to <see cref="BacktestRequest.BenchmarkSymbol"/>. Null when the run named
    /// no benchmark (and on legacy, imported and live results). When a benchmark was named but could
    /// not be measured, the status is <see cref="BenchmarkMetricsStatuses.Unavailable"/> with a reason
    /// and no numbers.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BenchmarkRelativeMetrics? BenchmarkRelative { get; init; }
}

/// <summary>Metadata about the engine and normalization path that produced a backtest result.</summary>
public sealed record BacktestEngineMetadata(
    string EngineId,
    string? ExternalRunId = null,
    string ResultKind = BacktestResultKinds.Full,
    IReadOnlyList<string>? CoverageWarnings = null)
{
    /// <summary>Whether the imported summary supplied each input. Null on older results.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImportedMetricCoverage? ImportedMetrics { get; init; }

    /// <summary>Null on legacy runs or engines that cannot assess native replay inputs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BacktestInputCoverage? InputCoverage { get; init; }

    /// <summary>Null retains legacy/unassessed coverage; unavailable financing is never a measured zero.</summary>
    public string? FinancingCoverageStatus { get; init; }

    /// <summary>The actual run-attributed margin interest, or null when no complete allocation is available.
    /// When unavailable, Metrics.TotalMarginInterest is only a compatibility placeholder and GrossPnl is provisional.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? RunAttributedMarginInterest { get; init; }
}

/// <summary>Fields read from the external report before any compatibility defaults are applied.</summary>
public sealed record ImportedMetricCoverage(bool StartingCapital, bool TotalReturn, bool SharpeRatio);

public static class BacktestFinancingCoverageStatuses
{
    public const string Available = "Available";
    public const string Unavailable = "Unavailable";
}

/// <summary>Canonical result coverage categories shared by native and external backtest engines.</summary>
public static class BacktestResultKinds
{
    public const string Full = "Full";
    public const string SummaryOnly = "SummaryOnly";
}

/// <summary>A day-end equity observation including the separately modeled short calls.</summary>
public sealed record CoveredCallEquityObservation(DateOnly Date, decimal Equity);

/// <summary>Modeled option outcome coverage and the corresponding strategy equity series.</summary>
public sealed record CoveredCallPerformance(
    IReadOnlyList<CoveredCallEquityObservation> EquityCurve,
    int CompletedOptionTrades,
    bool HasAnnualizedRisk);

/// <summary>Complete result of a finished backtest run.</summary>
public sealed record BacktestResult(
    BacktestRequest Request,
    IReadOnlySet<string> Universe,
    IReadOnlyList<PortfolioSnapshot> Snapshots,
    IReadOnlyList<CashFlowEntry> CashFlows,
    IReadOnlyList<FillEvent> Fills,
    BacktestMetrics Metrics,
    IReadOnlyLedger Ledger,
    TimeSpan ElapsedTime,
    long TotalEventsProcessed,
    IReadOnlyList<TradeTicket>? TradeTickets = null,
    TcaReport? TcaReport = null,
    BacktestEngineMetadata? EngineMetadata = null,
    BiasDisclosureReport? BiasDisclosure = null)
{
    public IReadOnlyList<CorporateActionPlanEvidence> CorporateActionPlans { get; init; } = [];

    /// <summary>
    /// The equity series used for Covered Call performance. Native snapshots and journals retain
    /// the underlying account only. Null denotes a legacy or non-Covered Call result.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoveredCallPerformance? CoveredCallPerformance { get; init; }

    /// <summary>Day-end accounting differences retained for inspection; empty for a reconciled run.</summary>
    public IReadOnlyList<LedgerIntegrityBreak> LedgerIntegrityBreaks { get; init; } = [];

    /// <summary>Frozen effective action terms for an explicit canonical settlement replay.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BacktestCanonicalActionSnapshot? CanonicalCorporateActions { get; init; }

    /// <summary>Includes observed replay and action evidence in the completed experiment's identity.</summary>
    public ExecutionRealismDescriptor ToResolvedRealismDescriptor() => Request.ToRealismDescriptor() with
    {
        CorporateActionSnapshotHash = CanonicalCorporateActions?.ContentHash,
        SourceMixHash = EngineMetadata?.InputCoverage?.SourceMixHash,
        SecurityInputsHash = EngineMetadata?.InputCoverage?.SecurityInputsHash
    };

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Operations.ProviderProvenanceReceipt? ProviderProvenance { get; init; }

    /// <summary>The sealed research working set the run read, when it was run against one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResearchWorkingSetEvidence? ResearchWorkingSet { get; init; }

    /// <summary>
    /// Stored splits and other share-count changes after the symbol's first warm-up day and before the window.
    /// The warm-up's unadjusted prices were not restated for them. Run-local.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<AssetEvent> WarmupShareCountChanges { get; init; } = [];

    /// <summary>Why the warm-up's stored corporate actions could not be read; null when they were. Run-local.</summary>
    [JsonIgnore]
    public string? WarmupActionsError { get; init; }
}

/// <summary>
/// The sealed research working set a run read, verified immediately before replay.
/// </summary>
/// <param name="WorkingSetId">The working set's id.</param>
/// <param name="Name">Its operator-facing name.</param>
/// <param name="DatasetIdentity">Content identity of the sealed partitions (layout, paths, sizes and hashes).</param>
/// <param name="SealedAtUtc">When it was sealed.</param>
/// <param name="VerifiedAtUtc">When the engine re-hashed the partitions this run could read.</param>
/// <param name="PartitionsVerified">Sealed partitions in the run's scope that were re-hashed.</param>
/// <param name="CoverageGaps">Symbols with weekdays in the run's range, including any warm-up, that have no sealed partition.</param>
/// <param name="UsageRights">What is known about the provider's terms for the sealed data.</param>
public sealed record ResearchWorkingSetEvidence(
    string WorkingSetId,
    string Name,
    string DatasetIdentity,
    DateTimeOffset SealedAtUtc,
    DateTimeOffset VerifiedAtUtc,
    int PartitionsVerified,
    IReadOnlyList<string> CoverageGaps,
    string UsageRights);
