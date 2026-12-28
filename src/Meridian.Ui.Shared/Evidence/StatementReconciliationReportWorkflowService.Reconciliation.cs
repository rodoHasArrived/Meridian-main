using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;

namespace Meridian.Ui.Shared.Evidence;

public sealed partial class StatementReconciliationReportWorkflowService
{
    private static bool IsOpenCase(ReconciliationCase item)
        => !string.Equals(item.Status, "Resolved", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(item.Status, "Closed", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(item.Status, "Waived", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(item.Status, "Superseded", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(item.Status, "Dismissed", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(item.Status, "SignedOff", StringComparison.OrdinalIgnoreCase);

    private async Task<CurrentReconciliationGate> EvaluateCurrentReconciliationAsync(
        WorkflowSnapshot snapshot,
        CancellationToken ct)
    {
        var import = snapshot.ImportResult
            ?? throw new InvalidDataException(
                $"Statement reconciliation report workflow '{snapshot.Workflow.WorkflowId}' has no retained import checkpoint.");
        var reconciliation = await _statementRuns
            .GetAsync(import.RunId, ct)
            .ConfigureAwait(false);
        var bankComparison = import.StatementPublication is not null || reconciliation?.BankReview is not null;
        if (bankComparison && reconciliation is not null && OtherBankWorkflow(snapshot, reconciliation) is { } ownerGate)
            return ownerGate;
        var queueGate = await EvaluateCanonicalQueueHandoffAsync(
                import,
                snapshot.Workflow.TenantId,
                snapshot.Workflow.CompanyId,
                ct)
            .ConfigureAwait(false);
        if (bankComparison &&
            (reconciliation?.BankActivityCurrent != true || import.StatementPublication?.ReceiptId is null ||
                reconciliation.BankStatementReceiptId != import.StatementPublication.ReceiptId))
        {
            return new CurrentReconciliationGate(false, reconciliation,
                Math.Max(import.BreakCount, queueGate.OpenCaseCount), Math.Max(import.CaseCount, queueGate.BlockingCaseCount),
                "Bank reconciliation is incomplete or has changed. Verify the authoritative statement, posted bank activity and ledger, then resume this workflow to retain a fresh comparison.");
        }
        // A new comparison cannot dispose of a break or case from a previous one.
        foreach (var prior in snapshot.PriorBankComparisons)
        {
            var priorGate = await EvaluateCanonicalQueueHandoffAsync(prior, snapshot.Workflow.TenantId,
                snapshot.Workflow.CompanyId, ct).ConfigureAwait(false);
            if (!priorGate.IsSatisfied)
                return new CurrentReconciliationGate(false, reconciliation,
                    queueGate.OpenCaseCount + priorGate.OpenCaseCount, queueGate.BlockingCaseCount + priorGate.BlockingCaseCount,
                    $"Complete casework from earlier bank comparison {prior.RunId}. {priorGate.RecoveryAction}");
        }
        if (reconciliation is null)
        {
            var durableEvidenceVerified = await HasVerifiedCanonicalRunEvidenceAsync(
                    snapshot,
                    ct)
                .ConfigureAwait(false);
            if (durableEvidenceVerified && queueGate.IsSatisfied)
            {
                return CurrentReconciliationGate.Satisfied(reconciliation);
            }

            var unavailableRecoveryActions = new List<string>(capacity: 2)
            {
                durableEvidenceVerified
                    ? "The node-local statement run is unavailable. Complete every exact canonical queue obligation, then resume this workflow."
                    : "The canonical statement run is unavailable and no matching durable raw, canonical, and run-evidence snapshot could be verified. Restore the run authority or its immutable evidence, then resume this workflow."
            };
            if (!queueGate.IsSatisfied
                && (import.BreakCount > 0 || import.CaseCount > 0))
            {
                unavailableRecoveryActions.Add(
                    "Resolve or disposition the linked reconciliation breaks and cases, then resume this workflow.");
            }
            if (!queueGate.IsSatisfied)
            {
                unavailableRecoveryActions.Add(queueGate.RecoveryAction);
            }

            return new CurrentReconciliationGate(
                false,
                reconciliation,
                Math.Max(import.BreakCount, queueGate.OpenCaseCount),
                Math.Max(import.CaseCount, queueGate.BlockingCaseCount),
                string.Join(" ", unavailableRecoveryActions));
        }

        // A run that stopped has no breaks because it compared nothing.
        if (reconciliation.IsIncomplete)
        {
            return new CurrentReconciliationGate(false, reconciliation,
                Math.Max(import.BreakCount, queueGate.OpenCaseCount), Math.Max(import.CaseCount, queueGate.BlockingCaseCount),
                "The statement run stopped before its comparison was finished. Import the same statement again to finish it, then resume this workflow.");
        }

        var openBreaks = reconciliation.Breaks.Count;
        var openCases = reconciliation.Cases.Count(IsOpenCase);

        if (openBreaks <= 0 && openCases <= 0 && queueGate.IsSatisfied)
        {
            return CurrentReconciliationGate.Satisfied(reconciliation);
        }

        var recoveryActions = new List<string>(capacity: 2);
        if (openBreaks > 0 || openCases > 0)
        {
            recoveryActions.Add(
                "Resolve or disposition the linked reconciliation breaks and cases, then resume this workflow.");
        }

        if (!queueGate.IsSatisfied)
        {
            recoveryActions.Add(queueGate.RecoveryAction);
        }

        return new CurrentReconciliationGate(
            false,
            reconciliation,
            Math.Max(openBreaks, queueGate.OpenCaseCount),
            Math.Max(openCases, queueGate.BlockingCaseCount),
            string.Join(" ", recoveryActions));
    }

    private static CurrentReconciliationGate? OtherBankWorkflow(WorkflowSnapshot snapshot,
        Meridian.FinancialOperations.Reconciliation.StatementRunWorkflowResult comparison)
    {
        if (comparison.Import.BankReportWorkflowId is not { Length: > 0 } owner || owner == snapshot.Workflow.WorkflowId)
            return null;
        return new(false, comparison, comparison.Breaks.Count, comparison.Cases.Count,
            $"This bank statement is already bound to report workflow {owner}. Resume that workflow to retain all comparison history.");
    }

    private async Task<WorkflowSnapshot> RetainBankSuccessorAsync(WorkflowLocation location,
        WorkflowSnapshot snapshot, StatementImportCommitResultDto prior, StatementImportCommitResultDto successor,
        CancellationToken ct)
    {
        if (successor.StatementPublication != prior.StatementPublication || successor.RunId == prior.RunId ||
            snapshot.PriorBankComparisons.Any(run => run.RunId == successor.RunId) ||
            successor.RetainedSourcePath != prior.RetainedSourcePath ||
            successor.RetainedCanonicalPath != prior.RetainedCanonicalPath ||
            snapshot.Workflow.RetainedArtifacts.Count != 0)
            throw new InvalidDataException("A renewed comparison must retain the same bank authority and a new run.");
        var next = snapshot with
        {
            ImportResult = successor,
            PriorBankComparisons = [.. snapshot.PriorBankComparisons, prior],
            Workflow = snapshot.Workflow with
            {
                StatementRunId = successor.RunId,
                Status = StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation,
                EvidenceVaultIdentity = null,
                OperationsWorkflowId = null,
                Version = snapshot.Workflow.Version + 1,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = null,
                FailureReason = null,
                BreakCount = successor.BreakCount,
                CaseCount = successor.CaseCount,
                RecoveryAction = "Publish the new comparison and review the linked casework."
            }
        };
        // This checkpoint clears the prior intake pointer. A retry publishes the exact
        // successor's obligations before it can render a report or schedule another comparison.
        return await RetainStatementEvidenceAsync(location, next, ct).ConfigureAwait(false);
    }

    private Task<bool> HasVerifiedCanonicalRunEvidenceAsync(
        WorkflowSnapshot snapshot,
        CancellationToken ct)
    {
        if (!IsDurablyComposed
            || _evidence is not ReportingStatementImportEvidenceRetainer retainer
            || snapshot.ImportResult is not { } import)
        {
            return Task.FromResult(false);
        }

        return retainer.HasVerifiedCanonicalRunEvidenceAsync(
            OriginalRunEvidence(snapshot, import),
            BuildEvidenceRetentionRequest(snapshot),
            ct);
    }

    private static WorkflowSnapshot AwaitReconciliation(
        WorkflowSnapshot snapshot,
        CurrentReconciliationGate gate,
        bool advanceVersion,
        StatementReconciliationReportArtifactGenerationDto? archivedGeneration = null)
    {
        var import = snapshot.ImportResult;
        var artifactHistory = (snapshot.Workflow.ArtifactHistory ?? []).ToList();
        if (archivedGeneration is not null
            && artifactHistory.All(item => item.Generation != archivedGeneration.Generation))
        {
            artifactHistory.Add(archivedGeneration);
        }

        artifactHistory.Sort(static (left, right) => left.Generation.CompareTo(right.Generation));
        var evidenceReferences = snapshot.Workflow.EvidenceReferences
            .Concat(import is null ? [] : BuildEvidenceReferences(import))
            .Concat(archivedGeneration?.EvidenceReferences ?? [])
            .Where(static item =>
                !item.StartsWith("artifact:", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static item => item, StringComparer.Ordinal)
            .ToArray();
        var workflow = snapshot.Workflow with
        {
            Status = StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation,
            Version = advanceVersion
                ? snapshot.Workflow.Version + 1
                : snapshot.Workflow.Version,
            StatementRunId = import?.RunId ?? snapshot.Workflow.StatementRunId,
            EvidenceVaultIdentity =
                import?.EvidenceVaultIdentity ?? snapshot.Workflow.EvidenceVaultIdentity,
            RetainedArtifacts = [],
            EvidenceReferences = evidenceReferences,
            BreakCount = gate.OpenBreakCount,
            CaseCount = gate.OpenCaseCount,
            UpdatedAtUtc = advanceVersion
                ? DateTimeOffset.UtcNow
                : snapshot.Workflow.UpdatedAtUtc,
            CompletedAtUtc = null,
            FailureReason = null,
            RecoveryAction = gate.RecoveryAction,
            ArtifactGeneration = Math.Max(
                snapshot.Workflow.ArtifactGeneration,
                archivedGeneration?.Generation ?? 0),
            ArtifactHistory = artifactHistory
        };
        return snapshot with
        {
            Workflow = workflow,
            ResumeStatus = StatementReconciliationReportWorkflowStatusDto.AwaitingReconciliation,
            RenderingReconciliationReportAtUtc = null
        };
    }
}
