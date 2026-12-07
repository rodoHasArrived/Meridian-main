using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>
/// A servicer remittance changes a loan's balances once. These scenarios apply the same row
/// twice, restart the service between import and apply, and stop it mid-apply. The loan is drawn
/// 100,000 and each remittance repays 10,000 of principal, so a second application shows as 80,000.
/// </summary>
public sealed class DirectLendingServicerStatementDurabilityTests : IDisposable
{
    private const string Borrower = "Acme Borrower LLC";
    private const string RemittanceCsv =
        "rowId,kind,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
        "REM-1,Remittance,DL-ACME-TERM,2026-04-30,2026-04-30,10000.00,10000.00,USD,ApplyPrincipalPayment";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-servicer-history-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ApplyAsync_RowAlreadyApplied_IsNotAppliedAgainWhenNamedExplicitly()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending);
        var imported = await service.ImportAsync(Remittance(RemittanceCsv));

        var first = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        var second = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));

        first.AppliedRowCount.Should().Be(1);
        second.AppliedRowCount.Should().Be(0);
        second.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.apply-already-applied");
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(90_000m, "10,000 was repaid once");
    }

    [Fact]
    public async Task ApplyAsync_TwoRequestsForTheSameRowAtOnce_ApplyItOnce()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending);
        var imported = await service.ImportAsync(Remittance(RemittanceCsv));

        var results = await Task.WhenAll(
            Task.Run(() => service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]))),
            Task.Run(() => service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto([]))));

        results.Sum(result => result.AppliedRowCount).Should().Be(1);
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(90_000m);
    }

    [Fact]
    public async Task ApplyAsync_PositionRowNamedExplicitly_IsNotAppliedAsAPayment()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending);
        var imported = await service.ImportAsync(new ServicerStatementImportRequestDto(
            ServicerStatementKind.Position, "Northwind Servicer", new DateOnly(2026, 4, 30), "csv", "positions.csv",
            "rowId,kind,securitySymbol,statementDate,principalOutstanding,currency\nPOS-1,Position,DL-ACME-TERM,2026-04-30,100000.00,USD",
            FundAccountId: "fund-direct-lending"));

        var applied = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["POS-1"]));

        applied.AppliedRowCount.Should().Be(0);
        applied.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.apply-blocked");
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task Restart_AfterImportAndApply_KeepsTheRowImportedAndApplied()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var beforeRestart = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));
        var imported = await beforeRestart.ImportAsync(Remittance(RemittanceCsv));
        await beforeRestart.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));

        // A new service over the same directory, as after a host restart.
        var afterRestart = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));
        var reimport = await afterRestart.ImportAsync(Remittance(RemittanceCsv));
        var retained = await afterRestart.GetBatchAsync(imported.BatchId);
        var reapply = await afterRestart.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));

        reimport.Status.Should().Be("Rejected");
        reimport.Preview.Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.duplicate-row");
        retained.Should().NotBeNull();
        retained!.Rows.Should().ContainSingle(row => row.RowId == "REM-1" && row.Status == ServicerStatementRowStatus.Applied);
        retained.AppliedRowCount.Should().Be(1);
        reapply.AppliedRowCount.Should().Be(0);
        (await afterRestart.ListBatchesAsync()).Should().ContainSingle();
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(90_000m);
    }

    [Fact]
    public async Task Restart_WithAnApplyThatWasStartedAndNeverCompleted_DoesNotApplyTheRowAgain()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var store = new FileServicerStatementBatchStore(_root);
        var imported = await new DirectLendingServicerStatementService(directLending, store).ImportAsync(Remittance(RemittanceCsv));

        // The host stopped after recording that it was about to apply REM-1. Whether the payment
        // reached the loan is not known from the history alone.
        var record = (await store.LoadAsync()).Batches.Single();
        await store.SaveBatchAsync(
            record with
            {
                ApplyAttempts = [new ServicerStatementApplyAttempt("REM-1", ServicerStatementApplyMode.ApplyPrincipalPayment, new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero))]
            },
            []);

        var afterRestart = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));
        var batch = await afterRestart.GetBatchAsync(imported.BatchId);
        var named = await afterRestart.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        var everythingReady = await afterRestart.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto([]));

        batch!.Status.Should().Be("ReviewRequired");
        batch.Rows.Single().Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.apply-outcome-unknown" && issue.Severity == "Error");
        named.AppliedRowCount.Should().Be(0);
        named.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.apply-outcome-unknown");
        everythingReady.RequestedRowCount.Should().Be(0, "a row with an unknown outcome is not among the rows ready to apply");
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m, "the service did not send the payment a second time");
    }

    [Fact]
    public async Task HistoryThatCannotBeRead_IsAnErrorNotAnEmptyHistory()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "servicer-statement-batches.json"), "{ \"batches\": [ { ");
        var directLending = new InMemoryDirectLendingService();
        await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));

        var import = () => service.ImportAsync(Remittance(RemittanceCsv));
        var list = () => service.ListBatchesAsync();

        await import.Should().ThrowAsync<System.Text.Json.JsonException>();
        await list.Should().ThrowAsync<System.Text.Json.JsonException>();
    }

    [Fact]
    public async Task ServicerLoanNumber_EstablishedByOneImport_IdentifiesTheLoanInLaterFilesAndAcrossARestart()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var first = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));

        // The first file identifies the revolver by its symbol and carries the servicer's number.
        var established = await first.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        // After a restart, a file with only the borrower (who has two loans) and that number.
        var later = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));
        var preview = await later.PreviewAsync(Remittance(
            "rowId,kind,borrower,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"REM-2,Remittance,{Borrower},svc-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD\n" +
            $"REM-3,Remittance,{Borrower},,2026-05-31,2026-05-31,7000.00,7000.00,USD"));
        var numbers = await later.ListServicerLoanNumbersAsync();

        established.Status.Should().Be("Imported");
        preview.Rows.Single(row => row.RowId == "REM-2").LoanId.Should().Be(revolver);
        preview.Rows.Single(row => row.RowId == "REM-3").LoanId.Should().BeNull("the borrower alone still names two loans");
        var number = numbers.Should().ContainSingle().Subject;
        number.ServicerName.Should().Be("Northwind Servicer");
        number.ServicerLoanNumber.Should().Be("SVC-000123");
        number.LoanId.Should().Be(revolver);
        number.EstablishedByBatchId.Should().Be(established.BatchId);
        number.EstablishedByRowId.Should().Be("REM-1");
        termLoan.Should().NotBe(revolver);
    }

    [Fact]
    public async Task ServicerLoanNumber_ContradictingTheRowsOtherReference_RefusesTheRow()
    {
        var (directLending, _, _) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);
        await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        // SVC-000123 is the revolver; this row says it is the term loan.
        var result = await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-2,Remittance,DL-ACME-TERM,SVC-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-reference-conflict")
            .Which.Message.Should().Contain("servicer loan number");
    }

    [Fact]
    public async Task ServicerLoanNumber_OfAnotherServicer_IsNotUsed()
    {
        var (directLending, _, _) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);
        await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        var preview = await service.PreviewAsync(Remittance(
            "rowId,kind,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-2,Remittance,SVC-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD") with
        { ServicerName = "Other Servicer" });

        preview.Rows.Should().ContainSingle(row => row.LoanId == null && row.Status == ServicerStatementRowStatus.Unmapped);
    }

    [Fact]
    public async Task ServicerLoanNumber_NewNumberOnRowsForDifferentLoans_RefusesTheFile()
    {
        var (directLending, _, _) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);

        var result = await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,Remittance,DL-ACME-RCF,SVC-9,2026-04-30,2026-04-30,5000.00,5000.00,USD\n" +
            "REM-2,Remittance,DL-ACME-TERM,SVC-9,2026-04-30,2026-04-30,6000.00,6000.00,USD"));

        result.Status.Should().Be("Rejected");
        result.Preview.Issues.Where(issue => issue.IssueCode == "servicer-statement.servicer-loan-number-inconsistent").Should().HaveCount(2);
        (await service.ListServicerLoanNumbersAsync()).Should().BeEmpty("a refused file establishes nothing");
    }

    [Fact]
    public async Task RemoveServicerLoanNumber_ForgetsItSoALaterRowCanEstablishItAgain()
    {
        var (directLending, termLoan, _) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));
        await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        var removed = await service.RemoveServicerLoanNumberAsync(" northwind servicer ", "svc-000123");
        var removedAgain = await service.RemoveServicerLoanNumberAsync("Northwind Servicer", "SVC-000123");
        var reestablished = await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-2,Remittance,DL-ACME-TERM,SVC-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD"));
        var afterRestart = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));

        removed.Should().BeTrue();
        removedAgain.Should().BeFalse();
        reestablished.Status.Should().Be("Imported");
        (await afterRestart.ListServicerLoanNumbersAsync()).Should().ContainSingle().Which.LoanId.Should().Be(termLoan);
    }

    [Fact]
    public async Task ImportAsync_TwoRowsSharingARowId_AreRefusedSoOneCannotStandForTheOther()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending);

        var result = await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "R1,Remittance,DL-ACME-TERM,2026-04-30,2026-04-30,1000.00,1000.00,USD\n" +
            "R1,Remittance,DL-ACME-TERM,2026-04-30,2026-04-30,2000.00,2000.00,USD"));

        result.Status.Should().Be("Rejected");
        result.Preview.Issues.Where(issue => issue.IssueCode == "servicer-statement.row-id-repeated").Should().HaveCount(2);
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task ImportAsync_SuppliedRows_DoNotCarryTheirOwnAppliedStatusOrDuplicateHash()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = new DirectLendingServicerStatementService(directLending);
        ServicerStatementImportRequestDto Rows(string hash, ServicerStatementRowStatus status) => new(
            ServicerStatementKind.Remittance, "Northwind Servicer", new DateOnly(2026, 4, 30), "json", "remit.json", RawPayload: null,
            FundAccountId: "fund-direct-lending", CashAccountId: "cash-operating",
            Rows:
            [
                new ServicerStatementRowDto("REM-1", ServicerStatementKind.Remittance, 1, status, null, null, "DL-ACME-TERM", null, null, null, null, null,
                    new DateOnly(2026, 4, 30), new DateOnly(2026, 4, 30), null, null, null, null, null, null, 10_000m, 10_000m, null, null, null,
                    CurrencyCode.USD, null, hash, string.Empty, ServicerStatementApplyMode.ApplyPrincipalPayment)
            ]);

        // The row arrives claiming to be applied already. It is not: no servicing command ran.
        var first = await service.ImportAsync(Rows("hash-a", ServicerStatementRowStatus.Applied));
        // The same remittance again, with a different hash supplied.
        var second = await service.ImportAsync(Rows("hash-b", ServicerStatementRowStatus.Mapped));

        first.Status.Should().Be("Imported");
        first.Preview.Rows.Should().ContainSingle(row => row.Status == ServicerStatementRowStatus.ReadyToApply);
        first.Preview.AppliedRowCount.Should().Be(0);
        second.Status.Should().Be("Rejected");
        second.Preview.Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.duplicate-row");
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Theory]
    [InlineData(true, 100_000, 0)]
    [InlineData(false, 90_000, 1)]
    public async Task ResolveApplyOutcome_RecordsWhatTheOperatorFoundAndOnlyThenLetsTheRowMove(bool loanShowsThePayment, int principalAfterwards, int appliedOnRetry)
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var store = new FileServicerStatementBatchStore(_root);
        var imported = await new DirectLendingServicerStatementService(directLending, store).ImportAsync(Remittance(RemittanceCsv));
        var record = (await store.LoadAsync()).Batches.Single();
        await store.SaveBatchAsync(
            record with { ApplyAttempts = [new ServicerStatementApplyAttempt("REM-1", ServicerStatementApplyMode.ApplyPrincipalPayment, new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero))] },
            []);
        var service = new DirectLendingServicerStatementService(directLending, new FileServicerStatementBatchStore(_root));

        var resolved = await service.ResolveApplyOutcomeAsync(imported.BatchId, "REM-1", loanShowsThePayment, "ops-user", "Checked the loan's cash history for 30 April.");
        var noOpenAttempt = await service.ResolveApplyOutcomeAsync(imported.BatchId, "REM-1", true, "ops-user", "Again.");
        var retry = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        var retained = (await new FileServicerStatementBatchStore(_root).LoadAsync()).Batches.Single().ApplyAttempts.First();

        resolved!.Rows.Single().Issues.Should().NotContain(issue => issue.IssueCode == "servicer-statement.apply-outcome-unknown");
        resolved.Rows.Single().Status.Should().Be(loanShowsThePayment ? ServicerStatementRowStatus.Applied : ServicerStatementRowStatus.ReadyToApply);
        noOpenAttempt.Should().BeNull("the outcome was already recorded");
        retry.AppliedRowCount.Should().Be(appliedOnRetry);
        retained.Applied.Should().Be(loanShowsThePayment);
        retained.ResolvedBy.Should().Be("ops-user");
        retained.ResolutionNote.Should().Be("Checked the loan's cash history for 30 April.");
        // Recording an outcome sends nothing: the loan changes only if the row is then applied.
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(principalAfterwards);
    }

    [Fact]
    public async Task RemoveServicerLoanNumber_HoldsBackImportedRowsThatWereMatchedUnderIt()
    {
        var (directLending, _, revolver) = await CreateTwoFundedLoansAsync();
        var service = new DirectLendingServicerStatementService(directLending);
        var imported = await service.ImportAsync(Remittance(
            "rowId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        await service.RemoveServicerLoanNumberAsync("Northwind Servicer", "SVC-000123");
        var applied = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        var batch = await service.GetBatchAsync(imported.BatchId);

        applied.AppliedRowCount.Should().Be(0);
        batch!.Rows.Single().Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.loan-number-removed");
        (await directLending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    private static ServicerStatementImportRequestDto Remittance(string csv) =>
        new(ServicerStatementKind.Remittance, "Northwind Servicer", new DateOnly(2026, 4, 30), "csv", "remit.csv", csv,
            FundAccountId: "fund-direct-lending", CashAccountId: "cash-operating");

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
