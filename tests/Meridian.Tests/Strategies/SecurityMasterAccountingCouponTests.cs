using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Instruments.FixedIncome;
using Meridian.Strategies.Services;
using NSubstitute;

namespace Meridian.Tests.Strategies;

public sealed class SecurityMasterAccountingCouponTests
{
    private static readonly Guid Account = Guid.Parse("bd02de92-a22f-46fa-bf6b-7f7940132ae2");
    private static readonly Guid Id = Guid.Parse("10a28ae3-04bb-44b7-abb0-f33462ef45ba");
    private static readonly Guid Batch = Guid.Parse("47baa126-31b9-4e5c-8f4d-4c29bd66db38");
    private static readonly DateTimeOffset Issued = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const decimal Face = 100_000m;

    [Theory]
    [InlineData(2027, 1)]
    [InlineData(2028, 0)]
    public async Task ScheduledCoupon_RetainsVersionAndAcceptedHolding_AlsoOnMaturity(int year, int accruals)
    {
        var (result, holdings) = await Preview(year);
        var payment = result.ExpectedEvents.Should().ContainSingle(
            e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest).Subject;
        payment.IncomeAmount.Should().Be(5_000m);
        payment.EventDate.Should().Be(new DateOnly(year, 1, 1));
        payment.InputSnapshot.SecurityVersion.Should().Be(9);
        payment.EvidenceLinks.Should().Contain($"custodian:{Batch:D}:source-hash");
        payment.EvidenceLinks.Should().Contain($"security-master:{Id:D}:v9");
        payment.EvidenceLinks.Should().Contain(link => link.StartsWith("bond-workflow:"));
        result.AccrualCalculations.Should().HaveCount(accruals);
        result.Issues.Should().ContainSingle(i => i.Code == "SM_ACTUAL_CASH_UNAVAILABLE");
        await holdings.Received(1).GetHoldingsAsync(Account, new DateOnly(year - 1, 12, 31),
            AsOf(year, 1), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("rate-change")]
    [InlineData("earning-gap")]
    [InlineData("known-late")]
    public async Task JanuaryCoupon_CannotUseTheMonthEndRateForUnverifiedPriorAccrual(string scenario)
    {
        var (result, holdings) = await Preview(2027, scenario: scenario);
        result.ExpectedEvents.Should().NotContain(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest);
        result.Issues.Should().ContainSingle(i => i.Code == "SM_COUPON_SCHEDULE_UNAVAILABLE");
        result.AccrualCalculations.Should().ContainSingle("the January accrual itself has continuous terms");
        await holdings.DidNotReceiveWithAnyArgs().GetHoldingsAsync(default, default);
    }

    [Fact]
    public async Task JanuaryCoupon_RetainsEconomicallyEquivalentVersionsAcrossTheAccrual()
    {
        var (result, _) = await Preview(2027, scenario: "name-only");
        var payment = result.ExpectedEvents.Should().ContainSingle(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest).Subject;
        payment.IncomeAmount.Should().Be(5_000m);
        payment.EvidenceLinks.Should().Contain($"security-master:{Id:D}:v8").And.Contain($"security-master:{Id:D}:v9");
    }

    [Fact]
    public async Task December_ExcludesJanuaryFirstCoupon_WithoutRequestingHoldings()
    {
        var (result, holdings) = await Preview(2026, month: 12);
        result.AccrualCalculations.Should().ContainSingle();
        result.ExpectedEvents.Should().NotContain(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest);
        result.Issues.Should().NotContain(i => i.Code.StartsWith("SM_COUPON") || i.Code == "SM_ACTUAL_CASH_UNAVAILABLE");
        await holdings.DidNotReceiveWithAnyArgs().GetHoldingsAsync(default, default);
    }

    [Theory]
    [InlineData("no-position")]
    [InlineData("short")]
    [InlineData("currency")]
    [InlineData("different-face")]
    [InlineData("different-date")]
    [InlineData("wrong-batch")]
    [InlineData("missing-hash")]
    [InlineData("no-holdings")]
    public async Task UnverifiedEntitlement_LeavesAccrualAndRefusesExpectedCash(string scenario)
    {
        var (result, _) = await Preview(2027, scenario: scenario);
        result.AccrualCalculations.Should().ContainSingle();
        result.ExpectedEvents.Should().NotContain(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest);
        result.Issues.Should().ContainSingle(i => i.Code == "SM_COUPON_ENTITLEMENT_UNVERIFIED");
        result.Issues.Should().NotContain(i => i.Code == "ACCRUAL_ACTUAL_EVENT_MISSING");
    }

    [Theory]
    [InlineData("version")]
    [InlineData("no-workflow")]
    [InlineData("no-history")]
    [InlineData("detached")]
    public async Task MissingOrInconsistentSchedule_NeverInfersCashFromFrequency(string scenario)
    {
        var (result, _) = await Preview(2027, scenario: scenario);
        result.ExpectedEvents.Should().NotContain(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest);
        result.Issues.Should().ContainSingle(i => i.Code == "SM_COUPON_SCHEDULE_UNAVAILABLE");
    }

    [Fact]
    public async Task DuplicateAccountFormats_DoNotClaimTheSameNativeHoldingTwice()
    {
        var (result, holdings) = await Preview(2027, scenario: "duplicate-account");
        result.ExpectedEvents.Should().BeEmpty();
        result.Issues.Should().ContainSingle(i => i.Code == "SM_RECON_POSITION_QUANTITY_UNAVAILABLE");
        await holdings.DidNotReceiveWithAnyArgs().GetHoldingsAsync(default, default);
    }

    [Fact]
    public async Task CouponMatchedAtMaturity_DoesNotValidateUnrelatedPrincipal()
    {
        var (result, _) = await Preview(2028, scenario: "redemption");
        result.Issues.Should().ContainSingle(i => i.Code == "SM_PRINCIPAL_CASH_UNVERIFIED");
        result.Issues.Should().NotContain(i => i.Code == "ACCRUAL_ACTUAL_EVENT_MISSING");
    }

    [Fact]
    public async Task CouponEvidence_IsIndependentOfCalendarCulture()
    {
        var (first, _) = await Preview(2027);
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH");
            var (second, _) = await Preview(2027);
            static ExpectedAccountingEventDto Coupon(SecurityMasterAccountingEventResult result)
                => result.ExpectedEvents.Single(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest);
            second.ExpectedEvents.Should().Contain(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest,
                string.Join(", ", second.Issues.Select(i => i.Reason)));
            Coupon(second).EvidenceLinks.Should().Equal(Coupon(first).EvidenceLinks);
            Coupon(second).EventId.Should().Be(Coupon(first).EventId);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    private static DateTimeOffset AsOf(int year, int month) => new(year, month, 20, 0, 0, 0, TimeSpan.Zero);

    private static async Task<(SecurityMasterAccountingEventResult, IAccountBondHoldingsSource)> Preview(
        int year, int month = 1, string scenario = "")
    {
        var asOf = AsOf(year, month);
        var summary = new StrategyRunSummary("run", "synthetic", "Synthetic", default, default, default,
            Issued, asOf, null, null, "synthetic", null, null, null, null, 0, asOf);
        var portfolio = new PortfolioSummary("synthetic", "run", asOf, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [])
        {
            AccountingPositions = [new StrategyPositionAccountingEvidence("SYNTH", Account.ToString("D"), Id, false,
                Face, Face, nameof(SecurityLotUnitKind.FaceValue), 1m, "USD")
            {
                // These coupon entitlement scenarios hold the full position from issue.
                FaceChanges = [new(DateOnly.FromDateTime(Issued.UtcDateTime), Face)]
            }]
        };
        if (scenario == "duplicate-account")
        {
            var original = portfolio.AccountingPositions.Single();
            portfolio = portfolio with { AccountingPositions = [original, original with { FinancialAccountId = Account.ToString("N") }] };
        }
        var detail = new StrategyRunDetail(summary, new Dictionary<string, string>(), portfolio, null);
        var flat = JsonSerializer.SerializeToElement(new
        {
            assetClassTermsVersion = 5,
            issueDate = "2026-01-01",
            maturity = "2028-01-01",
            couponType = "Fixed",
            couponRate = 5m,
            dayCount = "30/360",
            par = 100m,
            paymentFrequency = "Annual",
            isCallable = false,
            bondWorkflow = new { exCouponBusinessDays = scenario == "detached" ? 10 : 0 },
            scheduleConventions = new
            {
                accrualAdjusted = false,
                couponRateUnit = "Percent",
                couponCashBasis = "Level",
                paymentCalendars = new[] { "WEEKENDS" },
                businessDayConvention = "Unadjusted"
            }
        });
        var economic = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 2,
            termsFormat = "economic",
            maturity = new { issueDate = "2026-01-01", maturityDate = "2028-01-01" },
            coupon = new { couponType = "Fixed", couponRate = 5m, paymentFrequency = "Annual", dayCount = "30/360" }
        });
        var common = JsonSerializer.SerializeToElement(new { accountingClassification = "HeldToMaturity" });
        var empty = JsonSerializer.SerializeToElement(new { });
        var definition = new SecurityEconomicDefinitionRecord(Id, "Bond", null, "Bond", "Bond", null, null,
            SecurityStatusDto.Active, "Synthetic", "USD", empty, common, economic, empty, 9, Issued, null, [], "Bond", flat);
        var bond = new SecurityDetailDto(Id, "Bond", SecurityStatusDto.Active, "Synthetic", "USD",
            common, flat, [], [], scenario == "version" ? 8 : 9, Issued, null);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetEconomicDefinitionByIdAsync(Id, Arg.Any<CancellationToken>()).Returns(definition);
        query.GetRecordedByIdAsOfAsync(Id, asOf, Arg.Any<CancellationToken>()).Returns(bond);
        var reader = Substitute.For<ISecurityTermsValidTimeReader>();
        var segment = new SecurityTermsValidTimeSegment(Id, 9, Issued, Issued, null, definition);
        IReadOnlyList<SecurityTermsValidTimeSegment> timeline = [segment];
        if (scenario is "rate-change" or "earning-gap" or "name-only" or "known-late")
        {
            var boundary = Issued.AddMonths(9);
            var prior = definition with { Version = 8, DisplayName = "Prior name" };
            if (scenario == "rate-change")
            {
                var earlier = System.Text.Json.Nodes.JsonNode.Parse(economic.GetRawText())!;
                earlier["coupon"]!["couponRate"] = 4m;
                prior = prior with { EconomicTerms = JsonSerializer.SerializeToElement(earlier) };
            }
            segment = segment with { ValidFrom = boundary, RecordedAt = scenario == "known-late" ? asOf.AddDays(1) : boundary };
            timeline = [new(Id, 8, Issued, Issued, scenario == "earning-gap" ? boundary.AddDays(-1) : boundary, prior), segment];
        }
        reader.GetTimelineAsync(Id, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(timeline);
        reader.GetValidAtAsync(Id, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(segment);
        var workflow = new BondWorkflowService(query, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]));

        var holdings = Substitute.For<IAccountBondHoldingsSource>();
        var settlement = new DateOnly(year - 1, 12, 31);
        var face = scenario == "different-face" ? Face / 2m : Face;
        var line = new CustodianPositionLineDto(Guid.NewGuid(), scenario == "wrong-batch" ? Guid.NewGuid() : Batch,
            Account, settlement, "SYNTH", "Ticker", face, face, scenario == "currency" ? "EUR" : "USD",
            null, "Bond", scenario == "short", SecurityId: Id,
            Bond: new(face, face, 1m, 1m, BondHoldingQuoteBasis.PercentOfCurrentFace, 100m, false, 0m));
        var snapshot = new AccountBondHoldingsSnapshotDto(Account, scenario == "different-date" ? settlement.AddDays(-1) : settlement,
            Batch, scenario == "missing-hash" ? "" : "source-hash", "statement", scenario == "no-position" ? [] : [line]);
        holdings.GetHoldingsAsync(Account, settlement, asOf, Arg.Any<CancellationToken>()).Returns(snapshot);
        var adapter = new SecurityMasterAccountingEventSourceAdapter(query,
            validTime: scenario == "no-history" ? null : reader,
            bondWorkflow: scenario == "no-workflow" ? null : workflow,
            holdings: scenario == "no-holdings" ? null : holdings);
        var request = await adapter.BuildRequestAsync(detail, new ReconciliationRunRequest("run"));
        if (scenario == "redemption")
        {
            var date = new DateOnly(year, 1, 1);
            request = request! with
            {
                ActualActivity = [
                    new("broker", "coupon", Account.ToString("D"), Id, "SYNTH", 5000m, 0m, 5000m, date, "Income"),
                    new("broker", "redemption", Account.ToString("D"), Id, "SYNTH", 90000m, 90000m, 0m, date, "Principal")]
            };
        }
        return (new SecurityMasterAccountingEventService().Generate(request!), holdings);
    }
}
