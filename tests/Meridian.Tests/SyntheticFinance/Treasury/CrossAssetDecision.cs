using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>ZZSYN-WAVES-DECISION. Only ladder construction uses production services.
/// The policy, settlement and ranking inputs are isolated synthetic adapters.</summary>
internal sealed record CrossAssetDecision(int Units, decimal DayOne, decimal DayTwo, decimal FinalCash,
    decimal Exposure, decimal Capital, decimal DeltaPv, decimal Gain, IReadOnlyList<string> Failures)
{
    internal static CrossAssetDecision Evaluate(int units, int revision, bool adverse, int world = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(units, 3);
        ArgumentOutOfRangeException.ThrowIfNegative(revision);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(revision, 2);
        // Both events share a reporting bucket. Evaluate the reserve at its own cutoff.
        var start = new DateOnly(2026, 1, 30);
        var end = start.AddYears(1);
        var known = new DateTimeOffset(2026, 1, 26, 12, 0, 0, TimeSpan.Zero).AddDays(revision);
        var scope = new AccountCashForecastScopeDto("zzsyn", $"entity-{world % 2}",
            $"5a5a0000-0000-4000-8000-{world:D12}", "5a5a0000-0000-4000-8000-0000000000b1", "USD");
        var due = (revision == 2 ? 35m : 30m) - 20m;
        var profile = new AlmLiabilityProfileDto("zzsyn-call", "Synthetic obligations", revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "ZZSYN-WAVES-DECISION", [],
            [new("call", start.AddDays(1), "USD", due, AlmLiabilityBasis.Contractual, "capital"),
                new("benefit", end, "USD", 90m, AlmLiabilityBasis.Contractual, "benefit")]);
        var purchase = 30m * units;
        var settlement = units == 0 ? 0m : 100m - purchase;
        var receipt = units == 0 ? 103m : units * (adverse ? 29m : 33m);
        var bond = new Guid(units == 0 ? 1 : 2, 0, 0, new byte[8]);
        var mortgage = new Guid(3, 0, 0, new byte[8]);
        AlmAssetPositionDto Asset(Guid id, DateOnly date, decimal face, decimal cash, bool forecast) =>
            new(id, "USD", face, null, null, [], [new(id, date, "USD", cash - face, face, forecast)], false, false, []);
        var assets = new[] { Asset(mortgage, start.AddDays(2), 10m, 10m, false),
            Asset(bond, end, units == 0 ? 100m : 29m * units, receipt, units > 0 && adverse) };
        var inputs = new AlmEngineInputs($"zzsyn-{world}-{revision}-{units}-{adverse}", scope,
            new BondCalculationContext(known, start, known), start, end, null, null, profile, null, assets,
            [new("USD", 25m + settlement, "synthetic settlement")], AlmBucketFrequency.Monthly, 100m, [], 10m, [], known);
        var analysis = AssetLiabilityEngine.Build(inputs);
        var ladder = analysis.Ladders.Single();
        var dayOne = AssetLiabilityEngine.Build(inputs with { HorizonEnd = start.AddDays(1) }).Ladders.Single().ClosingLiquidity!.Value;
        var dayTwo = ladder.Buckets[0].ClosingLiquidity!.Value;
        var exposure = (20m + (revision == 0 ? 30m : 35m) + purchase) / 1000m;
        var legal = 50m + purchase;
        var capital = Math.Min(100m, legal) * .01m + Math.Max(0m, legal - 100m) * .03m;
        var failures = new List<string>();
        if (ladder.FirstShortfallBucketEnd.HasValue)
            failures.Add("cash");
        if (units > 0 && dayOne < 30m)
            failures.Add("reserve");
        if (exposure > .11m)
            failures.Add("issuer");
        if (capital > 1.30m)
            failures.Add("capital");
        if (Math.Abs(-8 + 3 * units) > 8 || Math.Abs(8 - 3 * units) > 8)
            failures.Add("risk");
        return new(units, dayOne, dayTwo, ladder.ClosingLiquidity!.Value, exposure, capital,
            settlement + (receipt - 103m) / 1.05m, units == 0 ? 0m : 100m - 98m, failures);
    }
}
