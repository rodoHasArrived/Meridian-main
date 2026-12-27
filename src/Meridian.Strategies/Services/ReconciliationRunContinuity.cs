using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

internal static class ReconciliationRunContinuity
{
    public static IReadOnlyList<ReconciliationRunDetail> UpsertAndNormalize(
        IEnumerable<ReconciliationRunDetail> retainedRuns,
        ReconciliationRunDetail incoming)
    {
        ArgumentNullException.ThrowIfNull(retainedRuns);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(incoming.Summary);
        ArgumentException.ThrowIfNullOrWhiteSpace(incoming.Summary.ReconciliationRunId);
        if (!HasConsistentRows(incoming))
            throw new ArgumentException("Reconciliation rows must have check IDs and match the retained counts.", nameof(incoming));
        ArgumentException.ThrowIfNullOrWhiteSpace(incoming.Summary.RunId);

        // Repositories retain rows newest-first. Preserve that commit order as the tie-breaker when
        // two processes observe the same clock tick; random reconciliation ids must not decide
        // whether a break is currently open or matched.
        var retained = retainedRuns
            .Where(static run => !string.IsNullOrWhiteSpace(run.Summary.ReconciliationRunId))
            .ToArray();
        var runsById = new Dictionary<string, RankedRun>(StringComparer.Ordinal);
        for (var index = 0; index < retained.Length; index++)
        {
            var run = retained[index];
            runsById.TryAdd(
                run.Summary.ReconciliationRunId,
                new RankedRun(run, retained.Length - index));
        }

        var order = retained.Length + 1;
        if (runsById.TryGetValue(incoming.Summary.ReconciliationRunId, out var prior))
        {
            if (prior.Detail.Summary.RunId != incoming.Summary.RunId
                || prior.Detail.Summary.BankEntityId != incoming.Summary.BankEntityId)
                throw new InvalidOperationException("A reconciliation ID cannot move to a different strategy run or bank entity.");

            // An exact retry after an equally dated resolution must not reopen the old break.
            if (prior.Detail.Summary.CreatedAt == incoming.Summary.CreatedAt)
                order = prior.EqualTimestampOrder;
        }
        runsById[incoming.Summary.ReconciliationRunId] = new RankedRun(incoming, order);

        foreach (var normalized in NormalizeHistory(
                     runsById.Values
                         .Where(item => string.Equals(
                             item.Detail.Summary.RunId,
                             incoming.Summary.RunId,
                             StringComparison.Ordinal))
                         .OrderBy(static item => item.Detail.Summary.CreatedAt)
                         .ThenBy(static item => item.EqualTimestampOrder)
                         .ThenBy(static item => item.Detail.Summary.ReconciliationRunId, StringComparer.Ordinal)
                         .Select(static item => item.Detail)))
        {
            var ranked = runsById[normalized.Summary.ReconciliationRunId];
            runsById[normalized.Summary.ReconciliationRunId] = ranked with { Detail = normalized };
        }

        return runsById.Values
            .OrderByDescending(static item => item.Detail.Summary.CreatedAt)
            .ThenByDescending(static item => item.EqualTimestampOrder)
            .ThenByDescending(static item => item.Detail.Summary.ReconciliationRunId, StringComparer.Ordinal)
            .Select(static item => item.Detail)
            .ToArray();
    }

    internal static bool HasConsistentRows(ReconciliationRunDetail detail) =>
        detail.Matches is not null && detail.Breaks is not null
        && detail.Summary.MatchCount == detail.Matches.Count
        && detail.Summary.BreakCount == detail.Breaks.Count
        && detail.Matches.All(static row => !string.IsNullOrWhiteSpace(row?.CheckId))
        && detail.Breaks.All(static row => row is not null && !string.IsNullOrWhiteSpace(row.CheckId)
            && Enum.IsDefined(row.Status)
            && (row.SourceFirstObservedAt is null || row.FirstObservedAt <= row.SourceFirstObservedAt))
        && detail.Summary.OpenBreakCount == detail.Breaks.Count(static row => IsUnresolvedStatus(row.Status));

    private static IReadOnlyList<ReconciliationRunDetail> NormalizeHistory(
        IEnumerable<ReconciliationRunDetail> history)
    {
        var active = new ActiveObservations();
        var normalizedRuns = new List<ReconciliationRunDetail>();

        foreach (var run in history)
        {
            var matches = run.Matches
                .Select(match => NormalizeMatch(match, run.Summary))
                .ToArray();
            foreach (var match in matches)
            {
                active.CloseCompatible(Descriptor(match, run.Summary.HasExplicitCheckScopes));
            }

            var breaks = new List<ReconciliationBreakDto>(run.Breaks.Count);
            foreach (var breakItem in run.Breaks.Select(item => NormalizeBreak(item, run.Summary)))
            {
                var descriptor = Descriptor(breakItem, run.Summary.HasExplicitCheckScopes);
                var compatible = active.FindCompatible(descriptor);
                // Rebuild from observations, never from the previous pass's derived age.
                var source = breakItem.SourceFirstObservedAt ?? breakItem.FirstObservedAt ?? run.Summary.CreatedAt;
                var firstObservedAt = compatible
                    .Select(static item => item.FirstObservedAt)
                    .Append(source)
                    .Min();

                foreach (var observation in compatible)
                {
                    active.Remove(observation);
                }

                var normalizedBreak = breakItem with
                {
                    FirstObservedAt = firstObservedAt,
                    SourceFirstObservedAt = source == firstObservedAt ? null : source
                };
                breaks.Add(normalizedBreak);

                if (IsUnresolvedStatus(normalizedBreak.Status))
                {
                    active.Set(new ActiveObservation(
                        descriptor.Identity,
                        descriptor.CheckKey,
                        descriptor.BankEntityId,
                        descriptor.ExplicitScope,
                        descriptor.SourceScope,
                        descriptor.CorrelationKeys,
                        firstObservedAt));
                }
            }

            normalizedRuns.Add(run with
            {
                Matches = matches,
                Breaks = breaks.ToArray()
            });
        }

        return normalizedRuns;
    }

    private static ReconciliationMatchDto NormalizeMatch(
        ReconciliationMatchDto match,
        ReconciliationRunSummary summary)
    {
        var correlationKeys = EnsureRunCorrelation(match.CorrelationKeys, summary.RunId);
        var bankEntityId = ResolveBankEntity(match.CheckId, match.BankEntityId, summary);
        var identity = ReconciliationLogicalBreakIdentity.Create(
            match.CheckId,
            bankEntityId,
            match.SourceScope,
            correlationKeys);

        return match with
        {
            LogicalBreakIdentity = identity,
            BankEntityId = bankEntityId,
            SourceScope = NormalizeOptionalLowerInvariant(match.SourceScope),
            CorrelationKeys = correlationKeys
        };
    }

    private static ReconciliationBreakDto NormalizeBreak(
        ReconciliationBreakDto breakItem,
        ReconciliationRunSummary summary)
    {
        var correlationKeys = EnsureRunCorrelation(breakItem.CorrelationKeys, summary.RunId);
        var bankEntityId = ResolveBankEntity(breakItem.CheckId, breakItem.BankEntityId, summary);
        var identity = ReconciliationLogicalBreakIdentity.Create(
            breakItem.CheckId,
            bankEntityId,
            breakItem.SourceScope,
            correlationKeys);

        return breakItem with
        {
            LogicalBreakIdentity = identity,
            BankEntityId = bankEntityId,
            SourceScope = NormalizeOptionalLowerInvariant(breakItem.SourceScope),
            CorrelationKeys = correlationKeys
        };
    }

    private static OperationsContinuityCorrelationKeysDto EnsureRunCorrelation(
        OperationsContinuityCorrelationKeysDto? correlationKeys,
        string runId)
    {
        if (correlationKeys is null)
        {
            return new OperationsContinuityCorrelationKeysDto(RunId: runId);
        }

        return correlationKeys with { RunId = runId };
    }

    private static Guid? ResolveBankEntity(string checkId, Guid? itemBankEntityId, ReconciliationRunSummary summary)
    {
        // A legacy source label describes provenance and may say "bank" even on a
        // non-bank check. A newly projected null is a deliberate scope decision.
        if (summary.HasExplicitCheckScopes)
            return itemBankEntityId;

        return ReconciliationCheckMetadata.ForRetainedId(checkId).CountsAsBankBreak
            ? summary.BankEntityId ?? itemBankEntityId
            : itemBankEntityId;
    }

    /// <summary>Trims to null and lower-cases.</summary>
    /// <remarks>
    /// Named for the case folding. It previously shared the name and signature of the plain
    /// trim-to-null helper used in dozens of other files, so the difference was invisible at
    /// the call site even though this one changes the value it returns.
    /// </remarks>
    private static string? NormalizeOptionalLowerInvariant(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static bool IsUnresolvedStatus(ReconciliationBreakStatus status) =>
        status is not ReconciliationBreakStatus.Matched and not ReconciliationBreakStatus.Resolved;

    private static ObservationDescriptor Descriptor(ReconciliationMatchDto match, bool explicitScope) => new(
        match.LogicalBreakIdentity!,
        NormalizeCheckKey(match.CheckId),
        match.BankEntityId,
        explicitScope,
        match.SourceScope,
        match.CorrelationKeys);

    private static ObservationDescriptor Descriptor(ReconciliationBreakDto breakItem, bool explicitScope) => new(
        breakItem.LogicalBreakIdentity!,
        NormalizeCheckKey(breakItem.CheckId),
        breakItem.BankEntityId,
        explicitScope,
        breakItem.SourceScope,
        breakItem.CorrelationKeys);

    private static string NormalizeCheckKey(string checkId) => checkId.Trim().ToLowerInvariant();

    /// <summary>Unresolved observations by identity, with a secondary index by check key.</summary>
    /// <remarks>
    /// A compatible observation always shares the descriptor's check key, so looking one up reads
    /// only the observations of that check instead of every unresolved observation of the run
    /// history. Which observations qualify is unchanged: the exact identity first, otherwise the
    /// single scope-compatible observation of the same check key, and none when that is ambiguous.
    /// </remarks>
    private sealed class ActiveObservations
    {
        private readonly Dictionary<string, ActiveObservation> _byIdentity = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ActiveObservation>> _byCheckKey = new(StringComparer.Ordinal);

        public IReadOnlyList<ActiveObservation> FindCompatible(ObservationDescriptor descriptor)
        {
            if (_byIdentity.TryGetValue(descriptor.Identity, out var exact))
            {
                return [exact];
            }

            if (!_byCheckKey.TryGetValue(descriptor.CheckKey, out var sameCheck))
            {
                return [];
            }

            ActiveObservation? single = null;
            foreach (var item in sameCheck)
            {
                if (!ScopesAreCompatible(item, descriptor))
                {
                    continue;
                }

                // Legacy rows can omit scope. Carry or close them only when the mapping is unambiguous;
                // an unscoped row must never merge incidents from multiple bank entities or cases.
                if (single is not null)
                {
                    return [];
                }

                single = item;
            }

            return single is null ? [] : [single];
        }

        public void CloseCompatible(ObservationDescriptor descriptor)
        {
            foreach (var observation in FindCompatible(descriptor))
            {
                Remove(observation);
            }
        }

        public void Set(ActiveObservation observation)
        {
            if (_byIdentity.TryGetValue(observation.Identity, out var replaced))
            {
                Remove(replaced);
            }

            _byIdentity.Add(observation.Identity, observation);
            if (!_byCheckKey.TryGetValue(observation.CheckKey, out var sameCheck))
            {
                _byCheckKey.Add(observation.CheckKey, sameCheck = []);
            }

            sameCheck.Add(observation);
        }

        public void Remove(ActiveObservation observation)
        {
            if (!_byIdentity.Remove(observation.Identity, out var removed))
            {
                return;
            }

            var sameCheck = _byCheckKey[removed.CheckKey];
            sameCheck.Remove(removed);
            if (sameCheck.Count == 0)
            {
                _byCheckKey.Remove(removed.CheckKey);
            }
        }
    }

    private static bool ScopesAreCompatible(ActiveObservation active, ObservationDescriptor candidate) =>
        (active.BankEntityId == candidate.BankEntityId
            || (!active.ExplicitScope && active.BankEntityId is null)
            || (!candidate.ExplicitScope && candidate.BankEntityId is null))
        && Compatible(active.SourceScope, candidate.SourceScope)
        && Compatible(active.CorrelationKeys?.RunId, candidate.CorrelationKeys?.RunId)
        && Compatible(active.CorrelationKeys?.FundAccountId, candidate.CorrelationKeys?.FundAccountId)
        && Compatible(active.CorrelationKeys?.PortfolioSnapshotId, candidate.CorrelationKeys?.PortfolioSnapshotId)
        && Compatible(active.CorrelationKeys?.LedgerBatchId, candidate.CorrelationKeys?.LedgerBatchId)
        && Compatible(active.CorrelationKeys?.LedgerPostingGroupId, candidate.CorrelationKeys?.LedgerPostingGroupId)
        && Compatible(active.CorrelationKeys?.ReconciliationCaseId, candidate.CorrelationKeys?.ReconciliationCaseId);

    private static bool Compatible(Guid? left, Guid? right) =>
        !left.HasValue || !right.HasValue || left.Value == right.Value;

    private static bool Compatible(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left)
        || string.IsNullOrWhiteSpace(right)
        || string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed record ObservationDescriptor(
        string Identity,
        string CheckKey,
        Guid? BankEntityId,
        bool ExplicitScope,
        string? SourceScope,
        OperationsContinuityCorrelationKeysDto? CorrelationKeys);

    private sealed record ActiveObservation(
        string Identity,
        string CheckKey,
        Guid? BankEntityId,
        bool ExplicitScope,
        string? SourceScope,
        OperationsContinuityCorrelationKeysDto? CorrelationKeys,
        DateTimeOffset FirstObservedAt);

    private sealed record RankedRun(
        ReconciliationRunDetail Detail,
        int EqualTimestampOrder);
}
