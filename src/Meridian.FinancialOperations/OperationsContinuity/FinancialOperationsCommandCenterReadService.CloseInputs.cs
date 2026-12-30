using Meridian.Contracts.Workstation;
using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.OperationsContinuity;

public sealed partial class FinancialOperationsCommandCenterReadService
{
    private async Task<CloseInputs> LoadCloseInputsAsync(CloseReadinessScopeDto scope,
        string? tenantId, string? companyId, CancellationToken ct)
    {
        var evaluatedAt = DateTimeOffset.UtcNow;
        var projection = new CloseReadinessProjection(scope, evaluatedAt);
        // Resolved lazily so composing the read service never builds onboarding storage. Hosts without
        // onboarding (the WPF desktop) have no guard and report no shadow contributor.
        var bookOfRecordGuard = ResolveBookOfRecordGuard();
        string[] Pending(params string[] ids) => bookOfRecordGuard is null ? ids : [.. ids, ShadowAgreementContributor];
        if (!projection.HasCompleteScope)
        {
            foreach (var id in Pending("book-scope", "subject-scope", "workflow", "calendar", "close-plan", "private-capital"))
                projection.Contribute(id, "Controller", "ScopeRequired", null, []);
            return new(null, null, null, projection);
        }

        var book = await ReadAsync(() => _ledgerBookService?.GetBookAsync(scope.LedgerBookId!.Value, ct), ct);
        var bound = book is not null && book.LedgerBookId == scope.LedgerBookId
            && string.Equals(book.FundProfileId, scope.FundProfileId, StringComparison.Ordinal);
        projection.Contribute("book-scope", "Accounting", bound ? "Ready" : "ScopeMismatch", evaluatedAt,
            [scope.LedgerBookId!.Value.ToString()], "The selected book must belong to the selected fund profile.");
        if (!bound)
        {
            foreach (var id in Pending("subject-scope", "workflow", "calendar", "close-plan", "private-capital"))
                projection.Contribute(id, "Controller", "Unavailable", null, [], "Resolve the book/fund scope before loading close evidence.");
            return new(null, null, null, projection);
        }

        var population = await ReadControlPopulationAsync(scope, book!, tenantId, companyId, ct).ConfigureAwait(false);
        var coverage = population.Coverage;
        if (population.Membership is { } membership)
            projection.RecordFinancialCheck("book-membership", "Accounting", membership);
        var unresolved = coverage?.Rows.SelectMany(row => row.Exceptions.Where(e => e.Disposition == null)
            .Select(e => $"{row.Expectation.Source.AccountId:D} {row.Expectation.Source.Dataset} {e.Kind} {e.Start:yyyy-MM-dd}–{e.End:yyyy-MM-dd}")).ToArray();
        var coverageStatus = coverage switch
        {
            { Complete: true } => "Ready",
            { CanClose: true } => "AcceptedExceptions",
            _ => "Incomplete"
        };
        projection.Contribute("source-coverage", "Reconciliation", coverageStatus,
            evaluatedAt, coverage?.References ?? [], coverage?.AccountDeclared != true
                ? $"Expected source coverage is required for account {scope.FundAccountId:D} in period {scope.PeriodId}."
                : string.Join(", ", unresolved!));

        var subject = await ReadAsync(() => _closeSubjectSource?.GetSubjectAsync(scope, ct), ct);
        var subjectBound = subject is { Status: "Ready" } && subject.Scope == scope
            && !string.IsNullOrWhiteSpace(subject.EvidenceVersion);
        projection.Contribute("subject-scope", "Accounting", subject is null ? "Unavailable"
            : subjectBound ? "Ready" : "ScopeMismatch", subject?.EvaluatedAtUtc, subject?.RecordIds ?? [],
            "The account and entity must belong to the selected ledger book's retained ownership scope.");
        if (!subjectBound)
        {
            foreach (var id in Pending("workflow", "calendar", "close-plan", "private-capital"))
                projection.Contribute(id, "Controller", "Unavailable", null, [], "Resolve subject ownership before loading close evidence.");
            return new(null, null, null, projection);
        }

        var financialEvidence = await ReadFinancialChecksAsync(population, tenantId, companyId, ct).ConfigureAwait(false);
        var (workflow, calendar, plan, planBound, planReady, cockpit) =
            await ReadWorkflowEvidenceAsync(scope, tenantId, companyId, projection, evaluatedAt, ct).ConfigureAwait(false);

        if (bookOfRecordGuard is not null)
            await ContributeShadowAgreementAsync(projection, bookOfRecordGuard, scope.LedgerBookId!.Value,
                tenantId, companyId, ct).ConfigureAwait(false);

        if (_confirmationCloseGate is not null && scope.LedgerBookId is not null)
            await ContributeConfirmationClosePolicyAsync(projection, _confirmationCloseGate, scope, tenantId, companyId, ct)
                .ConfigureAwait(false);

        // The workflow can change while its contributors are being read. Never combine an older
        // plan/calendar with a later approval or reopening into a ready result.
        if (workflow is not null)
        {
            var currentPlan = await ReadAsync(() => _closeManagementService?
                .GetPeriodPlanScopedAsync(workflow.WorkflowId, tenantId, companyId, ct), ct);
            if (planBound && (currentPlan is null || currentPlan.WorkflowId != plan!.WorkflowId
                || currentPlan.FundAccountId != plan.FundAccountId || currentPlan.LedgerBookId != plan.LedgerBookId
                || currentPlan.PeriodId != plan.PeriodId || currentPlan.WorkflowVersion != plan.WorkflowVersion
                || currentPlan.EvidenceVersion != plan.EvidenceVersion || IsClosePlanReady(currentPlan) != planReady))
            {
                projection.Contribute("close-plan-snapshot", "Controller", "Stale", null,
                    [plan!.ClosePlanId], "Close evidence changed during evaluation. Refresh the selected close scope.");
            }
            var currentSubject = await ReadAsync(() => _closeSubjectSource?.GetSubjectAsync(scope, ct), ct);
            if (currentSubject is null || currentSubject.Status != "Ready" || currentSubject.Scope != scope
                || currentSubject.EvidenceVersion != subject!.EvidenceVersion)
            {
                projection.Contribute("subject-snapshot", "Accounting", "Stale", null,
                    subject!.RecordIds, "Account or book ownership changed during evaluation. Refresh the selected close scope.");
            }
            var current = await ReadAsync(() => _workflowService.GetAsync(workflow.WorkflowId, ct), ct);
            if (current is null || current.WorkflowId != workflow.WorkflowId || current.Version != workflow.Version
                || current.LedgerBookId != scope.LedgerBookId || current.FundAccountId != scope.FundAccountId
                || current.PeriodId != scope.PeriodId)
            {
                projection.Contribute("workflow-snapshot", "Operations", "Stale", null,
                    [workflow.WorkflowId.ToString()], "The close workflow changed during evaluation. Refresh the selected close scope.");
            }
        }
        // Re-read after the other authorities. A new requirement that appeared mid-read is also stale.
        if (_financialChecks.Length > 0 || coverage?.CanClose == true || population.Membership is not null)
        {
            var refreshed = await ReadControlPopulationAsync(scope, book!, tenantId, companyId, ct).ConfigureAwait(false);
            if (refreshed.Scope != population.Scope || refreshed.Coverage?.Id != coverage?.Id)
                projection.Contribute("source-coverage-snapshot", "Reconciliation", "Stale", null,
                    coverage?.References ?? [], "Source coverage changed during close review. Refresh the selected scope.");
            if (refreshed.Membership?.Status != population.Membership?.Status ||
                !(refreshed.Membership?.RecordIds ?? []).SequenceEqual(population.Membership?.RecordIds ?? [], StringComparer.Ordinal))
                projection.Contribute("book-membership-snapshot", "Accounting", "Stale", null,
                    population.Membership?.RecordIds ?? [], "The shared book membership changed. Refresh the selected scope.");
            var current = await ReadFinancialChecksAsync(refreshed, tenantId, companyId, ct).ConfigureAwait(false);
            foreach (var control in _financialChecks)
                ContributeVerifiedCheck(projection, control, financialEvidence[control], current[control]);
        }
        return new(workflow, calendar, cockpit, projection);
    }

    private async Task<(OperationsContinuityWorkflowDto? Workflow, OperationsCloseCalendarDto? Calendar,
        ClosePeriodPlanDto? Plan, bool PlanBound, bool PlanReady, PrivateCapitalCloseCockpitDto? Cockpit)>
        ReadWorkflowEvidenceAsync(CloseReadinessScopeDto scope, string? tenantId, string? companyId,
            CloseReadinessProjection projection, DateTimeOffset evaluatedAt, CancellationToken ct)
    {
        var summaries = await ReadAsync(() => _workflowService.ListAsync(scope.FundAccountId,
            scope.PeriodId, status: null, ct, ledgerBookId: scope.LedgerBookId), ct);
        var workflows = new List<OperationsContinuityWorkflowDto>();
        var workflowFailure = summaries is null;
        foreach (var summary in summaries is { Count: 1 } ? summaries : [])
        {
            var item = await ReadAsync(() => _workflowService.GetAsync(summary.WorkflowId, ct), ct);
            if (item is null || item.WorkflowId != summary.WorkflowId || item.Version != summary.Version
                || item.FundAccountId != scope.FundAccountId || item.LedgerBookId != scope.LedgerBookId
                || !string.Equals(item.PeriodId, scope.PeriodId, StringComparison.Ordinal))
            {
                workflowFailure = true;
                continue;
            }
            workflows.Add(item);
        }

        // Two workflows for the same declared subject require an explicit resolution, never a newest-row guess.
        var workflow = !workflowFailure && workflows.Count == 1 ? workflows[0] : null;
        projection.Contribute("workflow", "Operations", workflow is null ? "Incomplete"
            : workflow.CloseReadiness?.IsReadyToClose == true ? "Ready" : "Blocked",
            evaluatedAt, workflows.Select(w => w.WorkflowId.ToString()).ToArray(),
            workflow is null ? "Exactly one matching book/account/period workflow must be available."
                : "Resolve the workflow's close requirements.");

        var calendar = await ReadAsync(() => _closeCalendarService?.GetCalendarAsync(scope.FundAccountId, scope.PeriodId, ct), ct);
        var calendarRows = calendar?.Items.Where(i => i.FundAccountId == scope.FundAccountId
            && i.PeriodId == scope.PeriodId && workflows.Any(w => w.WorkflowId == i.WorkflowId && w.Version == i.Version)).ToArray();
        // Calendar transport has no book dimension; bind every record through the checked workflow identity.
        // Its completed approval total counts workflow reviewers, while its required total counts
        // task approvals. The close-plan contributor validates retained sign-offs for each task.
        var calendarBound = calendar is not null && workflow is not null && calendarRows?.Length == 1;
        projection.Contribute("calendar", "Close calendar", !calendarBound ? "Incomplete"
            : calendarRows!.All(i => i.IsReadyToClose && i.BlockerCount == 0 && i.OpenChecklistCount == 0) ? "Ready" : "Blocked",
            calendar?.GeneratedAtUtc, calendarRows?.Select(i => i.WorkflowId.ToString()).ToArray() ?? [],
            "A current calendar evaluation of the selected workflow must clear its checklist, blockers, and approvals.");
        calendar = calendarBound ? calendar! with { Items = calendarRows! } : null;

        var plan = workflow is null ? null : await ReadAsync(() => _closeManagementService?
            .GetPeriodPlanScopedAsync(workflow.WorkflowId, tenantId, companyId, ct), ct);
        // FundProfileId on legacy close plans historically contains an account id. Bind the
        // explicit subject stamps instead; book-scope and subject-scope prove the fund/entity.
        var planBound = plan is not null && plan.WorkflowId == workflow!.WorkflowId
            && plan.FundAccountId == scope.FundAccountId && !string.IsNullOrWhiteSpace(plan.EvidenceVersion)
            && plan.LedgerBookId == scope.LedgerBookId && plan.PeriodId == scope.PeriodId
            && plan.WorkflowVersion == workflow!.Version;
        var planReady = planBound && IsClosePlanReady(plan!);
        projection.Contribute("close-plan", "Controller", !planBound ? "Incomplete" : planReady ? "Ready" : "Blocked",
            plan?.EvaluatedAtUtc, plan is null ? [] : [plan.ClosePlanId],
            "The version-matched close plan must clear validation, task sign-offs, and late-adjustment review.");

        var cockpit = await ReadAsync(() => _privateCapitalCloseCockpitService?.GetCockpitAsync(
            scope.FundProfileId, scope.LedgerBookId, scope.FundAccountId, scope.PeriodId, scope.EntityId,
            ct, tenantId, companyId), ct);
        var cockpitBound = cockpit is not null && cockpit.FundProfileId == scope.FundProfileId
            && cockpit.LedgerBookId == scope.LedgerBookId && cockpit.FundAccountId == scope.FundAccountId
            && cockpit.PeriodId == scope.PeriodId && cockpit.EntityId == scope.EntityId
            && workflow is not null && cockpit.Workflows.Count == 1
            && cockpit.Workflows[0].WorkflowId == workflow.WorkflowId
            && cockpit.Workflows[0].FundAccountId == scope.FundAccountId
            && cockpit.Workflows[0].PeriodId == scope.PeriodId
            && cockpit.Workflows[0].Version == workflow.Version;
        projection.Contribute("private-capital", "Fund accounting", !cockpitBound ? "ScopeMismatch"
            : cockpit!.IsReadyToClose && cockpit.Blockers.Count == 0 ? "Ready" : "Blocked",
            cockpit?.ProjectedAtUtc, cockpitBound ? [workflow!.WorkflowId.ToString()] : [],
            "Fund accounting must provide current evidence for the exact fund, book, account, entity, period, and workflow.");

        return (workflow, calendar, plan, planBound, planReady, cockpitBound ? cockpit : null);
    }

    internal const string ShadowAgreementContributor = "shadow-agreement";
    internal const string ConfirmationClosePolicyContributor = "intercompany-confirmation";

    /// <summary>
    /// Opt-in confirmation close blocking (ADR-032). Contributes nothing unless the book has an active reviewed policy,
    /// so books without one keep today's decision. A gate that throws is reported as unavailable, never as ready.
    /// </summary>
    private static async Task ContributeConfirmationClosePolicyAsync(CloseReadinessProjection projection,
        IIntercompanyConfirmationCloseGate gate, CloseReadinessScopeDto scope, string? tenantId, string? companyId, CancellationToken ct)
    {
        IntercompanyConfirmationCloseGateResultDto? result;
        try
        {
            result = await gate.EvaluateAsync(scope, tenantId, companyId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            projection.Contribute(ConfirmationClosePolicyContributor, "Intercompany", "Unavailable", null, [],
                "The intercompany confirmation close policy could not be evaluated for the selected scope.");
            return;
        }
        if (result is null)
            return;
        projection.Contribute(ConfirmationClosePolicyContributor, "Intercompany", result.Status,
            DateTimeOffset.UtcNow, result.Records, result.Message);
    }

    private IBookOfRecordGuard? ResolveBookOfRecordGuard()
    {
        try
        {
            return _bookOfRecordGuardFactory?.Invoke();
        }
        catch (Exception)
        {
            // A guard that cannot be composed must not silently drop the contributor.
            return UnavailableBookOfRecordGuard.Instance;
        }
    }

    /// <summary>
    /// Reports the shadow-mode parallel-run agreement for the selected ledger book. A book of record (never
    /// designated, or promoted) is ready. A shadow book, or a withdrawn shadow trial, blocks close with its
    /// agreement figures: clean periods against required periods and the unexplained difference count.
    /// </summary>
    private static async Task ContributeShadowAgreementAsync(CloseReadinessProjection projection,
        IBookOfRecordGuard guard, Guid ledgerBookId, string? tenantId, string? companyId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            projection.Contribute(ShadowAgreementContributor, "Onboarding", "ScopeRequired", null, [],
                "A resolved tenant is required to establish whether the ledger book is the book of record.");
            return;
        }

        var status = await ReadAsync(() => guard.GetStatusAsync(tenantId, companyId, ledgerBookId, ct), ct).ConfigureAwait(false);
        if (status is null || status.LedgerBookId != ledgerBookId)
        {
            projection.Contribute(ShadowAgreementContributor, "Onboarding", "Unavailable", null, [],
                "Book-of-record status for the selected ledger book is unavailable.");
            return;
        }

        var records = string.IsNullOrWhiteSpace(status.ShadowWorkspaceId) ? [] : new[] { status.ShadowWorkspaceId };
        projection.Contribute(ShadowAgreementContributor, "Onboarding", status.IsBookOfRecord ? "Ready" : "Blocked",
            DateTimeOffset.UtcNow, records, status.Reason);
    }

    private sealed class UnavailableBookOfRecordGuard : IBookOfRecordGuard
    {
        public static readonly UnavailableBookOfRecordGuard Instance = new();

        public Task<BookOfRecordStatusDto> GetStatusAsync(string tenantId, string? companyId, Guid ledgerBookId,
            CancellationToken ct = default) => throw new InvalidOperationException("The book-of-record guard is unavailable.");
    }

    private static bool IsClosePlanReady(ClosePeriodPlanDto plan)
        => plan.ValidationIssues.Count == 0
            && plan.ClosingEntriesGate is { IsReadyForLock: true }
            && plan.Tasks.All(t => t.Status == CloseTaskStatusDto.SignedOff && string.IsNullOrWhiteSpace(t.BlockerReason))
            && plan.LateAdjustments.All(a => a.ApprovalState is ManualJournalEntryStatusDto.Approved or ManualJournalEntryStatusDto.Rejected);

    private static async Task<T?> ReadAsync<T>(Func<Task<T>?> read, CancellationToken ct) where T : class?
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var pending = read();
            return pending is null ? null : await pending.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // A failed contributor is unavailable, never an empty successful result. Do not expose
            // storage/connection exception text in the operator payload.
            return null;
        }
    }

    private sealed record CloseInputs(OperationsContinuityWorkflowDto? Workflow,
        OperationsCloseCalendarDto? Calendar, PrivateCapitalCloseCockpitDto? Cockpit,
        CloseReadinessProjection Projection);
}
