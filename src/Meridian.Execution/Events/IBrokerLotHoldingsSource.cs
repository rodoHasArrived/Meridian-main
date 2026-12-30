namespace Meridian.Execution.Events;

/// <summary>Reads what the retained broker lots say an account held, for comparison with the broker.</summary>
public interface IBrokerLotHoldingsSource
{
    /// <summary>
    /// When the account's opening lots were declared, or null when this source does not keep lots for
    /// the account in that ledger book. Broker activity up to this instant is part of the opening.
    /// </summary>
    Task<DateTimeOffset?> DeclaredAsOfAsync(Guid ledgerBookId, string financialAccountId, CancellationToken ct = default);

    /// <summary>
    /// The lots left after every fill given lots by <paramref name="asOf"/>. A holding that cannot be
    /// stated is named in <see cref="BrokerLotHoldings.Failures"/>, never left out or shown as zero.
    /// </summary>
    Task<BrokerLotHoldings> ReadHoldingsAsync(string financialAccountId, DateTimeOffset asOf, CancellationToken ct = default);
}

/// <param name="CostBasis">Total remaining cost of the shares, under FIFO relief.</param>
public sealed record BrokerLotHolding(Guid SecurityId, decimal Quantity, decimal CostBasis);

public sealed record BrokerLotHoldings(IReadOnlyList<BrokerLotHolding> Holdings, IReadOnlyList<string> Failures)
{
    /// <summary>
    /// Securities whose only broker evidence is a copy of this ledger's own posted opening.
    /// A resolved fill or an independently supplied declaration ends that equivalence.
    /// </summary>
    public IReadOnlySet<Guid> LedgerOpeningOnly { get; init; } = new HashSet<Guid>();

    /// <summary>Includes securities fully sold by a resolved fill, even before its journal arrives.</summary>
    public IReadOnlySet<Guid> ResolvedSecurities { get; init; } = new HashSet<Guid>();
}
