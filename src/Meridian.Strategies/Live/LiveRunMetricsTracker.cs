using Meridian.Backtesting.Sdk;
using Meridian.Ledger;
using Meridian.FSharp.Trading;

namespace Meridian.Strategies.Live;

/// <summary>
/// Accumulates equity observations, fills, and cash flows for a live/paper session and
/// produces the canonical <see cref="BacktestResult"/> summary that the promotion workflow
/// evaluates. Metrics that require a full closed-trade ledger (win rate, profit factor,
/// XIRR) are reported as unavailable rather than fabricated; the result is marked
/// <see cref="BacktestResultKinds.SummaryOnly"/> with explicit coverage warnings.
/// </summary>
internal sealed class LiveRunMetricsTracker
{
    internal const string FinancingUnavailableWarning =
        "Run-attributed margin interest is unavailable without an explicit account-charge allocation. "
        + "TotalMarginInterest is a compatibility placeholder; gross P&L financing decomposition requires review.";
    private readonly decimal _initialEquity;
    private readonly DateTimeOffset _startedAt;
    private readonly List<PortfolioSnapshot> _snapshots = [];
    private bool _hasNativeAccountObservation;
    private readonly List<CashFlowEntry> _cashFlows = [];
    private readonly List<FillEvent> _fills = [];
    private readonly List<CashFlowEntry> _currentDayCashFlows = [];

    private decimal _previousEquity;
    private DrawdownAccumulator _drawdown;
    private ReturnMoments _dailyReturns;
    private decimal _totalCommissions;
    // Running totals, so an observation at each day close does not re-read every fill of the run.
    private decimal _tradedNotional;
    private decimal _fillPrincipal;
    private decimal _signedCommissions;
    private int _fillsWithReportedCommission;

    // One per equity added to the drawdown and the returns, whether or not it has a snapshot here.
    private readonly List<DateOnly> _closeDates = [];
    // The last day close before a restart. This activation closes that day again if it sees more of it.
    private (DateOnly Date, decimal Equity)? _restoredClose;
    // How many of the current day's cash flows are that day's from before the restart.
    private int _restoredCashFlows;
    // What an observation counts from: this activation, while the result covers the whole run.
    private DateTimeOffset _activatedAt;
    private LiveRunProgress _beforeActivation;

    public LiveRunMetricsTracker(decimal initialEquity, DateTimeOffset startedAt)
    {
        _initialEquity = initialEquity;
        _startedAt = startedAt;
        _activatedAt = startedAt;
        _beforeActivation = new LiveRunProgress(initialEquity, startedAt, 0m, 0m, 0, 0m, 0m, 0m, 0);
        _previousEquity = initialEquity;
        _drawdown = new DrawdownAccumulator(initialEquity);
    }

    /// <summary>
    /// A tracker for a restarted run whose own book is continued. Its result covers the run from its
    /// first activation: the capital it began with, every retained fill and the day closes measured
    /// before the restart. An observation still counts from <paramref name="activatedAt"/>.
    /// </summary>
    public static LiveRunMetricsTracker Continue(LiveRunContinuation continuation, DateTimeOffset activatedAt)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        var tracker = new LiveRunMetricsTracker(continuation.History.InitialCapital, continuation.History.OpenedAt)
        {
            EventsProcessed = continuation.EventsProcessed
        };
        foreach (var (fill, valueFactor) in continuation.History.Fills)
            tracker.RecordFill(fill, fill.FilledAt, contractMultiplier: valueFactor);
        // Days closed before this activation have no snapshot here. The last of them can still go on.
        var lastDay = continuation.DayCloses.Count == 0 ? DateOnly.MaxValue : continuation.DayCloses[^1].Date;
        tracker._currentDayCashFlows.RemoveAll(flow => DateOnly.FromDateTime(flow.Timestamp.UtcDateTime) != lastDay);
        foreach (var close in continuation.DayCloses)
        {
            tracker.KeepRestoredClose();
            tracker._restoredClose = close;
        }

        tracker._restoredCashFlows = tracker._currentDayCashFlows.Count;
        tracker._activatedAt = activatedAt;
        tracker._beforeActivation = tracker.ReadProgress() with { StartingCapital = continuation.LastEquity };
        return tracker;
    }

    public long EventsProcessed { get; set; }

    public void RecordFill(
        FillEvent fill,
        DateTimeOffset timestamp,
        bool usesFaceValuePercentageOfPar = false,
        decimal contractMultiplier = 1m)
    {
        _fills.Add(fill);
        _tradedNotional += Math.Abs((decimal)fill.FilledQuantity) * fill.FillPrice;
        // Signed, as the comparison with research sums it, so a rebate reduces cost.
        _signedCommissions += fill.Commission;
        if (fill.ObservedCosts is { } costs)
        {
            _fillPrincipal += costs.Principal;
            if (costs.CommissionReported)
                _fillsWithReportedCommission++;
        }

        // A face-value fill routes its quantity as face value and quotes its price as a
        // percentage of par (fixed income), so the booked cash movement scales the price to a
        // fraction of par before multiplying — the same convention TradeExecutedEvent.GrossValue
        // and the pre-trade risk gate use. Multiplying the two raw books 100,000 face at 101.25
        // as a $10,125,000 cash flow instead of $101,250. Quantity and Price stay as quoted;
        // Amount alone carries the economic cash impact, matching SimulatedPortfolio.
        // Otherwise the quoted price is scaled by the contract multiplier, the same money terms
        // the paper book uses: one option contract at 2.50 with multiplier 100 is a $250 outflow.
        var effectivePrice = fill.FillPrice * ValueFactor(usesFaceValuePercentageOfPar, contractMultiplier);
        var tradeCashFlow = new TradeCashFlow(
            Timestamp: timestamp,
            Amount: -(fill.FilledQuantity * effectivePrice),
            Symbol: fill.Symbol,
            Quantity: fill.FilledQuantity,
            Price: fill.FillPrice,
            AccountId: fill.AccountId);
        _cashFlows.Add(tradeCashFlow);
        _currentDayCashFlows.Add(tradeCashFlow);

        if (fill.Commission != 0m)
        {
            _totalCommissions += Math.Abs(fill.Commission);
            var commissionCashFlow = new CommissionCashFlow(
                Timestamp: timestamp,
                Amount: -Math.Abs(fill.Commission),
                Symbol: fill.Symbol,
                OrderId: fill.OrderId,
                AccountId: fill.AccountId);
            _cashFlows.Add(commissionCashFlow);
            _currentDayCashFlows.Add(commissionCashFlow);
        }
    }

    /// <summary>
    /// Money per unit of quantity per unit of price for a fill: 1/100 for a face-value fill
    /// quoted as a percentage of par, otherwise the contract multiplier (1 when absent).
    /// </summary>
    internal static decimal ValueFactor(bool usesFaceValuePercentageOfPar, decimal contractMultiplier)
        => usesFaceValuePercentageOfPar ? 0.01m : ContractSizing.MultiplierOrOne(contractMultiplier);

    /// <summary>
    /// Records a financing charge paid from the run's cash (positive amount = cost), as a margin
    /// interest cash flow. The assessment carries no rate or loan balance, so both are zero.
    /// </summary>
    public void RecordFinancingCharge(DateTimeOffset timestamp, decimal amount, string? accountId)
    {
        var cashFlow = new MarginInterestCashFlow(timestamp, -amount, MarginBalance: 0m, AnnualRate: 0d, accountId);
        _cashFlows.Add(cashFlow);
        _currentDayCashFlows.Add(cashFlow);
    }

    public void RecordDayEnd(
        DateOnly date,
        decimal cash,
        decimal equity,
        IReadOnlyDictionary<string, Position> positions,
        IReadOnlyDictionary<string, FinancialAccountSnapshot> accounts,
        Meridian.Execution.Interfaces.PositionAccountingEvidenceSnapshot? accountingEvidence = null)
    {
        _hasNativeAccountObservation |= accountingEvidence is not null;
        if (_restoredClose?.Date == date)
            _restoredClose = null;
        KeepRestoredClose();
        var dailyReturn = AddClose(date, equity);

        // Long and short exposure come from the account snapshots, the same way the backtest
        // engine sums them, so a long $100k / short $60k book reports $100k and -$60k (gross
        // $160k). Equity minus cash nets the two, which reported $40k long and no short. With
        // no account snapshot there is nothing to split the book by, so the net figure remains.
        decimal longMarketValue, shortMarketValue, marginBalance;
        if (accounts.Count > 0)
        {
            longMarketValue = accounts.Values.Sum(static account => account.LongMarketValue);
            shortMarketValue = accounts.Values.Sum(static account => account.ShortMarketValue);
            marginBalance = accounts.Values.Sum(static account => account.MarginBalance);
        }
        else
        {
            longMarketValue = Math.Max(0m, equity - cash);
            shortMarketValue = Math.Min(0m, equity - cash);
            marginBalance = 0m;
        }

        _snapshots.Add(new PortfolioSnapshot(
            Timestamp: accountingEvidence?.AsOf ?? new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero),
            Date: date,
            Cash: cash,
            MarginBalance: marginBalance,
            LongMarketValue: longMarketValue,
            ShortMarketValue: shortMarketValue,
            TotalEquity: equity,
            DailyReturn: dailyReturn,
            Positions: positions,
            Accounts: accounts,
            DayCashFlows: _currentDayCashFlows.ToArray())
        {
            FunctionalCurrency = accountingEvidence is not null && accounts.Values.Select(static account => account.FunctionalCurrency)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() is [var currency] ? currency : null,
            AccountingPositions = accountingEvidence is null ? null : Array.AsReadOnly(accountingEvidence.Positions
                .Select(position => position with
                {
                    EvidenceReferences = position.EvidenceReferences is null ? null : Array.AsReadOnly(position.EvidenceReferences.ToArray())
                }).ToArray())
        });
        _currentDayCashFlows.Clear();
        _restoredCashFlows = 0;
    }

    private decimal AddClose(DateOnly date, decimal equity)
    {
        var dailyReturn = _previousEquity > 0m ? (equity - _previousEquity) / _previousEquity : 0m;
        _drawdown.Add(equity);
        _dailyReturns.Add((double)dailyReturn);
        _closeDates.Add(date);
        _previousEquity = equity;
        return dailyReturn;
    }

    private void KeepRestoredClose()
    {
        if (_restoredClose is not { } close)
            return;
        _restoredClose = null;
        _currentDayCashFlows.RemoveRange(0, _restoredCashFlows);
        _restoredCashFlows = 0;
        AddClose(close.Date, close.Equity);
    }

    /// <summary>
    /// What this activation has recorded so far, for a running run's observation. Drawdown is measured
    /// between day closes, as in the final result, and like it covers a continued run from its beginning. The last equity
    /// before a restart counts until its day is closed.
    /// </summary>
    public LiveRunProgress ReadProgress()
    {
        var accumulated = _drawdown;
        if (_restoredClose is { } close)
            accumulated.Add(close.Equity);
        var drawdown = accumulated.Current;
        return new LiveRunProgress(
            _beforeActivation.StartingCapital,
            _activatedAt,
            drawdown.Amount,
            drawdown.Fraction,
            _fills.Count - _beforeActivation.FillCount,
            _tradedNotional - _beforeActivation.TradedNotional,
            _fillPrincipal - _beforeActivation.FillPrincipal,
            _signedCommissions - _beforeActivation.Commissions,
            _fillsWithReportedCommission - _beforeActivation.FillsWithReportedCommission);
    }

    public BacktestResult Build(
        string engineId,
        IReadOnlySet<string> universe,
        decimal finalEquity,
        IReadOnlyLedger ledger,
        DateTimeOffset endedAt,
        decimal? runAttributedMarginInterest = null,
        IReadOnlyList<string>? ledgerCoverageWarnings = null)
    {
        KeepRestoredClose();
        var netPnl = finalEquity - _initialEquity;
        // A context ledger, even when populated, does not prove that account-level charges
        // were allocated to this run. Only an explicit complete run allocation supplies a total.
        var marginInterest = runAttributedMarginInterest ?? 0m;
        var totalReturn = _initialEquity > 0m ? netPnl / _initialEquity : 0m;
        var elapsed = endedAt - _startedAt;
        // Live summaries retain their 252-session annualization and finite persisted ratios.
        var annualizedReturn = ComputeAnnualizedReturn(totalReturn, elapsed);
        var (sharpe, sortino) = _dailyReturns.AnnualizedRatios(252, true);
        var drawdown = _drawdown.Current;
        var recoveryDays = drawdown.RecoveryIndex < 0 ? 0
            : _closeDates[drawdown.RecoveryIndex].DayNumber - _closeDates[drawdown.TroughIndex].DayNumber;
        var calmar = drawdown.Fraction > 0m ? (double)(annualizedReturn / drawdown.Fraction) : 0;

        var metrics = new BacktestMetrics(
            InitialCapital: _initialEquity,
            FinalEquity: finalEquity,
            GrossPnl: netPnl + _totalCommissions + marginInterest,
            NetPnl: netPnl,
            TotalReturn: totalReturn,
            AnnualizedReturn: annualizedReturn,
            SharpeRatio: sharpe,
            SortinoRatio: sortino,
            CalmarRatio: calmar,
            MaxDrawdown: drawdown.Amount,
            MaxDrawdownPercent: drawdown.Fraction,
            MaxDrawdownRecoveryDays: recoveryDays,
            ProfitFactor: double.NaN,
            WinRate: double.NaN,
            TotalTrades: 0,
            WinningTrades: 0,
            LosingTrades: 0,
            TotalCommissions: _totalCommissions,
            TotalMarginInterest: marginInterest,
            TotalShortRebates: 0m,
            Xirr: double.NaN,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>(StringComparer.OrdinalIgnoreCase));

        var startDate = DateOnly.FromDateTime(_startedAt.UtcDateTime);
        var endDate = DateOnly.FromDateTime(endedAt.UtcDateTime);
        var request = new BacktestRequest(
            From: startDate,
            To: endDate < startDate ? startDate : endDate,
            Symbols: universe.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            InitialCash: _initialEquity,
            DataRoot: "live-feed",
            CommissionKind: BacktestCommissionKind.Free);

        return new BacktestResult(
            Request: request,
            Universe: universe,
            Snapshots: _snapshots.ToArray(),
            CashFlows: _cashFlows.ToArray(),
            Fills: _fills.ToArray(),
            Metrics: metrics,
            Ledger: ledger,
            ElapsedTime: elapsed,
            TotalEventsProcessed: EventsProcessed,
            EngineMetadata: new BacktestEngineMetadata(
                EngineId: engineId,
                ResultKind: BacktestResultKinds.SummaryOnly,
                CoverageWarnings:
                [
                    "Win-rate, profit-factor, and XIRR require closed-trade accounting not yet tracked by the live engine.",
                    .. (_hasNativeAccountObservation
                        ? new[] { LiveRunCoverage.AccountObservationWarning }
                        : Array.Empty<string>()),
                    .. (runAttributedMarginInterest.HasValue ? Array.Empty<string>() : new[] { FinancingUnavailableWarning }),
                    .. ledgerCoverageWarnings ?? []
                ])
            {
                FinancingCoverageStatus = runAttributedMarginInterest.HasValue
                    ? BacktestFinancingCoverageStatuses.Available : BacktestFinancingCoverageStatuses.Unavailable,
                RunAttributedMarginInterest = runAttributedMarginInterest
            });
    }
    private static decimal ComputeAnnualizedReturn(decimal totalReturn, TimeSpan elapsed)
    {
        // The return is earned from the session start (initial equity) to its end, so annualise
        // over that interval. Snapshot dates would miss the first day: sessions record no
        // start-of-run snapshot, so the first end-of-day snapshot already includes a day's return.
        var years = Math.Max(elapsed.TotalDays / 365.0, 1.0 / 365.0);
        return PerformanceStatistics.AnnualizedReturn(totalReturn, years);
    }
}

/// <summary>An activation's totals so far.</summary>
internal readonly record struct LiveRunProgress(
    decimal StartingCapital,
    DateTimeOffset StartedAt,
    decimal MaxDrawdown,
    decimal MaxDrawdownFraction,
    int FillCount,
    decimal TradedNotional,
    decimal FillPrincipal,
    decimal Commissions,
    int FillsWithReportedCommission);
