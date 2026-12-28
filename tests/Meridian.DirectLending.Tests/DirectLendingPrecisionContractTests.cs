using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.DirectLending.Tests;

public sealed partial class DirectLendingPrecisionContractTests
{
    [Fact]
    public async Task Local_WorkflowReadsHonorCancellation()
    {
        var service = new InMemoryDirectLendingService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var loanId = Guid.NewGuid();
        await FluentActions.Awaiting(() => service.GetCashTransactionsAsync(loanId, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => service.GetProjectedCashFlowsAsync(Guid.NewGuid(), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => service.GetReconciliationExceptionsAsync(cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => service.GetRebuildCheckpointsAsync(cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => service.RebuildAllAsync(cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        (await service.GetRebuildCheckpointsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Local_ConcurrentFeeWritesAndReadsRetainCompleteSnapshots()
    {
        var service = new InMemoryDirectLendingService();
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(async () =>
        {
            await start.Task;
            for (var i = 0; i < 100; i++)
                await service.AssessFeeAsync(loan.LoanId, new AssessFeeRequest("Service", 1m, date, null));
        });
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            for (var i = 0; i < 100; i++)
            {
                var fees = await service.GetFeeBalancesAsync(loan.LoanId);
                fees.Should().OnlyContain(fee => fee.OriginalAmount == 1m);
            }
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(readers.Append(writer)).WaitAsync(TimeSpan.FromSeconds(10));
        (await service.GetFeeBalancesAsync(loan.LoanId)).Should().HaveCount(100);
    }

    [Fact]
    public Task Local_ServicingRejectsInexactAmounts() =>
        AssertContractAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ServicingRejectsInexactAmountsAfterReload()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertContractAsync(db!.Service);
    }

    [Fact]
    public Task Local_LifecycleRetriesDoNotReapplyFinancialEffects() =>
        AssertLifecycleRetryContractAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_LifecycleRetriesDoNotReapplyFinancialEffects()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertLifecycleRetryContractAsync(db!.Service);
    }

    [Fact]
    public Task Local_MissingLoanAndJournalReturnNoResult() =>
        AssertMissingResourcesAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_MissingLoanAndJournalReturnNoResult()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertMissingResourcesAsync(db!.Service);
    }

    [Fact]
    public Task Local_AmendmentDoesNotInventAnEffectiveDate() =>
        AssertAmendmentDateAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_AmendmentDoesNotInventAnEffectiveDate()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertAmendmentDateAsync(db!.Service);
    }

    [Fact]
    public Task Local_ContractCommandsAreIdempotent() =>
        AssertContractRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ContractCommandsAreIdempotent()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertContractRetryAsync(db!.Service);
    }

    [Fact]
    public Task Local_RebuildNormalizesFacilityName() =>
        AssertRebuiltFacilityNameAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_RebuildNormalizesFacilityName()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertRebuiltFacilityNameAsync(db!.Service);
    }

    private static async Task AssertRebuiltFacilityNameAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "  Facility  ",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        loan.FacilityName.Should().Be("Facility");
        var rebuilt = await service.RebuildStateFromHistoryAsync(loan.LoanId);
        rebuilt!.Contract.FacilityName.Should().Be("Facility");
    }

    [Fact]
    public Task Local_RateResetRetryChecksRequestedSpread() =>
        AssertRateResetRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_RateResetRetryChecksRequestedSpread()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertRateResetRetryAsync(db!.Service);
    }

    [Fact]
    public Task Local_PrepaymentPenaltyRequiresActiveLoanAndReplaysOnce() =>
        AssertPrepaymentPenaltyAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_PrepaymentPenaltyRequiresActiveLoanAndReplaysOnce()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertPrepaymentPenaltyAsync(db!.Service);
    }

    [Theory]
    [InlineData(true, 0.28, 0.10)]
    [InlineData(false, 0.14, 0.05)]
    public Task Local_DailyAccrualAppliesEffectiveRateBounds(bool floor, decimal expectedInterest, decimal expectedRate) =>
        AssertRateBoundAccrualAsync(new InMemoryDirectLendingService(), floor, expectedInterest, expectedRate);

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_DailyAccrualAppliesEffectiveRateBounds()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertRateBoundAccrualAsync(db!.Service, true, 0.28m, 0.10m);
        await AssertRateBoundAccrualAsync(db.Service, false, 0.14m, 0.05m);
    }

    [Fact]
    public Task Local_DailyAccrualRetryRetainsTheOriginalEntry() =>
        AssertAccrualRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_DailyAccrualRetryRetainsTheOriginalEntry()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertAccrualRetryAsync(db!.Service);
    }

    private static async Task AssertAccrualRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(1000m, date, date, "draw"));
        var request = new PostDailyAccrualRequest(date);
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var first = (await service.PostDailyAccrualAsync(loan.LoanId, request, metadata))!;
        await service.PostDailyAccrualAsync(loan.LoanId, new PostDailyAccrualRequest(date.AddDays(1)));
        var balance = (await service.GetServicingStateAsync(loan.LoanId))!.Balances;
        var retry = (await service.PostDailyAccrualAsync(loan.LoanId, request, metadata))!;
        retry.AccrualEntryId.Should().Be(first.AccrualEntryId);
        retry.InterestAmount.Should().Be(first.InterestAmount);
        var changed = () => service.PostDailyAccrualAsync(loan.LoanId,
            new PostDailyAccrualRequest(date.AddDays(2)), metadata);
        (await changed.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);
        (await service.GetServicingStateAsync(loan.LoanId))!.Balances.Should().Be(balance);
        (await service.GetHistoryAsync(loan.LoanId)).Should().ContainSingle(entry => entry.CommandId == metadata.CommandId);
    }

    private static async Task AssertRateBoundAccrualAsync(
        IDirectLendingService service, bool floor, decimal expectedInterest, decimal expectedRate)
    {
        var date = new DateOnly(2026, 3, 22);
        var terms = Terms(CurrencyCode.USD, date) with
        {
            EffectiveRateFloor = floor ? 0.10m : null,
            EffectiveRateCap = floor ? null : 0.05m
        };
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(1000m, date, date, "draw"));
        var accrual = await service.PostDailyAccrualAsync(loan.LoanId, new PostDailyAccrualRequest(date));
        // USD 1,000 × 10% or 5% ÷ 360, rounded to the nearest cent.
        accrual!.InterestAmount.Should().Be(expectedInterest);
        accrual.AnnualRateApplied.Should().Be(expectedRate);
    }

    [Fact]
    public Task Local_YenLoanChargesWholeYen_ButAccruesDailyInterestExactly() =>
        AssertYenAmountsAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_YenLoanChargesWholeYen_ButAccruesDailyInterestExactly()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertYenAmountsAsync(db!.Service);
    }

    private static async Task AssertYenAmountsAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        foreach (var (currency, penalty, fractionalFlows) in new[] { (CurrencyCode.USD, 2_469.14m, true), (CurrencyCode.JPY, 2_469m, false) })
        {
            var terms = Terms(currency, date) with { CommitmentAmount = 1_000_000m, PrepaymentPenaltyRate = 0.02m };
            var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), $"Facility {currency}",
                new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms));
            await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
            await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(123_457m, date, date, $"draw-{currency}"));

            await service.PostDailyAccrualAsync(loan.LoanId, new PostDailyAccrualRequest(date));
            var charged = await service.ChargePrepaymentPenaltyAsync(loan.LoanId,
                new ChargePrepaymentPenaltyRequest(123_457m, date, $"penalty-{currency}"));
            var run = await service.RequestProjectionAsync(loan.LoanId, date.AddMonths(6));
            var interest = (await service.GetProjectedCashFlowsAsync(run.ProjectionRunId)).Where(flow => flow.FlowType == "Interest").ToArray();

            charged!.Balances.PenaltyAccruedUnpaid.Should().Be(penalty);
            charged.Balances.InterestAccruedUnpaid.Should().Be(27.43m, "whole-yen days would repeat one error every day");
            interest.Should().NotBeEmpty();
            interest.Any(flow => flow.Amount != decimal.Truncate(flow.Amount)).Should().Be(fractionalFlows, "{0} projections", currency);
        }
    }

    private static async Task AssertPrepaymentPenaltyAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var terms = Terms(CurrencyCode.USD, date) with { PrepaymentPenaltyRate = 0.02m };
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms));
        var request = new ChargePrepaymentPenaltyRequest(100m, date, "penalty");
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var draft = () => service.ChargePrepaymentPenaltyAsync(loan.LoanId, request, metadata);
        (await draft.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Validation);

        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100m, date, date, "draw"));
        var first = await service.ChargePrepaymentPenaltyAsync(loan.LoanId, request, metadata);
        first!.Balances.PenaltyAccruedUnpaid.Should().Be(2m);
        await service.ApplyPrincipalPaymentAsync(loan.LoanId, new ApplyPrincipalPaymentRequest(20m, date, "payment"));
        var replay = await service.ChargePrepaymentPenaltyAsync(loan.LoanId, request, metadata);
        replay!.Balances.PenaltyAccruedUnpaid.Should().Be(2m);
        replay.Balances.PrincipalOutstanding.Should().Be(80m);
        var changed = () => service.ChargePrepaymentPenaltyAsync(loan.LoanId,
            request with { OutstandingPrincipal = 80m }, metadata);
        (await changed.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);
        (await service.GetHistoryAsync(loan.LoanId)).Should().ContainSingle(entry => entry.CommandId == metadata.CommandId);
    }

    private static async Task AssertRateResetRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var terms = Terms(CurrencyCode.USD, date) with
        {
            RateTypeKind = RateTypeKind.Floating,
            FixedAnnualRate = null,
            InterestIndexName = "SOFR",
            SpreadBps = 100m
        };
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms));
        var request = new ApplyRateResetRequest(date, 0.04m, null, "fixing");
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var first = await service.ApplyRateResetAsync(loan.LoanId, request, metadata);
        (await service.ApplyRateResetAsync(loan.LoanId, request, metadata))!.CurrentRateReset
            .Should().Be(first!.CurrentRateReset);
        var changed = () => service.ApplyRateResetAsync(loan.LoanId, request with { SpreadBps = 100m }, metadata);
        (await changed.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);
        (await service.GetHistoryAsync(loan.LoanId)).Should().ContainSingle(entry => entry.CommandId == metadata.CommandId);
    }

    private static async Task AssertContractRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var terms = Terms(CurrencyCode.USD, date);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms));
        var activation = new ActivateLoanRequest(date);
        var activationMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        await service.ActivateLoanAsync(loan.LoanId, activation, activationMetadata);
        await service.ActivateLoanAsync(loan.LoanId, activation, activationMetadata);
        var changedActivation = () => service.ActivateLoanAsync(loan.LoanId,
            activation with { ActivationDate = date.AddDays(1) }, activationMetadata);
        (await changedActivation.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);

        var amendment = new AmendLoanTermsRequest(terms with { CommitmentAmount = 1200m }, "increase");
        var amendmentMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        await service.AmendTermsAsync(loan.LoanId, amendment, amendmentMetadata);
        await service.AmendTermsAsync(loan.LoanId, amendment, amendmentMetadata);
        var changedAmendment = () => service.AmendTermsAsync(loan.LoanId,
            amendment with { AmendmentReason = "changed" }, amendmentMetadata);
        (await changedAmendment.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);

        (await service.GetTermsVersionsAsync(loan.LoanId)).Should().HaveCount(2);
        var history = await service.GetHistoryAsync(loan.LoanId);
        history.Should().ContainSingle(entry => entry.CommandId == activationMetadata.CommandId);
        history.Should().ContainSingle(entry => entry.CommandId == amendmentMetadata.CommandId);
    }

    [Fact]
    public Task Local_OutOfOrderDrawdownsRepayEarliestLotFirst() =>
        AssertEarliestDrawdownRepaidAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_OutOfOrderDrawdownsRepayEarliestLotFirst()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertEarliestDrawdownRepaidAsync(db!.Service);
    }

    [Fact]
    public Task Local_PaymentRetriesDoNotMoveCashTwice() =>
        AssertPaymentRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_PaymentRetriesDoNotMoveCashTwice()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertPaymentRetryAsync(db!.Service);
    }

    [Fact]
    public Task Local_UnappliedCashRetryChecksRequestedAllocation() =>
        AssertUnappliedCashRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_UnappliedCashRetryChecksRequestedAllocation()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertUnappliedCashRetryAsync(db!.Service);
    }

    private static async Task AssertUnappliedCashRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100m, date, date, "draw"));
        await service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(101m, date, null, "excess"));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(10m, date, date, "new draw"));

        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var request = new ApplyUnappliedCashRequest(1m, date, null, "apply");
        var applied = (await service.ApplyUnappliedCashAsync(loan.LoanId, request, metadata))!;
        applied.Balances.PrincipalOutstanding.Should().Be(9m);
        applied.Balances.UnappliedCash.Should().Be(0m);
        var count = (await service.GetHistoryAsync(loan.LoanId)).Count;
        (await service.ApplyUnappliedCashAsync(loan.LoanId, request, metadata))!.Balances.Should().Be(applied.Balances);
        var changed = () => service.ApplyUnappliedCashAsync(loan.LoanId,
            request with { Breakdown = new PaymentBreakdownDto(0m, 0m, 0m, 0m, 1m) }, metadata);
        (await changed.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(count);
        (await service.GetServicingStateAsync(loan.LoanId))!.Balances.Should().Be(applied.Balances);

        await service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(11m, date, null, "more excess"));
        var refund = new RefundUnappliedCashRequest(1m, date, "refund");
        var refundMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        await service.RefundUnappliedCashAsync(loan.LoanId, refund, refundMetadata);
        (await service.RefundUnappliedCashAsync(loan.LoanId, refund with { ExternalRef = " refund " }, refundMetadata))!
            .Balances.UnappliedCash.Should().Be(1m);
        await service.TransitionLoanStatusAsync(loan.LoanId, new TransitionLoanStatusRequest(LoanStatus.Defaulted, "default", date));
        var current = (await service.GetServicingStateAsync(loan.LoanId))!;
        count = (await service.GetHistoryAsync(loan.LoanId)).Count;
        (await service.ApplyUnappliedCashAsync(loan.LoanId, request, metadata))!.Balances.Should().Be(current.Balances);
        (await service.RefundUnappliedCashAsync(loan.LoanId, refund, refundMetadata))!.Balances.Should().Be(current.Balances);
        var changedRefund = () => service.RefundUnappliedCashAsync(loan.LoanId, refund with { Amount = 2m }, refundMetadata);
        (await changedRefund.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);
        var newRefund = () => service.RefundUnappliedCashAsync(loan.LoanId, refund);
        (await newRefund.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Validation);
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(count);
    }

    [Fact]
    public Task Local_ConcurrentPaymentRetriesDoNotMoveCashTwice() =>
        AssertConcurrentPaymentRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ConcurrentPaymentRetriesDoNotMoveCashTwice()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertConcurrentPaymentRetryAsync(db!.Service);
    }

    [Fact]
    public Task Local_ConcurrentFullHaircutRetriesRetainOneRestructuring() =>
        AssertConcurrentRestructuringRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ConcurrentFullHaircutRetriesRetainOneRestructuring()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertConcurrentRestructuringRetryAsync(db!.Service);
    }

    [Fact]
    public Task Local_ConcurrentConflictingRestructuringsRetainOneMutation() =>
        AssertConcurrentRestructuringConflictAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ConcurrentConflictingRestructuringsRetainOneMutation()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertConcurrentRestructuringConflictAsync(db!.Service);
    }

    private static async Task AssertConcurrentRestructuringRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100m, date, date, "draw"));
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var request = new RestructureLoanRequest(RestructuringType.PrincipalHaircut, "workout", date, HaircutAmount: 100m);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return await service.RestructureLoanAsync(loan.LoanId, request, metadata);
        })).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));
        results.Should().OnlyContain(result => result != null && result.Status == LoanStatus.Workout);
        (await service.GetServicingStateAsync(loan.LoanId))!.Balances.PrincipalOutstanding.Should().Be(0m);
        (await service.GetHistoryAsync(loan.LoanId)).Should().ContainSingle(entry => entry.CommandId == metadata.CommandId);
        var rebuilt = await service.RebuildStateFromHistoryAsync(loan.LoanId);
        rebuilt!.Servicing.Balances.PrincipalOutstanding.Should().Be(0m);
    }

    private static async Task AssertConcurrentRestructuringConflictAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100m, date, date, "draw"));
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new[] { 30m, 40m }.Select(amount => Task.Run(async () =>
        {
            await start.Task;
            try
            {
                await service.RestructureLoanAsync(loan.LoanId,
                    new RestructureLoanRequest(RestructuringType.PrincipalHaircut, "workout", date, HaircutAmount: amount), metadata);
                return (Amount: amount, Error: (DirectLendingErrorCode?)null);
            }
            catch (DirectLendingCommandException error)
            {
                return (Amount: amount, Error: (DirectLendingErrorCode?)error.Error.Code);
            }
        })).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));
        results.Should().ContainSingle(result => result.Error == null);
        results.Should().ContainSingle(result => result.Error == DirectLendingErrorCode.Conflict);
        var expectedPrincipal = 100m - results.Single(result => result.Error == null).Amount;
        (await service.GetServicingStateAsync(loan.LoanId))!.Balances.PrincipalOutstanding.Should().Be(expectedPrincipal);
        (await service.GetHistoryAsync(loan.LoanId)).Should().ContainSingle(entry => entry.CommandId == metadata.CommandId);
        var rebuilt = await service.RebuildStateFromHistoryAsync(loan.LoanId);
        rebuilt!.Servicing.Balances.PrincipalOutstanding.Should().Be(expectedPrincipal);
    }

    private static async Task AssertConcurrentPaymentRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));

        var drawMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var draw = new BookDrawdownRequest(100m, date, date, "draw");
        await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => service.BookDrawdownAsync(loan.LoanId, draw, drawMetadata)));

        var principalMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var principal = new ApplyPrincipalPaymentRequest(20m, date, "principal");
        await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => service.ApplyPrincipalPaymentAsync(loan.LoanId, principal, principalMetadata)));

        var mixedMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var mixed = new ApplyMixedPaymentRequest(10m, date, null, "mixed");
        await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => service.ApplyMixedPaymentAsync(loan.LoanId, mixed, mixedMetadata)));

        (await service.GetServicingStateAsync(loan.LoanId))!.Balances.PrincipalOutstanding.Should().Be(70m);
        (await service.GetCashTransactionsAsync(loan.LoanId)).Should().ContainSingle();
        var history = await service.GetHistoryAsync(loan.LoanId);
        history.Should().ContainSingle(entry => entry.CommandId == drawMetadata.CommandId);
        history.Should().ContainSingle(entry => entry.CommandId == principalMetadata.CommandId);
        history.Should().ContainSingle(entry => entry.CommandId == mixedMetadata.CommandId);
    }

    private static async Task AssertPaymentRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        var drawMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var draw = new BookDrawdownRequest(100m, date, date, "draw");
        await service.BookDrawdownAsync(loan.LoanId, draw, drawMetadata);
        var drawCount = (await service.GetHistoryAsync(loan.LoanId)).Count;
        (await service.BookDrawdownAsync(loan.LoanId, draw, drawMetadata))!.Balances.PrincipalOutstanding.Should().Be(100m);
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(drawCount);
        var changedDraw = () => service.BookDrawdownAsync(loan.LoanId, draw with { Amount = 101m }, drawMetadata);
        (await changedDraw.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);

        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var mixed = new ApplyMixedPaymentRequest(10m, date, null, "mixed");
        var first = await service.ApplyMixedPaymentAsync(loan.LoanId, mixed, metadata);
        var count = (await service.GetHistoryAsync(loan.LoanId)).Count;
        (await service.ApplyMixedPaymentAsync(loan.LoanId, mixed, metadata))!.Balances.Should().Be(first!.Balances);
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(count);
        (await service.GetCashTransactionsAsync(loan.LoanId)).Should().ContainSingle();
        var changed = () => service.ApplyMixedPaymentAsync(loan.LoanId, mixed with { ExternalRef = "changed" }, metadata);
        (await changed.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);

        metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var principal = new ApplyPrincipalPaymentRequest(150m, date, "principal");
        first = await service.ApplyPrincipalPaymentAsync(loan.LoanId, principal, metadata);
        first!.Balances.PrincipalOutstanding.Should().Be(0m);
        count = (await service.GetHistoryAsync(loan.LoanId)).Count;
        (await service.ApplyPrincipalPaymentAsync(loan.LoanId, principal, metadata))!.Balances.Should().Be(first.Balances);
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(count);
        var conflicting = () => service.ApplyPrincipalPaymentAsync(loan.LoanId, principal with { Amount = 100m }, metadata);
        (await conflicting.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);
    }

    private static async Task AssertEarliestDrawdownRepaidAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(40m, date.AddDays(2), date.AddDays(2), "later"));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(60m, date.AddDays(1), date.AddDays(1), "earlier"));
        var state = await service.ApplyPrincipalPaymentAsync(loan.LoanId,
            new ApplyPrincipalPaymentRequest(30m, date.AddDays(3), "payment"));
        state!.Balances.PrincipalOutstanding.Should().Be(70m);
        state.DrawdownLots.Select(lot => (lot.ExternalRef, lot.RemainingPrincipal))
            .Should().Equal(("earlier", 30m), ("later", 40m));
        var rebuilt = await service.RebuildStateFromHistoryAsync(loan.LoanId);
        rebuilt!.Servicing.DrawdownLots.Select(lot => (lot.ExternalRef, lot.RemainingPrincipal))
            .Should().Equal(("earlier", 30m), ("later", 40m));
    }

    private static async Task AssertAmendmentDateAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2020, 3, 22);
        var terms = Terms(CurrencyCode.USD, date);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms));
        var amended = await service.AmendTermsAsync(loan.LoanId,
            new AmendLoanTermsRequest(terms with { CommitmentAmount = 1200m }, "increase"));
        amended!.CurrentTerms.CommitmentAmount.Should().Be(1200m);
        var history = await service.GetHistoryAsync(loan.LoanId);
        var entry = history.Should().ContainSingle(item => item.EventType == "loan.terms-amended").Which;
        entry.EffectiveDate.Should().BeNull("the amendment request does not supply an effective date");
        entry.RecordedAt.Should().NotBe(default);
    }

    private static async Task AssertMissingResourcesAsync(IDirectLendingService service)
    {
        var id = Guid.NewGuid();
        var date = new DateOnly(2026, 3, 22);
        (await service.AmendTermsAsync(id, new AmendLoanTermsRequest(Terms(CurrencyCode.USD, date), "amend"))).Should().BeNull();
        (await service.ActivateLoanAsync(id, new ActivateLoanRequest(date))).Should().BeNull();
        (await service.BookDrawdownAsync(id, new BookDrawdownRequest(100m, date, date, "draw"))).Should().BeNull();
        (await service.AssessFeeAsync(id, new AssessFeeRequest("fee", 1m, date, null))).Should().BeNull();
        (await service.RemoveCollateralAsync(id, new RemoveCollateralRequest(Guid.NewGuid(), "released"))).Should().BeNull();
        (await service.TogglePikAsync(id, new TogglePikRequest(true, date, "elected"))).Should().BeNull();
        (await service.AmortizeDiscountPremiumAsync(id, new AmortizeDiscountPremiumRequest(date))).Should().BeNull();
        (await service.PostJournalAsync(Guid.NewGuid())).Should().BeNull();
    }

    private static async Task AssertContractAsync(IDirectLendingService service)
    {
        foreach (var (currency, amount) in new[] { (CurrencyCode.USD, 0.005m), (CurrencyCode.JPY, 0.5m) })
        {
            var date = new DateOnly(2026, 3, 22);
            var terms = Terms(currency, date);
            var request = new CreateLoanRequest(Guid.NewGuid(), "Facility",
                new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms);
            var invalid = terms with { CommitmentAmount = 1000m + amount };
            await AssertValidationAsync(() => service.CreateLoanAsync(request with { Terms = invalid }), "Commitment amount");
            var loan = await service.CreateLoanAsync(request);
            await AssertValidationAsync(() => service.AmendTermsAsync(
                loan.LoanId, new AmendLoanTermsRequest(invalid, "amend")), "Commitment amount");
            await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
            await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100m, date, date, "draw"));

            var before = (await service.GetServicingStateAsync(loan.LoanId))!;
            var historyCount = (await service.GetHistoryAsync(loan.LoanId)).Count;
            (Func<Task> Command, string Field)[] commands =
            [
                (() => service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(amount, date, date, "draw")), "Drawdown amount"),
                (() => service.ApplyPrincipalPaymentAsync(loan.LoanId, new ApplyPrincipalPaymentRequest(amount, date, "principal")), "Principal payment amount"),
                (() => service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(amount, date, null, "payment")), "Payment amount"),
                (() => service.AssessFeeAsync(loan.LoanId, new AssessFeeRequest("fee", amount, date, null)), "Fee amount"),
                (() => service.ApplyWriteOffAsync(loan.LoanId, new ApplyWriteOffRequest(amount, date, "write-off")), "Write-off amount"),
                (() => service.RestructureLoanAsync(loan.LoanId, new RestructureLoanRequest(
                    RestructuringType.PrincipalHaircut, "restructure", date, HaircutAmount: amount)), "Haircut amount")
            ];
            foreach (var (command, field) in commands)
            {
                await AssertValidationAsync(command, field);
                (await service.GetServicingStateAsync(loan.LoanId))!.Balances.Should().Be(before.Balances);
                (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(historyCount);
            }

            await service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(101m, date, null, "excess"));
            var withCash = (await service.GetServicingStateAsync(loan.LoanId))!;
            withCash.Balances.UnappliedCash.Should().Be(1m);
            historyCount = (await service.GetHistoryAsync(loan.LoanId)).Count;
            await AssertValidationAsync(() => service.ApplyUnappliedCashAsync(
                loan.LoanId, new ApplyUnappliedCashRequest(amount, date, null, "apply")), "Amount to apply");
            await AssertValidationAsync(() => service.RefundUnappliedCashAsync(
                loan.LoanId, new RefundUnappliedCashRequest(amount, date, "refund")), "Amount to refund");
            (await service.GetServicingStateAsync(loan.LoanId))!.Balances.Should().Be(withCash.Balances);
            (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(historyCount);
        }
    }

    private static async Task AssertLifecycleRetryContractAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100m, date, date, "draw"));

        var feeMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var fee = new AssessFeeRequest("Administration", 25m, date, "fee");
        await service.AssessFeeAsync(loan.LoanId, fee, feeMetadata);
        var feeHistory = (await service.GetHistoryAsync(loan.LoanId)).Count;
        var replay = await service.AssessFeeAsync(loan.LoanId, fee, feeMetadata);
        replay!.Balances.FeesAccruedUnpaid.Should().Be(25m);
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(feeHistory);
        (await service.GetFeeBalancesAsync(loan.LoanId)).Should().ContainSingle();
        var feeConflict = () => service.AssessFeeAsync(loan.LoanId, fee with { Amount = 26m }, feeMetadata);
        (await feeConflict.Should().ThrowAsync<DirectLendingCommandException>())
            .Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);

        async Task<LoanServicingStateDto> CheckRetryAsync(
            Func<DirectLendingCommandMetadataDto, Task<LoanServicingStateDto?>> execute,
            Func<DirectLendingCommandMetadataDto, Task<LoanServicingStateDto?>> changed)
        {
            var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
            var first = (await execute(metadata))!;
            var count = (await service.GetHistoryAsync(loan.LoanId)).Count;
            (await execute(metadata)).Should().BeEquivalentTo(first);
            (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(count);
            var conflict = () => changed(metadata);
            (await conflict.Should().ThrowAsync<DirectLendingCommandException>())
                .Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
            (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(count);
            return first;
        }

        var collateralRequest = new AddCollateralRequest(CollateralType.Equipment, "Machine", 200m, CurrencyCode.USD, date);
        var withCollateral = await CheckRetryAsync(
            metadata => service.AddCollateralAsync(loan.LoanId, collateralRequest, metadata),
            metadata => service.AddCollateralAsync(loan.LoanId, collateralRequest with { EstimatedValue = 201m }, metadata));
        var collateralId = withCollateral.Collateral!.Single().CollateralId;
        (await service.GetServicingStateAsync(loan.LoanId))!.Collateral.Should().ContainSingle()
            .Which.CollateralId.Should().Be(collateralId);
        var update = new UpdateCollateralValueRequest(collateralId, 175m, date);
        await CheckRetryAsync(
            metadata => service.UpdateCollateralValueAsync(loan.LoanId, update, metadata),
            metadata => service.UpdateCollateralValueAsync(loan.LoanId, update with { NewEstimatedValue = 174m }, metadata));
        var beforeMissing = (await service.GetHistoryAsync(loan.LoanId)).Count;
        await service.RemoveCollateralAsync(loan.LoanId, new RemoveCollateralRequest(Guid.NewGuid(), "not present"));
        await service.UpdateCollateralValueAsync(loan.LoanId, new UpdateCollateralValueRequest(Guid.NewGuid(), 1m, date));
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(beforeMissing);
        var removal = new RemoveCollateralRequest(collateralId, "released");
        await CheckRetryAsync(
            metadata => service.RemoveCollateralAsync(loan.LoanId, removal, metadata),
            metadata => service.RemoveCollateralAsync(loan.LoanId, removal with { Reason = "changed" }, metadata));
        var status = new TransitionLoanStatusRequest(LoanStatus.Defaulted, "default", date);
        await CheckRetryAsync(
            metadata => service.TransitionLoanStatusAsync(loan.LoanId, status, metadata),
            metadata => service.TransitionLoanStatusAsync(loan.LoanId, status with { Reason = "changed" }, metadata));
        var pik = new TogglePikRequest(true, date, "elected");
        await CheckRetryAsync(
            metadata => service.TogglePikAsync(loan.LoanId, pik, metadata),
            metadata => service.TogglePikAsync(loan.LoanId, pik with { EnablePik = false }, metadata));
        var amortization = new AmortizeDiscountPremiumRequest(date);
        await CheckRetryAsync(
            metadata => service.AmortizeDiscountPremiumAsync(loan.LoanId, amortization, metadata),
            metadata => service.AmortizeDiscountPremiumAsync(loan.LoanId, amortization with { AccrualDate = date.AddDays(1) }, metadata));

        var writeOffMetadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);
        var writeOff = new ApplyWriteOffRequest(150m, date, "loss");
        await service.ApplyWriteOffAsync(loan.LoanId, writeOff, writeOffMetadata);
        var writeOffHistory = (await service.GetHistoryAsync(loan.LoanId)).Count;
        replay = await service.ApplyWriteOffAsync(loan.LoanId, writeOff, writeOffMetadata);
        replay!.Balances.PrincipalOutstanding.Should().Be(0m);
        (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(writeOffHistory);
        var writeOffConflict = () => service.ApplyWriteOffAsync(
            loan.LoanId, writeOff with { Amount = 100m }, writeOffMetadata);
        (await writeOffConflict.Should().ThrowAsync<DirectLendingCommandException>())
            .Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        var current = (await service.GetServicingStateAsync(loan.LoanId))!;
        var rebuilt = (await service.RebuildStateFromHistoryAsync(loan.LoanId))!;
        rebuilt.Servicing.Balances.Should().Be(current.Balances);
        rebuilt.Servicing.Status.Should().Be(current.Status);
        rebuilt.Servicing.IsPikToggled.Should().Be(current.IsPikToggled);
        rebuilt.Servicing.DrawdownLots.Select(item => item.RemainingPrincipal)
            .Should().Equal(current.DrawdownLots.Select(item => item.RemainingPrincipal));
        (await service.RebuildAllAsync()).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(rebuilt);
    }

    private static DirectLendingTermsDto Terms(CurrencyCode currency, DateOnly date) =>
        new(date, date.AddYears(1), 1000m, currency, RateTypeKind.Fixed,
            0.08m, null, null, null, null, DayCountBasis.Act360, PaymentFrequency.Quarterly,
            AmortizationType.Bullet, null, null, true, null,
            SecurityMasterReference: new DirectLendingSecurityMasterReferenceDto(
                currency == CurrencyCode.JPY ? DirectLendingPostgresTestDatabase.YenSecurityId : DirectLendingPostgresTestDatabase.TestSecurityId,
                DirectLendingPostgresTestDatabase.TestSecuritySymbol,
                "integration-test-security-master", "integration-test-approval", "integration-test-ledger-map"));

    private static async Task AssertValidationAsync(Func<Task> command, string field)
    {
        var failure = await command.Should().ThrowAsync<DirectLendingCommandException>();
        failure.Which.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
        failure.Which.Error.Message.Should().Contain(field);
    }
}
