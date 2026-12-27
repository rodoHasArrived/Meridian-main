using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Meridian.Backtesting.Sdk;

/// <summary>
/// Selects the commission model used by the backtest engine when calculating execution costs.
/// </summary>
public enum BacktestCommissionKind
{
    /// <summary>Fixed dollar amount per share (default).</summary>
    PerShare,
    /// <summary>Percentage of notional value in basis points.</summary>
    Percentage,
    /// <summary>Zero commission — useful for strategy research without cost drag.</summary>
    Free,
    /// <summary>
    /// A named, versioned broker fee schedule from the backtesting fee-schedule catalog (for example
    /// one ported from QuantConnect LEAN), selected by <see cref="BacktestRequest.CommissionScheduleId"/>
    /// and pinned by <see cref="BacktestRequest.CommissionScheduleVersion"/>. The rate, minimum and
    /// maximum fields are ignored; the schedule supplies them.
    /// </summary>
    BrokerSchedule
}

/// <summary>Parameters for a single backtest run.</summary>
/// <param name="From">Inclusive start date.</param>
/// <param name="To">Inclusive end date.</param>
/// <param name="Symbols">Symbols to restrict to; <c>null</c> means use the entire discovered universe.</param>
/// <param name="InitialCash">Legacy starting cash balance in USD, used when <see cref="Accounts"/> is omitted.</param>
/// <param name="AnnualMarginRate">Legacy annual margin interest rate, used when <see cref="Accounts"/> is omitted.</param>
/// <param name="AnnualShortRebateRate">
/// Legacy annual short rebate rate, used when <see cref="Accounts"/> is omitted. Defaults to 0 (no
/// rebate); see <see cref="FinancialAccountRules.AnnualShortRebateRate"/>.
/// </param>
/// <param name="Accounts">Optional explicit account definitions for multi-bank / multi-brokerage simulations.</param>
/// <param name="DefaultBrokerageAccountId">
/// Account used when an order does not explicitly name an account. Must reference a brokerage account.
/// </param>
/// <param name="DataRoot">Root directory of the locally-collected JSONL data.</param>
/// <param name="StrategyAssemblyPath">
/// Optional path to a compiled strategy .dll; <c>null</c> means the strategy instance is supplied
/// directly to <c>BacktestEngine.RunAsync</c>.
/// </param>
/// <param name="AssetEvents">Optional sequence of asset events (dividends, splits) to apply during the simulation.</param>
/// <param name="EngineMode">Selects the managed replay engine.</param>
/// <param name="DefaultExecutionModel">
/// Fallback fill model used when an order's own <see cref="ExecutionModel"/> is <see cref="ExecutionModel.Auto"/>.
/// Defaults to <see cref="ExecutionModel.Auto"/>, which lets the engine pick the most detailed model available.
/// </param>
/// <param name="SlippageBasisPoints">
/// Bid-ask slippage applied by the <see cref="BacktestCommissionKind.PerShare"/> and
/// <see cref="ExecutionModel.BarMidpoint"/> fill models. Expressed in basis points (default: 5 = 0.05%).
/// Bar-midpoint fills scale it by each bar's range; see <see cref="SlippageVolatilityMultiplier"/>.
/// </param>
/// <param name="CommissionKind">Selects how execution commissions are calculated. Defaults to per-share.</param>
/// <param name="CommissionRate">
/// Interpretation depends on <see cref="CommissionKind"/>:
/// <list type="bullet">
///   <item><see cref="BacktestCommissionKind.PerShare"/> — dollar amount per share (default: $0.005).</item>
///   <item><see cref="BacktestCommissionKind.Percentage"/> — commission in basis points (default: 5 = 0.05%).</item>
///   <item><see cref="BacktestCommissionKind.Free"/> — ignored.</item>
/// </list>
/// </param>
/// <param name="CommissionMinimum">Minimum commission charge per order (default: $1.00). Ignored when <see cref="CommissionKind"/> is <see cref="BacktestCommissionKind.Free"/>.</param>
/// <param name="CommissionMaximum">Maximum commission charge per order (default: uncapped). Ignored when <see cref="CommissionKind"/> is not <see cref="BacktestCommissionKind.PerShare"/>.</param>
/// <param name="MarketImpactCoefficient">
/// Scales the square-root market-impact formula used by the <see cref="ExecutionModel.MarketImpact"/> fill model.
/// Higher values simulate stronger price impact from large orders (default: 0.1).
/// </param>
/// <param name="AdjustForCorporateActions">
/// When true, adjusts historical bar prices for splits and dividends using Security Master data (default: true).
/// </param>
/// <param name="RiskFreeRate">
/// Annualised risk-free rate fallback used by <see cref="BacktestMetrics.SharpeRatio"/> and
/// <see cref="BacktestMetrics.SortinoRatio"/> calculations when
/// <see cref="RiskFreeRateSeries"/> is not provided (e.g. 0.04 for 4%). Defaults to 0.04.
/// </param>
/// <param name="RiskFreeRateSeries">
/// Optional date-indexed annualised risk-free series used to compute period-matched excess returns
/// for Sharpe/Sortino. Dates not present in the series fall back to <see cref="RiskFreeRate"/>.
/// </param>
/// <param name="MaxParticipationRate">
/// Maximum fraction of a bar's traded volume that bar-midpoint and market-impact fill models are
/// allowed to fill in a single bar, shared by every order on that bar. Defaults to
/// <see cref="BacktestDefaults.MaxParticipationRate"/> (0.10, 10 % of the bar's volume), so large
/// orders receive partial fills across several bars, or none when partial fills are disabled.
/// Set to zero to remove the cap and reproduce results from before the default changed; a bar
/// with no traded volume still fills nothing, and the run's bias disclosure flags the missing cap.
/// </param>
/// <param name="FailOnUnknownSymbols">
/// When <see langword="true"/>, the backtest engine aborts with an error if any symbol in the
/// discovered universe is absent from the Security Master. When <see langword="false"/>, missing
/// symbols produce a warning and the run continues.
/// </param>
/// <param name="OrderBookQueueAheadFraction">
/// Fraction of visible order-book depth inferred to be ahead of the simulated order at each executable
/// price level when <see cref="ExecutionModel.OrderBook"/> is used. Values are clamped to 0..1;
/// zero keeps the original immediate-depth-walk behavior.
/// </param>
/// <param name="FillTiming">
/// When orders become eligible to fill relative to the event that generated them. Defaults to
/// <see cref="FillTiming.NextBar"/> (no same-bar look-ahead); set <see cref="FillTiming.SameBar"/>
/// explicitly to reproduce legacy same-bar fills — the run's bias disclosure will flag it.
/// </param>
/// <param name="FillConservatism">
/// Limit/stop execution realism for bar-based fill models. Defaults to
/// <see cref="FillConservatism.Conservative"/> (trade-through limits, gap-aware stops);
/// set <see cref="FillConservatism.Optimistic"/> to reproduce legacy touch-fill behaviour.
/// </param>
/// <param name="DelistingPolicy">
/// What to do with open positions in symbols whose data ends before <paramref name="To"/>.
/// Defaults to <see cref="DelistingPolicy.LiquidateAtLastPrice"/>.
/// </param>
/// <param name="DelistingHaircutPercent">
/// Haircut (0..1) applied against the position when the delisting policy liquidates it:
/// longs receive <c>lastPrice × (1 − haircut)</c>, shorts cover at <c>lastPrice × (1 + haircut)</c>.
/// Default 0 (liquidate at the last observed price).
/// </param>
/// <param name="DelistingGraceDays">
/// Number of missed sessions without events before an open position's symbol is treated as
/// delisted. A session is a date on which another symbol in the run produced data, or a weekday
/// while the whole universe is silent, so weekends, holidays and market closures do not count
/// (default: 5).
/// </param>
/// <param name="PopulateAssetEventsFromSecurityMaster">
/// When <c>true</c> and <paramref name="AssetEvents"/> is not supplied, the engine builds portfolio
/// events using the same confirmed Security Master actions as automatic loading. Only valid
/// for raw-price runs (<paramref name="AdjustForCorporateActions"/> = <c>false</c>): back-adjusted
/// prices already contain those actions, so combining the two is rejected. Default <c>false</c>.
/// </param>
public sealed record BacktestRequest(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<string>? Symbols = null,
    decimal InitialCash = 100_000m,
    double AnnualMarginRate = 0.05,
    double AnnualShortRebateRate = 0.0,
    IReadOnlyList<FinancialAccount>? Accounts = null,
    string DefaultBrokerageAccountId = BacktestDefaults.DefaultBrokerageAccountId,
    string DataRoot = "./data",
    string? StrategyAssemblyPath = null,
    IReadOnlyList<AssetEvent>? AssetEvents = null,
    BacktestEngineMode EngineMode = BacktestEngineMode.Managed,
    ExecutionModel DefaultExecutionModel = ExecutionModel.Auto,
    decimal SlippageBasisPoints = 5m,
    BacktestCommissionKind CommissionKind = BacktestCommissionKind.PerShare,
    decimal CommissionRate = 0.005m,
    decimal CommissionMinimum = 1.00m,
    decimal CommissionMaximum = decimal.MaxValue,
    decimal MarketImpactCoefficient = 0.1m,
    bool AdjustForCorporateActions = true,
    double RiskFreeRate = 0.04,
    IReadOnlyDictionary<DateOnly, double>? RiskFreeRateSeries = null,
    decimal MaxParticipationRate = BacktestDefaults.MaxParticipationRate,
    bool FailOnUnknownSymbols = false,
    decimal OrderBookQueueAheadFraction = 0m,
    FillTiming FillTiming = FillTiming.NextBar,
    FillConservatism FillConservatism = FillConservatism.Conservative,
    DelistingPolicy DelistingPolicy = DelistingPolicy.LiquidateAtLastPrice,
    decimal DelistingHaircutPercent = 0m,
    int DelistingGraceDays = 5,
    bool PopulateAssetEventsFromSecurityMaster = false)
{
    /// <summary>
    /// Record-time boundary for corporate-action revisions. The default end-of-period restatement
    /// is omitted from serialized request identity so v2 sweep and run hashes stay unchanged.
    /// </summary>
    [JsonIgnore]
    public CorporateActionInformation CorporateActions
    {
        get => SerializedCorporateActions ?? CorporateActionInformation.EndOfPeriodRestated;
        init => SerializedCorporateActions = value;
    }

    /// <summary>
    /// Serialized form of <see cref="CorporateActions"/>: null for the end-of-period restated default.
    /// Public only so source-generated serializers in other assemblies can read and write it.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [JsonPropertyName(nameof(CorporateActions))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CorporateActionInformation? SerializedCorporateActions
    {
        get => _serializedCorporateActions;
        init => _serializedCorporateActions = value?.RecordedThroughUtc is null ? null : value;
    }

    private readonly CorporateActionInformation? _serializedCorporateActions;

    /// <summary>Opt-in receivable/pay-date accounting; Legacy retains the configured stored/manual action behavior.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BacktestCorporateActionMode CorporateActionMode { get; init; } = BacktestCorporateActionMode.Legacy;

    /// <summary>Abort at day-end when ledger cash, lot basis, or clearing balances fail reconciliation.</summary>
    public bool FailOnLedgerIntegrityBreak { get; init; }

    /// <summary>
    /// Apply confirmed Security Master actions to positions and cash using raw historical prices
    /// when a source is configured. Disable for reviewed manual AssetEvents or legacy adjusted-price research.
    /// </summary>
    public bool ApplyStoredCorporateActions { get; init; } = true;

    /// <summary>
    /// Refuse a security with nothing recorded in the Security Master by the run's last day. By default
    /// such a run uses the terms that applied then as known now, and discloses it. This only refuses:
    /// a run that completes has the same numbers either way.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequireTermsRecordedByEnd { get; init; }

    /// <summary>
    /// Opt into price-time priority and shared, session-checked depth per L2 event.
    /// Null preserves the independent per-order depth model.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrderBookReplayPolicy? OrderBookReplay { get; init; }

    /// <summary>
    /// When set, only market events recorded from one of these sources are replayed; every other
    /// stored event is skipped as if it were not there. Names are compared without regard to case
    /// or surrounding space, and an event with no recorded source matches
    /// <see cref="Meridian.Contracts.Domain.MarketDataSources.Unknown"/>. <c>null</c> (the default)
    /// replays every stored event, whatever its source. The sources a run actually read are
    /// reported in its input coverage, and so reach its realism fingerprint through the source-mix hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? BarSources { get; init; }

    /// <summary>
    /// When set, the run reads only a sealed research working set: before replay the engine checks
    /// that the working set is active, covers the requested symbols and dates, and that every stored
    /// partition the run can read is sealed and unchanged, and refuses the run otherwise. The verified
    /// dataset identity is recorded on the result. <c>null</c> (the default) reads the data root as is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResearchWorkingSetId { get; init; }

    /// <summary>
    /// Optional benchmark symbol. When set, the engine reads the benchmark's daily bars from the same
    /// data root, bar-source filter and (when <see cref="ResearchWorkingSetId"/> is set) sealed working
    /// set the run replays, aligns them with the strategy's day-end equity on common dates, and reports
    /// <see cref="BacktestMetrics.BenchmarkRelative"/>. The benchmark is not traded or added to the
    /// strategy universe. The benchmark's prices follow the run's own corporate-action mode, and a
    /// split-sized move that no applied action explains makes the metrics unavailable. A named
    /// benchmark is part of <see cref="ToRealismDescriptor"/>. <c>null</c> (the default) computes no
    /// benchmark metrics and leaves serialized request identity and the realism descriptor unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BenchmarkSymbol { get; init; }

    /// <summary>
    /// When set, and the engine has a ledger journal store, every journal the run posts is written
    /// as it happens to an append-only, hash-chained journal under this id (normally the run id),
    /// so the run's books survive a crash and can be re-verified later. Operational only: it does
    /// not change the numbers a run produces, so it is excluded from serialized run identity.
    /// </summary>
    [JsonIgnore]
    public string? LedgerJournalScopeId { get; init; }

    /// <summary>
    /// Annual stock-borrow fee per symbol (e.g. <c>0.05</c> for a hard-to-borrow name at 5% a year),
    /// charged each calendar day (ACT/365) on the market value of every short position in that
    /// symbol, in every account, net of the account's
    /// <see cref="FinancialAccountRules.AnnualShortRebateRate"/>. Symbols are matched without regard
    /// to case. <c>null</c> (the default) charges no symbol-specific fee. Rates must be finite and
    /// not negative.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, double>? ShortBorrowFeeRates { get; init; }

    /// <summary>
    /// Broker fee schedule identifier (for example <c>lean.interactive-brokers.fixed</c>) used when
    /// <see cref="CommissionKind"/> is <see cref="BacktestCommissionKind.BrokerSchedule"/>. Must be
    /// <c>null</c> for every other commission kind, so an ignored schedule never looks like it applied.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommissionScheduleId { get; init; }

    /// <summary>
    /// Optional first date of a warm-up replay before <see cref="BacktestRequest.From"/>. Bars and other
    /// events from this date are dispatched to the strategy so indicators are formed when the
    /// window opens. <see cref="IBacktestContext.IsWarmingUp"/> is true while they replay. Orders
    /// placed during warm-up are discarded and counted in the bias disclosure; no fills, cash flows,
    /// snapshots or metrics are produced before <see cref="BacktestRequest.From"/>, so equity on
    /// <see cref="BacktestRequest.From"/> is the initial cash. Must be earlier than
    /// <see cref="BacktestRequest.From"/>. Not supported with canonical corporate-action replay.
    /// A run bound to a sealed working set warms up from the later of this date and the set's start.
    /// <c>null</c> (the default) starts the strategy cold at <see cref="BacktestRequest.From"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? WarmupFrom { get; init; }

    /// <summary>
    /// Symbols recorded as delisted (for example inactive in the Security Master). Whatever
    /// <see cref="BacktestRequest.DelistingPolicy"/> says, an open position in one is liquidated once its data
    /// has ended and been silent for <see cref="BacktestRequest.DelistingGraceDays"/> sessions, so a run that
    /// holds thin names through their gaps still closes a name that really stopped trading. A gap with
    /// later data inside the window is not the end, so the position is held through it. Null (the
    /// default) applies the policy to every symbol.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DelistedSymbols { get; init; }

    /// <summary>
    /// Seed of the run's <see cref="IBacktestContext.Random"/>. Null (the default) uses
    /// <see cref="BacktestDefaults.RandomSeed"/>, so runs are repeatable either way; set it to vary
    /// the draws between runs. Part of the realism fingerprint when set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RandomSeed { get; init; }

    /// <summary>
    /// When set, the run reads only stored data received at or before this instant, so an earlier run
    /// can be repeated after bars were downloaded again: pass the
    /// <see cref="BacktestInputCoverage.DataReceivedThroughUtc"/> it recorded. Each bar then uses the
    /// version that was current at the cutoff. Data stored without a receipt time is still read,
    /// because nothing says when it arrived; the run warns about it. The cutoff covers stored market
    /// data only, not Security Master records. <c>null</c> (the default) reads everything stored.
    /// Part of the realism fingerprint when set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DataReceivedThroughUtc { get; init; }

    /// <summary>
    /// How strongly bar-midpoint fills scale <see cref="SlippageBasisPoints"/> with the bar's range:
    /// a market execution pays <c>stated x (1 + (high - low) / price x multiplier)</c>. The default,
    /// <see cref="BacktestDefaults.SlippageVolatilityMultiplier"/> (50), doubles the stated figure on
    /// a bar with a 2% range. Zero charges exactly the stated basis points. Market-impact and
    /// order-book fills do not use it. The average charged is reported in
    /// <see cref="TcaReport.EffectiveSlippage"/> and the bias disclosure. The default is omitted from
    /// serialized request identity and the realism fingerprint, so existing hashes stay unchanged.
    /// </summary>
    [JsonIgnore]
    public decimal SlippageVolatilityMultiplier
    {
        get => _slippageVolatilityMultiplier ?? BacktestDefaults.SlippageVolatilityMultiplier;
        init => SerializedSlippageVolatilityMultiplier = value;
    }

    /// <summary>
    /// Serialized form of <see cref="SlippageVolatilityMultiplier"/>: null for the default.
    /// Public only so source-generated serializers in other assemblies can read and write it.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [JsonPropertyName(nameof(SlippageVolatilityMultiplier))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SerializedSlippageVolatilityMultiplier
    {
        get => _slippageVolatilityMultiplier;
        init => _slippageVolatilityMultiplier = value == BacktestDefaults.SlippageVolatilityMultiplier ? null : value;
    }

    private readonly decimal? _slippageVolatilityMultiplier;

    /// <summary>
    /// Problems with <see cref="WarmupFrom"/>: it must be earlier than <see cref="BacktestRequest.From"/>,
    /// and canonical corporate-action replay does not support it. Empty when the request has none.
    /// </summary>
    public IReadOnlyList<string> ValidateWarmup()
    {
        if (WarmupFrom is not { } warmup)
            return [];
        var problems = new List<string>();
        if (warmup >= From)
            problems.Add($"The warm-up start {warmup:yyyy-MM-dd} must be earlier than the backtest start {From:yyyy-MM-dd}.");
        if (CorporateActionMode != BacktestCorporateActionMode.Legacy)
            problems.Add("A warm-up replay is not supported with canonical corporate-action replay.");
        return problems;
    }

    /// <summary>
    /// The exact schedule version the run is pinned to. The engine refuses the run when the catalog
    /// carries a different version, so a changed rate table can never be mistaken for a re-run of an
    /// earlier result. Required with <see cref="CommissionScheduleId"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommissionScheduleVersion { get; init; }

    /// <summary>
    /// Problems with the commission-schedule selection that are visible without the schedule
    /// catalog: a broker schedule without a pinned id and version, or a schedule named for another
    /// commission kind. Empty when the selection is well formed.
    /// </summary>
    public IReadOnlyList<string> ValidateCommissionSchedule() =>
        CommissionScheduleSelection.Validate(CommissionKind, CommissionScheduleId, CommissionScheduleVersion);

    /// <summary>
    /// Captures every setting on this request that changes what numbers the run produces, so run
    /// identity can account for execution realism rather than strategy inputs alone.
    /// </summary>
    public ExecutionRealismDescriptor ToRealismDescriptor() => new(
        DefaultExecutionModel,
        FillTiming,
        FillConservatism,
        DelistingPolicy,
        DelistingHaircutPercent,
        DelistingGraceDays,
        CommissionKind,
        CommissionRate,
        CommissionMinimum,
        CommissionMaximum,
        SlippageBasisPoints,
        MaxParticipationRate,
        MarketImpactCoefficient,
        OrderBookQueueAheadFraction,
        AdjustForCorporateActions,
        RiskFreeRate,
        AnnualMarginRate,
        AnnualShortRebateRate,
        CanonicalAccountFinancing(),
        CanonicalRiskFreeRateSeries(),
        DefaultBrokerageAccountId,
        // Only counts when it takes effect: explicit request events win over the source.
        PopulateAssetEventsFromSecurityMaster && AssetEvents is null)
    {
        CorporateActionRecordedThroughUtc = CorporateActions.RecordedThroughUtc?.ToUniversalTime(),
        OrderBookReplay = OrderBookReplay,
        ApplyStoredCorporateActions = ApplyStoredCorporateActions,
        CorporateActionMode = CorporateActionMode,
        CommissionScheduleId = CommissionScheduleId,
        CommissionScheduleVersion = CommissionScheduleVersion,
        WarmupFrom = WarmupFrom,
        RandomSeed = RandomSeed,
        DataReceivedThroughUtc = DataReceivedThroughUtc?.ToUniversalTime(),
        SlippageVolatilityMultiplier = SerializedSlippageVolatilityMultiplier,
        DelistedSymbolsCanonical = DelistedSymbols is { Count: > 0 } delisted
            ? string.Join(",", delisted.Select(static symbol => symbol.Trim().ToUpperInvariant())
                .Where(static symbol => symbol.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            : null,
        BenchmarkSymbol = string.IsNullOrWhiteSpace(BenchmarkSymbol) ? null : BenchmarkSymbol.Trim().ToUpperInvariant()
    };

    /// <summary>
    /// Canonical form of the resolved account financing configuration. Uses <see cref="ResolveAccounts"/>
    /// so the legacy single-account fallback and an explicit account list that describe the same
    /// simulation produce the same text.
    /// </summary>
    private string CanonicalAccountFinancing()
    {
        var builder = new StringBuilder();
        foreach (var account in ResolveAccounts().OrderBy(a => a.AccountId, StringComparer.Ordinal))
        {
            var rules = account.Rules ?? new FinancialAccountRules();
            builder.Append(account.AccountId).Append(':')
                .Append(account.Kind).Append(':')
                .Append(account.InitialCash.ToString("0.############################", CultureInfo.InvariantCulture)).Append(':')
                .Append(rules.AllowMargin ? '1' : '0')
                .Append(rules.AllowShortSelling ? '1' : '0').Append(':')
                .Append(rules.AnnualMarginRate.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                .Append(rules.AnnualShortRebateRate.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                .Append(rules.AnnualCashInterestRate.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                .Append(rules.LotSelection);
            // Cash-account rules are appended only when set, so the canonical text of runs that
            // do not use them, and every fingerprint derived from it, is unchanged.
            if (rules.RequireNominatedLot || rules.SettlementDays != 0 || rules.BuysRequireSettledCash)
                builder.Append(":cash-account:")
                    .Append(rules.RequireNominatedLot ? '1' : '0')
                    .Append(rules.BuysRequireSettledCash ? '1' : '0').Append(':')
                    .Append(rules.SettlementDays.ToString(CultureInfo.InvariantCulture));
            builder.Append(';');
        }

        // Appended only when set, so runs without symbol borrow fees keep their fingerprints.
        if (ShortBorrowFeeRates is { Count: > 0 } borrowFees)
        {
            builder.Append("borrow-fees:");
            foreach (var (symbol, rate) in borrowFees
                .Select(pair => (Symbol: pair.Key.Trim().ToUpperInvariant(), Rate: pair.Value))
                .OrderBy(pair => pair.Symbol, StringComparer.Ordinal))
            {
                builder.Append(symbol.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(symbol).Append('=')
                    .Append(rate.ToString("R", CultureInfo.InvariantCulture)).Append(';');
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Canonical form of the risk-free-rate series. The series overrides <see cref="RiskFreeRate"/>
    /// on the dates it covers, so hashing only the scalar would let runs with materially different
    /// Sharpe and Sortino values share an identity. Ordered by date for a stable digest.
    /// </summary>
    private string CanonicalRiskFreeRateSeries()
    {
        if (RiskFreeRateSeries is not { Count: > 0 })
            return string.Empty;

        var builder = new StringBuilder();
        foreach (var (date, rate) in RiskFreeRateSeries.OrderBy(pair => pair.Key))
        {
            builder.Append(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('=')
                .Append(rate.ToString("R", CultureInfo.InvariantCulture)).Append(';');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Returns the normalized account list, falling back to a single default brokerage account for
    /// backward compatibility with older callers.
    /// </summary>
    public IReadOnlyList<FinancialAccount> ResolveAccounts()
    {
        var accounts = Accounts is { Count: > 0 }
            ? Accounts
            :
            [
                FinancialAccount.CreateDefaultBrokerage(
                    InitialCash,
                    AnnualMarginRate,
                    AnnualShortRebateRate,
                    DefaultBrokerageAccountId)
            ];

        return accounts.Select(account => account.Normalize()).ToList();
    }
}

/// <summary>
/// Shared depth applies to normal, two-sided, uncrossed L2 snapshots. Participation is the
/// fraction of whole units available after reserving the queue at each distinct price.
/// Latency runs from submission to the observed snapshot, age from observation to replay.
/// </summary>
public sealed record OrderBookReplayPolicy(
    TimeSpan MinimumLatency,
    TimeSpan MaximumAge,
    int MaximumLevels = 20,
    decimal Participation = 1m)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MinimumLatency, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumAge, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumLevels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Participation);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Participation, 1m);
    }
}
