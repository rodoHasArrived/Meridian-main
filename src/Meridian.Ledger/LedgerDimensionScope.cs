namespace Meridian.Ledger;

/// <summary>
/// Shared scope matching for journal replay, retained balance projections and financial reports.
/// </summary>
public static class LedgerDimensionScope
{
    public static bool Matches(LedgerLineDimensionSet? actual, LedgerLineDimensionSet? expected)
        => LedgerLineDimensionSetNormalizer.Matches(actual, expected);

    /// <summary>
    /// Whether an account belongs to the requested financial account. A missing or blank request
    /// asks for every account.
    /// </summary>
    public static bool MatchesFinancialAccount(LedgerAccount account, string? financialAccountId)
        => string.IsNullOrWhiteSpace(financialAccountId)
            || string.Equals(account.FinancialAccountId, financialAccountId.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a line is inside both the requested financial account and the requested dimensions.</summary>
    public static bool MatchesLine(LedgerEntry line, string? financialAccountId, LedgerLineDimensionSet? dimensions)
        => MatchesFinancialAccount(line.Account, financialAccountId) && Matches(line.Dimensions, dimensions);
}
