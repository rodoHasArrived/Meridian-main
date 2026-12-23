namespace Meridian.Contracts.Workstation;

/// <summary>Stable tokens carried by <see cref="RiskHeadroomLimitDto"/>.</summary>
public static class RiskHeadroomTokens
{
    /// <summary>Used, limit and remaining were all read from live state.</summary>
    public const string Measured = "measured";

    /// <summary>No limit is set, so the rule constrains nothing and there is no room to report.</summary>
    public const string NotConfigured = "not-configured";

    /// <summary>The limit applies to each order on its own; nothing accumulates against it.</summary>
    public const string PerOrder = "per-order";

    /// <summary>A limit is set but the current usage could not be read. Never reported as zero usage.</summary>
    public const string Unavailable = "unavailable";

    public const string UnitMoney = "money";
    public const string UnitPercent = "percent";
    public const string UnitQuantity = "quantity";
    public const string UnitOrdersPerMinute = "orders-per-minute";
}

/// <summary>
/// How much of each configured risk limit is used and how much room is left, nearest limit first.
/// Read-only: the pre-trade rules enforce the limits and this board changes none of them.
/// </summary>
/// <param name="AsOf">When the board was measured.</param>
/// <param name="Currency">Currency of the money figures, or null when the book does not state one.</param>
/// <param name="SymbolsHidden">
/// True when the caller's access is limited to part of the book. Each symbol-level rule then reports only its
/// tightest reading, without naming the symbol.
/// </param>
/// <param name="Limits">Measured limits first, highest utilization first; then the limits with no usage figure.</param>
/// <param name="OmittedSymbolRows">Symbol rows further from their limit that were left out of <paramref name="Limits"/>.</param>
/// <param name="Notices">Rules that are currently constraining orders, whatever their measured room.</param>
public sealed record RiskHeadroomBoardDto(
    DateTimeOffset AsOf,
    string? Currency,
    bool SymbolsHidden,
    IReadOnlyList<RiskHeadroomLimitDto> Limits,
    int OmittedSymbolRows,
    IReadOnlyList<RiskHeadroomNoticeDto> Notices);

/// <summary>One limit, or one symbol's reading against a symbol-level limit.</summary>
/// <param name="RuleName">Risk rule that enforces the limit.</param>
/// <param name="Measure">What is measured, in words.</param>
/// <param name="Subject">Symbol the reading is for; null for a book-wide limit or a hidden symbol.</param>
/// <param name="Status">One of the status tokens in <see cref="RiskHeadroomTokens"/>.</param>
/// <param name="Unit">Unit of the used, limit and remaining figures.</param>
/// <param name="LimitValue">Configured limit, or null when none is set.</param>
/// <param name="UsedValue">Current usage, or null when it is not measured.</param>
/// <param name="RemainingValue">Limit minus usage. Negative when the limit is exceeded.</param>
/// <param name="UtilizationPercent">Usage as a percentage of the limit.</param>
/// <param name="RemainingMoney">The remaining room as money, for a limit expressed as a percentage.</param>
/// <param name="IsAtLimit">True when the enforcing rule already treats this reading as a breach.</param>
/// <param name="Severity">What the rule does when the limit is broken.</param>
/// <param name="Note">Explains a missing or unusual reading.</param>
public sealed record RiskHeadroomLimitDto(
    string RuleName,
    string Measure,
    string? Subject,
    string Status,
    string Unit,
    decimal? LimitValue,
    decimal? UsedValue,
    decimal? RemainingValue,
    decimal? UtilizationPercent,
    decimal? RemainingMoney,
    bool IsAtLimit,
    string? Severity,
    string? Note);

/// <summary>A rule that is currently constraining orders, with the reason it gives.</summary>
public sealed record RiskHeadroomNoticeDto(string RuleName, string Summary);
