using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Backtesting.ContractualIncome;
using Meridian.Backtesting.EmbeddedOptions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage;
using NSubstitute;

namespace Meridian.Tests.Application;

public sealed class ContractualCashFlowPreviewTests
{
    private static readonly DateOnly Issue = new(2026, 1, 1);
    private static readonly DateTimeOffset Cutoff = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ContractualCashFlowRequest Request = new(Issue, Cutoff);
    private static SecurityDetailDto Security(Guid id) => new(id, "Bond", SecurityStatusDto.Active, "Test", "USD",
        JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new
        {
            // Review D10, slice 4: the coupon's unit is declared, never inferred from its magnitude.
            assetClassTermsVersion = 2,
            scheduleConventions = new { couponRateUnit = "Percent" },
            issueDate = "2026-01-01",
            maturity = "2027-01-01",
            par = 1000m,
            couponRate = 5m,
            paymentFrequency = "Quarterly",
            dayCount = "ACT/365"
        }), [], [], 1, new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null);

    // Digests captured with the pre-converter request contract at 518d72c6.
    [Theory]
    [InlineData(StructuredCashFlowScenario.Base, "6415b101a68fc6123a30228c0c977e76e76d926e2a65b328b5f19693ce7b9afc")]
    [InlineData(StructuredCashFlowScenario.Down200, "ff7056fbc9a318a734015a4b442ea743e142cbfebf9f1823508da89b68e25896")]
    public void Scenario_selection_preserves_retained_request_digests(
        StructuredCashFlowScenario scenario, string historicalDigest)
    {
        ContractualCashFlowEngine.Hash(Request with { RateScenario = scenario }).Should().Be(historicalDigest);
    }

    [Fact]
    public async Task Income_study_consumes_a_retained_security_preview_after_restart()
    {
        var id = Guid.NewGuid();
        var cutoff = new DateTimeOffset(2026, 1, 1, 16, 0, 0, TimeSpan.Zero);
        var request = Request with { KnowledgeCutoff = cutoff };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, cutoff, Arg.Any<CancellationToken>()).Returns(Security(id));
        var service = new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>());
        var result = await service.PreviewSecurityAsync(id, request);
        result!.Blockers.Should().BeEmpty();
        var run = new ContractualCashFlowRun(Guid.NewGuid(), ContractualCashFlowSubjectKinds.Security, id,
            cutoff, result.ResolvedContract!, request, result, "operator");

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var options = new StorageOptions { RootPath = directory.FullName };
            await new FileContractualCashFlowRunStore(options).SaveAsync(run);
            var listing = (await new FileContractualCashFlowRunStore(options).ListAsync(run.SubjectKind, id)).Single();
            listing.Failure.Should().BeNull();
            var curveId = Guid.NewGuid();
            SecurityCurvePointDto[] points = [new(Issue.AddYears(1), .96m)];
            var curve = new CashFlowCurveSnapshot(
                new(curveId, "USD", SecurityCurveKind.Discount, "USD", null, null, "Actual365",
                    SecurityCurveInterpolation.Linear, "synthetic", null, "test", cutoff),
                new(Guid.NewGuid(), curveId, "USD", 1, Issue, cutoff, cutoff, "synthetic", "test", points,
                    SecurityCurveRules.ContentSha256(Issue, points)));
            var study = new IncomeStudy(Issue, cutoff, Issue.AddYears(1), curve, 1000, 1, 1, IncomeObjective.CarryAndRoll);
            var outcome = IncomeStrategy.Evaluate(study, [new(listing.Run!, 1000, cutoff, "synthetic", 1)]);
            outcome.Decisions.Single().Units.Should().Be(1);
            outcome.Base.GrossReceipts.Should().HaveCount(4);
            outcome.Base.EndingValue.Should().BeApproximately(1050m, .00000003m);
            outcome.IsPostable.Should().BeFalse();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Embedded_option_study_exercises_the_retained_call_schedule()
    {
        var cutoff = new DateTimeOffset(2026, 1, 1, 16, 0, 0, TimeSpan.Zero);
        var request = Request with { KnowledgeCutoff = cutoff };
        async Task<EmbeddedOptionOffer> Offer(object[]? callSchedule)
        {
            var id = Guid.NewGuid();
            var security = Security(id) with
            {
                AssetSpecificTerms = JsonSerializer.SerializeToElement(new
                {
                    assetClassTermsVersion = 3,
                    scheduleConventions = new { couponRateUnit = "Percent" },
                    issueDate = "2026-01-01",
                    maturity = "2031-01-01",
                    par = 1000m,
                    couponRate = 6m,
                    paymentFrequency = "SemiAnnual",
                    dayCount = "30/360",
                    callSchedule
                })
            };
            var query = Substitute.For<ISecurityMasterQueryService>();
            query.GetRecordedByIdAsOfAsync(id, cutoff, Arg.Any<CancellationToken>()).Returns(security);
            var service = new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>());
            var result = await service.PreviewSecurityAsync(id, request);
            result!.Blockers.Should().BeEmpty();
            return new(new(Guid.NewGuid(), ContractualCashFlowSubjectKinds.Security, id, cutoff, result.ResolvedContract!, request, result, "operator"),
                1000, cutoff, "synthetic", 1, []);
        }

        var curveId = Guid.NewGuid();
        SecurityCurvePointDto[] points = [new(Issue.AddYears(5), .82m)];
        var curve = new CashFlowCurveSnapshot(
            new(curveId, "USD", SecurityCurveKind.Discount, "USD", null, null, "Actual365", SecurityCurveInterpolation.Linear, "synthetic", null, "test", cutoff),
            new(Guid.NewGuid(), curveId, "USD", 1, Issue, cutoff, cutoff, "synthetic", "test", points, SecurityCurveRules.ContentSha256(Issue, points)));
        var study = new EmbeddedOptionStudy(Issue, cutoff, Issue.AddYears(3), curve, 1000, 1, 1, EmbeddedOptionObjective.OptionAdjustedSpread,
            new(90, .03m, "synthetic"), [new("Down", [new(Issue.AddMonths(6), -200)])]);
        // Call schedules decode from terms version 3. An older stamp leaves them inert.
        var callable = await Offer([new { callDate = "2028-01-01", callPrice = 102m, exerciseStyle = "European", priceType = "Fixed" }]);
        var result = EmbeddedOptionStrategy.Evaluate(study, [callable, await Offer(null)]);

        result.Decisions.Single(d => d.Units == 1).Offer.Should().NotBe(callable);
        var redeemed = result.Decisions.Single(d => d.Offer == callable).Paths["Down"];
        redeemed.Exercise!.SettlementDate.Should().Be(new DateOnly(2028, 1, 1));
        redeemed.PerUnit.CashInterest.Should().Be(120);
        redeemed.PerUnit.RedemptionPremium.Should().Be(20);
        redeemed.PerUnit.ContractTermEffect.Should().BeNegative();
    }

    [Fact]
    public async Task Preview_uses_recorded_terms_cutoff_and_preserves_declared_percent_coupon_units()
    {
        var id = Guid.NewGuid();
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(Security(id));
        var service = new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>());
        var result = await service.PreviewSecurityAsync(id, Request);
        result.Should().NotBeNull();
        result!.Blockers.Should().BeEmpty();
        result.Events.Sum(e => e.CashInterest).Should().BeApproximately(50m, .00000003m);
        await query.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Assigned_provider_is_never_replaced_by_a_calculation_override()
    {
        var id = Guid.NewGuid();
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(Security(id));
        var sources = Substitute.For<ISecurityMasterCashFlowService>();
        sources.GetCashFlowSourceAsync(id, Arg.Any<CancellationToken>()).Returns(new SecurityCashFlowSourceDto(id, StructuredCashFlowSourceKind.MIAC, Cutoff, false, null, null));
        var service = new ContractualCashFlowPreviewService(query, sources);
        var result = await service.PreviewSecurityAsync(id, Request with { ContractOverride = ContractualCashFlowPreviewService.FromSecurity(Security(id)) });
        result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("AuthoritativeProviderAssigned");
        result.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Pinned_curve_recorded_after_the_cutoff_is_blocked()
    {
        var id = Guid.NewGuid();
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(Security(id));
        var curves = Substitute.For<ISecurityCurveStore>();
        var curveId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        curves.GetDefinitionAsync(curveId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveDefinitionDto(curveId, "benchmark", SecurityCurveKind.Discount, "USD", null, null,
            "Actual365", SecurityCurveInterpolation.Linear, "test", null, "test", Cutoff));
        curves.GetVersionByIdAsync(curveId, versionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(versionId, curveId, "benchmark", 1, Issue,
            Cutoff.AddDays(1), null, "test", "test", [new(Issue, 1m)], "fixture"));
        var service = new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>(), curves);
        var result = await service.PreviewSecurityAsync(id, Request with { CurvePins = [new("benchmark", curveId, versionId)] });
        result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("CurveOutsideCutoff");
    }

    [Fact]
    public async Task Missing_contractual_issue_date_is_not_replaced_by_record_effective_date()
    {
        var id = Guid.NewGuid();
        var security = Security(id) with { AssetSpecificTerms = JsonSerializer.SerializeToElement(new { maturity = "2027-01-01", par = 1000, couponRate = 5, paymentFrequency = "Quarterly", dayCount = "ACT/365" }) };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>()).PreviewSecurityAsync(id, Request);
        result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractInputsUnavailable");
    }

    [Fact]
    public async Task Foreign_currency_swap_leg_is_not_silently_reported_in_the_security_currency()
    {
        var id = Guid.NewGuid();
        var security = Security(id) with
        {
            AssetClass = "Swap",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                effectiveDate = "2026-01-01",
                maturityDate = "2027-01-01",
                legs = new[] { new { legId = "foreign", currency = "EUR", direction = "Pay", fixedRate = .03m,
                notional = 1000m, paymentFrequency = "Quarterly", dayCount = "ACT/365" } }
            })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>()).PreviewSecurityAsync(id, Request);
        result!.Blockers.Should().ContainSingle().Which.Message.Should().Contain("Cross-currency");
        result.Events.Should().BeEmpty();
    }

    [Theory]
    [InlineData("swapLegs")]
    [InlineData("cashFlowLegs")]
    [InlineData("LEGS")]
    public async Task Foreign_currency_swap_leg_alias_cannot_bypass_the_currency_refusal(string legContainer)
    {
        var id = Guid.NewGuid();
        var security = Security(id) with
        {
            AssetClass = "Swap",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["assetClassTermsVersion"] = 2,
                ["effectiveDate"] = "2026-01-01",
                ["maturityDate"] = "2027-01-01",
                [legContainer] = new[]
                {
                    new { legId = "foreign", currency = "EUR", direction = "Receive", fixedRate = .05m,
                        notional = 1000m, paymentFrequency = "Quarterly", dayCount = "ACT/365" }
                }
            })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>())
            .PreviewSecurityAsync(id, Request);

        result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractInputsUnavailable");
        result.Events.Should().BeEmpty("foreign leg cash cannot be relabeled as the security currency");
        result.ResolvedContract.Should().BeNull();
    }

    [Theory]
    [InlineData(true, "EUR")]
    [InlineData(true, "USD")]
    [InlineData(false, "USD")]
    public async Task Malformed_swap_leg_rows_cannot_shift_the_retained_currency_or_conventions(bool nullBeforeLeg, string currency)
    {
        var id = Guid.NewGuid();
        var leg = new
        {
            legId = "retained",
            currency,
            direction = "Receive",
            fixedRate = .05m,
            notional = 1000m,
            paymentFrequency = "Quarterly",
            dayCount = "ACT/365",
            scheduleConventions = new { couponRateUnit = "Percent", accrualAdjusted = false }
        };
        var security = Security(id) with
        {
            AssetClass = "Swap",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 2,
                effectiveDate = "2026-01-01",
                maturityDate = "2027-01-01",
                legs = nullBeforeLeg ? new object?[] { null, leg } : new object?[] { leg, null }
            })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>())
            .PreviewSecurityAsync(id, Request);

        result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractInputsUnavailable");
        result.Events.Should().BeEmpty("malformed retained legs cannot be skipped before pairing currency and rate conventions");
        result.ResolvedContract.Should().BeNull();
    }

    [Theory]
    [InlineData("swapLegs", 1, null)]
    [InlineData("swapLegs", 2, .5)]
    [InlineData("cashFlowLegs", 1, null)]
    [InlineData("cashFlowLegs", 2, .5)]
    [InlineData("LEGS", 1, null)]
    [InlineData("LEGS", 2, .5)]
    public async Task Same_currency_swap_leg_aliases_preserve_the_declared_rate_unit(string legContainer, int version, double? interest)
    {
        var id = Guid.NewGuid();
        var security = Security(id) with
        {
            AssetClass = "Swap",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["assetClassTermsVersion"] = version,
                ["effectiveDate"] = "2026-01-01",
                ["maturityDate"] = "2027-01-01",
                [legContainer] = new[]
                {
                    new { legId = "retained", currency = "USD", direction = "Receive", fixedRate = .05m,
                        notional = 1000m, paymentFrequency = "Quarterly", dayCount = "ACT/365",
                        scheduleConventions = new { couponRateUnit = "Percent", accrualAdjusted = false } }
                }
            })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>())
            .PreviewSecurityAsync(id, Request);

        if (interest is null)
        {
            // A version-1 row does not decode its leg block, so the 0.05 has no declared unit. It is
            // flagged rather than read as five percent (review D10, slice 4).
            result!.Blockers.Should().ContainSingle().Which.Code.Should().Be(RateUnitNormalizer.UndeclaredCode);
            result.Events.Should().BeEmpty();
            return;
        }

        result!.Blockers.Should().BeEmpty();
        result.ResolvedContract!.Currency.Should().Be("USD");
        result.Events.Sum(static item => item.CashInterest).Should().BeApproximately((decimal)interest.Value, .00000003m);
    }

    [Fact]
    public async Task A_retained_leg_array_with_no_object_rows_cannot_fall_back_to_a_scalar_stream()
    {
        var id = Guid.NewGuid();
        var security = Security(id) with
        {
            AssetClass = "Swap",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 2,
                effectiveDate = "2026-01-01",
                maturityDate = "2027-01-01",
                par = 1000m,
                couponRate = .05m,
                paymentFrequency = "Quarterly",
                dayCount = "ACT/365",
                legs = new object?[] { null, "invalid" }
            })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>())
            .PreviewSecurityAsync(id, Request);

        result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractInputsUnavailable");
        result.Events.Should().BeEmpty();
        result.ResolvedContract.Should().BeNull();
    }

    [Theory]
    [InlineData("profile", "EUR")]
    [InlineData("profile", "USD")]
    [InlineData("root", "EUR")]
    [InlineData("root", "USD")]
    [InlineData("common", "EUR")]
    [InlineData("common", "USD")]
    public async Task Retained_leg_currency_and_conventions_follow_the_resolvers_source_authority(string source, string currency)
    {
        var id = Guid.NewGuid();
        object Leg(string legId, string legCurrency, decimal fixedRate) => new
        {
            legId,
            currency = legCurrency,
            fixedRate,
            direction = "Receive",
            notional = 1000m,
            paymentFrequency = "Quarterly",
            dayCount = "ACT/365",
            scheduleConventions = new { couponRateUnit = "Percent", accrualAdjusted = false }
        };
        var selected = Leg("selected", currency, .05m);
        var shadow = Leg("shadow", currency == "USD" ? "EUR" : "USD", .08m);
        var terms = new Dictionary<string, object?>
        {
            ["assetClassTermsVersion"] = 2,
            ["effectiveDate"] = "2026-01-01",
            ["maturityDate"] = "2027-01-01",
            // An empty higher-priority array still allows the first populated alias/source.
            ["legs"] = source == "profile" ? new[] { shadow } : Array.Empty<object>()
        };
        if (source == "profile")
            terms["profileFields"] = new { swapLegs = new[] { selected } };
        else if (source == "root")
            terms["swapLegs"] = new[] { selected };
        var security = Security(id) with
        {
            AssetClass = "Swap",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(terms),
            CommonTerms = JsonSerializer.SerializeToElement(new { cashFlowLegs = new[] { source == "common" ? selected : shadow } })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>())
            .PreviewSecurityAsync(id, Request);

        if (currency == "EUR")
        {
            result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractInputsUnavailable");
            result.Events.Should().BeEmpty();
            result.ResolvedContract.Should().BeNull();
        }
        else
        {
            result!.Blockers.Should().BeEmpty();
            result.ResolvedContract!.Streams.Should().ContainSingle().Which.StreamId.Should().Be("selected");
            result.Events.Sum(static item => item.CashInterest).Should().BeApproximately(.5m, .00000003m);
        }
    }

    [Fact]
    public async Task Canonical_floating_bond_retains_declared_calendar_cap_and_exercise_stream_with_original_curve_metadata()
    {
        var id = Guid.NewGuid();
        var security = Security(id) with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 3,
                issueDate = "2026-01-01",
                maturity = "2027-01-01",
                par = 1000,
                couponType = "Floating",
                floatingIndex = "SOFR",
                paymentFrequency = "Quarterly",
                dayCount = "ACT/365",
                resetSchedule = new[] { new { resetDate = "2026-01-01", fixingRate = 1m } },
                capRate = 4m,
                floorRate = 1m,
                scheduleConventions = new { couponRateUnit = "Percent", paymentCalendars = new[] { "WEEKENDS" } },
                callSchedule = new[] { new { callDate = "2026-04-01", exerciseStyle = "European", callPrice = 100m } }
            })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var curves = Substitute.For<ISecurityCurveStore>();
        var curveId = Guid.NewGuid();
        var curveVersionId = Guid.NewGuid();
        var definition = new SecurityCurveDefinitionDto(curveId, "USD-SOFR", SecurityCurveKind.Forward, "USD", "SOFR", null, "Actual365",
            SecurityCurveInterpolation.Linear, "test", null, "test", Cutoff);
        curves.GetDefinitionAsync(curveId, Arg.Any<CancellationToken>()).Returns(definition);
        curves.GetVersionByIdAsync(curveId, curveVersionId, Arg.Any<CancellationToken>()).Returns(new SecurityCurveVersionDto(curveVersionId, curveId,
            "USD-SOFR", 1, Issue, Cutoff, null, "test", "test", [new(Issue, .08m), new(Issue.AddYears(1), .08m)], "fixture"));
        var calendars = new Meridian.Contracts.Calendars.StaticBusinessDayCalendarSource([Meridian.Contracts.Calendars.BusinessDayCalendars.WeekendsOnly]);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>(), curves, calendars)
            .PreviewSecurityAsync(id, Request with { CurvePins = [new("SOFR", curveId, curveVersionId)] });
        result!.Blockers.Should().BeEmpty();
        result.Events.Sum(e => e.CashInterest).Should().BeApproximately(1000m * .01m * 90 / 365 + 1000m * .04m * 275 / 365, .00000002m);
        result.Evidence.Curves.Single().Definition.Should().Be(definition);
        result.ResolvedContract!.Streams.Single().Conventions!.PaymentCalendars.Should().Equal("WEEKENDS");
        result.ExerciseEligibility.Single().StreamId.Should().Be(result.ResolvedContract.Streams.Single().StreamId);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task Swap_leg_conventions_change_economics_only_at_their_declaring_version(int? termsVersion, bool declared)
    {
        var id = Guid.NewGuid();
        var security = Security(id) with
        {
            AssetClass = "Swap",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = termsVersion,
                effectiveDate = "2026-01-01",
                maturityDate = "2027-01-01",
                legs = new[]
                {
                    new
                    {
                        legId = "fixed",
                        currency = "USD",
                        direction = "Receive",
                        fixedRate = .05m,
                        notional = 1000m,
                        paymentFrequency = "Quarterly",
                        dayCount = "ACT/365",
                        scheduleConventions = new { couponRateUnit = "Percent", accrualAdjusted = false }
                    }
                }
            })
        };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(id, Cutoff, Arg.Any<CancellationToken>()).Returns(security);
        var result = await new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>())
            .PreviewSecurityAsync(id, Request);

        if (!declared)
        {
            // A stray leg block on an unstamped or version-1 swap cannot change its retained economics,
            // and without it the 0.05 has no declared unit: it is flagged, not read as five percent.
            result!.Blockers.Should().ContainSingle().Which.Code.Should().Be(RateUnitNormalizer.UndeclaredCode);
            result.Events.Should().BeEmpty();
            return;
        }

        result!.Blockers.Should().BeEmpty();
        var stream = result.ResolvedContract!.Streams.Should().ContainSingle().Which;
        stream.FixedRate.Should().Be(.0005m);
        stream.Conventions!.IsEmpty.Should().BeFalse();
        result.Events.Sum(static item => item.CashInterest).Should().BeApproximately(.5m, .00000003m);
    }

    [Fact]
    public async Task Retained_swap_packet_replays_its_normalized_contract_after_the_source_mapping_is_corrected()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-cashflow-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            // A packet calculated before the source-version gate retained the already-converted
            // .05 percent rate. Replay must use that contract, never remap the source row as .05.
            var contract = new ContractualCashFlowContract(Issue, Issue.AddYears(1), "USD",
                [new("fixed", 1000m, 3, DayCountConvention.Actual365, .0005m,
                    Conventions: ScheduleConventionTerms.Empty with { CouponRateUnit = "Percent", AccrualAdjusted = false })]);
            var result = ContractualCashFlowEngine.Calculate(contract, Request, sourceVersion: "security:retained:version:1");
            var run = new ContractualCashFlowRun(Guid.NewGuid(), "Security", Guid.NewGuid(), Cutoff, contract, Request, result, "operator");
            var options = new StorageOptions { RootPath = root };
            await new FileContractualCashFlowRunStore(options).SaveAsync(run);

            var retained = await new FileContractualCashFlowRunStore(options).GetAsync(run.SubjectKind, run.SubjectId, run.RunId);
            ContractualCashFlowEngine.Verify(retained!).Should().BeTrue();
            var replayed = ContractualCashFlowEngine.Replay(retained!);
            replayed.Evidence.Should().BeEquivalentTo(result.Evidence);
            replayed.Events.Should().Equal(result.Events);
            replayed.Events.Sum(static item => item.CashInterest).Should().BeApproximately(.5m, .00000003m);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Replay_packet_survives_restart_refuses_changed_identity_and_detects_tampering()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-cashflow-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new StorageOptions { RootPath = root };
            var store = new FileContractualCashFlowRunStore(options);
            var contract = ContractualCashFlowPreviewService.FromSecurity(Security(Guid.NewGuid()));
            var result = ContractualCashFlowEngine.Calculate(contract, Request);
            var run = new ContractualCashFlowRun(Guid.NewGuid(), "Security", Guid.NewGuid(), Cutoff, contract, Request, result, "operator");
            await store.SaveAsync(run);
            var restarted = new FileContractualCashFlowRunStore(options);
            var retained = await restarted.GetAsync(run.SubjectKind, run.SubjectId, run.RunId);
            retained!.Result.Evidence.InputHash.Should().Be(run.Result.Evidence.InputHash);
            var retry = await restarted.SaveAsync(run with { RecordedAt = Cutoff.AddDays(1) });
            retry.RecordedAt.Should().Be(Cutoff);
            var changedRequest = Request with { Horizon = Issue.AddMonths(6) };
            var changed = run with { Request = changedRequest, Result = ContractualCashFlowEngine.Calculate(contract, changedRequest) };
            await restarted.Invoking(s => s.SaveAsync(changed)).Should().ThrowAsync<InvalidOperationException>();
            var path = Directory.GetFiles(root, "*.json", SearchOption.AllDirectories).Single();
            var tampered = run with { Result = result with { Events = result.Events.Select(e => e with { CashInterest = 999m }).ToArray() } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(tampered, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await restarted.Invoking(s => s.GetAsync(run.SubjectKind, run.SubjectId, run.RunId)).Should().ThrowAsync<InvalidDataException>();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Retained_runs_list_newest_first_after_restart_and_report_tampered_packets_without_staging_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-cashflow-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new StorageOptions { RootPath = root };
            var store = new FileContractualCashFlowRunStore(options);
            var subjectId = Guid.NewGuid();
            var contract = ContractualCashFlowPreviewService.FromSecurity(Security(subjectId));
            var result = ContractualCashFlowEngine.Calculate(contract, Request);
            var older = new ContractualCashFlowRun(Guid.NewGuid(), "Security", subjectId, Cutoff, contract, Request, result, "operator-a");
            var shocked = Request with { RateScenario = StructuredCashFlowScenario.Up200 };
            var newer = new ContractualCashFlowRun(Guid.NewGuid(), "Security", subjectId, Cutoff.AddHours(2), contract, shocked,
                ContractualCashFlowEngine.Calculate(contract, shocked), "operator-b");
            var otherSubject = new ContractualCashFlowRun(Guid.NewGuid(), "Security", Guid.NewGuid(), Cutoff, contract, Request, result, "operator-a");
            await store.SaveAsync(older);
            await store.SaveAsync(newer);
            await store.SaveAsync(otherSubject);
            (await store.ListAsync("Loan", subjectId)).Should().BeEmpty("a loan and a security never share retained runs");

            var tamperedId = Guid.NewGuid();
            var directory = Path.GetDirectoryName(Directory.GetFiles(root, older.RunId.ToString("N") + ".json", SearchOption.AllDirectories).Single())!;
            var tampered = older with { RunId = tamperedId, Result = result with { Events = result.Events.Select(e => e with { CashInterest = 999m }).ToArray() } };
            await File.WriteAllTextAsync(Path.Combine(directory, tamperedId.ToString("N") + ".json"), JsonSerializer.Serialize(tampered, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await File.WriteAllTextAsync(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json." + Guid.NewGuid().ToString("N") + ".tmp"), "{");

            var listed = await new FileContractualCashFlowRunStore(options).ListAsync("Security", subjectId);

            listed.Select(static l => l.RunId).Should().Equal(newer.RunId, older.RunId, tamperedId);
            listed[0].Run!.Request.RateScenario.Should().Be(StructuredCashFlowScenario.Up200);
            listed[2].Run.Should().BeNull();
            listed[2].Failure.Should().Contain("verification");
            var summary = ContractualCashFlowRunSummary.From(listed[0]);
            summary.Verified.Should().BeTrue();
            summary.Actor.Should().Be("operator-b");
            summary.RateScenario.Should().Be(StructuredCashFlowScenario.Up200);
            summary.EventCount.Should().Be(newer.Result.Events.Count);
            summary.TotalNetCash.Should().Be(newer.Result.Events.Sum(static e => e.NetCash));
            summary.OutputHash.Should().Be(newer.Result.Evidence.OutputHash);
            summary.Currency.Should().Be(contract.Currency);
            ContractualCashFlowRunSummary.From(listed[2]).Should().Match<ContractualCashFlowRunSummary>(s => !s.Verified && s.OutputHash == null && s.VerificationFailure != null);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
