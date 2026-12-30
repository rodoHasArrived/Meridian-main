using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SecurityMasterQueryContract = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.Application;

public sealed partial class SecurityMasterCashFlowServiceTests
{
    [Fact]
    public async Task GetProjectionAsync_CalculatedBullet_ShouldGenerateCouponAndMaturityScheduleFromRetainedTerms()
    {
        var securityId = Guid.Parse("11111111-aaaa-aaaa-aaaa-111111111111");
        var asOf = WholePeriodIssueDate();
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360"
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.SourceKind.Should().Be(StructuredCashFlowSourceKind.CalculatedBullet);
        projection.Schedule.Should().HaveCount(2);
        projection.Schedule.Should().Contain(static row => row.InterestAmount == 3m && row.PrincipalAmount == 0m);
        projection.Schedule.Last().Should().Match<StructuredCashFlowScheduleEntry>(row =>
            row.InterestAmount == 3m &&
            row.PrincipalAmount == 100m &&
            row.Factor == 0m);
    }

    [Fact]
    public async Task GetProjectionAsync_FutureDatedScalarFactor_DoesNotReduceTodaysBalance()
    {
        // A scalar currentFactor dated NEXT MONTH does not describe today's balance: applying it
        // would understate today's outstanding — and every projected interest row and the
        // maturity principal — by the factor's paydown. Until the factor's date arrives, the
        // unfactored balance (or the latest eligible schedule point) governs.
        var securityId = Guid.Parse("33333333-cccc-cccc-cccc-333333333333");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360",
                    currentFactor = 0.8m,
                    factorDate = asOf.AddMonths(1)
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Last().PrincipalAmount.Should().Be(100m,
            "a factor dated after the projection as-of must not reduce today's outstanding");
    }

    [Fact]
    public async Task GetProjectionAsync_AssertedEmptyScheduleOnSinker_PaysPrincipalAtMaturity()
    {
        // principalSchedule: [] is an ASSERTED contractual bullet structure, not absence: a bullet
        // record misassigned CalculatedSinker must not synthesize equal instalments its own
        // schedule contradicts — principal pays at maturity, and projected interest accrues on
        // the full balance until then.
        var securityId = Guid.Parse("44444444-dddd-dddd-dddd-444444444444");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedSinker,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360",
                    principalSchedule = Array.Empty<object>()
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Should().HaveCount(2);
        projection.Schedule[0].PrincipalAmount.Should().Be(0m,
            "the asserted-empty schedule contractually pays no interim principal");
        projection.Schedule.Last().PrincipalAmount.Should().Be(100m,
            "the asserted bullet structure pays all principal at maturity");
    }

    [Fact]
    public async Task GetProjectionAsync_AssertedEmptyScheduleWithoutFace_PaysPrincipalAtMaturity()
    {
        // DirectLoan-style records REQUIRE a principal schedule but expose no par/face: an
        // asserted principalSchedule: [] on such a record is still a contractual bullet claim, so
        // schedule presence must not be gated on a resolvable principal basis — only NONEMPTY
        // contractual amounts need one. A CalculatedSinker assignment must not synthesize interim
        // instalments the empty schedule contradicts.
        var securityId = Guid.Parse("55555555-eeee-eeee-eeee-555555555555");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedSinker,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360",
                    principalSchedule = Array.Empty<object>()
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Should().HaveCount(2);
        projection.Schedule[0].PrincipalAmount.Should().Be(0m,
            "the asserted-empty schedule contractually pays no interim principal even without a face amount");
        projection.Schedule.Last().PrincipalAmount.Should().BeGreaterThan(0m,
            "the bullet structure pays the outstanding balance at maturity");
    }

    [Fact]
    public async Task GetProjectionAsync_CalculatedSinker_ShouldAmortizePrincipalAcrossScheduleDates()
    {
        var securityId = Guid.Parse("22222222-bbbb-bbbb-bbbb-222222222222");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedSinker,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    originalFace = 120m,
                    interestRate = 0.12m,
                    paymentFrequency = "Quarterly",
                    dayCountConvention = "ACT/360"
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Down100);

        projection.Should().NotBeNull();
        projection!.SourceKind.Should().Be(StructuredCashFlowSourceKind.CalculatedSinker);
        projection.Schedule.Should().HaveCount(4);
        projection.Schedule.Select(static row => row.PrincipalAmount).Should().OnlyContain(static amount => amount > 0m);
        projection.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(120m);
        projection.Schedule.Last().Factor.Should().Be(0m);
        projection.Schedule.First().InterestAmount.Should().BeGreaterThan(0m);
    }

    [Theory]
    [InlineData(StructuredCashFlowSourceKind.CalculatedBullet)]
    [InlineData(StructuredCashFlowSourceKind.CalculatedSinker)]
    public async Task GetProjectionAsync_ContractualPrincipalSchedule_ShouldOverrideSyntheticPrincipal(
        StructuredCashFlowSourceKind sourceKind)
    {
        var securityId = Guid.NewGuid();
        var nextMonth = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddMonths(1);
        var issueDate = new DateOnly(nextMonth.Year, nextMonth.Month, 1);
        var firstPrincipalDate = issueDate.AddMonths(3);
        var firstCouponDate = issueDate.AddMonths(6);
        var secondPrincipalDate = issueDate.AddMonths(9);
        var maturity = issueDate.AddYears(1);
        var service = BuildService(
            StoreWith(securityId, sourceKind),
            DepositQueryWith(securityId, JsonSerializer.SerializeToElement(new
            {
                issueDate,
                maturityDate = maturity,
                par = 100m,
                interestRate = 0.06m,
                paymentFrequency = "SemiAnnual",
                dayCountConvention = "30/360",
                principalSchedule = new object[]
                {
                    new { paymentDate = secondPrincipalDate, amount = 20m },
                    new { paymentDate = firstPrincipalDate, amount = 30m }
                }
            })));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule
            .Select(static row => DateOnly.FromDateTime(row.PeriodDate.UtcDateTime.Date))
            .Should().Equal(firstPrincipalDate, firstCouponDate, secondPrincipalDate, maturity);
        projection.Schedule.Select(static row => row.PrincipalAmount)
            .Should().Equal(30m, 0m, 20m, 50m);
        projection.Schedule.Select(static row => row.InterestAmount)
            .Should().Equal(new[] { 0m, 2.55m, 0m, 1.8m },
                "interest accrues on each balance segment and is paid only on coupon dates");
        projection.Schedule.Last().Factor.Should().Be(0m);
        projection.TermsUsed!.PrincipalSchedule.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetProjectionAsync_PrincipalScheduleWithoutPrincipalBasis_IsNotTreatedAsContractual()
    {
        // DirectLoan-shaped terms: a contractual schedule but no par/face/notional. The 100-unit
        // fallback basis would cap a real 1,000,000 instalment at 100 and feed that distortion to
        // the ledger bridge, so without a resolvable basis the schedule is not treated as
        // contractual and the record keeps the calculated bullet walk.
        var securityId = Guid.NewGuid();
        var nextMonth = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddMonths(1);
        var issueDate = new DateOnly(nextMonth.Year, nextMonth.Month, 1);
        var instalmentDate = issueDate.AddMonths(6);
        var maturity = issueDate.AddYears(1);
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            DepositQueryWith(securityId, JsonSerializer.SerializeToElement(new
            {
                issueDate,
                maturityDate = maturity,
                interestRate = 0.06m,
                paymentFrequency = "SemiAnnual",
                dayCountConvention = "30/360",
                principalSchedule = new object[]
                {
                    new { paymentDate = instalmentDate, amount = 1_000_000m }
                }
            })));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(100m,
            "without a resolvable principal basis the record projects as a calculated bullet at the fallback basis");
        projection.Schedule.Should().NotContain(row => row.PrincipalAmount == 1_000_000m,
            "the schedule must not project instalments it has no basis to cap correctly");
    }

    [Fact]
    public async Task GetProjectionAsync_PrincipalPaymentAfterFactorAsOf_ReducesTheOpeningBalance()
    {
        // A DATED factor reflects principal events only up to its own as-of date. Here the factor
        // (0.8, as of five months ago) predates a completed contractual payment of 10 (four months
        // ago): today's opening balance is 100 x 0.8 - 10 = 70, not 80 — treating the stale factor
        // as current overstates later interest, maturity principal, and ledger postings.
        var securityId = Guid.Parse("55555555-eeee-eeee-eeee-555555555555");
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var issueDate = new DateOnly(today.Year, today.Month, 1).AddMonths(-6);
        var factorDate = issueDate.AddMonths(1);
        var completedPaymentDate = issueDate.AddMonths(2);
        var maturity = issueDate.AddMonths(24);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate,
                    maturityDate = maturity,
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360",
                    factorScheduleEntries = new object[]
                    {
                        new { asOfDate = factorDate, factor = 0.8m }
                    },
                    principalSchedule = new object[]
                    {
                        new { paymentDate = completedPaymentDate, amount = 10m }
                    }
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(70m,
            "the completed contractual payment dated after the factor's as-of must reduce the opening balance");
    }

    [Fact]
    public async Task GetProjectionAsync_PrincipalPaymentAfterScalarFactorDate_ReducesTheOpeningBalance()
    {
        // Same dated-factor rule for a SCALAR currentFactor with a retained factorDate: the 0.8
        // factor is evidence through its own date only, so the completed payment of 10 dated after
        // it still reduces today's opening balance (100 x 0.8 - 10 = 70). Only a genuinely undated
        // scalar is assumed current.
        var securityId = Guid.Parse("66666666-eeee-eeee-eeee-666666666666");
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var issueDate = new DateOnly(today.Year, today.Month, 1).AddMonths(-6);
        var factorDate = issueDate.AddMonths(1);
        var completedPaymentDate = issueDate.AddMonths(2);
        var maturity = issueDate.AddMonths(24);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate,
                    maturityDate = maturity,
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360",
                    currentFactor = 0.8m,
                    factorDate,
                    principalSchedule = new object[]
                    {
                        new { paymentDate = completedPaymentDate, amount = 10m }
                    }
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(70m,
            "the completed contractual payment dated after the scalar factor's retained date must reduce the opening balance");
    }

    [Fact]
    public async Task GetProjectionAsync_ProfileNestedScalarFactorDate_ReducesTheOpeningBalance()
    {
        // A profile-backed record persists its governed scalar terms beneath profileFields, where
        // the term resolver reads the factor and schedule from. The factor-date lookup must walk
        // the SAME nested-first sources: probing only the envelope root would miss the retained
        // date, treat the dated 0.8 factor as current, and skip the completed-payment deduction.
        var securityId = Guid.Parse("77777777-eeee-eeee-eeee-777777777777");
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var issueDate = new DateOnly(today.Year, today.Month, 1).AddMonths(-6);
        var factorDate = issueDate.AddMonths(1);
        var completedPaymentDate = issueDate.AddMonths(2);
        var maturity = issueDate.AddMonths(24);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    customProfileId = "structured-credit-io-po",
                    profileVersion = 1,
                    profileFields = new
                    {
                        issueDate,
                        maturityDate = maturity,
                        par = 100m,
                        interestRate = 0.06m,
                        paymentFrequency = "SemiAnnual",
                        dayCountConvention = "30/360",
                        currentFactor = 0.8m,
                        factorDate,
                        principalSchedule = new object[]
                        {
                            new { paymentDate = completedPaymentDate, amount = 10m }
                        }
                    }
                })));
        var service = new SecurityMasterCashFlowService(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(70m,
            "the profile-nested factor date is dated evidence exactly as a root-level one is");
    }

    [Fact]
    public async Task GetProjectionAsync_MonthEndIssueDate_ShouldAnchorScheduleWithoutStubPeriod()
    {
        // Regression: payment dates used to compound AddMonths from the previous payment date.
        // AddMonths clamps a month-end anchor into shorter months (31 Jan plus three months is
        // 30 Apr), and compounding that clamp walked the schedule earlier every period until the
        // final coupon landed one day before maturity and emitted a spurious one-day stub, so a
        // one-year quarterly bond produced five payments instead of four.
        //
        // The issue date is pinned to the end of the current month so this exercises the clamping
        // path on every calendar day rather than only when the suite happens to run on a month end.
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var issueDate = new DateOnly(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
        var maturityDate = issueDate.AddMonths(12);
        var securityId = Guid.Parse("44444444-dddd-dddd-dddd-444444444444");
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate,
                    maturityDate,
                    par = 100m,
                    interestRate = 0.04m,
                    paymentFrequency = "Quarterly",
                    dayCountConvention = "30/360"
                })));
        var service = BuildService(store, query);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Should().HaveCount(4);
        projection.Schedule
            .Select(static row => DateOnly.FromDateTime(row.PeriodDate.UtcDateTime.Date))
            .Should().Equal(
                issueDate.AddMonths(3),
                issueDate.AddMonths(6),
                issueDate.AddMonths(9),
                maturityDate);
        // Principal is repaid once, at maturity, with no trailing stub period.
        projection.Schedule.Should().ContainSingle(static row => row.PrincipalAmount > 0m);
        projection.Schedule.Last().PrincipalAmount.Should().Be(100m);
        projection.Schedule.Last().Factor.Should().Be(0m);
        // Every accrual period is a whole quarter, so no coupon collapses to a stub. A quarter of a
        // 4% coupon on par 100 is ~1.00 (day-count fractions vary slightly with month length, so
        // this is a floor rather than an equality); the one-day stub the old schedule produced
        // accrued about 0.01.
        projection.Schedule.Should().OnlyContain(static row => row.InterestAmount > 0.9m);
    }

    [Fact]
    public async Task GetProjectionAsync_MidPeriod_ShouldAccrueThroughCompletedPrincipalWithoutReemittingIt()
    {
        var securityId = Guid.NewGuid();
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var issueMonth = asOf.AddMonths(-4);
        var issueDate = new DateOnly(issueMonth.Year, issueMonth.Month, 1);
        var completedPrincipalDate = issueDate.AddMonths(3);
        var firstCouponDate = issueDate.AddMonths(6);
        var maturity = issueDate.AddYears(1);
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedSinker),
            DepositQueryWith(securityId, JsonSerializer.SerializeToElement(new
            {
                issueDate,
                maturityDate = maturity,
                par = 100m,
                interestRate = 0.06m,
                paymentFrequency = "SemiAnnual",
                dayCountConvention = "30/360",
                principalSchedule = new object[]
                {
                    new { paymentDate = completedPrincipalDate, amount = 30m }
                }
            })));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Schedule.Should().NotContain(row =>
            DateOnly.FromDateTime(row.PeriodDate.UtcDateTime.Date) == completedPrincipalDate);
        projection.Schedule.First().Should().Match<StructuredCashFlowScheduleEntry>(row =>
            DateOnly.FromDateTime(row.PeriodDate.UtcDateTime.Date) == firstCouponDate
            && row.PrincipalAmount == 0m
            && row.InterestAmount == 2.55m);
        projection.Schedule.Last().PrincipalAmount.Should().Be(70m);
    }

    [Fact]
    public async Task GetProjectionAsync_StaleSource_ShouldFlagStalenessButStillReturnForDisplay()
    {
        var securityId = Guid.Parse("33333333-cccc-cccc-cccc-333333333333");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow.AddDays(-30),
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360"
                })));
        var service = BuildService(store, query);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Staleness.Should().Be(StructuredCashFlowStaleness.Stale);
        projection.SourceLastUpdatedUtc.Should().NotBeNull();
        // Stale projections are still returned so the UI can render a flagged view.
        projection.Schedule.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetProjectionAsync_WithTypedFactorSchedule_ShouldExposeScheduleAndSeedOutstanding()
    {
        var securityId = Guid.Parse("44444444-dddd-dddd-dddd-444444444444");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedSinker,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    originalFace = 120m,
                    interestRate = 0.12m,
                    paymentFrequency = "Quarterly",
                    dayCountConvention = "ACT/360",
                    factorSchedule = new[]
                    {
                        new { asOfDate = new DateOnly(2020, 1, 1), factor = 0.5m }
                    }
                })));
        var service = BuildService(store, query);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.FactorSchedule.Should().NotBeNull();
        projection.FactorSchedule!.Should().ContainSingle(entry => entry.Factor == 0.5m);
        // Outstanding seeded from the 0.5 factor: 120 * 0.5 = 60 amortized across the sinker schedule.
        projection.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(60m);
    }

    [Fact]
    public async Task FreshBaseProjection_ExposesTheExpectedCouponEconomics()
    {
        var securityId = Guid.Parse("55555555-eeee-eeee-eeee-555555555555");
        var asOf = WholePeriodIssueDate();
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow,
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360"
                })));
        var service = BuildService(store, query);

        var result = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        result.Should().NotBeNull();
        StructuredCashFlowLedgerGate.IsPostable(result!).Should().BeTrue();
        result!.Schedule.Should().HaveCount(2);
        result.Schedule.Should().OnlyContain(period => period.InterestAmount == 3m);
    }

    [Fact]
    public async Task StaleSource_BlocksAtTheSharedPostingGate()
    {
        var securityId = Guid.Parse("66666666-ffff-ffff-ffff-666666666666");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(
                securityId,
                StructuredCashFlowSourceKind.CalculatedBullet,
                DateTimeOffset.UtcNow.AddDays(-30),
                false,
                null,
                null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(DepositSecurity(
                securityId,
                JsonSerializer.SerializeToElement(new
                {
                    issueDate = asOf,
                    maturityDate = asOf.AddYears(1),
                    par = 100m,
                    interestRate = 0.06m,
                    paymentFrequency = "SemiAnnual",
                    dayCountConvention = "30/360"
                })));
        var service = BuildService(store, query);

        var result = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        result.Should().NotBeNull();
        StructuredCashFlowLedgerGate.EvaluateBlockReason(result!).Should().Contain("stale");
    }

    [Fact]
    public async Task GetProjectionAsync_SwapLegsWithDirections_IsBlockedUntilPerLegRateUnitsAreDeclarable()
    {
        // D3 (decided 2026-11-05): undeclared non-zero rates block. These legs sit on a Bond row, whose
        // only unit declaration (a scheduleConventions block) is refused beside legs
        // (LegConventionsNotFollowed), so the case is blocked until per-leg units are declarable.
        // Pinned before D3: receive fixed 20 and pay float 16.25 per half year, net 3.75, no principal.
        var securityId = Guid.Parse("66666666-ffff-ffff-ffff-666666666666");
        var asOf = WholePeriodIssueDate();
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            QueryWith(securityId, JsonSerializer.SerializeToElement(new
            {
                issueDate = asOf,
                maturityDate = asOf.AddYears(1),
                paymentFrequency = "SemiAnnual",
                dayCountConvention = "30/360",
                legs = new object[]
                {
                    new { legType = "Fixed", direction = "Receive", fixedRate = 0.04m, notional = 1000m },
                    new { legType = "Float", direction = "Pay", index = "SOFR", currentIndexRate = 0.03m, spreadBps = 25m, notional = 1000m }
                }
            })));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.TermsUsed!.HasLegs.Should().BeTrue();
        ShouldBeBlockedOnAnUndeclaredLegRate(projection, "fixedRate = 0.04");
    }

    [Fact]
    public async Task GetProjectionAsync_SingleFloatingLeg_IsBlockedUntilPerLegRateUnitsAreDeclarable()
    {
        // D3 (decided 2026-11-05): undeclared non-zero rates block. These legs sit on a Bond row, whose
        // only unit declaration (a scheduleConventions block) is refused beside legs
        // (LegConventionsNotFollowed), so the case is blocked until per-leg units are declarable.
        // Pinned before D3: four quarters of 7.5 and the 500 principal returned at maturity.
        var securityId = Guid.Parse("77777777-aaaa-bbbb-cccc-777777777777");
        var asOf = WholePeriodIssueDate();
        var terms = JsonSerializer.SerializeToElement(new
        {
            issueDate = asOf,
            maturityDate = asOf.AddYears(1),
            paymentFrequency = "Quarterly",
            dayCountConvention = "30/360",
            legs = new object[]
            {
                new { legType = "Float", index = "SOFR", currentIndexRate = 0.05m, spreadBps = 100m, notional = 500m, exchangesPrincipal = true }
            }
        });
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            QueryWith(securityId, terms));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        ShouldBeBlockedOnAnUndeclaredLegRate(projection!, "currentIndexRate = 0.05");
    }

    [Fact]
    public async Task GetProjectionAsync_FloatingLeg_ScenarioShift_IsBlockedUntilPerLegRateUnitsAreDeclarable()
    {
        // D3 (decided 2026-11-05): undeclared non-zero rates block. These legs sit on a Bond row, whose
        // only unit declaration (a scheduleConventions block) is refused beside legs
        // (LegConventionsNotFollowed), so the case is blocked until per-leg units are declarable.
        // Pinned before D3: +200bp moved only the floating leg, net 20 - 26.25 = -6.25 per half year.
        // The old OnlyContain assertion also held on the empty blocked schedule, so it now names the block.
        var securityId = Guid.Parse("88888888-aaaa-bbbb-cccc-888888888888");
        var asOf = WholePeriodIssueDate();
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            QueryWith(securityId, JsonSerializer.SerializeToElement(new
            {
                issueDate = asOf,
                maturityDate = asOf.AddYears(1),
                paymentFrequency = "SemiAnnual",
                dayCountConvention = "30/360",
                legs = new object[]
                {
                    new { legType = "Fixed", direction = "Receive", fixedRate = 0.04m, notional = 1000m },
                    new { legType = "Float", direction = "Pay", index = "SOFR", currentIndexRate = 0.03m, spreadBps = 25m, notional = 1000m }
                }
            })));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Up200);

        projection.Should().NotBeNull();
        ShouldBeBlockedOnAnUndeclaredLegRate(projection!, "fixedRate = 0.04");
    }

    [Fact]
    public async Task GetProjectionAsync_PersistedSwapLegsWithoutDirections_IsBlockedUntilPerLegRateUnitsAreDeclarable()
    {
        // D3 (decided 2026-11-05): undeclared non-zero rates block. These legs sit on a Bond row, whose
        // only unit declaration (a scheduleConventions block) is refused beside legs
        // (LegConventionsNotFollowed), so the case is blocked until per-leg units are declarable.
        // Pinned before D3: per-leg schedules for both legs and an empty net (directions unknown).
        var securityId = Guid.Parse("99999999-aaaa-bbbb-cccc-999999999999");
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            QueryWith(securityId, JsonSerializer.SerializeToElement(new
            {
                issueDate = asOf,
                maturityDate = asOf.AddYears(1),
                paymentFrequency = "SemiAnnual",
                dayCountConvention = "30/360",
                notional = 1000m,
                legs = new object[]
                {
                    new { legType = "Fixed", currency = "USD", fixedRate = 0.041m },
                    new { legType = "Float", currency = "USD", index = "SOFR" }
                }
            })));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        ShouldBeBlockedOnAnUndeclaredLegRate(projection!, "fixedRate = 0.041");
    }

    [Fact]
    public async Task GetProjectionAsync_SwapLegsInDifferentCurrencies_AreBlockedInsteadOfNetted()
    {
        // Receive 4% on USD 1,000,000 and pay 2% on EUR 900,000, semi-annual 30/360, principal
        // exchanged. Netting the amounts as plain numbers gives 20,000 - 9,000 = 11,000 of interest and
        // 100,000 of principal in no currency at all; a USD amount minus a EUR amount needs an FX rate.
        var securityId = Guid.Parse("aaaaaaaa-1111-2222-3333-aaaaaaaaaaaa");
        var effectiveDate = WholePeriodIssueDate();
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            SwapQueryWith(securityId, CrossCurrencySwapTerms(effectiveDate, payCurrency: "EUR")));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.Blocker.Should().NotBeNull();
        projection.Blocker!.Code.Should().Be(SecurityLegCurrencySupport.MixedCurrencyLegs);
        projection.BlockedReason.Should().Be(projection.Blocker.Reason)
            .And.Contain("'receive-usd' is in USD").And.Contain("'pay-eur' is in EUR");
        projection.Schedule.Should().BeEmpty();
        projection.LegSchedules.Should().BeNull();
        StructuredCashFlowLedgerGate.EvaluateBlockReason(projection).Should().NotBeNull();
    }

    [Fact]
    public async Task GetProjectionAsync_SwapLegsInOneCurrency_StillNetReceiveMinusPay()
    {
        // The same structure with both legs in USD is unaffected: 20,000 - 9,000 of interest per half
        // year, and 1,000,000 - 900,000 of principal at maturity.
        var securityId = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
        var effectiveDate = WholePeriodIssueDate();
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            SwapQueryWith(securityId, CrossCurrencySwapTerms(effectiveDate, payCurrency: "usd")));

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection.Should().NotBeNull();
        projection!.BlockedReason.Should().BeNull();
        projection.Blocker.Should().BeNull();
        projection.LegSchedules.Should().HaveCount(2);
        projection.Schedule.Select(static row => row.InterestAmount).Should().Equal(11_000m, 11_000m);
        projection.Schedule.Select(static row => row.PrincipalAmount).Should().Equal(0m, 100_000m);
    }

    [Fact]
    public async Task CaptureOfAMalformedLeg_RetainsTheRefusalAndReplaysIt()
    {
        var securityId = Guid.Parse("aaaaaaaa-1111-2222-3333-dddddddddddd");
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            SwapQueryWith(securityId, JsonSerializer.SerializeToElement(new
            {
                termsFormat = "flat",
                maturityDate = "2030-01-01",
                legs = new[] { new { legId = "pay", notional = 0m } }
            })));

        var receipt = await service.CaptureProjectionAsync(
            securityId, StructuredCashFlowScenario.Base, new Meridian.Contracts.FixedIncome.BondCalculationContext(DateTimeOffset.UtcNow));

        receipt!.Projection.Blocker!.Code.Should().Be("InvalidEconomicSchedule");
        receipt.Projection.BlockedReason.Should().Contain("legs[0].notional");
        receipt.Projection.Schedule.Should().BeEmpty();
        (await service.ReplayProjectionAsync(receipt)).Blocker.Should().Be(receipt.Projection.Blocker);
    }

    [Theory]
    [InlineData("Swap", "legs", "legs[0].notional")]
    [InlineData("Bond", "resetSchedule", "resetSchedule[0].resetDate")]
    public async Task GetProjectionAsync_MalformedStoredSchedule_IsBlockedWithItsPath(string assetClass, string container, string path)
    {
        // The stored record is readable, so a projection request reports why it cannot be projected
        // instead of failing, and the ledger gate refuses the result.
        var securityId = Guid.Parse("aaaaaaaa-1111-2222-3333-eeeeeeeeeeee");
        var terms = new Dictionary<string, object>
        {
            ["termsFormat"] = "flat",
            ["maturityDate"] = "2030-01-01",
            ["couponType"] = "Floating",
            ["indexName"] = "SOFR",
            [container] = new[] { new Dictionary<string, object> { ["legId"] = "pay", ["notional"] = 0m } }
        };
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(BuildSecurity(securityId, JsonSerializer.SerializeToElement(terms)) with { AssetClass = assetClass });
        var service = BuildService(StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet), query);

        var projection = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);

        projection!.Blocker!.Code.Should().Be("InvalidEconomicSchedule");
        projection.BlockedReason.Should().Be(projection.Blocker.Reason).And.Contain(path);
        projection.Schedule.Should().BeEmpty();
        StructuredCashFlowLedgerGate.EvaluateBlockReason(projection).Should().NotBeNull();
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("EUR")]
    public async Task CapturedReceiptOfMixedCurrencyLegs_RetainsTheRefusalAndReplaysIt(string receiveCurrency)
    {
        var securityId = Guid.Parse("aaaaaaaa-1111-2222-3333-cccccccccccc");
        var service = BuildService(
            StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet),
            SwapQueryWith(securityId, CrossCurrencySwapTerms(WholePeriodIssueDate(), payCurrency: "EUR", receiveCurrency: receiveCurrency)));

        var receipt = await service.CaptureProjectionAsync(
            securityId, StructuredCashFlowScenario.Base, new Meridian.Contracts.FixedIncome.BondCalculationContext(DateTimeOffset.UtcNow));

        receipt.Should().NotBeNull();
        receipt!.Projection.Blocker!.Code.Should().Be(SecurityLegCurrencySupport.MixedCurrencyLegs);
        receipt.Projection.Schedule.Should().BeEmpty();
        var replay = await service.ReplayProjectionAsync(receipt);
        replay.Blocker.Should().Be(receipt.Projection.Blocker);
        replay.Schedule.Should().BeEmpty();
    }

    private static JsonElement CrossCurrencySwapTerms(DateOnly effectiveDate, string payCurrency, string receiveCurrency = "USD")
        => JsonSerializer.SerializeToElement(new
        {
            // Terms version 4 with a declared record unit, so the leg rates resolve and the walk reaches netting.
            // A declared flat family, as the receipt capture path requires of live terms.
            termsFormat = "flat",
            assetClassTermsVersion = 4,
            rateUnit = "Fraction",
            effectiveDate,
            maturityDate = effectiveDate.AddYears(1),
            legs = new object[]
            {
                new
                {
                    legId = "receive-usd", legType = "Fixed", currency = receiveCurrency, direction = "Receive", fixedRate = 0.04m,
                    notional = 1_000_000m, paymentFrequency = "SemiAnnual", dayCount = "30/360", exchangesPrincipal = true
                },
                new
                {
                    legId = "pay-eur", legType = "Fixed", currency = payCurrency, direction = "Pay", fixedRate = 0.02m,
                    notional = 900_000m, paymentFrequency = "SemiAnnual", dayCount = "30/360", exchangesPrincipal = true
                }
            }
        });

    private static SecurityMasterQueryContract SwapQueryWith(Guid securityId, JsonElement assetSpecificTerms)
    {
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(BuildSecurity(securityId, assetSpecificTerms) with { AssetClass = "Swap" });
        return query;
    }

    // The exact D3 block for an undeclared leg rate on these Bond rows.
    private static void ShouldBeBlockedOnAnUndeclaredLegRate(StructuredCashFlowProjectionDto projection, string field)
    {
        projection.BlockedReason.Should().Be(
            $"Rate {field} on Bond has no declared unit (Fraction, Percent or BasisPoints). "
            + "A legacy value is flagged rather than converted; its unit cannot be inferred from its magnitude.");
        projection.Schedule.Should().BeEmpty();
        projection.LegSchedules.Should().BeNull();
    }

    [Theory]
    [InlineData("Deposit", "interestRate", 0.06, true)]
    [InlineData("Deposit", "interestRate", 6.0, false)]
    [InlineData("DirectLoan", "currentCouponRate", 6.0, false)]
    [InlineData("StructuredCredit", "couponOrIndex", 6.0, false)]
    [InlineData("Repo", "repoRate", 6.0, false)]
    public async Task CanonicalClassRate_ProducesInterestInsteadOfMissingTermZero(string assetClass, string rateField, double rate, bool declared)
    {
        // Review D10, slice 4: the class's own rate term is read (never a missing-term zero), and it
        // pays interest only under a declared unit. Deposit interestRate declares Fraction; the other
        // classes declare no default, so their legacy 6.0 is flagged rather than divided by 100, and a
        // Deposit 6.0 is outside the declared Fraction range rather than reinterpreted.
        var securityId = Guid.NewGuid();
        var issue = WholePeriodIssueDate();
        var terms = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["issueDate"] = issue,
            ["maturityDate"] = issue.AddYears(1),
            ["par"] = 100m,
            [rateField] = (decimal)rate,
            ["dayCountConvention"] = "30/360"
        });
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(BuildSecurity(securityId, terms) with { AssetClass = assetClass });
        var service = BuildService(StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet), query);
        var result = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);
        if (!declared)
        {
            result!.Schedule.Should().BeEmpty();
            result.BlockedReason.Should().Contain($"Rate {rateField} = {(decimal)rate}");
            return;
        }

        result!.Schedule.Sum(p => p.InterestAmount).Should().Be(6m);
        result.BlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task MissingCoupon_BlocksProjectionAndLedger_WhileExplicitZeroPaysPrincipal()
    {
        var securityId = Guid.NewGuid();
        var issue = WholePeriodIssueDate();
        var missingTerms = JsonSerializer.SerializeToElement(new { issueDate = issue, maturityDate = issue.AddYears(1), par = 100m });
        var query = QueryWith(securityId, missingTerms);
        var service = BuildService(StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet), query);
        var missing = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);
        missing!.Schedule.Should().BeEmpty();
        missing.BlockedReason.Should().Contain("coupon rate is missing");
        StructuredCashFlowLedgerGate.EvaluateBlockReason(missing).Should().Contain("coupon rate is missing");

        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity(securityId,
            JsonSerializer.SerializeToElement(new { issueDate = issue, maturityDate = issue.AddYears(1), par = 100m, couponRate = 0m })));
        var zero = await service.GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);
        zero!.BlockedReason.Should().BeNull();
        zero.Schedule.Sum(p => p.PrincipalAmount).Should().Be(100m);
        zero.Schedule.Should().OnlyContain(p => p.InterestAmount == 0m);
    }

    [Theory]
    [InlineData("TreasuryBill")]
    [InlineData("CommercialPaper")]
    public async Task DiscountYield_IsNotCouponInterest(string assetClass)
    {
        var securityId = Guid.NewGuid();
        var issue = WholePeriodIssueDate();
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity(securityId,
            JsonSerializer.SerializeToElement(new { issueDate = issue, maturity = issue.AddYears(1), par = 100m, discountRate = 5m }))
            with
        { AssetClass = assetClass });
        var result = await BuildService(StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet), query)
            .GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);
        result!.Schedule.Sum(p => p.PrincipalAmount).Should().Be(100m);
        result.Schedule.Should().OnlyContain(p => p.InterestAmount == 0m);
    }

    [Fact]
    public async Task UnresolvedFloatingLeg_BlocksEntireProjectionInsteadOfZeroFixing()
    {
        var securityId = Guid.NewGuid();
        var issue = WholePeriodIssueDate();
        var query = QueryWith(securityId, JsonSerializer.SerializeToElement(new
        {
            issueDate = issue,
            maturityDate = issue.AddYears(1),
            par = 100m,
            legs = new[] { new { legType = "Floating", index = "SOFR", spreadBps = 300m } }
        }));
        var result = await BuildService(StoreWith(securityId, StructuredCashFlowSourceKind.CalculatedBullet), query)
            .GetProjectionAsync(securityId, StructuredCashFlowScenario.Base);
        result!.Schedule.Should().BeEmpty();
        (result.Blocker?.Code).Should().Be("HistoricalFixingMissing");
    }

    [Theory]
    // Review D10, slice 4: DirectLoan and Repo rates declare no default unit, so their rows use an
    // explicit zero (unit-invariant) to keep exercising the missing-principal block.
    [InlineData("Deposit", "interestRate", 0.06)]
    [InlineData("DirectLoan", "currentCouponRate", 0.0)]
    [InlineData("Repo", "repoRate", 0.0)]
    public async Task MissingActualPrincipal_PreservesExplicitNormalizedAnalysisButBlocksLedger(string assetClass, string rateField, double rate)
    {
        var id = Guid.NewGuid();
        var issue = WholePeriodIssueDate();
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(BuildSecurity(id,
            JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["issueDate"] = issue,
                ["maturityDate"] = issue.AddYears(1),
                [rateField] = (decimal)rate
            })) with
        { AssetClass = assetClass });
        var service = BuildService(StoreWith(id, StructuredCashFlowSourceKind.CalculatedBullet), query);
        var projection = await service.GetProjectionAsync(id, StructuredCashFlowScenario.Base);
        projection!.IsNormalizedPer100.Should().BeTrue();
        projection.BlockedReason.Should().Contain("principal");
        StructuredCashFlowLedgerGate.IsPostable(projection).Should().BeFalse();
    }

    private static DateOnly WholePeriodIssueDate()
    {
        // Exact coupon assertions require whole 30/360 periods. The first of the current UTC month
        // keeps every payment ahead of the service's real-time cutoff and avoids month-end clamping.
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        return new DateOnly(today.Year, today.Month, 1);
    }

    private static ISecurityMasterCashFlowStore StoreWith(Guid securityId, StructuredCashFlowSourceKind sourceKind)
    {
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(securityId, sourceKind, DateTimeOffset.UtcNow, false, null, null));
        return store;
    }

    private static SecurityMasterQueryContract QueryWith(Guid securityId, JsonElement assetSpecificTerms)
    {
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(BuildSecurity(securityId, assetSpecificTerms));
        return query;
    }

    private static SecurityMasterCashFlowService BuildService(
        ISecurityMasterCashFlowStore store,
        SecurityMasterQueryContract query)
        => new(
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance);

    // Review D10, slice 4: the legacy coupon walk reads a coupon only under a declared unit. Bond
    // couponRate declares none, so walk fixtures use a Deposit row (interestRate declares Fraction)
    // carrying the same rate as a fraction; the walk and the expected amounts are unchanged.
    private static SecurityDetailDto DepositSecurity(Guid securityId, JsonElement assetSpecificTerms)
        => BuildSecurity(securityId, assetSpecificTerms) with { AssetClass = "Deposit" };

    private static SecurityDetailDto BuildSecurity(Guid securityId, JsonElement assetSpecificTerms)
        => new(
            securityId,
            "Bond",
            SecurityStatusDto.Active,
            "Calculated bond",
            "USD",
            JsonSerializer.SerializeToElement(new { displayName = "Calculated bond", currency = "USD" }),
            assetSpecificTerms,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, "123456789", true, DateTimeOffset.UtcNow)],
            [],
            1,
            DateTimeOffset.UtcNow,
            null);
}
