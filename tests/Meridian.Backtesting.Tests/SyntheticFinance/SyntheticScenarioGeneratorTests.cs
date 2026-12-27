using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Testing.SyntheticFinance;

namespace Meridian.Backtesting.Tests.SyntheticFinance;

/// <summary>
/// The generator's own contract: reproducibility, reserved identities, valid observations,
/// explicit faults, and an oracle whose totals obey the P&amp;L conservation identity.
/// </summary>
public sealed class SyntheticScenarioGeneratorTests
{
    private static readonly SyntheticScenarioSpec Canonical = new(
        "canonical", 20_261_207UL, new DateOnly(2026, 1, 5), SessionCount: 60, InstrumentCount: 4, TradeCount: 40,
        Faults: new SyntheticFaultPlan(ProviderCloseDisagreements: 3, ProviderRoundingDifferences: 4, ProviderMissingSessions: 2));

    // Pinned for generator version meridian-synthetic-finance/1. If this changes, the generator's
    // output changed: bump SyntheticScenarioSpec.GeneratorVersion and re-pin, so retained
    // manifests stay interpretable.
    private const string CanonicalDigest = "887ed169f9be5d71f7ddb1ba65ba1915c3912758b177683c271dc100c69f6a8f";

    [Fact]
    public void SameSpec_ReproducesTheSameScenario_UnderAnotherCulture()
    {
        var first = SyntheticScenarioGenerator.Generate(Canonical);
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var second = SyntheticScenarioGenerator.Generate(Canonical);

            second.Manifest.ScenarioDigest.Should().Be(first.Manifest.ScenarioDigest);
            second.Manifest.ArtifactDigests.Should().BeEquivalentTo(first.Manifest.ArtifactDigests);
            second.Activity.Should().Equal(first.Activity);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void CanonicalScenario_MatchesItsPinnedDigest()
    {
        var scenario = SyntheticScenarioGenerator.Generate(Canonical);

        scenario.Manifest.GeneratorVersion.Should().Be("meridian-synthetic-finance/1");
        scenario.Manifest.ScenarioDigest.Should().Be(CanonicalDigest, scenario.Manifest.ToJson());
    }

    [Fact]
    public void DifferentSeeds_GiveDifferentScenarios_UnderTheSameReservedIdentities()
    {
        var a = SyntheticScenarioGenerator.Generate(Canonical);
        var b = SyntheticScenarioGenerator.Generate(Canonical with { Seed = Canonical.Seed + 1 });

        b.Manifest.ScenarioDigest.Should().NotBe(a.Manifest.ScenarioDigest);
        a.Activity.OfType<SyntheticTrade>().Select(t => t.FillId)
            .Should().NotIntersectWith(b.Activity.OfType<SyntheticTrade>().Select(t => t.FillId));
        a.Instruments.Concat(b.Instruments).Should().OnlyContain(i => i.Symbol.StartsWith(SyntheticScenarioSpec.ReservedSymbolPrefix, StringComparison.Ordinal));
        a.Manifest.ToJson().Should().Contain("SYNTHETIC DATA");
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(77UL)]
    [InlineData(123_456_789UL)]
    public void EveryReferenceAndSecondaryBar_IsAValidObservation(ulong seed)
    {
        var scenario = SyntheticScenarioGenerator.Generate(Canonical with { Seed = seed, SessionCount = 250, InstrumentCount = 8 });

        foreach (var bar in scenario.ReferenceBars.Values.Concat(scenario.SecondaryBars.Values).SelectMany(b => b))
        {
            bar.Low.Should().BeGreaterThan(0m);
            bar.Low.Should().BeLessThanOrEqualTo(Math.Min(bar.Open, bar.Close));
            bar.High.Should().BeGreaterThanOrEqualTo(Math.Max(bar.Open, bar.Close));
            bar.Volume.Should().BePositive();
            bar.Close.Should().Be(Math.Round(bar.Close, 2), "prices are whole cents");
            bar.Session.DayOfWeek.Should().NotBe(DayOfWeek.Saturday).And.NotBe(DayOfWeek.Sunday);
            // The production contract accepts every generated bar on the raw basis.
            var accepted = () => new HistoricalBar(bar.Symbol, bar.Session, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume,
                SyntheticScenario.ReferenceProvider, PriceBasis: HistoricalPriceBasis.Raw);
            accepted.Should().NotThrow();
        }

        scenario.ReferenceBars.Values.Should().OnlyContain(series => series.Count == scenario.Sessions.Count,
            "the reference provider has no gaps; only the fault plan removes secondary observations");
        scenario.Sessions.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void Split_HalvesRawPricesFromTheExDate_OnlyForTheSplitInstrument()
    {
        var scenario = SyntheticScenarioGenerator.Generate(Canonical with { Faults = null });
        var split = scenario.Activity.OfType<SyntheticSplit>().Single();
        var series = scenario.ReferenceBars[split.Symbol];
        var exIndex = scenario.Sessions.ToList().IndexOf(split.Session);

        var beforeClose = series[exIndex - 1].Close;
        var exOpen = series[exIndex].Open;
        // The ex-date open is within one session's gap (±0.5%, then halved and rounded) of half the prior close.
        exOpen.Should().BeInRange(beforeClose / 2m * 0.99m, beforeClose / 2m * 1.01m);
    }

    [Fact]
    public void FaultPlan_IsExplicit_AndMissingObservationsAreUnavailableNotZero()
    {
        var scenario = SyntheticScenarioGenerator.Generate(Canonical);
        var plan = scenario.PlannedDiscrepancies;

        plan.Count(p => p.Kind == SyntheticDiscrepancyKind.MaterialDisagreement).Should().Be(3);
        plan.Count(p => p.Kind == SyntheticDiscrepancyKind.RoundingDifference).Should().Be(4);
        plan.Where(p => p.Kind == SyntheticDiscrepancyKind.MissingObservation).Should().HaveCount(2)
            .And.OnlyContain(p => p.ObservedClose == null && p.AbsoluteDifference == null && p.RelativeDifference == null);
        plan.Where(p => p.Kind == SyntheticDiscrepancyKind.RoundingDifference)
            .Should().OnlyContain(p => p.AbsoluteDifference == 0.01m);
        plan.Where(p => p.Kind == SyntheticDiscrepancyKind.MaterialDisagreement)
            .Should().OnlyContain(p => p.RelativeDifference > 0.0140m && p.RelativeDifference < 0.0160m,
                "150 bp moves, re-rounded to cents, stay within 10 bp of 1.5% for prices of at least 1.00");

        scenario.SecondaryBars.Values.Sum(s => s.Count)
            .Should().Be(scenario.ReferenceBars.Values.Sum(s => s.Count) - 2);
        foreach (var missing in plan.Where(p => p.Kind == SyntheticDiscrepancyKind.MissingObservation))
            scenario.SecondaryBars[missing.Symbol].Should().NotContain(b => b.Session == missing.Session);

        var unplanned = scenario.ReferenceBars.SelectMany(kv => kv.Value)
            .Join(scenario.SecondaryBars.SelectMany(kv => kv.Value), r => (r.Symbol, r.Session), s => (s.Symbol, s.Session), (r, s) => (r, s))
            .Where(pair => pair.r != pair.s)
            .Select(pair => (pair.r.Symbol, pair.r.Session));
        unplanned.Should().BeEquivalentTo(plan.Where(p => p.ObservedClose != null).Select(p => (p.Symbol, p.Session)),
            "no difference between the providers exists outside the fault plan");
    }

    [Fact]
    public void FixtureE_ProviderDisagreement_ExpectedDifferenceAgainstTheDesignatedReference()
    {
        // Reference 100.00, secondary 101.50: |101.50 − 100.00| = 1.50; 1.50 / 100.00 = 1.5%.
        var discrepancy = new SyntheticPlannedDiscrepancy("ZZSYN901", new DateOnly(2026, 2, 2),
            SyntheticDiscrepancyKind.MaterialDisagreement, ReferenceClose: 100.00m, ObservedClose: 101.50m);

        discrepancy.AbsoluteDifference.Should().Be(1.50m);
        discrepancy.RelativeDifference.Should().Be(0.015m);
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(2UL)]
    [InlineData(3UL)]
    public void Oracle_ObeysTheProfitAndLossConservationIdentity(ulong seed)
    {
        // Equity change = realised + unrealised + dividends − commissions. The oracle computes
        // each term separately, so this checks it for internal consistency on generated input.
        var scenario = SyntheticScenarioGenerator.Generate(Canonical with { Seed = seed, TradeCount = 200 });
        var expected = SyntheticPortfolioOracle.Evaluate(scenario);

        (expected.Equity - expected.OpeningCash).Should().Be(
            expected.RealizedGross + expected.UnrealizedGross + expected.TotalDividends - expected.TotalCommissions);
        expected.Cash.Should().BeGreaterThanOrEqualTo(0m, "the generator only creates fully funded buys");
        expected.Quantities.Values.Should().OnlyContain(q => q > 0, "the generator only creates covered sells");
    }

    [Fact]
    public void OversizedOrInconsistentSpecs_AreRejectedBeforeGenerating()
    {
        var tooManySessions = () => SyntheticScenarioGenerator.Generate(Canonical with { SessionCount = SyntheticScenarioSpec.MaxSessions + 1 });
        var tooManyFaults = () => SyntheticScenarioGenerator.Generate(Canonical with
        {
            SessionCount = 2,
            InstrumentCount = 1,
            Faults = new SyntheticFaultPlan(ProviderMissingSessions: 3),
        });
        var negativeCommission = () => SyntheticScenarioGenerator.Generate(Canonical with { CommissionPerFill = -1m });

        tooManySessions.Should().Throw<ArgumentOutOfRangeException>();
        tooManyFaults.Should().Throw<ArgumentOutOfRangeException>();
        negativeCommission.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void FailurePackage_CarriesTheSeedManifestAndReproductionInstruction()
    {
        var scenario = SyntheticScenarioGenerator.Generate(Canonical);
        var directory = Path.Combine(Path.GetTempPath(), "meridian-synthetic-evidence-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = SyntheticScenarioEvidence.WriteFailure(scenario, "Example/Test", new InvalidOperationException("cash differed by 0.01"), directory);

            path.Should().StartWith(directory);
            var text = File.ReadAllText(path);
            text.Should().Contain("SYNTHETIC DATA")
                .And.Contain($"{SyntheticScenarioEvidence.SeedOverrideVariable}={Canonical.Seed}")
                .And.Contain(scenario.Manifest.ScenarioDigest)
                .And.Contain("cash differed by 0.01");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
