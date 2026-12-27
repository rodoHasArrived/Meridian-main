using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The strategy-run money of a cross-fund row as export columns. The row's own cash, exposure and shadow
/// NAV cover fund accounts only, so an export without these columns would lose the runs. They come last,
/// after the columns a consumer already reads.
/// </summary>
internal static class CrossFundStrategyRunColumns
{
    public static readonly StructuredReportingExportColumnDto[] All =
    [
        new("strategyRunCash", "decimal", "Cash the strategy runs report. Never part of totalCash; empty without run balances."),
        new("strategyRunGrossExposure", "decimal", "Gross exposure of the strategy runs. Never part of grossExposure."),
        new("strategyRunNetExposure", "decimal", "Net exposure of the strategy runs. Never part of netExposure."),
        new("strategyRunLongMarketValue", "decimal", "Long market value of the strategy runs."),
        new("strategyRunShortMarketValue", "decimal", "Short market value of the strategy runs."),
        new("strategyRunTotalPnl", "decimal", "Realized plus unrealized P&L of the strategy runs. The same money as totalPnl."),
        new("strategyRunShadowNav", "decimal", "Shadow NAV of the strategy runs. Never part of shadowNav.")
    ];

    /// <summary>The values for <see cref="All"/>; empty, never zero, when the row has no run balances.</summary>
    public static (string Key, string? Value)[] ValuesOf(CrossFundReportingConsolidationDto row)
    {
        var runs = row.StrategyRuns;
        return
        [
            ("strategyRunCash", Amount(runs?.Cash)),
            ("strategyRunGrossExposure", Amount(runs?.GrossExposure)),
            ("strategyRunNetExposure", Amount(runs?.NetExposure)),
            ("strategyRunLongMarketValue", Amount(runs?.LongMarketValue)),
            ("strategyRunShortMarketValue", Amount(runs?.ShortMarketValue)),
            ("strategyRunTotalPnl", Amount(runs?.TotalPnl)),
            ("strategyRunShadowNav", Amount(runs?.ShadowNav))
        ];
    }

    private static string Amount(decimal? value)
        => value?.ToString("0.#############################", CultureInfo.InvariantCulture) ?? string.Empty;
}
