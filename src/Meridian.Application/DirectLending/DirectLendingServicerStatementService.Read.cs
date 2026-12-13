using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

public sealed partial class DirectLendingServicerStatementService
{
    private const string NumberRemovedCode = "servicer-statement.loan-number-removed";

    private bool CanRead(ServicerStatementBatchRecord record)
    {
        if (record.Scope is not { } scope)
        {
            // A legacy display name cannot authorize a source. Offline inspection has no
            // caller policy. The unconfigured workstation retains its position-only workflow.
            return _sourcePolicy is null || !_sourcePolicy.IsConfigured &&
                record.Batch.Rows.All(r => r.Kind == ServicerStatementKind.Position);
        }

        var source = _sourcePolicy?.Resolve(scope.BindingId, scope.SourceAccountId);
        return source != null && ServicerRemittanceScope.From(source) == scope &&
            record.Batch.Rows.All(row => row.LoanId is Guid id && (row.Kind == ServicerStatementKind.Position
                ? source.Allows(id, row.FundAccountId ?? source.FundAccountId, row.CashAccountId ?? source.CashAccountId)
                : source.Allows(id, row.FundAccountId, row.CashAccountId)));
    }

    public async Task<bool?> CanReadReportAsync(Guid batchId, CancellationToken ct = default)
    {
        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        return state.Find(batchId) is { } record ? CanRead(record) : null;
    }

    public async Task<ServicerStatementPreviewDto?> GetBatchAsync(Guid batchId, CancellationToken ct = default)
    {
        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        return state.Find(batchId) is { } record && CanRead(record) ? Present(state, record) : null;
    }

    public async Task<IReadOnlyList<ServicerStatementRowDto>> GetRowsAsync(Guid batchId, CancellationToken ct = default)
        => (await GetBatchAsync(batchId, ct).ConfigureAwait(false))?.Rows ?? [];

    public async Task<IReadOnlyList<ServicerStatementPreviewDto>> ListBatchesAsync(CancellationToken ct = default)
    {
        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        var index = new PresentationIndex(state);
        return state.Batches.Where(CanRead)
            .Select(record => Present(state, record, index))
            .OrderByDescending(batch => batch.StatementDate)
            .ThenBy(batch => batch.ServicerName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private sealed class PresentationIndex(ServicerStatementState state)
    {
        public readonly Dictionary<Guid, long> Latest = state.Batches.SelectMany(b => b.Batch.Rows)
            .Where(r => r.Identity?.OwnerId.HasValue == true)
            .GroupBy(r => r.Identity!.OwnerId!.Value)
            .ToDictionary(g => g.Key, g => g.Max(r => r.Identity!.Revision));

        public readonly Dictionary<Guid, RemittanceCase> Held = state.Reviews
            .Where(c => c.Review.Decision == null && c.Review.Proposed.Identity?.OwnerId.HasValue == true)
            .GroupBy(c => c.Review.Proposed.Identity!.OwnerId!.Value)
            .ToDictionary(g => g.Key, g => g.First());
    }

    // A hold changes eligibility, never the accepted facts. A superseded row must stay in
    // history even when it was never applied. A later proposal cannot undo an applied row.
    private ServicerStatementPreviewDto Present(ServicerStatementState state,
        ServicerStatementBatchRecord record, PresentationIndex? index = null)
    {
        index ??= new PresentationIndex(state);
        var open = record.ApplyAttempts.Where(a => a.Applied == null).ToDictionary(a => a.RowId, StringComparer.Ordinal);
        var declined = record.ApplyAttempts.Where(a => a.Applied == false).Select(a => a.RowId).ToHashSet(StringComparer.Ordinal);
        var issues = new List<ServicerStatementValidationIssueDto>(record.Batch.Issues);
        var rows = record.Batch.Rows.Select(row =>
        {
            open.TryGetValue(row.RowId, out var attempt);
            var identity = row.Identity is { } receipt ? receipt with
            {
                ExpectedVersion = state.Version,
                AttemptId = attempt?.Claim?.AttemptId
            } : null;

            if (row.Status == ServicerStatementRowStatus.Applied)
                return row with
                {
                    Identity = identity is null ? null : identity with
                    { Disposition = "Applied", NextAction = "Inspect the recorded application." }
                };

            if (attempt != null)
                return Refuse("OutcomeUnknown", ApplyOutcomeUnknownCode,
                    "Verify the loan's servicing history and record the outcome of this exact attempt before retrying.");
            if (identity?.OwnerId is Guid owner)
            {
                if (index.Latest[owner] != identity.Revision)
                    return Refuse("Superseded", "servicer-statement.superseded", "Inspect the accepted replacement revision.");
                if (index.Held.TryGetValue(owner, out var review))
                {
                    identity = identity with { ReviewId = Visible(review) ? review.Review.ReviewId : null };
                    return Refuse("Held", "servicer-statement.review-required", "Resolve the pending correction before applying.");
                }
            }
            else if (row.Kind != ServicerStatementKind.Position)
                return Refuse("IdentityReview", "servicer-statement.identity-review",
                    "Reconcile the legacy receipt and its original attribution before any application.");

            if (row.Issues?.Any(IsHardIssue) == true)
                return row with
                {
                    Status = ServicerStatementRowStatus.Rejected,
                    Identity = identity is null ? null :
                    identity with { Disposition = "Rejected", NextAction = "Resolve the reported issues before resubmission." }
                };

            if (identity != null && row.Status == ServicerStatementRowStatus.ReadyToApply && declined.Contains(row.RowId))
                return row with
                {
                    Identity = identity with
                    {
                        Disposition = "RetryRequired",
                        NextAction = "Verify the prior non-commit and explicitly select this row to retry."
                    }
                };
            return row with { Identity = identity };

            ServicerStatementRowDto Refuse(string disposition, string code, string action)
            {
                var issue = Issue(code, "Error", action, row.RowId);
                issues.Add(issue);
                return row with
                {
                    Status = ServicerStatementRowStatus.Rejected,
                    Issues = [.. row.Issues ?? [], issue],
                    Identity = identity is null ? null : identity with { Disposition = disposition, NextAction = action }
                };
            }
        }).ToArray();

        return Recount(record.Batch, rows, issues);
    }

    private static ServicerStatementPreviewDto Recount(ServicerStatementPreviewDto batch,
        ServicerStatementRowDto[] rows, IReadOnlyList<ServicerStatementValidationIssueDto> issues) => batch with
        {
            Rows = rows,
            Issues = issues,
            Status = issues.Any(IsHardIssue) || rows.Any(r => r.Identity?.Disposition == "RetryRequired")
            ? "ReviewRequired" : batch.Status,
            MappedRowCount = rows.Count(r => r.Status is ServicerStatementRowStatus.Mapped
                or ServicerStatementRowStatus.ReadyToApply or ServicerStatementRowStatus.Applied),
            AppliedRowCount = rows.Count(r => r.Status == ServicerStatementRowStatus.Applied),
            ReadyToApplyRowCount = rows.Count(r => r.Status == ServicerStatementRowStatus.ReadyToApply)
        };

    public async Task<IReadOnlyList<ServicerLoanNumberDto>> ListServicerLoanNumbersAsync(CancellationToken ct = default)
    {
        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        var visible = state.Batches.Where(CanRead).Select(record => record.Batch.BatchId!.Value).ToHashSet();
        return state.LoanNumbers.Where(n => visible.Contains(n.EstablishedByBatchId))
            .OrderBy(n => n.ServicerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.ServicerLoanNumber, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<bool> RemoveServicerLoanNumberAsync(string servicerName, string servicerLoanNumber,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(servicerLoanNumber);
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await _store.LoadAsync(ct).ConfigureAwait(false);
            var candidates = state.LoanNumbers.Where(n =>
                ServicerStatementStateChanges.SameNumber(n, servicerName, servicerLoanNumber)
                && state.Find(n.EstablishedByBatchId) is { } record && CanRead(record)).ToArray();
            if (candidates.Length == 0)
                return false;
            if (candidates.Length != 1)
                throw Conflict("The servicer name and number identify more than one source.");

            var removed = candidates[0];
            // Revoke the mapping and every dependent authorization in a single transaction.
            // A failed CAS can mean the number was relearned. Never remove its successor on retry.
            var next = state with
            {
                LoanNumbers = state.LoanNumbers.Where(n => n != removed).ToArray(),
                Revocations = [.. state.Revocations, removed],
                Batches = state.Batches.Select(record => Revoke(record, removed)).ToArray()
            };
            if (!await _store.TryCommitAsync(state.Version, next, ct: ct).ConfigureAwait(false))
                throw Conflict("Statement history changed. Verify the current loan mapping before removing it.");
            return true;
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private ServicerStatementBatchRecord Revoke(ServicerStatementBatchRecord record, ServicerLoanNumberDto removed)
    {
        if (record.Scope != removed.Scope || removed.Scope == null &&
            !string.Equals(record.Batch.ServicerName.Trim(), removed.ServicerName, StringComparison.OrdinalIgnoreCase))
            return record;

        var issues = new List<ServicerStatementValidationIssueDto>(record.Batch.Issues);
        var rows = record.Batch.Rows.Select(row =>
        {
            if (row.Status is not (ServicerStatementRowStatus.ReadyToApply or ServicerStatementRowStatus.Mapped) ||
                !string.Equals(row.ServicerLoanNumber?.Trim(), removed.ServicerLoanNumber, StringComparison.OrdinalIgnoreCase))
                return row;
            var issue = Issue(NumberRemovedCode, "Error",
                "The servicer loan number used to match this row was removed. Verify the facility and submit a correction.",
                row.RowId, "servicerLoanNumber");
            issues.Add(issue);
            return row with { Status = ServicerStatementRowStatus.Rejected, Issues = [.. row.Issues ?? [], issue] };
        }).ToArray();
        if (issues.Count == record.Batch.Issues.Count)
            return record;
        if (!CanRead(record))
            throw Conflict("The affected statement requires additional authorization.");

        return record with { Batch = Recount(record.Batch, rows, issues) };
    }
}
