using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>
/// A servicer row is applied to a loan's servicing state, so the row must single the loan out.
/// These scenarios use one borrower with two facilities, the ordinary case in which a borrower
/// name alone does not identify a loan.
/// </summary>
public sealed class DirectLendingServicerStatementLoanResolutionTests
{
    private const string Borrower = "Acme Borrower LLC";
    private static readonly DateOnly StatementDate = new(2026, 4, 30);

    [Fact]
    public async Task ImportAsync_BorrowerWithTwoLoans_BorrowerOnlyRowIsRefusedAndNeitherLoanChanges()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);

        var result = await service.ImportAsync(Remittance(
            "rowId,kind,borrower,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,Remittance,{Borrower},2026-04-30,2026-04-30,10000.00,10000.00,USD,ApplyPrincipalPayment"));

        result.Status.Should().Be("Rejected");
        result.BatchId.Should().Be(Guid.Empty);
        var row = result.Preview.Rows.Should().ContainSingle().Subject;
        row.Status.Should().Be(ServicerStatementRowStatus.Unmapped);
        row.LoanId.Should().BeNull("a borrower with two facilities does not identify either one");
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-ambiguous")
            .Which.Message.Should().Contain("2 loans");

        // Drawn 100,000 and 40,000; nothing was applied to either.
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
        (await directLending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    [Fact]
    public async Task ApplyAsync_BorrowerPlusFacility_AppliesToTheFacilityNamedNotTheFirstLoanEnumerated()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);

        var imported = await service.ImportAsync(Remittance(
            "rowId,kind,borrower,externalLoanReference,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,Remittance,{Borrower},Acme Revolver,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));
        var applied = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));

        imported.Status.Should().Be("Imported");
        imported.Preview.Rows.Should().ContainSingle(row => row.LoanId == revolver);
        applied.AppliedRowCount.Should().Be(1);
        // 40,000 - 5,000 on the revolver; the term loan is untouched.
        (await directLending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(35_000m);
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task ImportAsync_SymbolAndFacilityNameDifferentLoans_RowIsRefusedAsConflicting()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);

        // The symbol belongs to the term loan, the facility name to the revolver.
        var result = await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,externalLoanReference,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            "REM-1,Remittance,DL-ACME-TERM,Acme Revolver,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null && row.Status == ServicerStatementRowStatus.Unmapped);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-reference-conflict");
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
        (await directLending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    [Fact]
    public async Task ImportAsync_ExplicitLoanIdContradictedBySymbol_RowIsRefusedAsConflicting()
    {
        var (directLending, termLoan, _) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);

        var result = await service.ImportAsync(Remittance(
            "rowId,kind,loanId,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,Remittance,{termLoan:D},DL-ACME-RCF,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null && row.Status == ServicerStatementRowStatus.Unmapped);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-reference-conflict");
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task ImportAsync_UnknownExplicitLoanId_IsNotReplacedByAWeakerReference()
    {
        var (directLending, termLoan, _) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);

        var result = await service.ImportAsync(Remittance(
            "rowId,kind,loanId,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,Remittance,{Guid.NewGuid():D},DL-ACME-TERM,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-id-unknown");
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task PreviewAsync_AgreeingReferences_ResolveAndUnrecognisedReferenceIsNotAConflict()
    {
        var (directLending, termLoan, _) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);

        // Symbol, borrower and facility all contain the term loan; the second row carries a
        // servicer's own reference Meridian holds no loan under, which identifies nothing.
        var preview = await service.PreviewAsync(Remittance(
            "rowId,kind,securitySymbol,borrower,externalLoanReference,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"REM-1,Remittance,dl-acme-term,{Borrower},Acme Term Loan,2026-04-30,2026-04-30,100.00,100.00,USD\n" +
            "REM-2,Remittance,DL-ACME-TERM,,SVC-000123,2026-04-30,2026-04-30,100.00,100.00,USD"));

        preview.Rows.Should().HaveCount(2);
        preview.Rows.Should().OnlyContain(row => row.LoanId == termLoan && row.Status == ServicerStatementRowStatus.ReadyToApply);
        preview.Issues.Should().NotContain(issue => issue.IssueCode.StartsWith("servicer-statement.loan-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyAsync_BorrowerWithOneLoan_BorrowerOnlyRowStillResolvesAndApplies()
    {
        var directLending = new InMemoryDirectLendingService();
        var onlyLoan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending);

        var imported = await service.ImportAsync(Remittance(
            "rowId,kind,borrower,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,Remittance,  acme borrower llc ,2026-04-30,2026-04-30,10000.00,10000.00,USD,ApplyPrincipalPayment"));
        var applied = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));

        imported.Status.Should().Be("Imported");
        applied.AppliedRowCount.Should().Be(1);
        // 100,000 drawn less the 10,000 principal remitted.
        (await directLending.GetServicingStateAsync(onlyLoan))!.Balances.PrincipalOutstanding.Should().Be(90_000m);
    }

    [Fact]
    public async Task PreviewAsync_RowResolvedByBorrowerButNamingAnUnknownSymbol_IsFlaggedForReview()
    {
        var directLending = new InMemoryDirectLendingService();
        var onlyLoan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending);

        var preview = await service.PreviewAsync(Remittance(
            "rowId,kind,securitySymbol,borrower,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"REM-1,Remittance,DL-OTHER-TERM,{Borrower},2026-04-30,2026-04-30,100.00,100.00,USD"));

        preview.Rows.Should().ContainSingle(row => row.LoanId == onlyLoan);
        preview.Issues.Should().ContainSingle(issue =>
            issue.IssueCode == "servicer-statement.security-symbol-unrecognised" && issue.Severity == "Warning");
    }

    private static ServicerStatementImportRequestDto Remittance(string csv) =>
        new(
            ServicerStatementKind.Remittance,
            "Northwind Servicer",
            StatementDate,
            "csv",
            "remit.csv",
            csv,
            FundAccountId: "fund-direct-lending",
            CashAccountId: "cash-operating");

    private static async Task<(InMemoryDirectLendingService Service, Guid TermLoan, Guid Revolver)> CreateTwoFundedLoansAsync()
    {
        var directLending = new InMemoryDirectLendingService();
        var borrowerId = Guid.NewGuid();
        var termLoan = await FundAsync(directLending, borrowerId, "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var revolver = await FundAsync(directLending, borrowerId, "Acme Revolver", "DL-ACME-RCF", 40_000m);
        return (directLending, termLoan, revolver);
    }

    private static async Task<Guid> FundAsync(InMemoryDirectLendingService directLending, Guid borrowerId, string facility, string symbol, decimal drawn)
    {
        var loan = await directLending.CreateLoanAsync(new CreateLoanRequest(
            LoanId: Guid.NewGuid(),
            FacilityName: facility,
            Borrower: new BorrowerInfoDto(borrowerId, Borrower, Guid.NewGuid()),
            EffectiveDate: new DateOnly(2026, 3, 22),
            Terms: new DirectLendingTermsDto(
                OriginationDate: new DateOnly(2026, 3, 22),
                MaturityDate: new DateOnly(2028, 3, 22),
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
                CovenantsJson: "{}",
                PrepaymentPenaltyRate: null,
                SecurityMasterReference: new DirectLendingSecurityMasterReferenceDto(Guid.NewGuid(), symbol, "unit-test", "approval", "ledger-map"))));
        await directLending.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await directLending.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(drawn, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), $"wire-{symbol}"));
        return loan.LoanId;
    }
}
