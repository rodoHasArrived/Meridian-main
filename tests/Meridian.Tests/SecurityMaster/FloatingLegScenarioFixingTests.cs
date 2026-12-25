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

    [Theory]
    // The rate observed in January is only an estimate for the period that started on 15 April.
    [InlineData("2026-01-15", 150_000)]
    // Set two days before the period, as SOFR swaps do.
    [InlineData("2026-04-13", 125_000)]
    [InlineData("2026-04-15", 125_000)]
    public async Task ACurrentRateFromAnEarlierReset_StillMovesWithTheScenario(string observed, int expected)
    {
        var projection = await Service(Swap(false, observed), new Receipts())
            .GetProjectionAsync(Swap(false, observed), StructuredCashFlowScenario.Up100, new BondCalculationContext(AsOf.AddMonths(3)));

        projection!.BlockedReason.Should().BeNull();
        projection.Schedule.Select(static row => row.InterestAmount).Should().Equal(expected, 150_000m, 150_000m);
    }

    [Fact]
    public async Task OnlyAScenarioOverAFloatingLeg_UsesTheNewModelVersion()
    {
        var service = Service(Swap(false), new Receipts());
        var context = new BondCalculationContext(AsOf);

        (await service.CaptureProjectionAsync(SecurityId, StructuredCashFlowScenario.Base, context))!
            .ModelVersion.Should().Be("bond-cash-flow-context-v5", "the base projection is unchanged");
        var scenario = (await service.CaptureProjectionAsync(SecurityId, StructuredCashFlowScenario.Up100, context))!;
        scenario.ModelVersion.Should().Be("bond-cash-flow-context-v7");
        (await service.ReplayProjectionAsync(scenario.ContentSha256))!.Schedule
            .Should().BeEquivalentTo(scenario.Projection.Schedule, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task ReceiptCapturedBeforeTheFix_ReplaysToTheNumberItRecorded()
    {
        var receipts = new Receipts();
        var service = Service(Swap(false), receipts);
        var current = (await service.CaptureProjectionAsync(
            SecurityId, StructuredCashFlowScenario.Up100, new BondCalculationContext(AsOf)))!;
        // v5 shifted the first period too: 10m x (5% + 1%) x 0.25 = 150,000, as every later period
        // still does. Copying a later row also copies the decimal scale the receipt bytes retain.
        StructuredCashFlowScheduleEntry[] Shifted(IReadOnlyList<StructuredCashFlowScheduleEntry> rows)
            => rows.Select(row => row with { InterestAmount = rows[^1].InterestAmount }).ToArray();
        var old = current with
        {
            ModelVersion = SecurityMasterCashFlowService.ContextCalculationVersion,
            Projection = current.Projection with
            {
                Schedule = Shifted(current.Projection.Schedule),
                LegSchedules = current.Projection.LegSchedules!
                    .Select(leg => leg with { Schedule = Shifted(leg.Schedule) }).ToArray(),
                InputManifest = current.Projection.InputManifest!.Select(input => input.Kind == "CalculationModel"
                    ? input with { Key = SecurityMasterCashFlowService.ContextCalculationVersion } : input).ToArray()
            },
            ContentSha256 = string.Empty
        };
        old = old with { ContentSha256 = SecurityMasterCashFlowService.ReceiptHash(old) };
        await receipts.RetainAsync(old, CancellationToken.None);

        var replay = (await service.ReplayProjectionAsync(old.ContentSha256))!;

        replay.BlockedReason.Should().BeNull();
        replay.Schedule.Select(static row => row.InterestAmount).Should().Equal(150_000m, 150_000m, 150_000m, 150_000m);
    }

    private static SecurityMasterCashFlowService Service(SecurityDetailDto security, ISecurityCashFlowReceiptStore receipts)
    {
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(new SecurityCashFlowSourceDto(
            SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, AsOf, false, null, null));
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        return new SecurityMasterCashFlowService(store, [], query,
            NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts);
    }

    private static SecurityDetailDto Swap(bool recordedFixing, string? currentIndexResetDate = null) => new(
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
                    currentIndexRate = 0.05m, currentIndexResetDate, notional = Notional, paymentFrequency = "Quarterly", dayCount = "30/360",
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
