using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>Returns only IDs inserted or reopened by this committed scan.</summary>
public interface IIdentifierConflictRecorder
{
    Task<IReadOnlyList<Guid>> RecordAndCollectConflictIdsAsync(SecurityProjectionRecord projection, CancellationToken ct);
}

/// <summary>
/// Detects and resolves golden record conflicts between providers for the same security.
/// </summary>
public interface ISecurityMasterConflictService
{
    /// <summary>Refreshes conflict detection and returns all open conflicts.</summary>
    Task<IReadOnlyList<SecurityMasterConflict>> GetOpenConflictsAsync(CancellationToken ct);

    /// <summary>
    /// Returns the open conflicts already recorded for one security, newest first, without the
    /// full detection refresh (the durable store scans, writes and locks nothing). An identifier claimed by two securities is
    /// returned for both of them. Writes record their own conflicts; only a change that no write
    /// announced waits for the next <see cref="GetOpenConflictsAsync"/>.
    /// </summary>
    Task<IReadOnlyList<SecurityMasterConflict>> GetStoredOpenConflictsAsync(Guid securityId, CancellationToken ct);

    /// <summary>Returns a specific conflict by ID, or null if not found.</summary>
    Task<SecurityMasterConflict?> GetConflictAsync(Guid conflictId, CancellationToken ct);

    /// <summary>Resolves or dismisses a conflict. Returns the updated record, or null if not found.</summary>
    Task<SecurityMasterConflict?> ResolveAsync(ResolveConflictRequest request, CancellationToken ct);

    /// <summary>Conditionally closes exactly the assessed record. Writers without this capability decline bulk updates.</summary>
    Task<SecurityMasterConflict?> ResolveAssessedAsync(SecurityMasterConflict expected, ResolveConflictRequest request, CancellationToken ct)
        => Task.FromResult<SecurityMasterConflict?>(null);

    /// <summary>
    /// Checks a freshly written projection for identifier conflicts with existing securities
    /// and records any newly found conflicts in the in-memory store.
    /// Called automatically after projection writes such as create, amend, import, and rebuild replay.
    /// </summary>
    Task RecordConflictsForProjectionAsync(SecurityProjectionRecord projection, CancellationToken ct);

    /// <summary>
    /// Checks a persisted projection batch with one indexed candidate lookup. Rebuild callers use
    /// this member so conflict detection does not reload the projection universe per record.
    /// </summary>
    async Task RecordConflictsForProjectionsAsync(
        IReadOnlyList<SecurityProjectionRecord> projections,
        CancellationToken ct)
    {
        foreach (var projection in projections)
        {
            await RecordConflictsForProjectionAsync(projection, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Compares the pre-write golden copy against an incoming revision of the same security and
    /// records field-level cross-source conflicts (economic and common terms whose values disagree
    /// between two source systems). Called on amend paths where the previous record is in hand;
    /// same-source revisions record nothing. Conflicts an operator already resolved are preserved.
    /// </summary>
    Task RecordFieldConflictsAsync(SecurityProjectionRecord previous, SecurityProjectionRecord incoming, CancellationToken ct);

    /// <summary>
    /// Reconciles OPEN field conflicts against a projection that has just been DURABLY persisted:
    /// a conflict whose both candidate values the persisted record no longer matches is closed as
    /// Superseded (third-party author) or has its candidate refreshed (a candidate revising its
    /// own value). This runs strictly AFTER the canonical write commits — retiring or refreshing
    /// conflicts from a value the event store might still reject (a stale ExpectedVersion) would
    /// mutate the governed conflict queue for an amendment that never happened.
    /// </summary>
    Task ReconcileOpenFieldConflictsAsync(SecurityProjectionRecord persisted, CancellationToken ct);
}

/// <summary>
/// In-memory conflict detection over the Security Master projection store.
/// Detects identifier ambiguities where multiple providers map the same identifier to
/// different SecurityIds.
/// </summary>
public sealed class SecurityMasterConflictService : ISecurityMasterConflictService, IIdentifierConflictRecorder
{
    // Cause-neutral by design: a conflict leaves the detected set when its claims stop
    // overlapping, but also when an identifier is removed, corrected to another value, or moved
    // to another provider scope — the detector only knows the pair is gone, not why, and the
    // durable audit reason must not assert a cause it cannot distinguish.
    internal const string IdentifierNoLongerDetectedReason =
        "Identifier claims are no longer detected as conflicting; the claims or their validity windows changed.";

    private readonly ISecurityMasterStore _store;
    private readonly ILogger<SecurityMasterConflictService> _logger;
    private readonly ConcurrentDictionary<Guid, SecurityMasterConflict> _conflicts = new();
    private readonly SemaphoreSlim _identifierConflictGate = new(1, 1);

    public SecurityMasterConflictService(
        ISecurityMasterStore store,
        ILogger<SecurityMasterConflictService> logger,
        Meridian.ReferenceData.SecurityMaster.ISecurityAssetProfileCatalog? assetProfileCatalog = null)
    {
        _store = store;
        _logger = logger;
        _assetProfileCatalog = assetProfileCatalog;
    }

    private readonly Meridian.ReferenceData.SecurityMaster.ISecurityAssetProfileCatalog? _assetProfileCatalog;

    private bool WasDecided(Guid id) =>
        _conflicts.TryGetValue(id, out var existing) && existing.Status is "Resolved" or "Dismissed";

    private SecurityMasterConflict KeepDecisionHistory(SecurityMasterConflict candidate) =>
        SecurityMasterConflictDetection.CurrentOccurrence(candidate, WasDecided);

    public async Task<IReadOnlyList<SecurityMasterConflict>> GetOpenConflictsAsync(CancellationToken ct)
    {
        await _identifierConflictGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await _store.LoadAllAsync(ct).ConfigureAwait(false);
            IReadOnlyList<SecurityMasterConflict> detected = SecurityMasterConflictDetection.DetectAll(all, DateTimeOffset.UtcNow)
                .Select(KeepDecisionHistory).ToArray();

            foreach (var conflict in detected)
            {
                _conflicts.AddOrUpdate(
                    conflict.ConflictId,
                    conflict,
                    (_, existing) => IsDetectorSuperseded(existing) ? conflict : existing);
            }

            // Mirrors the durable store: supersession is restricted to the identifier kinds this
            // build reads — a newer node's future-kind row loads its claims as Unknown here and
            // never re-enters the detected set, so its absence is not evidence the pair is gone.
            var detectedIds = detected.Select(static conflict => conflict.ConflictId).ToHashSet();
            foreach (var existing in _conflicts.Values.Where(static conflict =>
                         conflict.Status == "Open"
                         && conflict.ConflictKind == SecurityMasterConflictKinds.IdentifierAmbiguity
                         && SecurityMasterConflictDetection.EvaluableIdentifierConflictFieldPaths.Contains(conflict.FieldPath)))
            {
                if (detectedIds.Contains(existing.ConflictId))
                {
                    continue;
                }

                _conflicts.TryUpdate(existing.ConflictId, existing with
                {
                    Status = "Superseded",
                    ResolvedReason = IdentifierNoLongerDetectedReason,
                    ResolvedAt = DateTimeOffset.UtcNow,
                }, existing);
            }

            if (detected.Count > 0)
            {
                _logger.LogInformation("Detected {Count} identifier conflicts in Security Master", detected.Count);
            }

            return _conflicts.Values
                .Where(c => c.Status == "Open")
                .OrderBy(c => c.DetectedAt)
                .ToList();
        }
        finally
        {
            _identifierConflictGate.Release();
        }
    }

    // This store starts empty in every process, so it must detect before it can answer.
    public async Task<IReadOnlyList<SecurityMasterConflict>> GetStoredOpenConflictsAsync(Guid securityId, CancellationToken ct)
        => (await GetOpenConflictsAsync(ct).ConfigureAwait(false))
            .Where(conflict => Involves(conflict, securityId))
            .OrderByDescending(static conflict => conflict.DetectedAt)
            .ToArray();

    /// <summary>Whether the conflict concerns the security, as its subject or as the other claimant of an identifier.</summary>
    internal static bool Involves(SecurityMasterConflict conflict, Guid securityId)
        => conflict.SecurityId == securityId
            || (conflict.ConflictKind == SecurityMasterConflictKinds.IdentifierAmbiguity
                && string.Equals(conflict.ValueB, securityId.ToString(), StringComparison.OrdinalIgnoreCase));

    public Task<SecurityMasterConflict?> GetConflictAsync(Guid conflictId, CancellationToken ct)
    {
        _conflicts.TryGetValue(conflictId, out var conflict);
        return Task.FromResult(conflict);
    }

    public Task<SecurityMasterConflict?> ResolveAsync(ResolveConflictRequest request, CancellationToken ct)
        => ResolveCoreAsync(request, null, ct);

    public Task<SecurityMasterConflict?> ResolveAssessedAsync(SecurityMasterConflict expected, ResolveConflictRequest request, CancellationToken ct)
        => ResolveCoreAsync(request, expected ?? throw new ArgumentNullException(nameof(expected)), ct);

    private async Task<SecurityMasterConflict?> ResolveCoreAsync(ResolveConflictRequest request, SecurityMasterConflict? expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_conflicts.TryGetValue(request.ConflictId, out var existing) || (expected is not null && existing != expected))
            return null;

        // Only an Open conflict can be resolved. Returning null when the conflict was already
        // resolved or dismissed lets a governed caller detect a concurrent/duplicate decision
        // instead of silently overwriting the first operator's winner.
        if (!string.Equals(existing.Status, "Open", StringComparison.OrdinalIgnoreCase))
            return null;

        await SecurityMasterConflictDetection.RequireIdentityRepairAsync(_store, existing, WasDecided, ct).ConfigureAwait(false);
        var newStatus = request.Resolution.Equals("Dismiss", StringComparison.OrdinalIgnoreCase)
            ? "Dismissed"
            : "Resolved";

        // Capture the winner, resolver, and reason together with the status so the resolution and
        // its chosen winner are persisted in the SAME atomic write as the close. There is no window
        // in which the conflict is closed but the winner is unrecorded.
        var updated = existing with
        {
            Status = newStatus,
            // A dismissal asserts equivalence and chooses no winner (review D3); recording the
            // acknowledged candidate as the winner read as a decision for provider A.
            ResolvedWinnerSource = request.IsDismissal ? null : request.ChosenWinnerSource,
            ResolvedBy = request.ResolvedBy,
            ResolvedReason = request.Reason,
            ResolvedAt = DateTimeOffset.UtcNow,
            PolicyWinnerSource = request.PolicyWinnerSource,
            PolicyRule = request.PolicyRule,
            IsPolicyDeviation = request.IsDismissal ? null : request.IsPolicyDeviation,
        };

        // Atomic compare-and-set: only the first resolver whose snapshot still matches the stored
        // (Open) record wins. A concurrent resolver that lost the race observes null and must not
        // re-apply its decision.
        if (!_conflicts.TryUpdate(request.ConflictId, updated, existing))
            return null;

        _logger.LogInformation(
            "Conflict {ConflictId} for security {SecurityId} {Status} by {ResolvedBy}",
            request.ConflictId, existing.SecurityId, newStatus,
            Regex.Replace(request.ResolvedBy ?? string.Empty, @"[\r\n\p{Cc}\u2028\u2029]+", " "));

        return updated;
    }

    public async Task RecordConflictsForProjectionAsync(SecurityProjectionRecord projection, CancellationToken ct)
        => await RecordConflictsForProjectionsAsync([projection], ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<Guid>> RecordAndCollectConflictIdsAsync(SecurityProjectionRecord projection, CancellationToken ct)
    {
        var openedIds = new List<Guid>();
        await RecordProjectionsAsync([projection], openedIds, ct).ConfigureAwait(false);
        return openedIds;
    }

    public Task RecordConflictsForProjectionsAsync(
        IReadOnlyList<SecurityProjectionRecord> projections,
        CancellationToken ct)
        => RecordProjectionsAsync(projections, null, ct);

    private async Task RecordProjectionsAsync(
        IReadOnlyList<SecurityProjectionRecord> projections,
        List<Guid>? openedIds,
        CancellationToken ct)
    {
        if (projections.Count == 0)
        {
            return;
        }

        await _identifierConflictGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var identifiers = projections.SelectMany(SecurityMasterConflictDetection.IdentityClaims).ToArray();
            var excludedSecurityIds = projections.Select(static projection => projection.SecurityId).ToArray();
            var existingCandidates = await _store
                .FindIdentifierCandidatesAsync(identifiers, excludedSecurityIds, ct)
                .ConfigureAwait(false);
            var candidates = SecurityMasterConflictDetection.DetectForProjections(
                projections,
                existingCandidates,
                DateTimeOffset.UtcNow).Select(KeepDecisionHistory).ToArray();

            int newConflicts = 0;
            foreach (var conflict in candidates)
            {
                if (_conflicts.TryGetValue(conflict.ConflictId, out var existing))
                {
                    if (!IsDetectorSuperseded(existing))
                    {
                        continue;
                    }

                    if (!_conflicts.TryUpdate(conflict.ConflictId, conflict, existing))
                    {
                        continue;
                    }
                }
                else if (!_conflicts.TryAdd(conflict.ConflictId, conflict))
                {
                    continue;
                }

                openedIds?.Add(conflict.ConflictId);
                newConflicts++;
                _logger.LogWarning(
                    "Ingest-time conflict detected: {FieldPath} already assigned to security {ExistingId} (new: {NewId})",
                    conflict.FieldPath, conflict.ValueB, conflict.SecurityId);
            }

            // Mirrors the durable store: a refresh that loaded the pre-amendment universe can
            // have retained a conflict these subjects no longer produce, and this scan is
            // authoritative for every pair touching a subject — on the kinds this build reads
            // (a newer node's future-kind row never re-enters the detected set and is left
            // untouched) — supersede what it did not re-detect instead of leaving the stale row
            // open until the next full refresh.
            var detectedIds = candidates.Select(static conflict => conflict.ConflictId).ToHashSet();
            var subjectIds = excludedSecurityIds.Select(static id => id.ToString()).ToHashSet(StringComparer.Ordinal);
            foreach (var existing in _conflicts.Values.Where(conflict =>
                         conflict.Status == "Open"
                         && conflict.ConflictKind == SecurityMasterConflictKinds.IdentifierAmbiguity
                         && SecurityMasterConflictDetection.EvaluableIdentifierConflictFieldPaths.Contains(conflict.FieldPath)
                         && (subjectIds.Contains(conflict.ValueA) || subjectIds.Contains(conflict.ValueB))
                         && !detectedIds.Contains(conflict.ConflictId)))
            {
                _conflicts.TryUpdate(existing.ConflictId, existing with
                {
                    Status = "Superseded",
                    ResolvedReason = IdentifierNoLongerDetectedReason,
                    ResolvedAt = DateTimeOffset.UtcNow,
                }, existing);
            }

            if (newConflicts > 0)
            {
                _logger.LogInformation(
                    "Recorded {Count} new identifier conflict(s) for {SecurityCount} security projection(s)",
                    newConflicts, projections.Count);
            }
        }
        finally
        {
            _identifierConflictGate.Release();
        }
    }

    private static bool IsDetectorSuperseded(SecurityMasterConflict conflict)
        => string.Equals(conflict.Status, "Superseded", StringComparison.Ordinal)
           && string.Equals(conflict.ConflictKind, SecurityMasterConflictKinds.IdentifierAmbiguity, StringComparison.Ordinal)
           && string.Equals(conflict.ResolvedReason, IdentifierNoLongerDetectedReason, StringComparison.Ordinal)
           && conflict.ResolvedBy is null
           && conflict.ResolvedWinnerSource is null;

    public Task RecordFieldConflictsAsync(SecurityProjectionRecord previous, SecurityProjectionRecord incoming, CancellationToken ct)
    {
        var candidates = SecurityMasterConflictDetection.DetectFieldConflicts(
            previous, incoming, DateTimeOffset.UtcNow, assetProfileCatalog: _assetProfileCatalog);

        int newConflicts = 0;
        foreach (var conflict in candidates)
        {
            // Only record if not already tracked with a non-Open status (operator resolutions win).
            if (_conflicts.TryGetValue(conflict.ConflictId, out var existing) && existing.Status != "Open")
                continue;

            _conflicts[conflict.ConflictId] = conflict;
            newConflicts++;

            _logger.LogWarning(
                "Cross-source field conflict on {FieldPath} for security {SecurityId}: {SourceA}='{ValueA}' vs {SourceB}='{ValueB}'",
                conflict.FieldPath, conflict.SecurityId, conflict.ProviderA, conflict.ValueA, conflict.ProviderB, conflict.ValueB);
        }

        if (newConflicts > 0)
            _logger.LogInformation(
                "Recorded {Count} new field conflict(s) for security {SecurityId}",
                newConflicts, incoming.SecurityId);

        return Task.CompletedTask;
    }

    public Task ReconcileOpenFieldConflictsAsync(SecurityProjectionRecord persisted, CancellationToken ct)
    {
        // A DURABLY persisted write that replaces BOTH recorded candidate values makes an open
        // field conflict obsolete: it can never resolve to either source (the durable store's
        // resolution guard rejects a winner whose value the record no longer carries), so leaving
        // it Open surfaces an actionable-looking queue row whose resolution flow cannot complete.
        // WHO authored the write decides the outcome: a CANDIDATE author is revising its own
        // value — the disagreement is still live, so its recorded candidate refreshes and the
        // conflict stays open — while a third-party author replaced both candidates and the
        // conflict closes as Superseded, recording why, without fabricating a winner or field
        // provenance. This runs only AFTER the canonical write commits, never against a value the
        // event store might still reject.
        var persistedSource = SecurityMasterProvenanceReader.Read(persisted.Provenance).SourceSystem;
        foreach (var (conflictId, existing) in _conflicts)
        {
            if (existing.SecurityId != persisted.SecurityId
                || !string.Equals(existing.Status, "Open", StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(existing.ConflictKind, SecurityMasterConflictKinds.EconomicTermMismatch, StringComparison.Ordinal)
                    && !string.Equals(existing.ConflictKind, SecurityMasterConflictKinds.CommonTermMismatch, StringComparison.Ordinal)))
            {
                continue;
            }

            var persistedValue = SecurityMasterConflictDetection.ReadComparableFieldValue(persisted, existing.FieldPath, _assetProfileCatalog);
            var declaredFieldType = SecurityMasterConflictDetection.ResolveDeclaredFieldTypeForPath(persisted, existing.FieldPath, _assetProfileCatalog);
            if (!SecurityMasterConflictDetection.FieldConflictIsObsolete(existing, persistedValue, declaredFieldType))
            {
                continue;
            }

            if (SecurityMasterConflictDetection.TryMatchCandidateProvider(existing, persistedSource, out var revisesProviderA))
            {
                // COALESCE before refreshing: pre-persist detection may already have opened a
                // newer conflict for this field and provider pair carrying the live values.
                // Refreshing this row too would surface TWO independently resolvable queue
                // entries for one disagreement — the older row closes into the newer one.
                var newerDuplicate = _conflicts.Values.FirstOrDefault(other =>
                    other.ConflictId != existing.ConflictId
                    && other.SecurityId == existing.SecurityId
                    && string.Equals(other.Status, "Open", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(other.FieldPath, existing.FieldPath, StringComparison.Ordinal)
                    && SecurityMasterConflictDetection.SameProviderPair(other, existing));
                if (newerDuplicate is not null)
                {
                    var coalesced = existing with
                    {
                        Status = "Superseded",
                        ResolvedBy = "system:canonical-write",
                        ResolvedReason =
                            $"Coalesced into conflict '{newerDuplicate.ConflictId:D}': the same providers dispute " +
                            $"'{existing.FieldPath}' with refreshed candidate values recorded there.",
                        ResolvedAt = DateTimeOffset.UtcNow,
                    };
                    if (_conflicts.TryUpdate(conflictId, coalesced, existing))
                    {
                        _logger.LogInformation(
                            "Coalesced open field conflict {ConflictId} into {DuplicateId} ({FieldPath}) for security {SecurityId}.",
                            conflictId, newerDuplicate.ConflictId, existing.FieldPath, existing.SecurityId);
                    }

                    continue;
                }

                var refreshed = revisesProviderA
                    ? existing with { ValueA = persistedValue! }
                    : existing with { ValueB = persistedValue! };
                if (_conflicts.TryUpdate(conflictId, refreshed, existing))
                {
                    _logger.LogInformation(
                        "Refreshed candidate {Provider} on open field conflict {ConflictId} ({FieldPath}) for security {SecurityId}: the candidate revised its own value.",
                        revisesProviderA ? existing.ProviderA : existing.ProviderB,
                        conflictId, existing.FieldPath, existing.SecurityId);
                }

                continue;
            }

            // An UNKNOWN author must never retire a real disagreement on guesswork.
            if (string.Equals(persistedSource, SecurityMasterProvenanceReader.UnknownSource, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var superseded = existing with
            {
                Status = "Superseded",
                ResolvedBy = "system:canonical-write",
                ResolvedReason =
                    $"A later canonical write persisted '{persistedValue}' for '{existing.FieldPath}', which matches " +
                    $"neither recorded candidate ('{existing.ProviderA}'='{existing.ValueA}', '{existing.ProviderB}'='{existing.ValueB}').",
                ResolvedAt = DateTimeOffset.UtcNow,
            };
            if (_conflicts.TryUpdate(conflictId, superseded, existing))
            {
                _logger.LogInformation(
                    "Superseded obsolete field conflict {ConflictId} on {FieldPath} for security {SecurityId}: canonical write replaced both candidates.",
                    conflictId, existing.FieldPath, existing.SecurityId);
            }
        }

        return Task.CompletedTask;
    }
}
