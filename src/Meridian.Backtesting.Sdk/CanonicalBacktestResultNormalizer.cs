using System.Globalization;
using System.Text.Json;
using Meridian.Ledger;

namespace Meridian.Backtesting.Sdk;

/// <summary>
/// Normalizes native and external engine outputs into Meridian's canonical <see cref="BacktestResult"/> shape.
/// </summary>
public static class CanonicalBacktestResultNormalizer
{
    private static readonly IReadOnlyList<string> LeanSummaryOnlyWarnings =
    [
        "Lean result import contains summary metrics only; fill, cash-flow, attribution, and ledger comparisons are limited."
    ];

    public static BacktestResult FromNative(BacktestResult result, string engineId = "MeridianNative")
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineId);

        return result with
        {
            EngineMetadata = new BacktestEngineMetadata(
                EngineId: engineId,
                ExternalRunId: result.EngineMetadata?.ExternalRunId,
                ResultKind: BacktestResultKinds.Full,
                CoverageWarnings: result.EngineMetadata?.CoverageWarnings)
            {
                InputCoverage = result.EngineMetadata?.InputCoverage,
                FinancingCoverageStatus = result.EngineMetadata?.FinancingCoverageStatus,
                RunAttributedMarginInterest = result.EngineMetadata?.RunAttributedMarginInterest
            }
        };
    }

    public static BacktestResult FromLeanResult(
        JsonElement root,
        string backtestId,
        string algorithmName,
        DateTimeOffset? ingestedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backtestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(algorithmName);

        var fallbackTime = ingestedAt ?? DateTimeOffset.UtcNow;
        var startedAt = fallbackTime;
        var endedAt = fallbackTime;
        if (root.TryGetProperty("Period", out var period))
        {
            if (period.TryGetProperty("Start", out var startElement) &&
                DateTimeOffset.TryParse(startElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedStart))
            {
                startedAt = parsedStart;
            }

            if (period.TryGetProperty("End", out var endElement) &&
                DateTimeOffset.TryParse(endElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedEnd))
            {
                endedAt = parsedEnd;
            }
        }

        decimal? reportedTotalReturn = null;
        decimal? reportedAnnualReturn = null;
        double? reportedSharpe = null;
        var totalTrades = 0;
        if (root.TryGetProperty("Statistics", out var stats) && stats.ValueKind == JsonValueKind.Object)
        {
            reportedTotalReturn = ParsePercentageStatistic(stats, "Total Return");
            // Lean reports its own compounded annual rate; prefer it over re-deriving one.
            reportedAnnualReturn = ParsePercentageStatistic(stats, "Compounding Annual Return");
            reportedSharpe = ParseDoubleStatistic(stats, "Sharpe Ratio");
            totalTrades = ParseIntStatistic(stats, "Total Trades");
        }

        // A total return is not an annual one: 50% over three years compounds to about 14.47% a
        // year. Without Lean's own figure, annualize over the reported calendar period.
        var totalReturn = reportedTotalReturn ?? 0m;
        var annualizedReturn = reportedAnnualReturn ?? AnnualizeTotalReturn(totalReturn, startedAt, endedAt);

        var reportedCapital = ParseDecimalPath(root, "Portfolio", "StartingCapital");
        var initialCapital = reportedCapital ?? 100000m;
        var finalEquity = initialCapital * (1m + totalReturn);
        var netPnl = finalEquity - initialCapital;

        var request = new BacktestRequest(
            From: DateOnly.FromDateTime(startedAt.UtcDateTime),
            To: DateOnly.FromDateTime(endedAt.UtcDateTime),
            Symbols: null,
            InitialCash: initialCapital);

        var metrics = new BacktestMetrics(
            InitialCapital: initialCapital,
            FinalEquity: finalEquity,
            GrossPnl: netPnl,
            NetPnl: netPnl,
            TotalReturn: totalReturn,
            AnnualizedReturn: annualizedReturn,
            SharpeRatio: reportedSharpe ?? 0d,
            SortinoRatio: 0d,
            CalmarRatio: 0d,
            MaxDrawdown: 0m,
            MaxDrawdownPercent: 0m,
            MaxDrawdownRecoveryDays: 0,
            ProfitFactor: 0d,
            WinRate: 0d,
            TotalTrades: totalTrades,
            WinningTrades: 0,
            LosingTrades: 0,
            TotalCommissions: 0m,
            TotalMarginInterest: 0m,
            TotalShortRebates: 0m,
            Xirr: 0d,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>(StringComparer.OrdinalIgnoreCase));

        return new BacktestResult(
            Request: request,
            Universe: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Snapshots: Array.Empty<PortfolioSnapshot>(),
            CashFlows: Array.Empty<CashFlowEntry>(),
            Fills: Array.Empty<FillEvent>(),
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: endedAt >= startedAt ? endedAt - startedAt : TimeSpan.Zero,
            TotalEventsProcessed: totalTrades,
            EngineMetadata: new BacktestEngineMetadata(
                EngineId: "Lean",
                ExternalRunId: backtestId,
                ResultKind: BacktestResultKinds.SummaryOnly,
                CoverageWarnings: LeanSummaryOnlyWarnings)
            {
                ImportedMetrics = new ImportedMetricCoverage(
                    reportedCapital.HasValue, reportedTotalReturn.HasValue, reportedSharpe.HasValue)
            });
    }

    /// <summary>
    /// Compounds a total return to a 365-calendar-day annual rate over the reported period, the
    /// same calendar basis the native metrics engine uses. A period shorter than one day, or a loss
    /// of 100% or more (which has no real annual root), keeps the total return unchanged rather
    /// than inventing an extreme annual figure.
    /// </summary>
    private static decimal AnnualizeTotalReturn(decimal totalReturn, DateTimeOffset startedAt, DateTimeOffset endedAt)
    {
        var days = (endedAt - startedAt).TotalDays;
        if (days < 1d || totalReturn <= -1m)
            return totalReturn;

        var annual = Math.Pow(1d + (double)totalReturn, 365d / days) - 1d;
        if (double.IsNaN(annual) || double.IsInfinity(annual) || annual > (double)decimal.MaxValue)
            return totalReturn;

        return decimal.Round((decimal)annual, 10, MidpointRounding.AwayFromZero);
    }

    // Lean writes its statistics with invariant formatting ("12.5%", "1.34"). Parsing them with
    // the host culture read "12.5" as 125 on a de-DE machine, so every parse below is invariant.
    private static decimal? ParsePercentageStatistic(JsonElement stats, string key)
    {
        if (!stats.TryGetProperty(key, out var element) || element.ValueKind != JsonValueKind.String)
            return null;

        var raw = element.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim().TrimEnd('%').Trim();
        return decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value / 100m
            : null;
    }

    private static double? ParseDoubleStatistic(JsonElement stats, string key)
    {
        if (!stats.TryGetProperty(key, out var element) || element.ValueKind != JsonValueKind.String)
            return null;

        var raw = element.GetString();
        return double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value)
                ? value
                : null;
    }

    private static int ParseIntStatistic(JsonElement stats, string key)
    {
        if (!stats.TryGetProperty(key, out var element) || element.ValueKind != JsonValueKind.String)
            return 0;

        var raw = element.GetString();
        return int.TryParse(raw, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static decimal? ParseDecimalPath(JsonElement root, string parent, string field)
    {
        if (!root.TryGetProperty(parent, out var parentElement) || parentElement.ValueKind != JsonValueKind.Object)
            return null;

        if (!parentElement.TryGetProperty(field, out var fieldElement))
            return null;

        if (fieldElement.ValueKind == JsonValueKind.Number && fieldElement.TryGetDecimal(out var direct))
            return direct;

        if (fieldElement.ValueKind != JsonValueKind.String)
            return null;

        return decimal.TryParse(fieldElement.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
