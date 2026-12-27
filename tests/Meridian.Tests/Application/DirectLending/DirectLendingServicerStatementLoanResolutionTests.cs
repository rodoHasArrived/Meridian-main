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

    [Theory]
    [InlineData("1000", "0", "ApplyPrincipalPayment")]
    [InlineData("90", "0", "ApplyPrincipalPayment")]
    [InlineData("100", "1", "ApplyMixedPayment")]
    [InlineData("90", "5", "ApplyMixedPayment")]
    public async Task ImportAsync_InconsistentReceiptCannotBeAdmitted(string principal, string interest, string mode)
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        var result = await service.ImportAsync(Remittance(
            "loanId,rowId,sourceEventId,kind,statementDate,effectiveDate,grossAmount,principalAmount,interestAmount,currency,applyMode\n" +
            $"{termLoan:D},REM-1,R1001,Remittance,2026-04-30,2026-04-30,100,{principal},{interest},USD,{mode}"));

        result.Status.Should().Be("Rejected");
        result.Preview.Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.amount-mismatch");
        (await service.ListBatchesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ImportAsync_BorrowerWithTwoLoans_BorrowerOnlyRowIsRefusedAndNeitherLoanChanges()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);

        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,borrower,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,R1001,Remittance,{Borrower},2026-04-30,2026-04-30,10000.00,10000.00,USD,ApplyPrincipalPayment"));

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
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);

        var imported = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,borrower,externalLoanReference,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,R1001,Remittance,{Borrower},Acme Revolver,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));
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
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);

        // The symbol belongs to the term loan, the facility name to the revolver.
        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,externalLoanReference,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            "REM-1,R1001,Remittance,DL-ACME-TERM,Acme Revolver,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null && row.Status == ServicerStatementRowStatus.Unmapped);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-reference-conflict");
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
        (await directLending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    [Fact]
    public async Task ImportAsync_ExplicitLoanIdContradictedBySymbol_RowIsRefusedAsConflicting()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);

        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,loanId,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,R1001,Remittance,{termLoan:D},DL-ACME-RCF,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null && row.Status == ServicerStatementRowStatus.Unmapped);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-reference-conflict");
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task ImportAsync_UnknownExplicitLoanId_IsNotReplacedByAWeakerReference()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        // Permit the ID at the source so the test reaches loan resolution.
        var unknown = Guid.NewGuid();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver, unknown]);

        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,loanId,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,R1001,Remittance,{unknown:D},DL-ACME-TERM,2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-id-unknown");
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task PreviewAsync_AgreeingReferences_ResolveAndUnrecognisedReferenceIsNotAConflict()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);

        // Symbol, borrower and facility all contain the term loan; the second row carries a
        // servicer's own reference Meridian holds no loan under, which identifies nothing.
        var preview = await service.PreviewAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,borrower,externalLoanReference,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"REM-1,R1001,Remittance,dl-acme-term,{Borrower},Acme Term Loan,2026-04-30,2026-04-30,100.00,100.00,USD\n" +
            "REM-2,R1002,Remittance,DL-ACME-TERM,,SVC-000123,2026-04-30,2026-04-30,100.00,100.00,USD"));

        preview.Rows.Should().HaveCount(2);
        preview.Rows.Should().OnlyContain(row => row.LoanId == termLoan && row.Status == ServicerStatementRowStatus.ReadyToApply);
        preview.Issues.Should().NotContain(issue => issue.IssueCode.StartsWith("servicer-statement.loan-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyAsync_BorrowerWithOneLoan_BorrowerOnlyRowStillResolvesAndApplies()
    {
        var directLending = new InMemoryDirectLendingService();
        var onlyLoan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = ServicerTestSource.Create(directLending, [onlyLoan]);

        var imported = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,borrower,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,R1001,Remittance,  acme borrower llc ,2026-04-30,2026-04-30,10000.00,10000.00,USD,ApplyPrincipalPayment"));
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
        var service = ServicerTestSource.Create(directLending, [onlyLoan]);

        var preview = await service.PreviewAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,borrower,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"REM-1,R1001,Remittance,DL-OTHER-TERM,{Borrower},2026-04-30,2026-04-30,100.00,100.00,USD"));

        preview.Rows.Should().ContainSingle(row => row.LoanId == onlyLoan);
        preview.Issues.Should().ContainSingle(issue =>
            issue.IssueCode == "servicer-statement.security-symbol-unrecognised" && issue.Severity == "Warning");
    }

    [Fact]
    public async Task ApplyAsync_SecurityIdAlone_AttributesPrincipalPaymentToTheLinkedRevolver()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var contract = await directLending.GetLoanAsync(revolver, ct);
        var securityId = contract!.CurrentTerms.SecurityMasterReference!.SecurityId;
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        var request = Remittance(
            "rowId,sourceEventId,kind,securityId,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            $"REM-1,R1001,Remittance,{securityId:D},2026-04-30,2026-04-30,5000.00,5000.00,USD,ApplyPrincipalPayment");

        var imported = await service.ImportAsync(request, ct: ct);
        imported.Status.Should().Be("Imported");
        (await service.GetBatchAsync(imported.BatchId, ct))!.Rows.Should()
            .ContainSingle(row => row.LoanId == revolver && row.SecurityId == securityId);
        (await directLending.GetServicingStateAsync(revolver, ct))!.Balances.PrincipalOutstanding.Should().Be(40_000m);

        var applied = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]), ct: ct);
        applied.AppliedRowCount.Should().Be(1);
        (await directLending.GetServicingStateAsync(revolver, ct))!.Balances.PrincipalOutstanding.Should().Be(35_000m);
        (await directLending.GetServicingStateAsync(termLoan, ct))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task ImportAsync_BomBeforeLoanId_RejectsContradictorySecurityId()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var contract = await directLending.GetLoanAsync(revolver, ct);
        var securityId = contract!.CurrentTerms.SecurityMasterReference!.SecurityId;
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);

        var result = await service.ImportAsync(Remittance(
            "\uFEFFloanId,securityId,rowId,sourceEventId,kind,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"{termLoan:D},{securityId:D},REM-BAD,R1001,Remittance,2026-04-30,2026-04-30,5000.00,5000.00,USD"), ct: ct);

        result.Status.Should().Be("Rejected");
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-reference-conflict");
        (await service.ListBatchesAsync(ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("unknown-security", "servicer-statement.security-id-unknown", "securityId")]
    [InlineData("empty-security", "servicer-statement.security-id-unknown", "securityId")]
    [InlineData("conflicting-security", "servicer-statement.loan-reference-conflict", "loanId")]
    [InlineData("malformed-security", "servicer-statement.identifier-invalid", "securityId")]
    [InlineData("malformed-loan", "servicer-statement.identifier-invalid", "loanId")]
    public async Task ImportAsync_InvalidExplicitIdentity_RefusesWholeBatchAndDoesNotLearnServicerNumbers(
        string scenario, string expectedCode, string expectedField)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var contract = await directLending.GetLoanAsync(revolver, ct);
        var securityId = contract!.CurrentTerms.SecurityMasterReference!.SecurityId;
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        var reportedLoan = scenario == "malformed-loan" ? "term-loan" : termLoan.ToString("D");
        var reportedSecurity = scenario switch
        {
            "empty-security" => Guid.Empty.ToString("D"),
            "unknown-security" => "00000000-0000-0000-0000-000000000001",
            "malformed-security" => "security-record-123",
            _ => securityId.ToString("D")
        };

        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,loanId,securityId,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"REM-OK,R2001,Remittance,{termLoan:D},,DL-ACME-TERM,SVC-1,2026-04-30,2026-04-30,100.00,100.00,USD\n" +
            $"REM-BAD,R2002,Remittance,{reportedLoan},{reportedSecurity},,SVC-2,2026-04-30,2026-04-30,5000.00,5000.00,USD"), ct: ct);

        result.Status.Should().Be("Rejected");
        result.BatchId.Should().Be(Guid.Empty);
        result.Preview.Issues.Should().ContainSingle(issue => issue.RowId == "REM-BAD" && issue.Severity == "Error"
            && issue.IssueCode == expectedCode && issue.Field == expectedField);
        result.Preview.Rows.Should().ContainSingle(row => row.RowId == "REM-BAD" && row.LoanId == null);
        (await service.ListBatchesAsync(ct)).Should().BeEmpty();
        (await service.ListServicerLoanNumbersAsync(ct)).Should().BeEmpty();
        (await directLending.GetServicingStateAsync(termLoan, ct))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
        (await directLending.GetServicingStateAsync(revolver, ct))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    [Theory]
    [InlineData("loanId", "LOANID")]
    [InlineData("securityId", "SecurityID")]
    public async Task ImportAsync_RepeatedJsonIdentity_RefusesAttribution(string field, string repeatedField)
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        var contract = await directLending.GetLoanAsync(termLoan);
        var knownId = field == "loanId" ? termLoan : contract!.CurrentTerms.SecurityMasterReference!.SecurityId;
        var request = Remittance($$"""
            [{"rowId":"REM-1","{{field}}":"00000000-0000-0000-0000-000000000001",
              "{{repeatedField}}":"{{knownId:D}}","grossAmount":5000,"principalAmount":5000,"currency":{{(int)CurrencyCode.USD}}}]
            """) with { SourceFormat = "json" };

        var result = await service.ImportAsync(request);

        result.Status.Should().Be("Rejected");
        result.BatchId.Should().Be(Guid.Empty);
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null && row.SecurityId == null
            && row.Status == ServicerStatementRowStatus.Rejected);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.identifier-property-repeated"
            && issue.RowId == "REM-1" && issue.Field == field && issue.Severity == "Error");
        (await service.ListBatchesAsync()).Should().BeEmpty();
        (await directLending.GetServicingStateAsync(termLoan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
        (await directLending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    [Theory]
    [InlineData("loanId", "LOANID")]
    [InlineData("securityId", "SecurityID")]
    public async Task ImportAsync_RepeatedIdentityColumn_RefusesTheFileBeforeMapping(string firstHeader, string lastHeader)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        var contract = await directLending.GetLoanAsync(termLoan, ct);
        var knownId = firstHeader == "loanId" ? termLoan : contract!.CurrentTerms.SecurityMasterReference!.SecurityId;
        var result = await service.ImportAsync(Remittance(
            $"rowId,sourceEventId,kind,{firstHeader},{lastHeader},grossAmount,principalAmount,currency\n" +
            $"REM-1,R1001,Remittance,00000000-0000-0000-0000-000000000001,{knownId:D},5000.00,5000.00,USD"), ct: ct);

        result.Status.Should().Be("Rejected");
        result.BatchId.Should().Be(Guid.Empty);
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.identifier-column-repeated"
            && issue.RowId == "REM-1" && issue.Field == firstHeader && issue.Severity == "Error");
        (await service.ListBatchesAsync(ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task PreviewAsync_JsonRowsWithSharedSecurity_RequireAdditionalIdentifyingEvidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var directLending = new InMemoryDirectLendingService();
        var borrowerId = Guid.NewGuid();
        var securityId = Guid.Parse("980fbb85-1b67-4afa-b449-cbed045ac271");
        var termLoan = await FundAsync(directLending, borrowerId, "Acme Term Loan", "DL-ACME", 100_000m, securityId);
        var revolver = await FundAsync(directLending, borrowerId, "Acme Revolver", "DL-ACME", 40_000m, securityId);
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        var request = new ServicerStatementImportRequestDto(
            ServicerStatementKind.Remittance, "Northwind Servicer", StatementDate, "json", "remit.json",
            $$"""
            [
              {"rowId":"REM-1","sourceEventId":"R1001","currency":{{(int)CurrencyCode.USD}},"securityId":"{{securityId:D}}","grossAmount":100.00,"principalAmount":100.00},
              {"rowId":"REM-2","sourceEventId":"R1002","currency":{{(int)CurrencyCode.USD}},"securityId":"{{securityId:D}}","grossAmount":500.00,"principalAmount":500.00,"externalLoanReference":"Acme Revolver"}
            ]
            """, FundAccountId: "fund-direct-lending", CashAccountId: "cash-operating")
        { SourceBindingId = ServicerTestSource.BindingId, SourceAccountId = ServicerTestSource.AccountId };

        var preview = await service.PreviewAsync(request, timeout.Token);

        preview.Rows.Should().ContainSingle(row => row.RowId == "REM-1" && row.LoanId == null);
        preview.Issues.Should().ContainSingle(issue =>
            issue.RowId == "REM-1" && issue.Severity == "Error" && issue.IssueCode == "servicer-statement.loan-ambiguous");
        preview.Rows.Should().ContainSingle(row => row.RowId == "REM-2" && row.LoanId == revolver
            && row.Status == ServicerStatementRowStatus.ReadyToApply);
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
            CashAccountId: "cash-operating")
        { SourceBindingId = ServicerTestSource.BindingId, SourceAccountId = ServicerTestSource.AccountId };

    private static async Task<(InMemoryDirectLendingService Service, Guid TermLoan, Guid Revolver)> CreateTwoFundedLoansAsync()
    {
        var directLending = new InMemoryDirectLendingService();
        var borrowerId = Guid.NewGuid();
        var termLoan = await FundAsync(directLending, borrowerId, "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var revolver = await FundAsync(directLending, borrowerId, "Acme Revolver", "DL-ACME-RCF", 40_000m);
        return (directLending, termLoan, revolver);
    }

    private static async Task<Guid> FundAsync(InMemoryDirectLendingService directLending, Guid borrowerId, string facility, string symbol, decimal drawn, Guid? securityId = null)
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
                SecurityMasterReference: new DirectLendingSecurityMasterReferenceDto(securityId ?? Guid.NewGuid(), symbol, "unit-test", "approval", "ledger-map"))));
        await directLending.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await directLending.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(drawn, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), $"wire-{symbol}"));
        return loan.LoanId;
    }
}
