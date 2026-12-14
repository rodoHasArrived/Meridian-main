using FluentAssertions;
using Meridian.Testing.SyntheticFinance;

namespace Meridian.Backtesting.Tests.SyntheticFinance;

/// <summary>
/// Fault-detection coverage over generated worlds. Every fault kind is injected into each seeded
/// world, the faulted world runs through the real portfolio and ledger, and the outcome must equal
/// the one recorded in <see cref="ExpectedOutcomes"/> for every seed. The map is the evidence of
/// which layer catches which inconsistency today; it is not a claim that the layer is sufficient.
/// </summary>
public sealed class SyntheticFaultDetectionCoverageTests
{
    private static readonly DateOnly Start = new(2026, 1, 5);

    /// <summary>
    /// Generated worlds have no financing, so the financing faults never apply to them. Every
    /// other fault changes cash, position or value. Only the inverted commission trips a production
    /// control; the rest leave a self-consistent portfolio and ledger that only the independent
    /// expectation catches.
    /// </summary>
    internal static readonly IReadOnlyDictionary<SyntheticFinancialFaultKind, SyntheticFaultOutcome> ExpectedOutcomes =
        new Dictionary<SyntheticFinancialFaultKind, SyntheticFaultOutcome>
        {
            [SyntheticFinancialFaultKind.DuplicateFillDelivery] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.DroppedFill] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.DuplicateDividendDelivery] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.MissingDividend] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.DuplicateSplitDelivery] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            // ProcessFill accepts a negative commission and credits it to cash, but the ledger posts
            // commission only when it is positive, so the production ledger-integrity check reports
            // the cash disagreement.
            [SyntheticFinancialFaultKind.CommissionSignInverted] = SyntheticFaultOutcome.DetectedByProductionControl,
            [SyntheticFinancialFaultKind.StaleFinalMark] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
            [SyntheticFinancialFaultKind.MisidentifiedInstrument] = SyntheticFaultOutcome.DetectedByIndependentExpectation,
        };

    public static IEnumerable<object[]> Seeds()
        => SyntheticScenarioEvidence.Seeds(Enumerable.Range(1, 8).Select(i => (ulong)i * 104_729UL))
            .Select(seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void EveryFault_HasItsRecordedOutcome_OnEverySeed(ulong seed)
    {
        var scenario = Generate(seed);
        var world = SyntheticWorld.FromScenario(scenario);

        try
        {
            var clean = SyntheticWorldHarness.Run(world);
            clean.ControlFindings.Should().BeEmpty("the clean world must not raise findings, or a faulted one proves nothing");
            SyntheticExpectationComparer.Differences(clean.Book, SyntheticPortfolioOracle.Evaluate(world)).Should().BeEmpty();

            var detections = new List<SyntheticFaultDetection>();
            foreach (var kind in SyntheticFaultInjector.AllKinds)
            {
                var faulted = SyntheticFaultInjector.TryInject(world, kind);
                if (!ExpectedOutcomes.TryGetValue(kind, out var expected))
                {
                    faulted.Should().BeNull("{0} needs inputs generated worlds do not contain", kind);
                    continue;
                }

                faulted.Should().NotBeNull("seed {0} generates the activity {1} needs", seed, kind);
                var detection = SyntheticWorldHarness.Detect(faulted!);
                detections.Add(detection);
                detection.Outcome.Should().Be(expected,
                    "fault {0} on {1}: findings [{2}], differences [{3}]", kind, faulted!.Target,
                    string.Join("; ", detection.ProductionFindings), string.Join("; ", detection.ExpectationDifferences));
            }

            detections.Should().NotContain(d => d.Outcome == SyntheticFaultOutcome.Undetected);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var path = SyntheticScenarioEvidence.WriteFailure(scenario, nameof(EveryFault_HasItsRecordedOutcome_OnEverySeed), ex);
            throw new InvalidOperationException($"Synthetic fault coverage failed for seed {seed}; reproduction package: {path}", ex);
        }
    }

    [Fact]
    public void DuplicateDeliveries_KeepTheirIdentity_SoAnIdempotentConsumerCouldRecogniseThem()
    {
        var world = SyntheticWorld.FromScenario(Generate(104_729UL));

        var fill = SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.DuplicateFillDelivery)!;
        fill.Faulted.Activity.OfType<SyntheticTrade>().GroupBy(t => t.FillId).Should().Contain(g => g.Count() == 2);
        fill.Faulted.Activity.Should().HaveCount(world.Activity.Count + 1);
        fill.Faulted.Activity.Select(a => a.Sequence).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();

        var dividend = SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.DuplicateDividendDelivery)!;
        dividend.Faulted.Activity.OfType<SyntheticCashDividend>().GroupBy(d => d.CorporateActionId).Should().Contain(g => g.Count() == 2);

        var split = SyntheticFaultInjector.TryInject(world, SyntheticFinancialFaultKind.DuplicateSplitDelivery)!;
        split.Faulted.Activity.OfType<SyntheticSplit>().GroupBy(s => s.CorporateActionId).Should().Contain(g => g.Count() == 2);
    }

    [Fact]
    public void Injection_IsDeterministic_AndAlwaysChangesTheInputs()
    {
        var first = SyntheticWorld.FromScenario(Generate(209_458UL));
        var second = SyntheticWorld.FromScenario(Generate(209_458UL));
        first.ContentDigest().Should().Be(second.ContentDigest());
        first.Origin.Should().Be("generated:" + Generate(209_458UL).Manifest.ScenarioDigest);

        foreach (var kind in ExpectedOutcomes.Keys)
        {
            var a = SyntheticFaultInjector.TryInject(first, kind)!;
            var b = SyntheticFaultInjector.TryInject(second, kind)!;
            a.Faulted.ContentDigest().Should().Be(b.Faulted.ContentDigest(), "{0} picks the same target every time", kind);
            a.Target.Should().Be(b.Target);
            a.Faulted.ContentDigest().Should().NotBe(first.ContentDigest(), "{0} must change the world", kind);
        }
    }

    [Fact]
    public void CoverageMap_RendersEveryDetection_WithTheSyntheticBanner()
    {
        var worlds = new[]
        {
            SyntheticWorld.FromScenario(Generate(104_729UL)),
            SyntheticCanonicalWorlds.LeveragedEquity(),
        };
        var detections = worlds
            .SelectMany(world => SyntheticFaultInjector.AllKinds.Select(kind => SyntheticFaultInjector.TryInject(world, kind)))
            .Where(faulted => faulted is not null)
            .Select(faulted => SyntheticWorldHarness.Detect(faulted!))
            .ToArray();

        var markdown = SyntheticFaultCoverageMap.ToMarkdown("Synthetic fault-detection coverage", detections);

        markdown.Should().StartWith("<!-- SYNTHETIC DATA");
        detections.Should().HaveCount(ExpectedOutcomes.Count + SyntheticLeveragedWorldTests.ExpectedOutcomes.Count);
        foreach (var detection in detections)
            markdown.Should().Contain($"| {detection.World} | {detection.Kind} |");

        var directory = Environment.GetEnvironmentVariable(SyntheticScenarioEvidence.ArtifactDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"synthetic-fault-coverage-{Guid.NewGuid():N}.md");
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(markdown);
        }
    }

    private static SyntheticScenario Generate(ulong seed)
        => SyntheticScenarioGenerator.Generate(new SyntheticScenarioSpec(
            "fault-coverage", seed, Start, SessionCount: 60, InstrumentCount: 4, TradeCount: 40));
}
