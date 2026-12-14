using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Meridian.Execution.Logging;
using Meridian.Execution.Sdk;
using Meridian.Execution.Serialization;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution.Services;

/// <summary>
/// Location of the durable governed-approval queue snapshot.
/// </summary>
/// <param name="SnapshotPath">Durable queue snapshot location.</param>
/// <param name="MaxRetainedEntries">Cap on retained entries; only RESOLVED entries are ever trimmed.</param>
/// <param name="MaxUnresolvedEntries">
/// Cap on entries still awaiting a decision. Unresolved entries are never trimmed — an
/// escalation an operator has not acted on must not silently disappear — so without this
/// bound a strategy that keeps entering the escalation band grows the queue, its snapshot,
/// and the pre-trade latency of every subsequent park without limit. New parks are refused
/// at the cap, which the enforced validator turns into a plain rejection.
/// </param>
public sealed record RiskEscalationQueueOptions(
    string SnapshotPath,
    int MaxRetainedEntries = 500,
    int MaxUnresolvedEntries = 250)
{
    public static RiskEscalationQueueOptions Default { get; } = new(
        Path.Combine(AppContext.BaseDirectory, "data", "execution", "risk-escalations", "escalations.json"));
}

/// <summary>
/// Governed-approval queue for risk escalations: the enforced pre-trade validator parks
/// escalated orders here instead of hard-rejecting them, operators approve or deny with an
/// audited actor and reason, and an approval releases exactly one resubmission of the
/// original order through the same risk gate. Metadata key
/// <see cref="ApprovalMetadataKey"/> carries the one-shot approval token; consumption
/// verifies the resubmitted order matches the full parked order fingerprint (every
/// routing- and payoff-relevant field) so an approval can never release a different
/// executable order than the risk desk reviewed. Queue transitions persist atomically so
/// parked decisions and armed approvals survive process restarts.
/// </summary>
public sealed class RiskEscalationQueueService : IRiskEscalationQueue, IAsyncDisposable
{
    /// <summary>Order-metadata key carrying the escalation id(s) of granted governed approvals.</summary>
    public const string ApprovalMetadataKey = "riskEscalationId";

    /// <summary>
    /// Separator for the approval token set. An order breaching several escalation-capable
    /// rules carries one token per granted decision.
    /// </summary>
    public const string TokenSeparator = ",";

    /// <summary>
    /// Order-metadata key carrying the incremental notional an amendment adds. Quantity
    /// stays the full amended quantity so position limits evaluate the real post-amendment
    /// position, while notional-based rules measure only the exposure being added (the
    /// snapshot already reserves the working order at its current size).
    /// </summary>
    public const string IncrementalNotionalMetadataKey = RiskEscalationMetadata.IncrementalNotionalMetadataKey;

    /// <summary>
    /// Order-metadata flag marking a probe evaluation: the rules should decide, but an
    /// escalation must not park a queue entry. Amendment validation uses this, since an
    /// escalated amendment could never be released as a modification and would leave an
    /// unusable approval behind.
    /// </summary>
    public const string EvaluationOnlyMetadataKey = RiskEscalationMetadata.EvaluationOnlyMetadataKey;

    /// <summary>
    /// Order-metadata key carrying the original submitting operator across a chained
    /// release. The <c>actor</c> key on a release names the operator performing the
    /// release — it feeds <see cref="RiskEscalationEntry.ReleasedBy"/> and the
    /// consumption-time segregation check — so it cannot also carry the submitter.
    /// Without this key, a re-park during a chained release would record the previous
    /// stage's approver as the escalation's actor: the original submitter could then
    /// approve a later stage of their own order, while the independent approver would
    /// be refused as a false self-release.
    /// </summary>
    public const string SubmitterMetadataKey = "riskSubmitter";

    private readonly ConcurrentDictionary<string, RiskEscalationEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _entryOrder = new();
    private readonly ExecutionAuditTrailService? _auditTrail;
    private readonly ILogger<RiskEscalationQueueService> _logger;
    private readonly RiskEscalationQueueOptions _options;
    private readonly Lock _resolveLock = new();
    private readonly ConcurrentDictionary<Task, byte> _pendingAuditWrites = new();

    // Typed authority the OMS stages for an order while its risk validation runs, keyed by client
    // order id, so a park during that validation retains the authority in the same durable write
    // as the entry itself.
    private readonly ConcurrentDictionary<string, OrderSubmissionAuthorityRecord> _stagedAuthority = new(StringComparer.Ordinal);

    public RiskEscalationQueueService(
        ILogger<RiskEscalationQueueService> logger,
        ExecutionAuditTrailService? auditTrail = null,
        RiskEscalationQueueOptions? options = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _auditTrail = auditTrail;
        _options = options ?? RiskEscalationQueueOptions.Default;
        LoadSnapshot();
    }

    /// <summary>
    /// Parks <paramref name="request"/> for governed approval and returns the queue entry.
    /// </summary>
    public RiskEscalationEntry Park(
        OrderRequest request,
        string reason,
        string? ruleName = null,
        string? actor = null,
        string? runId = null,
        string? correlationId = null,
        IReadOnlyList<RiskEscalationEntry>? consumedApprovals = null) =>
        ParkCore(request, reason, ruleName, actor, runId, correlationId, consumedApprovals, null);

    internal RiskEscalationEntry ParkPermissionException(OrderRequest request, string reason, string actor,
        string? runId, string? correlationId, AccountPermissionOverrideScope scope) =>
        ParkCore(request, reason, "Account permissions", actor, runId, correlationId, null, scope);

    private RiskEscalationEntry ParkCore(OrderRequest request, string reason, string? ruleName, string? actor,
        string? runId, string? correlationId, IReadOnlyList<RiskEscalationEntry>? consumedApprovals,
        AccountPermissionOverrideScope? permissionOverride)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Freeze the request: Metadata and Legs are read-only interfaces, not immutable
        // values, so retaining the caller's references would let an in-process caller
        // mutate the parked order after approval and have the release fingerprint —
        // which compares against these same objects — accept the altered order.
        var frozen = FreezeRequest(request);
        // A chained release re-parks with metadata["actor"] naming the releasing
        // approver; the retained submitter — stamped by the release endpoint, or taken
        // from the approvals this very validation consumed when a direct token-carrying
        // resubmission escalated again — is the identity the segregation-of-duties
        // checks must bind to. Persisting it on the frozen request makes the entry
        // self-describing across restarts and origin trimming.
        var submitter = ResolveSubmitter(frozen, actor, consumedApprovals);
        if (!string.IsNullOrWhiteSpace(submitter) && ReadLinkedApprovalIds(frozen).Count > 0)
        {
            frozen = StampRetainedSubmitter(frozen, submitter);
        }

        var entry = new RiskEscalationEntry(
            EscalationId: Guid.NewGuid().ToString("N"),
            Request: frozen,
            Reason: string.IsNullOrWhiteSpace(reason) ? "Escalated for governed approval." : reason,
            RuleName: ruleName,
            PermissionOverride: permissionOverride,
            Actor: submitter,
            RunId: runId,
            CorrelationId: correlationId,
            ParkedAt: DateTimeOffset.UtcNow,
            Status: RiskEscalationStatus.PendingApproval,
            SubmitterProvenance: "parked",
            // The authority the OMS staged for this order, persisted with the entry, so no window
            // exists in which a parked typed order has no retained authority.
            Authority: request.ClientOrderId is { } stagedOrderId
                && _stagedAuthority.TryGetValue(stagedOrderId, out var stagedAuthority)
                ? stagedAuthority
                : null);

        lock (_resolveLock)
        {
            // Backpressure, not silent loss: refusing the park is a rejection the submitter
            // sees, while trimming an unresolved entry would delete a governed decision an
            // operator can still act on.
            var unresolved = _entries.Values.Count(static existing =>
                existing.Status is RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved);
            if (_options.MaxUnresolvedEntries > 0 && unresolved >= _options.MaxUnresolvedEntries)
            {
                _logger.LogError(
                    "Governed approval queue is full at {Unresolved} unresolved escalation(s); refusing to park another order",
                    unresolved);
                throw new InvalidOperationException(
                    $"The governed approval queue already holds {unresolved} unresolved escalation(s); "
                    + "the order was not parked. Resolve pending approvals before submitting more.");
            }

            _entries[entry.EscalationId] = entry;
            _entryOrder.Enqueue(entry.EscalationId);
            TrimRetainedEntries();
            // Strict: an escalation the operator can see and act on must survive a restart.
            // A park that only lived in memory would hand out an escalation id, audit it,
            // and then silently vanish on the next deployment while the submitter believes
            // the order is awaiting a decision.
            if (!TryPersistSnapshotLocked())
            {
                _entries.TryRemove(entry.EscalationId, out _);
                // Drop the ordering node too. A prolonged storage failure would otherwise
                // leave one unreachable node per rejected park, and because _entries.Count
                // never rises, trimming never reclaims them.
                RemoveFromEntryOrder(entry.EscalationId);
                _logger.LogError(
                    "Escalation {EscalationId} rolled back: the parked order could not be durably persisted",
                    entry.EscalationId);
                throw new InvalidOperationException(
                    "The escalation could not be durably persisted; the order was not parked for approval.");
            }
        }

        // Order details stay out of the log; the audit entry and the persisted queue
        // snapshot retain the full context under governed storage.
        _logger.LogWarning(
            "Escalation {EscalationId} parked for governed approval by rule {RuleName}",
            entry.EscalationId,
            ruleName ?? "unknown");

        RecordAudit(
            action: "OrderParkedForApproval",
            outcome: "Parked",
            entry: entry,
            message: $"Order parked for governed approval: {entry.Reason}");

        return entry;
    }

    /// <summary>
    /// Deep-copies the mutable collections on an order request so the retained escalation
    /// cannot be altered after the risk desk reviewed it.
    /// </summary>
    private static OrderRequest FreezeRequest(OrderRequest request) => request with
    {
        Metadata = request.Metadata is null
            ? null
            : new Dictionary<string, string>(request.Metadata, StringComparer.OrdinalIgnoreCase),
        Legs = request.Legs is null ? null : request.Legs.ToArray()
    };

    /// <summary>
    /// Atomically claims an approved entry for release. Two concurrent approve requests on
    /// the same entry would otherwise both submit the retained order; the first can fill
    /// and free its client order id before the second reaches the OMS, letting the second
    /// park a fresh escalation for an order that already executed. Returns false when the
    /// entry is not approved or a release is already in flight.
    /// </summary>
    public bool TryBeginRelease(string escalationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(escalationId);

        lock (_resolveLock)
        {
            if (!_entries.TryGetValue(escalationId, out var entry) ||
                entry.Status != RiskEscalationStatus.Approved ||
                entry.ReleaseInFlight)
            {
                return false;
            }

            _entries[escalationId] = entry with { ReleaseInFlight = true };
            return true;
        }
    }

    /// <summary>Clears a release claim that did not result in a released order.</summary>
    public void EndRelease(string escalationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(escalationId);

        lock (_resolveLock)
        {
            if (_entries.TryGetValue(escalationId, out var entry) && entry.ReleaseInFlight)
            {
                _entries[escalationId] = entry with { ReleaseInFlight = false };
            }
        }
    }

    /// <summary>
    /// Returns every entry that can still route an order — awaiting approval or approved
    /// and not yet released — oldest first. Used to rebuild the client-order-id
    /// reservations a restarted host would otherwise lose while this durable queue keeps
    /// the escalations themselves.
    /// </summary>
    public IReadOnlyList<RiskEscalationEntry> GetUnresolved()
    {
        lock (_resolveLock)
            return _entries.Values.Where(IsUnresolved).OrderBy(static entry => entry.ParkedAt).ToArray();
    }

    /// <summary>Returns entries awaiting approval, oldest first.</summary>
    public IReadOnlyList<RiskEscalationEntry> GetPending()
    {
        lock (_resolveLock)
            return _entries.Values.Where(static entry => entry.Status == RiskEscalationStatus.PendingApproval)
                .OrderBy(static entry => entry.ParkedAt).ToArray();
    }

    /// <summary>
    /// Returns recent entries newest first. Unresolved entries (pending or armed
    /// approvals) are always included regardless of age — an old escalation that still
    /// needs a decision must never scroll out of the only queue listing — while terminal
    /// Denied/Released history fills whatever remains of the <paramref name="take"/> window.
    /// </summary>
    public IReadOnlyList<RiskEscalationEntry> GetRecent(int take = 50)
    {
        RiskEscalationEntry[] snapshot;
        lock (_resolveLock)
            snapshot = _entries.Values.ToArray();
        var unresolved = snapshot
            .Where(static entry => entry.Status is RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved)
            .ToArray();
        var historyBudget = Math.Max(0, Math.Max(1, take) - unresolved.Length);
        var history = snapshot
            .Where(static entry => entry.Status is not RiskEscalationStatus.PendingApproval and not RiskEscalationStatus.Approved)
            .OrderByDescending(static entry => entry.ParkedAt)
            .Take(historyBudget);

        return unresolved
            .Concat(history)
            .OrderByDescending(static entry => entry.ParkedAt)
            .ToArray();
    }

    /// <summary>Returns the entry with <paramref name="escalationId"/>, or null.</summary>
    public RiskEscalationEntry? TryGet(string escalationId)
    {
        // Reservations must never observe a withdrawal or release that later rolls back.
        lock (_resolveLock)
            return _entries.GetValueOrDefault(escalationId);
    }

    /// <summary>
    /// Stages the typed authority an order is being submitted under while its risk validation
    /// runs. A park of that order (by client order id) during validation retains the authority in
    /// the entry's own durable write. Dispose the result when validation ends.
    /// </summary>
    internal IDisposable StageAuthority(string clientOrderId, OrderSubmissionAuthorityRecord authority)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientOrderId);
        ArgumentNullException.ThrowIfNull(authority);
        _stagedAuthority[clientOrderId] = authority;
        return new StagedAuthority(_stagedAuthority, clientOrderId, authority);
    }

    private sealed class StagedAuthority(
        ConcurrentDictionary<string, OrderSubmissionAuthorityRecord> staged,
        string clientOrderId,
        OrderSubmissionAuthorityRecord authority) : IDisposable
    {
        public void Dispose() => staged.TryRemove(KeyValuePair.Create(clientOrderId, authority));
    }

    /// <summary>
    /// Retains the typed authority a parked order was submitted under, so its release is judged
    /// by that authority. Attaches once, only to a pending entry, and only when the snapshot can be
    /// persisted; otherwise the entry is left unchanged and its release stays on the untyped path,
    /// which refuses live orders.
    /// </summary>
    /// <returns>True when the authority is attached and durably retained.</returns>
    public bool TryAttachAuthority(string escalationId, OrderSubmissionAuthorityRecord authority)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(escalationId);
        ArgumentNullException.ThrowIfNull(authority);
        lock (_resolveLock)
        {
            if (!_entries.TryGetValue(escalationId, out var entry)
                || entry.Status != RiskEscalationStatus.PendingApproval
                || entry.Authority is not null)
            {
                return false;
            }

            _entries[escalationId] = entry with { Authority = authority };
            if (!TryPersistSnapshotLocked())
            {
                _entries[escalationId] = entry;
                _logger.LogError(
                    "Typed authority for escalation {EscalationId} was not retained: the snapshot could not be persisted",
                    escalationId);
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Approves a pending escalation, arming a one-shot release of the parked order.
    /// Returns the updated entry, or <see langword="null"/> when the entry does not exist
    /// or is no longer pending.
    /// </summary>
    public RiskEscalationEntry? Approve(string escalationId, string actor, string? reason = null)
        => Resolve(escalationId, RiskEscalationStatus.Approved, actor, reason);

    /// <summary>
    /// Denies a pending escalation. Returns the updated entry, or <see langword="null"/>
    /// when the entry does not exist or is no longer pending.
    /// </summary>
    public RiskEscalationEntry? Deny(string escalationId, string actor, string? reason = null)
        => Resolve(escalationId, RiskEscalationStatus.Denied, actor, reason);

    /// <summary>
    /// Consumes a one-shot governed approval carried on <paramref name="request"/> metadata.
    /// Returns the released entry only when the token references an approved, unreleased
    /// entry whose full order fingerprint matches the resubmitted order; the entry then
    /// transitions to <see cref="RiskEscalationStatus.Released"/>. The release commits
    /// durably before it is honored: if the snapshot cannot be persisted the in-memory
    /// transition rolls back and consumption fails closed, so a restart can never reload a
    /// stale approved token for an order that already routed.
    /// </summary>
    public RiskEscalationEntry? TryConsumeApproval(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return TryConsumeApprovals(request).FirstOrDefault();
    }

    /// <summary>
    /// Consumes every governed approval carried on <paramref name="request"/> metadata. An
    /// order that breaches several escalation-capable rules accumulates one token per
    /// granted decision (the token value is a delimited set), and all of them must be
    /// honored in a single evaluation — otherwise each release satisfies one rule while
    /// re-parking another and the order can never route despite every decision being
    /// granted. Each token is still one-shot and fingerprint-bound individually.
    /// </summary>
    public IReadOnlyList<RiskEscalationEntry> TryConsumeApprovals(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Metadata is null ||
            !request.Metadata.TryGetValue(ApprovalMetadataKey, out var tokenValue) ||
            string.IsNullOrWhiteSpace(tokenValue))
        {
            return [];
        }

        var released = new List<RiskEscalationEntry>();
        foreach (var escalationId in SplitTokens(tokenValue))
        {
            if (TryConsumeSingleApproval(request, escalationId) is { } entry)
            {
                released.Add(entry);
            }
        }

        return released;
    }

    /// <summary>Splits a governed-approval token value into its individual escalation ids.</summary>
    public static IReadOnlyList<string> SplitTokens(string? tokenValue) =>
        string.IsNullOrWhiteSpace(tokenValue)
            ? []
            : tokenValue.Split(TokenSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Joins escalation ids into a single governed-approval token value.</summary>
    public static string JoinTokens(IEnumerable<string> escalationIds) =>
        RiskEscalationMetadata.JoinTokens(escalationIds);

    internal bool CarriesPermissionApproval(OrderRequest request)
    {
        lock (_resolveLock)
            return ReadLinkedApprovalIds(request).Any(id => _entries.GetValueOrDefault(id)?.PermissionOverride is not null);
    }

    // Capture the operator's claim before risk validation consumes any linked risk approvals.
    internal RiskEscalationEntry? GetClaimedRelease(OrderRequest request, OrderSubmissionAuthority authority)
    {
        if (authority.Origin != OrderCommandOrigin.EscalationRelease || authority.ReleasedFrom is null)
            return null;

        lock (_resolveLock)
            return ReadLinkedApprovalIds(request).Select(id => _entries.GetValueOrDefault(id)).FirstOrDefault(entry =>
                entry is { ReleaseInFlight: true, Status: RiskEscalationStatus.Approved } &&
                entry.Authority == authority.ReleasedFrom.ToRecord() && FingerprintMatches(entry.Request, request));
    }

    internal RiskEscalationEntry? ConsumePermissionException(OrderRequest request, RiskEscalationEntry? claim,
        string? consumedRiskApprovals, AccountPermissionOverrideScope scope, string? currentReason)
    {
        if (claim is null)
            return null;

        lock (_resolveLock)
        {
            var current = _entries.GetValueOrDefault(claim.EscalationId);
            if (current is null)
                return null;

            // A later rule may have parked the same request during a prior release attempt.
            // Its own approved, claimed release may carry the original permission token.
            var allowedIds = current.PermissionOverride is not null && current.ReleaseInFlight
                ? new[] { current.EscalationId }
                : current.Status == RiskEscalationStatus.Released && SplitTokens(consumedRiskApprovals).Contains(current.EscalationId)
                    ? ReadLinkedApprovalIds(current.Request) : [];
            foreach (var id in ReadLinkedApprovalIds(request).Intersect(allowedIds))
            {
                if (_entries.GetValueOrDefault(id) is { } entry && entry.PermissionOverride == scope &&
                    entry.Request.SecurityId == request.SecurityId && entry.Request.SessionIntent == request.SessionIntent &&
                    (currentReason is null || string.Equals(currentReason, entry.Reason, StringComparison.Ordinal)) &&
                    TryConsumeSingleApproval(request, id, scope) is { } released)
                    return released;
            }
        }
        return null;
    }

    private RiskEscalationEntry? TryConsumeSingleApproval(OrderRequest request, string escalationId,
        AccountPermissionOverrideScope? scope = null)
    {
        lock (_resolveLock)
        {
            if (!_entries.TryGetValue(escalationId, out var entry) ||
                entry.Status != RiskEscalationStatus.Approved || entry.PermissionOverride != scope)
            {
                return null;
            }

            if (!FingerprintMatches(entry.Request, request))
            {
                _logger.LogWarning(
                    "Governed approval {EscalationId} rejected: the resubmitted order does not match the parked order fingerprint",
                    entry.EscalationId);
                return null;
            }

            string? releaseActor = null;
            request.Metadata?.TryGetValue("actor", out releaseActor);

            // Segregation of duties applies to the release, not just the decision. An
            // approval recorded without releasing leaves the entry armed, and the submitter
            // already learned its escalation id from their own parked response — so they can
            // resubmit the order carrying that token and route it themselves, bypassing the
            // approval endpoint's self-submitter check. The token proves a decision was
            // granted; it does not make the holder eligible to act on it.
            if (!string.IsNullOrWhiteSpace(releaseActor) &&
                !string.IsNullOrWhiteSpace(entry.Actor) &&
                string.Equals(releaseActor.Trim(), entry.Actor.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Governed approval {EscalationId} rejected: the order's own submitter cannot release it",
                    entry.EscalationId);
                return null;
            }

            var released = entry with
            {
                Status = RiskEscalationStatus.Released,
                ReleaseInFlight = false,
                ReleasedBy = string.IsNullOrWhiteSpace(releaseActor) ? entry.ResolvedBy : releaseActor,
                ReleasedAt = DateTimeOffset.UtcNow
            };
            _entries[escalationId] = released;
            if (!TryPersistSnapshotLocked())
            {
                _entries[escalationId] = entry;
                _logger.LogError(
                    "Governed approval {EscalationId} not consumed: the release could not be durably persisted",
                    entry.EscalationId);
                return null;
            }

            RecordAudit(
                action: "ParkedOrderReleased",
                outcome: "Released",
                entry: released,
                message: $"Governed approval by {released.ResolvedBy ?? "operator"} consumed; order released to the risk gate by {released.ReleasedBy ?? "operator"}.");

            return released;
        }
    }

    /// <summary>
    /// Re-arms a released approval whose order did not route (a later hard rule rejected
    /// it), restoring the entry to <see cref="RiskEscalationStatus.Approved"/> so the
    /// operator's decision remains retryable once the blocking condition clears. Only a
    /// caller that observed the failed release may restore, and only from Released.
    /// </summary>
    public bool TryRestoreApproval(string escalationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(escalationId);

        lock (_resolveLock)
        {
            if (!_entries.TryGetValue(escalationId, out var entry) ||
                entry.Status != RiskEscalationStatus.Released)
            {
                return false;
            }

            var restored = entry with { Status = RiskEscalationStatus.Approved };
            _entries[escalationId] = restored;
            if (!TryPersistSnapshotLocked())
            {
                // Fail closed: without a durable restore the release stays consumed.
                _entries[escalationId] = entry;
                return false;
            }

            RecordAudit(
                action: "ParkedOrderReleaseReverted",
                outcome: "Approved",
                entry: restored,
                message: "Release did not route (a later rule rejected the order); the approval is re-armed.");

            return true;
        }
    }

    /// <summary>
    /// Withdraws an escalation whose order can no longer be routed — the submitter
    /// cancelled it, or the run that owned it ended. Unlike <see cref="Deny"/> this also
    /// resolves an entry an operator already <see cref="RiskEscalationStatus.Approved"/>,
    /// because an approval that has not been released is still only a permission: the
    /// order behind it is gone. A release already in flight is left alone — that order is
    /// on its way to the broker and only its own outcome may resolve the entry. Returns
    /// null when there was nothing withdrawable, so callers can fail closed rather than
    /// reporting a cancellation the queue never accepted.
    /// </summary>
    public RiskEscalationEntry? Withdraw(string escalationId, string actor, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(escalationId);
        actor = string.IsNullOrWhiteSpace(actor) ? "operator" : actor.Trim();
        lock (_resolveLock)
        {
            if (!_entries.TryGetValue(escalationId, out var entry) || !IsUnresolved(entry))
            {
                return null;
            }

            var chain = FindWithdrawalChain(entry);
            if (chain.Any(static candidate => candidate.ReleaseInFlight))
                return null;

            var resolvedAt = DateTimeOffset.UtcNow;
            foreach (var original in chain)
            {
                _entries[original.EscalationId] = original with
                {
                    Status = RiskEscalationStatus.Denied,
                    ResolvedBy = actor,
                    ResolutionReason = reason,
                    ResolvedAt = resolvedAt
                };
            }

            if (!TryPersistSnapshotLocked())
            {
                foreach (var original in chain)
                    _entries[original.EscalationId] = original;

                throw new InvalidOperationException("The escalation withdrawal could not be durably persisted.");
            }

            foreach (var original in chain)
                RecordResolution(_entries[original.EscalationId], actor);

            return _entries[escalationId];
        }
    }

    private IReadOnlyList<RiskEscalationEntry> FindWithdrawalChain(RiskEscalationEntry entry)
    {
        var candidates = _entries.Values.Where(candidate => IsUnresolved(candidate)
                && string.Equals(entry.Actor, candidate.Actor, StringComparison.OrdinalIgnoreCase)
                && FingerprintMatches(entry.Request, candidate.Request))
            .Select(candidate => (Entry: candidate, Links: ReadLinkedApprovalIds(candidate.Request)))
            .ToArray();
        var chain = new List<RiskEscalationEntry> { entry };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.EscalationId };

        // Follow links in both directions so withdrawing an earlier approval also
        // retires a later pending decision for the same immutable order.
        for (var index = 0; index < chain.Count; index++)
        {
            var current = chain[index];
            var currentLinks = ReadLinkedApprovalIds(current.Request);
            foreach (var (candidate, links) in candidates)
            {
                if ((currentLinks.Contains(candidate.EscalationId, StringComparer.OrdinalIgnoreCase)
                    || links.Contains(current.EscalationId, StringComparer.OrdinalIgnoreCase))
                    && seen.Add(candidate.EscalationId))
                    chain.Add(candidate);
            }
        }

        return chain;
    }

    private static bool IsUnresolved(RiskEscalationEntry entry) =>
        entry.Status is RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved;

    /// <summary>Approval tokens the parked order already carried when it was parked.</summary>
    private static IReadOnlyList<string> ReadLinkedApprovalIds(OrderRequest request)
    {
        if (request.Metadata is null ||
            !request.Metadata.TryGetValue(ApprovalMetadataKey, out var tokens) ||
            string.IsNullOrWhiteSpace(tokens))
        {
            return [];
        }

        return SplitTokens(tokens);
    }

    private RiskEscalationEntry? Resolve(
        string escalationId,
        RiskEscalationStatus status,
        string actor,
        string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(escalationId);
        actor = string.IsNullOrWhiteSpace(actor) ? "operator" : actor.Trim();

        lock (_resolveLock)
        {
            if (!_entries.TryGetValue(escalationId, out var entry))
            {
                return null;
            }

            if (entry.Status != RiskEscalationStatus.PendingApproval)
            {
                return null;
            }

            var resolved = entry with
            {
                Status = status,
                ResolvedBy = actor,
                ResolutionReason = reason,
                ResolvedAt = DateTimeOffset.UtcNow
            };
            _entries[escalationId] = resolved;
            if (status == RiskEscalationStatus.Denied)
            {
                // A denial must never be resurrectable: if it cannot be durably committed,
                // a restart would reload the entry as pending and a later approval could
                // release an order the desk refused. Fail the denial instead.
                if (!TryPersistSnapshotLocked())
                {
                    _entries[escalationId] = entry;
                    _logger.LogError(
                        "Risk escalation {EscalationId} denial rolled back: the decision could not be durably persisted",
                        resolved.EscalationId);
                    throw new InvalidOperationException(
                        "The escalation denial could not be durably persisted; the entry remains pending approval.");
                }
            }
            else
            {
                // Approval persistence stays best-effort because an unpersisted approval
                // fails safe: a restart reloads the entry as pending and the operator must
                // approve again before anything can release.
                PersistSnapshotLocked();
            }

            RecordResolution(resolved, actor);
            return resolved;
        }
    }

    private void RecordResolution(RiskEscalationEntry entry, string actor)
    {
        var approved = entry.Status == RiskEscalationStatus.Approved;
        _logger.LogInformation(
            "Risk escalation {EscalationId} {Outcome} by {Actor}",
            entry.EscalationId,
            approved ? "approved" : "denied",
            LogSanitizer.Sanitize(actor));

        RecordAudit(
            action: approved ? "ParkedOrderApproved" : "ParkedOrderDenied",
            outcome: approved ? "Approved" : "Denied",
            entry: entry,
            message: approved
                ? $"Governed approval granted by {actor}."
                : $"Governed approval denied by {actor}.");
    }

    /// <summary>
    /// Metadata keys the release path itself stamps (or rewrites) on a resubmission and
    /// which therefore cannot participate in the fingerprint: the approval token, the
    /// retained submitter, the approving actor, and the release correlation id. Every
    /// other metadata key must match the parked order exactly.
    /// </summary>
    private static readonly HashSet<string> ReleaseMetadataKeys =
        new(StringComparer.OrdinalIgnoreCase) { ApprovalMetadataKey, SubmitterMetadataKey, "actor", "correlationId" };

    /// <summary>
    /// The escalation's bound submitter: the retained <see cref="SubmitterMetadataKey"/>
    /// when a chained release stamped one; otherwise the actor bound to an approval this
    /// very validation consumed (an approver may resubmit an approved order directly
    /// through the submit endpoint, which stamps the approver as the actor and rejects
    /// any client-supplied submitter); otherwise the caller-supplied actor (on a first
    /// park that is the submitting operator).
    /// </summary>
    private static string? ResolveSubmitter(
        OrderRequest request,
        string? actor,
        IReadOnlyList<RiskEscalationEntry>? consumedApprovals)
    {
        if (request.Metadata is not null &&
            request.Metadata.TryGetValue(SubmitterMetadataKey, out var submitter) &&
            !string.IsNullOrWhiteSpace(submitter))
        {
            return submitter;
        }

        // Only approvals consumed by this very validation carry the submitter across a
        // chained release: each was fingerprint-verified and retired against this order
        // moments ago. Request tokens are deliberately NOT walked here — terminal client
        // order ids are reusable, so a retained historical entry can fingerprint-match a
        // new identical order while belonging to a different submitter, and adopting its
        // actor would let the current submitter approve their own escalation.
        if (consumedApprovals is not null)
        {
            foreach (var consumed in consumedApprovals)
            {
                if (!string.IsNullOrWhiteSpace(consumed.Actor))
                {
                    return consumed.Actor;
                }
            }
        }

        return actor;
    }

    /// <summary>
    /// Writes the resolved submitter into the request's trusted submitter channel so a
    /// chained entry stays self-describing after the chain's origin is trimmed or the
    /// process restarts. The key is release-exempt, so stamping never perturbs the
    /// consume-time fingerprint.
    /// </summary>
    private static OrderRequest StampRetainedSubmitter(OrderRequest request, string submitter)
    {
        var stamped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.Metadata is not null)
        {
            foreach (var (key, value) in request.Metadata)
            {
                stamped.TryAdd(key, value);
            }
        }

        stamped[SubmitterMetadataKey] = submitter;
        return request with { Metadata = stamped };
    }

    /// <summary>
    /// Compares every routing- and payoff-relevant field of the parked order against the
    /// resubmission, so an approval cannot release a stop, trailing, time-in-force,
    /// account, strategy, option, or leg variation the risk desk never reviewed. The
    /// client order id is part of the fingerprint: the parking and approval audit entries
    /// are filed under it, and the OMS reserves it for this escalation alone, so a release
    /// that routed under a different id would break both correlation and that reservation.
    /// </summary>
    private static bool FingerprintMatches(OrderRequest parked, OrderRequest resubmitted) =>
        string.Equals(parked.ClientOrderId, resubmitted.ClientOrderId, StringComparison.OrdinalIgnoreCase) &&
        parked.IntentId == resubmitted.IntentId &&
        string.Equals(parked.Symbol, resubmitted.Symbol, StringComparison.OrdinalIgnoreCase) &&
        parked.Side == resubmitted.Side &&
        parked.Type == resubmitted.Type &&
        parked.Quantity == resubmitted.Quantity &&
        parked.LimitPrice == resubmitted.LimitPrice &&
        parked.StopPrice == resubmitted.StopPrice &&
        parked.TrailPrice == resubmitted.TrailPrice &&
        parked.TrailPercent == resubmitted.TrailPercent &&
        parked.TimeInForce == resubmitted.TimeInForce &&
        parked.FundAccountId == resubmitted.FundAccountId &&
        string.Equals(parked.StrategyId, resubmitted.StrategyId, StringComparison.Ordinal) &&
        parked.PositionIntent == resubmitted.PositionIntent &&
        Equals(parked.OptionContract, resubmitted.OptionContract) &&
        LegsMatch(parked.Legs, resubmitted.Legs) &&
        MetadataMatches(parked.Metadata, resubmitted.Metadata);

    /// <summary>
    /// Compares order metadata outside the release keys. Gateways consume metadata for
    /// notional sizing, bracket legs, extended-hours routing, and position effect, so an
    /// unconstrained metadata bag would let an approval release a materially different
    /// executable order. The comparison is default-deny: any added, removed, or altered
    /// non-release key fails the fingerprint, without this queue needing to know which
    /// keys a particular gateway happens to read.
    /// </summary>
    private static bool MetadataMatches(
        IReadOnlyDictionary<string, string>? parked,
        IReadOnlyDictionary<string, string>? resubmitted)
    {
        static IEnumerable<KeyValuePair<string, string>> Executable(IReadOnlyDictionary<string, string>? metadata) =>
            metadata is null
                ? []
                : metadata.Where(static pair => !ReleaseMetadataKeys.Contains(pair.Key));

        // Built key-by-key rather than via ToDictionary: a source bag with case-colliding
        // keys must fail the fingerprint, never throw out of a security check.
        var parkedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Executable(parked))
        {
            if (!parkedKeys.TryAdd(key, value))
            {
                return false;
            }
        }

        var resubmittedPairs = Executable(resubmitted).ToArray();
        if (parkedKeys.Count != resubmittedPairs.Length)
        {
            return false;
        }

        foreach (var (key, value) in resubmittedPairs)
        {
            if (!parkedKeys.TryGetValue(key, out var parkedValue) ||
                !string.Equals(parkedValue, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool LegsMatch(IReadOnlyList<OrderLeg>? parked, IReadOnlyList<OrderLeg>? resubmitted)
    {
        if (parked is null || parked.Count == 0)
        {
            return resubmitted is null || resubmitted.Count == 0;
        }

        return resubmitted is not null && parked.SequenceEqual(resubmitted);
    }

    private void TrimRetainedEntries()
    {
        // Never drop an unresolved escalation: Pending awaits a decision and Approved is
        // an armed one-shot release; those re-queue and the scan continues, so a single
        // long-lived unresolved entry at the head cannot shield newer terminal history
        // from trimming. The scan budget is one pass over the current order queue —
        // when everything left is protected, retention yields to correctness.
        var scanBudget = _entryOrder.Count;
        while (_entries.Count > _options.MaxRetainedEntries &&
               scanBudget-- > 0 &&
               _entryOrder.TryDequeue(out var oldestId))
        {
            if (_entries.TryGetValue(oldestId, out var oldest) &&
                oldest.Status is RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved)
            {
                _entryOrder.Enqueue(oldestId);
                continue;
            }

            _entries.TryRemove(oldestId, out _);
        }
    }

    private void PersistSnapshotLocked()
    {
        // Best-effort form for park/approve: the in-memory transition already happened
        // and is audited; a persistence failure must not fail the pre-trade path, and an
        // unpersisted approval fails safe (a restart demands re-approval). Denial and
        // release use the strict form because their loss is fail-dangerous.
        TryPersistSnapshotLocked();
    }

    private bool TryPersistSnapshotLocked()
    {
        try
        {
            var snapshot = new RiskEscalationSnapshot(
                _entries.Values.OrderBy(static entry => entry.ParkedAt).ToArray());
            var payload = JsonSerializer.Serialize(snapshot, ExecutionJsonContext.Default.RiskEscalationSnapshot);
            AtomicFileWriter.Write(_options.SnapshotPath, payload);
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to persist risk escalation queue snapshot to {SnapshotPath}",
                _options.SnapshotPath);
            return false;
        }
    }

    /// <summary>
    /// Removes one id from the retention ordering queue. ConcurrentQueue has no targeted
    /// removal, so the queue is drained and refilled without the id; only ever called on a
    /// rollback, where the cost is bounded by the queue the rollback would otherwise grow.
    /// </summary>
    private void RemoveFromEntryOrder(string escalationId)
    {
        var retained = new List<string>(_entryOrder.Count);
        while (_entryOrder.TryDequeue(out var queued))
        {
            if (!string.Equals(queued, escalationId, StringComparison.OrdinalIgnoreCase))
            {
                retained.Add(queued);
            }
        }

        foreach (var id in retained)
        {
            _entryOrder.Enqueue(id);
        }
    }

    private void LoadSnapshot()
    {
        if (!File.Exists(_options.SnapshotPath))
        {
            // No snapshot is a legitimate first start; an unreadable one is not.
            return;
        }

        RiskEscalationSnapshot? snapshot;
        try
        {
            var payload = File.ReadAllText(_options.SnapshotPath);
            snapshot = JsonSerializer.Deserialize(payload, ExecutionJsonContext.Default.RiskEscalationSnapshot);
        }
        catch (Exception exception)
        {
            // Fail closed. Starting empty would silently erase every parked order and
            // armed approval this queue already reported as durable, leaving operators
            // unable to approve, deny, or audit decisions they were told were pending.
            throw new InvalidOperationException(
                $"The risk escalation queue snapshot at '{_options.SnapshotPath}' exists but could not be read; " +
                "refusing to start with an empty governed-approval queue.",
                exception);
        }

        if (snapshot is null)
        {
            throw new InvalidOperationException(
                $"The risk escalation queue snapshot at '{_options.SnapshotPath}' exists but contains no queue state; " +
                "refusing to start with an empty governed-approval queue.");
        }

        foreach (var entry in snapshot.Entries.OrderBy(static entry => entry.ParkedAt))
        {
            if (string.IsNullOrWhiteSpace(entry.EscalationId) || entry.Request is null)
            {
                // Syntactically valid JSON can still deserialize an entry with its fields
                // omitted. Skipping one would delete a governed order — possibly a pending
                // approval and its client-order-id reservation — from a queue that reported
                // startup as clean, so a partial entry is snapshot corruption like any other.
                throw new InvalidOperationException(
                    $"The risk escalation queue snapshot at '{_options.SnapshotPath}' contains an entry with no "
                    + "escalation id or order; refusing to start with a partial governed-approval queue.");
            }

            // A release claim belongs to the process that took it. Any snapshot written
            // while one was outstanding would otherwise reload an approval no future
            // TryBeginRelease could ever claim, wedging it permanently.
            _entries[entry.EscalationId] = entry with { ReleaseInFlight = false };
            _entryOrder.Enqueue(entry.EscalationId);
        }

        NormalizeLegacyChainedEntries();
    }

    /// <summary>
    /// Chained entries persisted before the retained-submitter migration carry the
    /// previous stage's approver — not the original submitter — as Actor, and nothing
    /// inside a pre-migration entry can prove its identity binding: request metadata was
    /// unreserved (a client could plant <see cref="SubmitterMetadataKey"/>), and token
    /// lists were caller-supplied (they can reference retained historical entries, since
    /// terminal client order ids are reusable), so any structural inference over them is
    /// forgeable. Entries whose binding the current code established carry the
    /// server-written <see cref="RiskEscalationEntry.SubmitterProvenance"/> marker and
    /// are trusted; every other chained entry fails closed to an audited denial and the
    /// desk re-submits the order for a cleanly bound chain.
    /// </summary>
    private void NormalizeLegacyChainedEntries()
    {
        var denied = 0;
        foreach (var entry in _entries.Values.ToArray())
        {
            if (entry.Status is not (RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved))
            {
                continue;
            }

            if (ReadLinkedApprovalIds(entry.Request).Count == 0)
            {
                // A first park binds Actor to the submitter under both the old and the
                // current release code; nothing to repair.
                continue;
            }

            if (entry.SubmitterProvenance is not null)
            {
                // The binding was established by the current code and the marker is a
                // server-written record field a client could never have planted.
                continue;
            }

            var deniedEntry = entry with
            {
                Status = RiskEscalationStatus.Denied,
                ResolvedBy = "system",
                ResolutionReason =
                    "Denied at startup: this chained escalation predates the retained-submitter migration and "
                    + "carries no server-written submitter provenance, so the identity the segregation-of-duties "
                    + "checks must bind to cannot be trusted (pre-migration metadata and token links are "
                    + "caller-influenced). Re-submit the order to obtain a fresh governed approval.",
                ResolvedAt = DateTimeOffset.UtcNow
            };
            _entries[entry.EscalationId] = deniedEntry;
            denied++;
            _logger.LogWarning(
                "Risk escalation {EscalationId} denied at startup: pre-migration chained entry whose submitter binding cannot be trusted",
                entry.EscalationId);
            RecordAudit(
                action: "ParkedOrderDenied",
                outcome: "Denied",
                entry: deniedEntry,
                message: "Pre-migration chained escalation denied at startup: the submitter binding required for segregation-of-duties enforcement cannot be trusted.");
        }

        if (denied > 0)
        {
            lock (_resolveLock)
            {
                // Best-effort convergence of the on-disk snapshot; the in-memory result is
                // deterministic and re-runs identically on the next start if this write fails.
                PersistSnapshotLocked();
            }
        }
    }

    private void RecordAudit(string action, string outcome, RiskEscalationEntry entry, string message)
    {
        if (_auditTrail is null)
        {
            return;
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["escalationId"] = entry.EscalationId,
            ["quantity"] = entry.Request.Quantity.ToString(CultureInfo.InvariantCulture),
            ["side"] = entry.Request.Side.ToString()
        };
        if (entry.RuleName is not null)
        {
            metadata["ruleName"] = entry.RuleName;
        }

        // Fire-and-forget with logging so audit latency never blocks the pre-trade path;
        // outstanding writes are tracked and drained on disposal so a graceful shutdown
        // cannot lose the durable approval evidence.
        var task = RecordAuditSafelyAsync(action, outcome, entry, message, metadata);
        _pendingAuditWrites.TryAdd(task, 0);
        _ = task.ContinueWith(
            completed => _pendingAuditWrites.TryRemove(completed, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Drains outstanding audit writes so shutdown cannot lose approval evidence.</summary>
    public async ValueTask DisposeAsync()
    {
        var outstanding = _pendingAuditWrites.Keys.ToArray();
        if (outstanding.Length > 0)
        {
            await Task.WhenAll(outstanding).ConfigureAwait(false);
        }
    }

    private async Task RecordAuditSafelyAsync(
        string action,
        string outcome,
        RiskEscalationEntry entry,
        string message,
        IReadOnlyDictionary<string, string> metadata)
    {
        try
        {
            await _auditTrail!.RecordAsync(new ExecutionAuditEntry(
                AuditId: Guid.NewGuid().ToString("N"),
                Category: "Risk",
                Action: action,
                Outcome: outcome,
                OccurredAt: DateTimeOffset.UtcNow,
                // Release is a distinct act with a distinct operator: when one approver
                // clears an escalation and another releases it, attributing the release to
                // the approver would name the wrong person in the durable record.
                Actor: (outcome == "Released" ? entry.ReleasedBy : null) ?? entry.ResolvedBy ?? entry.Actor,
                // Correlate the governed decision with the order it authorized: without
                // this, an audit search keyed by the executed order id finds the
                // submission and parking entries but none of the approval lifecycle.
                OrderId: entry.Request.ClientOrderId,
                RunId: entry.RunId,
                Symbol: entry.Request.Symbol,
                CorrelationId: entry.CorrelationId,
                Message: message,
                Reason: entry.Status == RiskEscalationStatus.PendingApproval ? entry.Reason : entry.ResolutionReason ?? entry.Reason,
                Metadata: metadata)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to record risk escalation audit entry {Action} for {EscalationId}",
                action,
                entry.EscalationId);
        }
    }
}
