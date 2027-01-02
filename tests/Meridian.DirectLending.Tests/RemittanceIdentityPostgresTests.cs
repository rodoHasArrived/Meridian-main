using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.Ledger;
using Meridian.Storage.DirectLending;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.DirectLending.Tests;

[Trait("Category", "Integration")]
public sealed partial class RemittanceIdentityPostgresTests
{
    private const string PaymentEvent = "loan.mixed-payment-applied";

    [DirectLendingDatabaseFact]
    public async Task IdenticalEconomicsAcrossFacilities_PostEachReceiptOnceAndRetainOriginalReportsOnRestart()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var (a, b) = (fixture.LoanA, fixture.LoanB);
        var statements = fixture.Statements();
        var request = Delivery(Row(a, "PAY-A-1", "1"), Row(b, "PAY-B-1", "2"))
            with
        { ImportOperationId = Guid.NewGuid() };
        var preview = await statements.PreviewAsync(request);
        preview.ReadyToApplyRowCount.Should().Be(2);
        (await fixture.History.LoadAsync()).Batches.Should().BeEmpty();

        var imported = await statements.ImportAsync(request);
        imported.BatchId.Should().NotBeEmpty();
        var lines = await db.Store.GetServicerTransactionLinesAsync(imported.BatchId);
        (await fixture.Statements().ImportAsync(request)).BatchId.Should().Be(imported.BatchId);
        var mismatched = await fixture.Statements().ImportAsync(request with { SourceFileName = "another.csv" });
        mismatched.Status.Should().Be("Conflict");
        lines.Select(line => line.ServicerTransactionId).Should().BeEquivalentTo(new[] { "PAY-A-1", "PAY-B-1" });
        lines.Select(line => line.ServicerTransactionLineId).Should().OnlyHaveUniqueItems();
        await fixture.AssertPrincipalAsync(100_000m, 40_000m);
        (await fixture.History.LoadAsync()).Receipts.Should().BeEmpty();

        var applied = await statements.ApplyAsync(imported.BatchId, new([]));
        applied.AppliedRowCount.Should().Be(2);
        var restarted = fixture.Statements();
        var repeat = await restarted.ImportAsync(Delivery(
            Row(b, "PAY-B-1", "renumbered-B"), Row(a, "PAY-A-1", "renumbered-A", gross: "1000.00")));
        repeat.BatchId.Should().BeEmpty();
        repeat.Preview.DuplicateRowCount.Should().Be(2);
        (await restarted.ApplyAsync(imported.BatchId, new(["1", "2"]))).AppliedRowCount.Should().Be(0);
        (await restarted.GetBatchAsync(imported.BatchId))!.AppliedRowCount.Should().Be(2);
        (await db.Store.GetServicerTransactionLinesAsync(imported.BatchId)).Should().BeEquivalentTo(lines);
        await fixture.AssertPrincipalAsync(99_100m, 39_100m);
        await fixture.AssertPostingsAsync(a, b);
    }

    [DirectLendingDatabaseFact]
    public async Task TwoEventsOnSameLoan_UseIndependentChildCommandsAndRejectAppliedRetarget()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var statements = fixture.Statements();
        var caller = new DirectLendingCommandMetadataDto(Guid.NewGuid(), Guid.NewGuid(), null, "fixture", false);
        var imported = await statements.ImportAsync(Delivery(
            Row(fixture.LoanA, "PAY-A-1", "1"), Row(fixture.LoanA, "PAY-A-2", "2")));
        // Commit the payments after another worker evaluated an unapplied correction.
        // Its stale proposal must be reclassified against the receipts before it is saved.
        ServicerStatementApplyResultDto? applied = null;
        var correcting = fixture.Statements(new BeforeCommitStore(fixture.History, async _ =>
        {
            applied ??= await statements.ApplyAsync(imported.BatchId, new([]), caller);
        }));
        var retarget = await correcting.ImportAsync(Delivery(Row(fixture.LoanB, "PAY-A-1", "3")));
        applied!.AppliedRowCount.Should().Be(2);
        retarget.Preview.Rows.Single().Identity!.Disposition.Should().Be("AppliedCorrection");
        var state = await fixture.History.LoadAsync();
        var attempts = state.Batches.Single().ApplyAttempts;
        attempts.Should().HaveCount(2).And.OnlyContain(a => a.CallerCommandId == caller.CommandId);
        attempts.Select(a => a.Claim!.CommandId).Should().OnlyHaveUniqueItems().And.NotContain(caller.CommandId!.Value);

        retarget.BatchId.Should().BeEmpty();
        retarget.ReviewId.Should().NotBeNull();
        (await fixture.History.LoadAsync()).Batches.Should().ContainSingle();
        await fixture.AssertPrincipalAsync(98_200m, 40_000m);
        await fixture.AssertPostingsAsync(fixture.LoanA, fixture.LoanA);
    }

    [DirectLendingDatabaseFact]
    public async Task JournalBookDiffersFromAuthorizedSourceBook_RefusesTheEntireFinancialCommit()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var otherBook = Guid.NewGuid();
        var statements = fixture.Statements(sourceBook: otherBook);
        var imported = await statements.ImportAsync(Delivery(Row(fixture.LoanA, "PAY-A-1", "1")));
        imported.BatchId.Should().NotBeEmpty();
        var result = await statements.ApplyAsync(imported.BatchId, new([]));
        result.AppliedRowCount.Should().Be(0);
        result.Issues.Should().ContainSingle(i => i.Severity == "Error");
        var history = await fixture.History.LoadAsync();
        history.Batches.Single().ApplyAttempts.Single().Claim!.LedgerBookId.Should().Be(otherBook);
        await fixture.AssertPrincipalAsync(100_000m, 40_000m);
        await fixture.AssertPostingsAsync();
    }

    [DirectLendingDatabaseFact]
    public async Task SharedCashReferenceOnOneLoan_RetainsFirstSuccessWithoutPostingUnlinkedSecondPayment()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var statements = fixture.Statements();
        var imported = await statements.ImportAsync(Delivery(
            Row(fixture.LoanA, "PAY-A-1", "1", paymentRef: "shared-wire"),
            Row(fixture.LoanA, "PAY-A-2", "2", paymentRef: "shared-wire")));
        imported.Preview.ReadyToApplyRowCount.Should().Be(2);

        var result = await statements.ApplyAsync(imported.BatchId, new([]));
        result.AppliedRowCount.Should().Be(1);
        result.Issues.Should().NotBeEmpty();
        (await fixture.Statements().GetBatchAsync(imported.BatchId))!.AppliedRowCount.Should().Be(1);
        await fixture.AssertPrincipalAsync(99_100m, 40_000m);
        await fixture.AssertPostingsAsync(fixture.LoanA);
    }

    [DirectLendingDatabaseFact]
    public async Task CorrectionBeforeClaim_FencesStaleWorkerAndAppliesOnlyReviewedReplacement()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var statements = fixture.Statements();
        var delivery = Delivery(Row(fixture.LoanA, "PAY-A-1", "1"));
        var original = await statements.ImportAsync(delivery);
        var correction = Delivery(Row(fixture.LoanB, "PAY-B-REKEYED", "2", corrects: "PAY-A-1"));
        ServicerStatementImportResultDto? proposed = null;
        var stale = fixture.Statements(new BeforeCommitStore(fixture.History, async _ =>
        {
            proposed ??= await statements.ImportAsync(correction);
        }));

        (await stale.ApplyAsync(original.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        proposed!.ReviewId.Should().NotBeNull();
        (await statements.GetBatchAsync(original.BatchId))!.ReadyToApplyRowCount.Should().Be(0);
        (await fixture.History.LoadAsync()).Batches.Should().ContainSingle();
        var replacement = await statements.ReviewAsync(proposed!.ReviewId!.Value,
            new("AcceptReplacement", proposed.ExpectedVersion!.Value, "wire-evidence-B", "Confirmed facility B."),
            "fixture-controller");
        replacement!.BatchId.Should().NotBeEmpty();
        replacement!.Preview.Rows.Single().Identity!.OwnerId.Should().Be(original.Preview.Rows.Single().Identity!.OwnerId);
        replacement!.Preview.Rows.Single().Identity!.Revision.Should().Be(2);
        var aliases = (await fixture.History.LoadAsync()).Aliases;
        aliases.Should().HaveCount(2);
        aliases.Select(a => a.OwnerId).Distinct().Should().ContainSingle();
        await fixture.AssertPrincipalAsync(100_000m, 40_000m);
        (await statements.ApplyAsync(original.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        (await statements.ApplyAsync(replacement!.BatchId, new([]))).AppliedRowCount.Should().Be(1);
        var replay = await fixture.Statements().ImportAsync(delivery);
        replay.Preview.Rows.Single().Identity!.Disposition.Should().Be("SupersededReplay");
        await fixture.AssertPrincipalAsync(100_000m, 39_100m);
        await fixture.AssertPostingsAsync(fixture.LoanB);
    }

    [DirectLendingDatabaseFact]
    public async Task ReportLineFailure_RollsBackBatchOwnershipAndNumbersTogether()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var statements = fixture.Statements();
        var delivery = Delivery(Row(fixture.LoanA, "PAY-A-1", "1", loanNumber: "A-001"));
        var before = await fixture.History.LoadAsync();
        await SqlAsync(db, $"alter table {db.Schema}.servicer_transaction_report_line add constraint fail_line check (false) not valid");
        Func<Task> import = () => statements.ImportAsync(delivery);
        (await import.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("fail_line");
        (await fixture.History.LoadAsync()).Should().BeEquivalentTo(before);
        (await SqlAsync(db, $"select count(*) from {db.Schema}.servicer_report_batch")).Should().Be(0L);
        await SqlAsync(db, $"alter table {db.Schema}.servicer_transaction_report_line drop constraint fail_line");

        (await fixture.Statements().ImportAsync(delivery)).BatchId.Should().NotBeEmpty();
        var after = await fixture.History.LoadAsync();
        after.Batches.Should().ContainSingle();
        after.Aliases.Should().ContainSingle();
        after.LoanNumbers.Should().ContainSingle(n => n.ServicerLoanNumber == "A-001");
        after.Receipts.Should().BeEmpty();
    }

    [DirectLendingDatabaseFact]
    public async Task JournalFailure_RollsBackFinancialEffectsAndBlocksUnknownAttemptAfterRestart()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var statements = fixture.Statements();
        var imported = await statements.ImportAsync(Delivery(Row(fixture.LoanA, "PAY-A-1", "1", paymentRef: "late-wire")));
        var before = await db.Store.LoadAsync(fixture.LoanA);
        var rowVersionSql = $"select xmin::text from {db.Schema}.loan_state where loan_id = '{fixture.LoanA:D}'";
        var beforeVersion = await SqlAsync(db, rowVersionSql);
        await SqlAsync(db, $"alter table {fixture.Ledger.SchemaName}.journal_entries add constraint fail_journal check (false) not valid");
        Func<Task> apply = () => statements.ApplyAsync(imported.BatchId, new([]));
        (await apply.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("fail_journal");
        await SqlAsync(db, $"alter table {fixture.Ledger.SchemaName}.journal_entries drop constraint fail_journal");

        var restarted = fixture.Statements();
        var history = await fixture.History.LoadAsync();
        var attempt = history.Batches.Single().ApplyAttempts.Single();
        attempt.Applied.Should().BeNull();
        history.Receipts.Should().BeEmpty();
        (await restarted.GetBatchAsync(imported.BatchId))!.ReadyToApplyRowCount.Should().Be(0);
        (await restarted.ApplyAsync(imported.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        (await db.Store.LoadAsync(fixture.LoanA)).Should().BeEquivalentTo(before);
        (await SqlAsync(db, rowVersionSql)).Should().Be(beforeVersion, "a failed dispatch cannot write a reconstructed loan");
        await fixture.AssertPostingsAsync();

        // The exact attempt can be fenced and retried only after a proven non-commit.
        var claim = attempt.Claim!;
        var resolved = await restarted.ResolveApplyOutcomeAsync(imported.BatchId, "1", false,
            "fixture-controller", "Journal constraint aborted this transaction.",
            attemptId: claim.AttemptId, expectedVersion: history.Version, evidence: "rollback-proof-001");
        resolved!.ReadyToApplyRowCount.Should().Be(1);
        var stale = new DirectLendingCommandMetadataDto(claim.CommandId, null, null, "fixture", false)
        { Remittance = claim };
        var payment = new ApplyMixedPaymentRequest(1_000m, new(2026, 11, 30), new(80m, 0m, 15m, 5m, 900m), "late-wire");
        RemittanceFence.HashRequest(payment).Should().Be(claim.RequestHash);
        Func<Task> lateDispatch = () => fixture.RestartService().ApplyMixedPaymentAsync(fixture.LoanA, payment, stale);
        (await lateDispatch.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.ConcurrencyConflict);
        (await restarted.ApplyAsync(imported.BatchId, new(["1"]))).AppliedRowCount.Should().Be(1);
        await fixture.AssertPrincipalAsync(99_100m, 40_000m);
        await fixture.AssertPostingsAsync(fixture.LoanA);
    }

    [DirectLendingDatabaseFact]
    public async Task MissingIntentOrCompletion_NeverResendsAndRecoversOnlyCommittedAttempt()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var imported = await fixture.Statements().ImportAsync(Delivery(Row(fixture.LoanA, "PAY-A-1", "1")));
        var intentFault = fixture.Statements(new BeforeCommitStore(fixture.History,
            _ => throw new IOException("claim unavailable")));
        Func<Task> apply = () => intentFault.ApplyAsync(imported.BatchId, new([]));
        await apply.Should().ThrowAsync<IOException>().WithMessage("claim unavailable");
        (await fixture.History.LoadAsync()).Batches.Single().ApplyAttempts.Should().BeEmpty();
        await fixture.AssertPostingsAsync();

        var completionFault = fixture.Statements(new BeforeCommitStore(fixture.History, next =>
            next.Batches.Single().ApplyAttempts.Any(a => a.Applied == true)
            ? throw new IOException("lost completion") : Task.CompletedTask));
        apply = () => completionFault.ApplyAsync(imported.BatchId, new([]));
        await apply.Should().ThrowAsync<IOException>().WithMessage("lost completion");
        var pending = await fixture.History.LoadAsync();
        var receipt = pending.Receipts.Single();
        pending.Batches.Single().ApplyAttempts.Single().Applied.Should().BeNull();
        var restarted = fixture.Statements();
        (await restarted.GetBatchAsync(imported.BatchId))!.ReadyToApplyRowCount.Should().Be(0);
        (await restarted.ApplyAsync(imported.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        Func<Task> contradict = () => restarted.ResolveApplyOutcomeAsync(imported.BatchId, "1", false,
            "fixture-controller", "Probe a contradictory report.", attemptId: receipt.AttemptId,
            expectedVersion: pending.Version, evidence: "no-cash-assertion");
        (await contradict.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);
        var proof = receipt.EventId.ToString("D");
        var resolved = await restarted.ResolveApplyOutcomeAsync(imported.BatchId, "1", true,
            "fixture-controller", "Verified committed receipt.", attemptId: receipt.AttemptId,
            expectedVersion: pending.Version, evidence: proof);
        resolved!.AppliedRowCount.Should().Be(1);
        (await fixture.History.LoadAsync()).Batches.Single().ApplyAttempts.Should().ContainSingle(a => a.Applied == true);
        await fixture.AssertPrincipalAsync(99_100m, 40_000m);
        await fixture.AssertPostingsAsync(fixture.LoanA);
    }

    [DirectLendingDatabaseFact]
    public async Task SeparateServices_RacingAdmissionAndClaim_CommitOneReportAndOnePayment()
    {
        await using var db = await OpenDatabaseAsync();
        var fixture = await Fixture.CreateAsync(db);
        var delivery = Delivery(Row(fixture.LoanA, "PAY-A-1", "1"));
        var admissionBarrier = RacingStore(fixture.History);
        var imports = await Task.WhenAll(
            fixture.Statements(admissionBarrier).ImportAsync(delivery),
            fixture.Statements(admissionBarrier).ImportAsync(delivery));
        var batchId = imports.Single(result => result.BatchId != Guid.Empty).BatchId;
        imports.Single(result => result.BatchId == Guid.Empty).Preview.DuplicateRowCount.Should().Be(1);
        (await SqlAsync(db, $"select count(*) from {db.Schema}.servicer_report_batch")).Should().Be(1L);
        (await db.Store.GetServicerTransactionLinesAsync(batchId)).Should().ContainSingle();

        var claimBarrier = RacingStore(fixture.History);
        var results = await Task.WhenAll(
            fixture.Statements(claimBarrier).ApplyAsync(batchId, new([])),
            fixture.Statements(claimBarrier).ApplyAsync(batchId, new(["1"])));
        results.Sum(result => result.AppliedRowCount).Should().Be(1);
        (await fixture.History.LoadAsync()).Batches.Single().ApplyAttempts.Should().ContainSingle();
        await fixture.AssertPrincipalAsync(99_100m, 40_000m);
        await fixture.AssertPostingsAsync(fixture.LoanA);
    }

    private static async Task<DirectLendingPostgresTestDatabase> OpenDatabaseAsync() =>
        await DirectLendingPostgresTestDatabase.CreateOrSkipAsync()
        ?? throw new InvalidOperationException("The database fact ran without a test database.");

    private static async Task<object?> SqlAsync(DirectLendingPostgresTestDatabase db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static string Row(Guid loan, string eventId, string id, string gross = "1000",
        string? loanNumber = null, string? paymentRef = null, string? corrects = null) =>
        $"{id},Remittance,{loan:D},{eventId},2026-11-30,2026-12-01,{gross},900,80,15,5,USD,ApplyMixedPayment,{loanNumber},{paymentRef},{corrects}";

    private static ServicerStatementImportRequestDto Delivery(params string[] rows) =>
        new(ServicerStatementKind.Remittance, "Synthetic", new(2026, 11, 30), "csv", "receipt.csv",
            "rowId,kind,loanId,sourceEventId,effectiveDate,settlementDate,grossAmount,principalAmount,interestAmount,feeAmount,penaltyAmount,currency,applyMode,servicerLoanNumber,paymentRef,correctsSourceEventId\n"
            + string.Join('\n', rows),
            FundAccountId: "fund-synthetic", CashAccountId: "cash-synthetic",
            SourceBindingId: "servicer-binding-1", SourceAccountId: "SRC-001");

    // Let two independent services evaluate the same version before either CAS can proceed.
    private static IServicerStatementBatchStore RacingStore(IServicerStatementBatchStore inner)
    {
        var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrivals = 0;
        return new BeforeCommitStore(inner, async _ =>
        {
            if (Interlocked.Increment(ref arrivals) == 2)
                bothReady.SetResult();
            await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
        });
    }

    private sealed class BeforeCommitStore(IServicerStatementBatchStore inner,
        Func<ServicerStatementState, Task> before) : IServicerStatementBatchStore
    {
        public bool IsPostgres => true;
        public bool IsDurable => true;
        public Task<ServicerStatementState> LoadAsync(CancellationToken ct = default) => inner.LoadAsync(ct);

        public async Task<bool> TryCommitAsync(long expectedVersion, ServicerStatementState next,
            RemittanceReport? report = null, CancellationToken ct = default)
        {
            await before(next);
            return await inner.TryCommitAsync(expectedVersion, next, report, ct);
        }
    }

    // Keep the real journal in the same database and transaction as the servicing state.
    // The default Direct Lending fixture deliberately uses a no-op journal.
    private sealed class Fixture(DirectLendingPostgresTestDatabase db, LedgerJournalStoreOptions ledger, Guid book)
    {
        public Guid LoanA { get; } = Guid.NewGuid();
        public Guid LoanB { get; } = Guid.NewGuid();
        public LedgerJournalStoreOptions Ledger => ledger;
        public PostgresServicerStatementBatchStore History => new(db.Store);

        public static async Task<Fixture> CreateAsync(DirectLendingPostgresTestDatabase db)
        {
            var options = new LedgerJournalStoreOptions
            {
                ConnectionString = db.ConnectionString,
                SchemaName = db.CreateSchemaName("remit_ledger"),
                RequireGovernedPostingCommand = true,
                RequireExpectedVersion = true
            };
            await new LedgerMigrationRunner(options).EnsureMigratedAsync();
            var journal = new PostgresLedgerJournalStore(options);
            var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var book = new LedgerBookRecord(Guid.NewGuid(), "remittance-fixture", Guid.NewGuid(),
                FundStructureNodeKindDto.Fund, "Synthetic loan book", "USD", at, at);
            await journal.SaveLedgerBookAsync(book);
            await journal.SavePeriodAsync(new LedgerAccountingPeriod(Guid.NewGuid(), book.LedgerBookId, 2026, 1,
                "2026", new(2026, 1, 1), new(2026, 12, 31), "Open", at, null, 0)
            { MutationActor = "fixture-controller" }, 0);

            var fixture = new Fixture(db, options, book.LedgerBookId);
            var service = fixture.RestartService();
            var borrower = new BorrowerInfoDto(Guid.NewGuid(), "Synthetic borrower", Guid.NewGuid());
            var funded = new DateOnly(2026, 11, 1);
            var terms = new DirectLendingTermsDto(funded, funded.AddYears(3), 1_000_000m, CurrencyCode.USD,
                RateTypeKind.Fixed, 0.18m, null, null, null, null, DayCountBasis.Act360,
                PaymentFrequency.Quarterly, AmortizationType.InterestOnly, 0m, null, true, null,
                PrepaymentPenaltyRate: 0.01m,
                SecurityMasterReference: new(DirectLendingPostgresTestDatabase.TestSecurityId,
                    DirectLendingPostgresTestDatabase.TestSecuritySymbol, "test", "test-approval", "test-map"));
            foreach (var (id, name, principal) in new[] { (fixture.LoanA, "A", 100_000m), (fixture.LoanB, "B", 40_000m) })
            {
                await service.CreateLoanAsync(new(id, $"Synthetic facility {name}", borrower, funded, terms));
                await service.ActivateLoanAsync(id, new(funded));
                await service.BookDrawdownAsync(id, new(principal, funded, funded, $"wire-{name}"));
                for (var day = 1; day <= 8; day++)
                    await service.PostDailyAccrualAsync(id, new(funded.AddDays(day)));
                await service.AssessFeeAsync(id, new("Servicing", 30m, funded.AddDays(9), "fixture-fee"));
                var seeded = await service.ChargePrepaymentPenaltyAsync(id, new(principal, funded.AddDays(10), "fixture-penalty"));
                var balances = seeded!.Balances;
                balances.InterestAccruedUnpaid.Should().BeGreaterThanOrEqualTo(160m);
                balances.FeesAccruedUnpaid.Should().Be(30m);
                balances.PenaltyAccruedUnpaid.Should().BeGreaterThanOrEqualTo(10m);
            }
            return fixture;
        }

        public DirectLendingServicerStatementService Statements(IServicerStatementBatchStore? history = null, Guid? sourceBook = null) =>
            new(RestartService(), history ?? History, new ServicerSourcePolicy(
                [new("tenant-synthetic", "entity-synthetic", "servicer-binding-1", "SRC-001",
                    "fund-synthetic", "cash-synthetic", [LoanA, LoanB], LedgerBookId: sourceBook ?? book)]));

        // Only the entity and intercompany prerequisites are synthetic. The journal store
        // still validates the posting command, period version, book and balanced entries.
        private sealed record FixtureAuthority(string ControlName, Guid Book) : ILedgerPostingAuthority
        {
            public Task<IAsyncDisposable> AcquireAsync(IReadOnlyList<LedgerPostingAuthorityContext> contexts,
                CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var context in contexts)
                    context.Decisions.Add(new(ControlName, "remittance-fixture", context.Book.LedgerBookId == Book,
                        "Synthetic remittance book for PostgreSQL integration tests."));
                return Task.FromResult<IAsyncDisposable>(EmptyLedgerAuthorityLease.Instance);
            }
        }

        public PostgresDirectLendingService RestartService()
        {
            var journal = new PostgresLedgerJournalStore(ledger, postingAuthorities: () =>
                [new FixtureAuthority("entity-lifecycle", book), new FixtureAuthority("intercompany", book)]);
            var store = new PostgresDirectLendingStateStore(db.Options, journal);
            var query = new PostgresDirectLendingQueryService(store, store, new DirectLendingEventRebuilder());
            var projector = new LoanAccountingProjector(journal, new AccountingPolicyService(),
                DirectLendingPostgresTestDatabase.SecurityMaster);
            return new(new PostgresDirectLendingCommandService(store, store, query, projector, db.Options), query);
        }

        public async Task AssertPrincipalAsync(decimal expectedA, decimal expectedB)
        {
            var rebuilder = new DirectLendingEventRebuilder();
            foreach (var (id, expected) in new[] { (LoanA, expectedA), (LoanB, expectedB) })
            {
                var live = (await db.Store.LoadAsync(id))!;
                live.Servicing.Balances.PrincipalOutstanding.Should().Be(expected);
                var rebuilt = rebuilder.Rebuild(id, await db.Store.GetHistoryAsync(id))!;
                rebuilt.Servicing.Balances.Should().Be(live.Servicing.Balances);
            }
        }

        public async Task AssertPostingsAsync(params Guid[] expectedLoans)
        {
            var history = await History.LoadAsync();
            history.Receipts.Select(r => r.LoanId).Should().BeEquivalentTo(expectedLoans);
            history.Receipts.Select(r => r.OwnerId).Distinct().Should().HaveCount(expectedLoans.Length);
            history.Receipts.Select(r => r.CommandId).Distinct().Should().HaveCount(expectedLoans.Length);
            var journal = new PostgresLedgerJournalStore(ledger);
            var payments = new List<LedgerJournalEntryRecord>();
            foreach (var loanId in new[] { LoanA, LoanB })
            {
                var receipts = history.Receipts.Where(r => r.LoanId == loanId).ToArray();
                var events = (await db.Store.GetHistoryAsync(loanId)).Where(e => e.EventType == PaymentEvent).ToArray();
                events.Select(e => e.EventId).Should().BeEquivalentTo(receipts.Select(r => r.EventId));
                events.Select(e => e.CommandId).Should().BeEquivalentTo(receipts.Select(r => (Guid?)r.CommandId));
                var cash = (await db.Store.GetCashTransactionsAsync(loanId))
                    .Where(c => c.TransactionType == "MixedPayment").ToArray();
                cash.Select(c => c.SourceEventId).Should().BeEquivalentTo(receipts.Select(r => r.EventId));
                var allocations = await db.Store.GetPaymentAllocationsAsync(loanId);
                allocations.Should().HaveCount(4 * receipts.Length);
                foreach (var receipt in receipts)
                {
                    var attempt = history.Batches.SelectMany(b => b.ApplyAttempts)
                        .Single(a => a.Claim?.AttemptId == receipt.AttemptId);
                    attempt.Claim.Should().Be(receipt.Fence);
                    attempt.Claim!.OwnerId.Should().Be(receipt.OwnerId);
                    attempt.Claim!.IntentHash.Should().Be(receipt.IntentHash);
                    (await SqlAsync(db, $"""
                        select count(distinct topic) from {db.Schema}.outbox_message
                        where message_key = '{loanId:D}/{receipt.EventId:D}'
                          and payload->>'sourceEventId' = '{receipt.EventId:D}'
                          and payload->>'commandId' = '{receipt.CommandId:D}'
                          and payload->>'loanId' = '{loanId:D}'
                        """)).Should().Be(3L);
                    var transaction = cash.Single(c => c.SourceEventId == receipt.EventId);
                    transaction.Amount.Should().Be(1000m);
                    allocations.Where(a => a.SourceEventId == receipt.EventId && a.CashTransactionId == transaction.CashTransactionId)
                        .Select(a => a.AllocatedAmount).Should().BeEquivalentTo(new[] { 900m, 80m, 15m, 5m });
                }
                var postings = (await journal.GetByAggregateAsync(loanId))
                    .Where(j => j.Entry.Metadata?.ActivityType == PaymentEvent).ToArray();
                postings.Select(j => j.SourceEventId).Should().BeEquivalentTo(receipts.Select(r => (Guid?)r.EventId));
                postings.Select(j => j.CommandId).Should().BeEquivalentTo(receipts.Select(r => (Guid?)r.CommandId));
                payments.AddRange(postings);
            }

            var count = expectedLoans.Length;
            (await SqlAsync(db, $"""
                select count(*) from {db.Schema}.outbox_message
                where payload->>'eventType' = '{PaymentEvent}'
                """)).Should().Be(count * 3L);
            payments.Should().HaveCount(count);
            // A newly opened verifier must still validate the whole committed journal history
            // after replay, concurrent claims, or a rolled-back posting attempt.
            var verified = await journal.VerifyLedgerEventAuditAsync();
            verified.ChainedEvents.Should().BeGreaterThan(0);
            verified.ChainedEvents.Should().Be((long)(await SqlAsync(db,
                $"select count(*) from {ledger.SchemaName}.ledger_event_audit_events"))!);
            if (count == 0)
                return;
            payments.Should().OnlyContain(j => j.Entry.IsBalanced);
            var lines = payments.SelectMany(j => j.Entry.Lines).ToArray();
            lines.Where(l => l.Account.Name == "Cash").Sum(l => l.Debit).Should().Be(1_000m * count);
            lines.Where(l => l.Account.Name == "LoanPrincipal").Sum(l => l.Credit).Should().Be(900m * count);
            lines.Where(l => l.Account.Name == "AccruedInterestReceivable").Sum(l => l.Credit).Should().Be(80m * count);
            lines.Where(l => l.Account.Name == "FeeReceivable").Sum(l => l.Credit).Should().Be(15m * count);
            lines.Where(l => l.Account.Name == "PenaltyReceivable").Sum(l => l.Credit).Should().Be(5m * count);
        }
    }
}
