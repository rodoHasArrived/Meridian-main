using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ProviderLedgerReconciliationService
{
    /// <summary>
    /// The scheduled comparison's entry point. Its operation id is fixed per account and day, so a
    /// failed attempt must be able to retry against the evidence retained by then: a broker sync that
    /// lands between attempts is newer evidence, not a conflicting request. An operator-supplied
    /// operation id keeps the exact-input rule of <c>RunAsync</c>. A completed result is still
    /// returned unchanged, and every attempt keeps its own retained record.
    /// </summary>
    internal async Task<ProviderLedgerReconciliationDetailDto> RunScheduledAsync(
        Guid accountId,
        ReconciliationBreakQueueScope accessScope,
        ProviderLedgerReconciliationRequestDto request,
        CancellationToken ct = default)
        => await RunAuthorizedAsync(accountId, accessScope, request, rebindFailedInput: true, ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Selects the account balance that may stand for Meridian's own books, together with the as-of
    /// date of the latest retained balance. Brokerage sync, accepted statements and Plaid write the institution's reported
    /// balance into the same history; using one here would compare the institution with itself and
    /// report a match. An independent balance from an earlier date is not substituted, because it
    /// would be compared with a later broker position.
    /// </summary>
    private async Task<(AccountBalanceSnapshotDto? Snapshot, DateOnly? AsOfDate, string? MissingReason)>
        SelectInternalBalanceAsync(Guid accountId, CancellationToken ct)
    {
        var latest = await _fundAccountService.GetLatestBalanceSnapshotAsync(accountId, ct).ConfigureAwait(false);
        if (latest is null)
        {
            return (null, null, "No internal account ledger/balance snapshot exists for this fund account.");
        }

        if (!IsInstitutionReportedBalance(latest.Source))
        {
            return (latest, latest.AsOfDate, null);
        }

        var sameDate = await _fundAccountService
            .GetBalanceHistoryAsync(accountId, latest.AsOfDate, latest.AsOfDate, ct)
            .ConfigureAwait(false);
        var independent = sameDate
            .Where(static snapshot => !IsInstitutionReportedBalance(snapshot.Source))
            .MaxBy(static snapshot => snapshot.RecordedAt);
        return independent is not null
            ? (independent, latest.AsOfDate, null)
            : (null, latest.AsOfDate,
                $"The only account balance retained for {latest.AsOfDate:yyyy-MM-dd} was reported by the institution itself, so it cannot verify the broker. Record an internally derived balance for that date.");
    }

    internal static bool IsInstitutionReportedBalance(string? source)
        => source is not null
            && (source.StartsWith("brokerage-sync:", StringComparison.OrdinalIgnoreCase)
                || StatementBalanceSource.IsStatement(source)
                || ObservedBalanceSource.IsObserved(source)
                || source.StartsWith("Plaid", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True for a posted-ledger line that could not be compared. Without its own blocked check a run
    /// whose posted cash, quantity or cost was never compared would read as reconciled.
    /// </summary>
    private static bool IsUnavailablePostedLedgerLine(ProviderShadowBookComparisonLineDto line)
        => line.Status == ProviderLedgerReconciliationCheckStatusDto.Blocked
            && line.Dimension.StartsWith("posted-ledger-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the last run that evaluated any evidence. A failed attempt becomes the latest detail so
    /// readers see the failure, but it lists no breaks, so aging must not be derived from it.
    /// </summary>
    private async Task<ProviderLedgerReconciliationDetailDto?> GetLatestEvaluatedAsync(
        Guid accountId,
        CancellationToken ct)
    {
        var path = BuildLatestEvaluatedDetailPath(accountId);
        if (!File.Exists(path))
        {
            return await GetLatestAsync(accountId, ct).ConfigureAwait(false);
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer
            .DeserializeAsync<ProviderLedgerReconciliationDetailDto>(stream, JsonOptions, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a candidate raised by a holding, not an event. Its amount is a market value that moves
    /// with every sync, so a new amount does not mean new evidence to review.
    /// </summary>
    private const string PositionEvidenceSource = "provider-position";

    private string BuildLatestEvaluatedDetailPath(Guid accountId)
        => Path.Combine(BuildAccountDirectory(accountId), "latest-evaluated.json");

    /// <summary>
    /// Retains one case for every item and never edits an existing case. A case is bound to its
    /// evidence and close scope, and hard close selects cases by exact as-of date, so a break that
    /// persists into another as-of date, changes amount, or returns after its case was closed gets a
    /// new case beside the earlier one. Reusing the earlier case would hide the break from that close.
    /// </summary>
    private async Task<ProviderCaseworkPersistenceResult> RetainCasesAsync(
        IReconciliationBreakQueueRepository repository,
        ReconciliationBreakQueueScope accessScope,
        IReadOnlyList<ReconciliationBreakQueueItem> items,
        IReadOnlyDictionary<string, Func<DateTimeOffset?, string?>> eventFingerprints,
        CancellationToken ct)
    {
        var retainedCaseIds = new List<string>(items.Count);
        IReadOnlyList<ReconciliationBreakQueueItem>? allCases = null;
        string? conflict = null;
        if (items.Count > 1)
        {
            // Open the cases no earlier run has in one write. The loop below reads each one back and
            // decides everything that depends on retained cases, including ids that occur twice.
            var known = (await repository.GetAllAsync(accessScope, status: null, ct).ConfigureAwait(false))
                .Select(static retained => retained.BreakId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var absent = items.GroupBy(static item => item.BreakId, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() == 1 && !known.Contains(group.Key))
                .Select(static group => new ReconciliationBreakQueueAdmission(group.Single()))
                .ToArray();
            try
            {
                await repository.CreateOrMigrateManyAsync(accessScope, absent, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                // The loop meets the same refusal in its own place, after the items before it.
                _logger.LogDebug(ex, "Opening {CaseCount} provider-ledger cases together was refused; opening them one at a time", absent.Length);
            }
        }

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = item;
            var eventFingerprint = eventFingerprints.GetValueOrDefault(item.BreakId);
            var existing = await repository.GetByIdAsync(accessScope, item.BreakId, ct).ConfigureAwait(false);
            if (existing is not null && !HasEquivalentProviderCaseIdentity(existing, item))
            {
                allCases ??= await repository.GetAllAsync(accessScope, status: null, ct).ConfigureAwait(false);
                candidate = item with { BreakId = $"{item.BreakId}:{item.SourceFingerprint![..16]}" };
                existing = allCases.FirstOrDefault(retained => IsOpenCaseForSameBreak(retained, item, eventFingerprint))
                    ?? await repository.GetByIdAsync(accessScope, candidate.BreakId, ct).ConfigureAwait(false);
                if (existing is not null && IsOpenCaseForSameBreak(existing, item, eventFingerprint))
                {
                    retainedCaseIds.Add(existing.BreakId);
                    continue;
                }
            }

            if (existing is null)
            {
                await repository.CreateIfMissingAsync(accessScope, candidate, ct).ConfigureAwait(false);
                existing = await repository.GetByIdAsync(accessScope, candidate.BreakId, ct).ConfigureAwait(false);
            }

            if (existing is null)
            {
                throw new InvalidOperationException(
                    $"Reconciliation case '{candidate.BreakId}' was not readable after the queue accepted its persistence request.");
            }

            if (!HasEquivalentProviderCaseIdentity(existing, candidate))
            {
                // Keep going: one conflicting case must not leave later breaks without a case.
                conflict ??= $"Existing reconciliation case '{candidate.BreakId}' is bound to different source evidence or accounting scope. Resolve or supersede that case before retaining this run.";
                continue;
            }

            retainedCaseIds.Add(existing.BreakId);
        }

        return new ProviderCaseworkPersistenceResult(
            items.Count,
            retainedCaseIds.Count,
            IsSatisfied: retainedCaseIds.Count == items.Count,
            IsBlocked: conflict is not null,
            retainedCaseIds,
            conflict);
    }

    /// <summary>
    /// An unresolved case for the same break, amounts and exact close scope. A later sync on the same
    /// as-of date changes only the evidence cursor, so the open case already covers it.
    /// </summary>
    private static bool IsOpenCaseForSameBreak(
        ReconciliationBreakQueueItem retained,
        ReconciliationBreakQueueItem item,
        Func<DateTimeOffset?, string?>? eventFingerprint)
        => (retained.BreakId.Equals(item.BreakId, StringComparison.Ordinal)
                || retained.BreakId.StartsWith(item.BreakId + ":", StringComparison.Ordinal))
            && retained.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview
            && HasSameAmounts(retained, item, eventFingerprint)
            && HasEquivalentProviderCaseIdentity(
                retained,
                item with { BreakId = retained.BreakId, SourceFingerprint = retained.SourceFingerprint });

    /// <summary>
    /// Compares both sides of a complete break, not only their difference. A dividend or other event
    /// has no pair and keeps its amounts only in the fingerprint, so it is fingerprinted again as of
    /// the retained case's sync: the two then differ only when the event changed. One link refuses
    /// changed amounts under an accepted event ID, but relinking the account starts a new inbox.
    /// </summary>
    private static bool HasSameAmounts(
        ReconciliationBreakQueueItem retained,
        ReconciliationBreakQueueItem item,
        Func<DateTimeOffset?, string?>? eventFingerprint)
        => retained.Variance == item.Variance
            && (retained.Measures is null || item.Measures is null || item.Measures.All(measure =>
                retained.Measures.Any(other => other.Kind == measure.Kind
                    && other.Expected == measure.Expected
                    && other.Actual == measure.Actual)))
            && (eventFingerprint is null || string.Equals(
                eventFingerprint(retained.LastUpstreamSyncAt),
                retained.SourceFingerprint,
                StringComparison.OrdinalIgnoreCase));
}
