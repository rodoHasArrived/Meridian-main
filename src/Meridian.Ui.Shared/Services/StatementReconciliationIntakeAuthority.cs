using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Strategies.Services;
using Meridian.Contracts.Reconciliation;

namespace Meridian.Ui.Shared.Services;

public sealed record StatementReconciliationIntakeScopeRequest(
    string TenantId,
    string CompanyId,
    string FundAccountId,
    string ExternalAccountId,
    string SourceInstitution,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    StatementAccountingScope? RequestedScope = null)
{
    /// <summary>
    /// Allows an already-retained workflow to revalidate its immutable account, tenant, company,
    /// book, and period binding after close. New intake and any pre-publication resume must leave
    /// this false.
    /// </summary>
    public bool AllowClosedPeriodForRetainedWorkflow { get; init; }
}

public sealed record StatementReconciliationIntakeReceipt(
    StatementAccountingScope AccountingScope,
    Guid OperationsWorkflowId,
    int PublishedCaseCount,
    IReadOnlyList<string> EvidenceReferences)
{
    public StatementCloseHandoffDto? CloseHandoff { get; init; }
}

/// <summary>
/// Resolves accounting scope and publishes retained statement intake to governed reconciliation workflows.
/// </summary>
public interface IStatementReconciliationIntakeAuthority
{
    /// <summary>
    /// Steps from <paramref name="current"/> through adjacent ledger periods of the same book to the
    /// first open one. Stops at a gap, or where more than one period starts on the next day, open or
    /// closed. The caller must already hold an authorized scope.
    /// </summary>
    Task<StatementPeriodSearch> FindNextOpenPeriodAsync(StatementAccountingScope current, CancellationToken ct = default)
        => Task.FromResult(new StatementPeriodSearch(null, []));

    Task<StatementAccountingScope> ResolveAccountingScopeAsync(
        StatementReconciliationIntakeScopeRequest request,
        CancellationToken ct = default);

    Task<StatementReconciliationIntakeReceipt> PublishAsync(
        string statementWorkflowId,
        StatementImportCommitResultDto import,
        StatementAccountingScope accountingScope,
        string tenantId,
        string companyId,
        string actor,
        string sourceInstitution,
        IReadOnlyList<string> evidenceReferences,
        CancellationToken ct = default);
}

/// <summary>
/// Carries a coded failure from statement reconciliation intake authorization or publication.
/// </summary>
public sealed class StatementReconciliationIntakeAuthorityException(
    string code,
    string message,
    Exception? innerException = null) : InvalidOperationException(message, innerException)
{
    public string Code { get; } = code;
}

/// <summary>
/// Connects retained statement intake to the existing Operations Continuity and governed casework
/// authorities. It creates no parallel lifecycle: posting, close, report certification, approval,
/// release, distribution, and receipt retention remain owned by their existing services.
/// </summary>
public sealed partial class StatementReconciliationIntakeAuthority : IStatementReconciliationIntakeAuthority
{
    /// <summary>The refusal code for a ledger period that is no longer open.</summary>
    public const string AccountingPeriodClosedCode = "STATEMENT_ACCOUNTING_PERIOD_CLOSED";

    /// <summary>
    /// Adapts intake scope resolution for source coverage. A refused binding resolves to
    /// <see langword="null"/> so coverage reports the source as unbound instead of failing.
    /// </summary>
    public static CoverageSourceScopeAuthorization CoverageSourceAuthorization(IStatementReconciliationIntakeAuthority intake)
    {
        ArgumentNullException.ThrowIfNull(intake);
        return async (period, source, retainedWorkflow, ct) =>
        {
            try
            {
                return await intake.ResolveAccountingScopeAsync(new(period.TenantId, period.CompanyId,
                    source.AccountId.ToString("D"), source.ExternalAccountId, source.Institution, period.PeriodStart,
                    period.Scope.AsOfDate, period.Scope)
                { AllowClosedPeriodForRetainedWorkflow = retainedWorkflow }, ct).ConfigureAwait(false);
            }
            catch (StatementReconciliationIntakeAuthorityException)
            {
                return null;
            }
        };
    }

    private readonly IStatementRunRecoveryRepository? _runRecovery;
    private readonly IAccountQueryService? _accounts;
    private readonly IFundProfileTenancyRegistry? _tenancy;
    private readonly ILedgerBookService? _ledgerBooks;
    private readonly IOperationsContinuityWorkflowService? _operations;
    private readonly IStatementRunWorkflowService? _statementRuns;
    private readonly IReconciliationApiService? _reconciliation;
    private readonly IReconciliationBreakQueueRepository? _breakQueue;
    private readonly Meridian.DataIntegration.Reconciliation.ICanonicalStatementStore? _canonicalStatements;
    private readonly Meridian.DataIntegration.Reconciliation.IStatementRunMatchArtifactStore? _matchArtifacts;

    public StatementReconciliationIntakeAuthority(
        IAccountQueryService? accounts,
        IFundProfileTenancyRegistry? tenancy,
        ILedgerBookService? ledgerBooks,
        IOperationsContinuityWorkflowService? operations,
        IStatementRunWorkflowService? statementRuns,
        IReconciliationApiService? reconciliation,
        IReconciliationBreakQueueRepository? breakQueue,
        Meridian.DataIntegration.Reconciliation.ICanonicalStatementStore? canonicalStatements = null,
        Meridian.DataIntegration.Reconciliation.IStatementRunMatchArtifactStore? matchArtifacts = null,
        IStatementRunRecoveryRepository? runRecovery = null)
    {
        _runRecovery = runRecovery;
        _accounts = accounts;
        _tenancy = tenancy;
        _ledgerBooks = ledgerBooks;
        _operations = operations;
        _statementRuns = statementRuns;
        _reconciliation = reconciliation;
        _breakQueue = breakQueue;
        _canonicalStatements = canonicalStatements;
        _matchArtifacts = matchArtifacts;
    }

    public async Task<StatementPeriodSearch> FindNextOpenPeriodAsync(StatementAccountingScope current, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        EnsureConfigured();
        var periods = (await _ledgerBooks!.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: current.LedgerBookId), ct).ConfigureAwait(false))
            .DistinctBy(static period => period.PeriodId)
            .ToLookup(static period => period.StartDate);
        var closed = new List<DateOnly>();
        for (var end = current.AsOfDate; end < DateOnly.MaxValue; end = closed[^1])
        {
            var starting = periods[end.AddDays(1)].ToArray();
            // A closed period still counts: a quarter that starts with a closed month is not the month's successor.
            if (starting.Length > 1)
                return new(null, closed, end.AddDays(1));
            if (starting.Length == 0 || starting[0].EndDate < starting[0].StartDate)
                break;
            var next = starting[0];
            if (next.Status == LedgerPeriodStatusDto.Open)
                return new(new(next.StartDate, current with { AccountingPeriodId = next.PeriodId, AsOfDate = next.EndDate }), closed);
            closed.Add(next.EndDate);
        }

        return new(null, closed);
    }

    public async Task<StatementAccountingScope> ResolveAccountingScopeAsync(
        StatementReconciliationIntakeScopeRequest request,
        CancellationToken ct = default)
        => (await ResolveSubjectAsync(request, ct).ConfigureAwait(false)).Scope;

    private async Task<(StatementAccountingScope Scope, Guid? EntityId)> ResolveSubjectAsync(
        StatementReconciliationIntakeScopeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureConfigured();
        var tenantId = Require(request.TenantId, "STATEMENT_TENANT_REQUIRED");
        var companyId = Require(request.CompanyId, "STATEMENT_COMPANY_REQUIRED");
        if (!Guid.TryParse(request.FundAccountId, out var fundAccountId)
            || fundAccountId == Guid.Empty)
        {
            throw Failure(
                "STATEMENT_FUND_ACCOUNT_REQUIRED",
                "Statement-to-close intake requires a canonical fund-account id.");
        }

        var account = await _accounts!.GetAccountAsync(fundAccountId, ct).ConfigureAwait(false);
        if (account is null
            || account.AccountId != fundAccountId
            || !account.IsActive
            || !account.FundId.HasValue
            || account.FundId.Value == Guid.Empty
            || !SourceMatchesAccount(request, account))
        {
            throw Failure(
                "STATEMENT_ACCOUNT_NOT_AUTHORIZED",
                "The statement source is not bound to an active account and fund.");
        }

        var fundProfileId = account.FundId.Value.ToString("D");
        var owner = await _tenancy!.ResolveAsync(fundProfileId, ct).ConfigureAwait(false);
        if (owner is null
            || !owner.IsHeldBy(tenantId)
            || string.IsNullOrWhiteSpace(owner.CompanyId)
            || !string.Equals(owner.CompanyId.Trim(), companyId, StringComparison.OrdinalIgnoreCase))
        {
            throw Failure(
                "STATEMENT_FUND_NOT_AUTHORIZED",
                "The statement fund is not owned by the authenticated tenant and company.");
        }

        var requested = request.RequestedScope;
        if (requested is not null
            && !string.Equals(
                requested.FundProfileId?.Trim(),
                fundProfileId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw Failure(
                "STATEMENT_FUND_SCOPE_MISMATCH",
                "The requested reporting fund profile does not own the statement account.");
        }

        var books = await _ledgerBooks!
            .ListBooksAsync(
                new LedgerBookQuery(
                    FundProfileId: fundProfileId,
                    AccountingBasis: AccountingBasisKindDto.Primary),
                ct)
            .ConfigureAwait(false);
        var matchingBooks = books
            .Where(book => requested is null || book.LedgerBookId == requested.LedgerBookId)
            .DistinctBy(static book => book.LedgerBookId)
            .ToArray();
        if (matchingBooks.Length != 1)
        {
            throw Failure(
                matchingBooks.Length == 0
                    ? "STATEMENT_LEDGER_BOOK_REQUIRED"
                    : "STATEMENT_LEDGER_BOOK_AMBIGUOUS",
                matchingBooks.Length == 0
                    ? "No primary ledger book matches the statement fund and requested scope."
                    : "More than one primary ledger book matches the statement fund; select an exact book.");
        }

        var book = matchingBooks[0];
        var periods = await _ledgerBooks
            .ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: book.LedgerBookId), ct)
            .ConfigureAwait(false);
        var matchingPeriods = periods
            .Where(period =>
                period.StartDate == request.PeriodStart
                && period.EndDate == request.PeriodEnd
                && (requested is null || period.PeriodId == requested.AccountingPeriodId))
            .DistinctBy(static period => period.PeriodId)
            .ToArray();
        if (matchingPeriods.Length != 1)
        {
            throw Failure(
                matchingPeriods.Length == 0
                    ? "STATEMENT_ACCOUNTING_PERIOD_REQUIRED"
                    : "STATEMENT_ACCOUNTING_PERIOD_AMBIGUOUS",
                matchingPeriods.Length == 0
                    ? "No ledger period exactly matches the retained statement period."
                    : "More than one ledger period matches the retained statement period.");
        }

        var period = matchingPeriods[0];
        if (period.Status != LedgerPeriodStatusDto.Open
            && !request.AllowClosedPeriodForRetainedWorkflow)
        {
            throw Failure(
                AccountingPeriodClosedCode,
                $"Ledger period '{period.PeriodId:D}' is {period.Status} and cannot accept a new statement intake. Reopen it through governed accounting close controls before importing replacement evidence.");
        }

        if (requested is not null && requested.AsOfDate != period.EndDate)
        {
            throw Failure(
                "STATEMENT_AS_OF_SCOPE_MISMATCH",
                "The requested statement as-of date does not match the exact ledger-period end.");
        }

        // Legacy reconciliation can proceed without entity membership. Only offer a close
        // handoff for the same active subject that the command center can independently prove.
        var now = DateTimeOffset.UtcNow;
        var eligible = account.EffectiveFrom <= now && (account.EffectiveTo is null || account.EffectiveTo > now)
            && book.FundProfileId == fundProfileId && CloseReadinessSubjectSource.BelongsToBook(book, account);
        return (new StatementAccountingScope(fundProfileId, book.LedgerBookId, period.PeriodId, period.EndDate),
            eligible ? account.EntityId : null);
    }

    public async Task<StatementReconciliationIntakeReceipt> PublishAsync(
        string statementWorkflowId,
        StatementImportCommitResultDto import,
        StatementAccountingScope accountingScope,
        string tenantId,
        string companyId,
        string actor,
        string sourceInstitution,
        IReadOnlyList<string> evidenceReferences,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statementWorkflowId);
        ArgumentNullException.ThrowIfNull(import);
        ArgumentNullException.ThrowIfNull(accountingScope);
        EnsureConfigured();
        var normalizedActor = Require(actor, "STATEMENT_ACTOR_REQUIRED");
        var queueScope = new ReconciliationBreakQueueScope(tenantId, companyId);
        var statementRun = await _statementRuns!.GetAsync(import.RunId, ct).ConfigureAwait(false);
        if (statementRun is null
            || !Guid.TryParse(statementRun.Import.FundAccountId, out var fundAccountId)
            || fundAccountId == Guid.Empty)
        {
            throw Failure(
                "STATEMENT_RUN_SCOPE_NOT_FOUND",
                $"Statement run '{import.RunId}' does not expose its canonical fund-account scope.");
        }

        var (authorizedScope, entityId) = await ResolveSubjectAsync(
                new StatementReconciliationIntakeScopeRequest(
                    tenantId,
                    companyId,
                    statementRun.Import.FundAccountId,
                    statementRun.Import.ExternalAccountId,
                    sourceInstitution,
                    statementRun.Import.StatementPeriodStart,
                    statementRun.Import.StatementPeriodEnd,
                    accountingScope),
                ct)
            .ConfigureAwait(false);
        if (!AccountingScopesEqual(authorizedScope, accountingScope))
        {
            throw Failure(
                "STATEMENT_ACCOUNTING_SCOPE_CHANGED",
                "The statement accounting scope changed before Operations and casework publication.");
        }

        var evidence = BuildEvidence(
            statementWorkflowId,
            import.RunId,
            evidenceReferences,
            sourceInstitution);
        var operationsWorkflow = await EnsureOperationsWorkflowAsync(
                fundAccountId,
                accountingScope,
                normalizedActor,
                sourceInstitution,
                statementWorkflowId,
                evidence,
                ct)
            .ConfigureAwait(false);

        if (operationsWorkflow.FundAccountId != fundAccountId || operationsWorkflow.WorkflowId == Guid.Empty
            || operationsWorkflow.LedgerBookId != accountingScope.LedgerBookId
            || !Guid.TryParse(operationsWorkflow.PeriodId, out var workflowPeriod)
            || workflowPeriod != accountingScope.AccountingPeriodId)
        {
            throw Failure("OPERATIONS_WORKFLOW_SCOPE_MISMATCH",
                "The retained Operations workflow does not match this statement account, book and period.");
        }

        var sourceBreaks = (await _reconciliation!
                .ListOpenStatementBreaksAsync(queueScope, ct)
                .ConfigureAwait(false))
            .Where(item => IsForImport(item, import.RunId))
            .ToArray();
        foreach (var sourceBreak in sourceBreaks)
        {
            var item = ReconciliationBreakQueueProjection.ProjectStatement(
                sourceBreak,
                accountingScope,
                statementRun.Import.FundAccountId,
                queueScope);
            if (sourceBreak.BreakId is { } sourceBreakId
                && statementRun.ExecutedTolerancePolicy is { } policy
                && statementRun.MatchArtifactSha256 is { } artifactHash
                && statementRun.CaseMatchEvidence?.GetValueOrDefault(sourceBreakId) is { } match)
                item = item with { StatementEvidence = new(statementRun.Import.ImportId, artifactHash, policy, match) };
            var legacyId = ReconciliationBreakQueueProjection.LegacyStatementCaseId(item, queueScope, accountingScope);
            if (legacyId is not null)
                await _breakQueue!.CreateOrMigrateAsync(item, legacyId, ct).ConfigureAwait(false);
            else
                await _breakQueue!.CreateIfMissingAsync(queueScope, item, ct).ConfigureAwait(false);
        }

        if (sourceBreaks.Length < Math.Max(import.BreakCount, import.CaseCount))
        {
            throw Failure(
                "STATEMENT_CASEWORK_PUBLICATION_INCOMPLETE",
                $"Published {sourceBreaks.Length} of {Math.Max(import.BreakCount, import.CaseCount)} retained statement casework obligations.");
        }

        var retainedItems = (await _breakQueue!.GetAllAsync(queueScope, ct: ct).ConfigureAwait(false))
            .Where(item =>
                string.Equals(item.SourceType, "statement", StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.SourceImportId, import.RunId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (retainedItems.Length < sourceBreaks.Length
            || retainedItems.Any(item =>
                !string.Equals(
                    item.FundProfileId,
                    accountingScope.FundProfileId,
                    StringComparison.OrdinalIgnoreCase)
                || item.LedgerBookId != accountingScope.LedgerBookId
                || !string.Equals(
                    item.AccountingPeriodId,
                    accountingScope.AccountingPeriodId.ToString("D"),
                    StringComparison.OrdinalIgnoreCase)
                || item.AsOfDate != accountingScope.AsOfDate))
        {
            throw Failure(
                "STATEMENT_CASEWORK_SCOPE_NOT_RETAINED",
                "The canonical reconciliation queue did not retain the exact statement accounting scope.");
        }

        // An obsolete bank comparison can retain its cases but cannot clear earlier cases.
        if ((import.StatementPublication is null && statementRun.BankEvidenceDigest is null) ||
            (statementRun.BankActivityCurrent == true && statementRun.BankStatementReceiptId is { } receipt &&
             receipt == import.StatementPublication?.ReceiptId))
            await ObservePublishedRunAsync(import, statementRun.Import, accountingScope,
                    queueScope, sourceInstitution, retainedItems, ct)
                .ConfigureAwait(false);

        return new StatementReconciliationIntakeReceipt(
            accountingScope,
            operationsWorkflow.WorkflowId,
            retainedItems.Length,
            evidence.Select(static item => item.EvidenceId).ToArray())
        {
            CloseHandoff = entityId is { } entity && entity != Guid.Empty
                ? new(fundAccountId, entity, operationsWorkflow.Version)
                : null
        };
    }

    private async Task<OperationsContinuityWorkflowDto> EnsureOperationsWorkflowAsync(
        Guid fundAccountId,
        StatementAccountingScope scope,
        string actor,
        string sourceInstitution,
        string correlationId,
        IReadOnlyList<OperationsEvidenceLinkDto> evidence,
        CancellationToken ct)
    {
        var periodId = scope.AccountingPeriodId.ToString("D");
        var candidates = await _operations!
            .ListAsync(fundAccountId, periodId, status: null, ct: ct, ledgerBookId: scope.LedgerBookId)
            .ConfigureAwait(false);
        if (candidates.Count > 1)
        {
            throw Failure(
                "OPERATIONS_WORKFLOW_AMBIGUOUS",
                "More than one Operations Continuity workflow matches the exact statement close scope.");
        }

        OperationsContinuityWorkflowDto workflow;
        if (candidates.Count == 0)
        {
            var started = await _operations
                .StartWorkflowAsync(
                    new OperationsStartWorkflowRequestDto(
                        fundAccountId,
                        periodId,
                        SecurityMasterSnapshotId: null,
                        BrokerSource: sourceInstitution,
                        Actor: actor,
                        Rationale: "Retain the authoritative statement intake for governed reconciliation and close.",
                        CorrelationId: correlationId,
                        EvidenceLinks: evidence,
                        LedgerBookId: scope.LedgerBookId),
                    ct)
                .ConfigureAwait(false);
            if (!started.Success || started.Workflow is null)
            {
                candidates = await _operations
                    .ListAsync(
                        fundAccountId,
                        periodId,
                        status: null,
                        ct: ct,
                        ledgerBookId: scope.LedgerBookId)
                    .ConfigureAwait(false);
                if (candidates.Count != 1)
                {
                    throw Failure(
                        started.ErrorCode ?? "OPERATIONS_WORKFLOW_START_FAILED",
                        started.ErrorMessage
                        ?? "Operations Continuity did not retain the exact statement workflow.");
                }

                workflow = await _operations
                    .GetAsync(candidates[0].WorkflowId, ct)
                    .ConfigureAwait(false)
                    ?? throw Failure(
                        "OPERATIONS_WORKFLOW_NOT_FOUND",
                        "The concurrently created Operations Continuity workflow could not be read back.");
            }
            else
            {
                workflow = started.Workflow;
            }
        }
        else
        {
            workflow = await _operations
                .GetAsync(candidates[0].WorkflowId, ct)
                .ConfigureAwait(false)
                ?? throw Failure(
                    "OPERATIONS_WORKFLOW_NOT_FOUND",
                    "The matching Operations Continuity workflow could not be read.");
        }

        if (workflow.Status == OperationsWorkflowStatusDto.Closed)
        {
            throw Failure(
                "OPERATIONS_WORKFLOW_CLOSED",
                "The exact Operations Continuity workflow is already closed and cannot accept a new statement.");
        }

        var timeline = await _operations.GetTimelineAsync(workflow.WorkflowId, ct).ConfigureAwait(false);
        var evidenceAlreadyRetained = timeline
            .SelectMany(static entry => entry.References)
            .Any(reference =>
                string.Equals(
                    reference.EvidenceId,
                    evidence[0].EvidenceId,
                    StringComparison.Ordinal));
        if (evidenceAlreadyRetained
            && workflow.BrokerIntakeState != OperationsBrokerIntakeStateDto.Pending)
        {
            return workflow;
        }

        OperationsTransitionResultDto retained;
        if (workflow.BrokerIntakeState == OperationsBrokerIntakeStateDto.Pending)
        {
            retained = await _operations
                .ImportBrokerDataAsync(
                    workflow.WorkflowId,
                    new OperationsTransitionRequestDto(
                        workflow.Version,
                        actor,
                        "Retained source statement and Evidence Vault lineage.",
                        correlationId,
                        evidence),
                    ct)
                .ConfigureAwait(false);
        }
        else
        {
            retained = await _operations
                .RefreshGatePostureAsync(
                    workflow.WorkflowId,
                    new OperationsGatePostureRequestDto(
                        workflow.Version,
                        actor,
                        "Attach retained statement intake evidence without advancing human close gates.",
                        correlationId,
                        EvidenceLinks: evidence),
                    ct)
                .ConfigureAwait(false);
        }

        return retained.Success && retained.Workflow is not null
            ? retained.Workflow
            : throw Failure(
                retained.ErrorCode ?? "OPERATIONS_STATEMENT_HANDOFF_FAILED",
                retained.ErrorMessage
                ?? "Operations Continuity did not retain the statement intake evidence.");
    }

    private static IReadOnlyList<OperationsEvidenceLinkDto> BuildEvidence(
        string workflowId,
        string statementRunId,
        IReadOnlyList<string> references,
        string sourceInstitution)
    {
        var capturedAt = DateTimeOffset.UtcNow;
        var evidence = new List<OperationsEvidenceLinkDto>
        {
            new(
                $"statement-intake:{statementRunId}",
                $"Retained {sourceInstitution} statement",
                $"/api/workstation/reconciliation/statement-reconciliation-report/{Uri.EscapeDataString(workflowId)}",
                "statement-reconciliation-report",
                capturedAt)
        };
        evidence.AddRange((references ?? [])
            .Where(static reference => !string.IsNullOrWhiteSpace(reference))
            .Select((reference, index) => new OperationsEvidenceLinkDto(
                $"statement-intake-reference:{statementRunId}:{index + 1}",
                "Statement intake evidence",
                reference.Trim(),
                "statement-evidence-vault",
                capturedAt)));
        return evidence;
    }

    private static bool IsForImport(StatementBreakDto item, string importId)
        => string.Equals(item.InternalReference, importId, StringComparison.OrdinalIgnoreCase)
           || (!string.IsNullOrWhiteSpace(item.StatementReference)
               && item.StatementReference.StartsWith(
                   $"{importId}:",
                   StringComparison.OrdinalIgnoreCase));

    internal static bool SourceMatchesAccount(
        StatementReconciliationIntakeScopeRequest request,
        AccountSummaryDto account)
    {
        var externalAccountMatches = new[]
        {
            account.AccountCode,
            account.CustodianDetails?.SubAccountNumber,
            account.BankDetails?.AccountNumber,
            account.BankDetails?.Iban
        }.Any(candidate =>
            string.Equals(
                candidate?.Trim(),
                request.ExternalAccountId?.Trim(),
                StringComparison.OrdinalIgnoreCase));
        var institutionMatches = new[]
        {
            account.Institution,
            account.BankDetails?.BankName
        }.Any(candidate =>
            string.Equals(
                candidate?.Trim(),
                request.SourceInstitution?.Trim(),
                StringComparison.OrdinalIgnoreCase));
        return externalAccountMatches && institutionMatches;
    }

    private static string Require(string? value, string code)
        => !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw Failure(code, "Required statement authority scope is missing.");

    private void EnsureConfigured()
    {
        if (_accounts is null
            || _tenancy is null
            || _ledgerBooks is null
            || _operations is null
            || _statementRuns is null
            || _reconciliation is null
            || _breakQueue is null)
        {
            throw Failure(
                "STATEMENT_INTAKE_AUTHORITY_UNAVAILABLE",
                "Statement-to-close intake requires account ownership, fund tenancy, ledger books, Operations Continuity, statement runs, reconciliation, and the canonical casework queue.");
        }
    }

    private static StatementReconciliationIntakeAuthorityException Failure(
        string code,
        string message,
        Exception? innerException = null)
        => new(code, message, innerException);

    private static bool AccountingScopesEqual(
        StatementAccountingScope left,
        StatementAccountingScope right) =>
        string.Equals(left.FundProfileId, right.FundProfileId, StringComparison.OrdinalIgnoreCase)
        && left.LedgerBookId == right.LedgerBookId
        && left.AccountingPeriodId == right.AccountingPeriodId
        && left.AsOfDate == right.AsOfDate;
}
