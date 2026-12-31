using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Execution.Serialization;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Execution.Events;

/// <summary>Inspect retained v2 long USD equity receipts without constructing the accounting service.</summary>
public static class TradeFillCommissionEvidence
{
    public static Guid BatchId(TradeFillSnapshot snapshot, Guid fillId) =>
        TradeFillAccountingIdentity.Create(snapshot.Scope.PostingScope, fillId, "trade:batch");

    public static async Task<StrategyCommissionEvidence?> ReadAsync(TradeFillSnapshot snapshot,
        string tenant, string company, LedgerBookRecord book, LedgerAccountingPeriod period, string strategy,
        string run, JournalOrder order, StrategyExecutionEvidence execution, FillJournalReceipt receipt,
        IReadOnlyList<LedgerExecutionPosting> postings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (execution.FillId is not { } id || id == Guid.Empty || snapshot.Conflicts.Contains(id)
            || receipt.BatchId != BatchId(snapshot, id) || book.BaseCurrency != "USD"
            || book.LedgerBookId != snapshot.Scope.LedgerBookId || period.LedgerBookId != book.LedgerBookId
            || period.PeriodId != snapshot.Scope.PeriodId || book.FundStructureNodeId != order.AccountId
            || book.AccountingPolicyId != snapshot.Scope.AccountingPolicyId
            || book.AccountingPolicyVersion != snapshot.Scope.AccountingPolicyVersion
            || order.Scope != "local-paper:paper"
            || order.StrategyId != strategy || !Guid.TryParseExact(order.AttemptId, "N", out var attempt)
            || attempt == Guid.Empty || !order.Events.Any(e => e.State is not null))
            return null;

        var source = order.Events.SingleOrDefault(e => e.EventId == execution.EventId);
        if (source?.Report is not { } report || report.Commission is not { } commission || commission < 0
            || report.FillPrice is not > 0 || report.FillPriceIsCumulativeAverage
            || report.UsesFaceValuePercentageOfPar || report.BookedVariationMargin == true
            || report.LotMultiplier is not (null or 1m) || report.BookedMoneyMultiplier is not (null or 1m)
            || report.LotUnitKind is not (null or Meridian.Contracts.SecurityMaster.SecurityLotUnitKind.Shares)
            || report.Fees is not (null or 0m) || report.SlippageCost is not (null or 0m)
            || report.ClientOrderId is not null && report.ClientOrderId != order.OrderId
            || report.AccountingFillId is { } stamped && stamped != id
            || !decimal.TryParse(execution.Quantity, NumberStyles.Float, CultureInfo.InvariantCulture, out var quantity)
            || quantity <= 0 || PaperSessionFillRecord.ComputeCanonicalFillId(report with { FilledQuantity = quantity }) != id)
            return null;

        var intent = await snapshot.ReadIntentAsync(id, ct).ConfigureAwait(false);
        if (intent is null || intent.Trade.MutationBatchId != receipt.BatchId
            || intent.Trade.CanonicalFingerprint != receipt.Fingerprint
            || intent.Trade.WithComputedFingerprint().CanonicalFingerprint != receipt.Fingerprint
            || intent.Trade.Journal.Entry.JournalEntryId != receipt.JournalId
            || intent.SecurityId == Guid.Empty || intent.Fees.Count != (commission > 0 ? 1 : 0)
            || report.AccountingSecurityId is { } security && security != intent.SecurityId
            || report.SecurityId is { } reportedSecurity && reportedSecurity != intent.SecurityId
            || order.Events.Any(e => e.Scope != order.Scope || e.AccountId != order.AccountId || e.AttemptId != attempt
                || e.OrderId != order.OrderId || e.State is { } state && (state.AccountingRunId != run
                    || state.AccountingSecurityId != intent.SecurityId || state.JournalAttemptId != attempt
                    || state.IntentId != null || state.StrategyId != strategy || state.FundAccountId != order.AccountId)))
            return null;

        var handoff = snapshot.Rows.GetValueOrDefault(id);
        // Without an admitted producer origin, this is journal evidence only.
        if (handoff?.Fill.Origin is null)
            handoff = null;
        var reportHash = PaperSessionFillRecord.ComputeCanonicalHash(report);
        if (handoff?.Fill.Origin is { } origin && (!origin.Matches(handoff.Fill)
            || origin.ExecutionScope != order.Scope || origin.AttemptId != attempt || origin.AccountId != order.AccountId
            || origin.RunId != run || origin.StrategyId != strategy || origin.ReportHash != reportHash
            || origin.ReportedCommission != report.Commission || origin.ReportedFees != report.Fees
            || order.Events.Any(e => e.State is { } state && state.StrategyArtifactId != origin.ArtifactId)))
            return null;
        if (handoff?.Fill is { } fill && (fill.OrderId != order.OrderId || fill.Symbol != order.Symbol
            || fill.Side != report.Side || fill.FilledQuantity != quantity || fill.FillPrice != report.FillPrice
            || fill.SettlementCurrency is not (null or "USD") || fill.Commission != commission
            || fill.OccurredAt != report.Timestamp || fill.Fees is { Count: > 0 }
            || fill.BrokerActivityId != (string.IsNullOrWhiteSpace(report.BrokerActivityId) ? null : report.BrokerActivityId.Trim())))
            return null;

        var records = postings.Where(p => p.Record.Entry.Metadata.FillId == id).ToArray();
        if (records.Any(p => p.ReversedBy.HasValue) || records.Length != receipt.Components.Length
            || !records.Select(p => p.Record.Entry.JournalEntryId).ToHashSet().SetEquals(receipt.Components))
            return null;

        var trade = intent.Trade.Journal;
        var charge = intent.Fees.SingleOrDefault();
        var gross = quantity * report.FillPrice.Value;
        var signed = report.Side == OrderSide.Buy ? -gross : gross;
        var tradeTags = trade.Entry.Metadata.Tags;
        if (report.Side is not (OrderSide.Buy or OrderSide.Sell) || tradeTags is null
            || tradeTags.GetValueOrDefault("tradeFill.side") != report.Side.ToString()
            || !EqualDecimal(tradeTags.GetValueOrDefault("tradeFill.price"), report.FillPrice.Value)
            || !EqualDecimal(tradeTags.GetValueOrDefault("quantity"), quantity)
            || !ValidComponent(trade, "execution.trade-fill", signed)
            || charge != null && !ValidComponent(charge, "execution.trade-commission", -commission))
            return null;
        var postedTrade = records.SingleOrDefault(p => p.Record.Entry.JournalEntryId == receipt.JournalId);
        var postedFee = records.SingleOrDefault(p => p.Record.Entry.JournalEntryId == charge?.Entry.JournalEntryId);
        if (postedTrade is null || records.Length != (postedFee is null ? 1 : 2))
            return null;
        DurableLedgerPostingTarget.VerifyRetainedEntry(postedTrade.Record, trade);
        if (postedFee is not null)
            DurableLedgerPostingTarget.VerifyRetainedEntry(postedFee.Record, charge!);

        var posted = postedFee is null ? 0m : commission;
        if (handoff?.Stage == "Acknowledged" && posted != commission)
            return null;
        var exactCosts = report.Fees == 0 && report.SlippageCost == 0;
        var acknowledged = handoff?.Stage == "Acknowledged"
            && snapshot.Acknowledgements.TryGetValue(id, out var acknowledgement)
            && acknowledgement.Origin == handoff.Fill.Origin
            && acknowledgement.EventHash == Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
                handoff.Fill, ExecutionJsonContext.Default.TradeExecutedEvent))
            && acknowledgement.Components.SequenceEqual(records.Select(p => TradeFillConfirmedComponent.From(p.Record.Entry))
                .OrderBy(component => component.JournalId));
        var handoffState = snapshot.PublisherHolds?.Contains(id) == true ? "Publisher conflict"
            : handoff?.Stage == "Acknowledged" && !acknowledged ? "Unknown" : handoff?.Stage ?? "Unknown";
        var fullyBooked = handoff is null || !exactCosts || handoffState is "Publisher conflict" or "Unknown" ? null :
            handoffState != "Acknowledged" ? "0" : snapshot.PublisherHolds is null ? null : Text(quantity);
        return new(id, book.LedgerBookId, period.PeriodId, receipt.JournalId, postedFee?.Record.Entry.JournalEntryId,
            handoff is null ? null : order.OrderId, handoff is null ? null : order.AttemptId,
            handoffState, handoff?.LastAttempt, Text(quantity), fullyBooked,
            "USD", Text(commission), Text(posted), Text(commission - posted),
            exactCosts && handoff != null ? Text(signed - commission) : null, Text(signed - posted));

        bool ValidComponent(LedgerJournalEntryWrite write, string activity, decimal cash)
        {
            var entry = write.Entry;
            var m = entry.Metadata;
            var component = activity == "execution.trade-fill" ? "trade" : "commission";
            var scope = snapshot.Scope.PostingScope;
            return entry.JournalEntryId == TradeFillAccountingIdentity.Create(scope, id, component + ":journal")
                && write.SourceEventId == TradeFillAccountingIdentity.Create(scope, id, component + ":source")
                && write.CommandId == TradeFillAccountingIdentity.Create(scope, id, component + ":command")
                && write.CorrelationId == id && m.IdempotencyKey == $"execution:{scope}:{id:D}:{component}"
                && write.PostingCommand?.AutomationGrant is { } grant && grant.TenantId == tenant
                && grant == trade.PostingCommand?.AutomationGrant
                && write.PostingCommand.Evidence.Any(e => e.ContentHash == intent.FillHash[7..]
                    && e.Kind == Meridian.Contracts.Ledger.AccountingPostingEvidenceKindDto.Source)
                && (grant.CompanyId is null || grant.CompanyId == company) && grant.SourceMode == "Synthetic"
                && grant.LedgerBookId == book.LedgerBookId && grant.PeriodId == period.PeriodId
                && Guid.TryParse(grant.FinancialAccountId, out var owner) && owner == order.AccountId
                && write.AggregateId == snapshot.Scope.AggregateId && write.PeriodId == period.PeriodId
                && write.AccountingBasis == book.AccountingBasis && write.LedgerBookId == book.LedgerBookId
                && write.AccountingPolicyId == book.AccountingPolicyId && write.AccountingPolicyVersion == book.AccountingPolicyVersion
                && m.ActivityType == activity && m.FillId == id && m.SecurityId == intent.SecurityId
                && m.Symbol == order.Symbol && m.StrategyId == strategy && entry.Timestamp == report.Timestamp
                && m.EffectiveDate >= period.StartDate && m.EffectiveDate <= period.EndDate
                && LedgerRunAttribution.TryGetTrustedRunId(m, out var trusted) && trusted == run
                && m.Tags?.GetValueOrDefault("ledgerPosting.scope") == snapshot.Scope.PostingScope
                && (!m.Tags.TryGetValue("source.attemptId", out var retainedAttempt) || retainedAttempt == order.AttemptId)
                && (!m.Tags.TryGetValue("source.orderId", out var retainedOrder) || retainedOrder == order.OrderId)
                && (!m.Tags.TryGetValue("source.executionScope", out var retainedScope) || retainedScope == order.Scope)
                && (!m.Tags.TryGetValue("source.reportHash", out var retainedHash) || retainedHash == reportHash)
                && Guid.TryParse(m.FinancialAccountId, out var account) && account == owner
                && entry.Lines.All(l => Guid.TryParse(l.Account.FinancialAccountId, out var a) && a == owner
                    && l.Currency is { TransactionCurrency: "USD", FunctionalCurrency: "USD", FxRateToFunctional: 1m }
                    && l.Currency.TransactionDebit == l.Debit && l.Currency.TransactionCredit == l.Credit)
                && entry.Lines.Single(l => l.Account == LedgerAccounts.CashFor(m.FinancialAccountId)) is { } line
                && line.Debit - line.Credit == cash;
        }
    }

    private static bool EqualDecimal(string? text, decimal value) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed == value;

    private static string Text(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);
}
