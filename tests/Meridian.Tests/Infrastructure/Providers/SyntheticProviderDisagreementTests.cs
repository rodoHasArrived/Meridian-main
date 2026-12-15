using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Testing.SyntheticFinance;
using NSubstitute;
using Serilog;
using Xunit;

namespace Meridian.Tests.Providers;

/// <summary>
/// Drives <see cref="CrossProviderValidator"/> with two generated provider histories whose
/// differences are planned in advance. The expected discrepancy count is read from the fault
/// plan and each planned difference's size, both computed by the generator from the closes it
/// wrote — never by the validator under test.
/// </summary>
public sealed class SyntheticProviderDisagreementTests
{
    private static readonly SyntheticScenarioSpec Spec = new(
        "provider-disagreement", 31_337UL, new DateOnly(2026, 4, 6), SessionCount: 120, InstrumentCount: 3, TradeCount: 0,
        IncludeSplit: false, IncludeDividend: false,
        Faults: new SyntheticFaultPlan(ProviderCloseDisagreements: 7, DisagreementBasisPoints: 150, ProviderRoundingDifferences: 9, ProviderMissingSessions: 5));

    public static IEnumerable<object[]> Seeds()
        => SyntheticScenarioEvidence.Seeds([31_337UL, 1UL, 2UL, 3UL, 5UL, 8UL])
            .Select(seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task EveryPlannedMaterialDisagreement_IsCounted_AndNothingElse(ulong seed)
    {
        var scenario = SyntheticScenarioGenerator.Generate(Spec with { Seed = seed });
        var policy = new CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 1.0, BackfillBarsToCompare: null);

        foreach (var instrument in scenario.Instruments)
        {
            var symbol = instrument.Symbol;
            var expected = scenario.PlannedDiscrepancies.Count(p =>
                p.Symbol == symbol && p.RelativeDifference is { } relative && relative > 0.01m);
            var found = await Validate(scenario, symbol, policy);

            found.Should().Be(expected,
                "material disagreements exceed 1%, one-cent rounding differences do not, and a missing observation is unavailable rather than a zero price " +
                $"(seed {seed}, {symbol}; reproduce with {SyntheticScenarioEvidence.SeedOverrideVariable}={seed})");
        }

        scenario.PlannedDiscrepancies.Count(p => p.RelativeDifference > 0.01m).Should().Be(7,
            "every material disagreement is planned above the tolerance and every rounding difference below it");
    }

    [Fact]
    public async Task ToleranceAboveTheDisagreementSize_FindsNothing()
    {
        var scenario = SyntheticScenarioGenerator.Generate(Spec);
        var policy = new CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 2.0, BackfillBarsToCompare: null);

        foreach (var instrument in scenario.Instruments)
            (await Validate(scenario, instrument.Symbol, policy)).Should().Be(0, "150 bp disagreements are inside a 2% tolerance");
    }

    [Fact]
    public async Task FixtureE_HundredVersusHundredOnePointFive_IsOneDiscrepancyAtOnePercent()
    {
        // Reference 100.00, secondary 101.50: relative difference 1.50 / 100.00 = 1.5% > 1%.
        var day = new DateOnly(2026, 2, 2);
        var reference = new[] { new HistoricalBar("ZZSYN901", day, 100m, 100m, 100m, 100.00m, 1_000,
            SyntheticScenario.ReferenceProvider, PriceBasis: HistoricalPriceBasis.Raw) };
        var secondary = new[] { new HistoricalBar("ZZSYN901", day, 100m, 101.50m, 100m, 101.50m, 1_000,
            SyntheticScenario.SecondaryProvider, PriceBasis: HistoricalPriceBasis.Raw) };

        (await Validate(reference, secondary, new CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 1.0, BackfillBarsToCompare: null))).Should().Be(1);
        (await Validate(reference, secondary, new CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 1.5, BackfillBarsToCompare: null))).Should().Be(0,
            "exactly 1.5% is not above a 1.5% tolerance");
    }

    private static Task<int> Validate(SyntheticScenario scenario, string symbol, CrossProviderTolerancePolicy policy)
        => Validate(ToBars(scenario.ReferenceBars[symbol], SyntheticScenario.ReferenceProvider),
            ToBars(scenario.SecondaryBars[symbol], SyntheticScenario.SecondaryProvider), policy);

    private static async Task<int> Validate(IReadOnlyList<HistoricalBar> reference, IReadOnlyList<HistoricalBar> secondary, CrossProviderTolerancePolicy policy)
    {
        var source = Substitute.For<IHistoricalDataProvider>();
        source.Name.Returns(SyntheticScenario.ReferenceProvider);
        var comparison = Substitute.For<IHistoricalDataProvider>();
        comparison.Name.Returns(SyntheticScenario.SecondaryProvider);
        comparison.GetDailyBarsAsync(reference[0].Symbol, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(secondary);
        var validator = new CrossProviderValidator(
            [source, comparison],
            (symbol, _, _) => Task.FromResult(symbol),
            Log.Logger,
            () => policy);
        return (await validator.ValidateAsync(reference, reference[0].Symbol, null, null, SyntheticScenario.ReferenceProvider, CancellationToken.None))
            .Discrepancies;
    }

    private static IReadOnlyList<HistoricalBar> ToBars(IReadOnlyList<SyntheticBar> bars, string source)
        => bars.Select((b, i) => new HistoricalBar(b.Symbol, b.Session, b.Open, b.High, b.Low, b.Close, b.Volume, source, i,
            PriceBasis: HistoricalPriceBasis.Raw)).ToArray();
}
