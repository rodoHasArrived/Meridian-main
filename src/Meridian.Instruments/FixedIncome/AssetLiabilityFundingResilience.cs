using System.Globalization;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Solves the breaking points of the contractual funding ladder instead of testing guessed stresses: how much cash is
/// free, how late receipts can be, how far projected payments can grow and which holdings funding depends on. Every
/// lever has the meaning of the matching <see cref="AlmFundingStressDto"/> lever, so a stress placed at a tolerance is
/// funded and one just beyond it is not. Currencies are independent and nothing is netted between them.
/// </summary>
public static class AssetLiabilityFundingResilience
{
    public const string MethodologyVersion = "alm-funding-resilience-v1";

    private const int PercentDecimals = 4;

    public static IReadOnlyList<AlmFundingResilienceDto> Build(AlmEngineInputs inputs, IReadOnlyList<AlmCurrencyLadderDto> ladders)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(ladders);
        return ladders.Select(ladder => Assess(inputs, ladder)).ToArray();
    }

    private static AlmFundingResilienceDto Assess(AlmEngineInputs inputs, AlmCurrencyLadderDto ladder)
    {
        var currency = ladder.Currency;
        if (!ladder.IsComplete)
            return new(MethodologyVersion, currency, AlmFundingResilienceStatus.Unavailable, null, null, [],
                [$"The {currency} funding ladder is incomplete, so its headroom cannot be established."]);

        var (start, horizon) = (inputs.AnalysisStart, inputs.HorizonEnd);
        var opening = inputs.OpeningLiquidity.Single(o => o.Currency == currency);
        var liabilities = inputs.Profile.Flows.Where(f => f.Currency == currency && f.PaymentDate <= horizon)
            .Select(f => (Date: f.PaymentDate < start ? start : f.PaymentDate, Amount: f.Amount!.Value,
                Projected: f.Basis == AlmLiabilityBasis.Projected)).ToArray();
        var assetFlows = inputs.Assets.Where(a => a.Currency == currency).SelectMany(a => a.CashFlows)
            .Where(f => f.Currency == currency && f.PaymentDate > start && f.PaymentDate <= horizon).ToArray();
        var receipts = assetFlows.Where(f => f.Total > 0m).ToArray();

        // Liquidity can only reach a new low on the start date or when money leaves, so only those days are checked.
        // Payments owed on short holdings are never lost or delayed; they count as payments throughout.
        var payments = liabilities.Select(f => (f.Date, f.Amount)).Concat(assetFlows.Where(f => f.Total < 0m).Select(f => (Date: f.PaymentDate, Amount: -f.Total)));
        var days = payments.Select(p => p.Date).Append(start).Distinct().Order().ToArray();
        var paid = Cumulative(days, payments);
        var received = Cumulative(days, receipts.Select(f => (f.PaymentDate, f.Total)));
        var slack = days.Select((_, i) => opening.Amount - opening.MinimumReserve + received[i] - paid[i]).ToArray();

        var headroom = slack.Min();
        var tightest = days[Array.IndexOf(slack, headroom)];
        // Rounding down keeps the reported cash releasable, and a reported need sufficient.
        var reported = RoundDown(headroom, CurrencyMinorUnits.GetPrecision(currency));
        if (headroom < 0m)
            return new(MethodologyVersion, currency, AlmFundingResilienceStatus.AlreadyShort, reported, tightest, [],
                ["The ladder already falls below the reserve, so no further delay, increase or loss can be tolerated."]);

        var notes = new List<string>();
        var withoutReceipts = slack.Select((value, i) => value - received[i]).All(value => value >= 0m);
        int? delay = null;
        if (withoutReceipts)
            notes.Add(receipts.Length == 0 ? "No positive asset receipt falls within the horizon."
                : "Settled cash covers every payment and the reserve, so funding does not depend on when receipts arrive.");
        else
        {
            // A longer delay never brings a receipt forward, so funding fails once and stays failed.
            var (funded, breached) = (0, horizon.DayNumber - start.DayNumber);
            while (breached - funded > 1)
            {
                var candidate = funded + (breached - funded) / 2;
                var late = Cumulative(days, receipts.Select(f => (f.PaymentDate.AddDays(candidate), f.Total)));
                if (slack.Select((value, i) => value - received[i] + late[i]).All(value => value >= 0m))
                    funded = candidate;
                else
                    breached = candidate;
            }
            delay = funded;
        }

        var projected = Cumulative(days, liabilities.Where(f => f.Projected).Select(f => (f.Date, f.Amount)));
        var increase = ToleratedPercent(slack, projected);
        if (increase is null)
            notes.Add("No projected payment falls within the horizon; contractual payments are fixed and are not scaled.");
        if (receipts.Any(f => f.IsForecast))
            notes.Add("Headroom counts receipts projected from forward or index curves. Exclude them with a funding stress to see funding from fixed receipts only.");
        if (ladder.LiabilityFlowsBeyondHorizon > 0)
            notes.Add($"{ladder.LiabilityFlowsBeyondHorizon.ToString(CultureInfo.InvariantCulture)} payment(s) after the horizon are not covered. Cash counted as free here may be needed for them.");

        var holdings = receipts.GroupBy(f => f.SecurityId).Select(holding =>
        {
            var share = Cumulative(days, holding.Select(f => (f.PaymentDate, f.Total)));
            var gaps = slack.Select((value, i) => share[i] - value).ToArray();
            var first = Array.FindIndex(gaps, gap => gap > 0m);
            return new AlmHoldingRelianceDto(holding.Key, LedgerCurrencyRounding.RoundCurrency(holding.Sum(f => f.Total), currency),
                first < 0 ? 100m : ToleratedPercent(slack, share)!.Value, first < 0 ? null : days[first],
                first < 0 ? null : LedgerCurrencyRounding.RoundCurrency(gaps.Max(), currency));
        }).OrderBy(h => h.ToleratedLossPercent).ThenByDescending(h => h.LargestShortfall ?? 0m).ThenBy(h => h.SecurityId).ToArray();

        return new(MethodologyVersion, currency, AlmFundingResilienceStatus.Funded, reported, tightest, holdings, notes)
        {
            FundedWithoutReceipts = withoutReceipts,
            ToleratedReceiptDelayDays = delay,
            ToleratedProjectedIncreasePercent = increase
        };
    }

    /// <summary>The largest percentage of a cumulative exposure that the slack absorbs on every day; null without exposure.</summary>
    private static decimal? ToleratedPercent(decimal[] slack, decimal[] exposure)
    {
        decimal? lowest = null;
        for (var i = 0; i < slack.Length; i++)
            if (exposure[i] > 0m)
                lowest = Math.Min(lowest ?? decimal.MaxValue, 100m * slack[i] / exposure[i]);
        return lowest is { } percent ? RoundDown(percent, PercentDecimals) : null;
    }

    /// <summary>Totals of the flows dated on or before each day. <paramref name="days"/> must be ascending.</summary>
    private static decimal[] Cumulative(DateOnly[] days, IEnumerable<(DateOnly Date, decimal Amount)> flows)
    {
        var ordered = flows.OrderBy(f => f.Date).ToArray();
        var totals = new decimal[days.Length];
        var (next, total) = (0, 0m);
        for (var i = 0; i < days.Length; i++)
        {
            while (next < ordered.Length && ordered[next].Date <= days[i])
                total += ordered[next++].Amount;
            totals[i] = total;
        }
        return totals;
    }

    private static decimal RoundDown(decimal value, int decimals) => decimal.Round(value, decimals, MidpointRounding.ToNegativeInfinity);
}
