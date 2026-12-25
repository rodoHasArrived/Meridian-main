using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Models;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Services;

namespace Meridian.Strategies.Services;

/// <summary>
/// Aggregated (netted) position across multiple strategy runs.
/// </summary>
/// <param name="Symbol">Ticker symbol.</param>
/// <param name="TotalQuantity">Net signed quantity (long positive, short negative).</param>
/// <param name="LongQuantity">Sum of all long lots.</param>
/// <param name="ShortQuantity">Sum of all short lots (absolute value).</param>
/// <param name="WeightedAverageCost">Weighted average cost basis across all contributing runs.</param>
/// <param name="TotalUnrealisedPnl">Aggregate unrealised P&amp;L.</param>
/// <param name="Contributions">Per-run breakdown.</param>
public sealed record AggregatedPosition(
    string Symbol,
    decimal TotalQuantity,
    decimal LongQuantity,
    decimal ShortQuantity,
    decimal WeightedAverageCost,
    decimal TotalUnrealisedPnl,
    IReadOnlyList<RunPositionContribution> Contributions) : IExposurePosition
{
    /// <summary>The pre-trade exposure snapshot reads the same contributions.</summary>
    IReadOnlyList<IExposurePositionContribution> IExposurePosition.Contributions => Contributions;
}

/// <summary>Contribution of one strategy run to an aggregated position.</summary>
/// <param name="RunId">Strategy run identifier.</param>
/// <param name="AccountId">Account within that run.</param>
/// <param name="Quantity">Signed quantity from this run/account.</param>
/// <param name="CostBasis">Average cost basis in this run/account.</param>
/// <param name="UnrealisedPnl">Unrealised P&amp;L in this run/account.</param>
/// <param name="ContractMultiplier">
/// Notional one unit of <paramref name="Quantity"/> represents: 1 for outright instruments,
/// 100 for standard equity option contracts. Exposure that ignores it under-measures an
/// option position by the multiplier.
/// </param>
/// <param name="MarkQuotation">
/// How live quotes for the symbol relate to <paramref name="CostBasis"/>, which is money per unit
/// of quantity. A face-value bond is quoted as a percentage of par, so a valuation that multiplies
/// a live quote by quantity without converting it overstates the position a hundredfold.
/// </param>
public sealed record RunPositionContribution(
    string RunId,
    string AccountId,
    decimal Quantity,
    decimal CostBasis,
    decimal UnrealisedPnl,
    decimal ContractMultiplier = 1m,
    Meridian.Execution.Sdk.PositionPriceQuotation MarkQuotation = Meridian.Execution.Sdk.PositionPriceQuotation.PerUnit)
    : IExposurePositionContribution
{
    /// <summary>Currency of the retained cost basis, when the source supplies it.</summary>
    [JsonIgnore]
    public string? CostBasisCurrency { get; init; }
}

/// <summary>Cross-strategy gross/net exposure summary.</summary>
/// <param name="GrossExposure">Legacy gross at cost, without a guarantee of comparable currencies.</param>
/// <param name="NetExposure">Legacy long less short at cost, without a guarantee of comparable currencies.</param>
/// <param name="Top5Concentrations">Symbols ranked by gross at cost. Only comparable with complete cost evidence.</param>
/// <param name="AsOf">Calculation time, independent of market price observation times.</param>
public sealed record CrossStrategyExposureReport(
    decimal GrossExposure,
    decimal NetExposure,
    IReadOnlyList<string> Top5Concentrations,
    DateTimeOffset AsOf)
{
    /// <summary>Absolute contribution costs, including contract multipliers, in a single known currency.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkstationFinancialValueDto? GrossCostExposure { get; init; }

    /// <summary>Long less short contribution costs on the same basis as <see cref="GrossCostExposure"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkstationFinancialValueDto? NetCostExposure { get; init; }

    /// <summary>Optional authorized rows from the same read used for the calculation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AggregatedPosition>? Positions { get; init; }

    /// <summary>
    /// ADR-033 issuer-level concentration, when the host composes the entity master and a canonical
    /// security resolver; null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.EntityMaster.IssuerConcentrationReport? IssuerConcentration { get; init; }
}

/// <summary>Net position for a single symbol across all active runs.</summary>
/// <param name="Symbol">Ticker symbol.</param>
/// <param name="NetQuantity">Signed net quantity.</param>
/// <param name="GrossQuantity">Sum of absolute quantities across all runs.</param>
public sealed record NetSymbolPosition(
    string Symbol,
    decimal NetQuantity,
    decimal GrossQuantity);

/// <summary>
/// Aggregates position data across all currently running strategies registered in
/// <see cref="PortfolioRegistry"/>.
/// </summary>
public interface IAggregatePortfolioService
{
    /// <summary>
    /// Returns netted positions across all active strategy runs,
    /// or only the runs specified in <paramref name="runIds"/> when non-null.
    /// </summary>
    IReadOnlyList<AggregatedPosition> GetAggregatedPositions(IReadOnlyList<string>? runIds = null);

    /// <summary>
    /// Returns gross/net exposure across all active strategies.
    /// </summary>
    [Obsolete("Use the account-authorized GET /api/portfolio/exposure route for portfolio exposure.")]
    CrossStrategyExposureReport GetCrossStrategyExposure();

    /// <summary>
    /// Returns the net and gross position for a single <paramref name="symbol"/> across all
    /// active strategies.
    /// </summary>
    [Obsolete("Use the account-authorized GET /api/portfolio/symbols/{symbol}/exposure route for per-symbol exposure.")]
    NetSymbolPosition GetNetPositionForSymbol(string symbol);
}
