using Meridian.FinancialOperations.AccountingClose;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.FinancialOperations.OperationsContinuity;

public sealed partial class FinancialOperationsCommandCenterReadService
{
    private sealed record ControlPopulation(CloseReadinessScopeDto Scope, CoverageSnapshot? Coverage,
        CloseReadinessScopeDto[] Members, FinancialCloseCheckDto? Membership = null);

    private async Task<ControlPopulation> ReadControlPopulationAsync(CloseReadinessScopeDto workflow,
        LedgerBookDto book, string? tenant, string? company, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        ControlPopulation Reject(string message) => new(workflow, null, [], new("Incomplete", now, [], message));
        var shared = CloseBookOwnership.IsShared(book);

        // Keep the exact legacy workflow key for publication, but resolve its single period for
        // every financial source, including the declaration register and the final lock check.
        var idSupplied = Guid.TryParse(workflow.PeriodId, out var periodId);
        LedgerPeriodDto? period = null;
        var uniqueLabel = false;
        if (!idSupplied || shared)
        {
            var periods = await ReadAsync(() => _ledgerBookService?.ListPeriodsAsync(
                new LedgerPeriodQuery(LedgerBookId: book.LedgerBookId), ct), ct).ConfigureAwait(false);
            var selected = periods?.Where(p => p.LedgerBookId == book.LedgerBookId && (idSupplied
                ? p.PeriodId == periodId : string.Equals(p.Label, workflow.PeriodId, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToArray();
            if (selected is not { Length: 1 } || selected[0].PeriodId == Guid.Empty)
                return Reject("Select a unique ledger period in this book before reviewing close evidence.");
            period = selected[0];
            periodId = period.PeriodId;
            uniqueLabel = periods!.Count(p => p.LedgerBookId == book.LedgerBookId &&
                string.Equals(p.Label, period.Label, StringComparison.OrdinalIgnoreCase)) == 1;
        }

        var scope = workflow with { PeriodId = periodId.ToString("D") };
        var coverage = await ReadAsync(() => _coverage?.ReadAsync(scope, tenant, company, ct), ct).ConfigureAwait(false);
        if (!shared)
            return new(scope, coverage, [scope]);

        var roster = await ReadAsync(() => (_closeSubjectSource as ISharedBookCloseSource)?
            .GetMembersAsync(book, period!, ct), ct).ConfigureAwait(false);
        if (roster is null || !CloseBookOwnership.IsBound(roster, book, period!, scope.FundAccountId!.Value) ||
            !Guid.TryParse(scope.EntityId, out var selectedEntity) ||
            !roster.Any(m => m.Scope.FundAccountId == scope.FundAccountId && Guid.Parse(m.Scope.EntityId!) == selectedEntity))
            return Reject("Verify every member account, entity and effective date in the shared ledger book.");

        var members = roster.OrderBy(m => m.Scope.FundAccountId).ToArray();
        var records = members.Select(m => $"member:{m.Scope.FundAccountId:D}:{m.Scope.EntityId}:{m.EvidenceVersion}").ToList();
        var missing = members.Where(m => coverage?.Rows.Any(row =>
            row.Expectation.Source.AccountId == m.Scope.FundAccountId) != true).Select(m => m.Scope.FundAccountId).ToArray();
        string? issue = null;
        if (missing.Length > 0)
            issue = $"Declare statement coverage for each shared-book account. Missing {string.Join(", ", missing)}.";
        else if (coverage is null || !coverage.CanClose || coverage.SelectedAccount != scope.FundAccountId ||
            coverage.Period.TenantId != tenant || coverage.Period.CompanyId != company ||
            coverage.Period.Scope.FundProfileId != scope.FundProfileId || coverage.Period.Scope.LedgerBookId != scope.LedgerBookId ||
            coverage.Period.Scope.AccountingPeriodId != periodId || coverage.Period.Scope.AsOfDate != period!.EndDate ||
            coverage.Rows.Any(row => !members.Any(m => m.Scope.FundAccountId == row.Expectation.Source.AccountId)))
            issue = "Resolve source coverage for the current membership and period of this shared book.";
        else if (new[] { "import-completeness", "classification", "journal-population" }
            .Except(_financialChecks.Select(c => c.ContributorId), StringComparer.Ordinal).Any())
            issue = "Restore the import, classification and journal checks for this shared book.";
        else
        {
            records.Add($"period:{periodId:D}:coverage:{coverage.Id}");
            issue = await CheckMemberWorkflowsAsync(workflow, period, uniqueLabel, members, records, tenant, company, ct)
                .ConfigureAwait(false);
        }
        return new(scope, coverage, members.Select(m => m.Scope).ToArray(),
            new(issue is null ? "Ready" : "Incomplete", now, records, issue));
    }

    // The ledger lock covers the entire book. Each other account that has an Operations
    // workflow needs the same sign-offs as the selected one, even when its period key is a GUID.
    private async Task<string?> CheckMemberWorkflowsAsync(CloseReadinessScopeDto selected, LedgerPeriodDto period,
        bool uniqueLabel, CloseReadinessSubjectDto[] members, List<string> records, string? tenant, string? company,
        CancellationToken ct)
    {
        var all = await ReadAsync(() => _workflowService.ListAsync(null, null, null, ct,
            ledgerBookId: period.LedgerBookId), ct).ConfigureAwait(false);
        if (all is null)
            return "Refresh the workflows for this shared book.";
        var workflows = all.Where(w => Guid.TryParse(w.PeriodId, out var id) ? id == period.PeriodId :
                string.Equals(w.PeriodId, period.Label, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => w.FundAccountId).ToArray();
        if (workflows.Any(w => w.LedgerBookId != period.LedgerBookId || w.WorkflowId == Guid.Empty ||
                !uniqueLabel && !Guid.TryParse(w.PeriodId, out _) || !members.Any(m => m.Scope.FundAccountId == w.FundAccountId)) ||
            workflows.DistinctBy(w => w.FundAccountId).Count() != workflows.Length ||
            !workflows.Any(w => w.FundAccountId == selected.FundAccountId && w.PeriodId == selected.PeriodId))
            return "Resolve missing, conflicting or out-of-scope workflows for the shared ledger period.";

        foreach (var summary in workflows)
        {
            records.Add($"workflow:{summary.FundAccountId:D}:{summary.WorkflowId:D}:{summary.Version}");
            OperationsContinuityWorkflowDto? workflow;
            if (summary.FundAccountId == selected.FundAccountId)
                workflow = await ReadAsync(() => _workflowService.GetAsync(summary.WorkflowId, ct), ct).ConfigureAwait(false);
            else
            {
                var member = members.Single(m => m.Scope.FundAccountId == summary.FundAccountId);
                var scope = member.Scope with { PeriodId = summary.PeriodId };
                var now = DateTimeOffset.UtcNow;
                var projection = new CloseReadinessProjection(scope, now);
                var evidence = await ReadWorkflowEvidenceAsync(scope, tenant, company, projection, now, ct).ConfigureAwait(false);
                if (evidence.Plan is null || !projection.Build([]).IsReadyToClose)
                    return $"Resolve the close checklist, sign-offs and reporting evidence for account {summary.FundAccountId:D}.";
                records.Add($"plan:{summary.WorkflowId:D}:{evidence.Plan.EvidenceVersion}");
                workflow = evidence.Workflow;
            }

            // A manual adjustment can stale one member's reviewed package without changing
            // that workflow's version. Re-read all revisions at review and again before lock.
            if (workflow?.WorkflowId != summary.WorkflowId || workflow.Version != summary.Version ||
                workflow.FundAccountId != summary.FundAccountId || workflow.LedgerBookId != period.LedgerBookId ||
                workflow.PeriodId != summary.PeriodId)
                return $"Refresh the workflow for account {summary.FundAccountId:D}.";
            var revision = await ReadAsync(() => (_closeSubjectSource as ISharedBookCloseSource)?
                .GetReportRevisionAsync(workflow, tenant, company, ct), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(revision))
                return $"Refresh retained report support and repeat the affected approvals for account {summary.FundAccountId:D}.";
            records.Add($"report:{summary.WorkflowId:D}:{revision}");
        }
        return null;
    }

    private static async Task<FinancialCloseCheckDto?> EvaluateMembersAsync(IFinancialCloseContributor check,
        ControlPopulation population, string? tenant, string? company, CancellationToken ct)
    {
        if (population.Members.Length == 0)
            return new("Incomplete", DateTimeOffset.UtcNow, [], "Resolve the close population before review.");
        if (check.AppliesToWholeBook || population.Membership is null)
            return await check.EvaluateAsync(population.Scope, tenant, company, ct).ConfigureAwait(false);

        var records = new List<string>();
        var earliest = DateTimeOffset.UtcNow;
        foreach (var member in population.Members)
        {
            ct.ThrowIfCancellationRequested();
            var checkResult = await check.EvaluateAsync(member, tenant, company, ct).ConfigureAwait(false);
            if (checkResult is null)
                continue;
            if (checkResult.Status != "Ready")
                return checkResult with { Message = $"Account {member.FundAccountId:D}. {checkResult.Message}" };
            if (checkResult.RecordIds.Count == 0 || checkResult.RecordIds.Any(string.IsNullOrWhiteSpace)
                || checkResult.EvaluatedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
                throw new InvalidOperationException("Missing account evidence.");
            if (checkResult.EvaluatedAtUtc < earliest)
                earliest = checkResult.EvaluatedAtUtc;
            records.AddRange(checkResult.RecordIds.Select(id => $"account:{member.FundAccountId:D}:{id}"));
        }
        return records.Count == 0 ? null : new("Ready", earliest, records);
    }
}
