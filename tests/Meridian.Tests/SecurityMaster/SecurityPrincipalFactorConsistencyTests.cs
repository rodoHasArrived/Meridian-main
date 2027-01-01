using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityPrincipalFactorConsistencyTests
{
    private const StructuredCashFlowScenario Base = StructuredCashFlowScenario.Base;
    private static readonly DateTimeOffset FreshSource = KnownNovember1.AddDays(-1);

    [Theory]
    [InlineData(false, 1, 76_000, 874_000, 4_370)]
    [InlineData(true, 1, 76_000, 874_000, 4_370)]
    [InlineData(false, 5, 89_000, 861_000, 4_305)]
    [InlineData(true, 5, 89_000, 861_000, 4_305)]
    public async Task LiveAndCapturedProjection_UseTheSamePublishedBalance(
        bool withTimeline, int novemberDay, int paydown, int remainingFace, int monthlyInterest)
    {
        var known = KnownNovember1.AddDays(novemberDay - 1);
        var receipts = new InMemoryReceipts();
        var pool = Bond();
        var timeline = withTimeline ? CashFlowEngineShadowComparerTests.Timeline(pool) : null;
        var service = Service(Restated(), receipts, new FakeTimeProvider(known), timeline, FreshSource, pool);

        // The economic date stays in June so the projection includes both principal movements.
        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        receipts.Count.Should().Be(0);
        var context = new BondCalculationContext(AsOf, KnownAt: known, SecurityVersion: pool.Version);
        var evaluated = await service.EvaluateProjectionAsync(pool, Source() with { LastUpdatedUtc = FreshSource }, Base, context);
        receipts.Count.Should().Be(0);
        var captured = await service.CaptureProjectionAsync(BondId, Base, context);
        receipts.Count.Should().Be(1);
        captured!.Security.Version.Should().Be(1);
        captured.FactorObservations.Should().ContainSingle().Which.Factor.Should().Be(remainingFace / 1_000_000m);
        captured.Security.AssetSpecificTerms.GetProperty("factorScheduleEntries").GetArrayLength().Should().Be(2);

        foreach (var result in new[] { captured.Projection, evaluated.Projection, live! })
        {
            result.BlockedReason.Should().BeNull();
            result.Staleness.Should().Be(StructuredCashFlowStaleness.Fresh);
            result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
            var rows = result.Schedule.Where(row => row.PeriodDate >= KnownNovember1.AddMonths(-2)).ToArray();
            rows.Select(row => row.PeriodDate).Should().Equal(Enumerable.Range(-2, 5).Select(KnownNovember1.AddMonths));
            rows.Select(row => row.PrincipalAmount).Should().Equal(50_000m, paydown, 0m, 0m, remainingFace);
            rows.Select(row => row.InterestAmount).Should().Equal(5_000m, 4_750m, monthlyInterest, monthlyInterest, monthlyInterest);
            rows[1].InterestSegments.Should().ContainSingle().Which.ReferencePrincipal.Should().Be(950_000m);
            rows[2].InterestSegments.Should().ContainSingle().Which.ReferencePrincipal.Should().Be(remainingFace);
        }

        live!.FactorSchedule.Should().Equal(captured.Projection.FactorSchedule!);
        live.Schedule.Should().BeEquivalentTo(captured.Projection.Schedule, options => options.WithStrictOrdering());
        var current = await service.GetProjectionAsync(BondId, Base);
        current!.Schedule.Sum(row => row.PrincipalAmount).Should().Be(remainingFace);
        receipts.Count.Should().Be(1);
    }

    [Fact]
    public async Task CouponAmendment_ReusesOneFactorReadForAllTermPeriods()
    {
        var original = Bond();
        var terms = original.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        terms["fixedCouponRate"] = JsonSerializer.SerializeToElement(8m);
        var amended = original with
        {
            Version = 2,
            EffectiveFrom = KnownNovember1,
            AssetSpecificTerms = JsonSerializer.SerializeToElement(terms)
        };
        var reader = await TimelineAsync(original, amended);
        var store = Substitute.For<ISecurityFactorObservationStore>();
        var restatement = (await Restated().ListAsync(BondId)).Last();
        store.ListEffectiveAsync(BondId, KnownNovember5, Arg.Any<CancellationToken>()).Returns(new[] { restatement });
        var service = Service(store, clock: new FakeTimeProvider(KnownNovember5), timeline: reader, pool: amended);

        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);

        live!.BlockedReason.Should().BeNull();
        live.TermsPeriods!.Select(period => period.StreamVersion).Should().Equal(1L, 2L);
        live.FactorSchedule.Should().ContainSingle(point => point.AsOfDate == October && point.Factor == 0.861m);
        var rows = live.Schedule.TakeLast(4).ToArray();
        rows.Select(row => row.PrincipalAmount).Should().Equal(89_000m, 0m, 0m, 861_000m);
        // 6% through 1 November, then 8% on the same 861,000 balance.
        rows.Select(row => row.InterestAmount).Should().Equal(4_750m, 4_305m, 5_740m, 5_740m);
        store.ReceivedCalls().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedFactorInAnEarnedCoupon_CannotLoseOrDuplicatePrincipalBetweenTermPeriods(bool midCoupon)
    {
        var original = Bond();
        var terms = original.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        var schedule = new List<StructuredFactorScheduleEntry> { new(new DateOnly(2026, 1, 1), 1m) };
        if (midCoupon)
            schedule.Add(new(October.AddMonths(-1), 0.95m));
        var amendment = KnownNovember1.AddMonths(-2).AddDays(midCoupon ? 14 : 0);
        schedule.Add(new(DateOnly.FromDateTime(amendment.UtcDateTime), 0.90m));
        terms["factorScheduleEntries"] = JsonSerializer.SerializeToElement(schedule);
        var amended = original with
        {
            Version = 2,
            EffectiveFrom = amendment,
            AssetSpecificTerms = JsonSerializer.SerializeToElement(terms)
        };
        var reader = await TimelineAsync(original, amended);
        var service = Service(Restated(), clock: new FakeTimeProvider(KnownNovember5), timeline: reader, pool: amended);

        var result = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);

        // At the boundary, September's old 50k and October's new 39k leave 50k missing.
        // Inside the coupon, an additional 50k payment plus the old October 89k pays twice.
        result!.Schedule.Should().BeEmpty("a partially composed schedule would return {0} principal",
            result.Schedule.Sum(row => row.PrincipalAmount));
        result.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("principal");
        result.FactorSchedule.Should().BeNull();
    }

    [Theory]
    [InlineData("SemiAnnual", "Monthly", true)]
    [InlineData("Monthly", "SemiAnnual", false)]
    public async Task ShortLivedAmendment_OnlySelectedCouponsConstrainTheNextPrincipalChange(
        string frequency, string temporaryFrequency, bool mustReconcile)
    {
        var pool = Bond();
        var terms = pool.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        SecurityDetailDto Version(int number, DateTimeOffset start, string cadence)
        {
            terms["paymentFrequency"] = JsonSerializer.SerializeToElement(cadence);
            return pool with { Version = number, EffectiveFrom = start, AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
        }
        var original = Version(1, pool.EffectiveFrom, frequency);
        // No coupon starts during the ten days this intermediate version governs.
        var brief = Version(2, KnownNovember1.AddMonths(-2).AddDays(9), temporaryFrequency);
        terms["factorScheduleEntries"] = JsonSerializer.SerializeToElement(new[]
        {
            new { asOfDate = "2026-01-01", factor = 1m },
            new { asOfDate = "2026-09-01", factor = 0.95m },
            new { asOfDate = "2026-11-01", factor = 0.80m }
        });
        var latest = Version(3, brief.EffectiveFrom.AddDays(10), frequency);
        var reader = await TimelineAsync(original, brief, latest);
        var service = Service(Restated(), clock: new FakeTimeProvider(KnownNovember5), timeline: reader, pool: latest);
        var result = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        if (mustReconcile)
        {
            // The July–January coupon still owns the November payment.
            result!.Schedule.Should().BeEmpty("the mixed versions would pay {0}", result.Schedule.Sum(row => row.PrincipalAmount));
            result.BlockedReason.Should().Contain("principal");
            return;
        }

        result!.BlockedReason.Should().BeNull();
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
        result.Schedule.Single(row => row.PeriodDate == KnownNovember1).PrincipalAmount.Should().Be(61_000m);
    }

    private static async Task<ISecurityTermsValidTimeReader> TimelineAsync(params SecurityDetailDto[] versions)
    {
        var reader = Substitute.For<ISecurityTermsValidTimeReader>();
        var periods = new List<SecurityTermsValidTimeSegment>();
        for (var index = 0; index < versions.Length; index++)
        {
            var version = CashFlowEngineShadowComparerTests.Timeline(versions[index]);
            var period = (await version.GetTimelineAsync(BondId)).Single();
            periods.Add(period with { ValidTo = versions.ElementAtOrDefault(index + 1)?.EffectiveFrom });
        }
        reader.GetTimelineAsync(BondId, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(periods);
        return reader;
    }

    [Fact]
    public async Task PublishedFactor_CannotConvertAFixedBulletDepositToAFactoredInstrument()
    {
        var deposit = SecurityRecurringAccrualPolicyTests.Security();
        var row = (await Restated().ListAsync(BondId))[0] with
        {
            SecurityId = deposit.SecurityId,
            EffectiveDate = new DateOnly(2025, 12, 31),
            Factor = 0.8m
        };
        var clock = new FakeTimeProvider(KnownNovember1);
        var service = Service(new FixedObservations([row]), clock: clock, pool: deposit, updated: FreshSource);
        var control = await Service(null, clock: clock, pool: deposit).GetProjectionAsOfAsync(deposit.SecurityId, Base, AsOf);
        control!.Schedule.Single().PrincipalAmount.Should().Be(100_000m);
        var live = await service.GetProjectionAsOfAsync(deposit.SecurityId, Base, AsOf);
        var captured = await service.CaptureProjectionAsync(deposit.SecurityId, Base, new(AsOf, KnownAt: KnownNovember1));
        foreach (var result in new[] { live!, captured!.Projection })
        {
            result.Schedule.Should().BeEmpty("observations cannot change a deposit's principal to {0}",
                result.Schedule.Sum(row => row.PrincipalAmount));
            result.Blocker.Should().NotBeNull();
            result.Blocker!.Code.Should().Be("UnsupportedFactorObservations");
            StructuredCashFlowLedgerGate.IsPostable(result).Should().BeFalse();
        }
    }

    [Fact]
    public async Task SinkerMatchingPaymentCountsOnce_AndConflictingCorrectionBlocksBothPaths()
    {
        var pool = Bond();
        var terms = pool.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        terms["principalSchedule"] = JsonSerializer.SerializeToElement(new[]
        {
            new { paymentDate = "2026-09-01", amount = 50_000m },
            new { paymentDate = "2026-10-01", amount = 76_000m }
        });
        pool = pool with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
        var clock = new FakeTimeProvider(KnownNovember1);
        var service = Service(Restated(), clock: clock, pool: pool, updated: FreshSource,
            kind: StructuredCashFlowSourceKind.CalculatedSinker);

        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        live!.BlockedReason.Should().BeNull();
        live.Schedule.Where(row => row.PrincipalAmount > 0m).Select(row => row.PrincipalAmount)
            .Should().Equal(50_000m, 76_000m, 874_000m);

        clock.SetUtcNow(KnownNovember5);
        var corrected = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        var capture = await service.CaptureProjectionAsync(BondId, Base, new(AsOf, KnownAt: KnownNovember5));
        foreach (var result in new[] { corrected!, capture!.Projection })
        {
            result.Schedule.Should().BeEmpty();
            result.BlockedReason.Should().Contain("do not reconcile");
            StructuredCashFlowLedgerGate.IsPostable(result).Should().BeFalse();
        }
    }

    [Fact]
    public async Task RegisteredZeroCouponBond_ObservationReplacesTheSameContractualDate()
    {
        var original = Bond();
        var terms = original.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        terms["assetClassTermsVersion"] = JsonSerializer.SerializeToElement(1);
        terms["couponType"] = JsonSerializer.SerializeToElement("ZeroCoupon");
        terms["fixedCouponRate"] = JsonSerializer.SerializeToElement(0m);
        terms.Remove("rateUnit");
        var bond = original with { AssetClass = "Bond", AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
        var row = (await Restated().ListAsync(BondId)).Last() with { EffectiveDate = October.AddMonths(-1) };
        var service = Service(new FixedObservations([row]), clock: new FakeTimeProvider(KnownNovember5),
            updated: FreshSource, pool: bond);
        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        var capture = await service.CaptureProjectionAsync(BondId, Base, new(AsOf, KnownAt: KnownNovember5));
        foreach (var result in new[] { live!, capture!.Projection })
        {
            result.BlockedReason.Should().BeNull();
            result.Schedule.Where(point => point.PrincipalAmount != 0m).Select(point => point.PrincipalAmount)
                .Should().Equal(139_000m, 861_000m);
            result.Schedule.Sum(point => point.InterestAmount).Should().Be(0m);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(900, 900_000)]
    [InlineData(960, null)]
    public async Task ReplacementCanPayOffOrReviseUpwards_WithoutRestoringPreviouslyPaidFace(int thousandths, int? face)
    {
        // A correction from .874 to .90 is feasible, but .96 exceeds September's .95.
        var rows = await Restated().ListAsync(BondId);
        var store = new FixedObservations([rows[0], rows[1] with { Factor = thousandths / 1_000m }]);
        var service = Service(store, clock: new FakeTimeProvider(KnownNovember5), updated: FreshSource);
        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        var captured = await service.CaptureProjectionAsync(BondId, Base, new(AsOf, KnownAt: KnownNovember5));
        var quote = await QuotedPriceValuationModelTests.QuoteAtPar(Bond(), KnownNovember1, 1_000_000m, store, KnownNovember5);

        quote.MarketValue.Should().Be(face);
        foreach (var result in new[] { live!, captured!.Projection })
        {
            if (face is null)
            {
                result.BlockedReason.Should().Contain("factor increases");
                result.Schedule.Should().BeEmpty();
                continue;
            }

            result.BlockedReason.Should().BeNull();
            var october = result.Schedule.Single(row => row.PeriodDate == KnownNovember1.AddMonths(-1));
            october.PrincipalAmount.Should().Be(950_000m - face.Value);
            october.InterestAmount.Should().Be(4_750m);
            var remaining = result.Schedule.Where(row => row.PeriodDate >= KnownNovember1).ToArray();
            remaining.Sum(row => row.PrincipalAmount).Should().Be(face.Value);
            remaining.Sum(row => row.InterestAmount).Should().Be(face.Value * 0.015m);
        }
    }

    [Fact]
    public async Task NewlyReportedFactor_DoesNotRefreshAStaleSource()
    {
        var service = Service(Restated(), clock: new FakeTimeProvider(KnownNovember5));
        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        var captured = await service.CaptureProjectionAsync(BondId, Base, new(AsOf, KnownAt: KnownNovember5));

        foreach (var result in new[] { live!, captured!.Projection })
        {
            result.Schedule.Last().PrincipalAmount.Should().Be(861_000m);
            result.Staleness.Should().Be(StructuredCashFlowStaleness.Stale);
            StructuredCashFlowLedgerGate.IsPostable(result).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(StructuredCashFlowSourceKind.ClientProvided)]
    [InlineData(StructuredCashFlowSourceKind.MIAC)]
    public async Task UnavailableExternalSchedule_DoesNotReadFactorsOrInventPayments(StructuredCashFlowSourceKind kind)
    {
        var store = Substitute.For<ISecurityFactorObservationStore>();
        var service = Service(store, clock: new FakeTimeProvider(KnownNovember5), kind: kind);
        (await service.GetProjectionAsOfAsync(BondId, Base, AsOf)).Should().BeNull();
        store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ObservationReadFailure_DoesNotFallBackToContractualAmounts()
    {
        var store = Substitute.For<ISecurityFactorObservationStore>();
        store.ListEffectiveAsync(BondId, KnownNovember5, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<SecurityFactorObservationRecord>>(new IOException("Unavailable")));
        var service = Service(store, clock: new FakeTimeProvider(KnownNovember5));
        var read = () => service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        await read.Should().ThrowAsync<IOException>().WithMessage("Unavailable");
    }

    [Fact]
    public async Task WithoutPublishedFactors_ContractualScheduleIsUnchanged()
    {
        var clock = new FakeTimeProvider(KnownNovember5);
        var empty = await Service(new FixedObservations([]), clock: clock).GetProjectionAsOfAsync(BondId, Base, AsOf);
        var absent = await Service(null, clock: clock).GetProjectionAsOfAsync(BondId, Base, AsOf);
        empty.Should().BeEquivalentTo(absent);
        empty!.Schedule.Last().PrincipalAmount.Should().Be(950_000m);
        empty.Schedule.Single(row => row.PeriodDate == KnownNovember1).InterestAmount.Should().Be(4_750m);
    }

    [Fact]
    public async Task RecordingCutoffsAreInclusive_AndReplayNeverReadsTheCurrentStore()
    {
        var rows = await Restated().ListAsync(BondId);
        var receipts = new InMemoryReceipts();
        var clock = new FakeTimeProvider(rows[0].RecordedAt.AddTicks(-1));
        var service = Service(Restated(), receipts, clock);
        async Task<SecurityCashFlowCalculationReceipt> Check(DateTimeOffset cutoff, decimal face)
        {
            clock.SetUtcNow(cutoff);
            var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
            live!.Schedule.Last().PrincipalAmount.Should().Be(face);
            var captured = await service.CaptureProjectionAsync(BondId, Base, new(AsOf, KnownAt: cutoff));
            captured!.Projection.Schedule.Last().PrincipalAmount.Should().Be(face);
            return captured;
        }

        await Check(rows[0].RecordedAt.AddTicks(-1), 950_000m);
        var first = await Check(rows[0].RecordedAt, 874_000m);
        await Check(rows[1].RecordedAt.AddTicks(-1), 874_000m);
        var corrected = await Check(rows[1].RecordedAt, 861_000m);
        first.ContentSha256.Should().NotBe(corrected.ContentSha256);
        var original = await service.CaptureProjectionAsync(BondId, Base, first.Context);
        original!.ContentSha256.Should().Be(first.ContentSha256);

        var unused = Substitute.For<ISecurityFactorObservationStore>();
        var reopened = Service(unused, receipts, clock);
        foreach (var receipt in new[] { first, corrected })
        {
            var replay = await reopened.ReplayProjectionAsync(receipt.ContentSha256);
            replay!.BlockedReason.Should().BeNull();
            JsonSerializer.Serialize(replay.Schedule).Should().Be(JsonSerializer.Serialize(receipt.Projection.Schedule));
        }
        unused.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, 874_000, 4_370)]
    [InlineData(5, 861_000, 4_305)]
    public async Task NovemberClose_ExcludesTodaysInterestAndTiesRemainingPrincipalToPar(int day, int face, int interest)
    {
        var known = KnownNovember1.AddDays(day - 1);
        var pool = Bond();
        var factors = Restated();
        var service = Service(factors, clock: new FakeTimeProvider(known), updated: FreshSource);
        var quote = await QuotedPriceValuationModelTests.QuoteAtPar(pool, KnownNovember1, 1_000_000m, factors, known);
        quote.MarketValue.Should().Be(face);
        var live = await service.GetProjectionAsOfAsync(BondId, Base, KnownNovember1);
        live!.Schedule.Sum(row => row.PrincipalAmount).Should().Be(face);
        live.Schedule.Select(row => row.InterestAmount).Should().Equal(interest, interest, interest);

        var curve = ValuationTestSecurities.DiscountDefinition();
        var version = ValuationTestSecurities.Version(curve, October, (October, 1m), (October.AddYears(1), 1m));
        var dcf = new DiscountedCashFlowValuationModel(service,
            DiscountedCashFlowValuationModelTests.Curves(curve, version), NullLogger<DiscountedCashFlowValuationModel>.Instance);
        var close = await dcf.ValueAsync(new(BondId, KnownNovember1, Quantity: 1_000_000m, KnownAt: known), pool, default);
        close.IsBlocked.Should().BeFalse(string.Join(", ", close.Blockers.Select(item => item.Reason)));
        close.MarketValue.Should().BeApproximately(face + 2m * interest, 0.01m);
    }

    [Theory]
    [InlineData("late")]
    [InlineData("foreign")]
    [InlineData("duplicate")]
    [InlineData("negative")]
    [InlineData("above-par")]
    public async Task InvalidObservationSet_RefusesBothSchedules(string defect)
    {
        var row = (await Restated().ListAsync(BondId))[0];
        SecurityFactorObservationRecord[] invalid = defect switch
        {
            "late" => [row with { RecordedAt = KnownNovember1.AddTicks(1) }],
            "foreign" => [row with { SecurityId = Guid.NewGuid() }],
            "duplicate" => [row, row with { Factor = 0.8m }],
            "negative" => [row with { Factor = -0.1m }],
            _ => [row with { Factor = 1.01m }]
        };
        var store = Substitute.For<ISecurityFactorObservationStore>();
        store.ListEffectiveAsync(BondId, KnownNovember1, Arg.Any<CancellationToken>()).Returns(invalid);
        var service = Service(store, clock: new FakeTimeProvider(KnownNovember1), updated: FreshSource);
        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        var retained = await service.CaptureProjectionAsync(BondId, Base, new(AsOf, KnownAt: KnownNovember1));
        foreach (var projection in new[] { retained!.Projection, live! })
        {
            projection.Blocker!.Code.Should().Be("InvalidFactorObservations");
            projection.BlockedReason.Should().Contain("Factor observations");
            projection.Schedule.Should().BeEmpty();
            StructuredCashFlowLedgerGate.IsPostable(projection).Should().BeFalse();
        }
    }
}
