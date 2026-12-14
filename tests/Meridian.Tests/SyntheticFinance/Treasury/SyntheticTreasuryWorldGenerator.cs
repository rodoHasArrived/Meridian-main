using Meridian.Testing.SyntheticFinance;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>
/// Seeded variations of a USD/EUR treasury world inside the oracle's supported scope: one or two
/// whole-month 30/360 holdings with repayments on coupon dates, opening cash in both currencies and
/// a handful of whole-currency obligations. Uses the platform-independent <see cref="SyntheticRandom"/>
/// stream, so equal seeds and <see cref="GeneratorVersion"/> give equal worlds and digests.
/// </summary>
public static class SyntheticTreasuryWorldGenerator
{
    /// <summary>Bump when generated output changes on purpose, then re-pin the digest.</summary>
    public const int GeneratorVersion = 1;

    public static readonly IReadOnlyList<ulong> DefaultSeeds = [11, 29, 4_217, 90_001, 271_828, 314_159, 8_675_309, 20_270_101];

    private static readonly string[] Currencies = ["EUR", "USD"];
    private static readonly int[] Frequencies = [3, 6, 12];

    public static SyntheticTreasuryWorld Generate(ulong seed)
    {
        var start = SyntheticTreasuryWorlds.Start;
        var horizon = start.AddMonths(24).AddDays(-1);
        var cashRandom = SyntheticRandom.ForStage(seed, "treasury/opening-cash");
        var holdingRandom = SyntheticRandom.ForStage(seed, "treasury/holdings");
        var obligationRandom = SyntheticRandom.ForStage(seed, "treasury/obligations");

        var opening = Currencies.Select(c => new SyntheticOpeningCash(c, cashRandom.NextInt(0, 201) * 1_000m,
            $"ZZSYN Bank {c} (synthetic)", cashRandom.NextChance(3_000) ? cashRandom.NextInt(1, 21) * 1_000m : 0m)).ToArray();

        var holdingCount = holdingRandom.NextInt(1, 3);
        var holdings = new List<SyntheticFixedRateHolding>();
        for (var i = 0; i < holdingCount; i++)
        {
            var months = Frequencies[holdingRandom.NextInt(0, Frequencies.Length)];
            var periods = holdingRandom.NextInt(2, 24 / months + 3);
            var face = holdingRandom.NextInt(1, 21) * 50_000m;
            var rate = holdingRandom.NextInt(0, 801) / 10_000m;
            var maturity = start.AddMonths(months * periods);
            var repayments = new List<SyntheticPrincipalRepayment>();
            var remaining = face;
            for (var p = 1; p < periods; p++)
            {
                if (!holdingRandom.NextChance(3_500))
                    continue;
                var amount = Math.Min(remaining - 10_000m, holdingRandom.NextInt(1, 6) * 10_000m);
                if (amount <= 0m)
                    continue;
                repayments.Add(new(start.AddMonths(months * p), amount));
                remaining -= amount;
            }
            holdings.Add(new($"ZZSYN-GEN-{seed}-BOND-{i + 1}", holdingRandom.NextGuid(), Currencies[holdingRandom.NextInt(0, 2)],
                face, rate, months, start, maturity, repayments));
        }

        var obligationCount = obligationRandom.NextInt(1, 7);
        var obligations = Enumerable.Range(1, obligationCount).Select(i => new SyntheticObligation(
            $"ZZSYN-GEN-{seed}-OBL-{i}", start.AddDays(obligationRandom.NextInt(1, horizon.DayNumber - start.DayNumber + 1)),
            Currencies[obligationRandom.NextInt(0, 2)], obligationRandom.NextInt(1, 301) * 1_000m, "Synthetic generated payment")).ToArray();

        return new($"generated-treasury-{seed}", SyntheticTreasuryWorld.CurrentSpecVersion,
            $"generated:treasury-v{GeneratorVersion}:seed-{seed}", start, horizon, opening, holdings, obligations);
    }
}
