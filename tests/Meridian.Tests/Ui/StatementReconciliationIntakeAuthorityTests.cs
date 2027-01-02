using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.Accounts;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Strategies.Services;
using Meridian.Contracts.Reconciliation;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Guards the month-end statement-intake failure mode where ambiguous or closed accounting scope
/// could otherwise retain evidence outside the exact account, tenant, company, book, and period
/// authority, or leave governed reconciliation casework unpublished until an operator opens a UI.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class StatementReconciliationIntakeAuthorityTests : IDisposable
{
    private const string TenantId = "tenant-alpha";
    private const string CompanyId = "company-alpha";
    private const string ExternalAccountId = "CUSTODY-7842";
    private const string SourceInstitution = "Northstar Custody";
    private const string StatementRunId = "statement-run-june-2026";
    private const string SourceBreakId = "statement-break-cash-june-2026";
    private static readonly Guid FundAccountId =
        Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid FundProfileId =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid LedgerBookId =
        Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid AccountingPeriodId =
        Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateOnly PeriodStart = new(2026, 6, 1);
    private static readonly DateOnly PeriodEnd = new(2026, 6, 30);
    private static readonly DateTimeOffset ObservedAt =
        new(2026, 7, 1, 8, 15, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "meridian-statement-intake-authority-tests",
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseHandoff_RequiresTheVerifiedBookMemberAndRetainsWorkflowVersion(bool member)
    {
        var entity = Guid.NewGuid();
        var book = Book(LedgerBookId) with
        {
            FundStructureNodeId = member ? entity : Guid.NewGuid(),
            FundStructureNodeKind = FundStructureNodeKindDto.Entity
        };
        var harness = CreateHarness([book], [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)]);
        harness.Accounts.GetAccountAsync(FundAccountId, Arg.Any<CancellationToken>())
            .Returns(Account() with { EntityId = entity, EffectiveFrom = DateTimeOffset.UnixEpoch });

        var execution = await harness.Workflow.StartAsync(Command(), CancellationToken.None);
        execution.Workflow.OperationsWorkflowId.Should().NotBeNull();
        var workflow = await harness.Operations.GetAsync(execution.Workflow.OperationsWorkflowId!.Value, CancellationToken.None);
        execution.ImportResult!.CloseHandoff.Should().Be(member
            ? new StatementCloseHandoffDto(FundAccountId, entity, workflow!.Version) : null);
    }

    [Fact]
    public async Task Scenario_MonthEndStatementIntake_ExactAuthorityPublishesCaseworkAndOperationsEvidenceBeforeReview()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var harness = CreateHarness(
            [Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)]);

        var execution = await harness.Workflow.StartAsync(Command(), ct);

        var exactScope = new StatementAccountingScope(
            FundProfileId.ToString("D"),
            LedgerBookId,
            AccountingPeriodId,
            PeriodEnd);
        execution.Workflow.WorkflowId.Should().StartWith("statement-reconciliation-report-");
        execution.Workflow.Status.Should().Be(
            StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        execution.Workflow.AccountingScope.Should().BeEquivalentTo(exactScope);
        execution.Workflow.RetainedArtifacts.Should().BeEmpty(
            "the existing statement workflow must begin governed casework before rendering");
        harness.Imports.CommitCount.Should().Be(1);
        harness.Imports.LastRequest.Should().NotBeNull();
        harness.Imports.LastRequest!.AccountingScope.Should().Be(exactScope);

        var queueItem = (await harness.Queue.GetAllAsync(ct: ct))
            .Should().ContainSingle().Which;
        queueItem.SourceType.Should().Be("statement");
        queueItem.SourceImportId.Should().Be(StatementRunId);
        queueItem.SourceBreakId.Should().Be(SourceBreakId);
        queueItem.FundAccountId.Should().Be(FundAccountId.ToString("D"));
        queueItem.FundProfileId.Should().Be(FundProfileId.ToString("D"));
        queueItem.LedgerBookId.Should().Be(LedgerBookId);
        queueItem.AccountingPeriodId.Should().Be(AccountingPeriodId.ToString("D"));
        queueItem.AsOfDate.Should().Be(PeriodEnd);
        queueItem.Lineage.Should().NotBeNull();
        queueItem.Lineage!.ObservationState.Should().Be("New");
        queueItem.Lineage.LastObservedRunId.Should().Be(StatementRunId);
        queueItem.BlockedOutputs.Should().BeEquivalentTo(
            ["FinalReport", "PeriodClose", "ClientDelivery"]);

        var operationsSummary = (await harness.Operations.ListAsync(
                FundAccountId,
                AccountingPeriodId.ToString("D"),
                status: null,
                ct: ct,
                ledgerBookId: LedgerBookId))
            .Should().ContainSingle().Which;
        var operations = await harness.Operations.GetAsync(operationsSummary.WorkflowId, ct);
        operations.Should().NotBeNull();
        operations!.BrokerIntakeState.Should().Be(
            OperationsBrokerIntakeStateDto.Imported,
            "new statement intake must advance the existing Operations workflow through retained broker import");
        operations.LedgerBookId.Should().Be(LedgerBookId);
        execution.Workflow.OperationsWorkflowId.Should().Be(operations.WorkflowId);
        execution.ImportResult!.CloseHandoff.Should().BeNull("legacy accounts without an entity can only open casework");

        var timelineEvidence = (await harness.Operations
                .GetTimelineAsync(operations.WorkflowId, ct))
            .SelectMany(static entry => entry.References)
            .ToArray();
        timelineEvidence.Should().Contain(reference =>
            reference.EvidenceId == $"statement-intake:{StatementRunId}"
            && reference.Source == "statement-reconciliation-report"
            && reference.Route ==
            $"/api/workstation/reconciliation/statement-reconciliation-report/{execution.Workflow.WorkflowId}");
        timelineEvidence.Should().Contain(reference =>
            reference.Source == "statement-evidence-vault"
            && reference.Route == "evidence-vault:statement-vault-june-2026");
        execution.Workflow.EvidenceReferences.Should().Contain(
            $"operations-workflow:{operations.WorkflowId:D}");

        _ = harness.Accounts.Received(2).GetAccountAsync(FundAccountId, Arg.Any<CancellationToken>());
        _ = harness.Tenancy.Received(2).ResolveAsync(
                FundProfileId.ToString("D"),
                Arg.Any<CancellationToken>());
        _ = harness.LedgerBooks.Received(2).ListBooksAsync(
                Arg.Is<LedgerBookQuery>(query =>
                    query.FundProfileId == FundProfileId.ToString("D")
                    && query.AccountingBasis == AccountingBasisKindDto.Primary),
                Arg.Any<CancellationToken>());
        _ = harness.LedgerBooks.Received(2).ListPeriodsAsync(
                Arg.Is<LedgerPeriodQuery>(query => query.LedgerBookId == LedgerBookId),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsync_OlderSuccessfulRunAfterNewerComparison_RetainsCaseworkWithoutFailingOrClearing()
    {
        var harness = CreateHarness([Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)]);
        var imported = StatementRun();
        var artifact = new StatementRunMatchArtifact(StatementRunId, StatementRunId,
            imported.Breaks, imported.Cases, 0)
        {
            SourceComparisonComplete = true,
            SourceComparisonPolicyFingerprint = new string('a', 64),
            SourceComparisonPopulationKinds = ["cash"]
        };
        var source = StatementReconciliationIntakeAuthority.ComparisonSourceIdentity(imported.Import, artifact, SourceInstitution);
        var scope = new ReconciliationRunObservationScope(TenantId, CompanyId, FundProfileId.ToString("D"),
            FundAccountId.ToString("D"), LedgerBookId, AccountingPeriodId.ToString("D"), source, ExternalAccountId);
        await harness.Queue.ObserveCompletedRunAsync(new ReconciliationCompletedRunObservation(
            "newer-run", scope, ObservedAt.AddMinutes(1), true, true, []));

        var first = await harness.Workflow.StartAsync(Command());
        first.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        var olderCase = (await harness.Queue.GetAllAsync()).Should().ContainSingle().Which;
        olderCase.Lineage.Should().BeNull("older publication cannot replace the retained newer comparison head");
        olderCase.BlockedOutputs.Should().Contain("PeriodClose");
        await harness.Authority.PublishAsync(first.Workflow.WorkflowId, ImportResult(), imported.Import.AccountingScope!,
            TenantId, CompanyId, "statement-operations", SourceInstitution, []);
        (await harness.Queue.GetAllAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task PublishAsync_ReplayBeforeCallerCheckpoint_DoesNotRecreateUnscopedPredecessor()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var harness = CreateHarness(
            [Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)]);
        var scope = new StatementAccountingScope(
            FundProfileId.ToString("D"),
            LedgerBookId,
            AccountingPeriodId,
            PeriodEnd);

        var first = await harness.Authority.PublishAsync(
            "statement-reconciliation-report-replay-window",
            ImportResult(),
            scope,
            TenantId,
            CompanyId,
            "statement-operations",
            SourceInstitution,
            ["evidence-vault:statement-vault-june-2026"],
            ct);

        // Simulate a process loss after PublishAsync committed but before the caller persisted
        // OperationsWorkflowId into its own workflow snapshot.
        var replay = await harness.Authority.PublishAsync(
            "statement-reconciliation-report-replay-window",
            ImportResult(),
            scope,
            TenantId,
            CompanyId,
            "statement-operations",
            SourceInstitution,
            ["evidence-vault:statement-vault-june-2026"],
            ct);

        replay.OperationsWorkflowId.Should().Be(first.OperationsWorkflowId);
        var retained = (await harness.Queue.GetAllAsync(ct: ct))
            .Should().ContainSingle(
                "a replay must keep one destination-scoped case and must not recreate its removed unscoped predecessor")
            .Which;
        retained.FundProfileId.Should().Be(scope.FundProfileId);
        retained.LedgerBookId.Should().Be(scope.LedgerBookId);
        retained.AccountingPeriodId.Should().Be(scope.AccountingPeriodId.ToString("D"));
        retained.AsOfDate.Should().Be(scope.AsOfDate);
        retained.BlockedOutputs.Should().NotContain("reconciliation-scope-resolution");
        (await harness.Queue.GetAuditHistoryAsync(retained.BreakId, ct))
            .Should().ContainSingle(entry => entry.EventType == "CreateReplayAccepted");
    }

    [Fact]
    public async Task PublishAsync_ManyBreaks_WritesTheirCasesTogether()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var writes = new List<int>();
        var harness = CreateHarness(
            [Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)],
            moreBreaks: [.. Enumerable.Range(1, 9).Select(static index => StatementBreak() with
            {
                BreakId = $"another-break-{index}",
                StatementReference = $"{StatementRunId}:{index + 1}"
            })],
            queueWriter: (path, content, ct) =>
            {
                writes.Add(JsonNode.Parse(content)!["items"]!.AsArray().Count);
                return File.WriteAllTextAsync(path, content, ct);
            });

        await harness.Authority.PublishAsync("statement-reconciliation-report-many", ImportResult(),
            new StatementAccountingScope(FundProfileId.ToString("D"), LedgerBookId, AccountingPeriodId, PeriodEnd),
            TenantId, CompanyId, "statement-operations", SourceInstitution, [], timeout.Token);

        (await harness.Queue.GetAllAsync(ct: timeout.Token)).Should().HaveCount(10);
        writes[0].Should().Be(10, "every case is in the first write");
        writes.Count.Should().BeLessThanOrEqualTo(2, "only the run observation may write after the cases");
    }

    [Fact]
    public async Task PublishAsync_InformationalTransactionBreak_PublishesNonBlockingCasework()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        // A transaction break produced against an empty internal ledger-transaction population
        // carries the informational classification from the statement-run matcher.
        var informationalBreak = StatementBreak() with
        {
            BreakType = StatementBreakType.TransactionAmountMismatch,
            Severity = StatementValidationSeverity.Info,
            Classification = ReconciliationBreakClassifications.InternalTransactionPopulationUnavailable
        };
        var harness = CreateHarness(
            [Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)],
            informationalBreak);
        var scope = new StatementAccountingScope(
            FundProfileId.ToString("D"),
            LedgerBookId,
            AccountingPeriodId,
            PeriodEnd);

        await harness.Authority.PublishAsync(
            "statement-reconciliation-report-informational",
            ImportResult(),
            scope,
            TenantId,
            CompanyId,
            "statement-operations",
            SourceInstitution,
            ["evidence-vault:statement-vault-june-2026"],
            ct);

        var queueItem = (await harness.Queue.GetAllAsync(ct: ct))
            .Should().ContainSingle().Which;
        // The break is still published (nothing hidden), but with no close-gating outputs, an
        // Info severity, and an explicit machine-readable rationale for why it does not block.
        queueItem.SourceType.Should().Be("statement");
        queueItem.BlockedOutputs.Should().BeEmpty(
            "transaction breaks matched against an empty internal population must not block PeriodClose, FinalReport, or ClientDelivery");
        queueItem.Severity.Should().Be(ReconciliationBreakSeverity.Info);
        queueItem.LifecycleRationale.Should().Contain(
            ReconciliationBreakClassifications.InternalTransactionPopulationUnavailable);
    }

    [Fact]
    public async Task Scenario_AmbiguousPrimaryLedgerAuthority_FailsClosedBeforeStatementRetention()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var secondBookId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var harness = CreateHarness(
            [Book(LedgerBookId), Book(secondBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)]);

        var act = () => harness.Workflow.StartAsync(Command(), timeout.Token);

        var failure = await act.Should()
            .ThrowAsync<StatementReconciliationIntakeAuthorityException>();
        failure.Which.Code.Should().Be("STATEMENT_LEDGER_BOOK_AMBIGUOUS");
        harness.Imports.CommitCount.Should().Be(0);
        Directory.Exists(Path.Combine(
                harness.DataRoot,
                "reporting",
                "statement-reconciliation-report"))
            .Should().BeFalse("authority resolution must precede input retention");
        (await harness.Queue.GetAllAsync(ct: timeout.Token)).Should().BeEmpty();
        (await harness.Operations.ListAsync(ct: timeout.Token)).Should().BeEmpty();
    }

    [Fact]
    public async Task Scenario_AmbiguousAccountingPeriodAuthority_FailsClosedBeforeStatementRetention()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var secondPeriodId = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var harness = CreateHarness(
            [Book(LedgerBookId)],
            [
                Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open),
                Period(secondPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)
            ]);

        var act = () => harness.Workflow.StartAsync(Command(), timeout.Token);

        var failure = await act.Should()
            .ThrowAsync<StatementReconciliationIntakeAuthorityException>();
        failure.Which.Code.Should().Be("STATEMENT_ACCOUNTING_PERIOD_AMBIGUOUS");
        harness.Imports.CommitCount.Should().Be(0);
        Directory.Exists(Path.Combine(
                harness.DataRoot,
                "reporting",
                "statement-reconciliation-report"))
            .Should().BeFalse("ambiguous periods cannot create retained statement evidence");
        (await harness.Queue.GetAllAsync(ct: timeout.Token)).Should().BeEmpty();
        (await harness.Operations.ListAsync(ct: timeout.Token)).Should().BeEmpty();
    }

    [Fact]
    public async Task Scenario_ClosedAccountingPeriodAuthority_FailsClosedBeforeStatementRetention()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var harness = CreateHarness(
            [Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.SoftClosed)]);

        var act = () => harness.Workflow.StartAsync(Command(), timeout.Token);

        var failure = await act.Should()
            .ThrowAsync<StatementReconciliationIntakeAuthorityException>();
        failure.Which.Code.Should().Be("STATEMENT_ACCOUNTING_PERIOD_CLOSED");
        harness.Imports.CommitCount.Should().Be(0);
        Directory.Exists(Path.Combine(
                harness.DataRoot,
                "reporting",
                "statement-reconciliation-report"))
            .Should().BeFalse("a non-Open period cannot admit a new authoritative statement");
        (await harness.Queue.GetAllAsync(ct: timeout.Token)).Should().BeEmpty();
        (await harness.Operations.ListAsync(ct: timeout.Token)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("closed closed open", 2, "2026-08-31")]
    [InlineData("closed gap open", 1, null)]
    [InlineData("closed closed closed", 3, null)]
    [InlineData("open open open", 0, "2026-06-30")]
    public async Task FindNextOpenPeriodAsync_PassesClosedPeriodsButNeverAGap(string calendar, int passed, string? openEnd)
    {
        var may = new StatementAccountingScope(FundProfileId.ToString("D"), LedgerBookId, Guid.NewGuid(), new DateOnly(2026, 5, 31));
        var periods = calendar.Split(' ')
            .Select((state, month) => (State: state, Start: PeriodStart.AddMonths(month)))
            .Where(static entry => entry.State != "gap")
            .Select(static entry => Period(Guid.NewGuid(), LedgerBookId,
                entry.State == "open" ? LedgerPeriodStatusDto.Open : LedgerPeriodStatusDto.HardClosed) with
            {
                StartDate = entry.Start,
                EndDate = entry.Start.AddMonths(1).AddDays(-1)
            })
            .ToArray();
        var harness = CreateHarness([Book(LedgerBookId)], periods);

        var search = await harness.Authority.FindNextOpenPeriodAsync(may);

        search.ClosedPeriodEnds.Should().Equal(periods.Take(passed).Select(static period => period.EndDate));
        search.Open?.Scope.AsOfDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).Should().Be(openEnd);
        search.Open.Should().Be(openEnd is null ? null : new StatementAccountingPeriod(periods[passed].StartDate,
            may with { AccountingPeriodId = periods[passed].PeriodId, AsOfDate = periods[passed].EndDate }));
        search.AmbiguousStart.Should().BeNull();
    }

    [Theory]
    [InlineData(LedgerPeriodStatusDto.Open, LedgerPeriodStatusDto.HardClosed)]
    [InlineData(LedgerPeriodStatusDto.HardClosed, LedgerPeriodStatusDto.Open)]
    [InlineData(LedgerPeriodStatusDto.Open, LedgerPeriodStatusDto.Open)]
    [InlineData(LedgerPeriodStatusDto.HardClosed, LedgerPeriodStatusDto.SoftClosed)]
    public async Task FindNextOpenPeriodAsync_StopsWhereAMonthAndAQuarterStartTogether(LedgerPeriodStatusDto month, LedgerPeriodStatusDto quarter)
    {
        var may = new StatementAccountingScope(FundProfileId.ToString("D"), LedgerBookId, Guid.NewGuid(), new DateOnly(2026, 5, 31));
        var july = new DateOnly(2026, 7, 1);
        var harness = CreateHarness([Book(LedgerBookId)],
        [
            Period(Guid.NewGuid(), LedgerBookId, LedgerPeriodStatusDto.HardClosed) with { StartDate = new DateOnly(2026, 6, 1), EndDate = new DateOnly(2026, 6, 30) },
            Period(Guid.NewGuid(), LedgerBookId, month) with { StartDate = july, EndDate = new DateOnly(2026, 7, 31) },
            Period(Guid.NewGuid(), LedgerBookId, quarter) with { StartDate = july, EndDate = new DateOnly(2026, 9, 30) }
        ]);

        var search = await harness.Authority.FindNextOpenPeriodAsync(may);

        search.Open.Should().BeNull("either period could be the next one, whether it is open or closed");
        search.AmbiguousStart.Should().Be(july);
        search.ClosedPeriodEnds.Should().Equal(new DateOnly(2026, 6, 30));
    }

    [Theory]
    [InlineData(StatementRunRecoveryStatus.Running)]
    [InlineData(StatementRunRecoveryStatus.Failed)]
    public async Task Unfinished_recovery_keeps_publication_retryable_until_completed(StatementRunRecoveryStatus status)
    {
        var harness = CreateHarness([Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)], currentRecoveryStatus: () => status);
        var first = await harness.Workflow.StartAsync(Command());
        first.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Failed);
        first.Workflow.OperationsWorkflowId.Should().BeNull("an unfinished publication cannot be recorded as complete");
        first.Workflow.FailureReason.Should().Be(
            "Statement source publication requires completed recovery; retry after the retained run completes.");
        (await harness.Queue.GetAllAsync()).Should().OnlyContain(item => item.Lineage == null);

        status = StatementRunRecoveryStatus.Completed;
        var resumed = await harness.Workflow.ResumeAsync(first.Workflow.WorkflowId, TenantId, CompanyId);

        resumed!.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        resumed.Workflow.OperationsWorkflowId.Should().NotBeNull();
        (await harness.Queue.GetAllAsync()).Should().ContainSingle().Which.Lineage.Should().NotBeNull();
        harness.Imports.CommitCount.Should().Be(1, "publication resumes from the retained import");
    }

    [Fact]
    public async Task Published_transaction_lineage_uses_source_identity_without_break_classification()
    {
        var row = new CanonicalStatementRow(StatementRunId, 1, ExternalAccountId, "CUSIP1", 1m, 2m, 2m,
            "trade", PeriodEnd, "source-row")
        { ExternalTransactionId = "transaction-1", Currency = "USD" };
        var harness = CreateHarness([Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)], canonicalRow: row);
        await harness.Workflow.StartAsync(Command());
        var published = (await harness.Queue.GetAllAsync()).Should().ContainSingle().Which;

        // Independently observe the same source transaction under another comparison policy and
        // classification. Its business lineage must match the authority's retained observation.
        var expected = new FileReconciliationBreakQueueRepository(Path.Combine(_root, "reclassified"),
            NullLogger<FileReconciliationBreakQueueRepository>.Instance);
        var access = new ReconciliationBreakQueueScope(TenantId, CompanyId);
        var reclassified = published with
        {
            BreakId = "reclassified-break",
            SourceImportId = "reclassified-run",
            SourceBreakId = "reclassified-source-break",
            Lineage = null
        };
        await expected.CreateIfMissingAsync(access, reclassified);
        await expected.ObserveCompletedRunAsync(new ReconciliationCompletedRunObservation("reclassified-run",
            new ReconciliationRunObservationScope(TenantId, CompanyId, FundProfileId.ToString("D"),
                FundAccountId.ToString("D"), LedgerBookId, AccountingPeriodId.ToString("D"), "changed-policy", ExternalAccountId)
            { LineageSourceIdentity = SourceInstitution }, ObservedAt.AddMinutes(1), true, true,
            [new ReconciliationBreakObservation(reclassified.BreakId,
                StatementReconciliationIntakeAuthority.SourceSubject(row with { ActivityType = "fee", Symbol = "mapped", Currency = "EUR" })!)]));

        (await expected.GetByIdAsync(reclassified.BreakId))!.Lineage!.LineageId.Should().Be(published.Lineage!.LineageId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Published_group_requires_a_confirmed_assignment_before_clearing_prior_subjects(bool ambiguous)
    {
        var firstRow = new CanonicalStatementRow(StatementRunId, 1, ExternalAccountId, ambiguous ? "CUSIP1" : "UNMATCHED", 1m, 0m, 2m,
            "trade", PeriodEnd, "source-row-1")
        { ExternalTransactionId = "first", Currency = "USD" };
        var secondRow = firstRow with { SourceRowNumber = 2, Symbol = "CUSIP1", ExternalTransactionId = "second" };
        var harness = CreateHarness([Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)], canonicalRow: firstRow, extraRow: secondRow,
            configureArtifact: (canonical, artifact) =>
            {
                var book = new InternalLedgerTransaction("ledger", null, ExternalAccountId, "CUSIP1", "USD",
                    PeriodEnd, PeriodEnd, "trade", 1m, 2m, "journal:ledger");
                InternalLedgerTransaction[] ledger = ambiguous ? [book] :
                    [book with { Quantity = 0.4m, NetAmount = 0.8m },
                     book with { TransactionId = "ledger-two", EvidenceReference = "journal:two", Quantity = 0.6m, NetAmount = 1.2m }];
                var result = StatementRunMatcher.Match(canonical.Import, canonical.Rows, new([], [], ledger),
                    StatementToleranceProfile.Default, IdentityReconciliationFxRateProvider.Instance, "USD", ObservedAt);
                var retainedBreak = result.Breaks.Should().ContainSingle().Subject;
                retainedBreak.MatchEvidence.SourceAllocations.Should().HaveCount(ambiguous ? 2 : 1);
                return artifact with
                {
                    SourceComparisonPopulationKinds = ["transaction"],
                    Breaks = [artifact.Breaks[0] with { BreakCode = retainedBreak.Record.BreakCode }],
                    MatchCount = result.MatchCount,
                    MatchGroups = result.MatchGroups,
                    MatchGroupAllocations = result.GroupAllocations,
                    CaseMatchEvidence = new Dictionary<string, RetainedStatementMatchEvidence> { [SourceBreakId] = retainedBreak.MatchEvidence },
                    ExecutedTolerancePolicy = new(StatementToleranceProfile.DefaultProfileId, 1, PeriodEnd, artifact.SourceComparisonPolicyFingerprint!)
                };
            });
        var access = new ReconciliationBreakQueueScope(TenantId, CompanyId);
        var accounting = harness.Canonical.Import.AccountingScope!;
        var priorBreaks = new List<ReconciliationBreakObservation>();
        foreach (var row in new[] { firstRow, secondRow })
        {
            var item = ReconciliationBreakQueueProjection.ProjectStatement(StatementBreak() with
            {
                BreakId = $"previous-{row.SourceRowNumber}",
                StatementReference = $"previous:{row.SourceRowNumber}",
                InternalReference = "previous"
            }, accounting, FundAccountId.ToString("D"), access);
            await harness.Queue.CreateIfMissingAsync(access, item);
            priorBreaks.Add(new(item.BreakId, StatementReconciliationIntakeAuthority.SourceSubject(row)!));
        }
        var comparisonSource = StatementReconciliationIntakeAuthority.ComparisonSourceIdentity(harness.Canonical.Import, harness.Artifact, SourceInstitution);
        await harness.Queue.ObserveCompletedRunAsync(new("previous", new(TenantId, CompanyId, FundProfileId.ToString("D"),
            FundAccountId.ToString("D"), LedgerBookId, AccountingPeriodId.ToString("D"), comparisonSource, ExternalAccountId)
        { LineageSourceIdentity = SourceInstitution }, ObservedAt.AddMinutes(-1), true, true, priorBreaks));

        var published = await harness.Workflow.StartAsync(Command());
        published.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation);
        var current = (await harness.Queue.GetAllAsync()).Should().ContainSingle(item => item.SourceImportId == StatementRunId).Subject;
        current.StatementEvidence!.Match.SourceAllocations.Should().HaveCount(ambiguous ? 2 : 1);
        var secondPrior = (await harness.Queue.GetByIdAsync(priorBreaks[1].BreakId))!;
        if (ambiguous)
        {
            current.Lineage.Should().BeNull();
            secondPrior.Lineage!.ClearedAt.Should().BeNull();
            secondPrior.Lineage.LastObservedRunId.Should().Be("previous");
        }
        else
        {
            current.Lineage!.LastObservedRunId.Should().Be(StatementRunId);
            secondPrior.Lineage!.Regrouping!.Kind.Should().Be(ReconciliationSourceRegroupingKind.Split);
            secondPrior.Lineage.Regrouping.Group.Evidence.Match.LedgerAllocations.Should().HaveCount(2);
            secondPrior.Status.Should().Be(ReconciliationBreakQueueStatus.Open);
        }
    }

    [Fact]
    public void Run_level_tolerance_total_break_is_left_out_of_lineage_instead_of_stopping_it()
    {
        // The aggregate break has no statement row behind it. Lineage used to stop for the whole run on
        // a break without a row subject, so one such break kept every other break from clearing.
        var aggregate = new ReconciliationBreakRecord("aggregate", StatementRunId, StatementRunId,
            $"{StatementRunId}:{StatementToleranceAbsorption.AggregateCategory}", StatementToleranceAbsorption.AggregateExceededBreakCode,
            StatementToleranceAbsorption.AggregateCategory, 2m, 1m, true, ObservedAt, "Open");

        StatementReconciliationIntakeAuthority.IsRunLevelBreak(aggregate).Should().BeTrue();
        StatementReconciliationIntakeAuthority.IsRunLevelBreak(aggregate with
        { BreakCode = StatementToleranceAbsorption.AggregateNotComparableBreakCode }).Should().BeTrue();
        StatementReconciliationIntakeAuthority.IsRunLevelBreak(aggregate with { BreakCode = "TRANSACTION_UNMATCHED" }).Should().BeFalse();
    }

    [Fact]
    public async Task Corrupt_completed_artifact_cannot_establish_source_lineage()
    {
        var harness = CreateHarness([Book(LedgerBookId)],
            [Period(AccountingPeriodId, LedgerBookId, LedgerPeriodStatusDto.Open)], corruptCompletion: true);
        var execution = await harness.Workflow.StartAsync(Command());
        execution.Workflow.Status.Should().Be(StatementReconciliationReportWorkflowStatusDto.Failed);
        execution.Workflow.FailureReason.Should().Be(
            "Source comparison requires the exact import and match artifacts bound to the completed run checkpoint.");
        (await harness.Queue.GetAllAsync()).Should().OnlyContain(item => item.Lineage == null);
    }

    private IntakeHarness CreateHarness(
        IReadOnlyList<LedgerBookDto> books,
        IReadOnlyList<LedgerPeriodDto> periods,
        StatementBreakDto? statementBreak = null,
        StatementRunRecoveryStatus recoveryStatus = StatementRunRecoveryStatus.Completed,
        bool corruptCompletion = false,
        Func<StatementRunRecoveryStatus>? currentRecoveryStatus = null,
        CanonicalStatementRow? canonicalRow = null,
        CanonicalStatementRow? extraRow = null,
        Func<BrokerStatementImportResult, StatementRunMatchArtifact, StatementRunMatchArtifact>? configureArtifact = null,
        StatementBreakDto[]? moreBreaks = null,
        Func<string, string, CancellationToken, Task>? queueWriter = null)
    {
        var dataRoot = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(
                FundAccountId,
                Arg.Any<CancellationToken>())
            .Returns(Account());
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(
                FundProfileId.ToString("D"),
                Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(
                FundProfileId.ToString("D"),
                TenantId,
                CompanyId));
        var ledgerBooks = Substitute.For<ILedgerBookService>();
        ledgerBooks.ListBooksAsync(
                Arg.Any<LedgerBookQuery>(),
                Arg.Any<CancellationToken>())
            .Returns(books);
        ledgerBooks.ListPeriodsAsync(
                Arg.Any<LedgerPeriodQuery>(),
                Arg.Any<CancellationToken>())
            .Returns(periods);

        var importResult = ImportResult();
        var statementRun = StatementRun();
        if (extraRow is not null)
            statementRun = statementRun with { Import = statementRun.Import with { NormalizedRowCount = 2, RawRowCount = 2 } };
        var statementRuns = Substitute.For<IStatementRunWorkflowService>();
        statementRuns.GetAsync(
                StatementRunId,
                Arg.Any<CancellationToken>())
            .Returns(_ => statementRun);
        var reconciliation = Substitute.For<IReconciliationApiService>();
        reconciliation.ListOpenStatementBreaksAsync(
                Arg.Is<ReconciliationBreakQueueScope>(scope =>
                    scope.TenantId == TenantId
                    && scope.CompanyId == CompanyId),
                Arg.Any<CancellationToken>())
            .Returns([statementBreak ?? StatementBreak(), .. moreBreaks ?? []]);

        var derivation = new OperationsStatusDerivationService();
        var operations = new OperationsContinuityWorkflowService(
            new InMemoryOperationsContinuityRepository(derivation),
            new InMemoryOperationsWorkflowAuditStore(),
            derivation);
        var queue = new FileReconciliationBreakQueueRepository(
            Path.Combine(dataRoot, "reconciliation-casework"),
            NullLogger<FileReconciliationBreakQueueRepository>.Instance,
            stateWriter: queueWriter);
        var rows = new List<CanonicalStatementRow> { canonicalRow ?? new CanonicalStatementRow(StatementRunId, 1, ExternalAccountId,
            "", 0m, 0m, 125000m, "cash", PeriodEnd, "retained-source-row") };
        if (extraRow is not null)
            rows.Add(extraRow);
        var canonicalResult = new BrokerStatementImportResult(statementRun.Import with { ExecutedMappingFingerprint = new string('b', 64) }, rows);
        var canonical = Substitute.For<ICanonicalStatementStore>();
        canonical.GetImportAsync(StatementRunId, Arg.Any<CancellationToken>()).Returns(canonicalResult);
        var matchResult = new StatementRunMatchArtifact(StatementRunId, StatementRunId, statementRun.Breaks, statementRun.Cases, 0)
        {
            SourceComparisonComplete = true,
            SourceComparisonPolicyFingerprint = new string('a', 64),
            SourceComparisonMappingFingerprint = canonicalResult.Import.ExecutedMappingFingerprint,
            SourceComparisonPopulationKinds = ["cash"]
        };
        if (configureArtifact is not null)
        {
            matchResult = configureArtifact(canonicalResult, matchResult);
            statementRun = statementRun with
            {
                ExecutedTolerancePolicy = matchResult.ExecutedTolerancePolicy,
                CaseMatchEvidence = matchResult.CaseMatchEvidence,
                MatchArtifactSha256 = StatementDurabilityHashing.Hash(matchResult)
            };
        }
        var matches = Substitute.For<IStatementRunMatchArtifactStore>();
        matches.GetAsync(StatementRunId, Arg.Any<CancellationToken>()).Returns(matchResult);
        var recovery = Substitute.For<IStatementRunRecoveryRepository>();
        recovery.GetAsync(StatementRunId, Arg.Any<CancellationToken>()).Returns(_ => new StatementRunRecoveryCheckpoint(1, StatementRunId, StatementRunId, "request", "input",
                StatementRunRecoveryStage.Completed, currentRecoveryStatus?.Invoke() ?? recoveryStatus,
                new StatementRunStageArtifact(StatementDurabilityHashing.Hash(canonicalResult), canonicalResult.Rows.Count),
                new StatementRunStageArtifact(corruptCompletion ? new string('f', 64) : StatementDurabilityHashing.Hash(matchResult),
                    matchResult.MatchCount + matchResult.Breaks.Count), null, null, matchResult.MatchCount,
                null, null, null, ObservedAt, ObservedAt));
        var authority = new StatementReconciliationIntakeAuthority(
            accounts,
            tenancy,
            ledgerBooks,
            operations,
            statementRuns,
            reconciliation,
            queue,
            canonical,
            matches,
            recovery);
        var imports = new RecordingStatementImportService(importResult);
        var workflow = new StatementReconciliationReportWorkflowService(
            imports,
            new RetainingStatementEvidenceService(),
            statementRuns,
            dataRoot,
            NullLogger<StatementReconciliationReportWorkflowService>.Instance,
            queue,
            authority);
        return new IntakeHarness(
            dataRoot,
            workflow,
            imports,
            queue,
            operations,
            accounts,
            tenancy,
            ledgerBooks)
        {
            Authority = authority,
            Canonical = canonicalResult,
            Artifact = matchResult
        };
    }

    private static StatementReconciliationReportStartCommand Command()
        => new(
            new StatementImportCommitRequest(
                new StatementSourceDocument(
                    "northstar-june-2026.csv",
                    "account,currency,amount,bookAmount\nCUSTODY-7842,USD,125000,124500"u8
                        .ToArray()),
                ConnectorId: "csv",
                SourceKind: "custodian",
                SourceInstitution,
                FundAccountId.ToString("D"),
                ExternalAccountId,
                PeriodStart,
                PeriodEnd,
                ToleranceProfileId: "month-end-cash",
                ImportedBy: "statement-operations"),
            TenantId,
            CompanyId);

    private static AccountSummaryDto Account()
        => new(
            FundAccountId,
            AccountTypeDto.Custody,
            EntityId: null,
            FundId: FundProfileId,
            SleeveId: null,
            VehicleId: null,
            AccountCode: ExternalAccountId,
            DisplayName: "Northstar operating custody",
            BaseCurrency: "USD",
            Institution: SourceInstitution,
            IsActive: true,
            EffectiveFrom: ObservedAt.AddYears(-1),
            EffectiveTo: null,
            PortfolioId: null,
            LedgerReference: null,
            StrategyId: null,
            RunId: null);

    private static LedgerBookDto Book(Guid ledgerBookId)
        => new(
            ledgerBookId,
            FundProfileId.ToString("D"),
            FundProfileId,
            FundStructureNodeKindDto.Fund,
            "Primary reporting book",
            "USD",
            ObservedAt.AddYears(-1),
            ObservedAt.AddDays(-1),
            AccountingBasis: AccountingBasisKindDto.Primary);

    private static LedgerPeriodDto Period(
        Guid periodId,
        Guid ledgerBookId,
        LedgerPeriodStatusDto status)
        => new(
            periodId,
            ledgerBookId,
            FiscalYear: 2026,
            PeriodNo: 6,
            Label: "2026-06",
            StartDate: PeriodStart,
            EndDate: PeriodEnd,
            Status: status,
            OpenedAt: ObservedAt.AddMonths(-1),
            ClosedAt: status == LedgerPeriodStatusDto.Open ? null : ObservedAt,
            Version: 1);

    private static StatementImportCommitResultDto ImportResult()
        => new(
            StatementRunId,
            Duplicate: false,
            RecordCount: 1,
            KindSummaries: [new StatementKindSummaryDto("Cash", 1, [])],
            BreakCount: 1,
            CaseCount: 1,
            RetainedSourcePath: "reconciliation/statements/northstar-june-2026.csv",
            RetainedCanonicalPath: "reconciliation/statements/northstar-june-2026.canonical.json",
            Status: "Imported",
            NextAction: "Review the retained cash break.")
        {
            BreakIds = [SourceBreakId],
            CaseIds = ["statement-case-cash-june-2026"],
            ReconciliationCaseLinks =
            [
                new StatementImportReconciliationCaseLinkDto(
                    "statement-case-cash-june-2026",
                    SourceBreakId,
                    "/accounting/reconciliation/statements/cases/statement-case-cash-june-2026",
                    "June cash variance",
                    "Open",
                    "High",
                    "Custodian cash exceeds the book.",
                    "Review retained statement evidence.")
            ]
        };

    private static StatementRunWorkflowResult StatementRun()
    {
        var import = new CanonicalStatementImport(
            StatementRunId,
            SourceInstitution,
            PeriodEnd,
            ObservedAt,
            "reconciliation/statements/northstar-june-2026.csv",
            new string('a', 64),
            RawRowCount: 1,
            NormalizedRowCount: 1)
        {
            SourceInstitution = SourceInstitution,
            FundAccountId = FundAccountId.ToString("D"),
            ExternalAccountId = ExternalAccountId,
            StatementPeriodStart = PeriodStart,
            StatementPeriodEnd = PeriodEnd,
            OriginalFileName = "northstar-june-2026.csv",
            ImportedBy = "statement-operations",
            AccountingScope = new StatementAccountingScope(
                FundProfileId.ToString("D"),
                LedgerBookId,
                AccountingPeriodId,
                PeriodEnd)
        };
        var statementBreak = new ReconciliationBreakRecord(
            SourceBreakId,
            StatementRunId,
            StatementRunId,
            $"{StatementRunId}:1",
            "CASH_BALANCE_MISMATCH",
            "cash",
            Delta: 500m,
            Tolerance: 100m,
            ToleranceBreached: true,
            CreatedAtUtc: ObservedAt,
            Status: "Open");
        var statementCase = new ReconciliationCase(
            "statement-case-cash-june-2026",
            StatementRunId,
            "Open",
            "Custodian cash exceeds the retained book balance.",
            Confidence: 0.5m,
            Rationale: "Review the retained custodian statement.",
            CreatedAtUtc: ObservedAt,
            History: []);
        return new StatementRunWorkflowResult(import, [statementBreak], [statementCase]);
    }

    private static StatementBreakDto StatementBreak()
        => new(
            SourceBreakId,
            StatementBreakType.CashBalanceMismatch,
            StatementValidationSeverity.Error,
            MatchTier: null,
            StatementReference: $"{StatementRunId}:1",
            Description: "Custodian cash exceeds the retained book balance.",
            StatementAmount: 125_000m,
            BookAmount: 124_500m,
            Delta: 500m,
            Tolerance: 100m,
            Currency: "USD",
            CreatedAtUtc: ObservedAt,
            Status: "Open",
            InternalReference: StatementRunId,
            Owner: "fund-operations",
            EvidenceLink:
            $"/api/workstation/reconciliation/statement-reconciliation-report/{StatementRunId}#cash-row-1");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed record IntakeHarness(
        string DataRoot,
        StatementReconciliationReportWorkflowService Workflow,
        RecordingStatementImportService Imports,
        FileReconciliationBreakQueueRepository Queue,
        OperationsContinuityWorkflowService Operations,
        IAccountQueryService Accounts,
        IFundProfileTenancyRegistry Tenancy,
        ILedgerBookService LedgerBooks)
    {
        public IStatementReconciliationIntakeAuthority Authority { get; init; } = null!;
        public BrokerStatementImportResult Canonical { get; init; } = null!;
        public StatementRunMatchArtifact Artifact { get; init; } = null!;
    }

    private sealed class RecordingStatementImportService(StatementImportCommitResultDto result)
        : IStatementImportCommitService
    {
        public int CommitCount { get; private set; }
        public StatementImportCommitRequest? LastRequest { get; private set; }

        public Task<StatementImportCommitResultDto> CommitAsync(
            StatementImportCommitRequest request,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            CommitCount++;
            LastRequest = request;
            return Task.FromResult(result);
        }

        public Task<StatementImportValidationResult> ValidateAsync(
            StatementSourceDocument document,
            string? connectorId,
            CancellationToken ct = default)
            => Task.FromResult(new StatementImportValidationResult(true, 1, []));
    }

    private sealed class RetainingStatementEvidenceService : IStatementImportEvidenceRetainer
    {
        public Task<StatementImportCommitResultDto> RetainAsync(
            StatementImportCommitResultDto result,
            StatementImportEvidenceBridgeRequest request,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(result with
            {
                EvidenceVaultIdentity = new EvidenceVaultIdentityDto(
                    "statement-vault-june-2026",
                    "statement-run",
                    result.RunId,
                    "evidence/statement-vault-june-2026/manifest.json",
                    "/api/workstation/evidence/statement-vault-june-2026",
                    ObservedAt,
                    new string('b', 64),
                    SchemaVersion: 1,
                    StorageKind: "File")
            });
        }
    }
}
