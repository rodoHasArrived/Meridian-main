using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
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
