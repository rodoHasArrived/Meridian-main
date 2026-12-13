using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Curves;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed class BondCalculationReplayTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(5, false)]
    [InlineData(-0.5, true)]
    public async Task PassiveCapabilityReads_DoNotRetainReceipts_WhileExplicitCaptureStillRetains(double coupon, bool blocked)
    {
        // Fixed Bond coupons forbid negatives. Swap fixed-leg rates permit them as retained facts,
        // so this case reaches the unsigned-interest capability refusal rather than rate validation.
        var selected = blocked ? SignedFixedSwap((decimal)coupon / 100m) : Bond((decimal)coupon);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(selected.SecurityId, Arg.Any<CancellationToken>()).Returns(Bond(9m) with { Version = 2 });
        var receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
        var service = Service(query, receipts: receipts);
        var context = new BondCalculationContext(AsOf, SecurityVersion: selected.Version);

        var first = await service.GetProjectionBlockerAsync(selected, context);
        var second = await service.GetProjectionBlockerAsync(selected, context with { AsOf = AsOf.AddHours(1) });

        first.Should().Be(blocked ? SecurityInterestSupport.NegativeInterestBlocker : null);
        second.Should().Be(first);
        await receipts.DidNotReceive().RetainAsync(Arg.Any<SecurityCashFlowCalculationReceipt>(), Arg.Any<CancellationToken>());
        await query.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        query.GetByIdAsync(selected.SecurityId, Arg.Any<CancellationToken>()).Returns(selected);
        var captured = await service.CaptureProjectionAsync(selected.SecurityId, StructuredCashFlowScenario.Base, context);

        captured.Should().NotBeNull();
        captured!.ModelVersion.Should().Be(SecurityMasterCashFlowService.ContextCalculationVersion);
        captured.ContentSha256.Should().HaveLength(64);
        captured.Projection.Blocker.Should().Be(first);
        await receipts.Received(1).RetainAsync(Arg.Is<SecurityCashFlowCalculationReceipt>(receipt =>
            receipt.ContentSha256 == captured.ContentSha256 && receipt.Security.Version == selected.Version), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PassiveCapabilityRead_PreservesCutoffRefusals_WithoutRetainingReceipt()
    {
        var selected = Bond(5m);
        var receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
        var blocker = await Service(Substitute.For<ISecurityMasterQueryService>(), receipts: receipts)
            .GetProjectionBlockerAsync(selected, new BondCalculationContext(AsOf, SecurityVersion: selected.Version + 1));

        blocker!.Code.Should().Be("CashFlowProjectionBlocked");
        blocker.Reason.Should().Contain("does not match");
        await receipts.DidNotReceive().RetainAsync(Arg.Any<SecurityCashFlowCalculationReceipt>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordedCutoffUsesRetainedTermsAndNeverReloadsCurrentTerms()
    {
        var retained = Bond(5m);
        var current = Bond(9m) with { Version = 2 };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(retained.SecurityId, Arg.Any<CancellationToken>()).Returns(current);
        query.GetRecordedByIdAsOfAsync(retained.SecurityId, AsOf, Arg.Any<CancellationToken>()).Returns(retained);
        var service = Service(query);

        var result = await service.GetProjectionAsync(retained.SecurityId, StructuredCashFlowScenario.Base,
            new BondCalculationContext(AsOf, KnownAt: AsOf));

        result!.BlockedReason.Should().BeNull();
        result.Schedule.Sum(row => row.InterestAmount).Should().Be(10m);
        result.InputManifest!.Single(input => input.Kind == "SecurityTerms").Version.Should().Be(1);
        await query.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingHistoryAndPostCutoffSourceAreExplicitlyBlocked()
    {
        var security = Bond(5m);
        var query = Substitute.For<ISecurityMasterQueryService>();
        var missing = await Service(query).GetProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base,
            new BondCalculationContext(AsOf, KnownAt: AsOf));
        missing!.BlockedReason.Should().Contain("No retained Security Master");

        var source = new SecurityCashFlowSourceDto(security.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet,
            AsOf.AddDays(1), false, null, null);
        var blocked = await Service(query, source: source).GetProjectionAsync(security, StructuredCashFlowScenario.Base,
            new BondCalculationContext(AsOf, KnownAt: AsOf));
        blocked!.Schedule.Should().BeEmpty();
        blocked.BlockedReason.Should().Contain("source assignment");
    }

    [Fact]
    public async Task RetainedReceiptSurvivesRestartAndTermChanges_AndRefusesTampering()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bond-replay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var security = Bond(5m);
            var query = Substitute.For<ISecurityMasterQueryService>();
            query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
            var service = Service(query, receipts: new FileSecurityCashFlowReceiptStore(directory));
            var receipt = await service.CaptureProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base,
                new BondCalculationContext(AsOf));
            receipt!.Projection.BlockedReason.Should().BeNull();
            receipt.Projection.InputManifest!.Single(input => input.Kind == "SecurityTerms").ContentSha256.Should().HaveLength(64);

            query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(Bond(9m) with { Version = 2 });
            var restarted = Service(Substitute.For<ISecurityMasterQueryService>(), receipts: new FileSecurityCashFlowReceiptStore(directory));
            var replay = await restarted.ReplayProjectionAsync(receipt.ContentSha256);
            replay!.BlockedReason.Should().BeNull();
            replay.Schedule.Should().Equal(receipt.Projection.Schedule);

            // Caller-supplied replacement terms cannot replace the retained identity.
            var arbitrary = receipt with { Security = Bond(99m) };
            var retainedReplay = await restarted.ReplayProjectionAsync(arbitrary);
            retainedReplay.Schedule.Should().Equal(receipt.Projection.Schedule);

            var path = Path.Combine(directory, receipt.ContentSha256 + ".json");
            var json = await File.ReadAllTextAsync(path);
            await File.WriteAllTextAsync(path, json.Replace($"\"ModelVersion\":\"{SecurityMasterCashFlowService.ContextCalculationVersion}\"", "\"ModelVersion\":\"tampered\"", StringComparison.Ordinal));
            var act = () => restarted.ReplayProjectionAsync(receipt.ContentSha256);
            await act.Should().ThrowAsync<InvalidDataException>();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task UnretainedCallerReceiptCannotBeReplayed()
    {
        var security = Bond(5m);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        var service = Service(query);
        var receipt = await service.CaptureProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base, new BondCalculationContext(AsOf));
        var replay = await service.ReplayProjectionAsync(receipt!);
        replay.Schedule.Should().BeEmpty();
        replay.BlockedReason.Should().Contain("not retained");
    }

    [Fact]
    public async Task ChangedCalendarContentBlocksReceiptReplay()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bond-calendar-replay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var security = Bond(5m);
            var payload = JsonNode.Parse(security.AssetSpecificTerms.GetRawText())!;
            payload["scheduleConventions"] = JsonNode.Parse("""{"accrualAdjusted":false,"couponRateUnit":"Percent","businessDayConvention":"Following","paymentCalendars":["REPLAY"]}""");
            security = security with { AssetSpecificTerms = JsonSerializer.SerializeToElement(payload) };
            var query = Substitute.For<ISecurityMasterQueryService>();
            query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
            var receipts = new FileSecurityCashFlowReceiptStore(directory);
            var original = Service(query, receipts: receipts, calendars: new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("REPLAY", 1)]));
            var receipt = await original.CaptureProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base, new BondCalculationContext(AsOf));
            receipt!.Projection.BlockedReason.Should().BeNull();
            receipt.Projection.ScheduleEvidence!.Calendars.Should().NotBeEmpty();

            var changed = Service(query, receipts: new FileSecurityCashFlowReceiptStore(directory),
                calendars: new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("REPLAY", 2)]));
            var replay = await changed.ReplayProjectionAsync(receipt.ContentSha256);
            replay!.Schedule.Should().BeEmpty();
            replay.BlockedReason.Should().Contain("calendar").And.Contain("content changed");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(StructuredCashFlowScenario.Base, 625)]
    [InlineData(StructuredCashFlowScenario.Up100, 750)]
    public async Task CanonicalDeclaredFloatingBondUsesObservedResetAndForecastWithCapAndFloor(
        StructuredCashFlowScenario scenario, int forecastInterestThousandths)
    {
        var security = Bond(5m);
        var payload = JsonNode.Parse(security.AssetSpecificTerms.GetRawText())!;
        payload["couponType"] = "Floating";
        payload["couponRate"] = null;
        payload["floatingIndex"] = "SOFR";
        payload["spreadBps"] = 100;
        payload["currentIndexRate"] = 0.03m;
        payload["resetSchedule"] = JsonNode.Parse("""[{"resetDate":"2026-01-01","fixingRate":0.03}]""");
        payload["capRate"] = 0.035m;
        payload["floorRate"] = 0.025m;
        payload["paymentFrequency"] = "Quarterly";
        payload["scheduleConventions"] = JsonNode.Parse("""{"accrualAdjusted":false,"couponRateUnit":"Fraction"}""");
        security = security with { AssetSpecificTerms = JsonSerializer.SerializeToElement(payload) };
        var curve = new SecurityForwardCurve("SOFR", new DateOnly(2026, 1, 1),
            [new(new DateOnly(2026, 1, 1), 0.01m), new(new DateOnly(2028, 1, 1), 0.01m)]);
        var forwards = Substitute.For<ISecurityForwardCurveProvider>();
        forwards.GetForwardCurveAsync("SOFR", Arg.Any<BondCalculationContext>(), Arg.Any<CancellationToken>()).Returns(curve);
        var source = Substitute.For<ISecurityMasterCashFlowStore>();
        source.GetSourceAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(new SecurityCashFlowSourceDto(
            security.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, AsOf, false, null, null));
        var directory = Directory.CreateTempSubdirectory("floating-scenario-");
        try
        {
            var receipts = new FileSecurityCashFlowReceiptStore(directory.FullName);
            var query = Substitute.For<ISecurityMasterQueryService>();
            query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
            var service = new SecurityMasterCashFlowService(new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]),
                source, [], query, NullLogger<SecurityMasterCashFlowService>.Instance, forwardCurves: forwards, receiptStore: receipts);
            var context = new BondCalculationContext(AsOf);
            var assignment = await source.GetSourceAsync(security.SecurityId);
            var preview = await service.EvaluateProjectionAsync(security, assignment!, scenario, context);
            preview.Projection.BlockedReason.Should().BeNull();
            preview.Projection.Scenario.Should().Be(scenario);
            preview.Projection.Schedule.Should().HaveCount(8);
            preview.Projection.Schedule[0].InterestAmount.Should().Be(0.875m, "the observed first reset is capped at 3.5%");
            // Par 100, quarterly 30/360. Base uses the 2.5% floor. Up100 uses 1% forward + 1% spread + 1% shift.
            preview.Projection.Schedule.Skip(1).Should().OnlyContain(row => row.InterestAmount == forecastInterestThousandths / 1000m);
            preview.Projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(100m);
            preview.Projection.Schedule.Should().OnlyContain(row => row.UnadjustedStart != null && row.AccrualEnd != null);
            directory.GetFiles().Should().BeEmpty();

            var receipt = await service.CaptureProjectionAsync(security.SecurityId, scenario, context);
            receipt!.Scenario.Should().Be(scenario);
            receipt.ContentSha256.Should().Be(preview.ContentSha256);
            var restarted = Service(Substitute.For<ISecurityMasterQueryService>(), receipts: new FileSecurityCashFlowReceiptStore(directory.FullName));
            var replay = await restarted.ReplayProjectionAsync(receipt.ContentSha256);
            replay!.BlockedReason.Should().BeNull();
            replay.Scenario.Should().Be(scenario);
            replay.Schedule.Should().BeEquivalentTo(preview.Projection.Schedule, options => options.WithStrictOrdering());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task UndefinedTypedScenarioCannotReadInputsOrRetainEvidence()
    {
        var security = Bond(5m);
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        var receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
        var service = new SecurityMasterCashFlowService(store, [], Substitute.For<ISecurityMasterQueryService>(),
            NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts);
        var source = new SecurityCashFlowSourceDto(security.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, AsOf, false, null, null);
        const StructuredCashFlowScenario invalid = (StructuredCashFlowScenario)999;
        var context = new BondCalculationContext(AsOf);

        Func<Task>[] calls =
        [
            () => service.GetProjectionAsOfAsync(security.SecurityId, invalid, AsOf),
            () => service.GetProjectionAsync(security, invalid, context),
            () => service.EvaluateProjectionAsync(security, source, invalid, context),
            () => service.CaptureProjectionAsync(security.SecurityId, invalid, context)
        ];
        foreach (var call in calls)
            (await call.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("scenario");
        await store.DidNotReceive().GetSourceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await receipts.DidNotReceive().RetainAsync(Arg.Any<SecurityCashFlowCalculationReceipt>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(StructuredCashFlowScenario.Base, true)]
    [InlineData(StructuredCashFlowScenario.Down100, false)]
    public async Task ProviderMustReturnRequestedScenarioBeforeCashFlowsAreExposed(
        StructuredCashFlowScenario returned, bool mismatch)
    {
        var security = Bond(5m);
        const StructuredCashFlowScenario requested = StructuredCashFlowScenario.Down100;
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowSourceDto(security.SecurityId, StructuredCashFlowSourceKind.MIAC, AsOf, false, null, null));
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        var provider = Substitute.For<IStructuredCashFlowProvider>();
        provider.ProviderId.Returns("miac");
        provider.GetProjectedCashFlowsAsync(security.SecurityId, null, AsOf, requested, Arg.Any<CancellationToken>()).Returns(
            new StructuredCashFlowProjectionDto(security.SecurityId, StructuredCashFlowSourceKind.MIAC, returned,
                AsOf, [new StructuredCashFlowScheduleEntry(AsOf.AddYears(1), 100m, 5m, 0m)]));
        var service = new SecurityMasterCashFlowService(store, [provider], query, NullLogger<SecurityMasterCashFlowService>.Instance);

        var projection = await service.GetProjectionAsOfAsync(security.SecurityId, requested, AsOf);

        projection!.Scenario.Should().Be(requested);
        if (mismatch)
        {
            projection.Blocker!.Code.Should().Be("ProviderScenarioMismatch");
            projection.BlockedReason.Should().Contain("Base").And.Contain("Down100");
            projection.Schedule.Should().BeEmpty();
            projection.LegSchedules.Should().BeNull();
        }
        else
        {
            projection.BlockedReason.Should().BeNull();
            projection.Schedule.Should().ContainSingle().Which.InterestAmount.Should().Be(5m);
        }
    }

    [Fact]
    public async Task ForwardCurveProviderPropagatesKnowledgeCutoffAndPinsVersionEvidence()
    {
        var definition = ValuationTestSecurities.ForwardDefinition();
        var version = ValuationTestSecurities.Version(definition, DateOnly.FromDateTime(AsOf.UtcDateTime),
            (new DateOnly(2026, 1, 1), 0.03m), (new DateOnly(2028, 1, 1), 0.04m)) with
        { RecordedAt = AsOf };
        var store = Substitute.For<ISecurityCurveStore>();
        store.ListDefinitionsAsync(SecurityCurveKind.Forward, indexName: "SOFR", ct: Arg.Any<CancellationToken>()).Returns([definition]);
        store.GetLatestVersionAsOfAsync(definition.CurveId, new DateOnly(2026, 1, 1), AsOf, Arg.Any<CancellationToken>()).Returns(version);
        var provider = new StoredSecurityForwardCurveProvider(store, NullLogger<StoredSecurityForwardCurveProvider>.Instance);

        var curve = await provider.GetForwardCurveAsync("SOFR", new BondCalculationContext(AsOf, KnownAt: AsOf));

        curve!.RetainedInput!.VersionId.Should().Be(version.CurveVersionId);
        curve.RetainedInput.ContentSha256.Should().Be(version.ContentSha256);
        await store.Received(1).GetLatestVersionAsOfAsync(definition.CurveId, new DateOnly(2026, 1, 1), AsOf, Arg.Any<CancellationToken>());
    }

    private static SecurityMasterCashFlowService Service(ISecurityMasterQueryService query,
        SecurityCashFlowSourceDto? source = null, ISecurityCashFlowReceiptStore? receipts = null,
        IBusinessDayCalendarSource? calendars = null)
    {
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => source ?? new SecurityCashFlowSourceDto(
            call.Arg<Guid>(), StructuredCashFlowSourceKind.CalculatedBullet, AsOf, false, null, null));
        return new SecurityMasterCashFlowService(calendars ?? new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]),
            store, [], query, NullLogger<SecurityMasterCashFlowService>.Instance, receiptStore: receipts);
    }

    private static SecurityDetailDto SignedFixedSwap(decimal rate) => Bond(5m) with
    {
        AssetClass = "Swap",
        AssetSpecificTerms = JsonSerializer.SerializeToElement(new
        {
            termsFormat = SecurityTermsFormats.Flat,
            assetClassTermsVersion = 4,
            rateUnit = "Fraction",
            effectiveDate = "2026-01-01",
            issueDate = "2026-01-01",
            maturityDate = "2028-01-01",
            maturity = "2028-01-01",
            legs = new[] { new
            {
                legId = "signed-fixed", legType = "Fixed", currency = "USD", direction = "Receive",
                fixedRate = rate, notional = 100m, paymentFrequency = "Annual", dayCount = "30/360",
                exchangesPrincipal = false
            } }
        })
    };

    private static SecurityDetailDto Bond(decimal coupon) => new(
        Guid.Parse("172d94fe-0000-4000-8000-000000000001"), "Bond", SecurityStatusDto.Active, "Replay bond", "USD",
        JsonSerializer.SerializeToElement(new { }),
        JsonSerializer.SerializeToElement(new
        {
            termsFormat = SecurityTermsFormats.Flat,
            assetClassTermsVersion = 2,
            issueDate = "2026-01-01",
            maturity = "2028-01-01",
            par = 100m,
            couponType = "Fixed",
            couponRate = coupon,
            paymentFrequency = "Annual",
            dayCount = "30/360",
            scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent" }
        }), [], [], 1, AsOf, null);
}
