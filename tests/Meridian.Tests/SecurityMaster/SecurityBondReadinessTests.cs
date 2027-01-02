using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Status = Meridian.Contracts.SecurityMaster.SecurityBondReadinessStatus;
using Query = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityBondReadinessTests
{
    private static readonly Guid Bond = Guid.Parse("dc32e9fa-2eb2-4fa8-9cdb-0a4a84d93de1");
    private static readonly DateTimeOffset AsOf = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset KnownAt = AsOf.AddDays(3);
    private const string Fund = "test-fund";
    private readonly ISecurityTermsValidTimeReader _history = Substitute.For<ISecurityTermsValidTimeReader>();
    private readonly ISecurityMasterCashFlowStore _sources = Substitute.For<ISecurityMasterCashFlowStore>();
    private readonly ISecurityMasterPricingStore _prices = Substitute.For<ISecurityMasterPricingStore>();
    private readonly ISecurityCashFlowReceiptStore _receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
    private readonly ISecurityForwardCurveProvider _curves = Substitute.For<ISecurityForwardCurveProvider>();
    private readonly Query _current = Substitute.For<Query>();

    public SecurityBondReadinessTests()
    {
        _sources.GetSourceAsync(Bond, Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowSourceDto(Bond, StructuredCashFlowSourceKind.CalculatedBullet, AsOf.AddDays(-1), false, null, null));
        _prices.GetHierarchyAsOfAsync(Bond, Fund, AsOf, Arg.Any<CancellationToken>(), KnownAt).Returns(
            new SecurityPricingHierarchyDto(Bond, Fund, [new(1, "test", "Test", 2)], AsOf.AddDays(-10), "operator"));
        _prices.GetRawPricesAsync(Bond, AsOf, Arg.Any<CancellationToken>(), KnownAt).Returns([]);
        _curves.GetForwardCurveAsync("SOFR", Arg.Is<BondCalculationContext>(c => c.AsOf == AsOf && c.KnownAt == KnownAt),
            Arg.Any<CancellationToken>()).Returns(new SecurityForwardCurve("SOFR", new(2026, 1, 31), [new(new(2026, 7, 15), 0.04m)]));
    }

    [Fact]
    public async Task FixedRate_NoPrice_AllowsIncomeOnly_AndDoesNotRetainAnything()
    {
        var result = await AssessAsync(Period());

        result.SecurityVersion.Should().Be(3);
        result.AsOf.Should().Be(AsOf);
        result.KnownAt.Should().Be(KnownAt);
        result.FundProfileId.Should().Be(Fund);
        result.CouponKind.Should().Be("Fixed");
        result.Workflows.Should().HaveCount(2);
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, Status.Ready, "ScheduleCalculated");
        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Blocked, "NoPriceSelection");
        await NoSideEffectsOrCurrentTermsAsync();
    }

    [Fact]
    public async Task FloatingRate_ForecastAndQuoteCannotSubstituteForElapsedReset()
    {
        Quote();
        var result = await AssessAsync(Period(floating: true));

        result.SecurityVersion.Should().Be(3, "missing market evidence does not deregister or amend the bond");
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, Status.Blocked, "HistoricalFixingMissing")
            .Reason.Should().Contain("2026-01-15").And.Contain("SOFR");
        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Ready, "QuoteEligible");
        await NoSideEffectsOrCurrentTermsAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task FloatingRate_DatedFixingAndEligibleCurve_AllowProjectionEvenWhenFixingIsZero(int fixingPercent)
    {
        Quote();
        var result = await AssessAsync(Period(floating: true, fixing: fixingPercent / 100m));
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, Status.Ready, "ScheduleCalculated");
        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Ready, "QuoteEligible");
        await NoSideEffectsOrCurrentTermsAsync();
    }

    [Fact]
    public async Task NoTermsAtCutoffs_DoesNotReadCurrentTermsOrMarketData()
    {
        var result = await AssessAsync();
        result.SecurityVersion.Should().BeNull();
        result.Workflows.Should().OnlyContain(w => w.Status == Status.Blocked && w.Code == "NoEligibleTerms");
        _prices.ReceivedCalls().Should().BeEmpty();
        _sources.ReceivedCalls().Should().BeEmpty();
        await NoSideEffectsOrCurrentTermsAsync();
    }

    [Fact]
    public async Task LaterCorrection_ChangesTheSelectedRevisionOnlyAtItsRecordingCutoff()
    {
        var early = Period(floating: true);
        var correction = Period(floating: true, fixing: 0.03m, version: 4) with { RecordedAt = KnownAt };
        _history.GetTimelineAsync(Bond, AsOf, Arg.Any<CancellationToken>()).Returns([early]);
        _history.GetTimelineAsync(Bond, KnownAt, Arg.Any<CancellationToken>()).Returns([correction]);
        var service = Service();

        var then = await service.GetBondReadinessAsync(Bond, AsOf, AsOf, Fund);
        var now = await service.GetBondReadinessAsync(Bond, AsOf, KnownAt, Fund);

        then.SecurityVersion.Should().Be(3);
        Check(then, SecurityBondWorkflow.ContractualIncomeProjection, Status.Blocked, "HistoricalFixingMissing");
        now.SecurityVersion.Should().Be(4);
        Check(now, SecurityBondWorkflow.ContractualIncomeProjection, Status.Ready, "ScheduleCalculated");
        now.TermsRecordedAt.Should().Be(KnownAt);
        await NoSideEffectsOrCurrentTermsAsync();
    }

    [Theory]
    [InlineData("2027-07-15", Status.Unsupported, "HistoricalProjectionSpansTerms")]
    [InlineData("2027-01-15", Status.Ready, "ScheduleCalculated")]
    public async Task FutureEffectiveAmendment_RequiresPeriodAwareIncomeOnlyForChangedEconomics(
        string maturity, Status status, string code)
    {
        Quote();
        var boundary = AsOf.AddMonths(1);
        var first = Period() with { ValidTo = boundary };
        var second = Period(version: 4, maturity: maturity) with { ValidFrom = boundary, RecordedAt = KnownAt };

        var result = await AssessAsync(first, second);

        result.SecurityVersion.Should().Be(3);
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, status, code);
        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Ready, "QuoteEligible");
        await NoSideEffectsOrCurrentTermsAsync();
    }

    [Theory]
    [InlineData(5, Status.Unsupported, "OvernightObservationsRequired")]
    [InlineData(2, Status.Ready, "ScheduleCalculated")]
    public async Task OvernightWorkflow_DoesNotTreatOneResetAsDailyObservations(int stamp, Status expected, string code)
    {
        Quote();
        var result = await AssessAsync(Period(floating: true, fixing: 0.03m, overnightStamp: stamp));
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, expected, code);
        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Ready, "QuoteEligible");
    }

    [Fact]
    public async Task ScheduledResetWithoutRate_ReportsMissingObservedFixingBeforeMissingForecastCurve()
    {
        _curves.GetForwardCurveAsync(default!, default(BondCalculationContext)!, default).ReturnsForAnyArgs((SecurityForwardCurve?)null);
        var result = await AssessAsync(Period(floating: true, dateOnlyReset: true));
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, Status.Blocked, "HistoricalFixingMissing");
        _curves.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task FutureRecordedOrMismatchedTerms_FailClosed()
    {
        foreach (var bad in new[] { Period() with { RecordedAt = KnownAt.AddTicks(1) },
            Period() with { SecurityId = Guid.NewGuid() }, Period() with { StreamVersion = 5 } })
        {
            var result = await AssessAsync(bad);
            result.SecurityVersion.Should().BeNull();
            result.Workflows.Should().OnlyContain(w => w.Status == Status.Unavailable);
        }
        _prices.ReceivedCalls().Should().BeEmpty();
        _sources.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("EUR", 0, "PriceCurrencyMismatch")]
    [InlineData("USD", -3, "StalePrice")]
    [InlineData("USD", 1, "NoPriceSelection")]
    public async Task IneligibleQuotes_DoNotBlockIncome(string currency, int dayOffset, string reason)
    {
        Quote(currency, dayOffset);
        var result = await AssessAsync(Period());
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, Status.Ready, "ScheduleCalculated");
        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Blocked, reason);
        await NoSideEffectsOrCurrentTermsAsync();
    }

    [Fact]
    public async Task LateSourceAssignment_CannotEstablishHistoricalIncome()
    {
        Quote();
        _sources.GetSourceAsync(Bond, Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowSourceDto(Bond, StructuredCashFlowSourceKind.CalculatedBullet, KnownAt.AddTicks(1), false, null, null));

        var result = await AssessAsync(Period());

        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, Status.Blocked, "CashFlowSourceIneligible");
        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Ready, "QuoteEligible");
    }

    [Fact]
    public async Task SourceOutage_DoesNotBecomeAMissingPriceOrHideTheOtherCheck()
    {
        _prices.GetRawPricesAsync(Bond, AsOf, Arg.Any<CancellationToken>(), KnownAt).ThrowsAsync(new IOException("sensitive detail"));

        var result = await AssessAsync(Period());

        Check(result, SecurityBondWorkflow.QuotedValuation, Status.Unavailable, "EvidenceUnavailable")
            .Reason.Should().NotContain("sensitive detail");
        Check(result, SecurityBondWorkflow.ContractualIncomeProjection, Status.Ready, "ScheduleCalculated");
    }

    [Fact]
    public async Task CancelledRead_PropagatesCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service().GetBondReadinessAsync(Bond, AsOf, KnownAt, Fund, cancelled.Token));
    }

    private static SecurityBondWorkflowAssessmentDto Check(SecurityBondReadinessDto result, SecurityBondWorkflow workflow, Status status, string code)
    {
        var row = result.Workflows.Single(w => w.Workflow == workflow);
        row.Status.Should().Be(status, "{0} returned {1} ({2})", workflow, row.Code, row.Reason);
        row.Code.Should().Be(code);
        return row;
    }

    private void Quote(string currency = "USD", int dayOffset = 0)
        => _prices.GetRawPricesAsync(Bond, AsOf, Arg.Any<CancellationToken>(), KnownAt).Returns(
            [new SecurityRawPriceDto("test", 101m, AsOf.AddDays(dayOffset), SecurityPriceUnit.PercentOfPar) { QuoteCurrency = currency }]);

    private async Task NoSideEffectsOrCurrentTermsAsync()
    {
        _current.ReceivedCalls().Should().BeEmpty("historical readiness uses only the governing terms at both cutoffs");
        _receipts.ReceivedCalls().Should().BeEmpty("passive checks must not read or write retained calculation receipts");
        await _prices.DidNotReceiveWithAnyArgs().RetainPriceSelectionAsync(default!, default, default);
    }

    private SecurityMasterOperationalReadinessService Service()
        => new(terms: _history, cashFlows: new SecurityMasterCashFlowService(_sources, [], _current,
            NullLogger<SecurityMasterCashFlowService>.Instance, _curves, receiptStore: _receipts),
            pricing: new SecurityMasterPricingService(_prices, _current, NullLogger<SecurityMasterPricingService>.Instance));

    private Task<SecurityBondReadinessDto> AssessAsync(params SecurityTermsValidTimeSegment[] timeline)
    {
        _history.GetTimelineAsync(Bond, KnownAt, Arg.Any<CancellationToken>()).Returns(timeline);
        return Service().GetBondReadinessAsync(Bond, AsOf, KnownAt, Fund);
    }

    private static SecurityTermsValidTimeSegment Period(bool floating = false, decimal? fixing = null, long version = 3,
        string maturity = "2027-01-15", bool dateOnlyReset = false, int? overnightStamp = null)
    {
        var issue = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var terms = new Dictionary<string, object>
        {
            ["termsFormat"] = SecurityTermsFormats.Flat,
            ["assetClassTermsVersion"] = 2,
            ["subclass"] = floating ? "FloatingRate" : "FixedRate",
            ["isCallable"] = false,
            ["issueDate"] = "2026-01-15",
            ["maturity"] = maturity,
            ["couponType"] = floating ? "Floating" : "Fixed",
            ["paymentFrequency"] = "SemiAnnual",
            ["dayCount"] = "30/360",
            ["par"] = 1_000_000m,
            ["scheduleConventions"] = new { accrualAdjusted = false, couponRateUnit = "Fraction", couponCashBasis = "Level" }
        };
        if (overnightStamp is { } stamp)
        {
            terms["assetClassTermsVersion"] = stamp;
            terms["bondWorkflow"] = JsonSerializer.Deserialize<JsonElement>(Workbench.BondWorkflowAdmissionFixtures.Overnight);
        }
        if (floating)
        {
            terms["floatingIndex"] = "SOFR";
            if (dateOnlyReset)
                terms["resetSchedule"] = new[] { new { resetDate = "2026-01-15" } };
            else if (fixing.HasValue)
                terms["resetSchedule"] = new[] { new { resetDate = "2026-01-15", fixingRate = fixing.Value } };
        }
        else
            terms["couponRate"] = 0.05m;
        var empty = JsonSerializer.SerializeToElement(new { });
        var definition = new SecurityEconomicDefinitionRecord(Bond, "FixedIncome", null, "Bond", "Bond", null, null,
            SecurityStatusDto.Active, "Synthetic bond", "USD", empty,
            JsonSerializer.SerializeToElement(new { displayName = "Synthetic bond", currency = "USD" }),
            empty, empty, version, issue, null, [], "Bond", JsonSerializer.SerializeToElement(terms));
        return new(Bond, version, issue, issue, null, definition);
    }
}
