using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Instruments.AssetOperations;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Strategies;

public sealed class SecurityMasterAccountingEventServiceTests
{
    private static readonly Guid BondSecurityId = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
    private static readonly Guid BondPositionId = Guid.Parse("bbbbbbbb-2222-4222-8222-cccccccccccc");

    [Fact]
    public void Generate_AmbiguousUnidentifiedPosition_DoesNotBorrowTerms()
    {
        var request = CreateRequest();
        var first = request.Securities.Single();
        var result = new SecurityMasterAccountingEventService().Generate(request with
        {
            Securities = [first, first with { SecurityId = Guid.NewGuid() }],
            Positions = [request.Positions.Single() with { SecurityId = null }]
        });

        result.ExpectedEvents.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue => issue.Code == "SECURITY_ACCOUNTING_RULE_MISSING");
    }

    [Fact]
    public void Generate_SharedTicker_PreservesEachUnresolvedOccurrenceAndScopesEligibilityByAccount()
    {
        var request = CreateRequest();
        var first = request.Securities.Single();
        var second = first with { SecurityId = Guid.NewGuid() };
        var position = request.Positions.Single();
        var cash = new SecurityActualCashActivity("broker", null, position.AccountId, null,
            "bond1", 3000m, 0m, 3000m, request.PeriodEnd.AddDays(-1), "Income", "snapshot-1");
        var result = new SecurityMasterAccountingEventService().Generate(request with
        {
            Securities = [first, second],
            Positions =
            [
                position,
                position with { SecurityId = second.SecurityId, PositionId = Guid.NewGuid() },
                position with { AccountId = "other" }
            ],
            ActualActivity =
            [
                cash,
                cash with { CashAmount = 25m, IncomeAmount = 25m, EvidenceLink = "snapshot-2" },
                cash with { AccountId = "OTHER" }
            ]
        });

        result.Issues.Select(issue => issue.Code).Should().Equal(
            "ACCRUAL_ACTUAL_EVENT_MISSING", "ACCRUAL_ACTUAL_EVENT_MISSING",
            "ACCRUAL_EXPECTED_EVENT_MISSING", "ACCRUAL_EXPECTED_EVENT_MISSING");
        result.Issues.Should().OnlyContain(issue => issue.AccountId == position.AccountId);
        result.Issues[0].Reason.Should().Contain(first.SecurityId.ToString());
        result.Issues[1].Reason.Should().Contain(second.SecurityId.ToString());
        result.Issues.Skip(2).Select(issue => issue.EvidenceLink).Should().Equal("snapshot-1", "snapshot-2");
        result.Issues.Skip(2).Select(issue => issue.ActualAmount).Should().Equal(3000m, 25m);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Generate_SharedTicker_ResolvesOnlyUniqueAccountDayAndKeepsRejectedEvidence(int accounts)
    {
        var request = CreateRequest();
        var first = request.Securities.Single();
        var second = first with { SecurityId = Guid.Parse("cccccccc-2222-4222-8222-cccccccccccc") };
        var positions = new List<SecurityMasterAccountingPosition>();
        var rows = new List<SecurityActualCashActivity>();
        var january = request.PeriodEnd.AddDays(-1);
        var february = request.PeriodEnd;
        for (var i = 0; i < accounts; i++)
        {
            var position = request.Positions.Single() with { AccountId = $"acct-{i}" };
            positions.Add(position);
            positions.Add(position with { SecurityId = second.SecurityId, PositionId = Guid.NewGuid() });
            var cash = new SecurityActualCashActivity("broker", "first", $"ACCT-{i}", first.SecurityId,
                "bond1", 3000m, 0m, 3000m, january, "Income", "snapshot");
            rows.Add(cash);
            rows.Add(cash with { ExternalTransactionId = "second", SecurityId = second.SecurityId });
            rows.Add(cash with { ExternalTransactionId = "ambiguous", SecurityId = null });
            rows.Add(cash with { ExternalTransactionId = "wrong", SecurityId = BondPositionId });
            rows.Add(cash with { ExternalTransactionId = "unique", SecurityId = null, PayDate = february });
            rows.Add(cash with { ExternalTransactionId = "other-day", SecurityId = null, PayDate = february.AddDays(1) });
            rows.Add(cash with { ExternalTransactionId = "wrong-day", SecurityId = second.SecurityId, PayDate = february });
            rows.Add(cash with { ExternalTransactionId = "unknown", SecurityId = BondPositionId, PayDate = february });
        }

        var service = new SecurityMasterAccountingEventService();
        request = request with { Securities = [first, second], Positions = positions, ActualActivity = rows };
        var jan = service.Generate(request);
        var feb = service.Generate(request with
        {
            PeriodStart = february,
            PeriodEnd = february.AddMonths(1),
            Securities =
            [
                first with { FixedIncomeTerms = first.FixedIncomeTerms! with { NextCouponDate = february } },
                second with { FixedIncomeTerms = second.FixedIncomeTerms! with { NextCouponDate = february.AddDays(1) } }
            ]
        });

        foreach (var result in new[] { jan, feb })
        {
            result.Issues.Should().HaveCount(2 * accounts).And.OnlyContain(issue =>
                issue.Code == "ACCRUAL_EXPECTED_EVENT_MISSING" && issue.EvidenceLink == "snapshot" &&
                issue.ActualAmount == 3000m);
        }

        jan.Issues[0].Reason.Should().Contain("ambiguous");
        jan.Issues[1].Reason.Should().Contain("wrong");
        feb.Issues[0].Reason.Should().Contain("wrong-day");
        feb.Issues[1].Reason.Should().Contain("unknown");
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(10, 20)]
    public void Generate_CouponMatchesOccurrencesOncePerEventInInputOrder(int positions, int padding)
    {
        var date = new DateOnly(2026, 1, 31);
        var payment = new SecurityActualCashActivity("bank", "payment", "ACCT-1", BondSecurityId,
            "bond1", 1000m, 0m, 1000m, date, "Income");
        var rows = new List<SecurityActualCashActivity>
        {
            payment,
            payment with { AccountId = "other", CashAmount = 40m },
            payment,
            payment with { PayDate = date.AddDays(1), CashAmount = 50m },
            payment with { SecurityId = null },
            // The conflicting ID remains unmatched. The next day's payment belongs to February.
            payment with { SecurityId = Guid.Parse("11111111-2222-3333-4444-555555555555") }
        };
        rows.AddRange(Enumerable.Range(0, padding).Select(i => payment with { ExternalTransactionId = $"pad-{i}", Symbol = " ", SecurityId = null }));
        var request = CreateRequest(actualActivity: rows);
        request = request with { Positions = Enumerable.Repeat(request.Positions.Single(), positions).ToArray() };

        var issues = new SecurityMasterAccountingEventService().Generate(request).Issues;

        issues.Select(issue => issue.ActualAmount).Should().Equal(
            new decimal?[] { 40m, 1000m }.Concat(Enumerable.Repeat<decimal?>(1000m, padding)));
        issues[1].Reason.Should().Contain("11111111-2222-3333-4444-555555555555");
        issues.Should().OnlyContain(issue => issue.Code == "ACCRUAL_EXPECTED_EVENT_MISSING");
    }

    [Fact]
    public void Generate_DenseCashReportsWrongKindOnceAndIgnoresItWhenIncomeExists()
    {
        var principal = new SecurityActualCashActivity("bank", null, "acct-1", BondSecurityId,
            "BOND1", 100m, 100m, 0m, new DateOnly(2026, 1, 31), "Principal");
        var rows = Enumerable.Repeat(principal, 30).ToList();
        var request = CreateRequest(actualActivity: rows);
        request = request with { Positions = Enumerable.Repeat(request.Positions.Single(), 8).ToArray() };
        var service = new SecurityMasterAccountingEventService();

        var mismatch = service.Generate(request).Issues.Should().ContainSingle().Which;
        mismatch.Code.Should().Be("ACCRUAL_CLASSIFICATION_MISMATCH");
        mismatch.ActualAmount.Should().Be(3000m);

        rows.Add(principal with { Classification = "Income", PrincipalAmount = 0m, CashAmount = 3000m });
        service.Generate(request).Issues.Should().BeEmpty();
    }

    [Fact]
    public void Generate_IndexedCashPreservesDecimalOrderAcrossIdentityRoutes()
    {
        var row = new SecurityActualCashActivity("bank", null, "acct-1", BondSecurityId,
            null, decimal.MaxValue, 0m, decimal.MaxValue, new DateOnly(2026, 1, 31), "Income");
        // Concatenating the ID bucket before the symbol bucket would overflow before the reversal.
        var rows = new List<SecurityActualCashActivity>
        {
            row,
            row with { SecurityId = null, Symbol = "bond1", IncomeAmount = -decimal.MaxValue },
            row with { IncomeAmount = 3000.01m }
        };
        rows.AddRange(Enumerable.Range(0, 16).Select(i => row with { ExternalTransactionId = $"pad-{i}", PayDate = row.PayDate.AddDays(-1), CashAmount = 1m }));
        var request = CreateRequest(actualActivity: rows);
        request = request with { Positions = Enumerable.Repeat(request.Positions.Single(), 8).ToArray() };

        var issues = new SecurityMasterAccountingEventService().Generate(request).Issues;

        issues.Should().HaveCount(16).And.OnlyContain(issue => issue.Code == "ACCRUAL_EXPECTED_EVENT_MISSING");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Generate_CouponMatchesPreserveOccurrencesAndUnmatchedOrder(int accounts)
    {
        var request = CreateRequest();
        var positions = Enumerable.Range(0, accounts)
            .Select(i => request.Positions.Single() with { AccountId = $"acct-{i}" })
            .ToArray();
        var date = new DateOnly(2026, 1, 31);
        var rows = new List<SecurityActualCashActivity>();
        foreach (var position in positions)
        {
            var payment = new SecurityActualCashActivity(
                "custodian", "coupon", position.AccountId.ToUpperInvariant(), BondSecurityId,
                "bond1", 1_000m, 0m, 1_000m, date, "Income");
            var occurrence = position == positions[0] ? payment with { Symbol = null } : payment;
            rows.Add(occurrence);
            rows.Add(payment with { SecurityId = null });
            rows.Add(occurrence);
        }

        rows.Insert(1, rows[0] with { AccountId = "other", CashAmount = 40m });
        rows.Add(rows[0] with { PayDate = date.AddDays(-1), CashAmount = 50m });

        var result = new SecurityMasterAccountingEventService().Generate(
            request with { Positions = [positions[0], .. positions], ActualActivity = rows });

        result.ExpectedEvents.Count(e => e.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest)
            .Should().Be(accounts + 1);
        result.Issues.Select(issue => issue.Code).Should().Equal(
            "ACCRUAL_EXPECTED_EVENT_MISSING", "ACCRUAL_EXPECTED_EVENT_MISSING");
        result.Issues.Select(issue => issue.ActualAmount).Should().Equal(40m, 50m);
    }

    [Fact]
    public void Generate_FixedCouponBond_ShouldCreateAccrualAndBalancedJournalPreview()
    {
        var service = new SecurityMasterAccountingEventService();

        var result = service.Generate(CreateRequest(
            actualActivity:
            [
                new SecurityActualCashActivity(
                    SourceName: "custodian",
                    ExternalTransactionId: "custodian-coupon-1",
                    AccountId: "acct-1",
                    SecurityId: BondSecurityId,
                    Symbol: "BOND1",
                    CashAmount: 3_000m,
                    PrincipalAmount: 0m,
                    IncomeAmount: 3_000m,
                    PayDate: new DateOnly(2026, 1, 31),
                    Classification: "Income")
            ]));

        result.AccrualCalculations.Should().ContainSingle();
        var accrual = result.AccrualCalculations.Single();
        accrual.AccrualDays.Should().Be(31);
        accrual.AccruedAmount.Should().Be(509.59m);

        result.ExpectedEvents.Should().Contain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.AccrueInterestIncome &&
            item.IncomeAmount == 509.59m &&
            item.Provenance.Contains(BondSecurityId.ToString("N"), StringComparison.Ordinal));
        result.JournalPreviews.Should().Contain(preview =>
            preview.ExpectedEventId == accrual.EventId &&
            preview.IsBalanced &&
            preview.RequiresOperatorApproval);
        result.Issues.Should().BeEmpty();
    }

    [Fact]
    public void Generate_FactorPaydown_ShouldRecognizePrincipalAtParNotCarryingPrice()
    {
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 1.00m,
                    CurrentFactor: 0.97m,
                    Source: "custodian-factor-file",
                    EvidenceLink: "evidence://factor/bond-2026-01",
                    SourceContentHash: "sha256:bond-factor-2026-01")
            ]);

        var result = service.Generate(request);

        var factorEvent = result.ExpectedEvents.Single(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
        factorEvent.PrincipalAmount.Should().Be(3_000m, "factor paydowns are expected at par, not at the bond carrying price");
        result.JournalPreviews.Single(preview => preview.ExpectedEventId == factorEvent.EventId)
            .Lines.Should().Contain(line => line.AccountName == "Cash" && line.Debit == 3_000m);
    }

    [Fact]
    public void Generate_FactorRowOnExclusivePeriodEnd_BelongsToTheNextPeriod()
    {
        // PeriodEnd is EXCLUSIVE (the production adapter supplies the next month's first day,
        // matching the coupon window). An adapter that supplies the full retained schedule must
        // not have a next-month-first-day observation generate the same paydown in two adjacent
        // runs — the row belongs to the NEXT period only.
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 2, 1),
                    PriorFactor: 1.00m,
                    CurrentFactor: 0.97m,
                    Source: "custodian-factor-file",
                    EvidenceLink: "evidence://factor/bond-2026-02",
                    SourceContentHash: "sha256:bond-factor-2026-02")
            ]);

        var result = service.Generate(request);

        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown,
            "a factor row dated on the exclusive period end belongs to the next period's run");
    }

    [Fact]
    public void Generate_ShortPosition_FailsClosedWithUnsupportedBreak()
    {
        // Position magnitudes are absolute, so a short run through the long-side generators would
        // manufacture positive interest-income, coupon-receipt, and principal-receipt events for a
        // liability. Until short-liability accounting exists the short fails closed: no events, no
        // previews — an explicit completeness break instead.
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            position: new SecurityMasterAccountingPosition(
                Symbol: "BOND1",
                SecurityId: BondSecurityId,
                AccountId: "acct-1",
                ParAmount: 100_000m,
                CarryingPrice: 0.94m,
                PositionId: BondPositionId)
            {
                IsShort = true
            },
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 1.00m,
                    CurrentFactor: 0.97m,
                    Source: "custodian-factor-file",
                    EvidenceLink: "evidence://factor/bond-2026-01",
                    SourceContentHash: "sha256:bond-factor-2026-01")
            ]);

        var result = service.Generate(request);

        result.ExpectedEvents.Should().BeEmpty("a short position must not generate long-side expected events");
        result.AccrualCalculations.Should().BeEmpty();
        result.JournalPreviews.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue => issue.Code == "SM_SHORT_POSITION_UNSUPPORTED");
    }

    [Fact]
    public void Generate_MortgageBackedFactorPaydown_ShouldUseSecurityMasterFactorSchedule()
    {
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            security: new SecurityMasterAccountingSecurity(
                BondSecurityId,
                "MBS1",
                "MortgageBackedSecurity",
                "USD",
                new SecurityFixedIncomeTerms(
                    CouponRate: 0m,
                    CouponType: "Fixed",
                    DayCountConvention: "ACT/365",
                    PaymentFrequencyPerYear: 12,
                    IssueDate: new DateOnly(2025, 1, 1),
                    MaturityDate: new DateOnly(2035, 1, 1),
                    AccrualStartDate: new DateOnly(2026, 1, 1),
                    CurrentFactor: 0.9625m,
                    OriginalFace: 100_000m,
                    CurrentFace: 96_250m,
                    RequiresFactorSchedule: true)
                { CouponRateUnit = RateUnit.Fraction },
                new SecurityAccountingRule("AvailableForSale", "GAAP")),
            position: new SecurityMasterAccountingPosition(
                Symbol: "MBS1",
                SecurityId: BondSecurityId,
                AccountId: "acct-1",
                ParAmount: 100_000m,
                CarryingPrice: 0.91m,
                PositionId: BondPositionId),
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 0.98m,
                    CurrentFactor: 0.9625m,
                    Source: "custodian-factor-file",
                    EvidenceLink: "factor-evidence-1",
                    SourceContentHash: "sha256:mbs-factor-2026-01")
            ]);

        var result = service.Generate(request);

        result.Issues.Should().NotContain(issue => issue.Code == "SM_UNSUPPORTED_ACCOUNTING_INSTRUMENT");
        var factorEvent = result.ExpectedEvents.Single(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
        factorEvent.Symbol.Should().Be("MBS1");
        factorEvent.PrincipalAmount.Should().Be(1_750m);
        factorEvent.Provenance.Should().Contain("factor-source:custodian-factor-file");
        factorEvent.EconomicEvent.Should().NotBeNull();
        factorEvent.EconomicEvent!.EvidenceLinks.Should().Equal("factor-evidence-1");
        factorEvent.ProjectionLineage!.ModelKey.Should().Be("mbs-factor-paydown");
        factorEvent.EvidenceLinks.Should().Equal("factor-evidence-1");
    }

    [Theory]
    [InlineData("CertificateOfDeposit")]
    [InlineData("Mbs")]
    [InlineData("AssetBackedSecurity")]
    [InlineData("FixedIncome")]
    public void Generate_ClassesTheCatalogPlacesInTheSlice_AreAccepted(string assetClass)
    {
        var service = new SecurityMasterAccountingEventService();

        var result = service.Generate(CreateRequest(security: CreateFixedCouponSecurity(assetClass)));

        result.Issues.Should().NotContain(issue => issue.Code == "SM_UNSUPPORTED_ACCOUNTING_INSTRUMENT");
    }

    [Theory]
    [InlineData("Loan")]
    [InlineData("AmortizingLoan")]
    [InlineData("DirectLoan")]
    [InlineData("Equity")]
    public void Generate_ClassesOutsideTheCatalogSlice_AreReportedUnsupported(string assetClass)
    {
        // Direct loans resolve through the catalog (Loan and AmortizingLoan are its aliases) to a
        // class with no accounting instrument class: they have their own projector and must not be
        // accrued here as if they were bonds, however a feed spells them.
        var service = new SecurityMasterAccountingEventService();

        var result = service.Generate(CreateRequest(security: CreateFixedCouponSecurity(assetClass)));

        result.Issues.Should().ContainSingle(issue => issue.Code == "SM_UNSUPPORTED_ACCOUNTING_INSTRUMENT");
        result.ExpectedEvents.Should().BeEmpty();
    }

    [Fact]
    public void Generate_FactorBasedSecurityWithoutSchedule_ShouldReturnMissingFactorScheduleIssue()
    {
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(security: new SecurityMasterAccountingSecurity(
            BondSecurityId,
            "BOND1",
            "Bond",
            "USD",
            new SecurityFixedIncomeTerms(
                CouponRate: 0.06m,
                CouponType: "Fixed",
                DayCountConvention: "ACT/365",
                PaymentFrequencyPerYear: 2,
                IssueDate: new DateOnly(2025, 1, 1),
                NextCouponDate: new DateOnly(2026, 1, 31),
                MaturityDate: new DateOnly(2030, 1, 1),
                AccrualStartDate: new DateOnly(2026, 1, 1),
                CurrentFactor: 0.97m,
                OriginalFace: 100_000m,
                CurrentFace: 97_000m,
                RequiresFactorSchedule: true)
            { CouponRateUnit = RateUnit.Fraction },
            new SecurityAccountingRule("AvailableForSale", "GAAP")));

        var result = service.Generate(request);

        result.Issues.Should().ContainSingle(issue =>
            issue.Code == "FACTOR_SCHEDULE_MISSING" &&
            issue.Severity == ReconciliationBreakSeverity.High);
        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
    }

    [Fact]
    public void Generate_FactorBasedSecurityWithPriorOnlySchedule_ShouldReturnStaleFactorIssue()
    {
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            security: new SecurityMasterAccountingSecurity(
                BondSecurityId,
                "MBS1",
                "MortgageBackedSecurity",
                "USD",
                new SecurityFixedIncomeTerms(
                    CouponRate: 0.03m,
                    CouponType: "Fixed",
                    DayCountConvention: "ACT/365",
                    PaymentFrequencyPerYear: 12,
                    IssueDate: new DateOnly(2025, 1, 1),
                    MaturityDate: new DateOnly(2035, 1, 1),
                    AccrualStartDate: new DateOnly(2026, 1, 1),
                    CurrentFactor: 0.97m,
                    OriginalFace: 100_000m,
                    CurrentFace: 97_000m,
                    RequiresFactorSchedule: true)
                { CouponRateUnit = RateUnit.Fraction },
                new SecurityAccountingRule("AvailableForSale", "GAAP")),
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2025, 12, 15),
                    PriorFactor: 1.00m,
                    CurrentFactor: 0.98m,
                    Source: "prior-month-factor-file",
                    EvidenceLink: "evidence://factor/prior-month",
                    SourceContentHash: "sha256:prior-month")
            ]);

        var result = service.Generate(request);

        result.Issues.Should().ContainSingle(issue =>
            issue.Code == "FACTOR_STALE" &&
            issue.Severity == ReconciliationBreakSeverity.High);
        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
    }

    [Fact]
    public void Generate_CouponCoverageGap_ShouldStillGenerateFactorPaydowns()
    {
        // A canonical StructuredCredit legitimately carries no coupon rate, day count, or payment
        // frequency: those coverage gaps gate COUPON accrual generation only. Factor paydowns are
        // principal events driven by the retained factor evidence alone — skipping them for
        // missing accrual inputs would silently drop principal events the schedule fully supports.
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            security: new SecurityMasterAccountingSecurity(
                BondSecurityId,
                "SCIO1",
                "MortgageBackedSecurity",
                "USD",
                new SecurityFixedIncomeTerms(
                    CouponRate: null,
                    CouponType: null,
                    DayCountConvention: null,
                    PaymentFrequencyPerYear: null,
                    CurrentFactor: 0.97m,
                    OriginalFace: 100_000m,
                    CurrentFace: 97_000m),
                new SecurityAccountingRule("AvailableForSale", "GAAP")),
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 1.00m,
                    CurrentFactor: 0.97m,
                    Source: "trustee-report",
                    EvidenceLink: "evidence://factor/scio-2026-01",
                    SourceContentHash: "sha256:scio-factor-2026-01")
            ]);

        var result = service.Generate(request);

        result.Issues.Should().Contain(issue => issue.Code == "SM_COUPON_TERMS_MISSING");
        result.ExpectedEvents.Should().Contain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown &&
            item.PrincipalAmount == 3_000m);
        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.AccrueInterestIncome);
    }

    [Fact]
    public void Generate_MissingAccountingRule_ShouldKeepFactorPaydownEventWithoutPreview()
    {
        // Valid factor evidence with NO accounting rule: the expected principal event still
        // surfaces (the retained evidence supports it) alongside the high-severity missing-rule
        // issue, but no journal preview is fabricated from an absent classification — previously
        // this dereferenced the null rule and crashed the reconciliation run.
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            security: new SecurityMasterAccountingSecurity(
                BondSecurityId,
                "BOND1",
                "Bond",
                "USD",
                new SecurityFixedIncomeTerms(
                    CouponRate: 0.06m,
                    CouponType: "Fixed",
                    DayCountConvention: "ACT/365",
                    PaymentFrequencyPerYear: 2,
                    IssueDate: new DateOnly(2025, 1, 1),
                    NextCouponDate: new DateOnly(2026, 1, 31),
                    MaturityDate: new DateOnly(2030, 1, 1),
                    AccrualStartDate: new DateOnly(2026, 1, 1),
                    CurrentFactor: 0.97m,
                    OriginalFace: 100_000m,
                    CurrentFace: 97_000m)
                { CouponRateUnit = RateUnit.Fraction },
                AccountingRule: null),
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 1.00m,
                    CurrentFactor: 0.97m,
                    Source: "custodian-factor-file",
                    EvidenceLink: "evidence://factor/bond-2026-01",
                    SourceContentHash: "sha256:bond-factor-2026-01")
            ]);

        var result = service.Generate(request);

        result.Issues.Should().Contain(issue => issue.Code == "SECURITY_ACCOUNTING_RULE_MISSING");
        var factorEvent = result.ExpectedEvents.Should().ContainSingle(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown).Subject;
        factorEvent.PrincipalAmount.Should().Be(3_000m);
        result.JournalPreviews.Should().NotContain(preview => preview.ExpectedEventId == factorEvent.EventId,
            "a journal preview needs the accounting rule's ledger classification");
    }

    [Fact]
    public void Generate_MissingTerms_ShouldReturnStructuredPostureIssues()
    {
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(security: new SecurityMasterAccountingSecurity(
            BondSecurityId,
            "BOND1",
            "Bond",
            "USD",
            FixedIncomeTerms: new SecurityFixedIncomeTerms(
                CouponRate: null,
                CouponType: "Fixed",
                DayCountConvention: null,
                PaymentFrequencyPerYear: null),
            AccountingRule: null));

        var result = service.Generate(request);

        result.ExpectedEvents.Should().BeEmpty();
        result.Issues.Select(issue => issue.Code).Should().Contain([
            "SECURITY_ACCOUNTING_RULE_MISSING",
            "SM_COUPON_TERMS_MISSING",
            "SM_DAY_COUNT_MISSING",
            "SM_PAYMENT_FREQUENCY_MISSING",
            "SM_ACCOUNTING_CLASSIFICATION_MISSING"
        ]);
    }

    [Fact]
    public void Generate_ExpectedCouponWithoutActualActivity_ShouldCreateMissingActualIssue()
    {
        var service = new SecurityMasterAccountingEventService();

        var result = service.Generate(CreateRequest());

        result.ExpectedEvents.Should().Contain(item => item.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest);
        result.Issues.Should().Contain(issue =>
            issue.Code == "ACCRUAL_ACTUAL_EVENT_MISSING" &&
            issue.ExpectedAmount == 3_000m);
    }

    [Fact]
    public void Generate_ActualPrincipalForCoupon_ShouldCreateClassificationMismatch()
    {
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            actualActivity:
            [
                new SecurityActualCashActivity(
                    SourceName: "custodian",
                    ExternalTransactionId: "custodian-row-1",
                    AccountId: "acct-1",
                    SecurityId: BondSecurityId,
                    Symbol: "BOND1",
                    CashAmount: 3_000m,
                    PrincipalAmount: 3_000m,
                    IncomeAmount: 0m,
                    PayDate: new DateOnly(2026, 1, 31),
                    Classification: "Principal")
            ]);

        var result = service.Generate(request);

        result.Issues.Should().ContainSingle(issue =>
            issue.Code == "ACCRUAL_CLASSIFICATION_MISMATCH" &&
            issue.ExpectedAmount == 3_000m &&
            issue.ActualAmount == 3_000m);
    }

    [Fact]
    public void Generate_CouponAndPrincipalOnDifferentDates_ShouldNotCrossMatchActualRows()
    {
        var service = new SecurityMasterAccountingEventService();
        var request = CreateRequest(
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 1.00m,
                    CurrentFactor: 0.97m,
                    Source: "custodian-factor-file",
                    EvidenceLink: "evidence://factor/bond-2026-01",
                    SourceContentHash: "sha256:bond-factor-2026-01")
            ],
            actualActivity:
            [
                new SecurityActualCashActivity(
                    SourceName: "custodian",
                    ExternalTransactionId: "custodian-principal-1",
                    AccountId: "acct-1",
                    SecurityId: BondSecurityId,
                    Symbol: "BOND1",
                    CashAmount: 3_000m,
                    PrincipalAmount: 3_000m,
                    IncomeAmount: 0m,
                    PayDate: new DateOnly(2026, 1, 20),
                    Classification: "Principal"),
                new SecurityActualCashActivity(
                    SourceName: "custodian",
                    ExternalTransactionId: "custodian-coupon-1",
                    AccountId: "acct-1",
                    SecurityId: BondSecurityId,
                    Symbol: "BOND1",
                    CashAmount: 3_000m,
                    PrincipalAmount: 0m,
                    IncomeAmount: 3_000m,
                    PayDate: new DateOnly(2026, 1, 31),
                    Classification: "Income")
            ]);

        var result = service.Generate(request);

        result.ExpectedEvents.Should().Contain(item => item.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest);
        result.ExpectedEvents.Should().Contain(item => item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
        result.Issues.Select(static issue => issue.Code).Should().NotContain([
            "ACCRUAL_CLASSIFICATION_MISMATCH",
            "FACTOR_PAYDOWN_CLASSIFICATION_MISMATCH",
            "ACCRUAL_AMOUNT_MISMATCH",
            "FACTOR_PAYDOWN_AMOUNT_MISMATCH"
        ]);
    }

    [Fact]
    public void Generate_FactorPaydown_ShouldKeepEventIdentityStableAcrossRunIds()
    {
        var service = new SecurityMasterAccountingEventService();
        var schedule = new SecurityFactorObservation(
            BondSecurityId,
            new DateOnly(2026, 1, 20),
            0.98m,
            0.9625m,
            "custodian-factor-file",
            "evidence://factor/mbs-2026-01",
            "sha256:stable-factor-row");
        var firstRequest = CreateRequest(factorSchedule: [schedule]);
        var secondRequest = firstRequest with { RunId = "different-reconciliation-run" };

        var first = service.Generate(firstRequest).ExpectedEvents.Single(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
        var second = service.Generate(secondRequest).ExpectedEvents.Single(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);

        second.EventId.Should().Be(first.EventId);
        second.IdempotencyKey.Should().Be(first.IdempotencyKey);
        second.EconomicEvent!.EventId.Should().Be(first.EconomicEvent!.EventId);
    }

    [Fact]
    public void Generate_IdentifiedPositionWithUnknownSecurityId_DoesNotBorrowAnotherListingsTerms()
    {
        // An IDENTIFIED position resolves by id or not at all: when its id has no accounting
        // record but another security shares the ticker, falling back to the symbol map would
        // generate accruals from the OTHER security's terms and accounting rule. The position must
        // surface the SECURITY_ACCOUNTING_RULE_MISSING completeness break instead.
        var service = new SecurityMasterAccountingEventService();
        var unknownSecurityId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var result = service.Generate(CreateRequest(
            position: new SecurityMasterAccountingPosition(
                Symbol: "BOND1",
                SecurityId: unknownSecurityId,
                AccountId: "acct-1",
                ParAmount: 100_000m,
                CarryingPrice: 0.94m,
                PositionId: BondPositionId)));

        result.ExpectedEvents.Should().BeEmpty(
            "an identified position with no matching accounting record must not borrow the same-ticker security's terms");
        result.Issues.Should().Contain(issue =>
            issue.Code == "SECURITY_ACCOUNTING_RULE_MISSING" &&
            issue.Severity == ReconciliationBreakSeverity.High);
    }

    [Fact]
    public void Generate_CouponOnExclusivePeriodEnd_BelongsToTheNextPeriod()
    {
        // The period end is EXCLUSIVE (the adapter supplies the next month's first day): a coupon
        // dated exactly on the boundary is the NEXT period's event, where the same date is that
        // run's PeriodStart. Emitting it here too would duplicate the expected cash event and
        // journal preview for every security paying on the first of a month.
        var service = new SecurityMasterAccountingEventService();
        var result = service.Generate(CreateRequest(security: new SecurityMasterAccountingSecurity(
            BondSecurityId,
            "BOND1",
            "Bond",
            "USD",
            new SecurityFixedIncomeTerms(
                CouponRate: 0.06m,
                CouponType: "Fixed",
                DayCountConvention: "ACT/365",
                PaymentFrequencyPerYear: 2,
                IssueDate: new DateOnly(2025, 1, 1),
                NextCouponDate: new DateOnly(2026, 2, 1),
                MaturityDate: new DateOnly(2030, 1, 1),
                AccrualStartDate: new DateOnly(2026, 1, 1),
                CurrentFactor: 1m)
            { CouponRateUnit = RateUnit.Fraction },
            new SecurityAccountingRule("AvailableForSale", "GAAP"))));

        result.ExpectedEvents.Should().Contain(item => item.EventKind == ExpectedAccountingEventKindDto.AccrueInterestIncome);
        result.ExpectedEvents.Should().NotContain(
            item => item.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest,
            "a coupon dated on the exclusive period end is emitted by the next period's run, not this one");
    }

    [Fact]
    public void Generate_UnchangedFactorWithoutDurablePosition_DoesNotRequireAPositionIdentity()
    {
        // An unchanged observation is factor COVERAGE — no principal moved, so there is no
        // paydown to attribute and no durable position identity to demand. A period whose only
        // observation is unchanged must not fail closed on FACTOR_PAYDOWN_POSITION_REQUIRED for
        // an event that does not exist.
        var result = new SecurityMasterAccountingEventService().Generate(CreateRequest(
            position: new SecurityMasterAccountingPosition(
                Symbol: "BOND1",
                SecurityId: BondSecurityId,
                AccountId: "acct-1",
                ParAmount: 100_000m,
                CarryingPrice: 0.94m,
                PositionId: null),
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 0.80m,
                    CurrentFactor: 0.80m,
                    Source: "trustee-report",
                    SourceContentHash: "sha256:unchanged-factor-no-position")
            ]));

        result.Issues.Should().NotContain(issue => issue.Code == "FACTOR_PAYDOWN_POSITION_REQUIRED",
            "coverage-only observations attribute nothing and need no position identity");
        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
    }

    [Fact]
    public void Generate_UnchangedFactorObservation_IsCoverageNotAPaydown()
    {
        // An observation whose factor equals its prior is the period's factor COVERAGE — no
        // principal moved. It must neither project a paydown nor fail closed on the evidence
        // requirement (this entry carries no evidence link, which for a REAL paydown is a
        // high-severity issue).
        var result = new SecurityMasterAccountingEventService().Generate(CreateRequest(
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    PriorFactor: 0.80m,
                    CurrentFactor: 0.80m,
                    Source: "trustee-report",
                    SourceContentHash: "sha256:unchanged-factor")
            ]));

        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
        result.Issues.Should().NotContain(issue => issue.Code == "FACTOR_PAYDOWN_EVIDENCE_REQUIRED",
            "a no-change observation has nothing to evidence");
        result.Issues.Should().NotContain(issue => issue.Code == "FACTOR_SCHEDULE_MISSING",
            "the unchanged observation still counts as the period's factor coverage");
    }

    [Fact]
    public void Generate_FactorPaydownWithoutEvidence_ShouldFailClosed()
    {
        var result = new SecurityMasterAccountingEventService().Generate(CreateRequest(
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    1m,
                    0.97m,
                    "custodian-factor-file",
                    SourceContentHash: "sha256:factor-row")
            ]));

        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
        result.Issues.Should().Contain(issue => issue.Code == "FACTOR_PAYDOWN_EVIDENCE_REQUIRED");
    }

    [Fact]
    public void Generate_FactorPaydownWithoutDurablePosition_ShouldFailClosed()
    {
        var result = new SecurityMasterAccountingEventService().Generate(CreateRequest(
            position: new SecurityMasterAccountingPosition(
                "BOND1",
                BondSecurityId,
                "acct-1",
                100_000m,
                0.94m),
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    1m,
                    0.97m,
                    "custodian-factor-file",
                    "evidence://factor/bond-2026-01",
                    "sha256:factor-row")
            ]));

        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown);
        result.Issues.Should().ContainSingle(issue => issue.Code == "FACTOR_PAYDOWN_POSITION_REQUIRED");
    }

    [Fact]
    public void Generate_MultipleFactorRows_ShouldAdvanceExpectedPositionVersionSequentially()
    {
        var projector = new RecordingFactorPaydownProjector();
        var result = new SecurityMasterAccountingEventService(projector).Generate(CreateRequest(
            position: new SecurityMasterAccountingPosition(
                "BOND1",
                BondSecurityId,
                "acct-1",
                100_000m,
                0.94m,
                BondPositionId,
                PositionVersion: 7),
            factorSchedule:
            [
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 15),
                    1m,
                    0.98m,
                    "custodian-factor-file",
                    "evidence://factor/bond-2026-01-a",
                    "sha256:factor-row-a"),
                new SecurityFactorObservation(
                    BondSecurityId,
                    new DateOnly(2026, 1, 20),
                    0.98m,
                    0.97m,
                    "custodian-factor-file",
                    "evidence://factor/bond-2026-01-b",
                    "sha256:factor-row-b")
            ]));

        result.ExpectedEvents.Count(item =>
            item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown).Should().Be(2);
        projector.Requests.Select(static request => request.PositionVersion).Should().Equal(7, 8);
        projector.Requests.Select(static request => request.ExpectedPositionVersion).Should().Equal(7, 8);
    }

    [Theory]
    [InlineData("Step")]
    [InlineData("InflationLinked")]
    [InlineData("SomeFutureStructure")]
    public void Generate_UnsupportedCouponStructure_BlocksWithTypedIssueInsteadOfSilentZero(string couponType)
    {
        // Step and inflation-linked coupons once passed coverage and then generated no coupon events
        // and no issue at all, which read as a plausible zero accrual for a coupon-bearing bond.
        var service = new SecurityMasterAccountingEventService();
        var fixedSecurity = CreateFixedCouponSecurity("Bond");
        var security = fixedSecurity with
        {
            FixedIncomeTerms = fixedSecurity.FixedIncomeTerms! with { CouponType = couponType }
        };

        var result = service.Generate(CreateRequest(security: security));

        result.AccrualCalculations.Should().BeEmpty();
        result.ExpectedEvents.Should().NotContain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.AccrueInterestIncome);
        result.Issues.Should().ContainSingle(issue =>
            issue.Code == SecurityMasterAccountingEventService.CouponStructureUnsupported
            && issue.Severity == ReconciliationBreakSeverity.High
            && issue.Reason.Contains(couponType, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Fixed")]
    [InlineData("fixed")]
    [InlineData("ZeroCoupon")]
    public void Generate_RecognizedCouponStructure_DoesNotRaiseUnsupportedStructureIssue(string couponType)
    {
        var service = new SecurityMasterAccountingEventService();
        var fixedSecurity = CreateFixedCouponSecurity("Bond");
        var security = fixedSecurity with
        {
            FixedIncomeTerms = fixedSecurity.FixedIncomeTerms! with { CouponType = couponType }
        };

        var result = service.Generate(CreateRequest(security: security));

        result.Issues.Should().NotContain(issue =>
            issue.Code == SecurityMasterAccountingEventService.CouponStructureUnsupported);
    }

    // Independent expectations for a JPY 6% ACT/365 semiannual bond, 100,000,001 face, accruing
    // 2026-01-01 -> 2026-02-01 (31 days):
    //   accrual = 100,000,001 x 0.06 x 31 / 365 = 509,589.046... -> JPY 509,589 (was 509,589.05)
    //   coupon  = 100,000,001 x 0.06 / 2        = 3,000,000.03  -> JPY 3,000,000 (was 3,000,000.03)
    // The custodian pays whole yen, so a cent-rounded expectation is a spurious reconciliation break.
    [Fact]
    public void Generate_JpyFixedCouponBond_ExpectsAccrualAndCouponInWholeYen()
    {
        var service = new SecurityMasterAccountingEventService();
        var security = new SecurityMasterAccountingSecurity(
            BondSecurityId,
            "BOND1",
            "Bond",
            "JPY",
            new SecurityFixedIncomeTerms(
                CouponRate: 0.06m,
                CouponType: "Fixed",
                DayCountConvention: "ACT/365",
                PaymentFrequencyPerYear: 2,
                IssueDate: new DateOnly(2025, 1, 1),
                NextCouponDate: new DateOnly(2026, 1, 31),
                MaturityDate: new DateOnly(2030, 1, 1),
                AccrualStartDate: new DateOnly(2026, 1, 1),
                CurrentFactor: 1m)
            { CouponRateUnit = RateUnit.Fraction },
            new SecurityAccountingRule("AvailableForSale", "GAAP"));
        var position = new SecurityMasterAccountingPosition(
            Symbol: "BOND1",
            SecurityId: BondSecurityId,
            AccountId: "acct-1",
            ParAmount: 100_000_001m,
            CarryingPrice: 0.94m,
            PositionId: BondPositionId);

        var result = service.Generate(CreateRequest(security: security, position: position));

        var accrual = result.AccrualCalculations.Should().ContainSingle().Subject;
        accrual.AccruedAmount.Should().Be(509_589m);
        accrual.Currency.Should().Be("JPY");
        result.ExpectedEvents.Should().Contain(item =>
            item.EventKind == ExpectedAccountingEventKindDto.ReceiveCashInterest && item.IncomeAmount == 3_000_000m);
        result.ExpectedEvents.Should().OnlyContain(item => decimal.Truncate(item.IncomeAmount) == item.IncomeAmount,
            "every expected JPY income amount is in whole yen");
    }

    private static SecurityMasterAccountingSecurity CreateFixedCouponSecurity(string assetClass)
        => new(
            BondSecurityId,
            "BOND1",
            assetClass,
            "USD",
            new SecurityFixedIncomeTerms(
                CouponRate: 0.06m,
                CouponType: "Fixed",
                DayCountConvention: "ACT/365",
                PaymentFrequencyPerYear: 2,
                IssueDate: new DateOnly(2025, 1, 1),
                NextCouponDate: new DateOnly(2026, 1, 31),
                MaturityDate: new DateOnly(2030, 1, 1),
                AccrualStartDate: new DateOnly(2026, 1, 1),
                CurrentFactor: 1m)
            { CouponRateUnit = RateUnit.Fraction },
            new SecurityAccountingRule("AvailableForSale", "GAAP"));

    private static SecurityMasterAccountingEventRequest CreateRequest(
        SecurityMasterAccountingSecurity? security = null,
        SecurityMasterAccountingPosition? position = null,
        IReadOnlyList<SecurityFactorObservation>? factorSchedule = null,
        IReadOnlyList<SecurityActualCashActivity>? actualActivity = null)
    {
        security ??= new SecurityMasterAccountingSecurity(
            BondSecurityId,
            "BOND1",
            "Bond",
            "USD",
            new SecurityFixedIncomeTerms(
                CouponRate: 0.06m,
                CouponType: "Fixed",
                DayCountConvention: "ACT/365",
                PaymentFrequencyPerYear: 2,
                IssueDate: new DateOnly(2025, 1, 1),
                NextCouponDate: new DateOnly(2026, 1, 31),
                MaturityDate: new DateOnly(2030, 1, 1),
                AccrualStartDate: new DateOnly(2026, 1, 1),
                CurrentFactor: 1m)
            { CouponRateUnit = RateUnit.Fraction },
            new SecurityAccountingRule("AvailableForSale", "GAAP"));

        return new SecurityMasterAccountingEventRequest(
            RunId: "run-accounting",
            PeriodStart: new DateOnly(2026, 1, 1),
            PeriodEnd: new DateOnly(2026, 2, 1),
            Securities: [security],
            Positions:
            [
                position ?? new SecurityMasterAccountingPosition(
                    Symbol: "BOND1",
                    SecurityId: BondSecurityId,
                    AccountId: "acct-1",
                    ParAmount: 100_000m,
                    CarryingPrice: 0.94m,
                    PositionId: BondPositionId)
            ],
            FactorSchedule: factorSchedule,
            ActualActivity: actualActivity);
    }

    private sealed class RecordingFactorPaydownProjector : IFactorPaydownProjectionService
    {
        private readonly FactorPaydownProjectionService _inner = new();

        public List<FactorPaydownProjectionRequest> Requests { get; } = [];

        public FactorPaydownProjectionResult Project(FactorPaydownProjectionRequest request)
        {
            Requests.Add(request);
            return _inner.Project(request);
        }
    }
}
