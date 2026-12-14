namespace Meridian.FinancialOperations.Reconciliation;

public sealed partial class StatementMatchingEngine
{
    /// <summary>
    /// Identity fields that every admissible pair of one matching stage shares. Text parts are
    /// trimmed and compared ordinal-ignore-case, exactly as the stage predicates compare them, so
    /// a pair the predicate accepts always lands in one partition. The partition only narrows
    /// which pairs are tested; the predicate still decides every match.
    /// </summary>
    private readonly record struct MatchPartition(string First, string Second, string Third, string Fourth, int Day);

    private sealed class MatchPartitionComparer : IEqualityComparer<MatchPartition>
    {
        public static readonly MatchPartitionComparer Instance = new();

        public bool Equals(MatchPartition x, MatchPartition y) =>
            x.Day == y.Day
            && string.Equals(x.First, y.First, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Second, y.Second, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Third, y.Third, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Fourth, y.Fourth, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(MatchPartition key) => HashCode.Combine(
            key.Day,
            StringComparer.OrdinalIgnoreCase.GetHashCode(key.First),
            StringComparer.OrdinalIgnoreCase.GetHashCode(key.Second),
            StringComparer.OrdinalIgnoreCase.GetHashCode(key.Third),
            StringComparer.OrdinalIgnoreCase.GetHashCode(key.Fourth));
    }

    /// <summary>
    /// Groups the still-unmatched items by partition. Each bucket keeps input order, so iterating
    /// a bucket visits its items in the same relative order as iterating the whole population.
    /// </summary>
    private static Dictionary<MatchPartition, List<T>> PartitionUnmatched<T>(
        IReadOnlyList<T> items,
        HashSet<string> matched,
        Func<T, MatchPartition> partition)
        where T : class, IStatementMatchItem
    {
        var index = new Dictionary<MatchPartition, List<T>>(MatchPartitionComparer.Instance);
        foreach (var item in items)
        {
            if (matched.Contains(item.MatchId))
                continue;

            var key = partition(item);
            if (!index.TryGetValue(key, out var bucket))
            {
                bucket = [];
                index.Add(key, bucket);
            }

            bucket.Add(item);
        }

        return index;
    }

    private static MatchPartition Partition(string first, string second, int day = 0) =>
        new(first.Trim(), second.Trim(), string.Empty, string.Empty, day);

    /// <summary>Implied by <see cref="SamePositionIdentity"/>: account, security and as-of date.</summary>
    private static MatchPartition PositionIdentityPartition(NormalizedStatementPosition position) =>
        Partition(position.Account, position.SecurityId, position.AsOfDate.DayNumber);

    private static MatchPartition PositionIdentityPartition(InternalPortfolioPosition position) =>
        Partition(position.Account, position.SecurityId, position.AsOfDate.DayNumber);

    /// <summary>Implied by <see cref="SameCashIdentity"/>: account, currency and as-of date.</summary>
    private static MatchPartition CashIdentityPartition(NormalizedStatementCashBalance cash) =>
        Partition(cash.Account, cash.Currency, cash.AsOfDate.DayNumber);

    private static MatchPartition CashIdentityPartition(InternalCashBalance cash) =>
        Partition(cash.Account, cash.Currency, cash.AsOfDate.DayNumber);

    /// <summary>
    /// Implied by <see cref="SameSplitIdentity"/> with or without a rule: account, instrument,
    /// currency, transaction type and trade date. A blank security or currency compares equal
    /// only to another blank one, so blanks share the empty part. Settlement date is left out
    /// because a configured rule may tolerate a settlement difference.
    /// </summary>
    private static MatchPartition SplitIdentityPartition(NormalizedStatementTransaction transaction) =>
        SplitIdentityPartition(transaction.Account, transaction.SecurityId, transaction.Currency, transaction.TransactionType, transaction.TradeDate);

    private static MatchPartition SplitIdentityPartition(InternalLedgerTransaction transaction) =>
        SplitIdentityPartition(transaction.Account, transaction.SecurityId, transaction.Currency, transaction.TransactionType, transaction.TradeDate);

    private static MatchPartition SplitIdentityPartition(
        string account, string? security, string? currency, string transactionType, DateOnly tradeDate) =>
        new(account.Trim(), OptionalPartitionText(security), OptionalPartitionText(currency), transactionType.Trim(), tradeDate.DayNumber);

    private static string OptionalPartitionText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
}
