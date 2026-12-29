using Meridian.Contracts.FixedIncome;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Application;

/// <summary>Structured credit is calculated from the record's own conventions or not at all.</summary>
public sealed partial class SecurityMasterFactorAccrualProjectionTests
{
    [Fact]
    public async Task AMonthlyThirty360PoolAtFactorEighty_AccruesFourThousandAMonth()
    {
        var projection = await ProjectAsync(MonthlyPool());

        projection.BlockedReason.Should().BeNull();
        projection.Schedule.Where(row => row.InterestAmount > 0m).Should().HaveCount(12)
            .And.OnlyContain(row => row.InterestAmount == 4_000m);
        projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(800_000m);
    }

    [Fact]
    public async Task AFactorFallMidMonth_AccruesEachBalanceForItsOwnDays()
    {
        var terms = MonthlyPool();
        terms["factorScheduleEntries"] = new[]
        {
            new { asOfDate = "2026-01-01", factor = .8m },
            new { asOfDate = "2026-01-16", factor = .6m }
        };

        var projection = await ProjectAsync(terms);

        projection.BlockedReason.Should().BeNull();
        var january = projection.Schedule.First(row => row.InterestAmount > 0m);
        january.InterestAmount.Should().Be(3_500m, "800,000 for 15 days and 600,000 for 15 days at 6% on 30/360");
        january.InterestSegments!.Select(segment => segment.ReferencePrincipal).Should().Equal(800_000m, 600_000m);
    }

    [Theory]
    [InlineData("dayCount", "dayCount is missing")]
    [InlineData("paymentFrequency", "paymentFrequency is missing")]
    [InlineData("issueDate", "issueDate is missing")]
    public async Task AMissingConvention_IsRefusedByName_NeverAssumed(string key, string reason)
    {
        var terms = MonthlyPool();
        terms.Remove(key);

        var projection = await ProjectAsync(terms);

        projection.Schedule.Should().BeEmpty();
        projection.Blocker!.Code.Should().Be(SecurityStructuredCreditSupport.ConventionsMissingCode);
        projection.BlockedReason.Should().Contain(reason);
    }

    [Theory]
    [InlineData("paymentFrequency", "AtMaturity")]
    [InlineData("dayCount", "Actual/Actual ICMA")]
    [InlineData("dayCount", "BUS/252")]
    public async Task AConventionTheCalculationWouldReplace_IsRefused(string key, string value)
    {
        var terms = MonthlyPool();
        terms[key] = value;

        var projection = await ProjectAsync(terms);

        projection.Schedule.Should().BeEmpty();
        projection.BlockedReason.Should().Contain(value);
    }

    [Theory]
    [InlineData("InterestOnly", "A-1")]
    [InlineData(null, "A-IO")]
    public async Task AnInterestOnlyStrip_ReceivesTheCouponOnTheNotional_AndNoPrincipal(string? kind, string tranche)
    {
        var projection = await ProjectAsync(Strip(kind, tranche, coupon: 6m));

        projection.BlockedReason.Should().BeNull();
        projection.StripKind.Should().Be(StructuredCreditStripKind.InterestOnly);
        projection.Schedule.Should().HaveCount(12)
            .And.OnlyContain(row => row.InterestAmount == 4_000m && row.PrincipalAmount == 0m);
        StructuredCashFlowLedgerGate.EvaluateBlockReason(projection).Should().Be(SecurityStructuredCreditSupport.StripReason);
    }

    [Fact]
    public async Task AnInterestOnlyStrip_LosesInterestWhenTheNotionalFalls()
    {
        var terms = Strip("InterestOnly", "A-1", coupon: 6m);
        terms["factorScheduleEntries"] = new[]
        {
            new { asOfDate = "2026-01-01", factor = .8m },
            new { asOfDate = "2026-01-16", factor = .6m }
        };

        var projection = await ProjectAsync(terms);

        projection.Schedule.Select(row => row.InterestAmount).Take(2).Should().Equal(3_500m, 3_000m);
        projection.Schedule.Should().OnlyContain(row => row.PrincipalAmount == 0m);
    }

    [Theory]
    [InlineData("PrincipalOnly", "A-1", StructuredCashFlowScenario.Base)]
    [InlineData(null, "PO", StructuredCashFlowScenario.Up100)]
    public async Task APrincipalOnlyStrip_ReceivesThePrincipal_AndNoInterestInAnyScenario(
        string? kind, string tranche, StructuredCashFlowScenario scenario)
    {
        var projection = await ProjectAsync(Strip(kind, tranche, coupon: null), scenario: scenario);

        projection.BlockedReason.Should().BeNull();
        projection.Scenario.Should().Be(scenario);
        projection.StripKind.Should().Be(StructuredCreditStripKind.PrincipalOnly);
        var payment = projection.Schedule.Should().ContainSingle().Subject;
        payment.PrincipalAmount.Should().Be(800_000m);
        payment.InterestAmount.Should().Be(0m);
    }

    [Theory]
    [InlineData("InverseInterestOnly", "A-1", 6, "rate formula")]
    [InlineData("InterestOnly", "A-1", null, "positive coupon rate")]
    [InlineData("PrincipalOnly", "A-1", 6, "states a coupon rate")]
    [InlineData(null, "IO/PO", 6, "does not say")]
    public async Task AStripTheRecordCannotSupport_IsRefusedWithTheReason(string? kind, string tranche, int? coupon, string reason)
    {
        var projection = await ProjectAsync(Strip(kind, tranche, coupon));

        projection.Schedule.Should().BeEmpty();
        projection.Blocker!.Code.Should().Be(SecurityStructuredCreditSupport.StripUnsupportedCode);
        projection.BlockedReason.Should().Contain(reason);
    }

    [Theory]
    [InlineData("InterestOnly", 6)]
    [InlineData("PrincipalOnly", null)]
    public async Task AStripReceipt_ReplaysTheStripAndNotThePool(string kind, int? coupon)
    {
        var security = Security(Strip(kind, "A-1", coupon));
        SecurityCashFlowCalculationReceipt? retained = null;
        var receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
        receipts.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => retained);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowSourceDto(security.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), false, null, null));
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        var service = new SecurityMasterCashFlowService(store, [], query,
            NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts);

        retained = await service.CaptureProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base,
            new BondCalculationContext(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var replayed = await service.ReplayProjectionAsync(retained!.ContentSha256);

        replayed!.BlockedReason.Should().BeNull();
        replayed.Schedule.Should().NotBeEmpty()
            .And.BeEquivalentTo(retained.Projection.Schedule, options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData("A-1")]
    [InlineData("PORTFOLIO-1")]
    [InlineData("RATIO A")]
    public async Task AnOrdinaryTranche_IsNotMistakenForAStrip(string tranche)
    {
        var terms = MonthlyPool();
        terms["tranche"] = tranche;

        (await ProjectAsync(terms)).BlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task ARetainedReceiptWithoutConventions_StillReplaysWhatItCaptured()
    {
        // Before the refusal a record without a day count was walked on actual/365. Capture that
        // arithmetic from a record that states it, then retain it against the record that did not.
        var terms = MonthlyPool();
        terms.Remove("dayCount");
        var security = Security(terms);
        SecurityCashFlowCalculationReceipt? retained = null;
        var receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
        receipts.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => retained);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        var source = new SecurityCashFlowSourceDto(security.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), false, null, null);
        store.GetSourceAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(source);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        var service = new SecurityMasterCashFlowService(store, [], query,
            NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts);
        var context = new BondCalculationContext(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var live = await service.CaptureProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base, context);
        live!.Projection.Blocker!.Code.Should().Be(SecurityStructuredCreditSupport.ConventionsMissingCode);

        var stated = MonthlyPool();
        stated["dayCount"] = "Actual/365";
        query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(Security(stated));
        var walked = await service.CaptureProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base, context);
        retained = live with { Projection = walked!.Projection with { TermsUsed = live.Projection.TermsUsed } };
        retained = retained with { ContentSha256 = SecurityMasterCashFlowService.ReceiptHash(retained) };
        var replayed = await service.ReplayProjectionAsync(retained.ContentSha256);

        replayed!.BlockedReason.Should().BeNull();
        replayed.Schedule.Should().BeEquivalentTo(retained.Projection.Schedule, options => options.WithStrictOrdering());
        replayed.Schedule.First(row => row.InterestAmount > 0m).InterestAmount.Should().NotBe(4_000m,
            "the retained calculation keeps the actual/365 it was made with");
    }

    private static Dictionary<string, object?> Strip(string? kind, string tranche, decimal? coupon)
    {
        var terms = MonthlyPool();
        terms["structuredCreditKind"] = kind;
        terms["tranche"] = tranche;
        if (coupon is null)
            terms.Remove("fixedCouponRate");
        else
            terms["fixedCouponRate"] = coupon;
        return terms;
    }

    private static Dictionary<string, object?> MonthlyPool() => new()
    {
        ["termsFormat"] = "flat",
        ["assetClassTermsVersion"] = 7,
        ["issueDate"] = "2026-01-01",
        ["maturity"] = "2027-01-01",
        ["originalFace"] = 1_000_000m,
        ["fixedCouponRate"] = 6m,
        ["rateUnit"] = "Percent",
        ["paymentFrequency"] = "Monthly",
        ["dayCount"] = "30/360",
        ["tranche"] = "A-1",
        ["currentFactor"] = .8m,
        ["factorDate"] = "2026-01-01"
    };
}
