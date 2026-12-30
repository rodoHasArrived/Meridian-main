using Meridian.Backtesting.Engine;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Validate once, before constructing coalitions or resampling any alternative.</summary>
internal sealed class StrategyStudyPanel
{
    internal StrategyStudyCoverage Coverage { get; }
    internal bool[] HasWarnings { get; }
    internal StrategyRunOutcome[] Outcomes { get; }
    internal decimal[][] Returns { get; }

    internal StrategyStudyPanel(IReadOnlyList<StrategyStudyRun> runs, CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disclosures = new SortedSet<string>(StringComparer.Ordinal);
        var first = runs[0] ?? throw new ArgumentException("A baseline is required.", nameof(runs));
        ArgumentNullException.ThrowIfNull(first.Result);
        var basis = first.Result;
        var symbols = basis.Universe.Order(StringComparer.Ordinal).ToArray();
        if (symbols.Length == 0 || symbols.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Declare the common investable universe.", nameof(runs));
        ArgumentException.ThrowIfNullOrWhiteSpace(first.DatasetId);
        ArgumentException.ThrowIfNullOrWhiteSpace(first.ControlId);
        if (first.Currency is not { Length: 3 } || !first.Currency.All(char.IsAsciiLetterUpper))
            throw new ArgumentException("Declare a reporting currency using three uppercase letters.", nameof(runs));

        var request = basis.Request;
        var settings = basis.ToResolvedRealismDescriptor().ToCanonicalString();
        var sources = BacktestEngine.NormalizeBarSources(request.BarSources);
        var revisions = Revisions(basis).ToArray();
        var dates = basis.Snapshots.Select(s => (s.Date, s.Timestamp)).ToArray();
        if (dates.Length == 0 || request.InitialCash <= 0m || request.To < request.From)
            throw new ArgumentException("Positive starting capital and dated account closes are required.", nameof(runs));
        // The native engine retains one close per calendar day, including weekend carry.
        if (dates.Length != request.To.DayNumber - request.From.DayNumber + 1)
            throw new ArgumentException("The study requires every calendar close, including both endpoints.", nameof(runs));
        for (var t = 0; t < dates.Length; t++)
        {
            var (day, time) = dates[t];
            if (day != request.From.AddDays(t) || day != DateOnly.FromDateTime(time.UtcDateTime))
                throw new ArgumentException("Each UTC close must belong to its declared calendar day.", nameof(runs));
        }

        HasWarnings = new bool[runs.Count];
        Outcomes = new StrategyRunOutcome[runs.Count];
        Returns = new decimal[runs.Count][];
        for (var i = 0; i < runs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var run = runs[i];
            if (run?.Result is null || string.IsNullOrWhiteSpace(run.RunId) || !ids.Add(run.RunId))
                throw new ArgumentException("Every run needs distinct retained evidence and a unique run ID.", nameof(runs));
            var result = run.Result;
            var r = result.Request;
            var barSources = BacktestEngine.NormalizeBarSources(r.BarSources);
            if (run.DatasetId != first.DatasetId || run.ControlId != first.ControlId || run.Currency != first.Currency
                || r.From != request.From || r.To != request.To || r.InitialCash != request.InitialCash
                || !result.Universe.Order(StringComparer.Ordinal).SequenceEqual(symbols)
                || result.EngineMetadata?.EngineId != basis.EngineMetadata?.EngineId
                || result.ToResolvedRealismDescriptor().ToCanonicalString() != settings
                || !(r.AssetEvents ?? []).SequenceEqual(request.AssetEvents ?? [])
                || result.ResearchWorkingSet?.DatasetIdentity != basis.ResearchWorkingSet?.DatasetIdentity
                || !result.WarmupShareCountChanges.SequenceEqual(basis.WarmupShareCountChanges)
                || (sources is null ? barSources is not null : barSources is null || !sources.SetEquals(barSources))
                || !Revisions(result).SequenceEqual(revisions))
                throw new ArgumentException($"Run '{run.RunId}' differs in data, universe, capital, period or controls.", nameof(runs));
            if (!result.Snapshots.Select(s => (s.Date, s.Timestamp)).SequenceEqual(dates))
                throw new ArgumentException($"Run '{run.RunId}' has different close intervals. No dates were dropped.", nameof(runs));

            HasWarnings[i] = CheckEvidence(run, disclosures);
            (Outcomes[i], Returns[i]) = Measure(run, ct);
        }
        Coverage = new(first.DatasetId, first.ControlId, first.Currency, request.InitialCash, request.From, request.To,
            Array.AsReadOnly(symbols), Array.AsReadOnly(dates.Select(d => d.Date).ToArray()), disclosures.ToArray());
    }

    private static IEnumerable<BacktestDataRevision> Revisions(BacktestResult result) =>
        (result.EngineMetadata?.InputCoverage?.Revisions ?? []).OrderBy(r => r.Instrument, StringComparer.Ordinal)
            .ThenBy(r => r.RevisionId, StringComparer.Ordinal).ThenBy(r => r.ContentHash, StringComparer.Ordinal);

    private static bool CheckEvidence(StrategyStudyRun run, SortedSet<string> notes)
    {
        var result = run.Result;
        var meta = result.EngineMetadata;
        var flagged = false;
        if (result.CoveredCallPerformance is not null || result.LedgerIntegrityBreaks.Count != 0
            || meta is not null && meta.ResultKind != BacktestResultKinds.Full || meta?.ImportedMetrics is not null
            || meta?.FinancingCoverageStatus is not (null or BacktestFinancingCoverageStatuses.Available)
            || meta?.FinancingCoverageStatus is not null && meta.RunAttributedMarginInterest is null
            || meta?.RunAttributedMarginInterest is { } cost && cost != result.Metrics.TotalMarginInterest
            || result.Fills.Any(f => f.ObservedCosts is not null))
            throw new ArgumentException($"Run '{run.RunId}' requires reconciled, full simulated account evidence.", nameof(run));

        if (result.ResearchWorkingSet is { } data && data.DatasetIdentity != run.DatasetId)
            throw new ArgumentException($"Run '{run.RunId}' conflicts with its retained dataset identity.", nameof(run));

        if (meta?.InputCoverage is not { Instruments.Count: > 0 } input
            || input.Instruments.Any(i => i.Status != "Complete" || i.MissingSessions.Count != 0
                || i.ExpectedSessions is null or <= 0 || i.ObservedSessions != i.ExpectedSessions)
            || result.Universe.Except(input.Instruments.Select(i => i.Instrument), StringComparer.OrdinalIgnoreCase).Any()
            || result.ResearchWorkingSet?.CoverageGaps.Count > 0)
            Warn("Input session coverage is incomplete or unassessed.");
        if (!string.IsNullOrWhiteSpace(result.WarmupActionsError))
            Warn("Warm-up corporate actions are incomplete.");
        if (result.Request.FillTiming == FillTiming.SameBar)
            Warn("Same-event fills can introduce look-ahead bias.");
        foreach (var warning in meta?.CoverageWarnings ?? [])
            Warn(warning);
        foreach (var item in result.BiasDisclosure?.Items ?? [])
        {
            if (item.Severity == BiasSeverity.Warning)
                Warn(item.Title);
            else if (item.Severity == BiasSeverity.Caution)
                notes.Add($"{run.RunId} — {item.Title}");
        }
        if (result.Snapshots.Any(s => s.FunctionalCurrency is null || s.Accounts.Values.Any(a => a.FunctionalCurrency is null)))
            notes.Add($"{run.RunId} — Currency supplied by the caller for closes without ledger currency.");
        if (result.ResearchWorkingSet is null)
            notes.Add($"{run.RunId} — Dataset identity supplied by the caller. No sealed working set was retained.");

        return flagged;

        void Warn(string warning)
        {
            flagged = true;
            notes.Add($"{run.RunId} — {warning}");
        }
    }

    private static (StrategyRunOutcome, decimal[]) Measure(StrategyStudyRun run, CancellationToken ct)
    {
        var result = run.Result;
        var initial = result.Request.InitialCash;
        var accounts = new StrategyStudyAccounting(run);
        var equity = initial;
        var returns = new decimal[result.Snapshots.Count];
        for (var t = 0; t < returns.Length; t++)
        {
            ct.ThrowIfCancellationRequested();
            var close = result.Snapshots[t];
            if (!accounts.Reconciles(close))
                throw new ArgumentException($"Run '{run.RunId}' has inconsistent account values, currency or posting dates on {close.Date}.", nameof(run));
            returns[t] = (close.TotalEquity - equity) / equity;
            if (returns[t] != close.DailyReturn)
                throw new ArgumentException($"Run '{run.RunId}' has an unreconciled close on {close.Date}.", nameof(run));
            equity = close.TotalEquity;
        }

        var flows = result.CashFlows;
        var commission = flows.OfType<CommissionCashFlow>().Sum(f => f.Amount);
        var margin = flows.OfType<MarginInterestCashFlow>().Sum(f => f.Amount);
        var rebate = flows.OfType<ShortRebateCashFlow>().Sum(f => f.Amount);
        var cashInterest = flows.OfType<CashInterestCashFlow>().Sum(f => f.Amount);
        var m = result.Metrics;
        if (m.InitialCapital != initial || m.FinalEquity != equity || m.NetPnl != equity - initial
            || m.TotalReturn != m.NetPnl / initial || m.TotalCommissions != -commission
            || m.TotalMarginInterest != -margin || m.TotalShortRebates != rebate
            || m.GrossPnl != m.NetPnl - commission - margin - rebate
            || !result.Snapshots.SelectMany(s => s.DayCashFlows).SequenceEqual(flows)
            || result.Fills.Sum(f => f.Commission) != -commission)
            throw new ArgumentException($"Run '{run.RunId}' has inconsistent fills, cash flows or accounting totals.", nameof(run));

        // Account equity is already net. Separate the decision-price component only
        // for a complete unit-multiplier fill tape. No cost is deducted a second time.
        var unitPrices = accounts.CheckFills();
        var tca = unitPrices ? TcaDecisionShortfall.Measure(result.Fills) : null;
        decimal? execution = result.Fills.Count == 0 ? 0m
            : tca is { UnmeasuredFills: 0 } ? -tca.Shortfall : null;
        var pnl = new StrategyPnl(m.GrossPnl - cashInterest, commission, margin + rebate + cashInterest, execution);
        if (pnl.Net != m.NetPnl)
            throw new ArgumentException($"Run '{run.RunId}' cannot reconcile at decimal precision.", nameof(run));
        return (new(run.RunId, pnl, m.TotalReturn, result.Fills.Count, tca?.MeasuredFills ?? 0), returns);
    }
}
