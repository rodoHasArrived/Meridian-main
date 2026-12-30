namespace Meridian.Contracts.FundStructure;

/// <summary>
/// Names balances an operator accepted from a read-only connection. The institution reported them, so they
/// never stand for Meridian's own books, and they carry no cash activity, so they are not a full sync either.
/// The external reference of such a balance is the checksum of the retained observation it came from.
/// </summary>
public static class ObservedBalanceSource
{
    private const string Prefix = "read-only:";

    public static string For(string providerId) => Prefix + providerId;

    public static bool IsObserved(string? source)
        => source?.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;
}
