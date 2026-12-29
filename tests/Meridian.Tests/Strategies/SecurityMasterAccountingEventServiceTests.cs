using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Instruments.AssetOperations;
using NSubstitute;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Strategies;

public sealed class SecurityMasterAccountingEventServiceTests
{
    private static readonly Guid BondSecurityId = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
    private static readonly Guid BondPositionId = Guid.Parse("bbbbbbbb-2222-4222-8222-cccccccccccc");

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
            // Only the symbol-only occurrence can complete the coupon. The conflicting ID stays unmatched.
            payment with { SecurityId = null, ExternalTransactionId = "symbol-only" },
            payment with { ExternalTransactionId = "conflict", SecurityId = Guid.Parse("11111111-2222-3333-4444-555555555555") }
        };
        rows.AddRange(Enumerable.Range(0, padding).Select(i => payment with { ExternalTransactionId = $"pad-{i}", Symbol = " ", SecurityId = null }));
        var request = CreateRequest(actualActivity: rows);
        request = request with { Positions = Enumerable.Repeat(request.Positions.Single(), positions).ToArray() };

        var issues = new SecurityMasterAccountingEventService().Generate(request).Issues;

        issues.Select(issue => issue.ActualAmount).Should().Equal(
            new decimal?[] { 40m, 1000m }.Concat(Enumerable.Repeat<decimal?>(1000m, padding)));
        issues[1].Reason.Should().Contain("conflict");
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
            // The middle occurrence is symbol-only and uniquely attributable.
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
    public void DatedAcquisition_AccruesOnlyTheHeldTenDays()
    {
        var security = CreateFixedCouponSecurity("Bond");
        var request = CreateRequest(security with
        {
            FixedIncomeTerms = security.FixedIncomeTerms! with { CouponRate = 0.05m, DayCountConvention = "ACT/360" }
        }, new("BOND1", BondSecurityId, "acct-1", 1_000_000m)
        {
            FaceChanges = [new(new DateOnly(2026, 1, 20), 1_000_000m)]
        }) with
        { PeriodEnd = new(2026, 1, 30) };
        var result = new SecurityMasterAccountingEventService().Generate(request);
        var accrual = result.AccrualCalculations.Should().ContainSingle().Subject;
        accrual.AccrualStartDate.Should().Be(new DateOnly(2026, 1, 20));
        accrual.AccrualDays.Should().Be(10);
        accrual.AccruedAmount.Should().Be(1388.89m);
        result.JournalPreviews.Should().ContainSingle(p => p.ExpectedEventId == accrual.EventId && p.IsBalanced);
    }

    [Fact]
    public async Task PaperPartialSale_AdapterRetainsOriginalFaceAndSignedReduction()
    {
        const string account = "acct-1";
        var book = new PaperTradingPortfolio(1_000_000m);
        book.BindPositionAccountingEvidenceScope(account, "USD");
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        foreach (var (side, face, day) in new[] { (OrderSide.Buy, 150_000m, 10), (OrderSide.Sell, 50_000m, 20) })
        {
            book.ApplyFill(new ExecutionReport
            {
                OrderId = $"bond-{day}",
                Symbol = "BOND1",
                Side = side,
                ReportType = ExecutionReportType.Fill,
                OrderStatus = Meridian.Execution.Sdk.OrderStatus.Filled,
                OrderQuantity = face,
                FilledQuantity = face,
                FillPrice = 100m,
                AccountingSecurityId = BondSecurityId,
                AccountingRunId = "bond-run",
                LotUnitKind = SecurityLotUnitKind.FaceValue,
                LotMultiplier = 1m,
                UsesFaceValuePercentageOfPar = true,
                Timestamp = start.AddDays(day - 1)
            }, account);
        }
        var native = book.CapturePositionAccountingEvidence().Positions.Single();
        native.CoverageFailure.Should().BeNull();
        native.Quantity.Should().Be(100_000m);
        var summary = new StrategyRunSummary("bond-run", "bond", "Bond", default, default, default,
            start, start.AddMonths(1), null, null, "bond", null, null, null, null, 0, start.AddMonths(1));
        var portfolio = new PortfolioSummary("bond", "bond-run", start.AddMonths(1), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [])
        { HasRetainedAccountingPositionPopulation = true, AccountingPositions = [native] };
        var adapter = new SecurityMasterAccountingEventSourceAdapter(Substitute.For<ISecurityMasterQueryService>());
        async Task<SecurityMasterAccountingPosition> ReadAsync(PortfolioSummary snapshot)
        {
            var request = await adapter.BuildRequestAsync(new StrategyRunDetail(summary, new Dictionary<string, string>(), snapshot, null),
                new ReconciliationRunRequest("bond-run"));
            return request!.Positions.Single();
        }
        var position = await ReadAsync(portfolio);
        position.FaceChanges.Should().Equal(new StrategyFaceChange(new(2026, 1, 10), 150_000m),
            new StrategyFaceChange(new(2026, 1, 20), -50_000m));
        var service = new SecurityMasterAccountingEventService();
        var result = service.Generate(CreateRequest(position: position));
        result.AccrualCalculations.Select(row => row.AccruedAmount).Should().Equal(246.58m, 197.26m);

        var legacy = await ReadAsync(portfolio with { AccountingPositions = [native with { FaceChanges = null }] });
        var unavailable = service.Generate(CreateRequest(position: legacy));
        unavailable.AccrualCalculations.Should().BeEmpty();
        unavailable.Issues.Should().Contain(issue => issue.Code == "SM_ACCRUAL_HOLDING_PERIOD_UNAVAILABLE");
    }

    [Fact]
    public void DatedFace_UsesOnlyTheBalanceHeldPerIntervalAndPaysTheCouponOnce()
    {
        var position = new SecurityMasterAccountingPosition("BOND1", BondSecurityId, "acct-1", 100_000m)
        {
            FaceChanges = [new(new(2026, 1, 20), -50_000m), new(new(2026, 1, 10), 150_000m)]
        };
        var service = new SecurityMasterAccountingEventService();
        var result = service.Generate(CreateRequest(position: position));
        result.AccrualCalculations.Select(row => row.AccruedAmount).Should().Equal(246.58m, 197.26m);
        result.AccrualCalculations.Select(row => row.EventId).Should().OnlyHaveUniqueItems();
        result.ExpectedEvents.Count(row => row.EventKind != ExpectedAccountingEventKindDto.AccrueInterestIncome).Should().Be(1);
        var mismatch = service.Generate(CreateRequest(position: position with { ParAmount = 110_000m }));
        mismatch.AccrualCalculations.Should().BeEmpty();
        mismatch.Issues.Should().Contain(issue => issue.Code == "SM_ACCRUAL_HOLDING_PERIOD_UNAVAILABLE");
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
    public void Generate_InterestOnlyOrPrincipalOnlyStrip_GeneratesNothingAndSaysWhy()
    {
        // The terms are otherwise complete, so without the refusal the strip would be given both a
        // coupon and a paydown.
        var request = CreateRequest(
            security: new SecurityMasterAccountingSecurity(
                BondSecurityId,
                "SCIO1",
                "MortgageBackedSecurity",
                "USD",
                new SecurityFixedIncomeTerms(
                    CouponRate: 6m,
                    CouponType: "Fixed",
                    DayCountConvention: "30/360",
                    PaymentFrequencyPerYear: 12,
                    CurrentFactor: 0.97m,
                    OriginalFace: 100_000m,
                    CurrentFace: 97_000m)
                { IsStrip = true },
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

        var result = new SecurityMasterAccountingEventService().Generate(request);

        result.ExpectedEvents.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue =>
            issue.Code == SecurityMasterAccountingEventService.StructuredCreditStripUnsupportedCode &&
            issue.Severity == ReconciliationBreakSeverity.High);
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

        // A successful lookup returning no rows is evidence of a missing receipt.
        var result = service.Generate(CreateRequest(actualActivity: []));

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
        result.ExpectedEvents.Where(item => item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown)
            .Select(item => item.InputSnapshot.PositionVersion).Should().Equal(7L, 8L);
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

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Generate_SharedTicker_OnlyIdentifiedSecurityReceivesCash(int accounts)
    {
        var request = CreateRequest();
        var otherId = Guid.Parse("cccccccc-1111-2222-3333-bbbbbbbbbbbb");
        var positions = new List<SecurityMasterAccountingPosition>();
        var rows = new List<SecurityActualCashActivity>();
        for (var i = 0; i < accounts; i++)
        {
            var position = request.Positions.Single() with { AccountId = $"acct-{i}" };
            positions.Add(position);
            positions.Add(position with { SecurityId = otherId, PositionId = null, ParAmount = 200_000m });
            var payment = new SecurityActualCashActivity("broker", $"paid-{i}", $"ACCT-{i}",
                BondSecurityId, "bond1", 3_000m, 0m, 3_000m, new DateOnly(2026, 1, 31), "Income");
            rows.Add(payment);
            rows.Add(payment with { ExternalTransactionId = $"ambiguous-{i}", SecurityId = null });
            rows.Add(payment with { ExternalTransactionId = $"conflict-{i}", SecurityId = BondPositionId });
        }

        var bond = request.Securities.Single();
        var result = new SecurityMasterAccountingEventService().Generate(request with
        {
            Securities = [bond, bond with { SecurityId = otherId }],
            Positions = positions,
            ActualActivity = rows
        });

        result.Issues.Where(issue => issue.Code == "ACCRUAL_ACTUAL_EVENT_MISSING")
            .Should().HaveCount(accounts).And.OnlyContain(issue => issue.ExpectedAmount == 6_000m);
        var unmatched = result.Issues.Where(issue => issue.Code == "ACCRUAL_EXPECTED_EVENT_MISSING").ToArray();
        unmatched.Should().HaveCount(2 * accounts);
        for (var i = 0; i < accounts; i++)
        {
            unmatched[2 * i].Reason.Should().Contain($"ambiguous-{i}");
            unmatched[2 * i + 1].Reason.Should().Contain($"conflict-{i}");
        }

        result.Issues.Should().HaveCount(3 * accounts);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Generate_UniqueTickerAndRenamedSecurity_NetEveryOccurrence(int accounts)
    {
        var request = CreateRequest();
        var positions = Enumerable.Range(0, accounts)
            .Select(i => request.Positions.Single() with { AccountId = $"acct-{i}" }).ToArray();
        var rows = new List<SecurityActualCashActivity>();
        foreach (var position in positions)
        {
            var payment = new SecurityActualCashActivity("broker", "coupon", position.AccountId.ToUpperInvariant(),
                null, "bond1", 2_000m, 0m, 2_000m, new DateOnly(2026, 1, 31), "Income");
            rows.Add(payment);
            rows.Add(payment);
            rows.Add(payment with
            {
                ExternalTransactionId = "reversal",
                SecurityId = BondSecurityId,
                Symbol = "OLD",
                CashAmount = -1_000.01m,
                IncomeAmount = -1_000.01m
            });
        }

        var result = new SecurityMasterAccountingEventService().Generate(request with
        {
            Positions = [positions[0], .. positions],
            ActualActivity = rows
        });

        result.Issues.Should().BeEmpty();
        rows[0].SecurityId.Should().BeNull();
    }

    [Theory]
    [InlineData(1)] // Direct scan
    [InlineData(8)] // Eight expectations and sixteen payments per month trigger the index
    public void Generate_SharedTickerAcrossMonths_RetainsEachContradictoryReceiptOnce(int accounts)
    {
        var request = CreateRequest();
        var first = request.Securities.Single();
        var second = first with
        {
            SecurityId = Guid.Parse("cccccccc-1111-2222-3333-bbbbbbbbbbbb"),
            FixedIncomeTerms = first.FixedIncomeTerms! with { NextCouponDate = request.PeriodEnd }
        };
        var positions = new List<SecurityMasterAccountingPosition>();
        var rows = new List<SecurityActualCashActivity>();
        for (var i = 0; i < accounts; i++)
        {
            var position = request.Positions.Single() with { AccountId = $"acct-{i}" };
            positions.Add(position);
            positions.Add(position with { SecurityId = second.SecurityId, PositionId = null });
            var jan = new SecurityActualCashActivity("broker", $"jan-{i}", position.AccountId, null,
                "bond1", 3_000m, 0m, 3_000m, request.PeriodEnd.AddDays(-1), "Income");
            var feb = jan with { ExternalTransactionId = $"feb-{i}", PayDate = request.PeriodEnd };
            rows.Add(jan);
            rows.Add(jan with { SecurityId = second.SecurityId, ExternalTransactionId = $"wrong-jan-{i}", EvidenceLink = $"/jan/{i}" });
            rows.Add(feb);
            rows.Add(feb with { SecurityId = first.SecurityId, ExternalTransactionId = $"wrong-feb-{i}", EvidenceLink = $"/feb/{i}" });
        }

        var service = new SecurityMasterAccountingEventService();
        foreach (var (start, month, wrongId) in new[] {
            (request.PeriodStart, "jan", second.SecurityId), (request.PeriodEnd, "feb", first.SecurityId) })
        {
            var result = service.Generate(request with
            {
                PeriodStart = start,
                PeriodEnd = start.AddMonths(1),
                Securities = [first, second],
                Positions = positions,
                ActualActivity = rows
            });

            result.Issues.Should().HaveCount(accounts);
            for (var i = 0; i < accounts; i++)
            {
                var issue = result.Issues[i];
                issue.Code.Should().Be("ACCRUAL_EXPECTED_EVENT_MISSING");
                issue.Reason.Should().Contain($"wrong-{month}-{i}").And.Contain(wrongId.ToString());
                issue.EvidenceLink.Should().Be($"/{month}/{i}");
                issue.ActualAmount.Should().Be(3_000m);
            }
        }
    }

    [Theory]
    [InlineData("BOND1")]
    [InlineData(" bond1 ")]
    public void Generate_AmbiguousPayment_LeavesBothSecuritiesUnpaid(string otherSymbol)
    {
        var receipt = new SecurityActualCashActivity("broker", "ambiguous", "acct-1", null, "BOND1",
            3_000m, 0m, 3_000m, new DateOnly(2026, 1, 31), "Income", "/receipt");
        var request = CreateRequest(actualActivity: [receipt]);
        var bond = request.Securities.Single();
        var other = bond with { SecurityId = Guid.Parse("cccccccc-1111-2222-3333-bbbbbbbbbbbb"), Symbol = otherSymbol };
        var position = request.Positions.Single();

        var issues = new SecurityMasterAccountingEventService().Generate(request with
        {
            Securities = [bond, other],
            Positions = [position, position with { SecurityId = other.SecurityId, PositionId = null }]
        }).Issues;

        issues.Select(issue => issue.Code).Should().Equal(
            "ACCRUAL_ACTUAL_EVENT_MISSING", "ACCRUAL_ACTUAL_EVENT_MISSING", "ACCRUAL_EXPECTED_EVENT_MISSING");
        issues[0].Reason.Should().Contain(bond.SecurityId.ToString());
        issues[1].Reason.Should().Contain(other.SecurityId.ToString());
        issues[2].EvidenceLink.Should().Be("/receipt");
    }

    [Fact]
    public void Generate_UnresolvedReceiptsWithoutTransactionIds_RemainSeparate()
    {
        var receipt = new SecurityActualCashActivity("broker", null, "acct-1", null, "BOND1",
            50m, 0m, 50m, new DateOnly(2026, 1, 15), "Income", "/first");
        var request = CreateRequest(actualActivity: [receipt, receipt with { EvidenceLink = "/second" }]);

        new SecurityMasterAccountingEventService().Generate(request).Issues
            .Where(issue => issue.Code == "ACCRUAL_EXPECTED_EVENT_MISSING")
            .Select(issue => issue.EvidenceLink).Should().Equal("/first", "/second");
    }

    [Fact]
    public void Generate_UnidentifiedPosition_CannotBorrowTheFirstSharedTickerDefinition()
    {
        var request = CreateRequest();
        var bond = request.Securities.Single();
        var result = new SecurityMasterAccountingEventService().Generate(request with
        {
            Securities = [bond, bond with { SecurityId = BondPositionId }],
            Positions = [request.Positions.Single() with { SecurityId = null }]
        });

        result.ExpectedEvents.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue => issue.Code == "SECURITY_ACCOUNTING_RULE_MISSING");
    }

    [Fact]
    public void Generate_AdjacentMonths_OnlyReconcileTheirOwnCash()
    {
        var request = CreateRequest();
        var january = new SecurityActualCashActivity("broker", "jan", "acct-1", null, "BOND1",
            3_000m, 0m, 3_000m, new DateOnly(2026, 1, 31), "Income");
        var february = january with { ExternalTransactionId = "feb", PayDate = request.PeriodEnd };
        var bond = request.Securities.Single();
        var nextBond = bond with
        {
            SecurityId = Guid.Parse("cccccccc-1111-2222-3333-bbbbbbbbbbbb"),
            FixedIncomeTerms = bond.FixedIncomeTerms! with { NextCouponDate = february.PayDate }
        };
        request = request with
        {
            Securities = [bond, nextBond],
            Positions = [request.Positions.Single(), request.Positions.Single() with { SecurityId = nextBond.SecurityId, PositionId = null }],
            ActualActivity = [january, february]
        };
        var service = new SecurityMasterAccountingEventService();
        service.Generate(request).Issues.Should().BeEmpty();
        service.Generate(request with { PeriodStart = request.PeriodEnd, PeriodEnd = request.PeriodEnd.AddMonths(1) })
            .Issues.Should().BeEmpty();
        service.Generate(request with { PeriodEnd = request.PeriodEnd.AddMonths(1) }).Issues.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, "EUR")]
    [InlineData(8, "EUR")]
    [InlineData(1, "")]
    public void Generate_EqualNominalAmounts_InDifferentOrUnknownCurrencies_DoNotReconcile(int count, string currency)
    {
        var request = CreateRequest();
        var positions = Enumerable.Range(0, count).Select(i => request.Positions.Single() with { AccountId = $"a{i}" }).ToArray();
        var rows = positions.SelectMany(p => Enumerable.Repeat(new SecurityActualCashActivity(
            "broker", "observed", p.AccountId, BondSecurityId, "BOND1", 1500m, 0m, 1500m, new DateOnly(2026, 1, 31),
            "Income")
        { Currency = currency }, 2)).ToArray();
        var result = new SecurityMasterAccountingEventService().Generate(request with { Positions = positions, ActualActivity = rows });

        result.Issues.Should().HaveCount(count).And.OnlyContain(i =>
            i.Code == "SM_ACTUAL_CASH_CURRENCY_MISMATCH" && i.ActualAmount == null);
    }

    [Fact]
    public void Generate_StalePartialPayment_IsInconclusive()
    {
        var result = new SecurityMasterAccountingEventService().Generate(CreateRequest() with
        {
            ActualActivity = [new("broker", "retained", "acct-1", BondSecurityId, "BOND1",
                1500m, 0m, 1500m, new DateOnly(2026, 1, 31), "Income") { Currency = "USD" }],
            UnavailableCashAccounts = new Dictionary<string, string> { ["acct-1"] = "Stale" }
        });

        result.Issues.Should().ContainSingle(i => i.Code == "SM_ACTUAL_CASH_UNAVAILABLE" && i.ActualAmount == 1500m);
        result.Issues.Should().NotContain(i => i.Code == "ACCRUAL_AMOUNT_MISMATCH");
    }

    [Fact]
    public void Generate_FactorHash_BindsObservationDateAndSourceIdentity()
    {
        var service = new SecurityMasterAccountingEventService();
        var factor = new SecurityFactorObservation(BondSecurityId, new DateOnly(2026, 1, 15), 1m, .98m,
            "custodian", "receipt-a", "checksum-a");
        string Hash(SecurityFactorObservation row) => service.Generate(CreateRequest(factorSchedule: [row])).ExpectedEvents
            .Single(e => e.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown).InputSnapshot.SourceHash;

        new[] { Hash(factor), Hash(factor with { AsOfDate = factor.AsOfDate.AddDays(1) }),
            Hash(factor with { SourceContentHash = "checksum-b" }), Hash(factor with { EvidenceLink = "receipt-b" }) }
            .Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Generate_NoCashSource_MakesNoAssertionThatPaymentIsMissing()
    {
        var result = new SecurityMasterAccountingEventService().Generate(CreateRequest());

        var issue = result.Issues.Should().ContainSingle().Subject;
        issue.Code.Should().Be("SM_ACTUAL_CASH_UNAVAILABLE");
        issue.ExpectedAmount.Should().Be(3_000m);
        issue.ActualAmount.Should().BeNull();
    }

    [Fact]
    public void Generate_IncompleteAccounts_KeepPositiveEvidenceAndOnlyReportMissingForCoveredAccounts()
    {
        var request = CreateRequest();
        var position = request.Positions.Single();
        var unavailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ACCT-1"] = "No link",
            ["acct-3"] = "Stale"
        };
        var result = new SecurityMasterAccountingEventService().Generate(request with
        {
            Positions = [position, position with { AccountId = "acct-2" }, position with { AccountId = "acct-3" }],
            UnavailableCashAccounts = unavailable,
            ActualActivity = [new("broker", "retained", "acct-3", BondSecurityId, "BOND1",
                3_000m, 0m, 3_000m, new DateOnly(2026, 1, 31), "Income")]
        });

        result.Issues.Should().HaveCount(2);
        result.Issues.Should().ContainSingle(i => i.Code == "SM_ACTUAL_CASH_UNAVAILABLE"
            && i.AccountId == "acct-1" && i.Reason.Contains("No link"));
        result.Issues.Should().ContainSingle(i => i.Code == "ACCRUAL_ACTUAL_EVENT_MISSING" && i.AccountId == "acct-2");
    }

    [Theory]
    [InlineData("guess")]
    [InlineData("ACT/ACT ICMA")]
    [InlineData("BUS/252")]
    public void Generate_UnknownOrContextDependentDayCount_RefusesDefaultAccrual(string dayCount)
    {
        var security = CreateFixedCouponSecurity("Bond");
        security = security with { FixedIncomeTerms = security.FixedIncomeTerms! with { DayCountConvention = dayCount } };
        var result = new SecurityMasterAccountingEventService().Generate(CreateRequest(security));

        result.Issues.Should().ContainSingle(i => i.Code == "SM_DAY_COUNT_UNSUPPORTED");
        result.ExpectedEvents.Should().BeEmpty();
        result.JournalPreviews.Should().BeEmpty();
    }

    [Fact]
    public void Generate_AccrualInputIdentity_IsCultureIndependentAndSensitiveToTermsAndVersions()
    {
        var service = new SecurityMasterAccountingEventService();
        var security = CreateFixedCouponSecurity("Bond") with { SourceVersion = 8 };
        var terms = security.FixedIncomeTerms!;
        var position = CreateRequest().Positions.Single();
        AccrualInputSnapshotDto Snapshot(SecurityMasterAccountingSecurity s, SecurityMasterAccountingPosition? p = null)
            => service.Generate(CreateRequest(s, p)).ExpectedEvents
                .Single(e => e.EventKind == ExpectedAccountingEventKindDto.AccrueInterestIncome).InputSnapshot;
        var baseline = Snapshot(security);
        baseline.InputVersion.Should().Be("security-accounting-input-v2");
        baseline.SecurityVersion.Should().Be(8);
        baseline.CouponRateUnit.Should().Be(RateUnit.Fraction);
        baseline.PositionId.Should().Be(BondPositionId);
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "fr-FR", "th-TH" })
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
                Snapshot(security).SourceHash.Should().Be(baseline.SourceHash);
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }

        var changes = new[]
        {
            Snapshot(security with { Currency = "EUR" }),
            Snapshot(security with { SourceVersion = 9 }),
            Snapshot(security with { FixedIncomeTerms = terms with { CouponRateUnit = RateUnit.Percent } }),
            Snapshot(security with { FixedIncomeTerms = terms with { MaturityDate = new DateOnly(2030, 1, 2) } }),
            Snapshot(security with { FixedIncomeTerms = terms with { CouponRate = 0.060000000001m } }),
            Snapshot(security, position with { PositionVersion = 2 }),
            Snapshot(security, position with { PositionId = Guid.NewGuid() })
        };
        changes.Select(s => s.SourceHash).Append(baseline.SourceHash).Should().OnlyHaveUniqueItems();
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
