using Meridian.Execution.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>One labelled figure in the paper-session transaction-cost view.</summary>
public sealed record PaperSessionTcaValueRow(string Label, string Value, string? Detail)
{
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
}

/// <summary>One symbol row of the paper-session transaction-cost view.</summary>
public sealed record PaperSessionTcaSymbolRow(
    string Symbol,
    string Fills,
    string BuyNotional,
    string SellNotional,
    string AvgBuyPrice,
    string AvgSellPrice,
    string Commission,
    string Rate);

/// <summary>One commission outlier fill of the paper-session transaction-cost view.</summary>
public sealed record PaperSessionTcaOutlierRow(
    string OrderId,
    string Symbol,
    string Notional,
    string Commission,
    string Rate,
    string FilledAtLabel)
{
    public string Text => $"{Symbol} · order {OrderId} · {Rate} · commission {Commission} on {Notional} · {FilledAtLabel}";
}

/// <summary>Display-ready transaction-cost analysis for one paper session.</summary>
public sealed record PaperSessionTcaView(
    string SessionId,
    bool IsEmpty,
    string EmptyText,
    bool IsCoverageWarning,
    string CoverageTitle,
    string CoverageDetail,
    IReadOnlyList<PaperSessionTcaValueRow> CostRows,
    IReadOnlyList<PaperSessionTcaValueRow> QualityRows,
    IReadOnlyList<PaperSessionTcaSymbolRow> SymbolRows,
    IReadOnlyList<PaperSessionTcaOutlierRow> OutlierRows,
    string OutlierText,
    string ProvenanceText,
    string ScopeText);

/// <summary>
/// Builds the desktop transaction-cost view from the server-computed <see cref="SessionTcaReport"/>
/// (<c>GET /api/execution/sessions/{sessionId}/tca</c>). It mirrors the browser's
/// <c>trading-screen.paper-session-tca.view-model.ts</c>: commission evidence is kept apart from
/// notional, so a fill without a commission amount lowers coverage and is never shown as free, and
/// the headline rate is the rate over fills that reported a commission. Pure .NET; no WPF types.
/// </summary>
public static class PaperSessionTcaPresentationBuilder
{
    public const string NoCommissionEvidence = "No commission reported";
    public const string NoFills = "No fills";
    public const string NoLimitPricedFills = "No limit-priced fills";
    public const string NoOrderTiming = "No order timing retained";

    public const string EmptyText =
        "This session has no usable fills yet, so there are no transaction costs to analyse.";

    public const string MissingText =
        "This session is not available to you or no longer exists, so its costs cannot be analysed.";

    public const string ScopeText =
        "Amounts are in the paper account's currency, which the report does not name. Notional is quantity × price × contract multiplier (clean principal for percentage-of-par quotes). "
        + "This analysis covers commissions and limit prices only; it has no arrival-price, VWAP or market-impact benchmark. Paper fills are simulated.";

    private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;

    public static PaperSessionTcaView Build(SessionTcaReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var costs = report.CostSummary;
        var quality = report.ExecutionQuality ?? SessionTcaExecutionQuality.Empty;
        var coverage = costs.CommissionCoverage ?? new SessionCommissionCoverage(0, 0m, 0m);
        var totalFills = costs.TotalFills;
        var uncovered = Math.Max(0, totalFills - coverage.ReportedFills);

        var isCoverageWarning = false;
        var coverageTitle = "Every fill reported a commission";
        var coverageDetail = $"{CountOfTotal(coverage.ReportedFills, totalFills, "fill")} carried a commission amount, including zero.";
        if (coverage.ReportedFills == 0)
        {
            isCoverageWarning = true;
            coverageTitle = "No commission evidence";
            coverageDetail = $"None of the {Pluralize(totalFills, "fill")} carried a commission amount. Costs are unknown, not zero.";
        }
        else if (uncovered > 0)
        {
            isCoverageWarning = true;
            coverageTitle = "Commission coverage is partial";
            coverageDetail = $"{Pluralize(uncovered, "fill")} of {Count(totalFills)} carried no commission amount. "
                + $"The rate over all fills ({Decimal2(costs.CommissionRateBps)} bps) understates cost; use the rate over reported fills.";
        }

        PaperSessionTcaValueRow[] costRows =
        [
            new("Commission rate (reported fills)",
                Bps(coverage.ReportedRateBps),
                coverage.ReportedFills > 0 ? $"Over {Amount(coverage.ReportedNotional)} of notional" : null),
            new("Total commissions", Amount(costs.TotalCommissions), null),
            new("Total notional",
                Amount(costs.TotalNotional),
                $"Buy {Amount(costs.TotalBuyNotional)} · Sell {Amount(costs.TotalSellNotional)}"),
            new("Fills",
                Count(totalFills),
                $"{Count(costs.BuyFills)} buy · {Count(costs.SellFills)} sell")
        ];

        PaperSessionTcaValueRow[] qualityRows =
        [
            new("Limit-price improvement",
                quality.BenchmarkedFillCount > 0 ? $"{Decimal2(quality.AvgLimitPriceImprovementBps, signed: true)} bps" : NoLimitPricedFills,
                quality.BenchmarkedFillCount > 0
                    ? $"Notional-weighted over {CountOfTotal(quality.BenchmarkedFillCount, totalFills, "fill")} from {Pluralize(quality.OrdersWithLimitPrice, "limit order")}; positive is better than the limit"
                    : "Market orders have no limit to compare against"),
            new("Median time to fill",
                quality.TimedFillCount > 0
                    ? $"{quality.MedianTimeToFillSeconds.ToString("#,0.###", Invariant)} s"
                    : NoOrderTiming,
                quality.TimedFillCount > 0
                    ? $"From order creation, over {CountOfTotal(quality.TimedFillCount, totalFills, "fill")}"
                    : null)
        ];

        var symbolRows = (report.SymbolSummaries ?? []).Select(row =>
        {
            var rowCoverage = row.CommissionCoverage ?? new SessionCommissionCoverage(0, 0m, 0m);
            var rate = rowCoverage.ReportedFills < row.TotalFills && rowCoverage.ReportedFills > 0
                ? $"{Bps(rowCoverage.ReportedRateBps)} ({CountOfTotal(rowCoverage.ReportedFills, row.TotalFills, "fill")})"
                : Bps(rowCoverage.ReportedRateBps);
            return new PaperSessionTcaSymbolRow(
                row.Symbol,
                Count(row.TotalFills),
                Amount(row.TotalBuyNotional),
                Amount(row.TotalSellNotional),
                Price(row.AvgBuyPrice, row.TotalBuyNotional > 0m),
                Price(row.AvgSellPrice, row.TotalSellNotional > 0m),
                rowCoverage.ReportedFills > 0 ? Amount(row.TotalCommission) : NoCommissionEvidence,
                rate);
        }).ToArray();

        var outlierRows = (report.Outliers ?? []).Select(row => new PaperSessionTcaOutlierRow(
            row.OrderId,
            row.Symbol,
            Amount(row.Notional),
            Amount(row.Commission),
            Bps(row.CommissionRateBps),
            Meridian.Ui.Services.FormatHelpers.FormatDisplayTimestamp(row.FilledAt))).ToArray();

        return new PaperSessionTcaView(
            report.SessionId,
            totalFills == 0,
            EmptyText,
            isCoverageWarning,
            coverageTitle,
            coverageDetail,
            costRows,
            qualityRows,
            symbolRows,
            outlierRows,
            outlierRows.Length > 0
                ? $"{Pluralize(outlierRows.Length, "fill")} charged more than three times the session's median commission rate."
                : "No fill charged more than three times the session's median commission rate.",
            $"Computed {Meridian.Ui.Services.FormatHelpers.FormatDisplayTimestamp(report.GeneratedAtUtc)} from the session's retained fill and order history for strategy {report.StrategyId}.",
            ScopeText);
    }

    private static string Amount(decimal value) => value.ToString("#,0.00", Invariant);

    private static string Bps(decimal? value) => value is { } rate ? $"{Decimal2((double)rate)} bps" : NoCommissionEvidence;

    private static string Bps(double value) => $"{Decimal2(value)} bps";

    // The reporter writes 0 when a symbol has no fills on that side; that is absence, not a price.
    private static string Price(decimal value, bool sideHasFills)
        => sideHasFills && value > 0m ? value.ToString("#,0.00##", Invariant) : NoFills;

    private static string Decimal2(double value, bool signed = false)
    {
        // -0 reads "0.00", not "-0.00".
        if (value == 0d)
            value = 0d;
        if (!signed)
            return value.ToString("#,0.00", Invariant);
        var prefix = value > 0d ? "+" : value < 0d ? "-" : string.Empty;
        return prefix + Math.Abs(value).ToString("#,0.00", Invariant);
    }

    private static string Count(int value) => value.ToString("#,0", Invariant);

    private static string Pluralize(int count, string singular)
        => $"{count.ToString(Invariant)} {(count == 1 ? singular : singular + "s")}";

    private static string CountOfTotal(int count, int total, string singular)
        => $"{count.ToString(Invariant)} of {Pluralize(total, singular)}";
}
