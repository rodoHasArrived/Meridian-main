using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using NSubstitute;

namespace Meridian.Tests.Strategies;

/// <summary>
/// ADR-034 consumer migration for accruals: the source adapter reads the terms valid at the end of the
/// accrual period, flags an in-period economic change, and keeps reading the projection row when the
/// period-end economics are the latest recorded ones.
/// </summary>
public sealed class SecurityMasterAccountingValidTimeTests
{
    // The run's portfolio is dated mid-January 2041, so the accrual period is January:
    // PeriodStart 2041-01-01, PeriodEnd 2041-02-01 (exclusive). 30/360 over that month is 1/12.
    private static readonly DateTimeOffset RunAsOf = new(2041, 1, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset IssueInstant = new(2041, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const decimal Par = 1_000_000m;
    private const decimal FivePercentJanuary = 4_166.67m;
    private const decimal SixPercentJanuary = 5_000.00m;
    private const decimal SevenPercentJanuary = 5_833.33m;

    [Fact]
    public async Task BuildRequest_AdaptsExclusiveEndToInclusiveCashSource()
    {
        var id = Guid.NewGuid();
        var source = Substitute.For<ISecurityActualCashActivitySource>();
        var adapter = new SecurityMasterAccountingEventSourceAdapter(
            QueryReturning(id, Definition(id, 2, couponRate: 6m)), actualCashActivitySource: source);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        request!.PeriodEnd.Should().Be(new DateOnly(2041, 2, 1));
        await source.Received(1).GetActualActivityAsync(request.Positions,
            new DateOnly(2041, 1, 1), new DateOnly(2041, 1, 31), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoReader_ReadsTheLatestProjectionDefinition_WithoutValidity()
    {
        var id = Guid.NewGuid();
        var latest = Definition(id, 2, couponRate: 6m);
        var query = QueryReturning(id, latest);
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        request.Should().NotBeNull();
        request!.PeriodStart.Should().Be(new DateOnly(2041, 1, 1));
        request.PeriodEnd.Should().Be(new DateOnly(2041, 2, 1));
        var security = request.Securities.Should().ContainSingle().Subject;
        var coverage = request.TermsCoverage.Should().ContainSingle().Subject;
        coverage.Should().Be(new SecurityAccountingTermsCoverage(id, request.PeriodStart, request.PeriodEnd,
            SecurityTermsHistoryStatus.MissingReader, 2, UsedCompatibilityFallback: true));
        AssertUnsupported(request);
        security.TermsValidity.Should().BeNull();
        security.FixedIncomeTerms!.CouponRate.Should().Be(6m);
        var result = new SecurityMasterAccountingEventService().Generate(request);
        result.Issues.Select(static issue => issue.Code).Should().NotContain(SecurityMasterAccountingEventService.SecurityTermsChangedInPeriodCode);
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(SixPercentJanuary);
        await query.Received(1).GetEconomicDefinitionByIdAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PeriodEndingBeforeALaterCouponChange_AccruesOnTheEarlierCoupon()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var amended = Definition(id, 2, couponRate: 6m);
        var changeFrom = new DateTimeOffset(2041, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var query = QueryReturning(id, amended);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (changeFrom, amended)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query, validTime: reader);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        var security = request!.Securities.Should().ContainSingle().Subject;
        security.FixedIncomeTerms!.CouponRate.Should().Be(5m, "January's terms are the 5% valid before the March change");
        security.TermsValidity.Should().Be(new SecurityAccountingTermsValidity(1, IssueInstant, changeFrom, null));
        var result = new SecurityMasterAccountingEventService().Generate(request);
        result.Issues.Select(static issue => issue.Code).Should().NotContain(SecurityMasterAccountingEventService.SecurityTermsChangedInPeriodCode);
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(FivePercentJanuary);
        await query.DidNotReceive().GetEconomicDefinitionByIdAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ChangeInsidePeriod_RaisesTheIssue_AndAccruesOnPeriodEndTerms()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var midJanuary = Definition(id, 2, couponRate: 6m);
        var later = Definition(id, 3, couponRate: 7m);
        var changeFrom = new DateTimeOffset(2041, 1, 16, 0, 0, 0, TimeSpan.Zero);
        var laterFrom = new DateTimeOffset(2041, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var query = QueryReturning(id, later);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (changeFrom, midJanuary), (laterFrom, later)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query, validTime: reader);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        var security = request!.Securities.Should().ContainSingle().Subject;
        security.FixedIncomeTerms!.CouponRate.Should().Be(6m, "the period-end segment differs from the latest, so its definition is used");
        security.TermsValidity.Should().Be(new SecurityAccountingTermsValidity(2, changeFrom, laterFrom, changeFrom));
        AssertUnsupported(request);
        var result = new SecurityMasterAccountingEventService().Generate(request);
        var issue = result.Issues.Should().ContainSingle(static issue => issue.Code == SecurityMasterAccountingEventService.SecurityTermsChangedInPeriodCode).Subject;
        issue.Severity.Should().Be(ReconciliationBreakSeverity.Medium);
        issue.Reason.Should().Contain("2041-01-16").And.Contain("version 2");
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(SixPercentJanuary,
            "the single-terms accrual uses the period-end terms for the whole period");
        var comparison = result.AccrualComparisons.Should().ContainSingle().Subject;
        comparison.Change.Should().Be(AccrualChangeKind.ProspectiveAmendment);
        comparison.ExistingAmount.Should().Be(SixPercentJanuary);
        comparison.ComparisonAmount.Should().Be(4_583.33m);
        comparison.Difference.Should().Be(-416.67m);
        comparison.ReviewReason.Should().BeNull();
        comparison.Intervals.Select(i => i.AccrualDays).Should().Equal(15, 15);
        comparison.Intervals.Select(i => i.AnnualRate).Should().Equal(0.05m, 0.06m);
        comparison.Intervals.SelectMany(i => i.StreamVersions).Should().Equal(1L, 2L);
        comparison.Intervals[0].EndExclusive.Should().Be(changeFrom);
        comparison.Intervals[1].EndExclusive.Should().Be(IssueInstant.AddMonths(1));

        var originalResult = new SecurityMasterAccountingEventService().Generate(request with
        {
            Securities = [security with { TermsHistory = null }]
        });
        result.AccrualCalculations.Should().BeEquivalentTo(originalResult.AccrualCalculations);
        result.ExpectedEvents.Should().BeEquivalentTo(originalResult.ExpectedEvents);
        result.JournalPreviews.Should().BeEquivalentTo(originalResult.JournalPreviews);
        result.Issues.Should().BeEquivalentTo(originalResult.Issues);
        await query.DidNotReceive().GetEconomicDefinitionByIdAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LatestTermsEqualPeriodEndTerms_UsesTheProjectionDefinition_AndAttachesValidity()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var amended = Definition(id, 2, couponRate: 6m);
        var changeFrom = new DateTimeOffset(2041, 1, 16, 0, 0, 0, TimeSpan.Zero);
        // The projection row carries the same economics as the period-end segment but a ticker the
        // segment does not, so reading the projection is visible in the resolved symbol.
        var projectionRow = amended with
        {
            Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "PROJ", true, IssueInstant.AddYears(-1))]
        };
        var query = QueryReturning(id, projectionRow);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (changeFrom, amended)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query, validTime: reader);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        var security = request!.Securities.Should().ContainSingle().Subject;
        security.Symbol.Should().Be("PROJ", "the projection row is read exactly as before");
        security.FixedIncomeTerms!.CouponRate.Should().Be(6m);
        security.TermsValidity.Should().Be(new SecurityAccountingTermsValidity(2, changeFrom, null, changeFrom));
        await query.Received(1).GetEconomicDefinitionByIdAsync(id, Arg.Any<CancellationToken>());
        var result = new SecurityMasterAccountingEventService().Generate(request);
        result.Issues.Should().ContainSingle(static issue => issue.Code == SecurityMasterAccountingEventService.SecurityTermsChangedInPeriodCode);
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(SixPercentJanuary);
    }

    [Fact]
    public async Task IdentifierOnlyChangeInsidePeriod_IsNotAnEconomicChange()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var relabelled = Definition(id, 2, couponRate: 5m) with
        {
            Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, "987654321", true, IssueInstant.AddYears(-1))]
        };
        var changeFrom = new DateTimeOffset(2041, 1, 16, 0, 0, 0, TimeSpan.Zero);
        var query = QueryReturning(id, relabelled);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (changeFrom, relabelled)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query, validTime: reader);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        var security = request!.Securities.Should().ContainSingle().Subject;
        security.TermsValidity!.ChangedWithinPeriodAt.Should().BeNull();
        security.TermsHistory!.Intervals.Should().ContainSingle().Which.Sources
            .Select(segment => segment.StreamVersion).Should().Equal(1L, 2L);
        var result = new SecurityMasterAccountingEventService().Generate(request);
        result.AccrualComparisons.Should().BeEmpty();
        result.Issues.Select(static issue => issue.Code).Should().NotContain(SecurityMasterAccountingEventService.SecurityTermsChangedInPeriodCode);
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(FivePercentJanuary);
    }

    [Fact]
    public async Task ChangeValidFromTheExclusivePeriodEnd_DoesNotGovernThePeriod()
    {
        // PeriodEnd is exclusive (ResolvePeriod supplies the next month's first day, and the accrual
        // and coupon generators treat it as exclusive). Terms valid from 2041-02-01 never applied to a
        // January day, so January should accrue on the 5% and raise no in-period change.
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var february = Definition(id, 2, couponRate: 6m);
        var later = Definition(id, 3, couponRate: 7m);
        var changeFrom = new DateTimeOffset(2041, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var laterFrom = new DateTimeOffset(2041, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var query = QueryReturning(id, later);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (changeFrom, february), (laterFrom, later)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query, validTime: reader);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        var security = request!.Securities.Should().ContainSingle().Subject;
        security.TermsValidity.Should().Be(new SecurityAccountingTermsValidity(1, IssueInstant, changeFrom, null));
        security.FixedIncomeTerms!.CouponRate.Should().Be(5m);
        var result = new SecurityMasterAccountingEventService().Generate(request);
        result.AccrualComparisons.Should().BeEmpty();
        result.Issues.Select(static issue => issue.Code).Should().NotContain(SecurityMasterAccountingEventService.SecurityTermsChangedInPeriodCode);
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(FivePercentJanuary);
    }

    [Fact]
    public async Task NoTermsValidAtPeriodEnd_FallsBackToTheProjectionWithoutValidity()
    {
        var id = Guid.NewGuid();
        var future = Definition(id, 1, couponRate: 7m);
        var query = QueryReturning(id, future);
        var reader = new FakeValidTimeReader(Segments((new DateTimeOffset(2041, 6, 1, 0, 0, 0, TimeSpan.Zero), future)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query, validTime: reader);

        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        var security = request!.Securities.Should().ContainSingle().Subject;
        var coverage = request.TermsCoverage.Should().ContainSingle().Subject;
        coverage.Should().Be(new SecurityAccountingTermsCoverage(id, request.PeriodStart, request.PeriodEnd,
            SecurityTermsHistoryStatus.NoApplicableDefinition, 1, UsedCompatibilityFallback: true));
        AssertUnsupported(request);
        security.TermsValidity.Should().BeNull();
        security.FixedIncomeTerms!.CouponRate.Should().Be(7m);
        await query.Received(1).GetEconomicDefinitionByIdAsync(id, Arg.Any<CancellationToken>());
        new SecurityMasterAccountingEventService().Generate(request)
            .AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(SevenPercentJanuary);
    }

    [Fact]
    public async Task MultipleChanges_ClipToPeriod_GroupIdentifierEdits_AndRoundOnlyTheTotal()
    {
        var id = Guid.NewGuid();
        var end = Definition(id, 4, 6m);
        var timeline = Segments(
            (IssueInstant.AddMonths(-1), Definition(id, 1, 6m)),
            (IssueInstant.AddDays(5), Definition(id, 2, 6m) with { DisplayName = "New label" }),
            (IssueInstant.AddDays(10), Definition(id, 3, 1.5m)),
            (IssueInstant.AddDays(20), end));
        var result = await GenerateAsync(end, timeline);
        var comparison = result.AccrualComparisons.Single();
        comparison.Intervals.Select(i => i.AccrualDays).Should().Equal(10, 10, 10);
        comparison.Intervals[0].Start.Should().Be(IssueInstant);
        comparison.Intervals[0].StreamVersions.Should().Equal(1L, 2L);
        // Rounding each contribution would give 1,666.67 + 416.67 + 1,666.67 = 3,750.01.
        comparison.ComparisonAmount.Should().Be(3_750m);
    }

    [Fact]
    public async Task ReconciliationSnapshot_PreservesLegacyShapeAndRoundTripsSeparateComparisonEvidence()
    {
        var id = Guid.NewGuid();
        var end = Definition(id, 2, 6m);
        var result = await GenerateAsync(end, Segments((IssueInstant, Definition(id, 1, 5m)), (IssueInstant.AddDays(15), end)));
        var legacy = new ReconciliationRunDetail(
            new ReconciliationRunSummary("receipt", "vt-run", RunAsOf, RunAsOf, null, 0, 0, 0, false, 0.01m, 0),
            [], [], AccrualCalculations: result.AccrualCalculations);
        var original = JsonSerializer.Serialize(legacy);
        original.Should().NotContain("AccrualComparisons");
        var updated = legacy with { AccrualComparisons = result.AccrualComparisons };
        var saved = JsonSerializer.Deserialize<ReconciliationRunDetail>(JsonSerializer.Serialize(updated))!;
        saved.AccrualComparisons.Should().BeEquivalentTo(result.AccrualComparisons);
        JsonSerializer.Serialize(saved with { AccrualComparisons = null }).Should().Be(original);
    }

    [Theory]
    [InlineData("overflow", AccrualChangeKind.ProspectiveAmendment)]
    [InlineData("deactivated", AccrualChangeKind.ProspectiveAmendment)]
    [InlineData("late", AccrualChangeKind.RetroactiveCorrection)]
    [InlineData("opening-correction", AccrualChangeKind.RetroactiveCorrection)]
    [InlineData("missing-start", AccrualChangeKind.IncompleteCoverage)]
    [InlineData("gap", AccrualChangeKind.IncompleteCoverage)]
    [InlineData("overlap", AccrualChangeKind.IncompleteCoverage)]
    [InlineData("missing-end", AccrualChangeKind.IncompleteCoverage)]
    [InlineData("intraday", AccrualChangeKind.ProspectiveAmendment)]
    [InlineData("day-count", AccrualChangeKind.ProspectiveAmendment)]
    [InlineData("repricing", AccrualChangeKind.ProspectiveAmendment)]
    public async Task UnsupportedHistory_EntersReviewWithoutPartialAmounts(string scenario, AccrualChangeKind expected)
    {
        var id = Guid.NewGuid();
        var first = Definition(id, 1, 5m);
        var last = Definition(id, 2, 6m);
        var boundary = IssueInstant.AddDays(15);
        if (scenario == "intraday")
            boundary = boundary.AddHours(1);
        if (scenario == "day-count")
            first = first with { EconomicTerms = Json(first.EconomicTerms.GetRawText().Replace("30/360", "ACT/365")) };
        if (scenario == "repricing")
            first = first with
            {
                EconomicTerms = Json(first.EconomicTerms.GetRawText().Replace(
                "\"schemaVersion\":2", "\"schemaVersion\":2,\"repriceWholePeriod\":true"))
            };
        if (scenario == "overflow")
            first = Definition(id, 1, decimal.MaxValue);
        var timeline = Segments((IssueInstant, first), (boundary, last));
        switch (scenario)
        {
            case "deactivated":
                last = Definition(id, 3, 6m);
                timeline = Segments((IssueInstant, first),
                    (IssueInstant.AddDays(4), Definition(id, 2, 5m) with { Status = SecurityStatusDto.Inactive }),
                    (boundary, last));
                break;
            case "late":
                timeline[1] = timeline[1] with { RecordedAt = boundary.AddMonths(1) };
                break;
            case "opening-correction":
                timeline = [timeline[1] with { ValidFrom = IssueInstant }];
                break;
            case "missing-start":
                timeline = [timeline[1]];
                break;
            case "gap":
            case "overlap":
                timeline[0] = timeline[0] with { ValidTo = boundary.AddDays(scenario == "gap" ? -1 : 1) };
                break;
            case "missing-end":
                timeline[1] = timeline[1] with { ValidTo = boundary.AddDays(1) };
                last = Definition(id, 3, 7m);
                timeline = [.. timeline, Segments((IssueInstant.AddMonths(2), last))[0]];
                break;
        }

        var result = await GenerateAsync(last, timeline);
        // With no governing end segment the compatibility path uses the projection.
        if (scenario == "missing-end")
        {
            result.TermsCoverage.Single().UsedCompatibilityFallback.Should().BeTrue();
            result.TermsCoverage.Single().History.Should().Be(SecurityTermsHistoryStatus.Partial);
        }
        result.AccrualCalculations.Single().AccruedAmount.Should().Be(
            scenario == "missing-end" ? SevenPercentJanuary : SixPercentJanuary);
        var comparison = result.AccrualComparisons.Single();
        comparison.Change.Should().Be(expected);
        comparison.ReviewReason.Should().NotBeNullOrEmpty();
        comparison.ComparisonAmount.Should().BeNull();
        comparison.Intervals.Should().OnlyContain(i => i.UnroundedAmount == null);
        result.Issues.Should().Contain(i => i.Code == "SM_ACCRUAL_COMPARISON_REVIEW");
    }

    [Fact]
    public async Task LateIdentifierEditAtOpening_DoesNotTriggerCorrectionReview()
    {
        var id = Guid.NewGuid();
        var latest = Definition(id, 2, 5m) with { DisplayName = "New label" };
        var timeline = Segments((IssueInstant.AddMonths(-1), Definition(id, 1, 5m)), (IssueInstant, latest));
        timeline[1] = timeline[1] with { RecordedAt = IssueInstant.AddDays(10) };

        var result = await GenerateAsync(latest, timeline);
        result.AccrualComparisons.Should().BeEmpty();
        result.Issues.Should().NotContain(i => i.Code == "SM_ACCRUAL_COMPARISON_REVIEW");
    }

    private static async Task<SecurityMasterAccountingEventResult> GenerateAsync(
        SecurityEconomicDefinitionRecord latest, SecurityTermsValidTimeSegment[] timeline)
    {
        var adapter = new SecurityMasterAccountingEventSourceAdapter(QueryReturning(latest.SecurityId, latest),
            validTime: new FakeValidTimeReader(timeline));
        var request = await adapter.BuildRequestAsync(Detail(latest.SecurityId), new ReconciliationRunRequest("vt-run"));
        return new SecurityMasterAccountingEventService().Generate(request!);
    }

    [Fact]
    public async Task StrictPreview_UsesGoverningVersionAndRejectsMismatchedEvidence()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, 5m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(QueryReturning(id, Definition(id, 2, 7m)), validTime: reader);
        var request = await adapter.BuildRequestAsync(Detail(id),
            new ReconciliationRunRequest("vt-run") { StrictHistoricalPreview = true });

        request!.StrictHistoricalPreview.Should().BeTrue();
        var result = new SecurityMasterAccountingEventService().Generate(request);
        result.TermsCoverage.Should().ContainSingle().Which.Should().Be(new SecurityAccountingTermsCoverage(
            id, request.PeriodStart, request.PeriodEnd, SecurityTermsHistoryStatus.Complete, 1, false));
        result.UnsupportedHistoricalPreviewCount.Should().Be(0);
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(FivePercentJanuary);
        AssertUnsupported(request with { TermsCoverage = [request.TermsCoverage.Single() with { SourceVersion = 2 }] });
        AssertUnsupported(request with { PeriodStart = request.PeriodStart.AddDays(-1) });
    }

    [Fact]
    public async Task StrictPreview_RejectsPartialHistoryOnceAcrossAccounts()
    {
        var id = Guid.NewGuid();
        var definition = Definition(id, 1, 5m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant.AddDays(1), definition)));
        var adapter = new SecurityMasterAccountingEventSourceAdapter(QueryReturning(id, definition), validTime: reader);
        var request = await adapter.BuildRequestAsync(Detail(id), new ReconciliationRunRequest("vt-run"));

        request!.TermsCoverage.Single().History.Should().Be(SecurityTermsHistoryStatus.Partial);
        var position = request.Positions.Single();
        AssertUnsupported(request with { Positions = [position, position with { AccountId = "second" }] });
    }

    [Fact]
    public async Task StrictPreview_KeepsCoveredSecurityWhenAnotherHasNoDefinition()
    {
        var id = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var definition = Definition(id, 1, 5m);
        var adapter = new SecurityMasterAccountingEventSourceAdapter(QueryReturning(id, definition),
            validTime: new FakeValidTimeReader(Segments((IssueInstant, definition))));
        var detail = Detail(id);
        var row = detail.Portfolio!.AccountingPositions.Single();
        var portfolio = detail.Portfolio with { AccountingPositions = [row, row with { SecurityId = missing, Symbol = "MISSING" }] };
        var request = await adapter.BuildRequestAsync(detail with { Portfolio = portfolio },
            new ReconciliationRunRequest("vt-run") { StrictHistoricalPreview = true });

        var result = new SecurityMasterAccountingEventService().Generate(request!);
        result.TermsCoverage.Should().Contain(new SecurityAccountingTermsCoverage(missing,
            request!.PeriodStart, request.PeriodEnd, SecurityTermsHistoryStatus.NoApplicableDefinition, null, false));
        result.UnsupportedHistoricalPreviewCount.Should().Be(1);
        result.AccrualCalculations.Should().ContainSingle().Which.AccruedAmount.Should().Be(FivePercentJanuary);
        result.ExpectedEvents.Should().OnlyContain(item => item.SecurityId == id);
    }

    private static void AssertUnsupported(SecurityMasterAccountingEventRequest request)
    {
        var result = new SecurityMasterAccountingEventService().Generate(request with { StrictHistoricalPreview = true });
        result.UnsupportedHistoricalPreviewCount.Should().Be(1);
        result.Issues.Should().Contain(issue => issue.Code == "SM_HISTORICAL_TERMS_UNSUPPORTED" &&
            issue.Severity == ReconciliationBreakSeverity.High);
        result.ExpectedEvents.Should().BeEmpty();
        result.AccrualCalculations.Should().BeEmpty();
        result.JournalPreviews.Should().BeEmpty();
        result.AccrualComparisons.Should().BeEmpty();
    }

    private static ISecurityMasterQueryService QueryReturning(Guid id, SecurityEconomicDefinitionRecord definition)
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetEconomicDefinitionByIdAsync(id, Arg.Any<CancellationToken>()).Returns(definition);
        return query;
    }

    private static StrategyRunDetail Detail(Guid id)
    {
        var summary = new StrategyRunSummary("vt-run", "synthetic", "Synthetic", default, default, default,
            IssueInstant, RunAsOf, null, null, "synthetic", null, null, null, null, 0, RunAsOf);
        var reference = new WorkstationSecurityReference(id, "Synthetic CD", "CertificateOfDeposit", "USD", SecurityStatusDto.Active, "SYNTH");
        // The adapter reads retained native accounting positions; a display-only portfolio position
        // has no native-unit evidence and is reported as a coverage issue instead.
        var portfolio = new PortfolioSummary("synthetic", "vt-run", RunAsOf, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            [new PortfolioPositionSummary("SYNTH", (long)Par, 100m, 0, 0, false, reference)])
        {
            AccountingPositions = [new StrategyPositionAccountingEvidence(
                "SYNTH", "synthetic", id, IsShort: false, Quantity: Par, MonetaryBasis: Par,
                QuantityUnit: nameof(SecurityLotUnitKind.FaceValue), Multiplier: 1m, Currency: "USD")
            {
                FaceChanges = [new(DateOnly.FromDateTime(IssueInstant.UtcDateTime), Par)]
            }]
        };
        return new StrategyRunDetail(summary, new Dictionary<string, string>(), portfolio, null);
    }

    // An economic-only certificate of deposit (the shape the rate-unit suite pins): 1,000,000 par,
    // fixed Percent coupon, quarterly on 30/360, issued 2041-01-01 and maturing 2042-01-01.
    private static SecurityEconomicDefinitionRecord Definition(Guid id, long version, decimal couponRate)
    {
        var economic = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 2,
            termsFormat = "economic",
            maturity = new { issueDate = "2041-01-01", maturityDate = "2042-01-01" },
            coupon = new { couponType = "Fixed", couponRate, paymentFrequency = "Quarterly", dayCount = "30/360" },
            rateConvention = new { rateUnit = "Percent" }
        });
        return new SecurityEconomicDefinitionRecord(id, "CertificateOfDeposit", null, "CertificateOfDeposit", "CertificateOfDeposit", null, null,
            SecurityStatusDto.Active, "Synthetic CD", "USD", Json("{}"), Json("""{"accountingClassification":"HeldToMaturity"}"""), economic, Json("{}"),
            version, IssueInstant, null, [], "CertificateOfDeposit", null);
    }

    private static SecurityTermsValidTimeSegment[] Segments(
        params (DateTimeOffset ValidFrom, SecurityEconomicDefinitionRecord Definition)[] events)
    {
        var ordered = events.OrderBy(static item => item.ValidFrom).ToArray();
        return ordered
            .Select((item, index) => new SecurityTermsValidTimeSegment(
                item.Definition.SecurityId,
                item.Definition.Version,
                item.ValidFrom,
                item.ValidFrom,
                index + 1 < ordered.Length ? ordered[index + 1].ValidFrom : null,
                item.Definition))
            .ToArray();
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private sealed class FakeValidTimeReader(IReadOnlyList<SecurityTermsValidTimeSegment> timeline) : ISecurityTermsValidTimeReader
    {
        public Task<SecurityTermsValidTimeSegment?> GetValidAtAsync(
            Guid securityId, DateTimeOffset validAt, DateTimeOffset? knownAt = null, CancellationToken ct = default)
            => Task.FromResult(timeline.LastOrDefault(segment => segment.SecurityId == securityId && segment.ValidFrom <= validAt));

        public Task<IReadOnlyList<SecurityTermsValidTimeSegment>> GetTimelineAsync(
            Guid securityId, DateTimeOffset? knownAt = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecurityTermsValidTimeSegment>>(
                timeline.Where(segment => segment.SecurityId == securityId).ToArray());
    }
}
