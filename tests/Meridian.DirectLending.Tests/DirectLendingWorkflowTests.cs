using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.DirectLending.Tests;

[Trait("Category", "Scenario")]
public sealed class DirectLendingWorkflowTests
{
    [Theory]
    [InlineData(2026, 6136.99)]
    [InlineData(2024, 6338.80)]
    public async Task ContractualProjection_AnchorsToOriginationAndUsesActualYear(int year, decimal expected)
    {
        var start = new DateOnly(year, 1, 31);
        var service = new InMemoryDirectLendingService();
        var template = BuildCreateRequest();
        var loan = await service.CreateLoanAsync(template with
        {
            EffectiveDate = start,
            Terms = template.Terms with
            {
                OriginationDate = start,
                MaturityDate = start.AddMonths(3),
                DayCountBasis = DayCountBasis.ActualActualISDA,
                PaymentFrequency = PaymentFrequency.Monthly,
                AmortizationType = AmortizationType.StraightLine,
                ProjectionVersion = 2
            }
        });
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(start));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(1_000_000m, start, start, "wire"));
        var run = await service.RequestProjectionAsync(loan.LoanId, start);
        var flows = await service.GetProjectedCashFlowsAsync(run.ProjectionRunId);
        var coupons = flows.Where(flow => flow.FlowType == "Interest").ToArray();
        coupons.Select(flow => flow.DueDate).Should().Equal(start.AddMonths(1), start.AddMonths(2), start.AddMonths(3));
        coupons[0].Amount.Should().Be(expected);
        coupons[1].PrincipalBasis.Should().Be(666_666.67m);
        flows.Where(flow => flow.FlowType == "Principal").Sum(flow => flow.Amount).Should().Be(1_000_000m);
        var partial = await service.RequestProjectionAsync(loan.LoanId, start.AddDays(10));
        var first = (await service.GetProjectedCashFlowsAsync(partial.ProjectionRunId)).First();
        first.DueDate.Should().Be(start.AddMonths(1));
        first.AccrualStartDate.Should().Be(start.AddDays(10));
    }

    [Fact]
    public async Task AccrualV2_CarriesFeesAndInterestAcrossDraws_AndResetsAtPeriodBoundary()
    {
        var start = new DateOnly(2026, 1, 1);
        var service = new InMemoryDirectLendingService();
        var template = BuildCreateRequest();
        var loan = await service.CreateLoanAsync(template with
        {
            EffectiveDate = start,
            Terms = template.Terms with
            {
                OriginationDate = start,
                MaturityDate = start.AddMonths(2),
                PaymentFrequency = PaymentFrequency.Monthly,
                FixedAnnualRate = 0.06m,
                DayCountBasis = DayCountBasis.Thirty360,
                AccrualFormulaVersion = 2
            }
        });
        var id = loan.LoanId;
        await service.ActivateLoanAsync(id, new ActivateLoanRequest(start));
        await service.BookDrawdownAsync(id, new BookDrawdownRequest(400_000m, start, start, "first"));
        for (int i = 0; i < 31; i++)
        {
            var date = start.AddDays(i);
            if (i == 15)
                await service.BookDrawdownAsync(id, new BookDrawdownRequest(400_000m, date, date, "second"));
            await service.PostDailyAccrualAsync(id, new PostDailyAccrualRequest(date));
        }
        var state = (await service.GetServicingStateAsync(id))!;
        state.Balances.InterestAccruedUnpaid.Should().Be(3_000m);
        state.Balances.CommitmentFeeAccruedUnpaid.Should().Be(1_000m);
        var next = await service.PostDailyAccrualAsync(id, new PostDailyAccrualRequest(start.AddMonths(1)));
        next!.InterestAmount.Should().Be(133.33m);
        next.PeriodTotals!.PeriodStart.Should().Be(start.AddMonths(1));
        var invalid = () => service.PostDailyAccrualAsync(id, new PostDailyAccrualRequest(start.AddMonths(2)));
        await invalid.Should().ThrowAsync<DirectLendingCommandException>();
    }

    [Fact]
    public async Task ApplyMixedPaymentAsync_ShouldPersistCashTransactionsAndAllocations()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(250_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-1"));
        await service.AssessFeeAsync(loan.LoanId, new AssessFeeRequest("Origination", 1_500m, new DateOnly(2026, 3, 24), "Upfront"));
        await service.PostDailyAccrualAsync(loan.LoanId, new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)));
        var owed = (await service.GetServicingStateAsync(loan.LoanId))!.Balances;

        var servicing = await service.ApplyMixedPaymentAsync(
            loan.LoanId,
            new ApplyMixedPaymentRequest(
                5_000m,
                new DateOnly(2026, 3, 25),
                new PaymentBreakdownDto(100m, 50m, 1_500m, 0m, 3_350m),
                "pay-1"));

        var cash = await service.GetCashTransactionsAsync(loan.LoanId);
        var allocations = await service.GetPaymentAllocationsAsync(loan.LoanId);

        servicing.Should().NotBeNull();
        servicing!.Balances.PrincipalOutstanding.Should().Be(246_650m);
        cash.Should().ContainSingle(x => x.TransactionType == "MixedPayment" && x.Amount == 5_000m);
        allocations.Should().HaveCount(5);

        // One day of accrual owes less than the 100 interest and 50 commitment fee requested.
        // Manual lines are capped at what is owed, so no phantom income is allocated. Since
        // PRD-115 the shortfall against the 5,000 received is held as tracked unapplied cash (the
        // default excess rule), with its own allocation row.
        var expectedInterest = Math.Min(100m, owed.InterestAccruedUnpaid);
        var expectedCommitmentFee = Math.Min(50m, owed.CommitmentFeeAccruedUnpaid);
        allocations.Single(x => x.TargetType == "InterestAccrued").AllocatedAmount.Should().Be(expectedInterest);
        allocations.Single(x => x.TargetType == "CommitmentFeeAccrued").AllocatedAmount.Should().Be(expectedCommitmentFee);
        var expectedUnapplied = 5_000m - (expectedInterest + expectedCommitmentFee + 1_500m + 3_350m);
        allocations.Single(x => x.TargetType == "UnappliedCash").AllocatedAmount.Should().Be(expectedUnapplied);
        allocations.Sum(x => x.AllocatedAmount).Should().Be(5_000m);
        servicing.Balances.UnappliedCash.Should().Be(expectedUnapplied);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(150, false)]
    [InlineData(150, true)]
    public async Task Reconciliation_AfterApplyingHeldCash_UsesRetainedFundingOnce(int received, bool splitApplication)
    {
        var service = new InMemoryDirectLendingService();
        var request = BuildCreateRequest();
        var maturity = new DateOnly(2026, 3, 25);
        var loan = await service.CreateLoanAsync(request with
        { Terms = request.Terms with { MaturityDate = maturity, FixedAnnualRate = 0m, CommitmentFeeRate = 0m } });
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.ApplyMixedPaymentAsync(loan.LoanId,
            new ApplyMixedPaymentRequest(received, new DateOnly(2026, 3, 23), new(0m, 0m, 0m, 0m, 0m), "held-funding"));
        await service.BookDrawdownAsync(loan.LoanId,
            new BookDrawdownRequest(100m, new DateOnly(2026, 3, 24), new DateOnly(2026, 3, 24), "draw-after-funding"));
        var projection = await service.RequestProjectionAsync(loan.LoanId, maturity);
        var principal = (await service.GetProjectedCashFlowsAsync(projection.ProjectionRunId)).Single(flow => flow.FlowType == "Principal");
        var cash = (await service.GetCashTransactionsAsync(loan.LoanId)).Single();
        var allocation = (await service.GetPaymentAllocationsAsync(loan.LoanId)).Single();

        var before = await service.ReconcileAsync(loan.LoanId);
        (await service.GetReconciliationResultsAsync(before!.ReconciliationRunId))
            .Single(row => row.ProjectedCashFlowId == principal.ProjectedCashFlowId).MatchStatus.Should().Be("MissingCash");
        decimal[] applicationAmounts = splitApplication ? [40m, 60m] : [100m];
        foreach (var amount in applicationAmounts)
        {
            var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "synthetic-held-cash", false);
            var application = new ApplyUnappliedCashRequest(amount, maturity, new(0m, 0m, 0m, 0m, amount), "apply-held");
            await service.ApplyUnappliedCashAsync(loan.LoanId, application, metadata);
            await service.ApplyUnappliedCashAsync(loan.LoanId, application, metadata);
        }
        var applicationEvents = (await service.GetHistoryAsync(loan.LoanId)).Where(item => item.EventType == "loan.unapplied-cash-applied").ToArray();
        applicationEvents.Should().HaveCount(applicationAmounts.Length);
        var run = await service.ReconcileAsync(loan.LoanId);
        var results = await service.GetReconciliationResultsAsync(run!.ReconciliationRunId);

        var matched = results.Single(row => row.ProjectedCashFlowId == principal.ProjectedCashFlowId);
        matched.MatchStatus.Should().Be("Matched");
        matched.ActualAmount.Should().Be(100m);
        matched.ActualDate.Should().Be(maturity);
        matched.CashTransactionId.Should().Be(cash.CashTransactionId);
        matched.PaymentAllocationId.Should().Be(allocation.AllocationId);
        foreach (var applicationEvent in applicationEvents)
            matched.Notes.Should().Contain(note => note.Contains(applicationEvent.EventId.ToString("D")));
        results.Where(row => row.MeasurementKind == "cash-disposition").Sum(row => row.ActualAmount).Should().Be(received - 100m);
        (await service.GetCashTransactionsAsync(loan.LoanId)).Should().ContainSingle().Which.Should().Be(cash);
        (await service.GetPaymentAllocationsAsync(loan.LoanId)).Should().ContainSingle().Which.Should().Be(allocation);
        (await service.GetServicingStateAsync(loan.LoanId))!.Balances.UnappliedCash.Should().Be(received - 100m);
    }

    [Fact]
    public async Task ProjectionAndReconciliation_ShouldCreateDerivedArtifacts()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-2"));
        await service.RequestProjectionAsync(loan.LoanId, new DateOnly(2026, 4, 1));

        var run = await service.ReconcileAsync(loan.LoanId);
        var projections = await service.GetProjectionsAsync(loan.LoanId);
        var results = await service.GetReconciliationResultsAsync(run!.ReconciliationRunId);
        var exceptions = await service.GetReconciliationExceptionsAsync();

        projections.Should().NotBeEmpty();
        results.Should().NotBeEmpty();
        exceptions.Should().NotBeEmpty();
    }

    [Fact]
    public async Task RequestProjectionAsync_WithActActBasis_ShouldUseActualYearLengthOfPeriodStart()
    {
        var service = new InMemoryDirectLendingService();

        var leapRequest = BuildCreateRequest();
        var leapLoan = await service.CreateLoanAsync(leapRequest with
        {
            Terms = leapRequest.Terms with { DayCountBasis = DayCountBasis.ActualActualISDA }
        });
        await service.ActivateLoanAsync(leapLoan.LoanId, new ActivateLoanRequest(new DateOnly(2028, 1, 1)));
        await service.BookDrawdownAsync(leapLoan.LoanId, new BookDrawdownRequest(100_000m, new DateOnly(2028, 1, 1), new DateOnly(2028, 1, 1), "wire-leap"));

        var nonLeapRequest = BuildCreateRequest();
        var nonLeapLoan = await service.CreateLoanAsync(nonLeapRequest with
        {
            Terms = nonLeapRequest.Terms with { DayCountBasis = DayCountBasis.ActualActualISDA }
        });
        await service.ActivateLoanAsync(nonLeapLoan.LoanId, new ActivateLoanRequest(new DateOnly(2027, 1, 1)));
        await service.BookDrawdownAsync(nonLeapLoan.LoanId, new BookDrawdownRequest(100_000m, new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 1), "wire-nonleap"));

        var leapRun = await service.RequestProjectionAsync(leapLoan.LoanId, new DateOnly(2028, 3, 1));
        var leapFlows = await service.GetProjectedCashFlowsAsync(leapRun.ProjectionRunId);
        var nonLeapRun = await service.RequestProjectionAsync(nonLeapLoan.LoanId, new DateOnly(2027, 3, 1));
        var nonLeapFlows = await service.GetProjectedCashFlowsAsync(nonLeapRun.ProjectionRunId);

        // Fixed 8% on 100,000 over a 31-day January period. 2028 is a leap year, so the
        // daily accrual divides by 366: 100,000 * 0.08 / 366 * 31 = 677.60. In non-leap
        // 2027 the same period divides by 365: 100,000 * 0.08 / 365 * 31 = 679.45.
        var leapJanuary = leapFlows.Single(x => x.FlowType == "Interest" && x.AccrualStartDate == new DateOnly(2028, 1, 1));
        leapJanuary.Amount.Should().Be(677.60m);
        var nonLeapJanuary = nonLeapFlows.Single(x => x.FlowType == "Interest" && x.AccrualStartDate == new DateOnly(2027, 1, 1));
        nonLeapJanuary.Amount.Should().Be(679.45m);
    }

    [Fact]
    public async Task ServicerBatchAndRebuildAll_ShouldPersistBatchAndCheckpoint()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());

        var batch = await service.CreateServicerReportBatchAsync(
            new CreateServicerReportBatchRequest(
                "Acme Servicing",
                "PositionAndTransactionDetail",
                "CsvTape",
                new DateOnly(2026, 3, 31),
                "positions.csv",
                "hash-1",
                "test import",
                [
                    new ServicerPositionReportLineImportDto(
                        loan.LoanId,
                        900_000m,
                        1_000m,
                        250m,
                        0m,
                        100_000m,
                        null,
                        null,
                        null,
                        "{\"row\":1}")
                ],
                [
                    new ServicerTransactionReportLineImportDto(
                        loan.LoanId,
                        "Payment",
                        new DateOnly(2026, 3, 31),
                        new DateOnly(2026, 3, 31),
                        new DateOnly(2026, 3, 31),
                        10_000m,
                        9_500m,
                        500m,
                        null,
                        null,
                        CurrencyCode.USD,
                        "txn-1",
                        "{\"row\":2}")
                ]));

        var rebuilt = await service.RebuildAllAsync();
        var checkpoints = await service.GetRebuildCheckpointsAsync();
        var positionLines = await service.GetServicerPositionLinesAsync(batch.ServicerReportBatchId);
        var transactionLines = await service.GetServicerTransactionLinesAsync(batch.ServicerReportBatchId);

        positionLines.Should().HaveCount(1);
        transactionLines.Should().HaveCount(1);
        rebuilt.Should().ContainSingle(x => x.LoanId == loan.LoanId);
        checkpoints.Should().ContainSingle(x => x.ProjectionName == "direct-lending.full-rebuild");
    }


    [Fact]
    public async Task WorkflowCommands_ShouldThrowTypedValidationErrors_ForNonPositiveAmounts()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());

        var mixedPayment = () => service.ApplyMixedPaymentAsync(
            loan.LoanId,
            new ApplyMixedPaymentRequest(0m, new DateOnly(2026, 3, 25), null, "pay-invalid"));
        var fee = () => service.AssessFeeAsync(loan.LoanId, new AssessFeeRequest("Origination", 0m, new DateOnly(2026, 3, 25), "invalid"));
        var writeOff = () => service.ApplyWriteOffAsync(loan.LoanId, new ApplyWriteOffRequest(0m, new DateOnly(2026, 3, 25), "invalid"));

        var mixedPaymentException = await Assert.ThrowsAsync<DirectLendingCommandException>(mixedPayment);
        var feeException = await Assert.ThrowsAsync<DirectLendingCommandException>(fee);
        var writeOffException = await Assert.ThrowsAsync<DirectLendingCommandException>(writeOff);

        mixedPaymentException.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
        feeException.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
        writeOffException.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
    }

    [Fact]
    public async Task ProjectionAndReconciliation_ShouldThrowNotFound_WhenLoanIsMissing()
    {
        var service = new InMemoryDirectLendingService();
        var missingLoanId = Guid.NewGuid();

        var projection = () => service.RequestProjectionAsync(missingLoanId, new DateOnly(2026, 4, 1));
        var reconciliation = () => service.ReconcileAsync(missingLoanId);

        var projectionException = await Assert.ThrowsAsync<DirectLendingCommandException>(projection);
        var reconciliationException = await Assert.ThrowsAsync<DirectLendingCommandException>(reconciliation);

        projectionException.Error.Code.Should().Be(DirectLendingErrorCode.NotFound);
        reconciliationException.Error.Code.Should().Be(DirectLendingErrorCode.NotFound);
    }

    [Fact]
    public async Task ChargePrepaymentPenaltyAsync_ShouldAddPenaltyToBalances()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequestWithPenaltyRate(0.02m));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(500_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-3"));

        var servicing = await service.ChargePrepaymentPenaltyAsync(
            loan.LoanId,
            new ChargePrepaymentPenaltyRequest(500_000m, new DateOnly(2026, 3, 24), "prepay-ext-1"));

        servicing.Should().NotBeNull();
        servicing!.Balances.PenaltyAccruedUnpaid.Should().Be(10_000m); // 500_000 * 0.02
    }

    [Fact]
    public async Task ChargePrepaymentPenaltyAsync_ShouldRejectStalePrincipalBasis()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequestWithPenaltyRate(0.02m));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(500_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-3"));

        var act = () => service.ChargePrepaymentPenaltyAsync(
            loan.LoanId,
            new ChargePrepaymentPenaltyRequest(400_000m, new DateOnly(2026, 3, 24), "stale-basis"));

        var exception = await Assert.ThrowsAsync<DirectLendingCommandException>(act);
        var servicing = await service.GetServicingStateAsync(loan.LoanId);

        exception.Error.Code.Should().Be(DirectLendingErrorCode.ConcurrencyConflict);
        servicing!.Balances.PenaltyAccruedUnpaid.Should().Be(0m);
    }

    [Fact]
    public async Task ChargePrepaymentPenaltyAsync_ShouldThrowValidation_WhenPrepaymentNotAllowed()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());

        // Amend terms to disallow prepayment
        var currentTerms = loan.CurrentTerms;
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-4"));
        await service.AmendTermsAsync(loan.LoanId, new AmendLoanTermsRequest(
            currentTerms with { PrepaymentAllowed = false },
            "Prepayment blocked per covenant waiver"));

        var act = () => service.ChargePrepaymentPenaltyAsync(
            loan.LoanId,
            new ChargePrepaymentPenaltyRequest(100_000m, new DateOnly(2026, 3, 25), null));

        var ex = await Assert.ThrowsAsync<DirectLendingCommandException>(act);
        ex.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
    }


    [Fact]
    public async Task PostDailyAccrualAsync_NegativeAllInRate_RefusesInsteadOfPostingZero()
    {
        // Review P3 / owner decision 2026-11-11 ("never floor"): a negative all-in rate used to post
        // a silent zero accrual because the day-count kernel returns 0 for a non-positive rate.
        var service = new InMemoryDirectLendingService();
        var request = BuildCreateRequest();
        var loan = await service.CreateLoanAsync(request with { Terms = request.Terms with { FixedAnnualRate = -0.001m } });
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(250_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-neg"));

        var act = () => service.PostDailyAccrualAsync(loan.LoanId, new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)));

        var failure = await act.Should().ThrowAsync<DirectLendingCommandException>();
        failure.Which.Error.Code.Should().Be(DirectLendingErrorCode.NegativeInterestUnsupported);
        (await service.GetServicingStateAsync(loan.LoanId))!.AccrualEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task PostDailyAccrualAsync_NegativeRateWithDeclaredFloor_AccruesAtTheFloor()
    {
        var service = new InMemoryDirectLendingService();
        var request = BuildCreateRequest();
        var loan = await service.CreateLoanAsync(request with
        {
            Terms = request.Terms with { FixedAnnualRate = -0.001m, EffectiveRateFloor = 0m }
        });
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(250_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-floor"));

        var entry = await service.PostDailyAccrualAsync(loan.LoanId, new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)));

        entry.Should().NotBeNull("a declared contractual floor is the one sanctioned way to floor the rate");
        entry!.InterestAmount.Should().Be(0m);
    }

    private static CreateLoanRequest BuildCreateRequest() =>
        new(
            LoanId: Guid.NewGuid(),
            FacilityName: "Adventure Works Senior Loan",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Adventure Works Borrower", Guid.NewGuid()),
            EffectiveDate: new DateOnly(2026, 3, 22),
            Terms: new DirectLendingTermsDto(
                OriginationDate: new DateOnly(2026, 3, 22),
                MaturityDate: new DateOnly(2029, 3, 22),
                CommitmentAmount: 1_000_000m,
                BaseCurrency: CurrencyCode.USD,
                RateTypeKind: RateTypeKind.Fixed,
                FixedAnnualRate: 0.08m,
                InterestIndexName: null,
                SpreadBps: null,
                FloorRate: null,
                CapRate: null,
                DayCountBasis: DayCountBasis.Act360,
                PaymentFrequency: PaymentFrequency.Quarterly,
                AmortizationType: AmortizationType.InterestOnly,
                CommitmentFeeRate: 0.03m,
                DefaultRateSpreadBps: 200m,
                PrepaymentAllowed: true,
                CovenantsJson: "{\"leverage\": \"<= 4.0x\"}"));

    private static CreateLoanRequest BuildCreateRequestWithPenaltyRate(decimal penaltyRate) =>
        new(
            LoanId: Guid.NewGuid(),
            FacilityName: "Adventure Works Senior Loan",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Adventure Works Borrower", Guid.NewGuid()),
            EffectiveDate: new DateOnly(2026, 3, 22),
            Terms: new DirectLendingTermsDto(
                OriginationDate: new DateOnly(2026, 3, 22),
                MaturityDate: new DateOnly(2029, 3, 22),
                CommitmentAmount: 1_000_000m,
                BaseCurrency: CurrencyCode.USD,
                RateTypeKind: RateTypeKind.Fixed,
                FixedAnnualRate: 0.08m,
                InterestIndexName: null,
                SpreadBps: null,
                FloorRate: null,
                CapRate: null,
                DayCountBasis: DayCountBasis.Act360,
                PaymentFrequency: PaymentFrequency.Quarterly,
                AmortizationType: AmortizationType.InterestOnly,
                CommitmentFeeRate: 0.03m,
                DefaultRateSpreadBps: 200m,
                PrepaymentAllowed: true,
                CovenantsJson: "{\"leverage\": \"<= 4.0x\"}",
                PrepaymentPenaltyRate: penaltyRate));
}
