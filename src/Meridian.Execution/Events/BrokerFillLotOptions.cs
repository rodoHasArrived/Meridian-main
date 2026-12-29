namespace Meridian.Execution.Events;

/// <summary>
/// What each broker account held before Meridian started keeping its lots. Broker fills post to the
/// ledger only for accounts declared here or opened in the ledger, because a sale's cost basis cannot be known otherwise.
/// </summary>
public sealed class BrokerFillLotOptions
{
    public List<BrokerAccountOpeningLots> Accounts { get; set; } = [];

    internal IReadOnlyDictionary<string, BrokerAccountOpeningLots> Validate()
    {
        var accounts = new Dictionary<string, BrokerAccountOpeningLots>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in Accounts)
        {
            if (string.IsNullOrWhiteSpace(account.FinancialAccountId))
                throw new InvalidOperationException("A broker lot declaration requires FinancialAccountId.");
            var id = account.FinancialAccountId.Trim();
            if (account.AsOf == default)
                throw new InvalidOperationException($"Broker lot declaration for account '{id}' requires AsOf.");
            foreach (var lot in account.Lots)
            {
                if (lot.SecurityId == Guid.Empty || string.IsNullOrWhiteSpace(lot.Symbol) || lot.Quantity <= 0m || lot.CostBasis < 0m
                    || decimal.Round(lot.CostBasis, BrokerFillLotBook.LedgerScale) != lot.CostBasis
                    || lot.AcquiredAt == default || lot.AcquiredAt > account.AsOf)
                {
                    throw new InvalidOperationException(
                        $"Broker lot declaration for account '{id}' has an invalid lot for '{lot.Symbol}': it needs a symbol, " +
                        "a positive quantity, a non-negative total cost of at most ten decimals, and AcquiredAt no later than AsOf.");
                }
            }

            if (!accounts.TryAdd(id, account))
                throw new InvalidOperationException($"Account '{id}' has more than one broker lot declaration.");
        }

        return accounts;
    }
}

/// <summary>
/// The complete long equity holdings of one account at one instant. A symbol that is not listed is
/// declared flat. Fills at or before <see cref="AsOf"/> are treated as already included.
/// </summary>
public sealed class BrokerAccountOpeningLots
{
    /// <summary>Meridian fund account that placed the orders, as carried by the fill.</summary>
    public string FinancialAccountId { get; set; } = string.Empty;

    public DateTimeOffset AsOf { get; set; }

    public List<BrokerOpeningLot> Lots { get; set; } = [];
}

/// <summary>One lot held at the declaration instant, in shares as they stood then.</summary>
public sealed class BrokerOpeningLot
{
    public string Symbol { get; set; } = string.Empty;

    /// <summary>The security itself, when it is known. The ticker is then only a label.</summary>
    public Guid? SecurityId { get; set; }

    public DateTimeOffset AcquiredAt { get; set; }

    public decimal Quantity { get; set; }

    /// <summary>Total cost of the lot, not cost per share.</summary>
    public decimal CostBasis { get; set; }
}
