using Meridian.Contracts.FundStructure;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>
/// Tells the date a balance belongs to from the date it is filed on. A bank balance can be filed later
/// than the bank dated it, so that a newer read stays the latest one. Readers that need the latest
/// balance use the filed date; readers that compare a balance with another record of one day use these.
/// </summary>
public static class AccountBalanceDating
{
    /// <summary>The UTC date of the bank's own time, or the filed date when the bank gave none.</summary>
    public static DateOnly BalanceDate(AccountBalanceSnapshotDto snapshot) =>
        snapshot.ProviderBalanceAt is { } balanceAt ? DateOnly.FromDateTime(balanceAt.UtcDateTime) : snapshot.AsOfDate;

    /// <summary>False for a balance the bank dated on another day than the one it is filed on.</summary>
    public static bool IsBalanceOfFiledDate(AccountBalanceSnapshotDto snapshot) =>
        BalanceDate(snapshot) == snapshot.AsOfDate;
}
