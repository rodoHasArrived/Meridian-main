using FluentAssertions;
using Meridian.Backtesting.Interop;
using Xunit;
using static Meridian.Backtesting.Tests.Interop.EngineScenarioFixtures;

namespace Meridian.Backtesting.Tests.Interop;

public sealed class EngineRunManifestTests
{
    private static readonly DateTimeOffset RecordedAt = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

    private static EngineRunManifest Manifest(EngineScenario scenario, EngineRunResult result)
        => EngineRunManifest.Create("run", scenario, result, ExternalComponentCatalog.NautilusTrader, "test", RecordedAt);

    private static EngineRunResult Run(EngineScenario scenario, string version = NautilusWorkerOptions.SupportedEngineVersion)
        => ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose) with
        {
            Engine = new EngineIdentity(ExternalComponentCatalog.NautilusTrader.Id, version, NautilusWorkerClient.AdapterVersion)
        };

    [Fact]
    public void IdenticalInputsEngineAndAssumptions_AreAReproduction()
    {
        var scenario = RoundTrip();

        Manifest(scenario, Run(scenario)).ReproducedBy(Manifest(scenario, Run(scenario))).Should().BeTrue();
    }

    [Fact]
    public void EngineVersionChange_IsADifferentExperimentEvenWithIdenticalNumbers()
    {
        var scenario = RoundTrip();
        var before = Manifest(scenario, Run(scenario));
        var after = Manifest(scenario, Run(scenario, "1.232.0"));

        after.ResultContentHash.Should().Be(before.ResultContentHash);
        after.IsSameExperimentAs(before).Should().BeFalse();
        after.ReproducedBy(before).Should().BeFalse();
    }

    [Fact]
    public void DatasetChange_ChangesScenarioHashAndExperiment()
    {
        var scenario = RoundTrip();
        var edited = scenario with { Bars = [.. scenario.Bars.Take(3), scenario.Bars[3] with { Close = 101.11m }] };

        edited.ContentHash().Should().NotBe(scenario.ContentHash());
        Manifest(edited, Run(edited)).IsSameExperimentAs(Manifest(scenario, Run(scenario))).Should().BeFalse();
    }

    [Fact]
    public void AssumptionChange_ChangesExperiment()
    {
        var scenario = RoundTrip();
        var result = Run(scenario);
        var changed = result with
        {
            EffectiveAssumptions = new Dictionary<string, string>(result.EffectiveAssumptions) { [EngineAssumptionKeys.FeePerUnit] = "0.01" }
        };

        Manifest(scenario, changed).IsSameExperimentAs(Manifest(scenario, result)).Should().BeFalse();
    }

    [Fact]
    public void ScenarioHash_IgnoresTrailingZeroFormatting()
    {
        var scenario = RoundTrip();
        var reformatted = scenario with { StartingCash = 100_000.00m, PerUnitCommission = 0.0050m };

        reformatted.ContentHash().Should().Be(scenario.ContentHash());
    }
}
