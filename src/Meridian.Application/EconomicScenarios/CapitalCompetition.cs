using Meridian.Contracts.EconomicScenarios;

namespace Meridian.Application.EconomicScenarios;

public sealed record AllocationResult(string World, decimal Size, decimal GrossProfit, decimal ExecutionCost,
    decimal Interest, decimal Net, decimal Incremental, string[] Accepted, string[] Rejected, string[] Displaced);

/// <summary>Bounded replay of simultaneous commitments. No use of future profit to decide allocation.</summary>
public static class CapitalCompetition
{
    public static IEnumerable<AllocationResult> Compare(AllocationCase input)
    {
        if (input.Trades.Any(t => t == null) || input.Worlds.Any(w => w == null))
            throw new ArgumentException("Missing trade or funding world.");
        var trades = input.Trades.OrderBy(t => t.StartDay).ThenBy(t => t.Priority)
            .ThenBy(t => t.Strategy, StringComparer.Ordinal).ToArray();
        if (!trades.Any(t => t.Strategy == input.Candidate) ||
            trades.DistinctBy(t => t.Strategy).Count() != trades.Length ||
            trades.Any(t => string.IsNullOrWhiteSpace(t.Strategy) || t.StartDay < 0 || t.ExitDay <= t.StartDay ||
                t.Margin < 0 || t.Cash < 0 || t.ExecutionCost < 0) ||
            input.Worlds.Length == 0 || input.Worlds.DistinctBy(w => w.Name).Count() != input.Worlds.Length)
            throw new ArgumentException("Expected unique strategies including the candidate and distinct worlds.");

        foreach (var world in input.Worlds.OrderBy(w => w.Name, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(world.Name) || world.Cash < 0 || world.MarginLimit < 0 ||
                world.BorrowLimit < 0 || world.AnnualRate < 0 || world.MarginMultiplier <= 0)
                throw new ArgumentException("Invalid funding world.");
            var baseline = Run(world, trades, input.Candidate, 0);
            yield return baseline;
            foreach (var size in new[] { 0.4m, 1m })
            {
                var run = Run(world, trades, input.Candidate, size);
                yield return run with
                {
                    Incremental = run.Net - baseline.Net,
                    Displaced = baseline.Accepted.Except(run.Accepted).ToArray()
                };
            }
        }
    }

    private static AllocationResult Run(FundingWorld world, TradeIntent[] trades, string candidate, decimal size)
    {
        var active = new List<TradeIntent>();
        var accepted = new List<TradeIntent>();
        var rejected = new List<string>();
        decimal interest = 0;
        var last = 0;
        // P&L and fees settle to a separate account at horizon. Only reserved capital is reusable.
        foreach (var day in trades.SelectMany(t => new[] { t.StartDay, t.ExitDay }).Distinct().Order())
        {
            var reserved = active.Sum(t => t.Cash);
            interest += Math.Max(0, reserved - world.Cash) * world.AnnualRate * (day - last) / 360m;
            last = day;
            active.RemoveAll(t => t.ExitDay == day);
            foreach (var original in trades.Where(t => t.StartDay == day))
            {
                var scale = original.Strategy == candidate ? size : 1;
                if (scale == 0)
                    continue;
                var trade = original with
                {
                    Cash = original.Cash * scale,
                    Margin = original.Margin * scale * world.MarginMultiplier,
                    GrossProfit = original.GrossProfit * scale,
                    ExecutionCost = original.ExecutionCost * scale
                };
                if (active.Sum(t => t.Margin) + trade.Margin > world.MarginLimit)
                    rejected.Add(trade.Strategy + ":margin");
                else if (active.Sum(t => t.Cash) + trade.Cash > world.Cash + world.BorrowLimit)
                    rejected.Add(trade.Strategy + ":cash");
                else
                {
                    active.Add(trade);
                    accepted.Add(trade);
                }
            }
        }
        var gross = accepted.Sum(t => t.GrossProfit);
        var execution = accepted.Sum(t => t.ExecutionCost);
        return new(world.Name, size, gross, execution, interest, gross - execution - interest,
            0, accepted.Select(t => t.Strategy).ToArray(), rejected.ToArray(), []);
    }
}
