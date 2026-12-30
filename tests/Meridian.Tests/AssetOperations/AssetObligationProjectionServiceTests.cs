using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.SecurityMasterInterop;
using Meridian.Instruments.AssetOperations;

namespace Meridian.Tests.AssetOperations;

[Trait("Category", "Unit")]
public sealed class AssetObligationProjectionServiceTests
{
    // The due dates the obligation timeline's step functions give its events, through the public
    // BuildProjectedObligationEvents seam at fixed projection as-of dates: the next month start, the
    // next calendar-quarter start, one payment-frequency step clamped to the target month, and the
    // NAV statement cadence compounded quarterly from the retained NAV date. The end-of-range rows
    // pin where the steps throw (SCH-DEF-011).
    private static readonly Guid StepSecurityId = Guid.Parse("8b0c5d2e-41f7-4a3b-9e6d-2f1a7c9b4e05");
    private static readonly DateOnly StepAsOf = new(2026, 5, 31);

    [Fact]
    public void ProjectFromSecurityMaster_StructuredCredit_AppliesScheduledFactorToPrincipal()
    {
        // The record's factor exists ONLY in the typed factorScheduleEntries — no scalar
        // currentFactor. The Asset Operations projection must apply the as-of scheduled factor;
        // before the fix it received no factor at all and projected FULL principal (factor 1).
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 1_000_000m,
            couponOrIndex = "SOFR+250",
            maturity = "2031-06-15",
            factorScheduleEntries = new[]
            {
                new { asOfDate = "2020-01-01", factor = 0.9m },
                new { asOfDate = "2024-01-01", factor = 0.5m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.Amount.Should().Be(500_000m,
            "the outstanding principal must be scaled by the scheduled factor in effect (0.5), not projected at full face");
    }

    [Fact]
    public void ProjectFromSecurityMaster_StructuredCredit_ScheduledFactorSupersedesStaleScalar()
    {
        // The scalar currentFactor predates the newest schedule entry; the schedule's as-of factor
        // must win so amortized principal is not projected at the stale level.
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 1_000_000m,
            couponOrIndex = "SOFR+250",
            currentFactor = 0.8m,
            maturity = "2031-06-15",
            factorScheduleEntries = new[]
            {
                new { asOfDate = "2024-01-01", factor = 0.25m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.Amount.Should().Be(250_000m,
            "the as-of scheduled factor supersedes the stale scalar currentFactor");
    }

    [Fact]
    public void ProjectFromSecurityMaster_PaymentsReflectedByTheFactor_AreNotSubtractedAgain()
    {
        // The 0.8 factor (as of 2024-06-01) already reflects the 20 payment from 2024-03-01, so
        // seeding principal at 80 AND passing that entry to the projector would double-count it
        // (projecting 50 at maturity instead of 70). Only the 10 payment dated after the factor
        // still reduces the balance.
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 100m,
            couponOrIndex = "SOFR+250",
            maturity = "2031-06-15",
            factorScheduleEntries = new[]
            {
                new { asOfDate = "2024-06-01", factor = 0.8m },
            },
            principalSchedule = new object[]
            {
                new { paymentDate = "2024-03-01", amount = 20m },
                new { paymentDate = "2030-06-15", amount = 10m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var repayment = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "PrincipalRepayment").Subject;
        repayment.Amount.Should().Be(10m, "only the payment dated after the factor's as-of still applies");
        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.Amount.Should().Be(70m,
            "the pre-factor payment is already inside the 0.8 factor and must not be subtracted again");
    }

    [Fact]
    public void ProjectFromSecurityMaster_CompletedPaymentsAfterTheFactor_ReduceOpeningPrincipalInsteadOfProjecting()
    {
        // The 0.8 factor (as of 2026-01-01) predates the 2026-03-01 payment, but that payment has
        // ALREADY OCCURRED relative to the projection as-of (today). Projecting it again would
        // report a completed instalment as newly due and open a MissingEvidence variance against
        // it; instead it reduces the opening principal, and only the future payment projects.
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 100m,
            couponOrIndex = "SOFR+250",
            maturity = "2031-06-15",
            factorScheduleEntries = new[]
            {
                new { asOfDate = "2026-01-01", factor = 0.8m },
            },
            principalSchedule = new object[]
            {
                new { paymentDate = "2026-03-01", amount = 10m },
                new { paymentDate = "2030-06-15", amount = 10m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var repayment = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "PrincipalRepayment").Subject;
        repayment.DueDate.Should().Be(new DateOnly(2030, 6, 15),
            "the completed 2026-03-01 instalment must not re-project as newly due");
        repayment.Amount.Should().Be(10m);
        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.Amount.Should().Be(60m,
            "opening principal absorbs the completed post-factor payment (80 - 10) before the future 10 amortizes");
    }

    [Fact]
    public void ProjectFromSecurityMaster_NoFactor_CompletedPaymentsReduceOpeningPrincipal()
    {
        // With NO factor at all the balance starts at full face, but completed contractual
        // payments have still occurred: the 2026-03-01 instalment must reduce the opening
        // principal instead of re-projecting as newly due (which would also open a false
        // MissingEvidence variance), and only the future instalment projects.
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 100m,
            couponOrIndex = "SOFR+250",
            maturity = "2031-06-15",
            principalSchedule = new object[]
            {
                new { paymentDate = "2026-03-01", amount = 20m },
                new { paymentDate = "2030-06-15", amount = 10m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var repayment = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "PrincipalRepayment").Subject;
        repayment.DueDate.Should().Be(new DateOnly(2030, 6, 15),
            "the completed 2026-03-01 instalment must not re-project as newly due");
        repayment.Amount.Should().Be(10m);
        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.Amount.Should().Be(70m,
            "opening principal absorbs the completed 20 (100 - 20) before the future 10 amortizes");
    }

    [Fact]
    public void ProjectFromSecurityMaster_DatedScalarFactor_CompletedPaymentsAfterItReduceOpeningPrincipal()
    {
        // The scalar 0.8 currentFactor carries a retained factorDate of 2026-01-01: it is DATED
        // evidence, reflecting principal only through that date exactly like a schedule entry.
        // The completed 2026-03-01 instalment postdates it, so the opening principal must absorb
        // it (80 - 10); treating the dated scalar as current would leave the January balance
        // standing across February's completed payment and overstate the maturity flow.
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 100m,
            couponOrIndex = "SOFR+250",
            maturity = "2031-06-15",
            currentFactor = 0.8m,
            factorDate = "2026-01-01",
            principalSchedule = new object[]
            {
                new { paymentDate = "2026-03-01", amount = 10m },
                new { paymentDate = "2030-06-15", amount = 10m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var repayment = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "PrincipalRepayment").Subject;
        repayment.DueDate.Should().Be(new DateOnly(2030, 6, 15),
            "the completed 2026-03-01 instalment must not re-project as newly due");
        repayment.Amount.Should().Be(10m);
        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.Amount.Should().Be(60m,
            "opening principal absorbs the completed payment dated after the scalar factor's date (80 - 10) before the future 10 amortizes");
    }

    [Fact]
    public void ProjectFromSecurityMaster_ContradictoryOuterFactorDate_PrefersGovernedNestedDate()
    {
        // A profile-backed record carries the AUTHORITATIVE factorDate in its governed
        // profileFields; the envelope root retains a contradictory later pass-through copy. The
        // nested date must win: resolving the outer 2026-04-01 would make the completed
        // 2026-03-01 instalment appear already reflected by the 0.8 factor, overstating the
        // opening principal and the maturity flow (70 instead of 60).
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 100m,
            couponOrIndex = "SOFR+250",
            maturity = "2031-06-15",
            currentFactor = 0.8m,
            factorDate = "2026-04-01",
            profileFields = new
            {
                factorDate = "2026-01-01"
            },
            principalSchedule = new object[]
            {
                new { paymentDate = "2026-03-01", amount = 10m },
                new { paymentDate = "2030-06-15", amount = 10m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.Amount.Should().Be(60m,
            "the governed nested factorDate (2026-01-01) bounds the factor's evidence, so the completed 2026-03-01 payment reduces the opening principal");
    }

    [Fact]
    public void ProjectFromSecurityMaster_StructuredCredit_ZeroFactorProjectsNoPrincipal()
    {
        // Zero is a real factor — a fully amortized pool. Conflating it with a MISSING factor
        // (which falls back to 1) would project a full-face maturity flow and draftable ledger
        // support for a security with nothing outstanding.
        var security = MakeStructuredCredit(assetTerms: new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 1_000_000m,
            couponOrIndex = "SOFR+250",
            maturity = "2031-06-15",
            factorScheduleEntries = new[]
            {
                new { asOfDate = "2024-01-01", factor = 0m },
            }
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        detail.ProjectedCashFlows.Should().BeEmpty(
            "a fully amortized pool (factor 0) has no outstanding principal to project");
    }

    [Fact]
    public void ProjectFromSecurityMaster_StructuredCreditStrip_ProjectsNoPrincipal()
    {
        // Before the refusal the terms fallback paid the strip its full face at maturity.
        var security = MakeStructuredCredit(new
        {
            structuredCreditKind = "InterestOnly",
            tranche = "IO",
            originalFace = 1_000_000m,
            maturity = "2091-06-15"
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        detail.ProjectedCashFlows.Should().BeEmpty();
        detail.CashFlowProjectionRuns.Should().ContainSingle().Which.Blocker!.Code
            .Should().Be(SecurityStructuredCreditSupport.StripUnsupportedCode);
    }

    [Fact]
    public void ProjectFromSecurityMaster_StructuredCreditCoupon_IsNotMeasuredOnAssumedConventions()
    {
        static SecurityDetailDto Pool(object terms) => MakeStructuredCredit(terms);
        var withoutConventions = Pool(new { tranche = "A-1", originalFace = 1_000_000m, couponOrIndex = "6", maturity = "2091-06-15" });
        var stated = Pool(new
        {
            tranche = "A-1",
            originalFace = 1_000_000m,
            couponOrIndex = "6",
            maturity = "2091-06-15",
            issueDate = "2020-06-15",
            paymentFrequency = "Monthly",
            dayCount = "30/360"
        });

        var refused = new AssetObligationProjectionService().ProjectFromSecurityMaster(withoutConventions);
        var projected = new AssetObligationProjectionService().ProjectFromSecurityMaster(stated);

        refused.ProjectedCashFlows.Should().BeEmpty();
        refused.CashFlowProjectionRuns.Should().ContainSingle().Which.Blocker!.Code
            .Should().Be(SecurityStructuredCreditSupport.ConventionsMissingCode);
        projected.ProjectedCashFlows.Should().NotBeEmpty();
    }

    [Fact]
    public void ProjectFromSecurityMaster_CanonicalStructuredCreditRecord_ProjectsScheduledFactorPrincipal()
    {
        // The full stored path, not a hand-built DTO: the payload goes through the C# mapper into
        // the F# domain (which now persists maturity), is re-serialized by the canonical F#
        // serializer, and THAT document drives the projection. Before maturity became a persisted
        // structured-credit term, this path produced no cash flows at all, so the factor schedule
        // had no production effect for first-class records.
        var request = new CreateSecurityRequest(
            SecurityId: Guid.NewGuid(),
            AssetClass: "StructuredCredit",
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                displayName = "CLO 2024-1 A-1 canonical",
                currency = "USD"
            }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1_000_000m,
                couponOrIndex = "SOFR+250",
                maturity = "2031-06-15",
                factorScheduleEntries = new[]
                {
                    new { asOfDate = "2024-01-01", factor = 0.5m },
                }
            }),
            Identifiers:
            [
                new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, "CLO-CANON-1", true, new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero))
            ],
            EffectiveFrom: new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            SourceSystem: "asset-obligation-tests",
            UpdatedBy: "asset-obligation-tests",
            SourceRecordId: "clo-canonical",
            Reason: "Canonical structured-credit projection coverage");

        var result = SecurityMasterCommandFacade.Create(SecurityMasterMapping.ToCreateCommand(request));
        result.IsSuccess.Should().BeTrue(
            string.Join("; ", result.ErrorDetails.Select(error => $"[{error.Code}] {error.Message}")));
        using var canonicalTerms = JsonDocument.Parse(result.Snapshot!.AssetSpecificTermsJson);

        var security = new SecurityDetailDto(
            request.SecurityId,
            "StructuredCredit",
            SecurityStatusDto.Active,
            "CLO 2024-1 A-1 canonical",
            "USD",
            JsonSerializer.SerializeToElement(new { currency = "USD" }),
            canonicalTerms.RootElement.Clone(),
            [],
            [],
            1,
            new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            null);

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        var maturityFlow = detail.ProjectedCashFlows.Should()
            .ContainSingle(flow => flow.FlowType == "Maturity").Subject;
        maturityFlow.DueDate.Should().Be(new DateOnly(2031, 6, 15),
            "the persisted maturity term must anchor the canonical projection");
        maturityFlow.Amount.Should().Be(500_000m,
            "the scheduled factor must scale principal on the canonical stored path");
    }

    [Fact]
    public void ProjectFromSecurityMaster_Deposit_IsProjectedAsContractualScheduleFixedIncome()
    {
        // The catalog declares Deposit as ContractualSchedule, the same cash-flow behaviour as a
        // bond or CD; the old hand-written fixed-income list left it out, so a term deposit got no
        // projected maturity flow and no fixed-income obligations at all.
        var security = MakeSecurity("Deposit", "Meridian 12M Term Deposit", new
        {
            depositType = "Term",
            institutionName = "Meridian Bank",
            maturity = "2031-06-15",
            interestRate = 0.045m,
            isCallable = false
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        detail.ProjectedCashFlows.Should().Contain(flow => flow.FlowType == "Maturity");
        detail.TermsObligationsTimeline!.Events.Should().Contain(evt => evt.EventKind == "CorporateActionCheckpoint");
        detail.TermsObligationsTimeline.Events.Should().NotContain(evt => evt.EventKind == "TrusteeReport",
            "trustee reports are a factor-amortizing obligation, not a contractual-schedule one");
    }

    [Fact]
    public void ProjectFromSecurityMaster_Deposit_ReadsItsDeclaredFractionAndRefusesAnOutOfRangeLegacyValue()
    {
        // Deposit interestRate declares Fraction (SecurityRateFieldUnits, review D10 slice 4). The
        // fraction projects interest in the bond projector's percentage points; a legacy 4.5 written in
        // percentage points is outside the declared range and is not reinterpreted by its magnitude
        // (the retired heuristic converted it), so it projects no interest flows.
        static SecurityDetailDto Deposit(decimal interestRate) => MakeSecurity("Deposit", "Meridian 12M Term Deposit", new
        {
            depositType = "Term",
            institutionName = "Meridian Bank",
            maturity = "2091-06-15",
            interestRate,
            par = 1_000_000m,
            isCallable = false
        });

        var fraction = new AssetObligationProjectionService().ProjectFromSecurityMaster(Deposit(0.045m));
        var percentagePoints = new AssetObligationProjectionService().ProjectFromSecurityMaster(Deposit(4.5m));

        var interestFlows = fraction.ProjectedCashFlows.Where(static flow => flow.FlowType != "Maturity").ToList();
        interestFlows.Should().NotBeEmpty("a term deposit with a declared fractional rate accrues interest flows");
        percentagePoints.ProjectedCashFlows.Where(static flow => flow.FlowType != "Maturity")
            .Should().BeEmpty("an out-of-range legacy rate is flagged by the shared normalizer, not converted");
    }

    [Theory]
    [InlineData("Floating")]
    [InlineData("Step")]
    [InlineData("InflationLinked")]
    public void UndeclaredBondCouponDoesNotLookLikeADraftablePrincipalOnlyBond(string couponType)
    {
        var security = MakeSecurity("Bond", "Coupon needs evidence", new
        {
            couponType,
            maturity = "2091-06-15",
            par = 1_000_000m,
            paymentFrequency = "SemiAnnual"
        });
        var result = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);
        result.ProjectedCashFlows.Should().BeEmpty();
        var run = result.CashFlowProjectionRuns.Should().ContainSingle().Subject;
        run.Status.Should().Be("Blocked");
        run.Blocker!.Code.Should().Be("BondCouponScheduleRequired");
        result.LedgerProjections.Should().OnlyContain(row => row.Status == "ManualReview");
    }

    [Fact]
    public void ProjectFromSecurityMaster_NegativeDepositInterest_BlocksRatherThanProjectingPrincipalWithZeroInterest()
    {
        var security = MakeSecurity("Deposit", "Signed deposit", new
        {
            depositType = "Term",
            institutionName = "Synthetic Bank",
            maturity = "2091-06-15",
            interestRate = -0.005m,
            par = 1_000_000m,
            isCallable = false
        });

        var result = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        result.ProjectedCashFlows.Should().BeEmpty();
        result.CashFlowProjectionRuns.Should().ContainSingle().Which.Blocker
            .Should().Be(SecurityInterestSupport.NegativeInterestBlocker);
        result.CashFlowProjectionRuns.Single().Status.Should().Be("Blocked");
    }

    [Fact]
    public void ProjectFromSecurityMaster_PrivateCompanyEquity_ReceivesValuationReview_LikeOtherAlternatives()
    {
        // Ops-capable alternatives that no other branch owns (real estate, guarantees) always got a
        // quarterly valuation review; PrivateCompanyEquity shares that capability set in the
        // catalog and now receives it too, instead of being skipped because its name was not listed.
        var security = MakeSecurity("PrivateCompanyEquity", "Meridian Holdings Series B", new
        {
            issuer = "Meridian Holdings",
            shareClass = "Series B",
            round = "B",
            ownershipPercent = 4.5m
        });

        var detail = new AssetObligationProjectionService().ProjectFromSecurityMaster(security);

        detail.TermsObligationsTimeline!.Events.Should().Contain(evt => evt.EventKind == "ValuationReview");
        detail.TermsObligationsTimeline.Events.Should().NotContain(evt => evt.EventKind == "CustomProfileEvidenceReview",
            "custom-profile review belongs to classes that must carry a governed profile");
        detail.ProjectedCashFlows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("PrivateFund")]
    [InlineData("PartnershipInterest")]
    public void ProjectFromSecurityMaster_LegacyPrivateFundSpellings_ProjectLikePrivateFundInterest(string legacySpelling)
    {
        // The name-based predicate accepted these spellings; they are now catalog aliases of
        // PrivateFundInterest, so a subject still carrying one keeps its fund-interest obligations.
        var terms = new
        {
            gpSponsor = "Meridian Capital",
            strategy = "Buyout",
            vintage = 2024,
            commitment = 1_000_000m,
            fundedAmount = 250_000m,
            unfundedAmount = 750_000m,
            navDate = "2026-06-30"
        };

        var canonical = new AssetObligationProjectionService()
            .ProjectFromSecurityMaster(MakeSecurity("PrivateFundInterest", "Meridian Fund IV", terms));
        var legacy = new AssetObligationProjectionService()
            .ProjectFromSecurityMaster(MakeSecurity(legacySpelling, "Meridian Fund IV", terms));

        canonical.TermsObligationsTimeline!.Events.Should().NotBeEmpty();
        legacy.TermsObligationsTimeline!.Events.Select(static evt => evt.EventKind)
            .Should().Equal(canonical.TermsObligationsTimeline.Events.Select(static evt => evt.EventKind));
        legacy.TermsObligationsTimeline.Events.Should().NotContain(evt => evt.EventKind == "ValuationReview",
            "a fund interest is not routed through the structured-or-custom branch");
    }

    [Fact]
    public void BuildProjectedObligationEvents_FixedIncome_MonthlyCheckpointsFallOnTheNextMonthStart()
        => ProjectSteps("Bond", new { currentFactor = 0.98m, callDate = "2027-01-15" }, StepAsOf).Should().Equal(
            ("CorporateActionCheckpoint", Day(2026, 6, 1)),
            ("FactorUpdate", Day(2026, 6, 1)),
            ("CallPutReview", Day(2027, 1, 15)));

    [Theory]
    [Trait("Category", "KnownDefect")]
    [InlineData("{\"mandatoryPutDate\":\"2027-03-15\"}", "2027-03-15")]
    [InlineData("{\"preRefundDate\":\"2027-05-15\"}", "2027-05-15")]
    [InlineData("{\"preRefundDate\":\"2027-05-15\",\"mandatoryPutDate\":\"2027-03-15\"}", "2027-03-15")]
    [InlineData("{\"preRefundDate\":\"2027-05-15\",\"mandatoryPutDate\":\"2027-03-15\",\"callDate\":\"2027-07-15\"}", "2027-07-15")]
    [InlineData("{\"mandatoryPutDate\":\"2027-03-15\",\"callDate\":\"2026-01-15\"}", null)]
    public void BuildProjectedObligationEvents_FixedIncome_ScalarOptionDates_CurrentBehavior_AreConflatedIntoOneReview_SCH_DEF_012(
        string payloadJson, string? expected)
    {
        // SCH-DEF-012. TARGET: an issuer call, a mandatory put and a pre-refunding are separate events,
        // each on its own date, driven by declared call and put schedules. Today one CallPutReview is
        // raised from the first of callDate, mandatoryPutDate and preRefundDate that is present, so a
        // mandatory put is reported as the same review as a call, a later call hides an earlier
        // mandatory put, and a call date already past hides every other date.
        var reviews = ProjectSteps("Bond", JsonSerializer.Deserialize<JsonElement>(payloadJson), StepAsOf)
            .Where(static row => row.Kind == "CallPutReview")
            .ToArray();

        if (expected is null)
        {
            reviews.Should().BeEmpty("CURRENT defective behavior: the elapsed call date is the only date probed");
        }
        else
        {
            reviews.Should().Equal(("CallPutReview", ParseDay(expected)));
        }
    }

    [Fact]
    public void BuildProjectedObligationEvents_DirectLoan_CovenantTestOnTheNextQuarterStart_PaymentEventsOneFrequencyStepOut()
        => ProjectSteps(
                "DirectLoan",
                new
                {
                    paymentFrequency = "Monthly",
                    covenants = "Leverage <= 4.0x",
                    rateType = "Floating",
                    commitmentFeeRate = 0.005m,
                    maturityDate = "2030-06-30",
                },
                StepAsOf)
            .Should().Equal(
                ("CommitmentFee", Day(2026, 6, 30)),
                ("RateReset", Day(2026, 6, 30)),
                ("CovenantTest", Day(2026, 7, 1)),
                ("BorrowerNotice", Day(2030, 6, 20)));

    [Theory]
    [InlineData(null, "2026-08-31")]
    [InlineData("Monthly", "2026-06-30")]
    [InlineData("Quarterly", "2026-08-31")]
    [InlineData("Semi-Annual", "2026-11-30")]
    [InlineData("Annual", "2027-05-31")]
    [InlineData("Bullet", "2027-05-31")]
    [InlineData("12", "2026-06-30")]
    [InlineData("5", "2026-07-31")]
    [InlineData("weekly", "2026-08-31")]
    public void BuildProjectedObligationEvents_DirectLoan_RateResetIsOneLegacyFrequencyStepAfterTheAsOf(string? paymentFrequency, string expected)
        => ProjectSteps(
                "DirectLoan",
                new Dictionary<string, object?> { ["rateType"] = "Floating", ["paymentFrequency"] = paymentFrequency },
                StepAsOf)
            .Should().ContainSingle(static row => row.Kind == "RateReset")
            .Which.Date.Should().Be(ParseDay(expected), "blank and unknown spellings read as quarterly, and a month end clamps");

    [Theory]
    [InlineData("2025-05-31", "2026-08-28")]
    [InlineData("2026-05-31", "2026-08-31")]
    [InlineData("2026-09-30", "2026-09-30")]
    [InlineData(null, "2026-08-31")]
    public void BuildProjectedObligationEvents_PrivateFund_StatementsCompoundQuarterlyFromTheNavDate(string? navDate, string expected)
    {
        // 2025-05-31 compounds to 08-31, 11-30, 2026-02-28, 05-28 and 08-28: the February clamp
        // carries forward, where an anchored grid would give 2026-08-31. A NAV date after the as-of
        // is the statement date itself; without one the cadence starts at the as-of.
        var events = ProjectSteps(
            "PrivateFundInterest",
            new Dictionary<string, object?> { ["navDate"] = navDate, ["unfundedAmount"] = 750_000m },
            StepAsOf);

        events.Where(static row => row.Kind is "NavStatement" or "CapitalAccountStatement")
            .Should().Equal(("CapitalAccountStatement", ParseDay(expected)), ("NavStatement", ParseDay(expected)));
        events.Should().Contain(("UnfundedCommitmentReview", Day(2026, 7, 1)));
        events.Should().Contain(("CapitalCallEvidenceSlot", Day(2026, 6, 30)));
        events.Should().Contain(("DistributionEvidenceSlot", Day(2026, 6, 30)));
    }

    [Fact]
    public void BuildProjectedObligationEvents_StructuredCredit_MonthlyEvidenceOnTheNextMonthStart_ValuationReviewOnTheNextQuarterStart()
        => ProjectSteps("StructuredCredit", new { factorSchedule = "monthly-trustee" }, StepAsOf).Should().Equal(
            ("CollateralTape", Day(2026, 6, 1)),
            ("CorporateActionCheckpoint", Day(2026, 6, 1)),
            ("TrusteeReport", Day(2026, 6, 1)),
            ("FactorUpdate", Day(2026, 6, 1)),
            ("FactorUpdate", Day(2026, 6, 1)),
            ("ValuationReview", Day(2026, 7, 1)));

    [Theory]
    [InlineData("2024-02-29", "2024-03-01", "2024-04-01")]
    [InlineData("2026-01-01", "2026-02-01", "2026-04-01")]
    [InlineData("2026-03-31", "2026-04-01", "2026-04-01")]
    [InlineData("2026-04-01", "2026-05-01", "2026-07-01")]
    [InlineData("2026-12-31", "2027-01-01", "2027-01-01")]
    public void BuildProjectedObligationEvents_StructuredCredit_StepsFollowTheCalendarMonthAndQuarterStarts(
        string asOf, string nextMonthStart, string nextQuarterStart)
    {
        var monthStart = ParseDay(nextMonthStart);
        var events = ProjectSteps("StructuredCredit", new { factorSchedule = "monthly-trustee" }, ParseDay(asOf));

        events.Where(static row => row.Kind is "TrusteeReport" or "CollateralTape" or "FactorUpdate" or "CorporateActionCheckpoint")
            .Should().OnlyContain(row => row.Date == monthStart).And.HaveCount(5);
        events.Should().ContainSingle(static row => row.Kind == "ValuationReview").Which.Date.Should().Be(ParseDay(nextQuarterStart));
    }

    [Fact]
    public void BuildProjectedObligationEvents_CustomAsset_ReviewsFallOnTheNextQuarterStart()
        => ProjectSteps("CustomAsset", new { customProfileId = "specialized-holding" }, StepAsOf).Should().Equal(
            ("ObligationCloseEvidence", Day(2026, 7, 1)),
            ("CustomProfileEvidenceReview", Day(2026, 7, 1)),
            ("ValuationReview", Day(2026, 7, 1)));

    [Theory]
    [Trait("Category", "KnownDefect")]
    [InlineData("Bond", "{\"issuer\":\"Meridian\"}", "9999-11-30", "CorporateActionCheckpoint", "9999-12-01")]
    [InlineData("Bond", "{\"issuer\":\"Meridian\"}", "9999-12-01", null, null)]
    [InlineData("CustomAsset", "{\"customProfileId\":\"specialized-holding\"}", "9999-09-30", "ValuationReview", "9999-10-01")]
    [InlineData("CustomAsset", "{\"customProfileId\":\"specialized-holding\"}", "9999-10-01", null, null)]
    [InlineData("DirectLoan", "{\"paymentFrequency\":\"Annual\",\"rateType\":\"Floating\"}", "9998-12-31", "RateReset", "9999-12-31")]
    [InlineData("DirectLoan", "{\"paymentFrequency\":\"Annual\",\"rateType\":\"Floating\"}", "9999-01-01", null, null)]
    [InlineData("PrivateFundInterest", "{\"navDate\":\"9999-12-31\"}", "9999-09-30", "NavStatement", "9999-12-31")]
    [InlineData("PrivateFundInterest", "{\"navDate\":\"9999-12-31\"}", "9999-10-01", null, null)]
    public void BuildProjectedObligationEvents_StepPastTheLastRepresentableDate_CurrentBehavior_Throws_SCH_DEF_011(
        string assetClass, string payloadJson, string asOf, string? eventKind, string? expected)
    {
        // SCH-DEF-011. TARGET: a step with no representable date after the as-of omits its event, and
        // the timeline is built; it never throws. Each class's last as-of that still projects is
        // pinned beside its first as-of that throws. A private fund's boundary is its quarterly
        // review's: its statement cadence can fail only on reads the quarterly review already fails,
        // so the reflection sweep in LegacyOracleFidelityTests isolates the statement cadence.
        Func<(string Kind, DateOnly Date)[]> project =
            () => ProjectSteps(assetClass, JsonSerializer.Deserialize<JsonElement>(payloadJson), ParseDay(asOf));

        if (eventKind is null)
        {
            project.Should().ThrowExactly<ArgumentOutOfRangeException>(
                "CURRENT defective behavior: a step after the as-of falls past 9999-12-31 and throws");
        }
        else
        {
            project().Should().Contain((eventKind, ParseDay(expected!)));
        }
    }

    private static (string Kind, DateOnly Date)[] ProjectSteps(string assetClass, object terms, DateOnly projectionAsOf)
        => ProjectSteps(assetClass, JsonSerializer.SerializeToElement(terms), projectionAsOf);

    private static (string Kind, DateOnly Date)[] ProjectSteps(string assetClass, JsonElement payload, DateOnly projectionAsOf)
    {
        var subject = new AssetOperationSubjectDto(StepSecurityId, assetClass, "Obligation step pin", null, []);
        var terms = new AssetTermsVersionDto(
            Guid.Parse("5d7e9f10-2b3c-4d5e-8f60-718293a4b5c6"),
            StepSecurityId,
            1,
            "terms:1",
            projectionAsOf,
            DateTimeOffset.UnixEpoch,
            "SecurityMaster",
            StepSecurityId.ToString("D"),
            "Obligation step pin terms",
            payload);

        return AssetObligationProjectionService.BuildProjectedObligationEvents(subject, [terms], projectionAsOf, [])
            .Select(static row => (Kind: row.EventKind, Date: row.EffectiveDate))
            .ToArray();
    }

    private static DateOnly Day(int year, int month, int day) => new(year, month, day);

    private static DateOnly ParseDay(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static SecurityDetailDto MakeSecurity(string assetClass, string displayName, object assetTerms)
        => new(
            Guid.NewGuid(),
            assetClass,
            SecurityStatusDto.Active,
            displayName,
            "USD",
            JsonSerializer.SerializeToElement(new { currency = "USD" }),
            JsonSerializer.SerializeToElement(assetTerms),
            [],
            [],
            3,
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            null);

    private static SecurityDetailDto MakeStructuredCredit(object assetTerms)
        => new(
            Guid.NewGuid(),
            "StructuredCredit",
            SecurityStatusDto.Active,
            "CLO 2024-1 A-1",
            "USD",
            JsonSerializer.SerializeToElement(new { currency = "USD" }),
            JsonSerializer.SerializeToElement(assetTerms),
            [],
            [],
            3,
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            null);
}
