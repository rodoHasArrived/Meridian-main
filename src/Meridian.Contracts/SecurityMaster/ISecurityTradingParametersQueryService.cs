namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Reads the execution and simulation parameters for an already resolved security.
/// </summary>
public interface ISecurityTradingParametersQueryService
{
    /// <summary>
    /// Returns the trading parameters (lot size, tick size, etc.) for a security as of the
    /// specified point in time. Both valid time and stored recording time must be at or
    /// before the cutoff. Returns null without eligible history. Stored timestamps do
    /// not prove transaction visibility.
    /// </summary>
    Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default);

    /// <summary>Live execution may also use projection-only securities.</summary>
    Task<TradingParametersDto?> GetCurrentTradingParametersAsync(Guid securityId, CancellationToken ct = default)
        => GetTradingParametersAsync(securityId, DateTimeOffset.UtcNow, ct);
}

/// <summary>Optional replay capability. Each row governs from its AsOf instant (inclusive)
/// until the next row. Rows are ordered by increasing instant, including withdrawals of a tick.
/// No row before the first assertion means no known grid.</summary>
public interface ISecurityTradingParameterHistory
{
    Task<IReadOnlyList<TradingParametersDto>> GetTradingParameterHistoryAsync(
        Guid securityId, DateTimeOffset through, CancellationToken ct = default);
}
