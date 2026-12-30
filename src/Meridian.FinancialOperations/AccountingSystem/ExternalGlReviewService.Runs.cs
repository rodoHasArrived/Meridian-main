using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class ExternalGlReviewService
{
    private const string Runs = "review-runs";

    public IReadOnlyList<ExternalGlReviewRunDto> ListRuns(ExternalGlReviewScope scope, int limit = 20)
    {
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var key = ScopeKey(scope);
        return Read<ExternalGlReviewRunDto>(Runs).Values.Where(row => ScopeKey(row.Scope) == key)
            .OrderByDescending(row => row.CreatedAtUtc).ThenBy(row => row.RunId, StringComparer.Ordinal).Take(limit).Select(Present).ToArray();
    }

    public ExternalGlReviewRunDto? GetRun(ExternalGlReviewScope scope, string id)
        => Read<ExternalGlReviewRunDto>(Runs).TryGetValue(id, out var run) && ScopeKey(run.Scope) == ScopeKey(scope)
            ? Present(run) : null;

    public async Task<ExternalGlReviewRunDto> StartAsync(ExternalGlReviewScope scope,
        ExternalGlReviewRunRequestDto request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        actor = Text(actor, "operator");
        await BookAsync(scope, ct).ConfigureAwait(false);
        var requestId = Text(request.RequestId, "review request ID", 128);
        if (request.Periods is not { Count: >= 1 and <= 36 }
            || request.Periods.Any(p => p is null || p.PeriodId == Guid.Empty
                || p.FetchProvider == (p.ImportRevisionId is not null)
                || p.ImportRevisionId is not null && !Sha256Digest.IsCanonical(p.ImportRevisionId)
                || p.OpeningImportRevisionId is not null && !Sha256Digest.IsCanonical(p.OpeningImportRevisionId))
            || request.Periods.Select(p => p.PeriodId).Distinct().Count() != request.Periods.Count)
            throw new ArgumentException("Select up to 36 distinct ledger periods with one retained import or provider read each.");
        var key = ScopeKey(scope);
        var id = Digest(new { key, requestId });
        using var lease = store.BeginReviewRun(id);
        var rows = Read<ExternalGlReviewRunDto>(Runs);
        if (rows.TryGetValue(id, out var existing))
        {
            if (ScopeKey(existing.Scope) != key || !existing.Periods.Select(p => p.Selection).OrderBy(p => p.PeriodId)
                    .SequenceEqual(request.Periods.OrderBy(p => p.PeriodId)))
                throw new InvalidOperationException("This request ID is already bound to different periods or imports.");
            return Present(existing);
        }

        var periods = await PeriodsAsync(scope, ct).ConfigureAwait(false);
        var selections = request.Periods.Select(selection =>
        {
            var period = RequirePeriod(periods, selection.PeriodId);
            if (selection.FetchProvider && string.Equals(scope.ProviderId, TrialBalanceFileSchema.ProviderId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Select a retained trial balance file instead of requesting a provider read.");
            if (selection.ImportRevisionId is { } importId)
                RequirePeriodImport(Import(scope, importId), period);
            if (selection.OpeningImportRevisionId is { } opening && Import(scope, opening).Summary.PeriodEnd != period.StartDate.AddDays(-1))
                throw new ArgumentException("Opening evidence must end on the day before the reviewed period.");
            return new ExternalGlPeriodReviewDto(selection, period.Label, period.StartDate, period.EndDate, "Pending");
        }).OrderBy(row => row.PeriodStart).ToArray();
        var now = DateTimeOffset.UtcNow;
        var run = new ExternalGlReviewRunDto(id, scope, requestId, "Pending", actor, now, now, selections);
        await using (await integration.EnterReviewMutationAsync(scope, selections[0].PeriodStart,
            selections[^1].PeriodEnd, false, ct).ConfigureAwait(false))
            await store.RetainAsync(Runs, rows, id, run, Options, ct).ConfigureAwait(false);
        return await ProcessAsync(run, actor, ct).ConfigureAwait(false);
    }

    public async Task<ExternalGlReviewRunDto> ResumeAsync(ExternalGlReviewScope scope, string id, string actor,
        CancellationToken ct = default)
    {
        actor = Text(actor, "operator");
        if (!Sha256Digest.IsCanonical(id))
            throw new ArgumentException("Select a retained review run.");
        using var lease = store.BeginReviewRun(id);
        if (!Read<ExternalGlReviewRunDto>(Runs).TryGetValue(id, out var run) || ScopeKey(scope) != ScopeKey(run.Scope))
            throw new InvalidOperationException("Review run unavailable for this book.");
        return run.Status == "Completed" ? Present(run) : await ProcessAsync(run, actor, ct).ConfigureAwait(false);
    }

    private async Task<ExternalGlReviewRunDto> ProcessAsync(ExternalGlReviewRunDto run, string actor, CancellationToken ct)
    {
        var scope = run.Scope;
        var book = await BookAsync(scope, ct).ConfigureAwait(false);
        var periods = await PeriodsAsync(scope, ct).ConfigureAwait(false);
        var rows = Read<ExternalGlReviewRunDto>(Runs);
        async Task SaveAsync(int index, ExternalGlPeriodReviewDto row)
        {
            var next = run.Periods.ToArray();
            next[index] = row;
            run = run with
            {
                Periods = next,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Status = next.All(p => p.Status == "Completed") ? "Completed"
                    : next.Any(p => p.Status == "Failed") ? "Partial" : "InProgress"
            };
            await using var write = await integration.EnterReviewMutationAsync(scope, row.PeriodStart,
                row.PeriodEnd, false, ct).ConfigureAwait(false);
            await store.RetainAsync(Runs, rows, run.RunId, run, Options, ct).ConfigureAwait(false);
        }

        for (var index = 0; index < run.Periods.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = run.Periods[index];
            if (row.Status == "Completed")
                continue;
            row = row with { Status = "InProgress", Recovery = null, Attempts = row.Attempts + 1, ReviewedBy = actor };
            await SaveAsync(index, row).ConfigureAwait(false);
            var recovery = "Check the ledger dates and certify one mapping for this period, then retry.";
            var throttle = false;
            try
            {
                var period = RequirePeriod(periods, row.Selection.PeriodId);
                if (period.StartDate != row.PeriodStart || period.EndDate != row.PeriodEnd)
                    throw new InvalidOperationException("Ledger period dates changed.");
                var policy = EffectivePolicy(scope, period);
                row = row with { PolicyId = policy.PolicyId };
                recovery = "Check the provider connection and import coverage, then retry this period.";
                var importId = row.ImportRevisionId ?? row.Selection.ImportRevisionId
                    ?? await PullAsync(scope, run.RunId, period, policy, ct).ConfigureAwait(false);
                var current = Import(scope, importId);
                RequirePeriodImport(current, period);
                ValidatePolicy(policy, scope, book, policy.ConnectionId, current);
                var opening = OpeningEvidence(scope, row, current, run.Periods, policy);
                row = row with { ImportRevisionId = importId, OpeningImportRevisionId = opening?.Revision.RevisionId };
                // A process stop after this checkpoint resumes against the same immutable source.
                await SaveAsync(index, row).ConfigureAwait(false);
                recovery = "Verify journal completeness, currency, account dimensions and the retained import, then retry.";
                var comparison = await CompareAsync(scope, book, periods, period, policy, current, opening?.Import, ct).ConfigureAwait(false);
                var result = comparison.Comparison;
                row = row with
                {
                    Status = "Completed",
                    SourceReceipt = integration.ReviewRevision(scope, importId)!.Revision,
                    OpeningReceipt = opening?.Revision,
                    AccountingBasis = policy.Basis.ToString(),
                    LedgerRevision = comparison.LedgerRevision,
                    Comparison = result,
                    ComparisonHash = Digest(new { period.PeriodId, policy.PolicyId, importId, row.OpeningImportRevisionId, comparison.LedgerRevision, result })
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // A provider failure can include account details or credentials. Retain a safe recovery action only.
                throttle = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };
                row = row with { Status = "Failed", Recovery = throttle ? "Provider rate limit reached. Resume after the cooldown." : recovery };
            }
            await SaveAsync(index, row).ConfigureAwait(false);
            if (throttle)
                break;
        }
        return Present(run);
    }

    // The first affected date can move earlier when a prior period is recovered. Derive it
    // from the completed set without rewriting the previously retained period proofs.
    private static ExternalGlReviewRunDto Present(ExternalGlReviewRunDto run) => run with
    {
        Periods = run.Periods.Select(row => row.Comparison is null ? row : row with
        {
            Comparison = WithFirstObservation(row.Comparison, row.PeriodStart, run.Periods)
        }).ToArray()
    };

    private async Task<string> PullAsync(ExternalGlReviewScope scope, string runId, LedgerAccountingPeriod period,
        ExternalGlPolicyDto policy, CancellationToken ct)
    {
        var operation = Digest(new { runId, period.PeriodId });
        // If a retry follows loss of the import response, the prior successful pull is the receipt.
        var receipt = integration.ImportEvidence(scope).SingleOrDefault(row => row.Import!.Summary.ReviewOperationId == operation);
        if (receipt is not null)
            return receipt.Revision.RevisionId;
        if (await integration.CurrentConnectionIdAsync(scope.ProviderId, ct).ConfigureAwait(false) != policy.ConnectionId)
            throw new InvalidOperationException("The selected connection has changed.");
        await integration.ImportForReviewAsync(new(scope.ProviderId, scope.FundProfileId, scope.LedgerBookId, period.StartDate,
            period.EndDate, true, scope.TenantId, scope.CompanyId), operation, ct).ConfigureAwait(false);
        return integration.ImportEvidence(scope).Single(row => row.Import!.Summary.ReviewOperationId == operation).Revision.RevisionId;
    }

    private async Task<IReadOnlyList<LedgerAccountingPeriod>> PeriodsAsync(ExternalGlReviewScope scope, CancellationToken ct)
    {
        var periods = await Ledger.ListPeriodsAsync(ledgerBookId: scope.LedgerBookId, fundProfileId: scope.FundProfileId, ct: ct)
            .ConfigureAwait(false);
        if (periods.Any(period => period.LedgerBookId != scope.LedgerBookId || period.PeriodId == Guid.Empty
            || period.StartDate == default || period.StartDate > period.EndDate))
            throw new InvalidOperationException("The ledger returned an invalid or out-of-scope period.");
        return periods.OrderBy(p => p.StartDate).ToArray();
    }

    private static LedgerAccountingPeriod RequirePeriod(IReadOnlyList<LedgerAccountingPeriod> periods, Guid id)
    {
        var found = periods.Where(p => p.PeriodId == id).ToArray();
        if (found.Length != 1 || periods.Any(p => p.PeriodId != id && p.EndDate >= found[0].StartDate && p.StartDate <= found[0].EndDate))
            throw new InvalidOperationException("Select one unambiguous ledger period in this book.");
        return found[0];
    }

    private ExternalGlPolicyDto EffectivePolicy(ExternalGlReviewScope scope, LedgerAccountingPeriod period)
    {
        var rows = ListPolicies(scope).Where(p => IsCertified(p) && p.EffectiveFrom <= period.StartDate && p.EffectiveThrough >= period.EndDate)
            .ToArray();
        return rows.Length == 1 ? rows[0] : throw new InvalidOperationException("Select a certified mapping covering this entire period.");
    }

    private static void RequirePeriodImport(AccountingSystemImportDetailDto source, LedgerAccountingPeriod period)
    {
        if (source.Summary.PeriodStart != period.StartDate || source.Summary.PeriodEnd != period.EndDate)
            throw new InvalidOperationException("Select a complete import for the exact period dates.");
    }

    private ExternalGlReviewEvidenceDto? OpeningEvidence(ExternalGlReviewScope scope, ExternalGlPeriodReviewDto row,
        AccountingSystemImportDetailDto current, IReadOnlyList<ExternalGlPeriodReviewDto> periods, ExternalGlPolicyDto policy)
    {
        var day = current.Summary.PeriodStart.AddDays(-1);
        var id = row.OpeningImportRevisionId ?? row.Selection.OpeningImportRevisionId ??
            periods.SingleOrDefault(p => p.PeriodEnd == day && p.Status == "Completed")?.ImportRevisionId;
        if (current.Summary.TrialBalanceBasis is null && scope.ProviderId.ToLowerInvariant() is not (TrialBalanceFileSchema.ProviderId or "quickbooks") && row.Selection.OpeningImportRevisionId is null)
            return null;
        var retained = id is null
            ? integration.ImportEvidence(scope).FirstOrDefault(r => r.Revision.PeriodEnd == day && r.Revision.ConnectionId == policy.ConnectionId)
            : integration.ReviewRevision(scope, id);
        if (retained is not null && (retained.Import is null || retained.Revision.PeriodEnd != day
            || retained.Revision.ConnectionId != policy.ConnectionId))
            throw new InvalidOperationException("Opening evidence does not belong to this connection or date.");
        return retained;
    }
}
