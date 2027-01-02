using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition.Features;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Instruments;
using Microsoft.Extensions.DependencyInjection;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SecurityMasterQueryContract = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// ADR-034 consumer migration for calculated cash flows: each schedule row takes the terms valid at
/// its accrual start, consecutive economically-equal periods merge, and without a reader (or with a
/// single economic period) the projection is exactly the latest-terms projection.
/// </summary>
public sealed class SecurityMasterCashFlowValidTimeTests
{
    // The golden bond: par 1,000,000, annual 30/360, issued 2026-01-01. Four years gives four rows
    // whose accrual starts are 2026-01-01, 2027-01-01, 2028-01-01 and 2029-01-01.
    private static readonly DateOnly Maturity = new(2030, 1, 1);
    private static readonly DateTimeOffset IssueInstant = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AsOf = IssueInstant;

    [Fact]
    public async Task RegisteredBondModule_PreservesPrincipalCouponRoundingAndSourceEvidence()
    {
        var services = new ServiceCollection();
        InstrumentServiceRegistration.AddCashFlowEvidence(services);
        using var host = services.BuildServiceProvider();
        var registry = host.GetRequiredService<InstrumentProjectionRegistry>();
        var id = Guid.NewGuid();
        var latest = Definition(id, 7, couponRate: 5.123456785m);

        var projection = await Project(id, latest, reader: null, instruments: registry);

        projection!.BlockedReason.Should().BeNull();
        projection.SourceKind.Should().Be(StructuredCashFlowSourceKind.CalculatedBullet);
        projection.SourceLastUpdatedUtc.Should().Be(IssueInstant);
        projection.SecurityId.Should().Be(id);
        projection.AsOf.Should().Be(AsOf);
        projection.Schedule.Select(row => row.PeriodDate).Should().Equal(
            AsOf.AddYears(1), AsOf.AddYears(2), AsOf.AddYears(3), AsOf.AddYears(4));
        projection.Schedule.Select(row => row.InterestAmount).Should().AllBeEquivalentTo(51_234.5679m);
        projection.Schedule.Select(row => row.PrincipalAmount).Should().Equal(0m, 0m, 0m, 1_000_000m);
    }

    [Fact]
    public void SyntheticInstrument_UsesOnlyDeclaredCalculatedTreatmentsAndCannotChangeEvidence()
    {
        var services = new ServiceCollection();
        var synthetic = new SyntheticProjectionModule();
        services.AddSingleton<IInstrumentProjectionModule>(synthetic);
        InstrumentServiceRegistration.AddCashFlowEvidence(services);
        using var host = services.BuildServiceProvider();
        var registry = host.GetRequiredService<InstrumentProjectionRegistry>();
        var terms = SecurityMasterValidTimeQuery.ToDetail(Definition(Guid.NewGuid(), 7, 5m))
            with
        { AssetClass = synthetic.AssetClass };
        var request = new InstrumentProjectionInput(terms, StructuredCashFlowSourceKind.CalculatedBullet,
            StructuredCashFlowScenario.Base, StructuredCashFlowStaleness.Fresh, IssueInstant, AsOf, null,
            new Dictionary<string, SecurityForwardCurve>(), false);

        var result = registry.Project(request);
        result.Schedule.Should().ContainSingle().Which.PrincipalAmount.Should().Be(7m);
        result.SourceLastUpdatedUtc.Should().Be(IssueInstant);
        registry.Project(request with { SourceKind = StructuredCashFlowSourceKind.CalculatedSinker })
            .Blocker!.Code.Should().Be("UnsupportedInstrumentTreatment");
        registry.Project(request with { SourceKind = StructuredCashFlowSourceKind.ClientProvided })
            .Blocker!.Code.Should().Be("UnsupportedInstrumentTreatment");
        synthetic.CallCount.Should().Be(1);
        var ignored = registry.Project(request with { FactorObservations = [new(new DateOnly(2026, 9, 1), 0.95m)] });
        ignored.Blocker!.Code.Should().Be("InstrumentEvidenceMismatch");
        ignored.Schedule.Should().BeEmpty();
        synthetic.ChangeIdentity = true;
        registry.Project(request).Blocker!.Code.Should().Be("InstrumentEvidenceMismatch");
    }

    [Fact]
    public void Registration_RejectsCompetingCalculatorsAndAuthoritativeProviderClaims()
    {
        var module = new SyntheticProjectionModule();
        var duplicate = () => new InstrumentProjectionRegistry([module, module]);
        duplicate.Should().Throw<ArgumentException>().WithMessage("*Synthetic*");
        var invalid = () => new InstrumentProjectionRegistry([new SyntheticProjectionModule
        {
            SupportedSources = [StructuredCashFlowSourceKind.ClientProvided]
        }]);
        invalid.Should().Throw<ArgumentException>().WithMessage("*Synthetic*");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Calculator_UsesVersionedInputsAndRefusesMissingTerms(bool withTimeline, bool omitTerms)
    {
        var id = Guid.NewGuid();
        var latest = Definition(id, 7, 5m);
        var reader = withTimeline ? new FakeValidTimeReader(Segments((IssueInstant, latest))) : null;
        var module = new SyntheticProjectionModule { AssetClass = "Bond", OmitTerms = omitTerms };
        var result = await Project(id, latest, reader, instruments: new([module]));

        result.Should().NotBeNull();
        if (omitTerms)
        {
            result!.Blocker!.Code.Should().Be("InstrumentTermsMissing");
            result.Schedule.Should().BeEmpty();
        }
        else
        {
            result!.BlockedReason.Should().BeNull();
            result.Schedule.Should().ContainSingle().Which.PrincipalAmount.Should().Be(7m);
            result.TermsUsed.Should().NotBeNull();
        }
    }

    [Theory]
    [InlineData(StructuredCashFlowSourceKind.CalculatedSinker, "UnsupportedInstrumentTreatment")]
    [InlineData(StructuredCashFlowSourceKind.CalculatedBullet, "InstrumentReplayUnavailable")]
    public async Task NewCaptures_CannotSilentlyUseADifferentCalculator(StructuredCashFlowSourceKind source, string blocker)
    {
        var id = Guid.NewGuid();
        var detail = SecurityMasterValidTimeQuery.ToDetail(Definition(id, 7, 5m));
        var terms = detail with { AssetSpecificTerms = SecurityTermsEnvelope.StampDeclaredFormat(detail.AssetSpecificTerms) };
        var module = new SyntheticProjectionModule { AssetClass = terms.AssetClass };
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(id, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(id, source, IssueInstant, false, null, null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(terms);
        var service = new SecurityMasterCashFlowService(store, [], query, NullLogger<SecurityMasterCashFlowService>.Instance,
            instruments: new([module]));
        var context = new Meridian.Contracts.FixedIncome.BondCalculationContext(AsOf);

        var projection = await service.GetProjectionAsOfAsync(id, StructuredCashFlowScenario.Base, AsOf);
        var captured = await service.GetProjectionAsync(terms, StructuredCashFlowScenario.Base, context);
        var refusal = await service.GetProjectionBlockerAsync(terms, context);

        if (source == StructuredCashFlowSourceKind.CalculatedSinker)
            projection!.Blocker!.Code.Should().Be(blocker);
        else
            projection!.Schedule.Should().ContainSingle();
        captured!.Blocker!.Code.Should().Be(blocker);
        captured.Schedule.Should().BeEmpty();
        refusal!.Code.Should().Be(blocker);
    }

    private sealed class SyntheticProjectionModule : IInstrumentProjectionModule
    {
        public string AssetClass { get; init; } = "Synthetic";
        public bool OmitTerms { get; init; }
        public IReadOnlyCollection<StructuredCashFlowSourceKind> SupportedSources { get; init; } =
            [StructuredCashFlowSourceKind.CalculatedBullet];
        public int CallCount { get; private set; }
        public bool ChangeIdentity { get; set; }

        public StructuredCashFlowProjectionDto Project(InstrumentProjectionInput input)
        {
            CallCount++;
            return new(ChangeIdentity ? Guid.Empty : input.Security.SecurityId, input.SourceKind, input.Scenario,
                input.AsOf, [new(input.AsOf.AddYears(1), input.Security.Version, 0m, 0m)],
                input.Staleness, input.SourceLastUpdatedUtc,
                TermsUsed: OmitTerms ? null : StructuredCashFlowTermsResolver.Resolve(input.Security));
        }
    }

    [Fact]
    public async Task NoReader_ProjectsFromTheLatestTerms_WithoutTermsPeriods()
    {
        var id = Guid.NewGuid();
        var latest = Definition(id, 2, couponRate: 6m);

        var projection = await Project(id, latest, reader: null);

        projection!.BlockedReason.Should().BeNull();
        projection.TermsPeriods.Should().BeNull();
        projection.TermsCoverage.Should().BeNull();
        projection.Schedule.Should().HaveCount(4);
        projection.Schedule.Select(static row => row.InterestAmount).Should().AllBeEquivalentTo(60_000m,
            "without a reader every row uses the latest recorded 6% coupon");
    }

    [Fact]
    public async Task SingleEconomicPeriod_IsIdenticalToTheNoReaderProjection()
    {
        var id = Guid.NewGuid();
        var only = Definition(id, 1, couponRate: 5m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, only)));

        var baseline = await Project(id, only, reader: null);
        var withReader = await Project(id, only, reader);

        withReader!.TermsPeriods.Should().BeNull();
        withReader.TermsCoverage.Should().Be(new StructuredCashFlowTermsCoverage(IssueInstant, new DateOnly(2026, 1, 1), 0));
        withReader.BlockedReason.Should().Be(baseline!.BlockedReason);
        withReader.Schedule.Should().BeEquivalentTo(baseline.Schedule, options => options.WithStrictOrdering());
        withReader.Schedule.Select(static row => row.InterestAmount).Should().AllBeEquivalentTo(50_000m);
        reader.TimelineReads.Should().Be(1);
    }

    [Fact]
    public async Task CouponChangeMidLife_RowsBeforeTheChangeKeepTheOldCoupon_RowsFromItTakeTheNew()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var amended = Definition(id, 2, couponRate: 6m);
        var changeFrom = new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (changeFrom, amended)));

        var projection = await Project(id, amended, reader);

        projection!.BlockedReason.Should().BeNull();
        projection.Schedule.Select(static row => DateOnly.FromDateTime(row.PeriodDate.UtcDateTime)).Should().Equal(
            new DateOnly(2027, 1, 1), new DateOnly(2028, 1, 1), new DateOnly(2029, 1, 1), new DateOnly(2030, 1, 1));
        projection.Schedule.Select(static row => row.InterestAmount).Should().Equal(50_000m, 50_000m, 60_000m, 60_000m);
        projection.Schedule.Sum(static row => row.PrincipalAmount).Should().Be(1_000_000m, "principal is repaid once, at maturity");
        projection.TermsPeriods.Should().Equal(
            new StructuredCashFlowTermsPeriod(1, IssueInstant, changeFrom),
            new StructuredCashFlowTermsPeriod(2, changeFrom, null));
    }

    [Theory]
    [InlineData("Annual", "SemiAnnual")]
    [InlineData("SemiAnnual", "Annual")]
    public async Task FrequencyChangeMidPeriod_RefusesAnOverlapOrGap(string previous, string next)
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, 5m, frequency: previous);
        var amended = Definition(id, 2, 5m, frequency: next);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (IssueInstant.AddMonths(6), amended)));

        var projection = await Project(id, amended, reader);

        projection!.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("accrual");
        projection.Schedule.Should().BeEmpty();
        projection.TermsPeriods.Should().BeNull();
        projection.FactorSchedule.Should().BeNull();
    }

    [Fact]
    public async Task FrequencyChangeWithPriorPaymentFiltered_StillRejectsMissingFirstAccrual()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, 5m, frequency: "SemiAnnual");
        var amended = Definition(id, 2, 5m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (IssueInstant.AddMonths(6), amended)));

        var projection = await Project(id, amended, reader, asOf: IssueInstant.AddMonths(7));

        projection!.Schedule.Should().BeEmpty();
        projection.BlockedReason.Should().Contain("accrual").And.Contain("2026-08-01");
    }

    [Theory]
    [InlineData(2029)]
    [InlineData(2031)]
    public async Task AmendedMaturity_DoesNotOmitOrDuplicateRedemption(int year)
    {
        var id = Guid.NewGuid();
        var before = Definition(id, 1, 5m);
        var after = Definition(id, 2, 5m, maturity: new DateOnly(year, 1, 1));
        var reader = new FakeValidTimeReader(Segments((IssueInstant, before), (IssueInstant.AddMonths(42), after)));

        var projection = await Project(id, after, reader);

        projection!.Schedule.Should().BeEmpty();
        projection.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("maturity");
    }

    [Fact]
    public async Task FutureLegRevisionMissingNotional_RefusesCombiningPer100WithActualAmounts()
    {
        var id = Guid.NewGuid();
        var before = SwapDefinition(id, 1, true);
        var after = SwapDefinition(id, 2, true, notional: null);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, before), (IssueInstant.AddYears(2), after)));

        var projection = await Project(id, after, reader);

        projection!.Schedule.Should().BeEmpty();
        projection.LegSchedules.Should().BeNull();
        projection.BlockedReason.Should().Contain("per-100");
    }

    [Fact]
    public async Task MalformedEarlierPeriod_BlocksTheRepairedSecurityWithThePath()
    {
        var id = Guid.NewGuid();
        var malformed = SwapDefinition(id, 1, true, notional: 0m);
        var repaired = SwapDefinition(id, 2, true);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, malformed), (IssueInstant.AddYears(2), repaired)));

        var projection = await Project(id, repaired, reader);

        projection!.Blocker!.Code.Should().Be("InvalidEconomicSchedule");
        projection.BlockedReason.Should().StartWith("The terms valid from 2026-01-01 (version 1) cannot be projected: ")
            .And.Contain("legs[0].notional");
        projection.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData("omitted-instalment")]
    [InlineData("different-face")]
    [InlineData("omitted-factor")]
    public async Task RepricingCannotResetPreviouslyPaidPrincipal(string scenario)
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, 5m, frequency: "SemiAnnual");
        var amended = Definition(id, 2, 6m, frequency: "SemiAnnual");
        if (scenario == "omitted-factor")
        {
            original = StructuredCreditNote(id, 1, 5m);
            amended = StructuredCreditNote(id, 2, 6m);
            original = Change(original, "factorScheduleEntries", new[]
            {
                new { asOfDate = "2026-01-01", factor = 1m }, new { asOfDate = "2026-03-01", factor = .8m }
            });
        }
        else if (scenario == "omitted-instalment")
            original = Change(original, "principalSchedule", new[] { new { paymentDate = "2026-03-01", amount = 200_000m } });
        else
            amended = Change(amended, "par", 2_000_000m);

        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (IssueInstant.AddMonths(6), amended)));
        var projection = await Project(id, amended, reader);

        projection!.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("principal");
        projection.Schedule.Should().BeEmpty();
        projection.FactorSchedule.Should().BeNull();
    }

    [Fact]
    public async Task ForwardInstalment_LeavesPriorPrincipalHistoryIntact()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, 5m, frequency: "SemiAnnual");
        var amended = Change(Definition(id, 2, 6m, frequency: "SemiAnnual"), "principalSchedule",
            new[] { new { paymentDate = "2026-10-01", amount = 200_000m } });
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (IssueInstant.AddMonths(6), amended)));

        var projection = await Project(id, amended, reader);

        projection!.BlockedReason.Should().BeNull();
        projection.Schedule.Should().ContainSingle(row => row.PrincipalAmount == 200_000m);
        projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
    }

    private static SecurityEconomicDefinitionRecord Change(SecurityEconomicDefinitionRecord definition, string key, object value)
    {
        var fields = JsonSerializer.Deserialize<Dictionary<string, object>>(definition.LegacyAssetSpecificTerms!.Value)!;
        fields[key] = value;
        return definition with { LegacyAssetSpecificTerms = JsonSerializer.SerializeToElement(fields) };
    }

    [Fact]
    public async Task FrequencyChangeOnCommonBoundary_PreservesOnePrincipalAndOneCouponPerInterval()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, 5m);
        var amended = Definition(id, 2, 5m, frequency: "SemiAnnual");
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (IssueInstant.AddYears(2), amended)));

        var projection = await Project(id, amended, reader);

        projection!.BlockedReason.Should().BeNull();
        projection.Schedule.Select(r => r.InterestAmount).Should().Equal(50_000m, 50_000m, 25_000m, 25_000m, 25_000m, 25_000m);
        projection.Schedule.Sum(r => r.PrincipalAmount).Should().Be(1_000_000m);
    }

    [Fact]
    public async Task CurrencyChangeBetweenPeriods_RefusesCurrencylessAggregation()
    {
        var id = Guid.NewGuid();
        var previous = Definition(id, 1, 5m) with { Currency = "EUR" };
        var latest = Definition(id, 2, 6m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, previous), (IssueInstant.AddYears(2), latest)));

        var refused = await Project(id, latest, reader);

        refused!.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("currency");
        refused.Schedule.Should().BeEmpty();
    }

    [Fact]
    public async Task MeasuredCouponPaidOnAmendmentDate_KeepsItsOriginalPeriodRate()
    {
        var id = Guid.Parse("55b83918-6415-444b-98d9-3344f6890488");
        var before = StructuredCreditNote(id, 1, 5m);
        var after = StructuredCreditNote(id, 2, 6m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, before), (IssueInstant.AddYears(2), after)));

        var projection = await Project(id, after, reader);

        projection!.BlockedReason.Should().BeNull();
        var boundaryCoupon = projection.Schedule.Single(row => row.PeriodDate == IssueInstant.AddYears(2));
        boundaryCoupon.AccrualStart.Should().BeNull("this record uses the measured scalar coupon walk");
        boundaryCoupon.InterestMeasuredFrom.Should().Be(new DateOnly(2027, 1, 1));
        projection.Schedule.Select(row => row.InterestAmount).Should().Equal(50_000m, 50_000m, 60_000m, 60_000m);
        projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
        projection.TermsPeriods!.Select(period => period.StreamVersion).Should().Equal(1L, 2L);
    }

    [Fact]
    public async Task MissingEarlierRate_RefusesScheduleAndClearsLatestPrincipalFactors()
    {
        var id = Guid.Parse("62576968-7053-47cb-800b-37ead93bbac9");
        var incomplete = StructuredCreditNote(id, 1, null);
        var latest = StructuredCreditNote(id, 2, 6m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, incomplete), (IssueInstant.AddYears(2), latest)));
        var current = await Project(id, latest, reader: null);
        current!.BlockedReason.Should().BeNull();
        current.FactorSchedule.Should().ContainSingle();
        current.Schedule.Should().NotBeEmpty();

        var refused = await Project(id, latest, reader);

        refused!.BlockedReason.Should().Contain("version 1");
        refused.Schedule.Should().BeEmpty();
        refused.FactorSchedule.Should().BeNullOrEmpty();
    }

    private static SecurityEconomicDefinitionRecord StructuredCreditNote(Guid id, long version, decimal? coupon)
        => Definition(id, version, coupon ?? 0m) with
        {
            TypeName = "StructuredCredit",
            SubType = "StructuredCredit",
            LegacyAssetClass = "StructuredCredit",
            LegacyAssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                termsFormat = "flat",
                assetClassTermsVersion = 6,
                rateUnit = "Percent",
                issueDate = DateOnly.FromDateTime(IssueInstant.UtcDateTime),
                maturityDate = Maturity,
                par = 1_000_000m,
                fixedCouponRate = coupon,
                paymentFrequency = "Annual",
                dayCountConvention = "30/360",
                factorScheduleEntries = new[] { new { asOfDate = "2026-01-01", factor = 1m } }
            })
        };

    [Fact]
    public async Task CouponChangeInsideAnAccrualPeriod_AppliesFromTheNextAccrualStart()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var amended = Definition(id, 2, couponRate: 6m);
        // Valid from mid-way through the period that starts 2028-01-01: that row still accrues on the
        // terms valid at its accrual start, so the change first applies to the 2029-01-01 accrual.
        var changeFrom = new DateTimeOffset(2028, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, original), (changeFrom, amended)));

        var projection = await Project(id, amended, reader);

        projection!.BlockedReason.Should().BeNull();
        projection.Schedule.Select(static row => row.InterestAmount).Should().Equal(50_000m, 50_000m, 50_000m, 60_000m);
        projection.TermsPeriods.Should().HaveCount(2);
    }

    [Fact]
    public async Task RowsBeforeTheFirstValidFrom_UseTheFirstPeriod()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var amended = Definition(id, 2, couponRate: 6m);
        // The security was set up after issue: its first recorded valid-from is 2027-06-01.
        var firstValidFrom = new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var changeFrom = new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var reader = new FakeValidTimeReader(Segments((firstValidFrom, original), (changeFrom, amended)));

        var projection = await Project(id, amended, reader);

        projection!.BlockedReason.Should().BeNull();
        projection.Schedule.Should().HaveCount(4, "no row is dropped for predating the first valid-from");
        projection.TermsCoverage.Should().Be(new StructuredCashFlowTermsCoverage(firstValidFrom, new DateOnly(2026, 1, 1), 2));
        projection.Schedule.Select(static row => row.InterestAmount).Should().Equal(50_000m, 50_000m, 50_000m, 60_000m);
    }

    [Fact]
    public async Task IdentifierOnlyAmendment_IsOneEconomicPeriod()
    {
        var id = Guid.NewGuid();
        var original = Definition(id, 1, couponRate: 5m);
        var relabelled = Definition(id, 2, couponRate: 5m, cusip: "987654321");
        SecurityTermsValidTime.EconomicallyEqual(original, relabelled).Should().BeTrue("the fixture differs only in identifiers");
        var reader = new FakeValidTimeReader(Segments(
            (IssueInstant, original),
            (new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero), relabelled)));

        var baseline = await Project(id, relabelled, reader: null);
        var projection = await Project(id, relabelled, reader);

        projection!.TermsPeriods.Should().BeNull();
        projection.BlockedReason.Should().Be(baseline!.BlockedReason);
        projection.Schedule.Should().BeEquivalentTo(baseline.Schedule, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task AnUnprojectablePeriod_BlocksTheComposedProjection()
    {
        var id = Guid.NewGuid();
        // The earlier terms declare no coupon unit, so they cannot be projected on their own.
        var undeclared = Definition(id, 1, couponRate: 5m, declareUnit: false);
        var amended = Definition(id, 2, couponRate: 6m);
        var changeFrom = new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, undeclared), (changeFrom, amended)));

        var alone = await Project(id, undeclared, reader: null);
        alone!.BlockedReason.Should().NotBeNull("precondition: the undeclared-unit terms block on their own");

        var projection = await Project(id, amended, reader);

        projection!.Schedule.Should().BeEmpty();
        projection.BlockedReason.Should().StartWith("The terms valid from 2026-01-01 (version 1) cannot be projected: ");
        projection.TermsPeriods.Should().BeNull();
    }

    [Fact]
    public void MergeEconomicallyEqualPeriods_JoinsConsecutiveEqualPeriods_KeepingEarlierValidFromAndLaterState()
    {
        var id = Guid.NewGuid();
        var v1 = Definition(id, 1, couponRate: 5m);
        var v2 = Definition(id, 2, couponRate: 5m, cusip: "987654321");
        var v3 = Definition(id, 3, couponRate: 6m);
        var v4 = Definition(id, 4, couponRate: 5m);
        var d1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var d2 = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var d3 = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var d4 = new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // Supplied out of order: the merge orders by valid-from first.
        var timeline = Segments((d1, v1), (d2, v2), (d3, v3), (d4, v4)).Reverse().ToArray();

        var merged = SecurityMasterCashFlowService.MergeEconomicallyEqualPeriods(timeline);

        merged.Select(static segment => (segment.StreamVersion, segment.ValidFrom, segment.ValidTo)).Should().Equal(
            (2L, d1, (DateTimeOffset?)d3),
            (3L, d3, (DateTimeOffset?)d4),
            (4L, d4, (DateTimeOffset?)null));
        merged[0].Definition.Should().BeSameAs(v2, "the joined period keeps the later state");
        merged[2].Definition.Should().BeSameAs(v4, "equal economics that are not consecutive stay separate");
    }

    [Fact]
    public void MergeEconomicallyEqualPeriods_EmptyAndSingle_AreUnchanged()
    {
        SecurityMasterCashFlowService.MergeEconomicallyEqualPeriods([]).Should().BeEmpty();

        var single = Segments((IssueInstant, Definition(Guid.NewGuid(), 1, couponRate: 5m)));
        SecurityMasterCashFlowService.MergeEconomicallyEqualPeriods(single).Should().Equal(single);
    }

    [Fact]
    public async Task LegSetChangesBetweenTermPeriods_BlocksWithCompositionUnsupported()
    {
        // A swap restructured from one leg pair to another: the rows of different legs cannot be joined
        // into one schedule, so the composition refuses rather than mixing them.
        var id = Guid.NewGuid();
        var before = Definition(id, version: 1, couponRate: 5m);
        var after = Definition(id, version: 2, couponRate: 6m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, before), (new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero), after)));
        var service = Service(reader);
        var latest = SecurityMasterValidTimeQuery.ToDetail(after);

        var result = await service.ComposeValidTimeProjectionAsync(
            latest,
            LegProjection(id, "fixed-pay", "float-receive"),
            AsOf,
            detail => detail.Version == 1
                ? LegProjection(id, "fixed-pay", "float-receive")
                : LegProjection(id, "fixed-pay", "float-receive-sofr"),
            CancellationToken.None);

        result.Schedule.Should().BeEmpty();
        result.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("legs differ between term periods");
        result.TermsPeriods.Should().BeNull();
    }

    [Fact]
    public async Task SwapDirectionReversalWithStableLegIds_RefusesNetAndPerLegSchedules()
    {
        var id = Guid.Parse("d37ec610-fdb8-48e3-bf6e-c16fb3399858");
        var before = SwapDefinition(id, 1, receiveFirst: true);
        var latest = SwapDefinition(id, 2, receiveFirst: false);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, before), (IssueInstant.AddYears(2), latest)));
        var standalone = await Project(id, latest, reader: null);
        standalone!.BlockedReason.Should().BeNull();
        standalone.Schedule.Should().NotBeEmpty();
        var firstLeg = standalone.LegSchedules!.Single(leg => leg.LegId == "leg-a");
        firstLeg.Direction.Should().Be(CashFlowLegDirection.Pay);
        firstLeg.Schedule.Should().NotBeEmpty();

        var refused = await Project(id, latest, reader);

        refused!.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode);
        refused.Schedule.Should().BeEmpty();
        refused.LegSchedules.Should().BeNullOrEmpty();
        refused.TermsPeriods.Should().BeNull();

    }

    [Fact]
    public async Task SwapRepricing_SelectsAccrualIntervalsBeforeNettingByPaymentDate()
    {
        var id = Guid.NewGuid();
        var before = SwapDefinition(id, 1, receiveFirst: true);
        var latest = SwapDefinition(id, 2, receiveFirst: true, receiveRate: 0.05m);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, before), (IssueInstant.AddYears(2), latest)));

        var projection = await Project(id, latest, reader);

        projection!.BlockedReason.Should().BeNull();
        projection.LegSchedules!.Single(leg => leg.LegId == "leg-a").Schedule
            .Select(row => row.InterestAmount).Should().Equal(40_000m, 40_000m, 50_000m, 50_000m);
        projection.Schedule.Select(row => row.InterestAmount).Should().Equal(10_000m, 10_000m, 20_000m, 20_000m);
        projection.TermsCoverage!.RowsBeforeFirstValidFrom.Should().Be(0);
    }

    private static SecurityEconomicDefinitionRecord SwapDefinition(Guid id, long version, bool receiveFirst, decimal receiveRate = 0.04m, decimal? notional = 1_000_000m)
            => Definition(id, version, 0m) with
            {
                AssetClass = "Derivative",
                TypeName = "Swap",
                SubType = "Swap",
                LegacyAssetClass = "Swap",
                LegacyAssetSpecificTerms = JsonSerializer.SerializeToElement(new
                {
                    termsFormat = "flat",
                    assetClassTermsVersion = 4,
                    rateUnit = "Fraction",
                    effectiveDate = DateOnly.FromDateTime(IssueInstant.UtcDateTime),
                    maturityDate = Maturity,
                    legs = new[]
                    {
                        new { legId = "leg-a", legType = "Fixed", currency = "USD", direction = receiveFirst ? "Receive" : "Pay",
                            fixedRate = receiveRate, notional, paymentFrequency = "Annual", dayCount = "30/360" },
                        new { legId = "leg-b", legType = "Fixed", currency = "USD", direction = receiveFirst ? "Pay" : "Receive",
                            fixedRate = 0.03m, notional, paymentFrequency = "Annual", dayCount = "30/360" }
                    }
                })
            };

    [Fact]
    public async Task SameLegSetAcrossTermPeriods_ComposesEachLegByPeriod()
    {
        var id = Guid.NewGuid();
        var before = Definition(id, version: 1, couponRate: 5m);
        var after = Definition(id, version: 2, couponRate: 6m);
        var change = new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var reader = new FakeValidTimeReader(Segments((IssueInstant, before), (change, after)));
        var service = Service(reader);

        var result = await service.ComposeValidTimeProjectionAsync(
            SecurityMasterValidTimeQuery.ToDetail(after),
            LegProjection(id, ["fixed-pay", "float-receive"], interest: 6m),
            AsOf,
            detail => LegProjection(id, ["float-receive", "fixed-pay"], interest: detail.Version == 1 ? 5m : 6m),
            CancellationToken.None);

        result.BlockedReason.Should().BeNull();
        result.TermsPeriods.Should().HaveCount(2);
        result.LegSchedules.Should().HaveCount(2);
        foreach (var leg in result.LegSchedules!)
        {
            leg.Schedule.Select(static row => row.InterestAmount).Should().Equal(5m, 5m, 6m, 6m);
        }
    }

    private static SecurityMasterCashFlowService Service(ISecurityTermsValidTimeReader reader)
        => new(
            null,
            Substitute.For<ISecurityMasterCashFlowStore>(),
            Array.Empty<IStructuredCashFlowProvider>(),
            Substitute.For<SecurityMasterQueryContract>(),
            NullLogger<SecurityMasterCashFlowService>.Instance,
            validTime: reader);

    private static StructuredCashFlowProjectionDto LegProjection(Guid id, params string[] legIds)
        => LegProjection(id, legIds, interest: 5m);

    /// <summary>Annual rows on 2027-01-01 .. 2030-01-01, accruing from the prior anniversary.</summary>
    private static StructuredCashFlowProjectionDto LegProjection(Guid id, string[] legIds, decimal interest)
    {
        var rows = Enumerable.Range(2027, 4)
            .Select(year => new StructuredCashFlowScheduleEntry(
                new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero), 0m, interest, 1m)
            {
                AccrualStart = new DateOnly(year - 1, 1, 1),
                AccrualEnd = new DateOnly(year, 1, 1)
            })
            .ToArray();
        return new StructuredCashFlowProjectionDto(
            id,
            StructuredCashFlowSourceKind.CalculatedBullet,
            StructuredCashFlowScenario.Base,
            AsOf,
            rows,
            LegSchedules: legIds
                .Select(legId => new StructuredCashFlowLegSchedule(legId, CashFlowLegRateKind.Fixed, null, rows))
                .ToArray());
    }

    private static async Task<StructuredCashFlowProjectionDto?> Project(
        Guid id,
        SecurityEconomicDefinitionRecord latest,
        ISecurityTermsValidTimeReader? reader,
        DateTimeOffset? asOf = null,
        InstrumentProjectionRegistry? instruments = null)
    {
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        store.GetSourceAsync(id, Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowSourceDto(id, StructuredCashFlowSourceKind.CalculatedBullet, IssueInstant, false, null, null));
        var query = Substitute.For<SecurityMasterQueryContract>();
        // The projection row is the latest definition read the way the valid-time composition reads
        // every other period, so the only difference between periods is their terms.
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(SecurityMasterValidTimeQuery.ToDetail(latest));
        var service = new SecurityMasterCashFlowService(
            null,
            store,
            Array.Empty<IStructuredCashFlowProvider>(),
            query,
            NullLogger<SecurityMasterCashFlowService>.Instance,
            validTime: reader, instruments: instruments);

        return await service.GetProjectionAsOfAsync(id, StructuredCashFlowScenario.Base, asOf ?? AsOf);
    }

    private static SecurityEconomicDefinitionRecord Definition(
        Guid id,
        long version,
        decimal couponRate,
        string cusip = "123456789",
        bool declareUnit = true,
        string frequency = "Annual",
        DateOnly? maturity = null)
    {
        object terms = declareUnit
            ? new
            {
                issueDate = DateOnly.FromDateTime(IssueInstant.UtcDateTime),
                maturity = maturity ?? Maturity,
                par = 1_000_000m,
                couponRate,
                paymentFrequency = frequency,
                dayCountConvention = "30/360",
                assetClassTermsVersion = 2,
                scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent" }
            }
            : new
            {
                issueDate = DateOnly.FromDateTime(IssueInstant.UtcDateTime),
                maturity = maturity ?? Maturity,
                par = 1_000_000m,
                couponRate,
                paymentFrequency = frequency,
                dayCountConvention = "30/360",
                assetClassTermsVersion = 2
            };

        return new SecurityEconomicDefinitionRecord(
            id,
            "FixedIncome",
            null,
            "Bond",
            "Bond",
            null,
            null,
            SecurityStatusDto.Active,
            "Valid-time bond",
            "USD",
            Json("{}"),
            JsonSerializer.SerializeToElement(new { displayName = "Valid-time bond", currency = "USD" }),
            Json("{}"),
            Json("{}"),
            version,
            IssueInstant.AddYears(-1),
            null,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, cusip, true, IssueInstant.AddYears(-1))],
            "Bond",
            JsonSerializer.SerializeToElement(terms));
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
        public int TimelineReads { get; private set; }

        public Task<SecurityTermsValidTimeSegment?> GetValidAtAsync(
            Guid securityId, DateTimeOffset validAt, DateTimeOffset? knownAt = null, CancellationToken ct = default)
            => Task.FromResult(timeline.LastOrDefault(segment => segment.SecurityId == securityId && segment.ValidFrom <= validAt));

        public Task<IReadOnlyList<SecurityTermsValidTimeSegment>> GetTimelineAsync(
            Guid securityId, DateTimeOffset? knownAt = null, CancellationToken ct = default)
        {
            TimelineReads++;
            return Task.FromResult<IReadOnlyList<SecurityTermsValidTimeSegment>>(
                timeline.Where(segment => segment.SecurityId == securityId).ToArray());
        }
    }
}
