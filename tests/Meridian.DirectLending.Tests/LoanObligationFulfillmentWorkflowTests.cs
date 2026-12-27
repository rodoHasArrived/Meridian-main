using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.DirectLending.Tests;

/// <summary>
/// The obligation view read through the Direct Lending service after real servicing commands:
/// a retained projection, two principal receipts, a term amendment and a fresh read.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class LoanObligationFulfillmentWorkflowTests
{
    private static readonly DateOnly Activation = new(2026, 3, 23);
    private static readonly DateOnly Maturity = new(2029, 3, 22);
    private static readonly DateTimeOffset ReadAt = new(2029, 3, 22, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PartialThenFullPrincipalReceipt_IsCoveredFromRetainedAllocations_WithoutPostingOrReconciling()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await CreateDrawnLoanAsync(service, 100m);
        var run = await service.RequestProjectionAsync(loan.LoanId);

        await service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(60m, new DateOnly(2026, 6, 30),
            new PaymentBreakdownDto(0m, 0m, 0m, 0m, 60m), "principal-60"));
        var partial = await ReadAsync(service, loan.LoanId);

        var principal = partial.Obligations.Single(row => row.Component == "Principal");
        partial.Basis!.ProjectionRunId.Should().Be(run.ProjectionRunId);
        principal.DueDate.Should().Be(Maturity);
        principal.ExpectedAmount.Should().Be(100m);
        principal.AttributedAmount.Should().Be(60m);
        principal.OutstandingAmount.Should().Be(40m);
        principal.FulfillmentStatus.Should().Be("Partial");
        principal.Receipts.Should().ContainSingle().Which.ExternalRef.Should().Be("principal-60");

        await service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(40m, new DateOnly(2026, 9, 30),
            new PaymentBreakdownDto(0m, 0m, 0m, 0m, 40m), "principal-40"));
        var journalsBeforeRead = (await service.GetJournalsAsync(loan.LoanId)).Count;
        var fulfilled = await ReadAsync(service, loan.LoanId);

        fulfilled.Obligations.Single(row => row.Component == "Principal").FulfillmentStatus.Should().Be("Fulfilled");
        fulfilled.Obligations.Single(row => row.Component == "Principal").DaysLate.Should().Be(0, "both receipts settled before maturity");

        // Reading is side-effect free: a repeat read over the same retained records is identical, and no
        // projection, reconciliation run or journal was created by either read.
        (await ReadAsync(service, loan.LoanId)).Should().BeEquivalentTo(fulfilled, options => options.WithStrictOrdering());
        (await service.GetProjectionsAsync(loan.LoanId)).Should().ContainSingle();
        (await service.GetReconciliationRunsAsync(loan.LoanId)).Should().BeEmpty();
        (await service.GetJournalsAsync(loan.LoanId)).Should().HaveCount(journalsBeforeRead, "reading posts nothing");
        fulfilled.Reconciliation.Should().BeNull();
    }

    [Fact]
    public async Task AmendedTerms_ShowRevisedExpectationBesideTheOriginalRun()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await CreateDrawnLoanAsync(service, 1_000m);
        var original = await service.RequestProjectionAsync(loan.LoanId);
        var terms = (await service.GetLoanAsync(loan.LoanId))!.CurrentTerms;
        await service.AmendTermsAsync(loan.LoanId, new AmendLoanTermsRequest(terms with { FixedAnnualRate = 0.10m }, "Synthetic repricing"));
        var revised = await service.RequestProjectionAsync(loan.LoanId);

        var view = await ReadAsync(service, loan.LoanId);

        view.Basis!.ProjectionRunId.Should().Be(revised.ProjectionRunId);
        view.Basis.LoanTermsVersion.Should().Be(revised.LoanTermsVersion);
        view.PriorBasis!.ProjectionRunId.Should().Be(original.ProjectionRunId);
        var interest = view.Obligations.Where(row => row.Component == "Interest").ToArray();
        interest.Should().NotBeEmpty();
        interest.Should().OnlyContain(row => row.PriorExpectedAmount.HasValue && row.PriorExpectedAmount < row.ExpectedAmount,
            "a higher rate raises every interest expectation, and the original amount stays inspectable");
        (await service.GetProjectedCashFlowsAsync(original.ProjectionRunId)).Should().NotBeEmpty("the original run is retained, not overwritten");
    }

    [Fact]
    public async Task UnknownLoan_ReturnsNull_AndNoProjectionIsRequested()
    {
        var service = new InMemoryDirectLendingService();

        var view = await LoanObligationFulfillmentReader.ReadAsync(service, Guid.NewGuid(), Maturity, 0, ReadAt);

        view.Should().BeNull();
    }

    [Fact]
    public async Task LoanWithoutAProjection_IsUnavailable()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await CreateDrawnLoanAsync(service, 100m);

        var view = await ReadAsync(service, loan.LoanId);

        view.Status.Should().Be("Unavailable");
        view.Obligations.Should().BeEmpty();
        (await service.GetProjectionsAsync(loan.LoanId)).Should().BeEmpty("reading never requests a projection");
    }

    [Fact]
    public async Task Agenda_PlacesEachLoansObligationsOnOneList_WithoutProjectingReconcilingOrPosting()
    {
        var service = new InMemoryDirectLendingService();
        var projected = await CreateDrawnLoanAsync(service, 100m);
        var unprojected = await CreateDrawnLoanAsync(service, 50m);
        await service.RequestProjectionAsync(projected.LoanId);
        await service.ApplyMixedPaymentAsync(projected.LoanId, new ApplyMixedPaymentRequest(60m, new DateOnly(2026, 6, 30),
            new PaymentBreakdownDto(0m, 0m, 0m, 0m, 60m), "principal-60"));
        var journalsBefore = (await service.GetJournalsAsync(projected.LoanId)).Count;

        var agenda = await LoanObligationAgendaReader.ReadAsync(service, Maturity, 0, 7, ReadAt);

        var single = await ReadAsync(service, projected.LoanId);
        agenda.Items.Where(item => item.LoanId == projected.LoanId).Select(item => (item.ProjectedCashFlowId, item.OutstandingAmount))
            .Should().BeEquivalentTo(single.Obligations.Select(row => (row.ProjectedCashFlowId, row.OutstandingAmount)),
                "the agenda reuses the loan's own obligation view rather than recomputing it");
        var principal = agenda.Items.Single(item => item.LoanId == projected.LoanId && item.Component == "Principal");
        principal.OutstandingAmount.Should().Be(40m);
        principal.Attention.Should().Be("DueToday");
        agenda.Loans.Single(loan => loan.LoanId == unprojected.LoanId).ViewStatus.Should().Be("Unavailable");
        agenda.Items.Should().NotContain(item => item.LoanId == unprojected.LoanId);
        agenda.Status.Should().Be("Partial");

        // A repeat read (for example after a restart) is identical and creates nothing.
        (await LoanObligationAgendaReader.ReadAsync(service, Maturity, 0, 7, ReadAt)).Should().BeEquivalentTo(agenda, options => options.WithStrictOrdering());
        (await service.GetProjectionsAsync(unprojected.LoanId)).Should().BeEmpty("reading the agenda never requests a projection");
        (await service.GetReconciliationRunsAsync(projected.LoanId)).Should().BeEmpty();
        (await service.GetJournalsAsync(projected.LoanId)).Should().HaveCount(journalsBefore, "reading posts nothing");
    }

    private static Task<LoanObligationFulfillmentDto> ReadAsync(InMemoryDirectLendingService service, Guid loanId) =>
        LoanObligationFulfillmentReader.ReadAsync(service, loanId, Maturity, 0, ReadAt)!;

    private static async Task<LoanContractDetailDto> CreateDrawnLoanAsync(InMemoryDirectLendingService service, decimal drawn)
    {
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(
            LoanId: Guid.NewGuid(),
            FacilityName: "Synthetic Obligation Facility",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Synthetic Borrower", Guid.NewGuid()),
            EffectiveDate: new DateOnly(2026, 3, 22),
            Terms: new DirectLendingTermsDto(
                OriginationDate: new DateOnly(2026, 3, 22),
                MaturityDate: Maturity,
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
                CovenantsJson: "{}")));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(Activation));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(drawn, Activation, Activation, "synthetic-draw"));
        return loan;
    }
}
