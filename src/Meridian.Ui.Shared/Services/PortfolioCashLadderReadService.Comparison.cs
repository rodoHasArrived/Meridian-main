using System.Globalization;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class PortfolioCashLadderReadService
{
    /// <summary>True when the asset-operations service can project instruments from historical terms.</summary>
    private bool TermsAsOfSupported => _assetOperationsQueryService?.SupportsTermsAsOf == true;

    /// <summary>What both ladders are; stated only once they have been built.</summary>
    private const string ComparisonBasis = "Projected cash ladder, rebuilt for each date";

    /// <summary>
    /// Today's ladder against the ladder rebuilt as of <paramref name="baselineAsOf"/> (default: the
    /// last day of the previous calendar month): opening cash, flows, the lowest cumulative cash, the
    /// number of buckets below the minimum, and each bucket's net flow by position. The prior ladder
    /// opens from the ledger's cash as of that day; instruments are projected from the terms recorded by
    /// the end of that day when the asset-operations service can, and from current terms otherwise.
    /// </summary>
    public async Task<PeriodComparisonDto> GetCashLadderComparisonAsync(
        PortfolioCashLadderQuery query,
        DateOnly? baselineAsOf,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        var now = _clock.GetUtcNow();
        var asOfDate = DateOnly.FromDateTime(now.UtcDateTime.Date);
        var baselineDate = baselineAsOf ?? new DateOnly(asOfDate.Year, asOfDate.Month, 1).AddDays(-1);
        var current = PointInTime(asOfDate);
        var baseline = PointInTime(baselineDate);
        var notes = new List<string>
        {
            "The prior ladder is rebuilt as of the prior date: it opens from the ledger's cash at the end of that day and projects the same horizon forward from it.",
            TermsAsOfSupported
                ? "Instrument cash flows on the prior ladder use the terms recorded by the end of the prior date. Positions merged inside asset operations are still current."
                : "Instrument cash flows use each instrument's current terms; terms that changed since the prior date are not replayed.",
            "Buckets are compared by position (first bucket with first bucket), because each ladder's bucket dates start from its own as-of day."
        };

        if (baselineDate >= asOfDate)
        {
            return new PeriodComparisonDto(PeriodComparisonStatus.Incompatible, "The prior date must be before today.",
                "Portfolio cash ladder", null, current, baseline, [], notes, now);
        }

        if (_cashBalanceProvider is not IPortfolioCashBalanceHistoryProvider history)
        {
            return new PeriodComparisonDto(PeriodComparisonStatus.Unavailable,
                "The registered cash-balance provider cannot read cash as of an earlier date, so the prior ladder cannot be rebuilt.",
                "Portfolio cash ladder", null, current, baseline, [], notes, now);
        }

        // Both sides share this request's clock reading.
        var currentLadder = await BuildLadderAsync(
            query, now, asOfDate, _cashBalanceProvider!.GetCashBalancesAsync, ct).ConfigureAwait(false);
        var termsCutoff = new DateTimeOffset(baselineDate.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var baselineLadder = await BuildLadderAsync(
            query, now, baselineDate, token => history.GetCashBalancesAsOfAsync(baselineDate, token), ct, termsCutoff).ConfigureAwait(false);

        // A blocked side can carry a placeholder currency and opening amount.
        // Report both sources before checking currency or constructing any lines.
        if (!currentLadder.IsDecisionReady || !baselineLadder.IsDecisionReady
            || currentLadder.Liquidity is not { } currentLiquidity || baselineLadder.Liquidity is not { } priorLiquidity)
        {
            var reasons = new List<string>();
            AddBlockers("Current", currentLadder, reasons);
            AddBlockers("Prior", baselineLadder, reasons);
            return new PeriodComparisonDto(PeriodComparisonStatus.Unavailable, string.Join(" ", reasons),
                "Portfolio cash ladder", null, current, baseline, [], notes, now)
            { Basis = ComparisonBasis };
        }

        if (!string.Equals(currentLadder.BaseCurrency, baselineLadder.BaseCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return new PeriodComparisonDto(PeriodComparisonStatus.Incompatible,
                $"The ladders are in different base currencies ({currentLadder.BaseCurrency} now, {baselineLadder.BaseCurrency} then) and no FX conversion source is registered.",
                "Portfolio cash ladder", currentLadder.BaseCurrency, current, baseline, [], notes, now)
            { Basis = ComparisonBasis };
        }

        List<PeriodComparisonLineDto> lines;
        try
        {
            lines = new List<PeriodComparisonLineDto>
            {
                PeriodComparisonLineDto.Create("opening-cash", "Opening cash", currentLadder.OpeningCash, baselineLadder.OpeningCash),
                PeriodComparisonLineDto.Create("inflows", "Inflows over the horizon", Sum(currentLadder, static b => b.Inflows), Sum(baselineLadder, static b => b.Inflows)),
                PeriodComparisonLineDto.Create("outflows", "Outflows over the horizon", Sum(currentLadder, static b => b.Outflows), Sum(baselineLadder, static b => b.Outflows)),
                PeriodComparisonLineDto.Create("net-flow", "Net flow over the horizon", Sum(currentLadder, static b => b.NetFlow), Sum(baselineLadder, static b => b.NetFlow)),
                PeriodComparisonLineDto.Create("ending-cash", "Ending cash", EndingCash(currentLadder), EndingCash(baselineLadder), isTotal: true),
                PeriodComparisonLineDto.Create("minimum-threshold", "Minimum cash threshold", currentLadder.MinimumCashThreshold, baselineLadder.MinimumCashThreshold),
                PeriodComparisonLineDto.Create("lowest-cash", "Lowest daily cash", currentLiquidity.MinimumCash, priorLiquidity.MinimumCash),
                PeriodComparisonLineDto.Create("funding-gap", "Additional funding required", currentLiquidity.AdditionalFundingRequired, priorLiquidity.AdditionalFundingRequired),
                PeriodComparisonLineDto.Create("breaches", "Buckets below the minimum", currentLadder.Buckets.Count(static b => b.BreachesMinimumBalance), baselineLadder.Buckets.Count(static b => b.BreachesMinimumBalance))
            };
            var bucketCount = Math.Min(currentLadder.Buckets.Count, baselineLadder.Buckets.Count);
            for (var index = 0; index < bucketCount; index++)
            {
                lines.Add(PeriodComparisonLineDto.Create(
                    $"bucket:{index + 1}",
                    $"Bucket {index + 1} net flow",
                    currentLadder.Buckets[index].NetFlow,
                    baselineLadder.Buckets[index].NetFlow));
            }
        }
        catch (OverflowException)
        {
            return new PeriodComparisonDto(PeriodComparisonStatus.Unavailable,
                "The cash comparison exceeds the supported decimal range.",
                "Portfolio cash ladder", null, current, baseline, [], notes, now)
            { Basis = ComparisonBasis };
        }

        notes.Add("Lowest cash includes opening cash and daily net settlements. Additional funding is the maximum shortfall against the threshold.");
        notes.Add(DescribeDates("Current", currentLiquidity));
        notes.Add(DescribeDates("Prior", priorLiquidity));

        return new PeriodComparisonDto(PeriodComparisonStatus.Ready, null, "Portfolio cash ladder", currentLadder.BaseCurrency,
            current, baseline, lines, notes, now)
        { Basis = ComparisonBasis };
    }

    private static decimal Sum(PortfolioCashLadderDto ladder, Func<PortfolioCashLadderBucketDto, decimal> selector) =>
        ladder.Buckets.Sum(selector);

    private static decimal EndingCash(PortfolioCashLadderDto ladder) =>
        ladder.Buckets.Count == 0 ? ladder.OpeningCash : ladder.Buckets[^1].CumulativeCash;

    private static void AddBlockers(string side, PortfolioCashLadderDto ladder, List<string> reasons)
    {
        if (!ladder.IsDecisionReady || ladder.Liquidity is null)
        {
            var detail = ladder.BlockingReasons.Count > 0
                ? string.Join(" ", ladder.BlockingReasons)
                : "Daily liquidity evidence is unavailable.";
            reasons.Add($"{side} ladder unavailable. {detail}");
        }
    }

    private static string DescribeDates(string side, PortfolioCashLiquidityDto liquidity)
    {
        static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var when = liquidity.MinimumAtOpening ? "at opening on" : "on";
        var minimum = $"{side} minimum {when} {Day(liquidity.MinimumCashDate)}.";
        if (liquidity.FirstBreachDate is not { } breach)
            return $"{minimum} No threshold breach.";
        var recovery = liquidity.FirstRecoveryDate is { } date
            ? $"First recovery on {Day(date)}."
            : "No recovery within the horizon.";
        return $"{minimum} First breach on {Day(breach)}. {recovery}";
    }

    private static PeriodComparisonWindowDto PointInTime(DateOnly day) =>
        new($"As of {day.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}", null, day, false);
}
