using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// A rate scenario moves coupons that are not known yet. A $10m quarterly 30/360 SOFR swap whose
/// first period reset at 5% owes $125,000 for it under every scenario.
/// </summary>
public sealed class FloatingLegScenarioFixingTests
{
    private const decimal Notional = 10_000_000m;
    private static readonly Guid SecurityId = Guid.Parse("33333333-7777-4000-8000-000000000007");
    private static readonly DateTimeOffset AsOf = new(2026, 2, 16, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(StructuredCashFlowScenario.Base, 0)]
    [InlineData(StructuredCashFlowScenario.Up100, 100)]
    [InlineData(StructuredCashFlowScenario.Up200, 200)]
    [InlineData(StructuredCashFlowScenario.Up300, 300)]
    [InlineData(StructuredCashFlowScenario.Down100, -100)]
    [InlineData(StructuredCashFlowScenario.Down200, -200)]
    [InlineData(StructuredCashFlowScenario.Down300, -300)]
    [InlineData(StructuredCashFlowScenario.Stress, 300)]
    public async Task ResetPeriodKeepsItsFixing_AndOnlyLaterPeriodsMove(StructuredCashFlowScenario scenario, int shiftBps)
    {
        var later = Notional * (0.05m + shiftBps / 10_000m) * 0.25m;
        foreach (var recordedFixing in new[] { false, true })
        {
            var projection = await Service(Swap(recordedFixing), new Receipts())
                .GetProjectionAsync(Swap(recordedFixing), scenario, new BondCalculationContext(AsOf));

            projection!.BlockedReason.Should().BeNull();
            projection.Schedule.Select(static row => row.InterestAmount).Should().Equal(
                [125_000m, later, later, later], "recorded fixing: {0}", recordedFixing);
        }
    }

    [Fact]
    public async Task ReadWithoutAReceipt_AlsoKeepsTheFixing()
    {
        var projection = await Service(Swap(false), new Receipts())
            .GetProjectionAsOfAsync(SecurityId, StructuredCashFlowScenario.Up100, AsOf);

        projection!.Schedule.Select(static row => row.InterestAmount).Should().Equal(125_000m, 150_000m, 150_000m, 150_000m);
    }

    [Fact]
    public async Task FloatingBaseAndScenarioUsePeriodFixingModel()
    {
        var service = Service(Swap(false), new Receipts());
        var context = new BondCalculationContext(AsOf);

        (await service.CaptureProjectionAsync(SecurityId, StructuredCashFlowScenario.Base, context))!
            .ModelVersion.Should().Be("bond-cash-flow-context-v10");
        var scenario = (await service.CaptureProjectionAsync(SecurityId, StructuredCashFlowScenario.Up100, context))!;
        scenario.ModelVersion.Should().Be("bond-cash-flow-context-v10");
        (await service.ReplayProjectionAsync(scenario.ContentSha256))!.Schedule
            .Should().BeEquivalentTo(scenario.Projection.Schedule, options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData("bond-cash-flow-context-v5", 150000)]
    [InlineData("bond-cash-flow-context-v7", 125000)]
    [InlineData("bond-cash-flow-context-v8", 150000)]
    [InlineData("bond-cash-flow-context-v9", 125000)]
    public async Task ReceiptCapturedBeforeTheFix_ReplaysToTheNumberItRecorded(string version, int firstInterest)
    {
        var receipts = new Receipts();
        var service = Service(Swap(false), receipts);
        var current = (await service.CaptureProjectionAsync(
            SecurityId, StructuredCashFlowScenario.Up100, new BondCalculationContext(AsOf)))!;
        // v5 shifted the first period too: 10m x (5% + 1%) x 0.25 = 150,000, as every later period
        // still does. Copying a later row also copies the decimal scale the receipt bytes retain.
        IReadOnlyList<StructuredCashFlowScheduleEntry> LegacyRows(IReadOnlyList<StructuredCashFlowScheduleEntry> rows)
            => version is "bond-cash-flow-context-v7" or "bond-cash-flow-context-v9" ? rows : rows.Select(row => row with { InterestAmount = rows[^1].InterestAmount }).ToArray();
        var old = current with
        {
            ModelVersion = version,
            Projection = current.Projection with
            {
                Schedule = LegacyRows(current.Projection.Schedule),
                LegSchedules = current.Projection.LegSchedules!
                    .Select(leg => leg with { Schedule = LegacyRows(leg.Schedule) }).ToArray(),
                InputManifest = current.Projection.InputManifest!.Select(input => input.Kind == "CalculationModel"
                    ? input with { Key = version } : input).ToArray()
            },
            ContentSha256 = string.Empty
        };
        old = old with { ContentSha256 = SecurityMasterCashFlowService.ReceiptHash(old) };
        await receipts.RetainAsync(old, CancellationToken.None);

        var replay = (await service.ReplayProjectionAsync(old.ContentSha256))!;

        replay.BlockedReason.Should().BeNull();
        replay.Schedule.Select(static row => row.InterestAmount).Should().Equal(firstInterest, 150_000m, 150_000m, 150_000m);
    }

    [Theory]
    [InlineData(StructuredCashFlowScenario.Base)]
    [InlineData(StructuredCashFlowScenario.Up200)]
    public async Task PastResetCannotUseACurve(StructuredCashFlowScenario scenario)
    {
        var service = Service(HalfYearSwap(), new Receipts(), Curve());
        var receipt = (await service.CaptureProjectionAsync(SecurityId, scenario, new BondCalculationContext(AsOf)))!;
        (receipt.Projection.Blocker?.Code).Should().Be("HistoricalFixingMissing");
        receipt.Projection.BlockedReason.Should().Contain("2026-01-15");
        receipt.Projection.Schedule.Should().BeEmpty();
        receipt.Projection.LegSchedules.Should().BeNullOrEmpty();

        var withoutCurve = await Service(HalfYearSwap(), new Receipts()).GetProjectionAsOfAsync(SecurityId, scenario, AsOf);
        (withoutCurve!.Blocker?.Code).Should().Be("HistoricalFixingMissing");
        withoutCurve.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData(StructuredCashFlowScenario.Base, 20000)]
    [InlineData(StructuredCashFlowScenario.Up200, 30000)]
    public async Task OnlyFutureResetUsesCurve(StructuredCashFlowScenario scenario, int futureInterest)
    {
        var context = new BondCalculationContext(AsOf);
        var history = Service(HalfYearSwap(0.03m), new Receipts());
        var receipt = (await history.CaptureProjectionAsync(SecurityId, scenario, context))!;
        receipt.Projection.BlockedReason.Should().BeNull();
        receipt.Projection.LegSchedules!.Single().RateSource.Should().Be("observedFixing");
        receipt.Projection.Schedule.Should().ContainSingle().Which.InterestAmount.Should().Be(15_000m);
        (await history.ReplayProjectionAsync(receipt.ContentSha256))!.Schedule.Single().InterestAmount.Should().Be(15_000m);

        var swap = HalfYearSwap(0.03m, twoPeriods: true);
        var combined = (await Service(swap, new Receipts(), Curve()).GetProjectionAsync(swap, scenario, context))!;
        combined.BlockedReason.Should().BeNull();
        combined.Schedule.Select(row => row.InterestAmount).Should().Equal(15_000m, futureInterest);

        var incomplete = (await Service(swap, new Receipts()).GetProjectionAsync(swap, scenario, context))!;
        incomplete.BlockedReason.Should().NotBeNull();
        incomplete.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData(StructuredCashFlowScenario.Base)]
    [InlineData(StructuredCashFlowScenario.Up200)]
    public async Task NotionalStepDoesNotCreateAnotherReset(StructuredCashFlowScenario scenario)
    {
        var service = Service(HalfYearSwap(0.03m, stepped: true), new Receipts());
        var receipt = (await service.CaptureProjectionAsync(SecurityId, scenario, new BondCalculationContext(AsOf)))!;
        // Two 30/360 quarters on 1m and 500k at the same January fixing.
        receipt.Projection.Schedule.Should().ContainSingle().Which.InterestAmount.Should().Be(11_250m);
        (await service.ReplayProjectionAsync(receipt.ContentSha256))!.Schedule.Single().InterestAmount.Should().Be(11_250m);
    }

    [Fact]
    public async Task DatedFixingDoesNotBypassExplicitForwardCurvePin()
    {
        var swap = HalfYearSwap(0.03m);
        var receipt = await Service(swap, new Receipts()).CaptureProjectionAsync(
            SecurityId, StructuredCashFlowScenario.Base, new BondCalculationContext(AsOf, Curves: [new("Forward:SOFR", Guid.NewGuid(), Guid.NewGuid())]));
        receipt!.Projection.BlockedReason.Should().Contain("No retained forward-curve input");
        receipt.Projection.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(-50, 100, 2500)]
    public async Task ExactFixingCanBeZeroOrNegative(int fixingBps, int spreadBps, int expected)
    {
        var swap = HalfYearSwap(fixingBps / 10000m, spreadBps: spreadBps);
        var result = await Service(swap, new Receipts()).GetProjectionAsOfAsync(SecurityId, StructuredCashFlowScenario.Up200, AsOf);
        result!.BlockedReason.Should().BeNull();
        result.Schedule.Should().ContainSingle().Which.InterestAmount.Should().Be(expected);
    }

    [Theory]
    [InlineData("older", "HistoricalFixingMissing")]
    [InlineData("declared", "HistoricalFixingMissing")]
    [InlineData("mixed", "MixedCurrencyLegs")]
    [InlineData("negative", "NegativeInterestUnsupported")]
    [InlineData("unit", null)]
    public async Task InvalidEvidenceCannotProduceNetCash(string problem, string? code)
    {
        var swap = HalfYearSwap(problem == "negative" ? -0.01m : 0.03m, problem: problem);
        var result = await Service(swap, new Receipts(), Curve()).GetProjectionAsOfAsync(SecurityId, StructuredCashFlowScenario.Base, AsOf);
        result!.Schedule.Should().BeEmpty();
        if (code is null)
            result.BlockedReason.Should().Contain("no declared unit");
        else
            (result.Blocker?.Code).Should().Be(code);
    }

    [Fact]
    public async Task InvertedCollarStillBlocksAnObservedCoupon()
    {
        // The synthetic floating bond leg supports bounds. Swap leg terms do not declare them.
        var bond = Swap(false) with
        {
            AssetClass = "Bond",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                termsFormat = SecurityTermsFormats.Flat,
                assetClassTermsVersion = 2,
                subclass = "FloatingRate",
                isCallable = false,
                issueDate = "2026-01-15",
                maturity = "2026-07-15",
                couponType = "Floating",
                floatingIndex = "SOFR",
                paymentFrequency = "SemiAnnual",
                dayCount = "30/360",
                par = 1_000_000m,
                floorRate = 0.05m,
                capRate = 0.02m,
                scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Fraction", couponCashBasis = "Level" },
                resetSchedule = new[] { new { resetDate = "2026-01-15", fixingRate = 0.03m } }
            })
        };
        var result = await Service(bond, new Receipts()).GetProjectionAsOfAsync(SecurityId, StructuredCashFlowScenario.Base, AsOf);
        result!.Schedule.Should().BeEmpty();
        result.BlockedReason.Should().Contain("floor above its cap");
    }

    [Theory]
    [InlineData("v5", 20000)]
    [InlineData("v7", 30000)]
    [InlineData("v8", 20000)]
    [InlineData("v9", 30000)]
    public async Task LegacyReceiptReplaysTheForecastItUsedForAPastReset(string version, int expected)
    {
        // Synthetic receipts captured on f7382798 (v5/v7) and 0e521aa0 (v8/v9).
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "security-master", "floating-receipts", version + ".json");
        var receipt = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path),
            SecurityCashFlowReceiptJsonContext.Default.SecurityCashFlowCalculationReceipt)!;
        var receipts = new Receipts();
        await receipts.RetainAsync(receipt);
        var replay = await Service(receipt.Security, receipts).ReplayProjectionAsync(receipt.ContentSha256);
        replay!.BlockedReason.Should().BeNull();
        replay.Schedule.Should().ContainSingle().Which.InterestAmount.Should().Be(expected);
    }

    private static InMemorySecurityForwardCurveProvider Curve()
    {
        var curves = new InMemorySecurityForwardCurveProvider();
        var date = new DateOnly(2026, 2, 1);
        curves.Publish(new SecurityForwardCurve("SOFR", date, [new(date, 0.04m)]));
        return curves;
    }

    private static SecurityDetailDto HalfYearSwap(decimal? fixing = null, bool twoPeriods = false,
        int spreadBps = 0, string? problem = null, bool stepped = false)
    {
        const string start = "2026-01-15";
        var leg = new Dictionary<string, object>
        {
            ["legId"] = "float",
            ["legType"] = "Floating",
            ["currency"] = "USD",
            ["direction"] = "Receive",
            ["index"] = "SOFR",
            ["notional"] = 1_000_000m,
            ["paymentFrequency"] = "SemiAnnual",
            ["dayCount"] = "30/360",
            ["spreadBps"] = spreadBps,
            ["exchangesPrincipal"] = false
        };
        if (stepped)
            leg["notionalSchedule"] = new[] { new { effectiveDate = "2026-04-15", notional = 500_000m } };
        if (fixing.HasValue)
            leg["resetSchedule"] = new[] { new { resetDate = problem == "older" ? "2026-01-14" : start,
                fixingRate = problem == "declared" ? null : fixing } };
        if (problem == "declared")
            leg["currentIndexRate"] = 0.02m;
        var legs = new List<object> { leg };
        if (problem == "mixed")
            legs.Add(new { legId = "pay", legType = "Fixed", currency = "EUR", direction = "Pay", fixedRate = 0.03m });
        var maturity = twoPeriods ? "2027-01-15" : "2026-07-15";
        return Swap(false) with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                termsFormat = SecurityTermsFormats.Flat,
                assetClassTermsVersion = 4,
                rateUnit = problem == "unit" ? null : "Fraction",
                effectiveDate = start,
                issueDate = start,
                maturityDate = maturity,
                maturity,
                legs
            })
        };
    }

    private static SecurityMasterCashFlowService Service(SecurityDetailDto security, ISecurityCashFlowReceiptStore receipts, ISecurityForwardCurveProvider? curves = null)
    {
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(new SecurityCashFlowSourceDto(
            SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, AsOf, false, null, null));
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        return new SecurityMasterCashFlowService(store, [], query,
            NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts, forwardCurves: curves);
    }

    private static SecurityDetailDto Swap(bool recordedFixing) => new(
        SecurityId, "Swap", SecurityStatusDto.Active, "USD SOFR swap 2027", "USD",
        JsonSerializer.SerializeToElement(new { }),
        JsonSerializer.SerializeToElement(new
        {
            termsFormat = SecurityTermsFormats.Flat,
            assetClassTermsVersion = 4,
            rateUnit = "Fraction",
            effectiveDate = "2026-01-15",
            issueDate = "2026-01-15",
            maturityDate = "2027-01-15",
            maturity = "2027-01-15",
            legs = new[]
            {
                new
                {
                    legId = "float", legType = "Floating", currency = "USD", direction = "Receive", index = "SOFR",
                    currentIndexRate = 0.05m, notional = Notional, paymentFrequency = "Quarterly", dayCount = "30/360",
                    exchangesPrincipal = false,
                    resetSchedule = recordedFixing ? new[] { new { resetDate = "2026-01-15", fixingRate = 0.05m } } : null
                }
            }
        }), [], [], 1, AsOf.AddYears(-1), null);

    private sealed class Receipts : ISecurityCashFlowReceiptStore
    {
        private readonly Dictionary<string, SecurityCashFlowCalculationReceipt> _retained = [];

        public Task RetainAsync(SecurityCashFlowCalculationReceipt receipt, CancellationToken ct = default)
        {
            _retained[receipt.ContentSha256] = receipt;
            return Task.CompletedTask;
        }

        public Task<SecurityCashFlowCalculationReceipt?> GetAsync(string contentSha256, CancellationToken ct = default)
            => Task.FromResult(_retained.GetValueOrDefault(contentSha256));
    }
}
