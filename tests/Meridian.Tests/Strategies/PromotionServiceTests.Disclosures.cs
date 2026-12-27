using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Operations;
using Meridian.Ledger;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// What a promotion evaluation tells the reviewer beside the policy result, and what an approval
/// that carries an item-by-item review must contain.
/// </summary>
public sealed partial class PromotionServiceTests
{
    [Fact]
    public async Task Evaluate_RunWithoutVaultEvidence_ReportsTheBlockerBeforeAnyoneReviewsIt()
    {
        var service = BuildService(out var store);
        var run = CompletedBacktest();
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.IsEligible.Should().BeTrue("the policy result is unchanged");
        result.CitableEvidenceReferences.Should().BeEmpty();
        result.ApprovalBlockers.Should().ContainSingle()
            .Which.Should().Match<PromotionApprovalBlocker>(blocker =>
                blocker.Code == PromotionApprovalBlockerCodes.EvidenceReferenceMissing &&
                blocker.Message.Contains("cannot be added later"));
    }

    [Fact]
    public async Task Evaluate_RunWithVaultEvidence_ListsItOnceAndTheItemsToConfirm()
    {
        var service = BuildService(out var store);
        var run = await RecordCompletedBacktestAsync(store);

        var result = await service.EvaluateAsync(run.RunId);

        result.CitableEvidenceReferences.Should().Equal(CanonicalPromotionVaultReference);
        result.ApprovalBlockers.Should().BeEmpty();
        result.ChecklistItems.Should().Equal(PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper));
    }

    [Fact]
    public async Task Evaluate_SimulatedRun_ReportsTheRefusalTheApprovalWouldGive()
    {
        var service = BuildService(out var store);
        var run = await RecordCompletedBacktestAsync(store, provenance: "simulated");

        var blocker = (await service.EvaluateAsync(run.RunId)).ApprovalBlockers.Should().ContainSingle().Which;
        var decision = await service.ApproveAsync(ReviewedApproval(run, await service.EvaluateAsync(run.RunId)));

        blocker.Code.Should().Be(PromotionApprovalBlockerCodes.SimulatedData);
        decision.Reason.Should().Be(blocker.Message);
    }

    [Fact]
    public async Task Evaluate_RunThatDroppedItsFills_DisclosesUnknownDataQuality()
    {
        var service = BuildService(out var store);
        var run = CompletedBacktest() with
        {
            OutputMetadata = new Dictionary<string, string> { ["retainedDetail"] = "summary", ["fillCount"] = "12", ["snapshotCount"] = "60" }
        };
        await store.RecordRunAsync(run);

        var disclosure = Disclosure(await service.EvaluateAsync(run.RunId), PromotionDisclosureCodes.DataQuality);

        disclosure.RequiresAcknowledgement.Should().BeTrue();
        disclosure.Detail.Should().Contain("did not retain which market data its fills used");
    }

    [Fact]
    public async Task Evaluate_GapFilledAndRepairedFills_AreDisclosedWithTheirCounts()
    {
        var service = BuildService(out var store);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var ledger = new global::Meridian.Ledger.Ledger();
        PostFill(ledger, first, Input(gapFilled: true));
        PostFill(ledger, second, Input(gapFilled: true, repaired: true));
        var run = CompletedBacktest();
        run = run with { Metrics = run.Metrics! with { Fills = [Fill(first), Fill(second)], Ledger = ledger } };
        await store.RecordRunAsync(run);

        var disclosure = Disclosure(await service.EvaluateAsync(run.RunId), PromotionDisclosureCodes.DataQuality);

        disclosure.RequiresAcknowledgement.Should().BeTrue();
        disclosure.Detail.Should().Contain("repaired market data: 1 fill.").And.Contain("gap-filled market data: 2 fills.");
    }

    [Fact]
    public async Task Evaluate_CleanFills_NeedNoAcknowledgement()
    {
        var service = BuildService(out var store);
        var id = Guid.NewGuid();
        var ledger = new global::Meridian.Ledger.Ledger();
        PostFill(ledger, id, Input());
        var run = CompletedBacktest();
        run = run with { Metrics = run.Metrics! with { Fills = [Fill(id)], Ledger = ledger } };
        await store.RecordRunAsync(run);

        Disclosure(await service.EvaluateAsync(run.RunId), PromotionDisclosureCodes.DataQuality)
            .RequiresAcknowledgement.Should().BeFalse();
    }

    [Fact]
    public async Task Evaluate_RunWhoseLedgerDidNotReconcile_NeedsAcknowledgementButStaysEligible()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var day = new DateTimeOffset(2026, 2, 2, 21, 0, 0, TimeSpan.Zero);
        var run = await RecordCompletedBacktestAsync(store);
        run = run with
        {
            Metrics = run.Metrics! with
            {
                LedgerIntegrityBreaks =
                [
                    new(day, "AccountCash", "main", null, 1_000m, 993m, "Ledger Cash does not match the retained financial account."),
                    new(day.AddDays(1), "AccountCash", "main", null, 1_000m, 993m, "Ledger Cash does not match the retained financial account.")
                ]
            }
        };
        await store.RecordRunAsync(run);

        var evaluation = await service.EvaluateAsync(run.RunId);
        var unacknowledged = await service.ApproveAsync(ReviewedApproval(run, evaluation) with { AcknowledgedDisclosures = [] });

        evaluation.IsEligible.Should().BeTrue("a disclosure never changes the policy result");
        var disclosure = Disclosure(evaluation, PromotionDisclosureCodes.LedgerIntegrity);
        disclosure.RequiresAcknowledgement.Should().BeTrue();
        disclosure.Detail.Should().Contain("2 differences on 2 days").And.Contain("AccountCash")
            .And.Contain("2026-02-02").And.Contain("expected 1000, ledger 993");
        unacknowledged.Success.Should().BeFalse();
        unacknowledged.Reason.Should().Contain(disclosure.Title);
        (await service.ApproveAsync(ReviewedApproval(run, evaluation))).Success.Should().BeTrue();
    }

    [Fact]
    public async Task Evaluate_RunWithNoLedgerDifferences_AddsNoLedgerDisclosure()
    {
        var service = BuildService(out var store);
        var run = await RecordCompletedBacktestAsync(store);

        (await service.EvaluateAsync(run.RunId)).Disclosures.Should().NotContain(item => item.Code == PromotionDisclosureCodes.LedgerIntegrity);
    }

    [Fact]
    public async Task Evaluate_BestOfSeveralVariants_DisclosesTrialsAndDeflatedSharpe()
    {
        var service = BuildService(out var store);
        // 1.5 is the best of four. With no skill the best of four is expected near 1.03 standard
        // deviations of the four ratios; their sample deviation is 0.645, so the level is about 0.66.
        foreach (var (window, sharpe) in new[] { ("10", 0.0d), ("20", 0.5d), ("30", 1.0d) })
            await store.RecordRunAsync(Variant(window, sharpe));
        var run = Variant("40", 1.5d);
        await store.RecordRunAsync(run);
        // The same configuration run again is not another trial.
        await store.RecordRunAsync(Variant("30", 1.0d));

        var result = await service.EvaluateAsync(run.RunId);

        result.Selection!.TrialCount.Should().Be(4);
        result.Selection.RawSharpeRatio.Should().Be(1.5d);
        result.Selection.ExpectedMaximumSharpeRatio.Should().BeApproximately(0.66d, 0.02d);
        // Normal returns, 365 days: (1.5 - 0.66) / sqrt(365) * sqrt(364) = 0.84 standard errors, or 80%.
        result.Selection.DeflatedSharpeProbability.Should().BeApproximately(0.80d, 0.01d);
        result.Selection.ReturnsRetained.Should().BeFalse();
        var disclosure = Disclosure(result, PromotionDisclosureCodes.Selection);
        disclosure.RequiresAcknowledgement.Should().BeTrue();
        disclosure.Title.Should().Be("Chosen from 4 recorded variants");
        disclosure.Detail.Should().Contain("shows 1.50").And.Contain("normally distributed").And.Contain("Strategy Builder");
    }

    [Fact]
    public async Task Evaluate_ChosenVariantMoreLikelyLuckThanSkill_IsNotEligible()
    {
        // backtesting-008: 0.7 clears the 0.5 raw Sharpe floor, but among variants at 0.0, 2.0
        // and 2.5 the best of four with no skill is expected well above 0.7, so the deflated
        // Sharpe probability is far below the default 50% floor.
        var service = BuildService(out var store);
        foreach (var (window, sharpe) in new[] { ("10", 0.0d), ("20", 2.0d), ("30", 2.5d) })
            await store.RecordRunAsync(Variant(window, sharpe));
        var run = Variant("40", 0.7d);
        await store.RecordRunAsync(run);

        var gated = await service.EvaluateAsync(run.RunId);
        var disclosedOnly = await service.EvaluateAsync(run.RunId,
            PromotionCriteria.Default with { MinDeflatedSharpeProbability = null });

        gated.Selection!.DeflatedSharpeProbability.Should().BeLessThan(0.5d);
        gated.IsEligible.Should().BeFalse();
        gated.BlockingReasons.Should().ContainSingle(reason => reason.Contains("chosen from 4 recorded variants"))
            .Which.Should().Contain("below the 50%");
        disclosedOnly.IsEligible.Should().Be(true, "without the floor, selection is a disclosure only, as before");
        disclosedOnly.BlockingReasons.Should().BeNull();
    }

    [Theory]
    [InlineData(40, true, "counted 40 distinct variants")]
    [InlineData(1, false, "counted 1 distinct variant for")]
    [InlineData(null, true, "it is unknown")]
    public async Task Evaluate_RunLinkedToABuilderDefinition_StatesTheVariantsTriedThere(int? count, bool acknowledge, string expected)
    {
        BuildService(out var store);
        var counts = new FixedTrialCounts(count);
        var service = new PromotionService(store, new BacktestToLivePromoter(),
            new JsonlPromotionRecordStore(Path.Combine(CreateTempRoot(), "history"), NullLogger<JsonlPromotionRecordStore>.Instance),
            NullLogger<PromotionService>.Instance, builderTrials: counts);
        var run = CompletedBacktest();
        run = run with
        {
            ParameterSet = new Dictionary<string, string>(run.ParameterSet ?? new Dictionary<string, string>())
            {
                [StrategyBuilderRunParameters.DefinitionId] = "buy-the-dip",
                ["workstationTenantId"] = "tenant-a",
                ["workstationCompanyId"] = "company-a"
            }
        };
        run = run with { InputHashSha256 = StrategyRunEntry.ComputeBoundInputHash(run) };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId, new StrategyRunReadScope("tenant-a", "company-a"));

        var disclosure = Disclosure(result, PromotionDisclosureCodes.Selection);
        disclosure.Detail.Should().Contain(expected).And.NotContain("variants tried in Strategy Builder, or outside Meridian");
        if (count is not null)
            disclosure.Detail.Should().Contain("under another saved definition, including one this was copied from", "a copy starts its own count");
        disclosure.RequiresAcknowledgement.Should().Be(acknowledge);
        result.Selection!.TrialCount.Should().Be(1, "the deflated Sharpe calculation is unchanged");
        counts.Asked.Should().Be(("tenant-a", "company-a", "buy-the-dip"));
    }

    [Fact]
    public async Task ResearchOnlyRun_IsRefusedByEvaluationAndApproval_WithTheReasonFirst()
    {
        var service = BuildService(out var store);
        var run = CompletedBacktest() with { StrategyId = Meridian.Strategies.Artifacts.StrategyArtifact.ComposedResearchPrefix + "abc" };
        run = run with { InputHashSha256 = StrategyRunEntry.ComputeBoundInputHash(run) };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);
        var decision = await service.ApproveAsync(ReviewedApproval(run, result));

        result.IsEligible.Should().BeFalse();
        result.Ready.Should().BeFalse();
        result.Reason.Should().Be(StrategyRunEntry.ResearchOnlyReason);
        result.ApprovalBlockers.Should().ContainSingle().Which.Code.Should().Be(PromotionApprovalBlockerCodes.ResearchOnly);
        decision.Success.Should().BeFalse();
        decision.NewRunId.Should().BeNull();
        decision.Reason.Should().Be(StrategyRunEntry.ResearchOnlyReason);
    }

    private sealed class FixedTrialCounts(int? count) : Meridian.Strategies.Interfaces.IStrategyBuilderTrialCounts
    {
        public (string, string, string)? Asked { get; private set; }

        public Task<int?> CountAsync(string tenantId, string companyId, string definitionId, CancellationToken ct = default)
        {
            Asked = (tenantId, companyId, definitionId);
            return Task.FromResult(count);
        }
    }

    [Fact]
    public void SelectionHold_IgnoresASingleVariantAndAnUncomputedProbability()
    {
        PromotionService.SelectionHold(new(1, 0.6d, 0d, 0.1d, false, null), 0.5d).Should().BeNull("one variant is judged on its raw ratio");
        PromotionService.SelectionHold(new(4, 0.6d, null, null, false, "too few returns"), 0.5d).Should().BeNull();
        PromotionService.SelectionHold(new(4, 0.6d, 1d, 0.49d, false, null), null).Should().BeNull();
        PromotionService.SelectionHold(new(4, 0.6d, 1d, 0.50d, false, null), 0.5d).Should().BeNull();
        PromotionService.SelectionHold(new(4, 0.6d, 1d, 0.49d, false, null), 0.5d).Should().Contain("49%");
    }

    [Fact]
    public async Task Evaluate_SweepRecordedUnderOtherStrategyIds_CountsEveryVariantOfThatSweepOnly()
    {
        var service = BuildService(out var store);
        var run = Variant("10", 1.5d) with { SweepId = "sweep-1", SweepDefinitionHash = "a" };
        await store.RecordRunAsync(run);
        await store.RecordRunAsync(Variant("20", 0.4d) with { StrategyId = "s1-v2", SweepId = "sweep-1", SweepDefinitionHash = "a" });
        await store.RecordRunAsync(Variant("30", 0.4d) with { StrategyId = "other", SweepId = "sweep-2", SweepDefinitionHash = "b" });

        (await service.EvaluateAsync(run.RunId)).Selection!.TrialCount.Should().Be(2);
    }

    [Fact]
    public async Task Evaluate_VariantsWithTooFewReturns_StillDisclosesTheTrialCount()
    {
        var service = BuildService(out var store);
        await store.RecordRunAsync(Variant("10", 0.5d));
        var run = Variant("20", 1.5d) with { OutputMetadata = new Dictionary<string, string> { ["snapshotCount"] = "12" } };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.Selection!.TrialCount.Should().Be(2);
        result.Selection.DeflatedSharpeProbability.Should().BeNull();
        result.Selection.NotComputedReason.Should().Contain("at least 30 daily returns");
        Disclosure(result, PromotionDisclosureCodes.Selection).RequiresAcknowledgement.Should().BeTrue();
    }

    [Fact]
    public async Task Approve_ReviewedRequest_RetainsWhatWasReviewedForEachItem()
    {
        var root = CreateTempRoot();
        var service = BuildService(out var store, root);
        await store.RecordRunAsync(Variant("10", 0.5d));
        var run = WithCanonicalInputHash(Variant("20", 1.5d) with { RetainedEvidenceReferences = [CanonicalPromotionVaultReference] });
        await store.RecordRunAsync(run);
        var evaluation = await service.EvaluateAsync(run.RunId);
        var request = ReviewedApproval(run, evaluation);
        request.ChecklistReviews![0] = request.ChecklistReviews[0] with { Note = "Read the provider report for May." };

        var decision = await service.ApproveAsync(request);

        decision.Success.Should().BeTrue(decision.Reason);
        // Read through a second store so the assertion covers what reached the disk.
        var record = (await new JsonlPromotionRecordStore(
            Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance).LoadAllAsync()).Single();
        record.ChecklistReviews!.Select(review => review.Item).Should().Equal(PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper));
        record.ChecklistReviews![0].Note.Should().Be("Read the provider report for May.");
        record.ChecklistReviews.Should().OnlyContain(review => review.EvidenceReference == CanonicalPromotionVaultReference);
        record.Disclosures.Should().BeEquivalentTo(evaluation.Disclosures);
        record.AcknowledgedDisclosures.Should().Contain(Disclosure(evaluation, PromotionDisclosureCodes.Selection).Id);
    }

    [Theory]
    [InlineData("item-missing", "Not confirmed: RISK_CONTROLS_REVIEWED")]
    [InlineData("item-repeated", "reviewed more than once")]
    [InlineData("item-unknown", "is not a checklist item")]
    [InlineData("other-evidence", "must name the evidence filed under that item")]
    [InlineData("warning-unacknowledged", "Acknowledge before approving: Chosen from 2 recorded variants")]
    public async Task Approve_IncompleteReview_IsRefusedAndThePreviewGivesTheSameReason(string defect, string expected)
    {
        var service = BuildService(out var store, CreateTempRoot());
        await store.RecordRunAsync(Variant("10", 0.5d));
        var run = WithCanonicalInputHash(Variant("20", 1.5d) with { RetainedEvidenceReferences = [CanonicalPromotionVaultReference] });
        await store.RecordRunAsync(run);
        var request = ReviewedApproval(run, await service.EvaluateAsync(run.RunId));
        var reviews = request.ChecklistReviews!;
        request = defect switch
        {
            "item-missing" => request with { ChecklistReviews = reviews[..^1] },
            "item-repeated" => request with { ChecklistReviews = [.. reviews, reviews[0]] },
            "item-unknown" => request with { ChecklistReviews = [.. reviews, new("SOMETHING_ELSE", CanonicalPromotionVaultReference)] },
            "other-evidence" => request with { ChecklistReviews = [reviews[0] with { EvidenceReference = "evidence://elsewhere" }, .. reviews[1..]] },
            _ => request with { AcknowledgedDisclosures = [] }
        };

        var preview = await service.PreviewApprovalAsync(request);
        var decision = await service.ApproveAsync(request);

        decision.Success.Should().BeFalse();
        decision.Reason.Should().Contain(expected);
        preview.FirstBlocker.Should().Be(decision.Reason);
        (await service.GetPromotionHistoryAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Approve_AfterAnotherVariantIsRecorded_NeedsTheNewDisclosureAcknowledged()
    {
        var service = BuildService(out var store, CreateTempRoot());
        await store.RecordRunAsync(Variant("10", 0.5d));
        var run = WithCanonicalInputHash(Variant("20", 1.5d) with { RetainedEvidenceReferences = [CanonicalPromotionVaultReference] });
        await store.RecordRunAsync(run);
        var request = ReviewedApproval(run, await service.EvaluateAsync(run.RunId));
        await store.RecordRunAsync(Variant("30", 0.7d));

        var decision = await service.ApproveAsync(request);

        decision.Success.Should().BeFalse();
        decision.Reason.Should().Contain("Chosen from 3 recorded variants").And.Contain("Evaluate the run again");
    }

    [Fact]
    public async Task Approve_RequestWithoutReviewDetail_IsRecordedAsHavingNone()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var run = await RecordCompletedBacktestAsync(store);

        var decision = await service.ApproveAsync(new PromotionApprovalRequest(run.RunId, ApprovedBy: "ops",
            ApprovalReason: "Reviewed.", ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
            EvidenceReferences: CreateEvidenceReferences(RunType.Paper)));

        decision.Success.Should().BeTrue(decision.Reason);
        var record = (await service.GetPromotionHistoryAsync()).Single();
        record.ChecklistReviews.Should().BeNull();
        record.AcknowledgedDisclosures.Should().BeNull();
        record.Disclosures.Should().NotBeEmpty("the facts are kept even when nobody acknowledged them");
    }

    [Fact]
    public async Task Evaluate_PaperRun_ComparesFillsWithTheBacktestThatCoversItsDates()
    {
        var service = BuildService(out var store);
        var start = new DateTimeOffset(2026, 5, 4, 14, 0, 0, TimeSpan.Zero);
        var promoted = CompletedBacktest();
        var covering = CompletedBacktest();
        covering = covering with
        {
            Metrics = covering.Metrics! with
            {
                Request = covering.Metrics.Request with { From = new DateOnly(2026, 5, 1), To = new DateOnly(2026, 5, 31) },
                Fills = [Fill(Guid.NewGuid(), start, 100m)]
            }
        };
        var paper = (StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper) with
        {
            StartedAt = start.AddDays(-1),
            EndedAt = start.AddDays(5),
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            ParentRunId = promoted.RunId,
            Metrics = BuildPassingResult() with { Fills = [Fill(Guid.NewGuid(), start.AddMinutes(10), 100.5m)] }
        }).AsTestedRevision();
        foreach (var run in new[] { promoted, covering, paper })
            await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(paper.RunId);

        var disclosure = Disclosure(result, PromotionDisclosureCodes.FillParity);
        disclosure.RequiresAcknowledgement.Should().BeTrue();
        disclosure.Detail.Should().Contain("10 minutes later").And.Contain("50 bp worse").And.Contain(covering.RunId);
        result.ApprovalBlockers.Should().BeEmpty("a live promotion cites a different source for each item");
    }

    [Theory]
    [InlineData("default", false, "Same-bar fills: no. Commission: charged. Slippage: 5 bp.")]
    [InlineData("scaled-slippage", false, "Slippage: 5 bp stated, 10 bp charged on average.")]
    [InlineData("same-bar", true, "Same-bar fills: yes")]
    [InlineData("free", true, "Commission: none charged")]
    [InlineData("free-schedule", true, "Commission: none charged")]
    [InlineData("charging-schedule", false, "Commission: charged")]
    [InlineData("no-slippage", true, "Slippage: none")]
    [InlineData("order-book", false, "Slippage: from the order book")]
    [InlineData("optimistic", true, "Same-bar fills: no")]
    [InlineData("biased-universe", true, "Universe discovered from local data")]
    [InlineData("adjusted-prices", false, "Corporate-action adjusted prices")]
    [InlineData("other-engine", true, "did not retain how its orders were filled")]
    public async Task Evaluate_Backtest_DisclosesAssumptionsThatFlatterIt(string scenario, bool acknowledge, string expected)
    {
        var service = BuildService(out var store);
        var run = CompletedBacktest();
        var metrics = run.Metrics!;
        var request = metrics.Request;
        metrics = scenario switch
        {
            "same-bar" => metrics with { Request = request with { FillTiming = FillTiming.SameBar } },
            "free" => metrics with { Request = request with { CommissionKind = BacktestCommissionKind.Free } },
            "free-schedule" or "charging-schedule" => metrics with
            {
                Request = request with { CommissionKind = BacktestCommissionKind.BrokerSchedule },
                Fills = [new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10, 100m, 0m, DateTimeOffset.UnixEpoch)],
                Metrics = metrics.Metrics with { TotalCommissions = scenario == "free-schedule" ? 0m : 5m }
            },
            "scaled-slippage" => metrics with
            {
                TcaReport = new TcaReport(DateTimeOffset.UnixEpoch, null, new TcaCostSummary(0m, 0m, 0m, 0m, 0d, 0, 0, 0), [], [])
                {
                    EffectiveSlippage = new TcaEffectiveSlippage(5m, 50m, 10m, MarketFills: 1, OtherFills: 0)
                }
            },
            "no-slippage" => metrics with { Request = request with { SlippageBasisPoints = 0m } },
            "order-book" => metrics with
            {
                Request = request with { SlippageBasisPoints = 0m, DefaultExecutionModel = ExecutionModel.OrderBook }
            },
            "optimistic" => metrics with { Request = request with { FillConservatism = FillConservatism.Optimistic } },
            "biased-universe" => metrics with { BiasDisclosure = Bias("universe", "Universe discovered from local data") },
            "adjusted-prices" => metrics with { BiasDisclosure = Bias("corporate-actions", "Corporate-action adjusted prices") },
            _ => metrics
        };
        run = run with { Metrics = metrics, Engine = scenario == "other-engine" ? "Lean" : run.Engine };
        await store.RecordRunAsync(scenario == "other-engine" ? WithCanonicalInputHash(run) : run);

        var disclosure = Disclosure(await service.EvaluateAsync(run.RunId), PromotionDisclosureCodes.SimulationAssumptions);

        disclosure.RequiresAcknowledgement.Should().Be(acknowledge);
        disclosure.Detail.Should().Contain(expected);
    }

    [Fact]
    public async Task Evaluate_SameSettingsFromEditedCode_CountsEachDifferentResultOnce()
    {
        var service = BuildService(out var store);
        await store.RecordRunAsync(FromArtifact('a', 0.5d));
        await store.RecordRunAsync(FromArtifact('a', 0.5d));
        // A rebuild gives the code a new identity but the same result.
        await store.RecordRunAsync(FromArtifact('b', 0.5d));
        await store.RecordRunAsync(FromArtifact('c', 1.0d));
        // Recorded without an artifact, so it cannot show that its rules differed.
        await store.RecordRunAsync(WithCanonicalInputHash(Variant("10", 0.2d) with { StrategyArtifactId = null }));
        var run = FromArtifact('d', 1.5d);
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.Selection!.TrialCount.Should().Be(3);
        Disclosure(result, PromotionDisclosureCodes.Selection).Detail.Should().Contain("Treat this count as a minimum");

        static StrategyRunEntry FromArtifact(char content, double sharpe) =>
            Variant("10", sharpe).WithStrategyArtifact("sa1-" + new string(content, 64));
    }

    [Fact]
    public async Task Evaluate_OnlyVariant_ReportsHowMuchItsLengthSupports()
    {
        var service = BuildService(out var store);
        var run = Variant("10", 1.5d);
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        // One year of normal daily returns: 1.5 / sqrt(365) * sqrt(364) = 1.5 standard errors, or 93%.
        result.Selection!.ProbabilisticSharpeRatio.Should().BeApproximately(0.933d, 0.005d);
        result.Selection.DeflatedSharpeProbability.Should().BeNull();
        var disclosure = Disclosure(result, PromotionDisclosureCodes.Selection);
        disclosure.RequiresAcknowledgement.Should().BeFalse();
        disclosure.Detail.Should().Contain("above zero is 93%, assuming normally distributed daily returns");
    }

    [Fact]
    public async Task Evaluate_PaperRun_CarriesItsBacktestsCaveatsIntoTheLiveDecision()
    {
        var service = BuildService(out var store);
        var source = Variant("10", 1.5d) with { SweepId = "sweep-1", SweepDefinitionHash = "a" };
        source = source with
        {
            Metrics = source.Metrics! with
            {
                Request = source.Metrics.Request with { FillTiming = FillTiming.SameBar },
                LedgerIntegrityBreaks = [new(DateTimeOffset.UnixEpoch, "AccountCash", "main", null, 1_000m, 993m, "Cash differs.")],
                BiasDisclosure = Bias("ledger-integrity-break", "1 ledger integrity difference(s) on 1 day(s)")
            }
        };
        await store.RecordRunAsync(source);
        await store.RecordRunAsync(Variant("20", 0.4d) with { StrategyId = "s1-v2", SweepId = "sweep-1", SweepDefinitionHash = "a" });
        var paper = CompletedPaper(source.RunId);
        await store.RecordRunAsync(paper);

        var result = await service.EvaluateAsync(paper.RunId);

        result.Selection!.TrialCount.Should().Be(2);
        var selection = Disclosure(result, PromotionDisclosureCodes.Selection);
        selection.Title.Should().Be("Chosen from 2 recorded variants");
        selection.Detail.Should().Contain($"Source backtest: {source.RunId}.");
        var assumptions = Disclosure(result, PromotionDisclosureCodes.SimulationAssumptions);
        assumptions.RequiresAcknowledgement.Should().BeTrue();
        assumptions.Detail.Should().Contain("Same-bar fills: yes").And.Contain(source.RunId)
            .And.NotContain("ledger integrity", "the ledger disclosure already says it");
        Disclosure(result, PromotionDisclosureCodes.LedgerIntegrity).Detail.Should().Contain($"Source backtest: {source.RunId}.");
    }

    [Fact]
    public async Task Evaluate_PaperRunWhoseBacktestIsMissing_SaysTheCaveatsAreUnknown()
    {
        var service = BuildService(out var store);
        var paper = CompletedPaper("removed-run");
        await store.RecordRunAsync(paper);

        var result = await service.EvaluateAsync(paper.RunId);

        result.Selection.Should().BeNull();
        var disclosure = Disclosure(result, PromotionDisclosureCodes.Selection);
        disclosure.RequiresAcknowledgement.Should().BeTrue();
        disclosure.Detail.Should().Contain("removed-run could not be read");
    }

    private static StrategyRunEntry CompletedPaper(string sourceRunId) =>
        (StrategyRunEntry.Start("s1", "Strategy One", RunType.Paper) with
        {
            EndedAt = DateTimeOffset.UtcNow,
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            ParentRunId = sourceRunId,
            Metrics = BuildPassingResult()
        }).AsTestedRevision();

    private static BiasDisclosureReport Bias(string code, string title) => new(
        FillTiming.NextBar, FillConservatism.Conservative, DelistingPolicy.LiquidateAtLastPrice,
        BiasDisclosureReport.UniverseSourceExplicit, true, [], [], [],
        [new BiasDisclosureItem(code, BiasSeverity.Warning, title, "Detail.")]);

    private static PromotionDisclosure Disclosure(PromotionEvaluationResult result, string code) =>
        result.Disclosures.Single(disclosure => disclosure.Code == code);

    private static StrategyRunEntry CompletedBacktest() => (StrategyRunEntry.Start("s1", "Strategy One", RunType.Backtest) with
    {
        LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
        EndedAt = DateTimeOffset.UtcNow,
        Metrics = BuildPassingResult()
    }).AsTestedRevision();

    private static StrategyRunEntry Variant(string window, double sharpe)
    {
        var run = CompletedBacktest();
        return WithCanonicalInputHash(run with
        {
            ParameterSet = new Dictionary<string, string> { ["window"] = window },
            Metrics = run.Metrics! with { Metrics = run.Metrics.Metrics with { SharpeRatio = sharpe } },
            OutputMetadata = new Dictionary<string, string> { ["snapshotCount"] = "365" }
        });
    }

    private static PromotionApprovalRequest ReviewedApproval(StrategyRunEntry run, PromotionEvaluationResult evaluation) =>
        new(run.RunId, ApprovedBy: "ops", ApprovalReason: "The edge held through the May sell-off.",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
            EvidenceReferences: CreateEvidenceReferences(RunType.Paper))
        {
            ChecklistReviews = PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper)
                .Select(item => new PromotionChecklistReview(item, CanonicalPromotionVaultReference)).ToArray(),
            AcknowledgedDisclosures = evaluation.Disclosures.Where(disclosure => disclosure.RequiresAcknowledgement)
                .Select(disclosure => disclosure.Id).ToArray()
        };

    private static FillEvent Fill(Guid id, DateTimeOffset? at = null, decimal price = 100m) =>
        new(id, Guid.NewGuid(), "SPY", 10, price, 1m, at ?? new DateTimeOffset(2026, 2, 2, 15, 0, 0, TimeSpan.Zero));

    private static MarketDataInputEvidence Input(bool gapFilled = false, bool repaired = false) => new(
        ProviderId: "alpaca", Repaired: repaired, GapFilled: gapFilled, QualityScore: 0.99,
        QualityAssessedAt: DateTimeOffset.UtcNow, QualityThreshold: 0.8,
        AssessmentFrom: new DateOnly(2026, 1, 1), AssessmentTo: new DateOnly(2026, 3, 1));

    private static void PostFill(global::Meridian.Ledger.Ledger ledger, Guid fillId, MarketDataInputEvidence input) =>
        ledger.PostLines(new DateTimeOffset(2026, 2, 2, 15, 0, 0, TimeSpan.Zero), "Buy SPY",
            [(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("SPY")), 1_000m, 0m), (LedgerAccounts.Cash, 0m, 1_000m)],
            new JournalEntryMetadata(FillId: fillId, Tags: MarketDataInputEvidenceTags.Create([input])));
}
