using System.Globalization;
using Meridian.Contracts.AssetOperations;

namespace Meridian.Instruments.AssetOperations;

public static partial class PortfolioCashLadderEngine
{
    // Portfolio and v4 forecasts request summaries. Earlier account snapshots must
    // serialize identically when replayed by their original engine version.
    private sealed class DailyLiquidity(DateOnly start, decimal opening, decimal threshold)
    {
        private bool _minimumAtOpening = true;
        private decimal _minimum = opening;
        private DateOnly _minimumDate = start;
        // Delay subtraction until Summary has checked the largest gap for overflow.
        private sealed record Shortfall(DateOnly Start, bool Opening, DateOnly LowDate,
            bool OpeningLow, decimal Low, DateOnly? Recovery = null);

        private readonly List<Shortfall> _episodes = opening < threshold
            ? [new(start, true, start, true, opening)] : [];

        public IReadOnlyList<PortfolioCashLiquidityEpisodeDto> Episodes() =>
            _episodes.Select(e => new PortfolioCashLiquidityEpisodeDto(
                e.Start, e.Opening, e.LowDate, e.OpeningLow, e.Low, threshold - e.Low, e.Recovery)).ToArray();

        public void Observe(DateOnly date, decimal balance)
        {
            if (balance < _minimum)
            {
                _minimumAtOpening = false;
                _minimum = balance;
                _minimumDate = date;
            }

            if (_episodes.LastOrDefault() is { Recovery: null } active)
            {
                if (balance >= threshold)
                    _episodes[^1] = active with { Recovery = date };
                else if (balance < active.Low)
                    _episodes[^1] = active with { LowDate = date, OpeningLow = false, Low = balance };
            }
            else if (balance < threshold)
            {
                _episodes.Add(new(date, false, date, false, balance));
            }
        }

        public PortfolioCashLiquidityDto Summary() => new(
            _minimum, _minimumDate, _minimumAtOpening,
            _episodes.FirstOrDefault()?.Start, _episodes.FirstOrDefault()?.Recovery,
            _minimum < threshold ? threshold - _minimum : 0m);
    }

    private static IReadOnlyList<PortfolioCashLadderBucketDto> BuildBuckets(
        IReadOnlyList<PortfolioCashLadderContributionDto> contributions,
        DateOnly windowStart,
        DateOnly windowEnd,
        int bucketDays,
        decimal openingCash,
        decimal minimumCashThreshold,
        DailyLiquidity? liquidity = null)
    {
        var buckets = new List<PortfolioCashLadderBucketDto>();
        var cumulative = openingCash;
        for (var bucketStart = windowStart; bucketStart < windowEnd; bucketStart = bucketStart.AddDays(bucketDays))
        {
            var bucketEndExclusive = bucketStart.AddDays(bucketDays);
            if (bucketEndExclusive > windowEnd)
            {
                bucketEndExclusive = windowEnd;
            }

            var bucketEnd = bucketEndExclusive.AddDays(-1);
            var rows = contributions
                .Where(row => row.DueDate >= bucketStart && row.DueDate < bucketEndExclusive)
                .ToArray();
            var inflows = RoundCash(rows.Where(static row => row.Amount > 0m).Sum(static row => row.Amount));
            var outflows = RoundCash(rows.Where(static row => row.Amount < 0m).Sum(static row => row.Amount));
            var net = RoundCash(inflows + outflows);

            // Track the running balance by due date within the bucket so a large intra-bucket
            // outflow that is later offset by an inflow still registers a breach; netting the whole
            // bucket first would hide the trough (e.g. a day-1 redemption covered by a day-6 coupon).
            // Flows are netted per day first — with only DateOnly granularity, a same-day outflow and
            // inflow settle together, so the day's net is what matters, not source order within it.
            var intraBucketMinimum = cumulative;
            var runningBalance = cumulative;
            foreach (var day in rows.GroupBy(static row => row.DueDate).OrderBy(static group => group.Key))
            {
                runningBalance = RoundCash(runningBalance + day.Sum(static row => row.Amount));
                liquidity?.Observe(day.Key, runningBalance);
                if (runningBalance < intraBucketMinimum)
                {
                    intraBucketMinimum = runningBalance;
                }
            }

            // Only historical account snapshots round at reporting boundaries.
            cumulative = liquidity is null ? RoundCash(cumulative + net) : runningBalance;

            var sources = rows
                .GroupBy(static row => row.SourceLane, StringComparer.Ordinal)
                .Select(static group => new PortfolioCashLadderSourceSliceDto(
                    group.Key,
                    RoundCash(group.Sum(static row => row.Amount)),
                    group.Count()))
                .OrderBy(static slice => slice.Source, StringComparer.Ordinal)
                .ToArray();

            buckets.Add(new PortfolioCashLadderBucketDto(
                bucketStart,
                bucketEnd,
                FormatBucketLabel(bucketStart, bucketEnd),
                inflows,
                outflows,
                net,
                cumulative,
                intraBucketMinimum < minimumCashThreshold,
                sources));
        }

        return buckets;
    }

    private static string FormatBucketLabel(DateOnly bucketStart, DateOnly bucketEnd)
        => bucketStart == bucketEnd
            ? bucketStart.ToString("MMM d", CultureInfo.InvariantCulture)
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{bucketStart:MMM d} – {bucketEnd:MMM d}");
}
