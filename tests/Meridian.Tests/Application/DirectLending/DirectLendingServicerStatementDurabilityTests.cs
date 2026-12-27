using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;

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
        "rowId,sourceEventId,kind,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
        "REM-1,R1001,Remittance,DL-ACME-TERM,2026-04-30,2026-04-30,10000.00,10000.00,USD,ApplyPrincipalPayment";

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
        var service = ServicerTestSource.Create(directLending, [loan]);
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
        var service = ServicerTestSource.Create(directLending, [loan]);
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
        using var store = new FileServicerStatementBatchStore(_root);
        var beforeRestart = ServicerTestSource.Create(directLending, [loan], store);
        var imported = await beforeRestart.ImportAsync(Remittance(RemittanceCsv));
        await beforeRestart.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));

        // A new service over the same directory, as after a host restart.
        store.Dispose();
        using var reopened = new FileServicerStatementBatchStore(_root);
        var afterRestart = ServicerTestSource.Create(directLending, [loan], reopened);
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
        using var store = new FileServicerStatementBatchStore(_root);
        var imported = await InterruptApplyAsync(directLending, loan, store, StopAt.AfterIntent);
        (await store.LoadAsync()).Batches.Single().ApplyAttempts.Should().ContainSingle(a => a.Applied == null && a.Claim != null);

        store.Dispose();
        using var reopened = new FileServicerStatementBatchStore(_root);
        var afterRestart = ServicerTestSource.Create(directLending, [loan], reopened);
        var batch = await afterRestart.GetBatchAsync(imported.BatchId);
        var named = await afterRestart.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        var everythingReady = await afterRestart.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto([]));

        batch!.Status.Should().Be("ReviewRequired");
        batch.ReadyToApplyRowCount.Should().Be(0);
        batch.Rows.Single().Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.apply-outcome-unknown" && issue.Severity == "Error");
        named.AppliedRowCount.Should().Be(0);
        named.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.apply-outcome-unknown");
        everythingReady.RequestedRowCount.Should().Be(0, "a row with an unknown outcome is not among the rows ready to apply");
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m, "the service did not send the payment a second time");
    }

    [Fact]
    public async Task LostCompletionAfterPayment_RetargetAndLinkedSuccessorStayBlockedAcrossRestart()
    {
        var (lending, term, revolver) = await CreateTwoFundedLoansAsync();
        using var store = new FileServicerStatementBatchStore(_root);
        var original = await InterruptApplyAsync(lending, term, store, StopAt.BeforeCompletion);
        store.Dispose();
        using var reopened = new FileServicerStatementBatchStore(_root);
        var restarted = ServicerTestSource.Create(lending, [term, revolver], reopened);
        var redirected = await restarted.ImportAsync(Remittance(
            "rowId,sourceEventId,correctsSourceEventId,kind,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency,applyMode\n" +
            "REM-2,R1002,R1001,Remittance,DL-ACME-RCF,2026-04-30,2026-04-30,10000.00,10000.00,USD,ApplyPrincipalPayment"));

        redirected.BatchId.Should().BeEmpty();
        redirected.Preview.Rows.Single().Identity!.Disposition.Should().Be("OutcomeUnknown");
        var successor = Remittance(RemittanceCsv.Replace("R1001", "R1002", StringComparison.Ordinal));
        var redelivery = await restarted.ImportAsync(successor);
        redelivery.BatchId.Should().BeEmpty();
        redelivery.Preview.Rows.Single().Identity!.Disposition.Should().Be("OutcomeUnknown");
        var state = await reopened.LoadAsync();
        state.Aliases.Should().HaveCount(2);
        state.Aliases.Select(a => a.OwnerId).Distinct().Should().ContainSingle();
        state.Batches.Single().ApplyAttempts.Should().ContainSingle(a => a.Applied == null);
        (await restarted.ApplyAsync(original.BatchId, new(["REM-1"]))).AppliedRowCount.Should().Be(0);
        (await restarted.ApplyAsync(original.BatchId, new([]))).RequestedRowCount.Should().Be(0);

        var review = (await restarted.GetReviewAsync(redirected.ReviewId!.Value))!;
        foreach (var decision in new[] { "RejectCorrection", "AcceptReplacement", "LinkExisting", "ConfirmDistinct" })
        {
            var reviewAction = () => restarted.ReviewAsync(review.ReviewId,
                new(decision, review.ExpectedVersion, "Pending evidence", "Do not bypass resolution.",
                    decision == "LinkExisting" ? review.Proposed.Identity!.OwnerId : null), "ops-user");
            (await reviewAction.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        }
        (await restarted.GetReviewAsync(review.ReviewId))!.Decision.Should().BeNull();

        var pending = (await restarted.GetBatchAsync(original.BatchId))!.Rows.Single().Identity!;
        var resolved = await restarted.ResolveApplyOutcomeAsync(original.BatchId, "REM-1", true, "ops-user",
            "Matched the term facility posting.", attemptId: pending.AttemptId, expectedVersion: pending.ExpectedVersion,
            evidence: "Reconciled servicing event for remittance R1001");
        resolved!.AppliedRowCount.Should().Be(1);
        (await restarted.ImportAsync(successor)).BatchId.Should().BeEmpty();
        (await reopened.LoadAsync()).Batches.Single().ApplyAttempts.Should().ContainSingle(a => a.Applied == true);
        (await lending.GetServicingStateAsync(term))!.Balances.PrincipalOutstanding.Should().Be(90_000m);
        (await lending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    [Fact]
    public async Task HistoryThatCannotBeRead_IsAnErrorNotAnEmptyHistory()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "servicer-statement-batches.json"), "{ \"batches\": [ { ");
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        using var store = new FileServicerStatementBatchStore(_root);
        var service = ServicerTestSource.Create(directLending, [loan], store);

        var import = () => service.ImportAsync(Remittance(RemittanceCsv));
        var list = () => service.ListBatchesAsync();

        await import.Should().ThrowAsync<System.Text.Json.JsonException>();
        await list.Should().ThrowAsync<System.Text.Json.JsonException>();
    }

    [Fact]
    public async Task ServicerLoanNumber_EstablishedByOneImport_IdentifiesTheLoanInLaterFilesAndAcrossARestart()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        using var store = new FileServicerStatementBatchStore(_root);
        var first = ServicerTestSource.Create(directLending, [termLoan, revolver], store);

        // The first file identifies the revolver by its symbol and carries the servicer's number.
        var established = await first.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,R1001,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        // After a restart, a file with only the borrower (who has two loans) and that number.
        store.Dispose();
        using var reopened = new FileServicerStatementBatchStore(_root);
        var later = ServicerTestSource.Create(directLending, [termLoan, revolver], reopened);
        var preview = await later.PreviewAsync(Remittance(
            "rowId,sourceEventId,kind,borrower,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            $"REM-2,R1002,Remittance,{Borrower},svc-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD\n" +
            $"REM-3,R1003,Remittance,{Borrower},,2026-05-31,2026-05-31,7000.00,7000.00,USD"));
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
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,R1001,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        // SVC-000123 is the revolver; this row says it is the term loan.
        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-2,R1002,Remittance,DL-ACME-TERM,SVC-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD"));

        result.Status.Should().Be("Rejected");
        result.Preview.Rows.Should().ContainSingle(row => row.LoanId == null);
        result.Preview.Issues.Should().ContainSingle(issue => issue.IssueCode == "servicer-statement.loan-reference-conflict")
            .Which.Message.Should().Contain("servicer loan number");
    }

    [Fact]
    public async Task ServicerLoanNumber_OfAnotherServicer_IsNotUsed()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver], includeSecondSource: true);
        await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,R1001,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        var preview = await service.PreviewAsync(Remittance(
            "rowId,sourceEventId,kind,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-2,R1002,Remittance,SVC-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD") with
        { ServicerName = "Other Servicer", SourceBindingId = "other-servicer" });

        preview.Rows.Should().ContainSingle(row => row.LoanId == null && row.Status == ServicerStatementRowStatus.Unmapped);
    }

    [Fact]
    public async Task ServicerLoanNumber_NewNumberOnRowsForDifferentLoans_RefusesTheFile()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);

        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,R1001,Remittance,DL-ACME-RCF,SVC-9,2026-04-30,2026-04-30,5000.00,5000.00,USD\n" +
            "REM-2,R1002,Remittance,DL-ACME-TERM,SVC-9,2026-04-30,2026-04-30,6000.00,6000.00,USD"));

        result.Status.Should().Be("Rejected");
        result.Preview.Issues.Where(issue => issue.IssueCode == "servicer-statement.servicer-loan-number-inconsistent").Should().HaveCount(2);
        (await service.ListServicerLoanNumbersAsync()).Should().BeEmpty("a refused file establishes nothing");
    }

    [Fact]
    public async Task RemoveServicerLoanNumber_ForgetsItSoALaterRowCanEstablishItAgain()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        using var store = new FileServicerStatementBatchStore(_root);
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver], store);
        await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,R1001,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        var removed = await service.RemoveServicerLoanNumberAsync(" northwind servicer ", "svc-000123");
        var removedAgain = await service.RemoveServicerLoanNumberAsync("Northwind Servicer", "SVC-000123");
        var reestablished = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-2,R1002,Remittance,DL-ACME-TERM,SVC-000123,2026-05-31,2026-05-31,5000.00,5000.00,USD"));
        store.Dispose();
        using var reopened = new FileServicerStatementBatchStore(_root);
        var afterRestart = ServicerTestSource.Create(directLending, [termLoan, revolver], reopened);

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
        var service = ServicerTestSource.Create(directLending, [loan]);

        var result = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "R1,R2010,Remittance,DL-ACME-TERM,2026-04-30,2026-04-30,1000.00,1000.00,USD\n" +
            "R1,R2011,Remittance,DL-ACME-TERM,2026-04-30,2026-04-30,2000.00,2000.00,USD"));

        result.Status.Should().Be("Rejected");
        result.Preview.Issues.Where(issue => issue.IssueCode == "servicer-statement.row-id-repeated").Should().HaveCount(2);
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Fact]
    public async Task ImportAsync_SuppliedRows_DoNotCarryTheirOwnAppliedStatusOrDuplicateHash()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        var service = ServicerTestSource.Create(directLending, [loan]);
        ServicerStatementImportRequestDto Rows(string hash, ServicerStatementRowStatus status) => new(
            ServicerStatementKind.Remittance, "Northwind Servicer", new DateOnly(2026, 4, 30), "json", "remit.json", RawPayload: null,
            FundAccountId: "fund-direct-lending", CashAccountId: "cash-operating",
            Rows:
            [
                new ServicerStatementRowDto("REM-1", ServicerStatementKind.Remittance, 1, status, null, null, "DL-ACME-TERM", null, null, null, null, null,
                    new DateOnly(2026, 4, 30), new DateOnly(2026, 4, 30), null, null, null, null, null, null, 10_000m, 10_000m, null, null, null,
                    CurrencyCode.USD, null, hash, string.Empty, ServicerStatementApplyMode.ApplyPrincipalPayment)
                { SourceEventId = "R1001" }
            ])
        { SourceBindingId = ServicerTestSource.BindingId, SourceAccountId = ServicerTestSource.AccountId };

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

    [Fact]
    public async Task ApplyAsync_IntentCannotBeSaved_DoesNotDispatch()
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        using var store = new FileServicerStatementBatchStore(_root);
        await InterruptApplyAsync(directLending, loan, store, StopAt.BeforeIntent);

        store.Dispose();
        using var reopened = new FileServicerStatementBatchStore(_root);
        (await reopened.LoadAsync()).Batches.Single().ApplyAttempts.Should().BeEmpty();
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    [Theory]
    [InlineData(true, 90_000, 0)]
    [InlineData(false, 100_000, 1)]
    public async Task ResolveApplyOutcome_RecordsWhatTheOperatorFoundAndOnlyThenLetsTheRowMove(bool loanShowsThePayment, int principalBeforeRetry, int appliedOnRetry)
    {
        var directLending = new InMemoryDirectLendingService();
        var loan = await FundAsync(directLending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        using var store = new FileServicerStatementBatchStore(_root);
        var imported = await InterruptApplyAsync(directLending, loan, store,
            loanShowsThePayment ? StopAt.BeforeCompletion : StopAt.AfterIntent);
        store.Dispose();
        using var reopened = new FileServicerStatementBatchStore(_root);
        var service = ServicerTestSource.Create(directLending, [loan], reopened);
        var identity = (await service.GetBatchAsync(imported.BatchId))!.Rows.Single().Identity!;
        identity.AttemptId.Should().NotBeNull();
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(principalBeforeRetry);

        Task<ServicerStatementPreviewDto?> ResolveAsync(Guid? attempt, long version) =>
            service.ResolveApplyOutcomeAsync(imported.BatchId, "REM-1", loanShowsThePayment, "ops-user",
                "Checked the loan's cash history for 30 April.", attemptId: attempt, expectedVersion: version,
                evidence: "April statement and reconciled servicing history");

        var wrongAttempt = () => ResolveAsync(Guid.NewGuid(), identity.ExpectedVersion);
        var stale = () => ResolveAsync(identity.AttemptId, identity.ExpectedVersion - 1);
        (await wrongAttempt.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        (await stale.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        var contradictHistory = () => service.ResolveApplyOutcomeAsync(imported.BatchId, "REM-1", !loanShowsThePayment,
            "ops-user", "Contradicts the cash history.", attemptId: identity.AttemptId, expectedVersion: identity.ExpectedVersion,
            evidence: "Rejected operator statement");
        (await contradictHistory.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        var resolved = await ResolveAsync(identity.AttemptId, identity.ExpectedVersion);
        var noOpenAttempt = await ResolveAsync(identity.AttemptId, identity.ExpectedVersion);
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(principalBeforeRetry, "resolution sends no command");
        var automatic = await service.ApplyAsync(imported.BatchId, new([]));
        automatic.RequestedRowCount.Should().Be(0, "a negative reconciliation requires deliberate selection before retry");
        (await reopened.LoadAsync()).Batches.Single().ApplyAttempts.Should().ContainSingle();
        var retry = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        var attempts = (await reopened.LoadAsync()).Batches.Single().ApplyAttempts;
        var retained = attempts.First();
        attempts.Should().HaveCount(1 + appliedOnRetry);
        if (!loanShowsThePayment)
        {
            attempts.Last().Claim!.AttemptId.Should().NotBe(retained.Claim!.AttemptId);
            attempts.Last().Claim!.CommandId.Should().Be(retained.Claim.CommandId, "the retry retains its exact intent");
        }

        resolved!.Rows.Single().Issues.Should().NotContain(issue => issue.IssueCode == "servicer-statement.apply-outcome-unknown");
        resolved.Rows.Single().Status.Should().Be(loanShowsThePayment ? ServicerStatementRowStatus.Applied : ServicerStatementRowStatus.ReadyToApply);
        noOpenAttempt.Should().BeNull("the outcome was already recorded");
        retry.AppliedRowCount.Should().Be(appliedOnRetry);
        retained.Applied.Should().Be(loanShowsThePayment);
        retained.ResolvedBy.Should().Be("ops-user");
        retained.ResolutionNote.Should().Be("Checked the loan's cash history for 30 April.");
        retained.ResolutionEvidence.Should().Be("April statement and reconciled servicing history");
        retained.Claim!.AttemptId.Should().Be(identity.AttemptId!.Value);
        (await directLending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(90_000m);
    }

    [Fact]
    public async Task DefiniteFailure_RequiresExplicitRetryEvenAfterLoanCanAcceptPaymentAgain()
    {
        var lending = new InMemoryDirectLendingService();
        var loan = await FundAsync(lending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        using var store = new FileServicerStatementBatchStore(_root);
        var service = ServicerTestSource.Create(lending, [loan], store);
        var imported = await service.ImportAsync(Remittance(RemittanceCsv));
        var date = new DateOnly(2026, 4, 27);
        await lending.ApplyPrincipalPaymentAsync(loan, new(100_000m, date, "other-repayment"));

        var refused = await service.ApplyAsync(imported.BatchId, new(["REM-1"]));
        refused.AppliedRowCount.Should().Be(0);
        refused.Issues.Should().ContainSingle(i => i.IssueCode == "servicer-statement.apply-command-failed");
        (await store.LoadAsync()).Batches.Single().ApplyAttempts.Should().ContainSingle(a => a.Applied == false);
        store.Dispose();

        await lending.BookDrawdownAsync(loan, new(20_000m, date.AddDays(1), date.AddDays(2), "second-draw"));
        using var reopened = new FileServicerStatementBatchStore(_root);
        var restarted = ServicerTestSource.Create(lending, [loan], reopened);
        (await restarted.ApplyAsync(imported.BatchId, new([]))).RequestedRowCount.Should().Be(0);
        (await lending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(20_000m);
        (await restarted.ApplyAsync(imported.BatchId, new(["REM-1"]))).AppliedRowCount.Should().Be(1);
        (await lending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(10_000m);
    }

    [Fact]
    public async Task RemoveServicerLoanNumber_HoldsBackImportedRowsThatWereMatchedUnderIt()
    {
        var (directLending, termLoan, revolver) = await CreateTwoFundedLoansAsync();
        var service = ServicerTestSource.Create(directLending, [termLoan, revolver]);
        var imported = await service.ImportAsync(Remittance(
            "rowId,sourceEventId,kind,securitySymbol,servicerLoanNumber,statementDate,effectiveDate,grossAmount,principalAmount,currency\n" +
            "REM-1,R1001,Remittance,DL-ACME-RCF,SVC-000123,2026-04-30,2026-04-30,5000.00,5000.00,USD"));

        await service.RemoveServicerLoanNumberAsync("Northwind Servicer", "SVC-000123");
        var applied = await service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        var batch = await service.GetBatchAsync(imported.BatchId);

        applied.AppliedRowCount.Should().Be(0);
        batch!.Rows.Single().Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.loan-number-removed");
        (await directLending.GetServicingStateAsync(revolver))!.Balances.PrincipalOutstanding.Should().Be(40_000m);
    }

    [Fact]
    public async Task ImportAsync_ReservationWriteFails_NoReportOrApplicationRights()
    {
        var lending = new InMemoryDirectLendingService();
        var loan = await FundAsync(lending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        using var store = new FileServicerStatementBatchStore(_root);
        var interrupted = new InterruptedStore(store, StopAt.BeforeReservation);
        var service = ServicerTestSource.Create(lending, [loan], interrupted);
        var import = () => service.ImportAsync(Remittance(RemittanceCsv));

        await import.Should().ThrowAsync<IOException>().WithMessage("Injected stop at BeforeReservation");
        var state = await store.LoadAsync();
        state.Reservations.Should().BeEmpty();
        state.Batches.Should().BeEmpty();
        state.Aliases.Should().BeEmpty();
        (await lending.GetServicerReportBatchAsync(interrupted.ReservedBatchId!.Value)).Should().BeNull();
    }

    [Fact]
    public async Task ImportAsync_NoEvidenceForReservedReportAfterRestart_RequiresReconciliation()
    {
        var lending = new InMemoryDirectLendingService();
        var loan = await FundAsync(lending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        using var store = new FileServicerStatementBatchStore(_root);
        var service = ServicerTestSource.Create(lending, [loan], new InterruptedStore(store, StopAt.AfterReservation));
        var request = Remittance(RemittanceCsv) with { ImportOperationId = Guid.NewGuid() };
        var import = () => service.ImportAsync(request);
        await import.Should().ThrowAsync<IOException>().WithMessage("Injected stop at AfterReservation");
        store.Dispose();

        using var reopened = new FileServicerStatementBatchStore(_root);
        var restarted = ServicerTestSource.Create(lending, [loan], reopened);
        var retry = () => restarted.ImportAsync(request);
        (await retry.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        var state = await reopened.LoadAsync();
        var pending = state.Reservations.Should().ContainSingle().Subject;
        (await lending.GetServicerReportBatchAsync(pending.BatchId)).Should().BeNull();
        state.Batches.Should().BeEmpty();
        state.Aliases.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportAsync_ReportCreatedButFinalSaveFails_OnlyExactOperationCanRecoverOriginalLines()
    {
        var lending = new InMemoryDirectLendingService();
        var loan = await FundAsync(lending, Guid.NewGuid(), "Acme Term Loan", "DL-ACME-TERM", 100_000m);
        using var store = new FileServicerStatementBatchStore(_root);
        var service = ServicerTestSource.Create(lending, [loan], new InterruptedStore(store, StopAt.BeforeAdmission));
        var request = Remittance(RemittanceCsv) with { ImportOperationId = Guid.NewGuid() };
        var import = () => service.ImportAsync(request);
        await import.Should().ThrowAsync<IOException>().WithMessage("Injected stop at BeforeAdmission");
        store.Dispose();

        using var reopened = new FileServicerStatementBatchStore(_root);
        var restarted = ServicerTestSource.Create(lending, [loan], reopened);
        var pending = await reopened.LoadAsync();
        var reservation = pending.Reservations.Should().ContainSingle().Subject;
        reservation.OperationId.Should().Be(request.ImportOperationId!.Value);
        pending.Batches.Should().BeEmpty();
        pending.Aliases.Should().BeEmpty();
        var line = (await lending.GetServicerTransactionLinesAsync(reservation.BatchId)).Should().ContainSingle().Subject;
        var altered = () => restarted.ImportAsync(request with { SourceFileName = "different.csv" });
        (await altered.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);

        var recovered = await restarted.ImportAsync(request);
        recovered.BatchId.Should().Be(reservation.BatchId);
        (await restarted.ImportAsync(request)).BatchId.Should().Be(reservation.BatchId);
        (await restarted.ListBatchesAsync()).Should().ContainSingle();
        (await reopened.LoadAsync()).Reservations.Should().BeEmpty();
        (await lending.GetServicerTransactionLinesAsync(reservation.BatchId)).Should().ContainSingle().Which.Should().Be(line);
        (await lending.GetServicingStateAsync(loan))!.Balances.PrincipalOutstanding.Should().Be(100_000m);
    }

    private enum StopAt { BeforeReservation, AfterReservation, BeforeAdmission, BeforeIntent, AfterIntent, BeforeCompletion }

    private static async Task<ServicerStatementImportResultDto> InterruptApplyAsync(
        InMemoryDirectLendingService lending, Guid loan, IServicerStatementBatchStore store, StopAt stop)
    {
        var service = ServicerTestSource.Create(lending, [loan], new InterruptedStore(store, stop));
        var imported = await service.ImportAsync(Remittance(RemittanceCsv));
        var apply = () => service.ApplyAsync(imported.BatchId, new ServicerStatementApplyRequestDto(["REM-1"]));
        await apply.Should().ThrowAsync<IOException>().WithMessage($"Injected stop at {stop}");
        return imported;
    }

    // Interrupt actual state transitions. A handcrafted attempt would bypass the owner,
    // revision and intent checks on the production path.
    private sealed class InterruptedStore(IServicerStatementBatchStore inner, StopAt stop) : IServicerStatementBatchStore
    {
        public Guid? ReservedBatchId { get; private set; }
        public bool IsDurable => inner.IsDurable;
        public SemaphoreSlim? MutationGate => inner.MutationGate;
        public Task<ServicerStatementState> LoadAsync(CancellationToken ct = default) => inner.LoadAsync(ct);

        public async Task<bool> TryCommitAsync(long expectedVersion, ServicerStatementState next,
            RemittanceReport? report = null, CancellationToken ct = default)
        {
            var attempt = next.Batches.SelectMany(b => b.ApplyAttempts).SingleOrDefault();
            ReservedBatchId ??= next.Reservations.SingleOrDefault()?.BatchId;
            if (stop == StopAt.BeforeReservation && next.Reservations.Count > 0 ||
                stop == StopAt.BeforeAdmission && next.Batches.Count > 0 ||
                stop == StopAt.BeforeIntent && attempt is { Applied: null } ||
                stop == StopAt.BeforeCompletion && attempt is { Applied: true })
                throw new IOException($"Injected stop at {stop}");

            var saved = await inner.TryCommitAsync(expectedVersion, next, report, ct);
            if (saved && (stop == StopAt.AfterReservation && next.Reservations.Count > 0 ||
                stop == StopAt.AfterIntent && attempt is { Applied: null }))
                throw new IOException($"Injected stop at {stop}");
            return saved;
        }
    }

    private static ServicerStatementImportRequestDto Remittance(string csv) =>
        new(ServicerStatementKind.Remittance, "Northwind Servicer", new DateOnly(2026, 4, 30), "csv", "remit.csv", csv,
            FundAccountId: "fund-direct-lending", CashAccountId: "cash-operating")
        { SourceBindingId = ServicerTestSource.BindingId, SourceAccountId = ServicerTestSource.AccountId };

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
