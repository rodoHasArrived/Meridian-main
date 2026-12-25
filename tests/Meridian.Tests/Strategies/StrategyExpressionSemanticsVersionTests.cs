using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Strategies.Artifacts;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A Strategy Builder definition declares which expression rules it is evaluated under. A
/// definition without the declaration is <c>builder-v1</c> and keeps its bytes, revision and
/// research identity; an <c>aligned-v2</c> definition hashes differently everywhere research is
/// counted, so runs under the two are never mistaken for one another.
/// </summary>
public sealed class StrategyExpressionSemanticsVersionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-semantics-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AbsentVersion_IsBuilderV1_AndSerializesExactlyAsBefore()
    {
        var legacy = StrategyDefinitionExamples.MeanReversionDip("XYZ");
        var json = StrategyDefinitionJson.Serialize(legacy);

        json.Should().NotContain("expressionSemantics", "a definition without a version writes the same bytes it always did");
        StrategyExpressionSemanticsVersion.Of(legacy).Should().Be(StrategyExpressionSemantics.BuilderV1);
        foreach (var spelling in new[] { "builder-v1", "BUILDER-V1", " builder-v1 ", "" })
        {
            var explicitV1 = legacy with { ExpressionSemantics = spelling };
            StrategyDefinitionJson.Serialize(explicitV1).Should().Be(json, $"'{spelling}' is the same semantics as no version");
            StrategyDefinitionStore.ComputeRevision(explicitV1).Should().Be(StrategyDefinitionStore.ComputeRevision(legacy));
        }

        StrategyDefinitionJson.Parse(json).ExpressionSemantics.Should().BeNull();
    }

    [Fact]
    public void AlignedV2_IsPartOfTheRevisionFingerprintArtifactAndTrialKey()
    {
        var v1 = StrategyDefinitionExamples.MeanReversionDip("XYZ");
        var v2 = v1 with { ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2 };
        var v2Spelt = v1 with { ExpressionSemantics = "Aligned-V2" };

        StrategyDefinitionJson.Serialize(v2).Should().Contain("\"expressionSemantics\": \"aligned-v2\"");
        StrategyDefinitionJson.Parse(StrategyDefinitionJson.Serialize(v2)).ExpressionSemantics.Should().Be("aligned-v2");

        StrategyDefinitionStore.ComputeRevision(v2).Should().NotBe(StrategyDefinitionStore.ComputeRevision(v1));
        StrategyDefinitionStore.ComputeRevision(v2Spelt).Should().Be(StrategyDefinitionStore.ComputeRevision(v2));
        StrategyDefinitionStore.ComputeEconomicFingerprint(v2).Should().NotBe(StrategyDefinitionStore.ComputeEconomicFingerprint(v1),
            "the same text evaluated under other rules is a different strategy");

        var artifactV1 = StrategyArtifact.FromComposedResearch("tenant", "company", "dip", v1);
        var artifactV2 = StrategyArtifact.FromComposedResearch("tenant", "company", "dip", v2);
        artifactV2.StrategyId.Should().Be(artifactV1.StrategyId, "the research identity is the saved definition");
        artifactV2.SourceRevision.Should().NotBe(artifactV1.SourceRevision);
        artifactV2.ComposedDefinitionJson.Should().Contain("aligned-v2");
        artifactV1.ComposedDefinitionJson.Should().NotContain("expressionSemantics");

        var from = new DateOnly(2024, 1, 2);
        var to = new DateOnly(2024, 6, 28);
        StrategyBuilderTrialLedger.TrialKey(new StrategyBuilderBacktestRequest(v2, from, to))
            .Should().NotBe(StrategyBuilderTrialLedger.TrialKey(new StrategyBuilderBacktestRequest(v1, from, to)),
                "a v2 run is another trial, not a repeat of the v1 one");
    }

    [Fact]
    public async Task Store_KeepsTheVersion_AndALegacyFileStaysUnversioned()
    {
        var store = new StrategyDefinitionStore(_root);
        var v1 = StrategyDefinitionExamples.MeanReversionDip("XYZ");
        var v2 = v1 with { Name = "Dip v2", ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2 };

        var (_, savedV1) = await store.SaveAsync("tenant", "company", "tester", v1 with { ExpressionSemantics = "builder-v1" }, "dip", null);
        var (_, savedV2) = await store.SaveAsync("tenant", "company", "tester", v2, "dip-v2", null);

        savedV1!.Revision.Should().Be(StrategyDefinitionStore.ComputeRevision(v1), "an explicit builder-v1 is stored as no version");
        var reopenedV1 = await store.GetAsync("tenant", "company", "dip");
        var reopenedV2 = await store.GetAsync("tenant", "company", "dip-v2");
        reopenedV1!.Definition.ExpressionSemantics.Should().BeNull();
        reopenedV2!.Definition.ExpressionSemantics.Should().Be("aligned-v2");
        reopenedV2.Revision.Should().Be(savedV2!.Revision).And.Be(StrategyDefinitionStore.ComputeRevision(reopenedV2.Definition));
        File.ReadAllText(Directory.EnumerateFiles(_root, "dip.json", SearchOption.AllDirectories).Single())
            .Should().NotContain("expressionSemantics");
    }

    [Fact]
    public void UnknownVersion_IsAnErrorAtItsPath()
    {
        var diagnostics = StrategyDefinitionValidator.Validate(
            StrategyDefinitionExamples.MeanReversionDip() with { ExpressionSemantics = "aligned-v3" });

        diagnostics.Should().ContainSingle(item => item.Severity == StrategyDiagnosticSeverity.Error)
            .Which.Should().BeEquivalentTo(new { Path = "expressionSemantics" });
        diagnostics.Single(item => item.Severity == StrategyDiagnosticSeverity.Error).Message
            .Should().Contain("'aligned-v3'").And.Contain("builder-v1").And.Contain("aligned-v2");
    }

    [Fact]
    public void AlignedV2_RefusesANumericGate_ThatBuilderV1Accepts()
    {
        var v1 = StrategyDefinitionExamples.MeanReversionDip();
        StrategyDefinitionValidator.IsRunnable(StrategyDefinitionValidator.Validate(v1)).Should().BeTrue();

        var diagnostics = StrategyDefinitionValidator.Validate(v1 with { ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2 });

        diagnostics.Where(item => item.Severity == StrategyDiagnosticSeverity.Error).Should().ContainSingle()
            .Which.Should().Match<StrategyDefinitionDiagnostic>(item =>
                item.Path == "rules[0].filters[0].require" && item.Message.Contains("\"(X.traded) != 0\""));
    }

    [Fact]
    public void AlignedV2_ExplicitComparisons_Compile_AndTheFunctionsAreFlaggedAsBuilderOnly()
    {
        var definition = Upgraded(StrategyDefinitionExamples.MeanReversionDip());

        var diagnostics = StrategyDefinitionValidator.Validate(definition);

        StrategyDefinitionValidator.IsRunnable(diagnostics).Should().BeTrue();
        diagnostics.Should().ContainSingle(item => item.Message.StartsWith("Not portable", StringComparison.Ordinal))
            .Which.Should().Match<StrategyDefinitionDiagnostic>(item =>
                item.Path == "series[0].expression" && item.Message.Contains("function zscore()"));
    }

    [Fact]
    public void AlignedV2_AConditionSeries_GatesButIsNotANumber()
    {
        var definition = new StrategyDefinition
        {
            Name = "Typed series",
            ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2,
            Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
            Series =
            [
                new() { Name = "up", Expression = "X.close > 1" },
                new() { Name = "level", Expression = "X.close * 2" },
                new() { Name = "since_up", Expression = "days_since(up)" },
                new() { Name = "since_level", Expression = "days_since(level)" }
            ],
            Rules =
            [
                new()
                {
                    Name = "r",
                    Entry = "up && since_up == 0",
                    Notional = "up * 100",
                    Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                    Exits = [new() { Reason = "down", When = "!up" }]
                }
            ]
        };

        var errors = StrategyDefinitionValidator.Validate(definition).Where(item => item.Severity == StrategyDiagnosticSeverity.Error).ToArray();

        errors.Select(item => item.Path).Should().BeEquivalentTo("series[3].expression", "rules[0].notional");
        errors.Single(item => item.Path == "series[3].expression").Message.Should().Contain("condition of 'days_since' needs true/false");
        errors.Single(item => item.Path == "rules[0].notional").Message.Should().Contain("'*' needs a number");
        StrategyDefinitionValidator.Validate(definition with { ExpressionSemantics = null })
            .Should().NotContain(item => item.Severity == StrategyDiagnosticSeverity.Error, "builder-v1 treats every value as a number");
    }

    [Fact]
    public void AlignedV2_WarnsWhenAHaltOrExitOrHasALeftSideThatCanBeMissing()
    {
        var definition = new StrategyDefinition
        {
            Name = "Risk gates",
            ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2,
            Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
            Series = [new() { Name = "avg", Expression = "mean(X.close, 3, 3)" }],
            Rules =
            [
                new()
                {
                    Name = "r",
                    Entry = "avg > 1 || X.close > 0",
                    Notional = "1000",
                    Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                    Exits =
                    [
                        new() { Reason = "stop", When = "avg < 5 || holding_days >= 20" },
                        new() { Reason = "safe", When = "coalesce(avg < 5, false) || holding_days >= 20" }
                    ]
                }
            ],
            Halts = [new() { Reason = "drawdown", When = "avg > 1000 || drawdown < -0.2" }]
        };

        var diagnostics = StrategyDefinitionValidator.Validate(definition);
        var warnings = diagnostics.Where(item => item.Message.StartsWith("Under aligned-v2, '||'", StringComparison.Ordinal)).ToArray();

        StrategyDefinitionValidator.IsRunnable(diagnostics).Should().BeTrue();
        warnings.Select(item => item.Path).Should().BeEquivalentTo("rules[0].exits[0].when", "halts[0].when");
        warnings.Single(item => item.Path == "halts[0].when").Message
            .Should().Contain("'avg > 1000' is missing").And.Contain("this halt").And.Contain("coalesce(avg > 1000, false)");
        warnings.Single(item => item.Path == "rules[0].exits[0].when").Message.Should().Contain("this exit");
        StrategyDefinitionValidator.Validate(definition with { ExpressionSemantics = null })
            .Should().NotContain(item => item.Message.StartsWith("Under aligned-v2", StringComparison.Ordinal),
                "builder-v1 fires a || on either side, so nothing changes for it");
    }

    [Fact]
    public void AlignedV2_RefusesAParameterTooSmallForDecimal()
    {
        var definition = new StrategyDefinition
        {
            Name = "Tiny",
            ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2,
            Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
            Parameters = new Dictionary<string, double> { ["eps"] = 1e-30, ["zero"] = 0d },
            Series = [new() { Name = "positive", Expression = "X.close > eps" }, new() { Name = "nonnegative", Expression = "X.close >= zero" }]
        };

        var errors = StrategyDefinitionValidator.Validate(definition).Where(item => item.Severity == StrategyDiagnosticSeverity.Error).ToArray();

        errors.Should().ContainSingle().Which.Should().Match<StrategyDefinitionDiagnostic>(item =>
            item.Path == "series[0].expression" && item.Message.Contains("too small for aligned-v2 decimal arithmetic"));
        StrategyDefinitionValidator.Validate(definition with { ExpressionSemantics = null })
            .Should().NotContain(item => item.Severity == StrategyDiagnosticSeverity.Error, "builder-v1 holds the value as a double");
    }

    [Fact]
    public void AlignedV2_TheDefaultRebalanceGate_IsNotReportedAsNotPortable()
    {
        var definition = new StrategyDefinition
        {
            Name = "Rebalance",
            ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2,
            Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
            Rebalances =
            [
                new() { Name = "default", Targets = [new() { Instrument = "X", Weight = "0.5" }] },
                new() { Name = "written", When = " TRUE ", Targets = [new() { Instrument = "X", Weight = "0.5" }] },
                new() { Name = "combined", When = "true && X.close > 0", Targets = [new() { Instrument = "X", Weight = "0.5" }] }
            ]
        };
        new RebalanceRule().When.Should().Be("true", "this test covers the default gate");

        var portability = StrategyDefinitionValidator.Validate(definition)
            .Where(item => item.Message.StartsWith("Not portable", StringComparison.Ordinal)).ToArray();

        portability.Should().ContainSingle().Which.Path.Should().Be("rebalances[2].when");
        portability[0].Message.Should().Contain("covers operators and literals only");
    }

    /// <summary>The dip buyer with its one numeric gate written as a comparison, under aligned-v2.</summary>
    internal static StrategyDefinition Upgraded(StrategyDefinition definition) => definition with
    {
        ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2,
        Rules = [.. definition.Rules.Select(rule => rule with
        {
            Filters = [.. rule.Filters.Select(filter => filter with { Require = filter.Require == "X.traded" ? "X.traded == 1" : filter.Require })]
        })]
    };
}
