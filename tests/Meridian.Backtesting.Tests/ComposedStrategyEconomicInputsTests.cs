using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Strategies.Artifacts;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Backtesting.Tests;

public sealed class ComposedStrategyEconomicInputsTests
{
    private static readonly string Receipt = new('a', 64);

    private static StrategyDefinition Definition(string units = "Percent") => new()
    {
        Name = "Vintage research",
        Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
        Series = [new() { Name = "macro", EconomicInput = new(Receipt, units, 90) },
            new() { Name = "regime", Expression = "macro >= 5" }]
    };

    private static FredEconomicDataset Dataset(FredEconomicAcquisitionMode mode = FredEconomicAcquisitionMode.AllVintages)
    {
        var from = new DateOnly(2020, 1, 1);
        var through = new DateOnly(2020, 2, 28);
        var observation = new DateOnly(2020, 1, 31);
        FredEconomicEvidence evidence = new("{}", new string('b', 64));
        return new(new("DFF", from, through, mode, through),
            new DateTimeOffset(2020, 3, 1, 0, 0, 0, TimeSpan.Zero),
            [new(new(2020, 2, 1), through, 1, "Percent", "Monthly", "Not Seasonally Adjusted",
                [new(observation, new(2020, 2, 15), new(2020, 2, 19), "5.5", 5.5m),
                 new(observation, new(2020, 2, 20), new(2020, 2, 24), "4", 4m),
                 new(observation, new(2020, 2, 25), through, "3", 3m)], evidence, [evidence])]);
    }

    [Fact]
    public void RetainedRevisions_AreAdmittedOnlyAfterConservativeInformationCutoff()
    {
        var datasets = new Dictionary<string, FredEconomicDataset> { [Receipt] = Dataset() };
        var strategy = new ComposedStrategy(Definition(), economicDatasets: datasets);
        var replay = new ComposedStrategy(Definition(), economicDatasets: datasets);
        Run(strategy);
        Run(replay);
        strategy.Symbols.Should().Equal("XYZ");
        double? Value(int day) => strategy.Journal.Single(row => row.Date == new DateOnly(2020, 2, day)).Series["macro"];
        Value(16).Should().BeNull();
        Value(17).Should().Be(5.5);
        Value(21).Should().Be(5.5);
        Value(22).Should().Be(4);
        Value(27).Should().Be(3);
        strategy.JournalToCsv().Should().Be(replay.JournalToCsv());
    }

    [Fact]
    public void MissingEvidenceAndIncompatibleUnits_CannotBecomeLatestValues()
    {
        var missing = () => new ComposedStrategy(Definition());
        missing.Should().Throw<StrategyDefinitionException>();
        var incompatible = () => new ComposedStrategy(Definition("Fraction"),
            economicDatasets: new Dictionary<string, FredEconomicDataset> { [Receipt] = Dataset() });
        incompatible.Should().Throw<StrategyDefinitionException>();
        var latest = () => new ComposedStrategy(Definition(),
            economicDatasets: new Dictionary<string, FredEconomicDataset> { [Receipt] = Dataset(FredEconomicAcquisitionMode.LatestAvailable) });
        latest.Should().Throw<StrategyDefinitionException>();
    }

    [Fact]
    public void EconomicQualification_RequiresCompleteExactReceiptAndPolicy()
    {
        var connector = new FredEconomicConnectorBinding("connection-" + new string('a', 24),
            "runtime-" + new string('b', 24), "Test");
        var complete = new StrategyBuilderEconomicInputEvidence("macro", Receipt, "Percent", 90, connector,
            FredEconomicInformationAdmission.PolicyId, 5, 0, new DateOnly(2020, 2, 27), new string('c', 64));
        StrategyBuilderEconomicEvidence.QualificationGap(Definition(), [complete]).Should().BeNull();
        StrategyBuilderEconomicEvidence.QualificationGap(Definition(), null).Should().NotBeNull();
        StrategyBuilderEconomicEvidence.QualificationGap(Definition(), [complete with { UnavailableDays = 1 }]).Should().NotBeNull();
        StrategyBuilderEconomicEvidence.QualificationGap(Definition(), [complete with { ReceiptSha256 = new string('d', 64) }]).Should().NotBeNull();
        StrategyBuilderEconomicEvidence.QualificationGap(Definition(), [complete with { AdmissionPolicy = "unknown" }]).Should().NotBeNull();
        StrategyBuilderEconomicEvidence.QualificationGap(Definition(), [complete with { Connector = connector with { RuntimeRevision = "" } }]).Should().NotBeNull();
    }

    [Fact]
    public void ComposedResearchIdentity_IsScopedAndBindsExactEconomicDefinition()
    {
        var definition = Definition();
        var a = StrategyArtifact.FromComposedResearch("tenant-a", "company", "definition", definition);
        var b = StrategyArtifact.FromComposedResearch("tenant-a", "company", "definition", Definition());
        a.Route.Should().Be(StrategyAuthoringRoute.ComposedResearch);
        a.ComputeId().Should().Be(b.ComputeId());
        a.StrategyId.Should().StartWith(StrategyArtifact.ComposedResearchPrefix);
        a.ComputeId().Should().NotBe(StrategyArtifact.FromComposedResearch("tenant-b", "company", "definition", definition).ComputeId());
        definition.Series[0].EconomicInput = new(new string('e', 64), "Percent", 90);
        a.ComputeId().Should().NotBe(StrategyArtifact.FromComposedResearch("tenant-a", "company", "definition", definition).ComputeId());
    }

    private static void Run(ComposedStrategy strategy)
    {
        var context = new ScriptedBacktestContext(25000m, ["XYZ"]);
        strategy.Initialize(context);
        for (var date = new DateOnly(2020, 2, 14); date <= new DateOnly(2020, 2, 27); date = date.AddDays(1))
        {
            context.CurrentDate = date;
            context.SetPrice("XYZ", 100m);
            strategy.OnBar(new HistoricalBar("XYZ", date, 100m, 100m, 100m, 100m, 1000, "test"), context);
            strategy.OnDayEnd(date, context);
        }
    }
}
