namespace Meridian.Contracts.FundStructure;

/// <summary>
/// Names balances taken from an accepted institution statement. The institution reported them, so they
/// can never stand for Meridian's own books in a comparison with that institution.
/// </summary>
public static class StatementBalanceSource
{
    private const string Prefix = "statement:";

    public static string For(string connectorId) => Prefix + connectorId;

    public static bool IsStatement(string? source)
        => source?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;
}
