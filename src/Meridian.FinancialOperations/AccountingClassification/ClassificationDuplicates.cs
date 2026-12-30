using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed record StatementEventRevision(string EconomicId, string RevisionId)
{
    internal static StatementEventRevision Of(AcceptedFinancialTransaction source) => new(source.EconomicId, source.RevisionId);
}

/// <summary>An operator's decision that activity matching these exact revisions really occurred separately.</summary>
public sealed record SeparateActivity(Guid PeriodId, AcceptedFinancialTransaction Source, IReadOnlyList<StatementEventRevision> Others);

/// <summary>
/// Finds accepted activity that another import may have delivered under a different transaction ID.
/// Rows of one import are never compared: the import workflow has already reviewed them against each
/// other. A match only asks for a decision. It never removes or merges activity.
/// </summary>
internal sealed class ClassificationDuplicates
{
    private readonly ILookup<(decimal Amount, string Currency, DateOnly Date), AcceptedFinancialTransaction> _candidates;
    private readonly HashSet<(StatementEventRevision, StatementEventRevision)> _separate;

    internal ClassificationDuplicates(ClassificationPopulation population)
    {
        // One provider can report the trade date where another reports settlement.
        _candidates = population.Transactions.Where(t => t.Record.CashAmount != 0 && !string.IsNullOrWhiteSpace(t.Record.Currency))
            .SelectMany(t => Dates(t).Select(date => (Key: Key(t, date), Transaction: t)))
            .ToLookup(x => x.Key, x => x.Transaction);
        _separate = population.History.Changes.Select(c => c.Separate).OfType<SeparateActivity>()
            .Where(s => s.PeriodId == population.Period.PeriodId)
            .SelectMany(s => s.Others.Select(o => Pair(StatementEventRevision.Of(s.Source), o))).ToHashSet();
    }

    internal IEnumerable<AcceptedFinancialTransaction> Matches(AcceptedFinancialTransaction source)
    {
        if (source.Record.CashAmount == 0 || string.IsNullOrWhiteSpace(source.Record.Currency))
            return [];
        return Dates(source).SelectMany(date => _candidates[Key(source, date)]).Distinct()
            .Where(other => other.EconomicId != source.EconomicId && other.RunId != source.RunId &&
                (other.Record.TradeDate == source.Record.TradeDate || other.Record.TradeDate == source.Record.SettlementDate ||
                    other.Record.SettlementDate == source.Record.TradeDate) &&
                // The declaration and the receipt of one dividend are different events.
                other.Record.IsDividendDeclaration == source.Record.IsDividendDeclaration && SameInstrument(source, other) &&
                !_separate.Contains(Pair(StatementEventRevision.Of(source), StatementEventRevision.Of(other))));
    }

    /// <summary>Identifies the exact set an operator reviewed. A later delivery changes it.</summary>
    internal static string? Fingerprint(IReadOnlyList<AcceptedFinancialTransaction> matches) => matches.Count == 0 ? null :
        Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
            matches.OrderBy(m => m.EconomicId, StringComparer.Ordinal).Select(StatementEventSelection.Of)));

    private static bool SameInstrument(AcceptedFinancialTransaction left, AcceptedFinancialTransaction right)
    {
        // An instrument missing on one side is not evidence of a different one.
        if (left.Record.SecurityId is { } first && right.Record.SecurityId is { } second)
            return first == second;
        return string.IsNullOrWhiteSpace(left.Record.Symbol) || string.IsNullOrWhiteSpace(right.Record.Symbol) ||
            string.Equals(left.Record.Symbol.Trim(), right.Record.Symbol.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<DateOnly> Dates(AcceptedFinancialTransaction source) =>
        source.Record.SettlementDate is { } settled && settled != source.Record.TradeDate
            ? [source.Record.TradeDate, settled] : [source.Record.TradeDate];

    private static (decimal, string, DateOnly) Key(AcceptedFinancialTransaction source, DateOnly date) =>
        (StatementTradeLedger.IsTrade(source) && StatementTradeCash.Read(source.Record) is { } cash
            ? source.Record.Quantity > 0m ? -cash.Net : cash.Net
            : source.Record.CashAmount, source.Record.Currency!.Trim().ToUpperInvariant(), date);

    private static (StatementEventRevision, StatementEventRevision) Pair(StatementEventRevision left, StatementEventRevision right) =>
        string.CompareOrdinal(left.EconomicId, right.EconomicId) < 0 ? (left, right) : (right, left);
}
