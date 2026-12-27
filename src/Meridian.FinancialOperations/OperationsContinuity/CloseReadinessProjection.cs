using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.OperationsContinuity;

/// <summary>One fail-closed decision over the required close contributors.</summary>
internal sealed class CloseReadinessProjection(CloseReadinessScopeDto scope, DateTimeOffset evaluatedAt)
{
    private readonly List<CloseReadinessContributionDto> _contributions = [];
    private readonly List<CloseReadinessBlockerDto> _blockers = [];
    private bool _complete = true;
    private readonly List<CloseReadinessContributionDto> _financialChecks = [];

    public void RecordFinancialCheck(string id, string owner, FinancialCloseCheckDto check)
    {
        Contribute(id, owner, check.Status, check.EvaluatedAtUtc, check.RecordIds, check.Message);
        _financialChecks.Add(_contributions[^1]);
    }

    // Keep the proof stable across refreshes and unambiguous for IDs with separators.
    private string? FinancialEvidenceVersion()
    {
        if (_financialChecks.Count == 0)
            return null;
        var proof = new StringBuilder("financial-close-v1");
        void Add(string? text) => proof.Append('|').Append((text?.Length ?? -1).ToString(CultureInfo.InvariantCulture)).Append(':').Append(text);
        Add(scope.FundProfileId);
        Add(scope.LedgerBookId?.ToString("D"));
        Add(scope.FundAccountId?.ToString("D"));
        Add(scope.EntityId);
        Add(scope.PeriodId);
        foreach (var check in _financialChecks)
        {
            Add(check.ContributorId);
            Add(check.Status);
            proof.Append('#').Append(check.RecordIds.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var record in check.RecordIds)
                Add(record);
        }
        return Sha256Digest.ComputeUtf8(proof.ToString());
    }

    public bool HasCompleteScope => !string.IsNullOrWhiteSpace(scope.FundProfileId)
        && scope.LedgerBookId is { } book && book != Guid.Empty
        && scope.FundAccountId is { } account && account != Guid.Empty
        && !string.IsNullOrWhiteSpace(scope.EntityId)
        && !string.IsNullOrWhiteSpace(scope.PeriodId);

    public void Contribute(string id, string owner, string status, DateTimeOffset? timestamp,
        IReadOnlyList<string> records, string? reason = null)
    {
        if ((status is "Ready" or "Blocked" or "AcceptedExceptions") && (timestamp is null || timestamp > evaluatedAt.AddMinutes(1)
            || timestamp < evaluatedAt.AddMinutes(-5)))
        {
            status = "Stale";
            reason = "The contributor has no current evaluation for the selected close scope.";
        }

        _contributions.Add(new(id, owner, status, timestamp, records));
        if (status != "Ready" && !(id == "source-coverage" && status == "AcceptedExceptions"))
        {
            _complete &= status == "Blocked";
            _blockers.Add(new($"close.{id}.{status.ToLowerInvariant()}", id, status,
                Math.Max(1, records.Count), "Critical", owner,
                reason ?? $"{owner} has unresolved close requirements.", records));
        }
    }

    public CloseReadinessProjectionDto Build(IReadOnlyList<FinancialOperationsQueueRowDto> rows)
    {
        if (!HasCompleteScope)
        {
            _complete = false;
            _blockers.Add(new("close.scope.required", "scope", "ScopeRequired", 1, "Critical",
                "Controller", "Select a fund profile, ledger book, fund account, entity, and period before evaluating close readiness.", []));
        }

        foreach (var row in rows)
        {
            _blockers.Add(new(row.QueueId, row.SourceKind, row.BlockerType, 1,
                row.SeverityLabel, row.OwnerLabel, $"{row.Detail} {row.ActionLabel}", [row.QueueId]));
        }

        var ready = _complete && _blockers.Count == 0;
        return new(scope, evaluatedAt, ready ? "Ready" : "Blocked", _complete, ready,
            _contributions.ToArray(), _blockers.ToArray())
        { FinancialEvidenceVersion = FinancialEvidenceVersion() };
    }
}
