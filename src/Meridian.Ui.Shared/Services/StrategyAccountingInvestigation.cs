using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Events;
using Meridian.Storage.Ledger;
using Meridian.Ledger;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;

namespace Meridian.Ui.Shared.Services;

/// <summary>Project only the durable, admitted population. Monitoring counters never filter this set.</summary>
public static class StrategyAccountingInvestigation
{
    public static IEnumerable<JournalOrder> Admitted(StrategyRunEntry run, ExecutionAttemptSnapshot snapshot,
        CancellationToken ct)
    {
        foreach (var order in snapshot.Attempts)
        {
            ct.ThrowIfCancellationRequested();
            if (run.FundAccountId != order.AccountId || order.AccountId == Guid.Empty
                || string.IsNullOrWhiteSpace(run.StrategyId) || run.StrategyId != order.StrategyId
                || string.IsNullOrWhiteSpace(run.RunId) || string.IsNullOrWhiteSpace(order.OrderId)
                || !Guid.TryParseExact(order.AttemptId, "N", out var attempt) || attempt == Guid.Empty
                || order.Scope.Split(':', 2) is not [var environment, var identity] || string.IsNullOrWhiteSpace(identity)
                || !(run.RunType == RunType.Paper && environment is "local-paper" or "paper"
                    || run.RunType == RunType.Live && environment == "live"))
                continue;

            var admitted = false;
            var conflict = false;
            foreach (var e in order.Events)
            {
                if (e.Scope != order.Scope || e.AccountId != order.AccountId || e.OrderId != order.OrderId
                    || e.AttemptId != attempt || e.Report is { } r && (r.OrderId != order.OrderId
                        || r.Symbol != order.Symbol || r.Side.ToString() != order.Side
                        || r.AccountingRunId is not null && r.AccountingRunId != run.RunId))
                    conflict = true;
                if (e.State is not { } state)
                    continue;
                if (state.AccountingRunId != run.RunId || state.StrategyId != run.StrategyId
                    || state.FundAccountId != run.FundAccountId || state.JournalAttemptId != attempt
                    || state.OrderId != order.OrderId || state.Symbol != order.Symbol || state.Side.ToString() != order.Side
                    || state.StrategyArtifactId != run.StrategyArtifactId)
                    conflict = true;
                else
                    admitted = true;
            }
            if (admitted && !conflict)
                yield return order;
        }
    }

    public static StrategyAttemptEvidence Project(JournalOrder order)
    {
        var admission = order.Events.First(e => e.State is not null);
        var flags = new List<string>();
        var fills = new List<StrategyExecutionEvidence>();
        var reports = order.Events.Where(e => e.Report?.ReportType is ExecutionReportType.Fill or ExecutionReportType.PartialFill)
            .Take(OrderBookingProjection.MaxFills + 1).ToArray();
        var conflict = order.Events.Any(e => e.State?.RoutedNotional is not null) || order.Quantity <= 0 || order.FilledQuantity < 0 || order.FilledQuantity > order.Quantity;
        var limited = reports.Length > OrderBookingProjection.MaxFills;
        if (!limited)
        {
            var increments = OrderBookingProjection.RetainedFills(order);
            var seen = new HashSet<Guid>();
            var index = 0;
            foreach (var group in reports.GroupBy(e => e.Report!.FilledQuantity).OrderBy(g => g.Key))
            {
                var e = group.First();
                var r = e.Report!;
                if (group.Key <= 0 || group.Skip(1).Any(item => PaperSessionFillRecord.ComputeCanonicalHash(item.Report!) != PaperSessionFillRecord.ComputeCanonicalHash(r)) || index >= increments.Count)
                {
                    conflict = true;
                    break;
                }
                var increment = increments[index++];
                if (increment.FillId is { } id && !seen.Add(id)
                    || r.LastFillQuantity is { } last && last != increment.Quantity
                    || r.AccountingSecurityId is { } security && security != admission.State!.AccountingSecurityId)
                    conflict = true;
                var price = r.FillPriceIsCumulativeAverage && index > 1 ? null : r.FillPrice;
                fills.Add(new(increment.FillId, e.EventId, e.RecordedAt, r.Timestamp, Exact(increment.Quantity)!,
                    r.LotUnitKind?.ToString(), Exact(price), Exact(r.BookedMoneyMultiplier),
                    Exact(r.Commission), Exact(r.Fees), r.AccountingSecurityId, "NotChecked"));
            }
            if (increments.Sum(i => i.Quantity) != order.FilledQuantity)
                conflict = true;
        }
        if (conflict || limited)
        {
            fills.Clear();
            flags.Add(limited ? "Fill limit exceeded" : "Conflicting or incomplete execution history");
        }
        if (fills.Any(f => f.FillId is null))
            flags.Add("Fill identity unavailable");
        if (fills.Any(f => f.Commission is null || f.Fees is null))
            flags.Add("Charge evidence incomplete");
        if (order.FilledQuantity > 0)
            flags.Add("Posting, acknowledgement and statement allocation unverified");

        var terminal = order.Events.LastOrDefault(e => e.Report is not null)?.Report;
        var cancelled = terminal is { OrderStatus: OrderStatus.Cancelled, ReportType: ExecutionReportType.Cancelled } && order.Status == "Cancelled"
            && terminal.FilledQuantity == order.FilledQuantity;
        var known = !limited && !conflict && fills.All(f => f.FillId.HasValue);
        decimal? remaining = known && !order.Events.Any(e => e.Modification is not null)
            ? order.Quantity - order.FilledQuantity : null;
        if (remaining is null || order.Status is "Rejected" or "Expired" || order.Status == "Filled" && remaining != 0)
            remaining = null;
        if (!cancelled && remaining != 0m)
            flags.Add("Working or uncertain order");
        if (!cancelled && (order.Status == "PendingCancel" || order.Events.Any(e => e.Kind is "CancelIntent" or "CancelOutcomeUnconfirmed")))
            flags.Add("Verify cancellation");
        if (order.Events.Any(e => e.Modification is not null || e.Kind is "ReplaceIntent" or "ReplaceOutcomeUnconfirmed"))
            flags.Add("Verify replacement");
        if (order.Status == "PendingNew" || order.Events.Any(e => e.Kind == "Dispatch") && terminal is null)
            flags.Add("Verify submission");
        return new(order.OrderId, order.AttemptId!, order.Scope.Split(':')[0], order.Symbol, order.Side, order.Status,
            admission.State!.RoutedNotional is null ? Exact(order.Quantity)! : "unknown", known ? Exact(order.FilledQuantity) : null, Exact(cancelled && remaining.HasValue ? 0m : remaining),
            cancelled ? Exact(remaining) : null, admission.EventId, admission.RecordedAt, fills, flags);
    }

    // A matching scope, attempt, account, run and exact retained report are required even when a
    // fill GUID is identical. This never equates historical acknowledgement with current booking.
    internal static StrategyCurrentHandoffEvidence? CurrentHandoff(JournalOrder order, StrategyRunEntry run,
        StrategyExecutionEvidence fill, TradeFillHandoffEvidence handoff, LedgerBookRecord book,
        IReadOnlyList<LedgerExecutionPosting> postings)
    {
        if (fill.FillId is not { } id || !Guid.TryParseExact(order.AttemptId, "N", out var attempt)
            || handoff.Scope.LedgerBookId != book.LedgerBookId || handoff.Scope.PeriodId is not { } period
            || handoff.Scope.AccountingPolicyId != book.AccountingPolicyId
            || handoff.Scope.AccountingPolicyVersion != book.AccountingPolicyVersion
            || order.Events.SingleOrDefault(e => e.EventId == fill.EventId)?.Report is not { } report)
            return null;
        bool Matches(ExecutionFillOrigin? origin) => origin is not null && origin.ExecutionScope == order.Scope
            && origin.OrderId == order.OrderId && origin.AttemptId == attempt && origin.AccountId == order.AccountId
            && origin.AccountId == run.FundAccountId && origin.RunId == run.RunId && origin.StrategyId == run.StrategyId
            && origin.ArtifactId == run.StrategyArtifactId
            && origin.ReportHash == PaperSessionFillRecord.ComputeCanonicalHash(report);
        var pending = handoff.Pending.SingleOrDefault(p => p.TradeEvent.FillId == id);
        if (pending is not null)
        {
            var evt = pending.TradeEvent;
            if (!Matches(evt.Origin) || evt.OrderId != order.OrderId || evt.StrategyId != run.StrategyId
                || evt.AccountingRunId != run.RunId || !Guid.TryParse(evt.FinancialAccountId, out var eventAccount)
                || eventAccount != order.AccountId || evt.Symbol != order.Symbol || evt.Side.ToString() != order.Side
                || !decimal.TryParse(fill.Quantity, NumberStyles.Number, CultureInfo.InvariantCulture, out var quantity)
                || quantity != evt.FilledQuantity || !decimal.TryParse(fill.Price, NumberStyles.Number, CultureInfo.InvariantCulture, out var price)
                || price != evt.FillPrice)
                return null;
            // The supported exact amount slice is canonical synthetic USD long cash equity.
            // A positive trade journal and exact charge identity are necessary; ambiguous
            // corrections, native units, incomplete reports or legacy journals stay unknown.
            decimal? outstanding = null;
            var related = postings.Where(p => p.Record.Entry.Metadata.FillId == id).ToArray();
            var prefix = $"execution:{handoff.Scope.PostingScope}:{id:D}:";
            var trade = related.Where(p => p.Record.Entry.Metadata.IdempotencyKey == prefix + "trade"
                && p.Record.Entry.Metadata.ActivityType == "execution.trade-fill").ToArray();
            bool ExactTradeCash()
            {
                if (trade.Length != 1 || trade[0].Record.Entry.Metadata.Tags?.GetValueOrDefault("execution.cash-account") is not { } cashName)
                    return false;
                var cash = trade[0].Record.Entry.Lines.Where(l => l.Account.Name == cashName
                    && l.Account.Symbol is null && l.Account.AccountType == LedgerAccountType.Asset).ToArray();
                return cash.Length == 1 && cash[0].Currency is { TransactionCurrency: "USD", FunctionalCurrency: "USD" } currency
                    && currency.TransactionDebit - currency.TransactionCredit == (evt.Side == OrderSide.Buy ? -evt.GrossValue : evt.GrossValue)
                    && evt.Side is OrderSide.Buy or OrderSide.Sell;
            }
            if (handoff.Scope.AccountingProtocolVersion == 2 && book.BaseCurrency == "USD"
                && evt.SourceMode == "Synthetic" && evt.SettlementCurrency is null or "USD"
                && evt.ContractMultiplier == 1m && !evt.UsesFaceValuePercentageOfPar
                && evt.Origin!.ReportedCommission == evt.Commission && evt.Commission > 0m
                && related.All(p => p.Record.PeriodId == period && p.ReversedBy is null
                    && p.Record.AggregateId == handoff.Scope.AggregateId
                    && p.Record.AccountingPolicyId == book.AccountingPolicyId
                    && p.Record.AccountingPolicyVersion == book.AccountingPolicyVersion
                    && p.Record.AccountingBasis == book.AccountingBasis
                    && p.Record.Entry.Metadata.StrategyId == run.StrategyId
                    && LedgerRunAttribution.TryGetTrustedRunId(p.Record.Entry.Metadata, out var trustedRun) && trustedRun == run.RunId
                    && p.Record.Entry.Metadata.Tags is { } tags
                    && tags.GetValueOrDefault("source.executionScope") == order.Scope
                    && tags.GetValueOrDefault("source.attemptId") == attempt.ToString("N")
                    && tags.GetValueOrDefault("source.reportHash") == evt.Origin.ReportHash
                    && tags.GetValueOrDefault("source.orderId") == order.OrderId
                    && tags.GetValueOrDefault("ledgerPosting.scope") == handoff.Scope.PostingScope
                    && fill.SecurityId is not null && p.Record.Entry.Metadata.SecurityId == fill.SecurityId
                    && Guid.TryParse(p.Record.Entry.Metadata.LedgerBook, out var ledgerBook) && ledgerBook == book.LedgerBookId
                    && Guid.TryParse(p.Record.Entry.Metadata.FinancialAccountId, out var owner) && owner == order.AccountId
                    && p.Record.Entry.Metadata.IdempotencyKey?.StartsWith(prefix, StringComparison.Ordinal) == true
                    && p.Record.Entry.Lines.All(l => l.Currency is { TransactionCurrency: "USD", FunctionalCurrency: "USD" }
                        && Guid.TryParse(l.Account.FinancialAccountId, out var lineOwner) && lineOwner == order.AccountId))
                && ExactTradeCash()
                && related.All(p => p.Record.Entry.Metadata.IdempotencyKey != prefix + "commission"
                    && p.Record.Entry.Metadata.ActivityType != "execution.trade-commission"))
                outstanding = evt.Commission;
            return new("Pending", book.LedgerBookId, period, pending.AcceptedAtUtc, null, [],
                Exact(outstanding), outstanding.HasValue ? "USD" : null);
        }
        var ack = handoff.Acknowledged.SingleOrDefault(a => a.FillId == id);
        return ack is not null && Matches(ack.Origin)
            ? new("Acknowledged", book.LedgerBookId, period, ack.AcceptedAt, ack.AcknowledgedAt,
                ack.Components.Select(c => c.JournalId).ToArray(), null, null)
            : null;
    }

    private static string? Exact(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);
}
