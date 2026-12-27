using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// The readiness review reads retained research for the revision now saved, the revision
/// comparison says why earlier research does not carry over, and the store vouches only for
/// records it can read intact. Every record here is written out by hand, so the expected
/// standing of each requirement follows from the figures in the test, not from running a backtest.
/// </summary>
public sealed class StrategyBuilderEvidenceReviewTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly StrategyDefinition Definition = StrategyDefinitionExamples.PreferredPairRotation();
    private static readonly StrategyBuilderSavedDefinition Saved = new(
        "pair", StrategyDefinitionStore.ComputeRevision(Definition), Now.AddDays(-30), "researcher", Definition);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"builder-evidence-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public void EconomicFingerprint_IgnoresLabels_AndChangesWithAnythingTheStrategyTrades()
    {
        var fingerprint = StrategyDefinitionStore.ComputeEconomicFingerprint(Definition);
        var relabelled = Definition with { Name = "Renamed", Description = "Reworded", Version = "7" };
        var retuned = Definition with { Parameters = new Dictionary<string, double>(Definition.Parameters) { ["entry_z"] = 99d } };

        StrategyDefinitionStore.ComputeRevision(relabelled).Should().NotBe(Saved.Revision);
        StrategyDefinitionStore.ComputeEconomicFingerprint(relabelled).Should().Be(fingerprint);
        StrategyDefinitionStore.ComputeEconomicFingerprint(retuned).Should().NotBe(fingerprint);
        StrategyDefinitionStore.ComputeEconomicFingerprint(Definition with { AllowShort = !Definition.AllowShort }).Should().NotBe(fingerprint);
        StrategyDefinitionStore.ComputeEconomicFingerprint(
            Definition with { Instruments = [Definition.Instruments[0] with { Symbol = "OTHER" }, .. Definition.Instruments.Skip(1)] })
            .Should().NotBe(fingerprint);
    }

    [Fact]
    public void Changes_NameEachDifference_AndSayWhichOnesAreOnlyLabels()
    {
        var rules = Definition.Rules;
        rules.Count.Should().BeGreaterThanOrEqualTo(2, "the example rotates in both directions");
        var current = Definition with
        {
            Version = "2",
            Parameters = new Dictionary<string, double>(Definition.Parameters.Where(pair => pair.Key != "max_hold_days")) { ["entry_z"] = 3d, ["new_knob"] = 1.5 },
            Instruments = [Definition.Instruments[0] with { Symbol = "SWAPPED" }, .. Definition.Instruments.Skip(1)],
            Rules = [rules[1], rules[0], .. rules.Skip(2)],
            MaxOpenTrades = Definition.MaxOpenTrades + 1
        };

        var changes = StrategyDefinitionChanges.Between(Definition, current);

        changes.Should().BeEquivalentTo(new StrategyDefinitionChange[]
        {
            new("labels", "The version label changed.", Economic: false),
            new("parameters", FormattableString.Invariant($"entry_z changed from {Definition.Parameters["entry_z"]:R} to 3.")),
            new("parameters", "new_knob added with value 1.5."),
            new("parameters", "max_hold_days removed."),
            new("instruments", $"{Definition.Instruments[0].Alias} changed."),
            new("trade rules", "The order changed."),
            new("settings", $"Most open trades changed from {Definition.MaxOpenTrades} to {Definition.MaxOpenTrades + 1}.")
        });
        StrategyDefinitionChanges.Between(Definition, Definition).Should().BeEmpty();

        var policy = Definition with { Data = new DataPolicy { MaxStaleDays = 5, ResetWindowsOnGap = false, RequireFreshPrices = true } };
        StrategyDefinitionChanges.Between(Definition, policy).Should().BeEquivalentTo(new StrategyDefinitionChange[]
        {
            new("data policy", "Stale-price limit changed from 3 to 5 days."),
            new("data policy", "Resetting windows on a gap changed from on to off."),
            new("data policy", "Requiring fresh prices changed from off to on.")
        });
        StrategyDefinitionStore.ComputeEconomicFingerprint(policy).Should().NotBe(StrategyDefinitionStore.ComputeEconomicFingerprint(Definition));
    }

    [Fact]
    public void Review_CompleteEvidenceWithNothingToQuestion_IsComplete()
    {
        var review = Reviewed(
            Backtest(ruleContribution: 400m, slippage: 5m),
            WalkForward(outOfSample: 150m),
            Cost(breakeven: 40m));

        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceComplete);
        review.Requirements.Where(requirement => requirement.Mandatory)
            .Should().OnlyContain(requirement => requirement.Status == StrategyBuilderReadinessStatus.Satisfied);
        Line(review, "cost-sensitivity").Detail.Should().Contain("40 bp").And.Contain("assumed 5 bp");
        Line(review, "selection").Status.Should().Be(StrategyBuilderReadinessStatus.Missing, "no sweep is on record, which is advisory");
        review.Authority.Should().Be(StrategyBuilderReadinessReview.AuthorityStatement);
    }

    [Theory]
    [InlineData("rules-lost", "rule-contribution")]
    [InlineData("oos-lost", "out-of-sample")]
    [InlineData("breakeven-inside-assumed", "cost-sensitivity")]
    [InlineData("data-findings", "data-quality")]
    public void Review_EvidenceThatRaisesAQuestion_IsCompleteButFlagged(string scenario, string flagged)
    {
        var review = Reviewed(
            Backtest(
                ruleContribution: scenario == "rules-lost" ? -25m : 400m,
                slippage: 5m,
                dataFindings: scenario == "data-findings" ? ["PCG-PA carried a stale price on 4 days."] : []),
            WalkForward(outOfSample: scenario == "oos-lost" ? -10m : 150m),
            // A break-even of 5 bp is no margin at all over the 5 bp the backtest charged.
            Cost(breakeven: scenario == "breakeven-inside-assumed" ? 5m : 40m));

        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.FindingsToReview);
        Line(review, flagged).Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        // Three advisory lines have nothing on record in this fixture: no sweep, no source comparison, no re-run.
        review.Requirements
            .Where(requirement => requirement.Id != flagged && requirement.Id is not ("selection" or "source-agreement" or "reproduction"))
            .Should().OnlyContain(requirement => requirement.Status == StrategyBuilderReadinessStatus.Satisfied);
    }

    [Fact]
    public void Review_WithoutASourceComparison_SaysSoAndLeavesTheOutcomeAlone()
    {
        var review = Reviewed(Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m));

        Line(review, "source-agreement").Should().BeEquivalentTo(new
        {
            Mandatory = false,
            Status = StrategyBuilderReadinessStatus.Missing,
            EvidenceIds = Array.Empty<string>()
        });
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceComplete, "the line is advisory, so a file without it reads as before");
        review.Requirements.Select(requirement => requirement.Id).Should().Equal(
            "definition", "thesis", "backtest", "rule-contribution", "out-of-sample", "cost-sensitivity", "selection",
            "data-quality", "assumptions", "source-agreement", "reproduction");
    }

    [Fact]
    public void Review_OneSource_IsAComparisonThatCouldNotBeMade_NotAgreement()
    {
        var sources = Sources(new StrategyBuilderSourceEvidence(10m, [Ran("ALPHA", 1_000m)], []));

        var review = Reviewed(Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m), sources);

        var line = Line(review, "source-agreement");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        line.Detail.Should().Be(
            "The comparison ran on one source only (ALPHA), so the result's dependence on its data source cannot be assessed. "
            + "This is not agreement between sources.");
        line.EvidenceIds.Should().Equal(sources.EvidenceId);
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.FindingsToReview);
    }

    [Theory]
    // BETA made two trades ALPHA did not and ended 150 lower, on the same side of zero.
    [InlineData("different-trades",
        "ALPHA and BETA made different trades: 1 trade only ALPHA made, 2 trades only BETA made and 6 both made; "
        + "2 of 250 shared days are disputed at 10 bp. BETA's net result is 150.00 below ALPHA's. "
        + "Only daily closes are compared, and agreement between sources does not show that either is correct.")]
    // The same six trades, but ALPHA ended at +1,000 and BETA at -200.
    [InlineData("net-sign",
        "ALPHA and BETA made the same 6 trades; 2 of 250 shared days are disputed at 10 bp. "
        + "BETA's net result is 1200.00 below ALPHA's. One run made money and the other lost it. "
        + "Only daily closes are compared, and agreement between sources does not show that either is correct.")]
    // Both ended up, 700 apart, but the rules added 400 on ALPHA and lost 300 on BETA.
    [InlineData("rule-sign",
        "ALPHA and BETA made the same 6 trades; 2 of 250 shared days are disputed at 10 bp. "
        + "BETA's net result is 700.00 below ALPHA's. The rules added value on one source and cost it on the other. "
        + "Only daily closes are compared, and agreement between sources does not show that either is correct.")]
    // ALPHA and BETA agree to the cent, and GAMMA could not be run at all.
    [InlineData("incomplete-coverage",
        "ALPHA and BETA made the same 6 trades; 0 of 250 shared days are disputed at 10 bp. The net result is the same. "
        + "GAMMA was not run: it holds no bars for at least one instrument. "
        + "Only daily closes are compared, and agreement between sources does not show that either is correct.")]
    [InlineData("failed",
        "ALPHA and BETA made the same 6 trades; 0 of 250 shared days are disputed at 10 bp. The net result is the same. "
        + "The run on GAMMA failed. "
        + "Only daily closes are compared, and agreement between sources does not show that either is correct.")]
    // BETA is the only source holding every instrument, so nothing was set against it.
    [InlineData("one-of-two-ran",
        "Only BETA could be run on its own bars, so the result's dependence on its data source cannot be assessed. "
        + "This is not agreement between sources. ALPHA was not run: it holds no bars for at least one instrument.")]
    public void Review_SourcesThatDisagreeOrCouldNotAllBeRun_NeedAReview(string scenario, string expected)
    {
        var study = scenario switch
        {
            "different-trades" => new StrategyBuilderSourceEvidence(10m, [Ran("ALPHA", 1_000m), Ran("BETA", 850m)],
                [Pair(StrategyBuilderProviderAgreement.DifferentTrades, onlyInFirst: 1, onlyInSecond: 2, netPnlDifference: -150m, disputedDays: 2)]),
            "net-sign" => new StrategyBuilderSourceEvidence(10m, [Ran("ALPHA", 1_000m), Ran("BETA", -200m)],
                [Pair(StrategyBuilderProviderAgreement.SameTradesDifferentResult, netPnlDifference: -1_200m, disputedDays: 2, netPnlSignDiffers: true)]),
            "rule-sign" => new StrategyBuilderSourceEvidence(10m, [Ran("ALPHA", 1_000m), Ran("BETA", 300m)],
                [Pair(StrategyBuilderProviderAgreement.SameTradesDifferentResult, netPnlDifference: -700m, disputedDays: 2, ruleContributionSignDiffers: true)]),
            "incomplete-coverage" => new StrategyBuilderSourceEvidence(10m,
                [Ran("ALPHA", 1_000m), Ran("BETA", 1_000m), new("GAMMA", StrategyBuilderProviderRunStatus.IncompleteCoverage)],
                [Pair(StrategyBuilderProviderAgreement.Identical)]),
            "failed" => new StrategyBuilderSourceEvidence(10m,
                [Ran("ALPHA", 1_000m), Ran("BETA", 1_000m), new("GAMMA", StrategyBuilderProviderRunStatus.Failed)],
                [Pair(StrategyBuilderProviderAgreement.Identical)]),
            _ => new StrategyBuilderSourceEvidence(10m,
                [new("ALPHA", StrategyBuilderProviderRunStatus.IncompleteCoverage), Ran("BETA", 1_000m)], [])
        };

        var review = Reviewed(Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m), Sources(study));

        Line(review, "source-agreement").Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        Line(review, "source-agreement").Detail.Should().Be(expected);
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.FindingsToReview);
    }

    [Theory]
    [InlineData(StrategyBuilderProviderAgreement.Identical, 0, 0,
        "ALPHA and BETA made the same 6 trades; 0 of 250 shared days are disputed at 10 bp. The net result is the same. ")]
    // The same six trades filled at slightly different prices: 3 closes differ and BETA ended 12.50 higher.
    [InlineData(StrategyBuilderProviderAgreement.SameTradesDifferentResult, 3, 12.5,
        "ALPHA and BETA made the same 6 trades; 3 of 250 shared days are disputed at 10 bp. BETA's net result is 12.50 above ALPHA's. ")]
    public void Review_SourcesThatMakeTheSameTrades_SatisfyTheLine_AndSayWhatAgreementDoesNotShow(
        StrategyBuilderProviderAgreement agreement, int disputedDays, double difference, string figures)
    {
        var net = (decimal)difference;
        var sources = Sources(new StrategyBuilderSourceEvidence(
            10m, [Ran("ALPHA", 1_000m), Ran("BETA", 1_000m + net)], [Pair(agreement, netPnlDifference: net, disputedDays: disputedDays)]));

        var review = Reviewed(Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m), sources);

        var line = Line(review, "source-agreement");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        line.Detail.Should().Be(
            figures + "Only daily closes are compared, and agreement between sources does not show that either is correct.");
        line.EvidenceIds.Should().Equal(sources.EvidenceId);
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceComplete);
    }

    [Fact]
    public void Review_ASourceComparison_SaysWhenTheSourcesHoldDifferentDays()
    {
        // ALPHA holds 15 days BETA does not, so the two runs cover different histories.
        var pair = Pair(StrategyBuilderProviderAgreement.DifferentTrades, onlyInFirst: 1) with { SharedDays = 15, DaysOnlyInFirst = 15, SharedEntries = 0 };
        var review = Reviewed(
            Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m),
            Sources(new StrategyBuilderSourceEvidence(2.5m, [Ran("ALPHA", 1_000m), Ran("BETA", 1_000m)], [pair])));

        Line(review, "source-agreement").Detail.Should().StartWith(
            "ALPHA and BETA made different trades: 1 trade only ALPHA made, 0 trades only BETA made and 0 both made; "
            + "0 of 15 shared days are disputed at 2.5 bp, and 15 days are held by one of them only. The net result is");
    }

    [Fact]
    public void Review_ASourceComparison_IsStaleWhenTooOld_AndTheNewestOneIsRead()
    {
        var agreed = new StrategyBuilderSourceEvidence(10m, [Ran("ALPHA", 1_000m), Ran("BETA", 1_000m)], [Pair(StrategyBuilderProviderAgreement.Identical)]);
        var disputed = agreed with { Comparisons = [Pair(StrategyBuilderProviderAgreement.DifferentTrades, onlyInFirst: 1)] };
        var evidence = new[] { Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m) };

        var old = Reviewed([.. evidence, Sources(agreed, age: 91)]);
        var onTheLimit = Reviewed([.. evidence, Sources(agreed, age: 90)]);
        var newestWins = Reviewed([.. evidence, Sources(disputed, age: 10), Sources(agreed, age: 1)]);
        var newestLoses = Reviewed([.. evidence, Sources(agreed, age: 10), Sources(disputed, age: 1)]);

        Line(old, "source-agreement").Status.Should().Be(StrategyBuilderReadinessStatus.Stale);
        Line(old, "source-agreement").Detail.Should().Be("The latest source comparison was recorded 2026-03-02 by researcher, more than 90 days ago.");
        old.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceComplete, "an advisory line that is stale does not make the mandatory evidence incomplete");
        Line(onTheLimit, "source-agreement").Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        Line(newestWins, "source-agreement").Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        Line(newestLoses, "source-agreement").Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
    }

    [Fact]
    public void Review_ASourceComparisonThatRaisedAQuestion_KeepsRaisingItWhenItIsOld()
    {
        // A sign flip recorded 91 days ago, with the mandatory evidence refreshed since. An advisory
        // line that went quiet with age would let the outcome return to complete unanswered.
        var flipped = new StrategyBuilderSourceEvidence(10m, [Ran("ALPHA", 1_000m), Ran("BETA", -200m)],
            [Pair(StrategyBuilderProviderAgreement.SameTradesDifferentResult, netPnlDifference: -1_200m, disputedDays: 2, netPnlSignDiffers: true)]);
        var evidence = new[] { Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m) };

        var review = Reviewed([.. evidence, Sources(flipped, age: 91)]);

        var line = Line(review, "source-agreement");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        line.Detail.Should().EndWith("This comparison was also recorded 2026-03-02 by researcher, more than 90 days ago.");
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.FindingsToReview);
    }

    [Fact]
    public void Review_SourcesThatDidNotDisagreeButShowNothing_NeedReview()
    {
        var sources = new[] { Ran("ALPHA", 1_000m), Ran("BETA", 1_000m) };
        var identical = Pair(StrategyBuilderProviderAgreement.Identical);
        var noSharedDay = new StrategyBuilderSourceEvidence(10m, sources, [identical with { SharedDays = 0, LargestDifferenceBasisPoints = null }]);
        var noTrades = new StrategyBuilderSourceEvidence(10m, sources, [identical with { SharedEntries = 0 }]);
        var unknownRuleSign = new StrategyBuilderSourceEvidence(10m, sources, [identical with { RuleContributionSignDiffers = null }]);
        var subset = new StrategyBuilderSourceEvidence(10m, sources, [identical], ["ALPHA", "BETA", "GAMMA", "DELTA"]);
        var whole = new StrategyBuilderSourceEvidence(10m, sources, [identical], ["ALPHA", "BETA"]);
        var evidence = new[] { Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m) };
        StrategyBuilderReadinessRequirement Read(StrategyBuilderSourceEvidence study) =>
            Line(Reviewed([.. evidence, Sources(study)]), "source-agreement");

        Read(noSharedDay).Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        Read(noSharedDay).Detail.Should().Contain("The two hold no day in common, so no close was compared.");
        Read(noTrades).Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        Read(noTrades).Detail.Should().Contain("Neither run made a trade, so the sources were not tested against each other.");
        Read(unknownRuleSign).Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        Read(unknownRuleSign).Detail.Should().Contain("Whether the rules added value on both is not known: one run had no baseline.");
        Read(subset).Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        Read(subset).Detail.Should().Contain("GAMMA, DELTA are stored and were not compared.");
        Read(whole).Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
    }

    [Fact]
    public void Review_ASourceComparisonOfARevisionThatTradesDifferently_DoesNotCount()
    {
        var earlier = Definition with { Parameters = new Dictionary<string, double>(Definition.Parameters) { ["entry_z"] = 1d } };
        var agreed = new StrategyBuilderSourceEvidence(10m, [Ran("ALPHA", 1_000m), Ran("BETA", 1_000m)], [Pair(StrategyBuilderProviderAgreement.Identical)]);

        var review = Reviewed(
            Backtest(ruleContribution: 400m, slippage: 5m), WalkForward(outOfSample: 150m), Cost(breakeven: 40m), Sources(agreed, definition: earlier));

        Line(review, "source-agreement").Status.Should().Be(StrategyBuilderReadinessStatus.Missing);
        Line(review, "source-agreement").EvidenceIds.Should().BeEmpty();
        review.SupersededEvidence.Should().Be(1);
    }

    [Fact]
    public async Task Store_KeepsASourceComparison_AndStillReadsARecordWrittenBeforeTheKindExisted()
    {
        var store = new StrategyBuilderEvidenceStore(_dataRoot);
        var backtest = Backtest(ruleContribution: 400m, slippage: 5m);
        var study = new StrategyBuilderSourceEvidence(
            10m,
            [Ran("ALPHA", 1_000m), new("BETA", StrategyBuilderProviderRunStatus.IncompleteCoverage)],
            [Pair(StrategyBuilderProviderAgreement.SameTradesDifferentResult, netPnlDifference: 12.5m, disputedDays: 3) with { LargestDifferenceBasisPoints = null }]);
        var sources = Sources(study) with { Warnings = ["BETA holds no bars for PCG-PB in this window, so it was not run."] };
        (await store.AppendEvidenceAsync("tenant", "company", backtest)).Should().BeTrue();
        (await store.AppendEvidenceAsync("tenant", "company", sources)).Should().BeTrue();
        var withoutItsResult = () => store.AppendEvidenceAsync("tenant", "company", Sources(study, age: 1) with { SourceAgreement = null });
        await withoutItsResult.Should().ThrowAsync<ArgumentException>();

        // A file written before this kind existed has no such property at all.
        var file = Directory.EnumerateFiles(_dataRoot, $"evidence-{backtest.EvidenceId}.json", SearchOption.AllDirectories).Single();
        var text = await File.ReadAllTextAsync(file);
        var older = text.Replace(",\"sourceAgreement\":null", "", StringComparison.Ordinal);
        older.Should().NotBe(text, "the fixture must actually remove the property").And.NotContain("sourceAgreement");
        await File.WriteAllTextAsync(file, older);

        var records = await store.ReadAsync("tenant", "company", "pair");

        records.Unreadable.Should().Be(0);
        records.Evidence.Should().HaveCount(2);
        records.Evidence.Single(record => record.Kind == StrategyBuilderEvidenceKind.Backtest).Should().BeEquivalentTo(backtest);
        var kept = records.Evidence.Single(record => record.Kind == StrategyBuilderEvidenceKind.SourceAgreement);
        kept.Should().BeEquivalentTo(sources);
        kept.SourceAgreement!.Sources[1].NetPnl.Should().BeNull("a source that was not run has no result, not a result of zero");
        kept.SourceAgreement.Comparisons[0].LargestDifferenceBasisPoints.Should().BeNull();
    }

    [Fact]
    public void Review_NeverReadsEvidenceForARevisionThatTradesDifferently()
    {
        var earlier = Definition with { Parameters = new Dictionary<string, double>(Definition.Parameters) { ["entry_z"] = 1d } };
        var review = Reviewed(
            Backtest(ruleContribution: 9_999m, slippage: 5m, definition: earlier),
            WalkForward(outOfSample: 9_999m, definition: earlier),
            Cost(breakeven: 500m, definition: earlier));

        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceIncomplete);
        new[] { "backtest", "out-of-sample", "cost-sensitivity" }.Select(id => Line(review, id))
            .Should().OnlyContain(line => line.Status == StrategyBuilderReadinessStatus.Missing && line.EvidenceIds.Count == 0);
        review.SupersededEvidence.Should().Be(3);
        review.ChangesSinceSupersededRevision.Should().ContainSingle()
            .Which.Should().Be(new StrategyDefinitionChange("parameters", FormattableString.Invariant($"entry_z changed from 1 to {Definition.Parameters["entry_z"]:R}.")));
    }

    [Fact]
    public void Review_UsesTheNewestEvidenceOfEachKind()
    {
        var review = Reviewed(
            Backtest(ruleContribution: -80m, slippage: 5m, age: 40),
            Backtest(ruleContribution: 120m, slippage: 5m, age: 2),
            WalkForward(outOfSample: 150m),
            Cost(breakeven: 40m));

        Line(review, "rule-contribution").Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        Line(review, "rule-contribution").Detail.Should().Contain("120.00");
    }

    [Fact]
    public void Review_ARunThatCouldNotBeRepeated_IsAQuestionNotAStaleResult()
    {
        var backtest = Backtest(ruleContribution: 400m, slippage: 5m);
        var check = new StrategyBuilderReproductionCheck(
            "20260601080000000-0000aaaa", backtest.EvidenceId, Now.AddHours(-1), "researcher",
            StrategyBuilderReproductionOutcome.CouldNotRun, "The run could not be completed: no stored daily bars.", 400m, null, 12, null);

        var review = Reviewed([backtest, WalkForward(outOfSample: 150m), Cost(breakeven: 40m)], [check]);

        Line(review, "backtest").Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied, "failing to re-run shows nothing about the recorded result");
        Line(review, "reproduction").Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.FindingsToReview);
    }

    [Theory]
    [InlineData("gains", StrategyBuilderReadinessStatus.Satisfied, "net result stays positive")]
    [InlineData("loses", StrategyBuilderReadinessStatus.ReviewRequired, "already at or below zero")]
    [InlineData("unscored", StrategyBuilderReadinessStatus.ReviewRequired, "No slippage level produced a result")]
    public void Review_ADefinitionWithoutTradeRules_IsReadOnItsNetResult(string scenario, StrategyBuilderReadinessStatus expected, string wording)
    {
        // No rules means no baseline: the studies report no rule contribution at all.
        var hold = Definition with { Rules = [] };
        decimal? net = scenario switch { "gains" => 900m, "loses" => -40m, _ => null };
        var cost = Record(StrategyBuilderEvidenceKind.CostSensitivity, 5m, 3, hold) with
        {
            CostSensitivity = new StrategyBuilderCostEvidence([new(0m, null, net), new(50m, null, net)], null)
        };
        var walkForward = Record(StrategyBuilderEvidenceKind.WalkForward, 5m, 4, hold) with
        {
            WalkForward = new StrategyBuilderWalkForwardEvidence(
                120, 60, 0, false, StrategyBuilderObjective.NetPnl, [], 3, net is null ? 0 : 3, net, null, 0, null, null, null)
        };

        var review = Reviewed([Backtest(0m, 5m, definition: hold), walkForward, cost], [], hold);

        Line(review, "cost-sensitivity").Status.Should().Be(expected);
        Line(review, "cost-sensitivity").Detail.Should().Contain(wording).And.NotContain("rules");
        Line(review, "out-of-sample").Status.Should().Be(expected);
        Line(review, "out-of-sample").Detail.Should().NotContain("rules");
        if (net is { } value)
            Line(review, "out-of-sample").Detail.Should().Contain(FormattableString.Invariant($"{value:0.00}"));
        Line(review, "rule-contribution").Status.Should().Be(StrategyBuilderReadinessStatus.NotApplicable);
    }

    [Fact]
    public void Review_SaysWhenTheResearchersAssumptionsFlatterTheResult()
    {
        var backtest = Backtest(ruleContribution: 400m, slippage: 0m);
        backtest = backtest with
        {
            Assumptions = backtest.Assumptions with
            {
                CommissionPerShare = 0m,
                MaxParticipationRate = 0m,
                CashEvents = [new("PCG-PA", new DateOnly(2016, 2, 15), 5m)]
            }
        };

        var review = Reviewed(backtest, WalkForward(outOfSample: 150m), Cost(breakeven: 40m));

        var line = Line(review, "assumptions");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        line.Mandatory.Should().BeFalse();
        line.Detail.Should().Contain("no slippage or commission").And.Contain("1 cash event").And.Contain("share of the day's volume");
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.FindingsToReview);
    }

    [Fact]
    public void OutcomeFingerprint_CoversTheBaseline_AndIgnoresHowADecimalIsWritten()
    {
        var day = new DateOnly(2016, 1, 4);
        var summary = new StrategyBuilderBacktestSummary(100m, 110.5m, 10.5m, 0.105m, 0.105m, null, 0m, 1, null, 0m, 0m, 1, 1);
        var attribution = new StrategyBuilderAttribution(10.5m, 4m, 6.5m, 6.5m, 0m, 0m, 0m, 0m);
        var response = new StrategyBuilderBacktestResponse(
            StrategyBuilderValidation.Of(Definition), summary, [new(day, 110.5m, 104m)], [new(day, "PCG-PA", 4, 25m, 0m)], Attribution: attribution);

        var fingerprint = StrategyBuilderEvidenceService.OutcomeFingerprint(response);

        StrategyBuilderEvidenceService.OutcomeFingerprint(response with
        {
            Summary = summary with { FinalEquity = 110.50m },
            Equity = [new(day, 110.500m, 104.0m)],
            Fills = [new(day, "PCG-PA", 4, 25.00m, 0.0m)]
        }).Should().Be(fingerprint, "110.5 and 110.50 are the same amount");
        StrategyBuilderEvidenceService.OutcomeFingerprint(response with { Equity = [new(day, 110.5m, 103m)] })
            .Should().NotBe(fingerprint, "a different baseline changes what the rules are credited with");
        StrategyBuilderEvidenceService.OutcomeFingerprint(response with { Attribution = attribution with { RuleContribution = 7.5m, BaselineNetPnl = 3m } })
            .Should().NotBe(fingerprint);
        StrategyBuilderEvidenceService.OutcomeFingerprint(response with { Fills = [new(day, "PCG-PA", 4, 25.01m, 0m)] }).Should().NotBe(fingerprint);
    }

    [Fact]
    public async Task Store_DoesNotReadARecordWhoseResultIsMissingForItsKind()
    {
        var store = new StrategyBuilderEvidenceStore(_dataRoot);
        var mislabelled = () => store.AppendEvidenceAsync("tenant", "company", Backtest(400m, 5m) with { Kind = StrategyBuilderEvidenceKind.Sweep });

        await mislabelled.Should().ThrowAsync<ArgumentException>();
        (await store.CountEvidenceAsync("tenant", "company", "pair")).Should().Be(0);
    }

    [Fact]
    public void Review_ACostStudyThatNeverReachedTheAssumedSlippage_DoesNotSettleTheCostLine()
    {
        // The backtest charged 100 bp; the only level studied was 0 bp, where the rules added 500.
        var cost = Record(StrategyBuilderEvidenceKind.CostSensitivity, 100m, 3, null) with
        {
            CostSensitivity = new StrategyBuilderCostEvidence([new(0m, 500m, 1_100m)], null)
        };

        var review = Reviewed(Backtest(ruleContribution: 400m, slippage: 100m), WalkForward(outOfSample: 150m), cost);

        Line(review, "cost-sensitivity").Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        Line(review, "cost-sensitivity").Detail.Should().Contain("0 bp").And.Contain("below the 100 bp");
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.FindingsToReview);
    }

    [Fact]
    public void Review_AFailedAttemptDoesNotClearAKnownDivergence()
    {
        var backtest = Backtest(ruleContribution: 400m, slippage: 5m);
        var diverged = new StrategyBuilderReproductionCheck(
            "20260530080000000-0000aaaa", backtest.EvidenceId, Now.AddDays(-2), "researcher",
            StrategyBuilderReproductionOutcome.Diverged, "The result was different.", 1_000m, 400m, 12, 9);
        var failed = new StrategyBuilderReproductionCheck(
            "20260601080000000-0000bbbb", backtest.EvidenceId, Now.AddHours(-1), "researcher",
            StrategyBuilderReproductionOutcome.CouldNotRun, "The run could not be completed: no stored daily bars.", 1_000m, null, 12, null);
        var evidence = new[] { backtest, WalkForward(outOfSample: 150m), Cost(breakeven: 40m) };
        var records = new StrategyBuilderResearchRecords(
            [new(1, new("Why", "Where from", "Drop it if the rules add nothing."), Now.AddDays(-30), "researcher", Saved.Revision)],
            evidence, [failed, diverged], 0);
        var entries = evidence
            .Select(record => new StrategyBuilderEvidenceEntry(
                record with { Definition = null }, StrategyBuilderEvidenceApplicability.Current,
                record.EvidenceId == backtest.EvidenceId ? failed : null,
                record.EvidenceId == backtest.EvidenceId ? diverged : null))
            .ToArray();

        var review = StrategyBuilderEvidenceService.Review(Saved, StrategyBuilderValidation.Of(Definition), records, entries, 90, Now);

        Line(review, "backtest").Status.Should().Be(StrategyBuilderReadinessStatus.Stale);
        Line(review, "backtest").Detail.Should().Contain("1000.00 then, 400.00 when re-run");
        Line(review, "reproduction").Status.Should().Be(StrategyBuilderReadinessStatus.Stale);
        Line(review, "reproduction").Detail.Should().Contain("could not run");
        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.EvidenceIncomplete);
    }

    [Fact]
    public void Review_WithoutASavedDefinition_ReviewsNothing()
    {
        var records = new StrategyBuilderResearchRecords([], [Backtest(400m, 5m)], [], 0);
        var entries = records.Evidence
            .Select(record => new StrategyBuilderEvidenceEntry(record with { Definition = null }, StrategyBuilderEvidenceApplicability.DefinitionMissing))
            .ToArray();

        var review = StrategyBuilderEvidenceService.Review(null, null, records, entries, 90, Now);

        review.Outcome.Should().Be(StrategyBuilderReadinessOutcome.DefinitionMissing);
        review.Requirements.Should().ContainSingle().Which.Status.Should().Be(StrategyBuilderReadinessStatus.Missing);
    }

    [Fact]
    public async Task Review_LegacyPositiveContribution_CannotProveAllBaselines()
    {
        var study = WalkForward(150m);
        var legacy = study with { WalkForward = study.WalkForward! with { Diagnostics = null } };
        var store = new StrategyBuilderEvidenceStore(_dataRoot);
        await store.AppendEvidenceAsync("tenant", "company", legacy);
        var records = await store.ReadAsync("tenant", "company", "pair");

        records.Unreadable.Should().Be(0);
        var line = Line(Reviewed(records.Evidence.Single()), "out-of-sample");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        line.Detail.Should().Contain("baseline coverage");
    }

    [Theory]
    [InlineData("missing-contribution")]
    [InlineData("score")]
    [InlineData("selection")]
    [InlineData("window")]
    public async Task Store_DamagedWalkForwardReceipt_CannotClaimCompleteEvidence(string damage)
    {
        var store = new StrategyBuilderEvidenceStore(_dataRoot);
        var study = WalkForward(150m);
        await store.AppendEvidenceAsync("tenant", "company", study);
        var file = Directory.EnumerateFiles(_dataRoot, "evidence-*.json", SearchOption.AllDirectories).Single();
        var document = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        var row = document["walkForward"]!["diagnostics"]!["windows"]![1]!;
        switch (damage)
        {
            case "missing-contribution":
                row["ruleContribution"] = null;
                break;
            case "score":
                row["testObjective"] = 999d;
                break;
            case "selection":
                row["selectedParameters"]!["entry_z"] = 999d;
                break;
            case "window":
                row["testTo"] = "2016-10-10";
                break;
        }
        await File.WriteAllTextAsync(file, document.ToJsonString());

        var records = await store.ReadAsync("tenant", "company", "pair");
        records.Evidence.Should().BeEmpty();
        records.Unreadable.Should().Be(1);
    }

    [Fact]
    public void Review_SubCentGain_DoesNotDescribeAZeroResultAsPositive()
    {
        var line = Line(Reviewed(WalkForward(0.005m)), "out-of-sample");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        line.Detail.Should().Contain("0.005");
    }

    [Fact]
    public void Review_AllTestPeriodsTradedButOneBaselineFailed_RequiresReviewDespitePositiveSubtotal()
    {
        var study = WalkForward(150m);
        var data = study.WalkForward!.Diagnostics!;
        var rows = data.Windows.Select(row => row with { WithoutWindow = null }).ToArray();
        rows[0] = rows[0] with
        {
            Status = StrategyBuilderWindowStatus.MissingBaseline,
            Result = null,
            RuleContribution = null,
            TestObjective = null
        };
        var incomplete = study with { WalkForward = study.WalkForward with { Diagnostics = data with { Windows = rows } } };

        var line = Line(Reviewed(incomplete), "out-of-sample");
        line.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        line.Detail.Should().Contain("2 windows measured rule contribution");
    }

    [Fact]
    public async Task Store_CountsAnAlteredRecordAsUnreadable_InsteadOfTrustingIt()
    {
        var store = new StrategyBuilderEvidenceStore(_dataRoot);
        var genuine = Backtest(ruleContribution: 400m, slippage: 5m);
        var second = Backtest(ruleContribution: 10m, slippage: 5m, age: 1);
        (await store.AppendEvidenceAsync("tenant", "company", genuine)).Should().BeTrue();
        (await store.AppendEvidenceAsync("tenant", "company", second)).Should().BeTrue();

        // Someone edits the stored definition snapshot of one record after the fact.
        var file = Directory.EnumerateFiles(_dataRoot, $"evidence-{second.EvidenceId}.json", SearchOption.AllDirectories).Single();
        var text = await File.ReadAllTextAsync(file);
        var edited = text.Replace("\"allowShort\":false", "\"allowShort\":true", StringComparison.Ordinal);
        edited.Should().NotBe(text, "the fixture must actually alter the snapshot");
        JsonDocument.Parse(edited).Dispose();
        await File.WriteAllTextAsync(file, edited);

        var records = await store.ReadAsync("tenant", "company", "pair");
        var elsewhere = await store.ReadAsync("other-tenant", "company", "pair");

        records.Evidence.Should().ContainSingle().Which.EvidenceId.Should().Be(genuine.EvidenceId);
        records.Unreadable.Should().Be(1);
        elsewhere.IsEmpty.Should().BeTrue("research is partitioned by tenant and company");
    }

    [Fact]
    public async Task Store_NeverOverwritesARecord_AndRefusesOneWithoutItsDefinition()
    {
        var store = new StrategyBuilderEvidenceStore(_dataRoot);
        var record = Backtest(ruleContribution: 400m, slippage: 5m);
        await store.AppendEvidenceAsync("tenant", "company", record);

        var again = () => store.AppendEvidenceAsync("tenant", "company", record with { Note = "rewritten" });
        var bare = () => store.AppendEvidenceAsync("tenant", "company", record with { Definition = null });
        var misfiled = () => store.AppendEvidenceAsync("tenant", "company", record with { DefinitionRevision = "0000" });

        await again.Should().ThrowAsync<IOException>();
        await bare.Should().ThrowAsync<ArgumentException>();
        await misfiled.Should().ThrowAsync<ArgumentException>();
        (await store.ReadAsync("tenant", "company", "pair")).Evidence.Should().ContainSingle().Which.Note.Should().BeNull();
        (await store.ReadAsync("tenant", "company", "../pair")).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task Store_NumbersThesesInOrder_AndKeepsEveryOne()
    {
        var store = new StrategyBuilderEvidenceStore(_dataRoot);
        var thesis = new StrategyBuilderThesis("Why", "Where from", "Drop it if the rules add nothing.");

        var first = await store.AppendThesisAsync("tenant", "company", "pair", thesis, "researcher", Saved.Revision, Now.AddDays(-3));
        var second = await store.AppendThesisAsync("tenant", "company", "pair", thesis with { Horizon = "Weeks" }, "", null, Now);

        (first.Sequence, second.Sequence).Should().Be((1, 2));
        second.RecordedBy.Should().Be("unknown");
        (await store.ReadAsync("tenant", "company", "pair")).Theses.Select(revision => revision.Thesis.Horizon).Should().Equal(null, "Weeks");
    }

    private static StrategyBuilderReadinessRequirement Line(StrategyBuilderReadinessReview review, string id) =>
        review.Requirements.Single(requirement => requirement.Id == id);

    private static StrategyBuilderReadinessReview Reviewed(params StrategyBuilderEvidenceRecord[] evidence) => Reviewed(evidence, []);

    private static StrategyBuilderReadinessReview Reviewed(
        StrategyBuilderEvidenceRecord[] evidence, StrategyBuilderReproductionCheck[] checks, StrategyDefinition? savedDefinition = null)
    {
        var definition = savedDefinition ?? Definition;
        var saved = Saved with { Definition = definition, Revision = StrategyDefinitionStore.ComputeRevision(definition) };
        var ordered = evidence.OrderByDescending(record => record.RecordedAt).ToArray();
        var fingerprint = StrategyDefinitionStore.ComputeEconomicFingerprint(definition);
        var entries = ordered
            .Select(record => new StrategyBuilderEvidenceEntry(
                record with { Definition = null },
                record.DefinitionRevision == saved.Revision
                    ? StrategyBuilderEvidenceApplicability.Current
                    : record.EconomicFingerprint == fingerprint
                        ? StrategyBuilderEvidenceApplicability.LabelOnlyDifference
                        : StrategyBuilderEvidenceApplicability.Superseded,
                checks.FirstOrDefault(check => check.EvidenceId == record.EvidenceId)))
            .ToArray();
        var thesis = new StrategyBuilderThesisRevision(
            1, new("Why", "Where from", "Drop it if the rules add nothing."), Now.AddDays(-30), "researcher", saved.Revision);
        return StrategyBuilderEvidenceService.Review(
            saved, StrategyBuilderValidation.Of(definition), new StrategyBuilderResearchRecords([thesis], ordered, checks, 0), entries, 90, Now);
    }

    private static int _next;

    private static StrategyBuilderEvidenceRecord Record(StrategyBuilderEvidenceKind kind, decimal slippage, int age, StrategyDefinition? definition)
    {
        var evaluated = definition ?? Definition;
        var at = Now.AddDays(-age);
        return new StrategyBuilderEvidenceRecord(
            $"{at.UtcDateTime:yyyyMMddHHmmssfff}-{Interlocked.Increment(ref _next):x8}",
            "pair",
            StrategyDefinitionStore.ComputeRevision(evaluated),
            StrategyDefinitionStore.ComputeEconomicFingerprint(evaluated),
            kind,
            at,
            "researcher",
            new StrategyBuilderBacktestRequest(null, new DateOnly(2016, 1, 4), new DateOnly(2016, 12, 30), SlippageBasisPoints: slippage),
            [],
            evaluated);
    }

    /// <summary>A backtest that ended 1,000 up on 100,000, of which the trade rules added <paramref name="ruleContribution"/>.</summary>
    private static StrategyBuilderEvidenceRecord Backtest(
        decimal ruleContribution, decimal slippage, int age = 5, StrategyDefinition? definition = null, IReadOnlyList<string>? dataFindings = null)
    {
        var summary = new StrategyBuilderBacktestSummary(100_000m, 101_000m, 1_000m, 0.01m, 0.01m, 1.1, 2m, 6, 0.5, 30m, 0m, 12, 250);
        var baseline = summary with { FinalEquity = 101_000m - ruleContribution, NetPnl = 1_000m - ruleContribution, FillCount = 2 };
        return Record(StrategyBuilderEvidenceKind.Backtest, slippage, age, definition) with
        {
            Backtest = new StrategyBuilderBacktestEvidence(
                summary, baseline,
                new StrategyBuilderAttribution(1_000m, 1_000m - ruleContribution, ruleContribution, ruleContribution, 0m, 0m, 30m, 5m),
                null, dataFindings ?? [], "fingerprint")
        };
    }

    private static StrategyBuilderEvidenceRecord WalkForward(decimal outOfSample, StrategyDefinition? definition = null) =>
        Record(StrategyBuilderEvidenceKind.WalkForward, 5m, 4, definition) with
        {
            WalkForward = new StrategyBuilderWalkForwardEvidence(
                120, 60, 0, false, StrategyBuilderObjective.RuleContribution, [new("entry_z", [2, 3])],
                3, 3, outOfSample + 200m, outOfSample, 5, 0.6, 300d, (double)outOfSample / 3)
            {
                Diagnostics = new(StrategyBuilderObjective.RuleContribution, null,
                    [Period(0, 0m, 100m, outOfSample), Period(1, outOfSample, 100m, 0m), Period(2, 0m, 0m, outOfSample)])
            }
        };

    private static StrategyBuilderWindowEvidence Period(int index, decimal contribution, decimal baseline, decimal rest)
    {
        var start = new DateOnly(2016, 1, 4).AddDays(index * 60);
        return new(index, start, start.AddDays(119), start.AddDays(120), start.AddDays(179),
            new Dictionary<string, double> { ["entry_z"] = 2 }, 0, 300d, (double)contribution, 40,
            contribution + baseline, contribution, StrategyBuilderWindowStatus.Measured, contribution, rest);
    }

    private static StrategyBuilderEvidenceRecord Sources(StrategyBuilderSourceEvidence study, int age = 2, StrategyDefinition? definition = null) =>
        Record(StrategyBuilderEvidenceKind.SourceAgreement, 5m, age, definition) with { SourceAgreement = study };

    /// <summary>A source whose run made six trades, closed them all, and ended <paramref name="netPnl"/> up on 100,000.</summary>
    private static StrategyBuilderSourceRunEvidence Ran(string source, decimal netPnl) =>
        new(source, StrategyBuilderProviderRunStatus.Ran, netPnl, netPnl / 100_000m, 6, 6, netPnl - 600m);

    /// <summary>ALPHA against BETA over 250 days both hold, with six trades both made unless said otherwise.</summary>
    private static StrategyBuilderSourcePairEvidence Pair(
        StrategyBuilderProviderAgreement agreement,
        int onlyInFirst = 0,
        int onlyInSecond = 0,
        decimal netPnlDifference = 0m,
        int disputedDays = 0,
        bool netPnlSignDiffers = false,
        bool ruleContributionSignDiffers = false) =>
        new("ALPHA", "BETA", agreement, 6, onlyInFirst, onlyInSecond, 0, netPnlDifference, netPnlDifference / 100_000m,
            netPnlSignDiffers, ruleContributionSignDiffers, 250, disputedDays, 0, 0, disputedDays > 0 ? 210.53m : 0m);

    private static StrategyBuilderEvidenceRecord Cost(decimal breakeven, StrategyDefinition? definition = null) =>
        Record(StrategyBuilderEvidenceKind.CostSensitivity, 5m, 3, definition) with
        {
            CostSensitivity = new StrategyBuilderCostEvidence(
                [new(0m, 500m, 1_100m), new(breakeven * 2m, -500m, 100m)], breakeven)
        };
}
