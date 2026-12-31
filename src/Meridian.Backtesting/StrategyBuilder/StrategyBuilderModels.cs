using System.Text.Json.Serialization;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Result of checking a strategy definition.</summary>
/// <param name="IsRunnable">True when the definition has no errors and can be backtested.</param>
/// <param name="Diagnostics">Every error and warning, each with a path into the definition.</param>
/// <param name="SecurityMasterAvailable">False when instruments could not be checked against the Security Master.</param>
/// <param name="Instruments">What the Security Master records about each instrument, in declaration order.</param>
public sealed record StrategyBuilderValidation(
    bool IsRunnable,
    IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics,
    bool SecurityMasterAvailable = false,
    IReadOnlyList<StrategyBuilderInstrumentCard>? Instruments = null)
{
    /// <summary>
    /// For a definition that uses groups or components, every series as the engine evaluates it,
    /// so an author can inspect what the shorthand stands for. Null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ExpandedSeries>? ExpandedSeries { get; init; }

    private static IReadOnlyList<ExpandedSeries>? Expansion(StrategyDefinition definition) =>
        definition.Groups is { Count: > 0 } || definition.Components is { Count: > 0 }
            ? StrategyDefinitionValidator.ExpandedSeries(definition) is { Count: > 0 } series ? series : null
            : null;

    /// <summary>Validates <paramref name="definition"/> on its own, without consulting the Security Master.</summary>
    public static StrategyBuilderValidation Of(StrategyDefinition definition)
    {
        var diagnostics = StrategyDefinitionValidator.Validate(definition);
        return new StrategyBuilderValidation(StrategyDefinitionValidator.IsRunnable(diagnostics), diagnostics) { ExpandedSeries = Expansion(definition) };
    }

    /// <summary>
    /// Validates <paramref name="definition"/> with what the Security Master records about its
    /// instruments: expressions may read those terms, and unresolved, inactive or untradable
    /// instruments are reported alongside the definition's own findings.
    /// </summary>
    public static StrategyBuilderValidation Of(StrategyDefinition definition, StrategyBuilderReferenceResult reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        IReadOnlyList<StrategyDefinitionDiagnostic> diagnostics =
        [
            .. StrategyDefinitionValidator.Validate(definition, referenceData: reference.Data),
            .. reference.Diagnostics
        ];
        return new StrategyBuilderValidation(
            StrategyDefinitionValidator.IsRunnable(diagnostics), diagnostics, reference.SecurityMasterAvailable, reference.Instruments)
        {
            ExpandedSeries = Expansion(definition)
        };
    }
}

/// <summary>Where a backtest takes dividends, splits and other corporate actions from.</summary>
public enum StrategyBuilderCorporateActionSource
{
    /// <summary>
    /// Unadjusted prices, with the Security Master's confirmed corporate actions applied to
    /// positions and cash. Any cash events in the request are added to them.
    /// </summary>
    SecurityMaster,

    /// <summary>Unadjusted prices, with only the cash events in the request applied.</summary>
    CashEventsOnly,

    /// <summary>Prices back-adjusted for corporate actions, with nothing applied to positions or cash.</summary>
    AdjustedPrices
}

/// <summary>A ready-made definition offered as a starting point.</summary>
/// <param name="ExampleId">Stable identifier.</param>
/// <param name="Title">Short display title.</param>
/// <param name="Summary">What the example demonstrates.</param>
/// <param name="Definition">The definition itself.</param>
public sealed record StrategyBuilderExample(string ExampleId, string Title, string Summary, StrategyDefinition Definition);

/// <summary>A saved definition with its storage identity.</summary>
/// <param name="DefinitionId">Identifier within the tenant and company.</param>
/// <param name="Revision">Content hash of the saved definition; pass it back to save a change.</param>
/// <param name="UpdatedAt">When this revision was saved.</param>
/// <param name="UpdatedBy">Who saved it.</param>
/// <param name="Definition">The definition.</param>
public sealed record StrategyBuilderSavedDefinition(
    string DefinitionId,
    string Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    StrategyDefinition Definition);

/// <summary>One row of the saved-definition list.</summary>
public sealed record StrategyBuilderDefinitionSummary(
    string DefinitionId,
    string Name,
    string Description,
    string Version,
    string Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    IReadOnlyList<string> Symbols,
    int RuleCount);

/// <summary>Request to save a definition.</summary>
/// <param name="Definition">The definition to save. It may contain errors: a draft can be saved before it is runnable.</param>
/// <param name="DefinitionId">Identifier to save under; derived from the definition's name when omitted.</param>
/// <param name="ExpectedRevision">
/// Revision this change was made from. Required to overwrite an existing definition, so a
/// concurrent edit is refused instead of lost; omit only when creating.
/// </param>
public sealed record StrategyBuilderSaveRequest(
    StrategyDefinition? Definition,
    string? DefinitionId = null,
    string? ExpectedRevision = null);

/// <summary>Result of saving a definition.</summary>
public sealed record StrategyBuilderSaveResponse(StrategyBuilderSavedDefinition Saved, StrategyBuilderValidation Validation);

/// <summary>A cash payment per share to apply during a backtest, such as a preferred dividend.</summary>
/// <param name="Symbol">Symbol the payment applies to.</param>
/// <param name="Date">Date the payment is credited to holders.</param>
/// <param name="CashPerShare">Cash paid per share held.</param>
public sealed record StrategyBuilderCashEvent(string Symbol, DateOnly Date, decimal CashPerShare);

/// <summary>Request to backtest a definition over stored daily bars.</summary>
/// <param name="Definition">The definition to run.</param>
/// <param name="From">First day, inclusive.</param>
/// <param name="To">Last day, inclusive.</param>
/// <param name="InitialCash">Starting cash.</param>
/// <param name="MaxParticipationRate">Largest fraction of a day's volume one order may fill; 0 removes the cap.</param>
/// <param name="SlippageBasisPoints">Slippage applied to fills.</param>
/// <param name="CommissionPerShare">Commission per share; 0 for none.</param>
/// <param name="CommissionMinimum">Minimum commission per order.</param>
/// <param name="CashEvents">Dividends or other per-share cash payments to credit, for instruments the Security Master has no actions for.</param>
/// <param name="CorporateActions">Where corporate actions come from.</param>
/// <param name="RequireSecurityMaster">When true, the run is refused unless every instrument is in the Security Master.</param>
/// <param name="IncludeDailySeries">When true, the response carries every series value and close for every trading day, for charting.</param>
/// <param name="RegimeSeries">Name of a series to split trades by: those entered while it was above zero against those entered while it was not.</param>
/// <param name="UseStoredDividends">When true, an instrument with no Security Master dividends and no cash events in the request takes its imported dividend history.</param>
/// <param name="BarSources">
/// When given, only bars stored from these sources are replayed, so the run reads one provider's
/// history where the store holds several. Null replays every stored bar, whatever its source.
/// </param>
/// <param name="WorkingSetId">
/// When given, the run reads only this sealed research working set and is refused if the stored data
/// no longer matches it or it does not cover the run. Null reads the data root as is.
/// </param>
public sealed record StrategyBuilderBacktestRequest(
    StrategyDefinition? Definition,
    DateOnly From,
    DateOnly To,
    decimal InitialCash = 100_000m,
    decimal MaxParticipationRate = 0.10m,
    decimal SlippageBasisPoints = 5m,
    decimal CommissionPerShare = 0.005m,
    decimal CommissionMinimum = 1m,
    IReadOnlyList<StrategyBuilderCashEvent>? CashEvents = null,
    StrategyBuilderCorporateActionSource CorporateActions = StrategyBuilderCorporateActionSource.SecurityMaster,
    bool RequireSecurityMaster = false,
    bool UseStoredDividends = true,
    bool IncludeDailySeries = false,
    string? RegimeSeries = null,
    IReadOnlyList<string>? BarSources = null,
    string? WorkingSetId = null)
{
    /// <summary>
    /// Optional first day of history replayed to the rules before <see cref="From"/> so rolling
    /// series are formed when the window opens; nothing trades before <see cref="From"/>. Set by
    /// walk-forward studies (backtesting-010). Null starts the rules cold.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? WarmupFrom { get; init; }

    /// <summary>
    /// Optional symbol to measure the run against (for example SPY). The engine reads its stored
    /// daily bars from the same data root, sources and working set as the run, never trades it, and
    /// reports <see cref="StrategyBuilderBacktestResponse.Benchmark"/>. It changes no fill, trade or
    /// figure of the run itself, so it is not part of the trial key. Null measures no benchmark.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BenchmarkSymbol { get; init; }

    /// <summary>
    /// When given, only stored data received at or before this instant is read. Pass the
    /// <see cref="StrategyBuilderBacktestResponse.DataReceivedThroughUtc"/> of an earlier run to repeat
    /// it on the same bars after some were downloaded again. Null reads everything stored.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DataReceivedThroughUtc { get; init; }

    // Only a project attempt opts into hashing the observed rows. Never a wire or trial-key setting.
    internal bool CaptureReplayBars { get; init; }
}

/// <summary>Headline results of a backtest.</summary>
public sealed record StrategyBuilderBacktestSummary(
    decimal InitialCapital,
    decimal FinalEquity,
    decimal NetPnl,
    decimal TotalReturn,
    decimal AnnualizedReturn,
    double? SharpeRatio,
    decimal MaxDrawdownPercent,
    int TotalTrades,
    double? WinRate,
    decimal TotalCommissions,
    decimal CashEventIncome,
    int FillCount,
    int TradingDays);

/// <summary>One fill.</summary>
public sealed record StrategyBuilderFill(DateOnly Date, string Symbol, long Quantity, decimal Price, decimal Commission);

/// <summary>Portfolio value at one day's close.</summary>
/// <param name="Date">The day.</param>
/// <param name="Equity">Portfolio value running the definition.</param>
/// <param name="BaselineEquity">Portfolio value running the same definition with its trade rules switched off; null when no baseline was run.</param>
public sealed record StrategyBuilderEquityPoint(DateOnly Date, decimal Equity, decimal? BaselineEquity = null);

/// <summary>
/// Where a backtest's result came from. The baseline is the same definition with its trade
/// rules switched off (base allocation, rebalances and halts kept), run over the same window
/// with the same costs.
/// </summary>
/// <param name="NetPnl">Final portfolio value less starting cash.</param>
/// <param name="BaselineNetPnl">The same for the baseline.</param>
/// <param name="RuleContribution">What the trade rules added or cost: <see cref="NetPnl"/> less <see cref="BaselineNetPnl"/>.</param>
/// <param name="ClosedTradePnl">Sum of the closed trades' own gain or loss against not having traded. It need not equal <see cref="RuleContribution"/>: trades shift positions, which changes later income and price exposure.</param>
/// <param name="CashEventIncome">Dividends and other cash events credited in the run.</param>
/// <param name="BaselineCashEventIncome">The same for the baseline.</param>
/// <param name="Commissions">Commission paid in the run.</param>
/// <param name="BaselineCommissions">The same for the baseline.</param>
public sealed record StrategyBuilderAttribution(
    decimal NetPnl,
    decimal BaselineNetPnl,
    decimal RuleContribution,
    decimal ClosedTradePnl,
    decimal CashEventIncome,
    decimal BaselineCashEventIncome,
    decimal Commissions,
    decimal BaselineCommissions);

/// <summary>How many of one instrument's bars a run read from one source.</summary>
/// <param name="Symbol">The instrument's symbol.</param>
/// <param name="Source">The provider or import the bars were stored from, as recorded on them.</param>
/// <param name="Bars">Bars the run replayed from that source.</param>
public sealed record StrategyBuilderDataSource(string Symbol, string Source, long Bars);

/// <summary>Result of a backtest request.</summary>
/// <param name="Validation">Findings about the definition. When it is not runnable nothing else is populated.</param>
/// <param name="Summary">Headline results; null when the run did not happen.</param>
/// <param name="Equity">Portfolio value per day.</param>
/// <param name="Fills">Every fill, in order; truncated to <see cref="StrategyBuilderBacktestService.MaxReturnedFills"/>.</param>
/// <param name="Journal">Per-day series values and decisions, restricted to days on which something was decided.</param>
/// <param name="SeriesNames">Names of the definition's series, in declared order.</param>
/// <param name="Warnings">Things that limit how far the result can be trusted, including findings about the input data.</param>
/// <param name="Error">Why the run could not be completed, when it could not.</param>
/// <param name="Baseline">Headline results of the baseline run; null when the definition has no trade rules.</param>
/// <param name="Attribution">Where the result came from; null when no baseline was run.</param>
/// <param name="Trades">Every trade the rules opened, in entry order.</param>
/// <param name="TradeStatistics">Summary of the closed trades.</param>
/// <param name="DataQuality">How complete each instrument's history was and whether its prices look as traded.</param>
/// <param name="DataSources">Which source each instrument's bars came from, ordered by symbol then source; null when the engine recorded none.</param>
/// <param name="WorkingSet">The sealed research working set the run read and its verified dataset identity; null when the run read the data root as is.</param>
public sealed record StrategyBuilderBacktestResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderBacktestSummary? Summary = null,
    IReadOnlyList<StrategyBuilderEquityPoint>? Equity = null,
    IReadOnlyList<StrategyBuilderFill>? Fills = null,
    IReadOnlyList<ComposedStrategyObservation>? Journal = null,
    IReadOnlyList<string>? SeriesNames = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null,
    StrategyBuilderBacktestSummary? Baseline = null,
    StrategyBuilderAttribution? Attribution = null,
    IReadOnlyList<ComposedTrade>? Trades = null,
    ComposedTradeStatistics? TradeStatistics = null,
    ComposedDataQualityReport? DataQuality = null,
    IReadOnlyList<StrategyBuilderRuleSignals>? SignalBreakdown = null,
    StrategyBuilderDailySeries? Daily = null,
    ComposedTradeSignificance? TradeSignificance = null,
    IReadOnlyList<StrategyBuilderRegimeResult>? Regimes = null,
    IReadOnlyList<StrategyBuilderDataSource>? DataSources = null,
    ResearchWorkingSetEvidence? WorkingSet = null,
    IReadOnlyList<StrategyBuilderEconomicInputEvidence>? EconomicInputs = null)
{
    internal IReadOnlyList<StrategyBuilderSecurityTermInput>? SecurityTermInputs { get; init; }

    // Exact per-instrument session evidence for project results, without changing the legacy wire shape.
    internal BacktestInputCoverage? InputCoverage { get; init; }

    internal string? ReplayBarsHash { get; init; }

    internal IReadOnlyDictionary<string, HistoricalPriceBasis>? ObservedPriceBases { get; init; }

    /// <summary>
    /// The engine's warnings and cautions about this run that could flatter its result (heavy
    /// volume participation, positions held after their data ended, discarded warm-up orders, and
    /// similar). Null when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BiasDisclosureItem>? BiasWarnings { get; init; }

    /// <summary>
    /// The run measured against <see cref="StrategyBuilderBacktestRequest.BenchmarkSymbol"/>: beta,
    /// alpha, correlation, tracking error, information ratio and active return over the dates both
    /// series have, or the reason they could not be measured. Null when the request named no benchmark.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BenchmarkRelativeMetrics? Benchmark { get; init; }

    /// <summary>The run read stored data received up to this instant. Null when the run did not happen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DataReceivedThroughUtc { get; init; }
    /// <summary>How far other saved definitions already used these instruments and days; null for an uncounted run or when none is on record.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyBuilderWindowUse? WindowUse { get; init; }

    // The replay can see more bars than the journal has sessions. Never infer this from warning text.
    internal bool RepeatedSessions { get; init; }
}

/// <summary>Closed trades entered under one condition.</summary>
/// <param name="Label">The condition, in words.</param>
/// <param name="ClosedTrades">Trades entered under it.</param>
/// <param name="Wins">Those that gained.</param>
/// <param name="TradePnl">Their combined gain or loss against not having traded.</param>
/// <param name="AverageReturn">Their average return.</param>
public sealed record StrategyBuilderRegimeResult(string Label, int ClosedTrades, int Wins, decimal TradePnl, double? AverageReturn);

/// <summary>What happened to one rule's entry signals over the run.</summary>
/// <param name="Rule">Rule name.</param>
/// <param name="Entered">Signals that opened a trade.</param>
/// <param name="Blocked">Signals a filter or limit turned away, by reason, most frequent first.</param>
public sealed record StrategyBuilderRuleSignals(string Rule, int Entered, IReadOnlyList<StrategyBuilderBlockedSignals> Blocked);

/// <summary>Entry signals turned away for one reason.</summary>
/// <param name="Reason">The filter's reason, as recorded in the journal.</param>
/// <param name="Count">Days it turned a signal away.</param>
public sealed record StrategyBuilderBlockedSignals(string Reason, int Count);

/// <summary>
/// Every trading day of the run in columns, for charting: one value per day in each list.
/// </summary>
/// <param name="Dates">The trading days.</param>
/// <param name="Series">Each derived series' value per day; null where it could not be computed.</param>
/// <param name="Closes">Each instrument's close per day, by alias; null on a day it printed no bar.</param>
public sealed record StrategyBuilderDailySeries(
    IReadOnlyList<DateOnly> Dates,
    IReadOnlyDictionary<string, IReadOnlyList<double?>> Series,
    IReadOnlyDictionary<string, IReadOnlyList<decimal?>> Closes);
