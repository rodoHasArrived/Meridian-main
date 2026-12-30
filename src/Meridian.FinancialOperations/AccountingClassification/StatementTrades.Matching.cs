using System.Globalization;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed partial class StatementTradeLedger
{
    // A verified copy cannot compete with the retained row for the same order.
    // Rows with their own journal have already been removed by the caller.
    private static AcceptedFinancialTransaction[] WithoutApprovedCopies(ClassificationPopulation population, AcceptedFinancialTransaction[] trades)
    {
        var reviews = population.History.Changes.Where(c => c.Review?.PeriodId == population.Period.PeriodId)
            .ToLookup(c => c.Review!.Source.EconomicId);
        if (reviews.Count == 0)
            return trades;
        var claimed = population.History.Changes.Select(c => c.Claim?.Source.EconomicId).OfType<string>().ToHashSet();
        bool ApprovedCopy(AcceptedFinancialTransaction source)
        {
            var changes = reviews[source.EconomicId];
            var last = changes.LastOrDefault();
            return !claimed.Contains(source.EconomicId) && last?.Review is { CounterpartyEconomicId: { } id } review &&
                TransactionClassifier.SameRevision(review.Source, source) && review.PolicyId == population.Book.AccountingPolicyId &&
                ClassificationDisposition.Approved(source, changes, last, review) &&
                population.Transactions.Any(t => t.EconomicId == id && t.RevisionId == review.CounterpartyRevisionId && CanRepeat(source, t));
        }
        return [.. trades.Where(t => !ApprovedCopy(t))];
    }

    // Historical recognition matters even when the current statement was already
    // posted. A corrected security must not evade the custodian transaction ID.
    private void CheckPostedTrades(LedgerJournalEntryRecord[] orders)
    {
        if (_posted.Count == 0)
            return;
        var identities = orders.SelectMany(o => SecurityTradeIdentity.OrderReferences(o.Entry.Metadata))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var securities = orders.Select(o => o.Entry.Metadata.SecurityId).OfType<Guid>().ToHashSet();
        var tickersWithoutIds = orders.Where(o => o.Entry.Metadata.SecurityId is null)
            .Select(o => o.Entry.Metadata.Symbol?.Trim()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var statements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in _posted)
        {
            foreach (var journal in group)
            {
                if (_corrected.Contains(journal.Entry.JournalEntryId))
                    continue;
                var meta = journal.Entry.Metadata;
                var external = Tag(journal, "externalTransactionId")?.Trim();
                if (meta.SecurityId is { } security && securities.Contains(security) ||
                    meta.Symbol?.Trim() is { Length: > 0 } name && tickersWithoutIds.Contains(name) ||
                    external is { Length: > 0 } && identities.Contains(external))
                    _issues[group.Key] = "Reconcile the statement and order journals. Both record this security or broker transaction.";
                if (external is not { Length: > 0 })
                    continue;
                if (statements.TryGetValue(external, out var other) && other != group.Key)
                    _issues[other] = _issues[group.Key] = "More than one statement trade records this broker transaction.";
                statements[external] = group.Key;
            }
        }
    }

    private void MatchOrders(AcceptedFinancialTransaction[] trades, Fill[] fills, string currency)
    {
        if (fills.Length == 0)
            return;
        // A ticker by itself is usable only if it has at most one security on that day.
        // Never collapse two explicit security identities to a shared symbol.
        static string Symbol(string? text) => text?.Trim().ToUpperInvariant() ?? string.Empty;
        var identities = trades.Select(t => (Date: t.Record.TradeDate, Name: Symbol(t.Record.Symbol), Id: t.Record.SecurityId))
            .Concat(fills.Select(f => (f.Date, Symbol(f.Record.Entry.Metadata.Symbol), f.Record.Entry.Metadata.SecurityId)))
            .Where(x => x.Item3.HasValue && x.Item2.Length != 0)
            .GroupBy(x => (x.Item1, x.Item2)).ToDictionary(g => g.Key, g => g.Select(x => x.Item3!.Value).Distinct().ToArray());
        string Security(Guid? known, string? name, DateOnly date)
        {
            if (known.HasValue)
                return known.Value.ToString("N");
            var symbol = Symbol(name);
            return identities.GetValueOrDefault((date, symbol)) switch
            {
                null => symbol,
                [var id] => id.ToString("N"),
                _ => string.Empty
            };
        }

        var observations = trades.Select(t =>
        {
            var row = t.Record;
            return new TradeObservation(t.EconomicId, row.ExternalTransactionId!, row.OrderId!,
                Security(row.SecurityId, row.Symbol, row.TradeDate), row.Currency!, row.TradeDate,
                row.Quantity, row.Price, Math.Abs(row.FeesCommission ?? 0m));
        }).ToArray();
        var ids = observations.Select(o => o.ProviderId?.Trim()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var executions = fills.Select(f =>
        {
            var metadata = f.Record.Entry.Metadata;
            var fill = metadata.FillId?.ToString("D");
            var provider = f.BrokerActivityId ?? (fill is not null && ids.Contains(fill) ? fill : null);
            return new TradeObservation(f.Record.Entry.JournalEntryId.ToString("D"), provider!, Tag(f.Record, "source.orderId")!,
                Security(metadata.SecurityId, metadata.Symbol, f.Date), currency, f.Date, f.SignedQuantity, f.Price, f.Commission);
        }).ToArray();
        var decisions = StatementTradeRules.Match(observations, executions);
        for (var i = 0; i < trades.Length; i++)
        {
            var trade = trades[i];
            var decision = decisions[i];
            if (decision.Disputed)
                _issues[trade.EconomicId] = "The broker fills do not identify one exact trade. Check the IDs, dates, security, side, quantity and price.";
            if (decision.Receipts.Length == 0)
                continue;
            _orders[trade.EconomicId] = [.. decision.Receipts.Select(index => fills[index])];
            if (IsReversal(trade) || !Supported(trade.Record) || StatementTradeCash.Read(trade.Record) is null)
                _issues[trade.EconomicId] = "The order resembles this trade, but its type, signed cash or charges need review.";
            else if (decision.FeeDifference is { } difference && difference != 0m)
            {
                var fees = Math.Abs(trade.Record.FeesCommission ?? 0m);
                _issues[trade.EconomicId] = string.Create(CultureInfo.InvariantCulture,
                    $"The statement shows fees of {fees:0.##########} and the order {fees - difference:0.##########}. Review the difference.");
            }
            else if (!decision.FeeDifference.HasValue && trade.Record.FeesCommission is not (null or 0m))
                _issues[trade.EconomicId] = "Verify the order charges against the statement before completing the trade.";
        }
    }
}
