namespace Meridian.Contracts.FundStructure;

/// <summary>
/// Names balances taken from an accepted institution statement. The institution reported them, so they
/// can never stand for Meridian's own books in a comparison with that institution.
/// </summary>
public static class StatementBalanceSource
{
    private const string Prefix = "statement:";

    public static string For(string connectorId) => Prefix + connectorId;

    /// <summary>Links accepted position lines to the import that also supplied the balance.</summary>
    public static string EvidenceFor(string? importId) => "statement-import:" + importId;

    public static bool IsStatement(string? source)
        => source?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;
}
