using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

public sealed partial class ExecutionJournal
{
    /// <summary>
    /// Analyze dispatches and OMS evidence recorded by AsOf. Pin a previous account revision for reproducible replay.
    /// The optional lower bound selects dispatches inclusively. No gateway or live quote access.
    /// </summary>
    public async Task<ExecutionStudy> ExecutionStudyAsync(Guid accountId, string scope, ExecutionStudyWindow window,
        IEnumerable<ExecutionStudyQuote> quotes, DateTimeOffset? from = null, string? runId = null,
        int? throughRevision = null, CancellationToken ct = default)
    {
        if (accountId == Guid.Empty)
            throw new ArgumentException("An account is required.", nameof(accountId));
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (runId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(window);
        if (from > window.AsOf)
            throw new ArgumentOutOfRangeException(nameof(from));

        ct.ThrowIfCancellationRequested();
        var study = new ExecutionStudyMeasurement(window, quotes);
        var entries = await ReadAsync(accountId, ct).ConfigureAwait(false);
        var revision = throughRevision ?? entries.Count;
        if (revision < 0 || revision > entries.Count)
            throw new ArgumentOutOfRangeException(nameof(throughRevision));
        // Pin the account prefix before grouping, joining external IDs or handling corrections.
        var scoped = entries.Take(revision).Where(e => e.Scope == scope && e.RecordedAt <= window.AsOf
            && (e.Activity is null || e.Activity.EffectiveAt <= window.AsOf)).ToArray();
        var evidence = new ExecutionStudyEvidence(revision, scoped);
        var retained = scoped.Where(e => e.ActivityFill is null && e.Activity is null && e.Kind != "LegacyOrder").ToArray();
        foreach (var attempt in GroupAttempts(retained, scope))
        {
            ct.ThrowIfCancellationRequested();
            var order = ProjectOrder(accountId, attempt);
            var dispatch = order.Events.FirstOrDefault(e => e.Kind == "Dispatch");
            if (dispatch is null || dispatch.RecordedAt < from)
                continue;
            var runs = order.Events.SelectMany(e => new[] { e.State?.RunId, e.State?.AccountingRunId, e.Report?.AccountingRunId })
                .Append(order.RunId).Append(dispatch.Request?.StrategyDecision?.RunId).Append(Metadata(dispatch.Request, "runId"))
                .OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
            if (runId is not null && !runs.Contains(runId, StringComparer.Ordinal))
                continue;
            if (runs.Length > 1)
            {
                study.Exclude(order.OrderId, order.AttemptId, "conflicting-run");
                continue;
            }
            order = order with { RunId = runs.SingleOrDefault() };
            var gap = evidence.Exclusion(order) ?? MeasureAttempt(study, order, dispatch, window.AsOf, evidence);
            if (gap is not null)
                study.Exclude(order.OrderId, order.AttemptId, gap);
        }
        return study.Report("journal-usd-equity", accountId, scope, runId, from) with { History = evidence.History };
    }

    private static string? MeasureAttempt(ExecutionStudyMeasurement study, JournalOrder order,
        ExecutionJournalEntry dispatch, DateTimeOffset asOf, ExecutionStudyEvidence evidence)
    {
        var start = dispatch.RecordedAt;
        if (dispatch.Request is not { Quantity: > 0m } request || request.Side is not (OrderSide.Buy or OrderSide.Sell)
            || string.IsNullOrWhiteSpace(request.Symbol) || request.Symbol != order.Symbol || request.Side.ToString() != order.Side
            || request.FundAccountId is { } account && account != order.AccountId
            || order.Events.Count(e => e.Kind == "Dispatch") != 1)
            return "ambiguous-dispatch";
        if (!SupportsUsdEquity(order))
            return JournalExecutionQualityCoverage.UnsupportedInstrument;
        if (order.Quantity != request.Quantity || order.FilledQuantity > request.Quantity ||
            order.Events.Any(e => e.Modification is not null || e.Report?.ReportType is ExecutionReportType.Modified or ExecutionReportType.ModificationPending
                || e.State is { } s && s.Quantity != request.Quantity
                || e.Report is { OrderQuantity: > 0m } r && r.OrderQuantity != request.Quantity))
            return "amended-or-inconsistent-quantity";

        var ids = order.Events.SelectMany(e => new[] { e.Report?.SecurityId, e.State?.SecurityId, e.Report?.AccountingSecurityId, e.State?.AccountingSecurityId })
            .Append(request.SecurityId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length > 1 || ids.Contains(Guid.Empty) || order.Events.Any(e =>
            e.Report is { } r && (r.Side != request.Side || !Matches(r.Symbol) || r.FilledQuantity < 0m)
            || e.State is { } s && (s.Side != request.Side || !Matches(s.Symbol) || s.FilledQuantity < 0m
                || s.FundAccountId is { } a && a != order.AccountId)))
            return "conflicting-order-evidence";

        if (ConflictingExecutions(order))
            return "conflicting-execution";
        var fills = new List<JournalFill>();
        if (!CollectFills(order, fills) || fills.Sum(f => f.Quantity) != order.FilledQuantity)
            return JournalExecutionQualityCoverage.FillsIncomplete;
        if (fills.Any(f => f.Report.Timestamp < start || f.Report.Timestamp > asOf))
            return "invalid-fill-time";

        if (!HasFillTiming(order, fills))
            return "fill-timing-incomplete";

        var measured = StudyFills(fills);
        if (!ConsistentAverages(order, measured))
            return "conflicting-fill-average";

        var terminal = new ExecutionEndpoint(asOf - start, ExecutionExit.Censored);
        foreach (var e in order.Events)
        {
            // A broker can reject the command while the underlying order remains live.
            if (e.Report is
                {
                    OrderStatus: OrderStatus.Rejected,
                    ReportType: ExecutionReportType.CancelRejected or ExecutionReportType.ModificationRejected
                })
                continue;
            var exit = (e.Report?.OrderStatus ?? e.State?.Status) switch
            {
                OrderStatus.Cancelled => ExecutionExit.Cancelled,
                OrderStatus.Expired => ExecutionExit.Expired,
                OrderStatus.Rejected => ExecutionExit.Rejected,
                OrderStatus.Filled => ExecutionExit.Filled,
                _ => ExecutionExit.Censored
            };
            // After a local restart the remainder cannot fill. Censor at detection, since
            // neither the last price update nor the query time dates the interruption.
            var interrupted = e.Kind == "PaperOrderInterrupted" && e.State?.Status == OrderStatus.Interrupted;
            if (exit == ExecutionExit.Censored && !interrupted)
                continue;
            var at = interrupted ? e.RecordedAt : e.Report?.Timestamp ?? e.State?.LastUpdatedAt ?? e.RecordedAt;
            if (at < start || at > asOf || fills.Count > 0 && fills[^1].Report.Timestamp > at
                || (exit == ExecutionExit.Filled) != (order.FilledQuantity == request.Quantity)
                || terminal.Cause != ExecutionExit.Censored && terminal.Cause != exit)
                return "conflicting-terminal-evidence";
            if (at - start <= terminal.Elapsed)
                terminal = new(at - start, exit);
        }

        var decision = request.DecisionReference is { Price: > 0m } d && d.ObservedAt <= start
            && !string.IsNullOrWhiteSpace(d.Source) ? d : null;
        var reference = ReferenceCoverage(dispatch) == JournalExecutionQualityCoverage.Measured
            && !string.IsNullOrWhiteSpace(dispatch.Reference?.Source) ? dispatch.Reference : null;
        study.Add(order.OrderId, order.AttemptId, order.Symbol, ids.Length == 1 ? ids[0] : null,
            order.StrategyId, order.RunId, request.Side, start, request.Quantity, decision, reference,
            measured, terminal, unconfirmedActivity: evidence.UnconfirmedActivity(order, measured));
        return null;

        bool Matches(string symbol) => string.Equals(request.Symbol, symbol, StringComparison.OrdinalIgnoreCase);
    }

    private static ExecutionStudyFill[] StudyFills(List<JournalFill> fills)
    {
        var result = new ExecutionStudyFill[fills.Count];
        var value = 0m;
        for (var i = 0; i < fills.Count; i++)
        {
            var f = fills[i];
            var report = f.Report;
            // Preserve the stated total when the incremental price is a repeating decimal.
            var notional = report.FillPriceIsCumulativeAverage
                ? report.FillPrice!.Value * report.FilledQuantity - value
                : f.Quantity * f.Price;
            value += notional;
            result[i] = new(f.Source.EventId, report.Timestamp, f.Quantity, notional / f.Quantity,
                notional, report.Commission, report.Fees, report.SlippageCost, []);
        }
        return result;
    }

    // A later status snapshot is a cross-check only. Compare the implied VWAP
    // at the precision supplied by the broker, allowing either common midpoint rule.
    private static bool ConsistentAverages(JournalOrder order, ExecutionStudyFill[] fills)
    {
        var averages = new Dictionary<decimal, decimal>();
        decimal quantity = 0m, value = 0m;
        foreach (var fill in fills)
        {
            if (fill.Notional <= 0m)
                return false;
            quantity += fill.Quantity;
            value += fill.Notional;
            averages.Add(quantity, value / quantity);
        }
        return order.Events.All(e =>
            (e.Report is not { FilledQuantity: > 0m, FillPriceIsCumulativeAverage: true, FillPrice: { } price } r
                || Agrees(r.FilledQuantity, price))
            && (e.State is not { FilledQuantity: > 0m, AverageFillPrice: { } average } s
                || Agrees(s.FilledQuantity, average)));

        bool Agrees(decimal filled, decimal price) =>
            averages.TryGetValue(filled, out var actual) && price > 0m
            && (decimal.Round(actual, price.Scale) == price || decimal.Round(actual, price.Scale, MidpointRounding.AwayFromZero) == price);
    }

    // Each priced execution identifies one cumulative step. A repeated status does not
    // add a fill. Divergent prices, times or IDs for a step need reconciliation.
    private static bool ConflictingExecutions(JournalOrder order)
    {
        var reports = order.Events.Select(e => e.Report).OfType<ExecutionReport>()
            .Where(r => r.FilledQuantity > 0m && (!string.IsNullOrWhiteSpace(r.ExecutionId)
                || r.LastFillQuantity > 0 || !r.FillPriceIsCumulativeAverage && r.FillPrice > 0
                && r.ReportType is ExecutionReportType.Fill or ExecutionReportType.PartialFill))
            .ToArray();
        return reports.Where(r => !string.IsNullOrWhiteSpace(r.ExecutionId))
            .GroupBy(r => r.ExecutionId, StringComparer.Ordinal)
            .Any(g => g.Select(r => r.FilledQuantity).Distinct().Skip(1).Any())
            || reports.GroupBy(r => r.FilledQuantity).Any(g =>
                g.Select(r => (r.ExecutionId, r.LastFillQuantity, r.FillPrice, r.FillPriceIsCumulativeAverage,
                    r.Commission, r.Fees, r.SlippageCost, r.Timestamp)).Distinct().Skip(1).Any());
    }

    private static bool HasFillTiming(JournalOrder order, List<JournalFill> fills)
    {
        var steps = new Dictionary<decimal, DateTimeOffset>();
        foreach (var fill in fills)
        {
            var report = fill.Report;
            if (report.LastFillQuantity is { } last && last != fill.Quantity)
                return false;
            // A status reread can carry a cumulative average without identifying
            // when it traded. A priced IOC cancellation can carry an actual fill.
            if ((report.FillPriceIsCumulativeAverage || report.ReportType is not (ExecutionReportType.Fill or ExecutionReportType.PartialFill))
                && report.LastFillQuantity != fill.Quantity && string.IsNullOrWhiteSpace(report.ExecutionId))
                return false;
            steps.Add(report.FilledQuantity, report.Timestamp);
        }

        // A state reporting an earlier advance cannot be backdated to a later price.
        return order.Events.All(e =>
            (e.Report is not { FilledQuantity: > 0m } r || Covered(r.FilledQuantity, r.Timestamp))
            && (e.State is not { FilledQuantity: > 0m } s || Covered(s.FilledQuantity, s.LastUpdatedAt ?? e.RecordedAt)));

        bool Covered(decimal quantity, DateTimeOffset time) =>
            steps.TryGetValue(quantity, out var recorded) && recorded <= time;
    }
}
