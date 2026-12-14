using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Services;

/// <summary>
/// Reconciliation break queue persisted in one integrity-checked snapshot file
/// (<c>reconciliation-break-queue.json</c>). All casework, lineage, and close-scope behavior lives
/// in the shared <see cref="ReconciliationBreakQueueRepository"/>; this type only selects the file
/// persistence port.
/// </summary>
/// <remarks>
/// Concurrency posture: every mutation holds <c>reconciliation-break-queue.lock</c> with
/// <see cref="FileShare.None"/> (a cross-process lease) and reloads the snapshot under it, so
/// writers from any process are fully serialized.
/// </remarks>
public sealed class FileReconciliationBreakQueueRepository : ReconciliationBreakQueueRepository
{
    public FileReconciliationBreakQueueRepository(
        string dataDirectory,
        ILogger<FileReconciliationBreakQueueRepository> logger,
        IReconciliationSlaPolicyProvider? slaPolicyProvider = null,
        Func<string, string, CancellationToken, Task>? stateWriter = null,
        IReconciliationSlaCalendarResolver? slaCalendarResolver = null,
        IPreparerAttestationReferenceClassifier? preparerAttestationReferences = null)
        : base(
            CreateStateStore(dataDirectory, logger, stateWriter),
            logger,
            slaPolicyProvider,
            slaCalendarResolver,
            preparerAttestationReferences)
    {
    }

    private static FileReconciliationBreakQueueStateStore CreateStateStore(
        string dataDirectory,
        ILogger<FileReconciliationBreakQueueRepository> logger,
        Func<string, string, CancellationToken, Task>? stateWriter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(logger);
        return new FileReconciliationBreakQueueStateStore(dataDirectory, CreateJsonOptions(), stateWriter);
    }
}

/// <summary>
/// Reconciliation break casework, source lineage, and close-scope coordination. The state machine,
/// SLA, sign-off, permitted-command, statement-handoff, and bulk-casework rules are implemented
/// once here; persistence is delegated to an <see cref="IReconciliationBreakQueueStateStore"/>
/// (one snapshot file, or one PostgreSQL row per break).
/// </summary>
/// <remarks>
/// The partial source files keep their historical <c>FileReconciliationBreakQueueRepository.*.cs</c>
/// names because roadmap evidence and documentation link to those paths.
/// Concurrency posture: one in-process gate serializes every operation on an instance; the state
/// store supplies the cross-process guarantee (a mutation lease plus an atomic commit that fails
/// with <see cref="ReconciliationBreakQueueConcurrencyException"/> when a concurrent writer won).
/// A conflicting mutation is re-run against freshly loaded state, so a stale expected version
/// surfaces as the ordinary <see cref="ReconciliationBreakQueueTransitionStatus.Conflict"/> result.
/// </remarks>
public abstract partial class ReconciliationBreakQueueRepository :
    IReconciliationBreakQueueRepository,
    IReconciliationBreakQueueAuthorityProbe
{
    private const int MaximumBulkCaseCount = 100;
    internal const int CurrentSnapshotSchemaVersion = 6;
    private const string MigrationCreateInputPrefix = "migrate-create:";
    private const int MaximumConcurrencyAttempts = 8;
    private readonly IReconciliationBreakQueueStateStore _stateStore;
    private ReconciliationBreakQueueCommitIsolation _commitIsolation = ReconciliationBreakQueueCommitIsolation.Serialized;
    private readonly HashSet<string> _commitDependencies = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger;
    private readonly IReconciliationSlaPolicyProvider? _slaPolicyProvider;
    private readonly IReconciliationSlaCalendarResolver? _slaCalendarResolver;
    private readonly IPreparerAttestationReferenceClassifier? _preparerAttestationReferences;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions AuditValidationJsonOptions = CreateJsonOptions();
    private readonly JsonSerializerOptions _jsonOptions = CreateJsonOptions();

    private Dictionary<string, ReconciliationBreakQueueItem>? _items;
    private object? _loadedSnapshotStamp;
    private readonly Dictionary<string, ReconciliationBulkCaseworkResult> _bulkResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _bulkResultIdsByIdempotencyKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BulkCaseworkReceipt> _bulkReceipts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CaseworkCommandReceipt> _commandReceipts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CloseScopeLockRecord> _closeScopeLocks = new(StringComparer.Ordinal);
    private readonly List<ReconciliationBreakQueueAuditEvent> _auditEvents = [];
    private readonly IReconciliationCaseWorkflowService _workflowService = new ReconciliationCaseWorkflowService();

    private protected ReconciliationBreakQueueRepository(
        IReconciliationBreakQueueStateStore stateStore,
        ILogger logger,
        IReconciliationSlaPolicyProvider? slaPolicyProvider,
        IReconciliationSlaCalendarResolver? slaCalendarResolver,
        IPreparerAttestationReferenceClassifier? preparerAttestationReferences)
    {
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _slaPolicyProvider = slaPolicyProvider;
        _slaCalendarResolver = slaCalendarResolver;
        _preparerAttestationReferences = preparerAttestationReferences;
    }

    internal static JsonSerializerOptions CreateJsonOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(static typeInfo =>
        {
            // These additions are API projections, not schema-6 persistence fields. Serializing
            // them on load would change the canonical bytes of an existing integrity envelope.
            string[] excluded = typeInfo.Type == typeof(ReconciliationBreakQueueItem)
                ? [nameof(ReconciliationBreakQueueItem.VarianceExact), nameof(ReconciliationBreakQueueItem.ToleranceBandExact),
                    nameof(ReconciliationBreakQueueItem.PermittedCommands), nameof(ReconciliationBreakQueueItem.AssignmentOperators)]
                : typeInfo.Type == typeof(ReconciliationBreakMeasureDto)
                    ? [nameof(ReconciliationBreakMeasureDto.ExpectedExact), nameof(ReconciliationBreakMeasureDto.ActualExact), nameof(ReconciliationBreakMeasureDto.VarianceExact), nameof(ReconciliationBreakMeasureDto.ToleranceExact),
                        nameof(ReconciliationBreakMeasureDto.ComparisonBasis)]
                    : [];
            for (var index = typeInfo.Properties.Count - 1; index >= 0; index--)
            {
                if (excluded.Any(name => string.Equals(name, typeInfo.Properties[index].Name, StringComparison.OrdinalIgnoreCase)))
                    typeInfo.Properties.RemoveAt(index);
            }
        });
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = resolver
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static void EnsureTenantCompanyScopeShape(ReconciliationBreakQueueItem item)
    {
        var hasTenant = !string.IsNullOrWhiteSpace(item.TenantId);
        var hasCompany = !string.IsNullOrWhiteSpace(item.CompanyId);
        if (hasTenant != hasCompany)
        {
            throw new InvalidOperationException(
                $"Reconciliation case '{item.BreakId}' must retain both tenant and company or remain explicitly legacy-unscoped.");
        }
    }

    private static bool IsInScope(
        ReconciliationBreakQueueItem? item,
        ReconciliationBreakQueueScope scope)
        => scope.Owns(item);

    private static bool AccessScopeEquals(
        ReconciliationBreakQueueScope? retained,
        ReconciliationBreakQueueScope requested)
        => retained is not null
           && string.Equals(retained.TenantId, requested.TenantId, StringComparison.OrdinalIgnoreCase)
           && string.Equals(retained.CompanyId, requested.CompanyId, StringComparison.OrdinalIgnoreCase);

    private static ReconciliationBreakQueueTransitionResult ScopeNotFoundResult()
        => new(
            ReconciliationBreakQueueTransitionStatus.NotFound,
            Item: null,
            Error: "Reconciliation case was not found.");

    public async Task<IReadOnlyList<ReconciliationBreakQueueItem>> GetAllAsync(ReconciliationBreakQueueStatus? status = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            IEnumerable<ReconciliationBreakQueueItem> items = _items!.Values;
            if (status.HasValue)
            {
                items = items.Where(item => item.Status == status.Value);
            }

            var now = DateTimeOffset.UtcNow;
            return items
                .Select(item => ProjectCurrentSla(item, now))
                .OrderByDescending(static item => item.LastUpdatedAt)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ReconciliationBreakQueueItem>> GetAllAsync(
        ReconciliationBreakQueueScope scope,
        ReconciliationBreakQueueStatus? status = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            IEnumerable<ReconciliationBreakQueueItem> items = _items!.Values
                .Where(item => IsInScope(item, scope));
            if (status.HasValue)
            {
                items = items.Where(item => item.Status == status.Value);
            }

            var now = DateTimeOffset.UtcNow;
            return items
                .Select(item => ProjectCurrentSla(item, now))
                .OrderByDescending(static item => item.LastUpdatedAt)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ReconciliationBreakQueueItem>> GetAgingByTeamAsync(
        string team, DateTimeOffset asOfUtc, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(team);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            return _items!.Values
                .Where(item => item.Status == ReconciliationBreakQueueStatus.Open
                    && string.Equals(item.Team, team, StringComparison.OrdinalIgnoreCase)
                    && item.SlaDueAt.HasValue
                    && item.SlaDueAt.Value < asOfUtc)
                .OrderBy(item => item.SlaDueAt!.Value)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ReconciliationBreakQueueItem?> GetByIdAsync(string breakId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var item = _items!.GetValueOrDefault(breakId);
            return item is null ? null : ProjectCurrentSla(item, DateTimeOffset.UtcNow);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ReconciliationBreakQueueItem?> GetByIdAsync(
        ReconciliationBreakQueueScope scope,
        string breakId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var item = _items!.GetValueOrDefault(breakId);
            return IsInScope(item, scope) ? ProjectCurrentSla(item!, DateTimeOffset.UtcNow) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<bool> CreateIfMissingAsync(
        ReconciliationBreakQueueScope scope,
        ReconciliationBreakQueueItem item,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(item);
        if (!scope.Owns(item))
        {
            throw new InvalidOperationException(
                "The reconciliation queue item does not match its authoritative tenant and company scope.");
        }

        return CreateIfMissingAsync(item, ct);
    }

    public Task<bool> CreateIfMissingAsync(ReconciliationBreakQueueItem item, CancellationToken ct = default)
        => RetryOnConcurrencyConflictAsync(() => CreateIfMissingOnceAsync(item, ct), ct);

    private async Task<bool> CreateIfMissingOnceAsync(ReconciliationBreakQueueItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        EnsureTenantCompanyScopeShape(item);
        item = EnsureEntryProvenance(item);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var mutationLease = await AcquireBreakScopedMutationLeaseAsync(ct, item.BreakId).ConfigureAwait(false);
            ResetCachedState();
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            EnsureCloseScopeMutationAllowed(item, "be created or replayed");
            if (_items!.TryGetValue(item.BreakId, out var existing))
            {
                EnsureCloseScopeMutationAllowed(existing, "be created or replayed");
                EnsureCompatibleRetainedScope(existing, item);
            }

            var state = CaptureState();
            if (existing is not null)
            {
                // Casework mutates fields such as BlockedOutputs after creation. Compare a replay
                // with the retained creation/migration payload, not the current projection, so a
                // resolved case can be safely encountered again by deterministic source seeding.
                var existingInputHash = ComputeRetainedCreateInputHash(item.BreakId, existing);
                var incomingInputHash = ComputeCreateInputHash(item);
                var exactReplay = string.Equals(existingInputHash, incomingInputHash, StringComparison.Ordinal);
                await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                    EventId: Guid.NewGuid().ToString("N"),
                    BreakId: item.BreakId,
                    EventType: exactReplay ? "CreateReplayAccepted" : "CreateConflict",
                    PreviousStatus: existing.Status,
                    NewStatus: existing.Status,
                    PreviousLifecycleState: existing.LifecycleState,
                    NewLifecycleState: existing.LifecycleState,
                    OccurredAt: DateTimeOffset.UtcNow,
                    AssignedTo: existing.AssignedTo,
                    ReviewedBy: existing.ReviewedBy,
                    ResolvedBy: existing.ResolvedBy,
                    Note: exactReplay
                        ? "Exact create retry returned the retained reconciliation case without replacing casework state."
                        : "Create retry was rejected because the same break id was bound to materially different source or scope input.",
                    Actor: item.AssignedTo ?? item.ReviewedBy ?? item.ResolvedBy ?? "reconciliation-source",
                    BeforePayload: JsonSerializer.Serialize(existing, _jsonOptions),
                    AfterPayload: JsonSerializer.Serialize(existing, _jsonOptions),
                    CorrelationId: item.RunId,
                    CommandId: $"create:{item.BreakId}",
                    Source: item.SourceType,
                    Reason: exactReplay ? existingInputHash : $"existing:{existingInputHash};incoming:{incomingInputHash}"), ct).ConfigureAwait(false);
                try
                {
                    await PersistSnapshotAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    RestoreState(state);
                    throw;
                }

                if (!exactReplay)
                {
                    throw new InvalidOperationException(
                        $"Reconciliation break id '{item.BreakId}' is already bound to different source or scope input.");
                }
                return false;
            }

            var normalized = NormalizeLegacyCaseState(item);
            var created = StampComputedFields(normalized, normalized.DetectedAt);
            _items[item.BreakId] = created;
            await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                BreakId: item.BreakId,
                EventType: "CaseCreated",
                PreviousStatus: null,
                NewStatus: created.Status,
                PreviousLifecycleState: null,
                NewLifecycleState: created.LifecycleState,
                OccurredAt: item.DetectedAt,
                AssignedTo: created.AssignedTo,
                ReviewedBy: created.ReviewedBy,
                ResolvedBy: created.ResolvedBy,
                Note: created.ResolutionNote,
                ExceptionRoute: created.ExceptionRoute,
                ToleranceBand: created.ToleranceBand,
                RequiredSignoffRole: created.RequiredSignoffRole,
                SignoffStatus: created.SignoffStatus,
                ExternalAccountId: created.ExternalAccountId,
                CustodianId: created.CustodianId,
                UpstreamSyncCursor: created.UpstreamSyncCursor,
                Actor: created.AssignedTo ?? created.ReviewedBy ?? created.ResolvedBy,
                BeforePayload: null,
                AfterPayload: JsonSerializer.Serialize(created, _jsonOptions),
                Source: created.SourceType,
                Reason: created.SourceReference), ct).ConfigureAwait(false);
            try
            {
                await PersistSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                RestoreState(state);
                throw;
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Data-provenance intake gate (fail closed), W9-TRUTH-001: a break whose source declares a
    /// simulated, seeded, or sample origin may only enter the reconciliation queue when it carries
    /// the retained provenance mark (<see cref="ReconciliationBreakQueueItem.DataProvenanceToken"/>
    /// set to a non-real token). An unmarked simulated break is refused at entry rather than
    /// silently queued as if it were real; a marked one is accepted with its token normalized to
    /// the canonical vocabulary so every downstream surface renders one label. This mirrors the
    /// ledger append boundary in <c>AccountingPostingCommandValidator.ValidateDataProvenance</c>.
    /// </summary>
    private static ReconciliationBreakQueueItem EnsureEntryProvenance(ReconciliationBreakQueueItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.DataProvenanceToken))
        {
            var declared = DataProvenanceExtensions.ParseTokenOrSimulated(item.DataProvenanceToken);
            if (declared.IsNonReal())
            {
                var normalizedToken = declared.Token();
                return string.Equals(item.DataProvenanceToken, normalizedToken, StringComparison.Ordinal)
                    ? item
                    : item with { DataProvenanceToken = normalizedToken };
            }
        }

        if (DataProvenanceExtensions.IsSimulatedOriginToken(item.SourceSystem)
            || DataProvenanceExtensions.IsSimulatedOriginToken(item.SourceType))
        {
            throw new InvalidOperationException(
                $"Reconciliation break '{item.BreakId}' declares a simulated, seeded, or sample source " +
                $"('{item.SourceSystem ?? item.SourceType}') but carries no data-provenance mark. Refusing to " +
                "enqueue an unmarked simulated figure; set DataProvenanceToken so the simulated origin is " +
                "retained on the case.");
        }

        return item;
    }

    private static DataProvenance ExplicitProvenance(string? token)
        => string.IsNullOrWhiteSpace(token)
            ? DataProvenance.Real
            : DataProvenanceExtensions.ParseTokenOrSimulated(token);

    private static string? RetainStrongestProvenance(string? retainedToken, string? incomingToken)
    {
        var strongest = DataProvenanceExtensions.Strongest(
            [ExplicitProvenance(retainedToken), ExplicitProvenance(incomingToken)]);
        return strongest.IsNonReal() ? strongest.Token() : incomingToken;
    }

    public Task<bool> CreateOrMigrateAsync(ReconciliationBreakQueueItem item, string? previousBreakId, CancellationToken ct = default)
        => RetryOnConcurrencyConflictAsync(() => CreateOrMigrateOnceAsync(item, previousBreakId, ct), ct);

    private async Task<bool> CreateOrMigrateOnceAsync(ReconciliationBreakQueueItem item, string? previousBreakId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        EnsureTenantCompanyScopeShape(item);
        item = EnsureEntryProvenance(item);

        if (!string.IsNullOrWhiteSpace(previousBreakId)
            && !string.Equals(previousBreakId, item.BreakId, StringComparison.OrdinalIgnoreCase))
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var mutationLease = await AcquireBreakScopedMutationLeaseAsync(ct, item.BreakId, previousBreakId).ConfigureAwait(false);
                ResetCachedState();
                await EnsureLoadedAsync(ct).ConfigureAwait(false);
                EnsureCloseScopeMutationAllowed(item, "be created or migrated");

                // Re-key an existing case only when it still lives under the superseded id, no case
                // has already been created under the current id (which would win by dedupe), and the
                // stored case demonstrably identifies the SAME upstream break as the incoming item.
                // The latter guards Delta==null legacy-fingerprint collisions, where several distinct
                // breaks share one previousBreakId, from attaching one break's casework to another.
                if (!_items!.ContainsKey(item.BreakId)
                    && _items.TryGetValue(previousBreakId!, out var existing)
                    && LegacyCaseMatchesSource(existing, item))
                {
                    EnsureCloseScopeMutationAllowed(existing, "be migrated");
                    EnsureCompatibleRetainedScope(existing, item);
                    var state = CaptureState();
                    var migrated = existing with
                    {
                        BreakId = item.BreakId,
                        SourceFingerprint = item.SourceFingerprint,
                        // Legacy ledger-only cases used the evidence prefix as their import ID.
                        // Correct that pointer only for the identical run and source break.
                        SourceImportId = existing.SourceType == "statement" && item.SourceType == "statement"
                            && existing.RunId == item.RunId && item.SourceImportId == item.RunId
                            && existing.SourceBreakId is not null && existing.SourceBreakId == item.SourceBreakId
                            ? item.SourceImportId : existing.SourceImportId,
                        DataProvenanceToken = RetainStrongestProvenance(existing.DataProvenanceToken, item.DataProvenanceToken),
                        LedgerBookId = item.LedgerBookId ?? existing.LedgerBookId,
                        AccountingPeriodId = string.IsNullOrWhiteSpace(item.AccountingPeriodId)
                            ? existing.AccountingPeriodId
                            : item.AccountingPeriodId,
                        AsOfDate = item.AsOfDate ?? existing.AsOfDate,
                        BlockedOutputs = item.BlockedOutputs?.ToArray()
                            ?? existing.BlockedOutputs?.ToArray(),
                        FundProfileId = string.IsNullOrWhiteSpace(item.FundProfileId)
                            ? existing.FundProfileId
                            : item.FundProfileId.Trim()
                    };
                    // Rekeying retains the original source metadata, so validate the completed
                    // candidate as well as the incoming record before changing either identity.
                    migrated = EnsureEntryProvenance(migrated);
                    _items.Remove(previousBreakId!);
                    _items[item.BreakId] = migrated;
                    await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                        EventId: Guid.NewGuid().ToString("N"),
                        BreakId: migrated.BreakId,
                        EventType: "BreakIdMigrated",
                        PreviousStatus: existing.Status,
                        NewStatus: migrated.Status,
                        PreviousLifecycleState: existing.LifecycleState,
                        NewLifecycleState: migrated.LifecycleState,
                        OccurredAt: DateTimeOffset.UtcNow,
                        AssignedTo: migrated.AssignedTo,
                        ReviewedBy: migrated.ReviewedBy,
                        ResolvedBy: migrated.ResolvedBy,
                        Note: $"Re-keyed reconciliation case from superseded break id '{previousBreakId}' to '{migrated.BreakId}' after a statement fingerprint-input change.",
                        ExceptionRoute: migrated.ExceptionRoute,
                        ToleranceBand: migrated.ToleranceBand,
                        RequiredSignoffRole: migrated.RequiredSignoffRole,
                        SignoffStatus: migrated.SignoffStatus,
                        ExternalAccountId: migrated.ExternalAccountId,
                        CustodianId: migrated.CustodianId,
                        UpstreamSyncCursor: migrated.UpstreamSyncCursor,
                        Actor: migrated.AssignedTo ?? migrated.ReviewedBy ?? migrated.ResolvedBy,
                        BeforePayload: JsonSerializer.Serialize(existing, _jsonOptions),
                        AfterPayload: JsonSerializer.Serialize(migrated, _jsonOptions),
                        CommandId: MigrationCreateInputPrefix + ComputeCreateInputHash(item),
                        Source: migrated.SourceType,
                        Reason: migrated.SourceReference), ct).ConfigureAwait(false);
                    try
                    {
                        await PersistSnapshotAsync(ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        RestoreState(state);
                        throw;
                    }
                    return false;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        // No case to migrate → standard create-if-missing semantics (also a no-op when the current
        // BreakId already exists).
        return await CreateIfMissingAsync(item, ct).ConfigureAwait(false);
    }

    private static bool LegacyCaseMatchesSource(ReconciliationBreakQueueItem existing, ReconciliationBreakQueueItem incoming)
    {
        // Prefer the upstream source break id; fall back to the source reference. Only confirm a match
        // when both sides carry the identity, so a legacy case whose stored identity differs from (or
        // cannot be compared to) the incoming break is never re-keyed onto the wrong case.
        if (!string.IsNullOrWhiteSpace(existing.SourceBreakId) && !string.IsNullOrWhiteSpace(incoming.SourceBreakId))
        {
            return string.Equals(existing.SourceBreakId, incoming.SourceBreakId, StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(existing.SourceReference) && !string.IsNullOrWhiteSpace(incoming.SourceReference))
        {
            return string.Equals(existing.SourceReference, incoming.SourceReference, StringComparison.Ordinal);
        }

        return false;
    }

    private static void EnsureCompatibleRetainedScope(
        ReconciliationBreakQueueItem existing,
        ReconciliationBreakQueueItem incoming)
    {
        EnsureTenantCompanyScopeShape(existing);
        EnsureTenantCompanyScopeShape(incoming);
        var tenantConflict = !ScopeEquals(existing.TenantId, incoming.TenantId);
        var companyConflict = !ScopeEquals(existing.CompanyId, incoming.CompanyId);
        var fundConflict =
            !string.IsNullOrWhiteSpace(existing.FundProfileId)
            && !string.IsNullOrWhiteSpace(incoming.FundProfileId)
            && !string.Equals(
                existing.FundProfileId.Trim(),
                incoming.FundProfileId.Trim(),
                StringComparison.OrdinalIgnoreCase);
        var ledgerConflict =
            existing.LedgerBookId.HasValue
            && incoming.LedgerBookId.HasValue
            && existing.LedgerBookId.Value != incoming.LedgerBookId.Value;
        var periodConflict =
            !string.IsNullOrWhiteSpace(existing.AccountingPeriodId)
            && !string.IsNullOrWhiteSpace(incoming.AccountingPeriodId)
            && !string.Equals(
                existing.AccountingPeriodId.Trim(),
                incoming.AccountingPeriodId.Trim(),
                StringComparison.OrdinalIgnoreCase);
        var asOfConflict =
            existing.AsOfDate.HasValue
            && incoming.AsOfDate.HasValue
            && existing.AsOfDate.Value != incoming.AsOfDate.Value;

        if (tenantConflict || companyConflict || fundConflict || ledgerConflict || periodConflict || asOfConflict)
        {
            throw new InvalidOperationException(
                $"Reconciliation case '{existing.BreakId}' is already bound to a different tenant, company, or accounting close scope and cannot be migrated to '{incoming.BreakId}'.");
        }
    }

    public Task SaveAsync(ReconciliationBreakQueueItem item, CancellationToken ct = default)
        => RetryOnConcurrencyConflictAsync(async () =>
        {
            await SaveOnceAsync(item, ct).ConfigureAwait(false);
            return true;
        }, ct);

    private async Task SaveOnceAsync(ReconciliationBreakQueueItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        EnsureTenantCompanyScopeShape(item);
        item = EnsureEntryProvenance(item);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var mutationLease = await AcquireBreakScopedMutationLeaseAsync(ct, item.BreakId).ConfigureAwait(false);
            ResetCachedState();
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var state = CaptureState();
            _items!.TryGetValue(item.BreakId, out var existing);
            EnsureCloseScopeMutationAllowed(item, "be saved");
            if (existing is not null)
            {
                EnsureCloseScopeMutationAllowed(existing, "be saved");
                EnsureCompatibleRetainedScope(existing, item);
                var retainedNonReal = ExplicitProvenance(existing.DataProvenanceToken).IsNonReal()
                    || DataProvenanceExtensions.IsSimulatedOriginToken(existing.SourceSystem)
                    || DataProvenanceExtensions.IsSimulatedOriginToken(existing.SourceType);
                if (retainedNonReal && !ExplicitProvenance(item.DataProvenanceToken).IsNonReal())
                {
                    throw new InvalidOperationException(
                        $"Reconciliation case '{item.BreakId}' cannot remove its retained non-real data-provenance mark.");
                }

                item = item with
                {
                    DataProvenanceToken = RetainStrongestProvenance(existing.DataProvenanceToken, item.DataProvenanceToken)
                };
            }
            var normalized = NormalizeLegacyCaseState(item);
            _items[item.BreakId] = normalized;
            await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                BreakId: item.BreakId,
                EventType: existing is null ? "CaseCreated" : "CaseSaved",
                PreviousStatus: existing?.Status,
                NewStatus: normalized.Status,
                PreviousLifecycleState: existing?.LifecycleState,
                NewLifecycleState: normalized.LifecycleState,
                OccurredAt: DateTimeOffset.UtcNow,
                AssignedTo: normalized.AssignedTo,
                ReviewedBy: normalized.ReviewedBy,
                ResolvedBy: normalized.ResolvedBy,
                Note: normalized.ResolutionNote,
                Actor: normalized.AssignedTo ?? normalized.ReviewedBy ?? normalized.ResolvedBy ?? "repository-save",
                BeforePayload: existing is null ? null : JsonSerializer.Serialize(existing, _jsonOptions),
                AfterPayload: JsonSerializer.Serialize(normalized, _jsonOptions),
                CorrelationId: normalized.RunId,
                CommandId: $"save:{normalized.BreakId}:{normalized.Version}",
                Source: normalized.SourceType,
                Reason: normalized.SourceReference), ct).ConfigureAwait(false);
            try
            {
                await PersistSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                RestoreState(state);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<bool> DeleteAsync(string breakId, CancellationToken ct = default)
        => RetryOnConcurrencyConflictAsync(() => DeleteOnceAsync(breakId, ct), ct);

    private async Task<bool> DeleteOnceAsync(string breakId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var mutationLease = await AcquireBreakScopedMutationLeaseAsync(ct, breakId).ConfigureAwait(false);
            ResetCachedState();
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            if (!_items!.TryGetValue(breakId, out var existing))
            {
                return false;
            }

            EnsureCloseScopeMutationAllowed(existing, "be deleted");
            var state = CaptureState();
            _items.Remove(breakId);
            await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                BreakId: breakId,
                EventType: "CaseDeleted",
                PreviousStatus: existing.Status,
                NewStatus: existing.Status,
                PreviousLifecycleState: existing.LifecycleState,
                NewLifecycleState: existing.LifecycleState,
                OccurredAt: DateTimeOffset.UtcNow,
                AssignedTo: existing.AssignedTo,
                ReviewedBy: existing.ReviewedBy,
                ResolvedBy: existing.ResolvedBy,
                Note: "Reconciliation case deleted from the active queue; audit evidence remains retained.",
                Actor: "repository-delete",
                BeforePayload: JsonSerializer.Serialize(existing, _jsonOptions),
                AfterPayload: null,
                CorrelationId: existing.RunId,
                CommandId: $"delete:{existing.BreakId}:{existing.Version}",
                Source: existing.SourceType,
                Reason: existing.SourceReference), ct).ConfigureAwait(false);
            try
            {
                await PersistSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                RestoreState(state);
                throw;
            }
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ReconciliationBreakQueueTransitionResult> StartReviewAsync(
        ReviewReconciliationBreakRequest request,
        CancellationToken ct = default)
        => StartReviewCoreAsync(null, request, ct);

    public Task<ReconciliationBreakQueueTransitionResult> StartReviewAsync(
        ReconciliationBreakQueueScope scope,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return StartReviewCoreAsync(scope, request, ct);
    }

    private Task<ReconciliationBreakQueueTransitionResult> StartReviewCoreAsync(
        ReconciliationBreakQueueScope? scope,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct)
        => RetryOnConcurrencyConflictAsync(() => StartReviewOnceAsync(scope, request, ct), ct);

    private async Task<ReconciliationBreakQueueTransitionResult> StartReviewOnceAsync(
        ReconciliationBreakQueueScope? scope,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = DateTimeOffset.UtcNow;
        var inputHash = HashPayload($"meridian.reconciliation-start-review.v1\n{JsonSerializer.Serialize(request, _jsonOptions)}")!;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var mutationLease = await AcquireBreakScopedMutationLeaseAsync(ct, request.BreakId).ConfigureAwait(false);
            ResetCachedState();
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            _items!.TryGetValue(request.BreakId, out var item);
            if (scope is not null && !IsInScope(item, scope))
            {
                return ScopeNotFoundResult();
            }
            var command = CreateLegacyStartReviewCommand(request, inputHash);
            if (item is not null)
            {
                var closeScopeValidation = ValidateCloseScopeMutation(item, command);
                if (closeScopeValidation is not null)
                {
                    return closeScopeValidation;
                }
            }
            var replay = await TryReplayRetainedLegacyCommandAsync(command, inputHash, startedAt, ct).ConfigureAwait(false);
            if (replay is not null)
            {
                return replay;
            }

            if (item is null)
            {
                return new ReconciliationBreakQueueTransitionResult(
                    ReconciliationBreakQueueTransitionStatus.NotFound,
                    Item: null,
                    Error: "Break was not found.");
            }

            if (request.ExpectedVersion.HasValue && request.ExpectedVersion.Value != item.Version)
            {
                return BindTransitionOutcome(
                    new ReconciliationBreakQueueTransitionResult(
                        ReconciliationBreakQueueTransitionStatus.Conflict,
                        item,
                        "Case version conflict. Review the latest case before confirming.",
                        ReconciliationBreakQueueTransitionErrorCode.ConcurrencyConflict),
                    command, inputHash, startedAt);
            }

            if (item.Status != ReconciliationBreakQueueStatus.Open)
            {
                return new ReconciliationBreakQueueTransitionResult(
                    ReconciliationBreakQueueTransitionStatus.InvalidTransition,
                    Item: item,
                    Error: $"Cannot move break from {item.Status} to {ReconciliationBreakQueueStatus.InReview}.");
            }

            var now = DateTimeOffset.UtcNow;
            var transitioned = _workflowService.Apply(item, new ReconciliationCaseTransitionCommand(
                request.BreakId,
                ReconciliationCaseTransitionAction.StartReview,
                request.ReviewedBy,
                request.ReviewNote ?? "Review started.",
                ["review-note"]), now);
            if (transitioned.Status != ReconciliationBreakQueueTransitionStatus.Success || transitioned.Item is null)
            {
                return transitioned;
            }
            var updated = transitioned.Item with
            {
                AssignedTo = request.AssignedTo,
                ReviewedBy = request.ReviewedBy,
                ReviewedAt = now,
                ResolutionNote = request.ReviewNote,
                SignoffStatus = "in-review"
            };

            updated = StampComputedFields(updated, now);
            var state = CaptureState();
            _items[request.BreakId] = updated;
            if (!string.Equals(item.AssignedTo, updated.AssignedTo, StringComparison.OrdinalIgnoreCase))
            {
                await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                    EventId: Guid.NewGuid().ToString("N"),
                    BreakId: request.BreakId,
                    EventType: "Assigned",
                    PreviousStatus: item.Status,
                    NewStatus: updated.Status,
                    PreviousLifecycleState: item.LifecycleState,
                    NewLifecycleState: updated.LifecycleState,
                    OccurredAt: now,
                    AssignedTo: request.AssignedTo,
                    ReviewedBy: request.ReviewedBy,
                    ResolvedBy: null,
                    Note: request.ReviewNote,
                    ExceptionRoute: updated.ExceptionRoute,
                    ToleranceBand: updated.ToleranceBand,
                    RequiredSignoffRole: updated.RequiredSignoffRole,
                    SignoffStatus: updated.SignoffStatus,
                    ExternalAccountId: updated.ExternalAccountId,
                    CustodianId: updated.CustodianId,
                    UpstreamSyncCursor: updated.UpstreamSyncCursor,
                    Actor: request.ReviewedBy,
                    BeforePayload: JsonSerializer.Serialize(item, _jsonOptions),
                    AfterPayload: JsonSerializer.Serialize(updated, _jsonOptions),
                    CorrelationId: command.CorrelationId,
                    CommandId: command.CommandId,
                    Source: command.Source,
                    Reason: command.Reason), ct).ConfigureAwait(false);
            }

            await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                BreakId: request.BreakId,
                EventType: "ReviewStarted",
                PreviousStatus: item.Status,
                NewStatus: updated.Status,
                PreviousLifecycleState: item.LifecycleState,
                NewLifecycleState: updated.LifecycleState,
                OccurredAt: now,
                AssignedTo: request.AssignedTo,
                ReviewedBy: request.ReviewedBy,
                ResolvedBy: null,
                Note: request.ReviewNote,
                ExceptionRoute: updated.ExceptionRoute,
                ToleranceBand: updated.ToleranceBand,
                RequiredSignoffRole: updated.RequiredSignoffRole,
                SignoffStatus: updated.SignoffStatus,
                ExternalAccountId: updated.ExternalAccountId,
                CustodianId: updated.CustodianId,
                UpstreamSyncCursor: updated.UpstreamSyncCursor,
                Actor: request.ReviewedBy,
                BeforePayload: JsonSerializer.Serialize(item, _jsonOptions),
                AfterPayload: JsonSerializer.Serialize(updated, _jsonOptions),
                CorrelationId: command.CorrelationId,
                CommandId: command.CommandId,
                Source: command.Source,
                Reason: command.Reason), ct).ConfigureAwait(false);
            var retainedAudit = _auditEvents[^1];
            var successOutcome = CreateTransitionOutcome(
                command,
                inputHash,
                OperationTerminalState.Succeeded,
                startedAt,
                updated,
                null,
                retainedAudit);
            _commandReceipts[command.CommandId] = new CaseworkCommandReceipt(
                command.CommandId,
                command.BreakId,
                command.Action,
                inputHash,
                updated,
                successOutcome,
                AccessScope: scope);
            try
            {
                await PersistSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
            {
                RestoreState(state);
                return CreateLegacyPersistenceFailure(
                    "reconciliation.casework.start-review",
                    request.BreakId,
                    inputHash,
                    startedAt,
                    item,
                    ex);
            }

            return new ReconciliationBreakQueueTransitionResult(ReconciliationBreakQueueTransitionStatus.Success, updated)
            {
                Outcome = successOutcome
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ReconciliationBreakQueueTransitionResult> ResolveAsync(
        ResolveReconciliationBreakRequest request,
        CancellationToken ct = default)
        => ResolveCoreAsync(null, request, ct);

    public Task<ReconciliationBreakQueueTransitionResult> ResolveAsync(
        ReconciliationBreakQueueScope scope,
        ResolveReconciliationBreakRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ResolveCoreAsync(scope, request, ct);
    }

    private Task<ReconciliationBreakQueueTransitionResult> ResolveCoreAsync(
        ReconciliationBreakQueueScope? scope,
        ResolveReconciliationBreakRequest request,
        CancellationToken ct)
        => RetryOnConcurrencyConflictAsync(() => ResolveOnceAsync(scope, request, ct), ct);

    private async Task<ReconciliationBreakQueueTransitionResult> ResolveOnceAsync(
        ReconciliationBreakQueueScope? scope,
        ResolveReconciliationBreakRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = DateTimeOffset.UtcNow;
        var inputHash = HashPayload($"meridian.reconciliation-resolve.v1\n{JsonSerializer.Serialize(request, _jsonOptions)}")!;
        if (request.Status is not ReconciliationBreakQueueStatus.Resolved and not ReconciliationBreakQueueStatus.Dismissed)
        {
            return new ReconciliationBreakQueueTransitionResult(
                ReconciliationBreakQueueTransitionStatus.InvalidTransition,
                Item: null,
                Error: "Resolve transition only supports Resolved or Dismissed.");
        }
        if (string.IsNullOrWhiteSpace(request.OperatorRationale))
        {
            return new ReconciliationBreakQueueTransitionResult(
                ReconciliationBreakQueueTransitionStatus.InvalidTransition,
                Item: null,
                Error: "Operator rationale is required.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var mutationLease = await AcquireBreakScopedMutationLeaseAsync(ct, request.BreakId).ConfigureAwait(false);
            ResetCachedState();
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            _items!.TryGetValue(request.BreakId, out var item);
            if (scope is not null && !IsInScope(item, scope))
            {
                return ScopeNotFoundResult();
            }
            var command = CreateLegacyResolveCommand(request, inputHash);
            if (item is not null)
            {
                var closeScopeValidation = ValidateCloseScopeMutation(item, command);
                if (closeScopeValidation is not null)
                {
                    return closeScopeValidation;
                }
            }
            var replay = await TryReplayRetainedLegacyCommandAsync(command, inputHash, startedAt, ct).ConfigureAwait(false);
            if (replay is not null)
            {
                return replay;
            }

            if (item is null)
            {
                return new ReconciliationBreakQueueTransitionResult(
                    ReconciliationBreakQueueTransitionStatus.NotFound,
                    Item: null,
                    Error: "Break was not found.");
            }

            if (request.ExpectedVersion.HasValue
                && request.ExpectedVersion != item.Version)
            {
                return BindTransitionOutcome(
                    new ReconciliationBreakQueueTransitionResult(
                        ReconciliationBreakQueueTransitionStatus.Conflict,
                        item,
                        request.ExpectedVersion.HasValue
                            ? "Case version conflict. Review the latest case before confirming."
                            : "The version reviewed by the operator is required.",
                        ReconciliationBreakQueueTransitionErrorCode.ConcurrencyConflict),
                    command, inputHash, startedAt);
            }

            if (item.Status != ReconciliationBreakQueueStatus.InReview)
            {
                return new ReconciliationBreakQueueTransitionResult(
                    ReconciliationBreakQueueTransitionStatus.InvalidTransition,
                    Item: item,
                    Error: $"Cannot move break from {item.Status} to {request.Status}.");
            }


            if (!OperationsOriginGuard.IsHumanOperator(request.ActionOrigin))
            {
                var validation = Invalid(
                    item,
                    OperationsOriginGuard.RefusalMessage("resolve or dismiss reconciliation breaks"),
                    ReconciliationBreakQueueTransitionErrorCode.MaterialActionRequiresHumanOperator,
                    ["actionOrigin"],
                    ReconciliationCaseLifecycleState.Resolved);
                try
                {
                    await AppendMaterialActionDeniedAuditAsync(
                        item,
                        request.ResolvedBy,
                        request.ResolutionNote,
                        command.CommandId,
                        command.CorrelationId,
                        command.Source,
                        validation.Error ?? "Material action requires human operator origin.",
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
                {
                    return CreateLegacyPersistenceFailure(
                        "reconciliation.casework.resolve",
                        request.BreakId,
                        inputHash,
                        startedAt,
                        item,
                        ex);
                }
                return validation;
            }

            var now = DateTimeOffset.UtcNow;
            if (request.ExpectedVersion.HasValue)
            {
                var decisionValidation = ValidateCaseworkCommand(item, command);
                if (decisionValidation is not null)
                {
                    return BindTransitionOutcome(decisionValidation, command, inputHash, startedAt);
                }
            }
            var approval = _workflowService.Apply(item, new ReconciliationCaseTransitionCommand(request.BreakId, ReconciliationCaseTransitionAction.RequestApproval, request.ResolvedBy, request.OperatorRationale, ["resolution-note"]), now);
            if (approval.Status != ReconciliationBreakQueueTransitionStatus.Success || approval.Item is null)
            {
                return approval;
            }
            var dispositionEvidenceHash = HashPayload(
                $"meridian.reconciliation-legacy-resolve.v1\n{JsonSerializer.Serialize(request, _jsonOptions)}")!;
            var updated = approval.Item with
            {
                Status = ReconciliationBreakQueueStatus.Resolved,
                LifecycleState = ReconciliationCaseLifecycleState.Resolved,
                ResolvedBy = request.ResolvedBy,
                ResolvedAt = now,
                ResolutionNote = request.ResolutionNote,
                RootCauseCode = request.Status == ReconciliationBreakQueueStatus.Dismissed ? "DismissedFalsePositive" : request.RootCauseCode ?? approval.Item.RootCauseCode,
                ResolutionCode = request.Status == ReconciliationBreakQueueStatus.Dismissed ? "DismissedFalsePositive" : request.ResolutionCode ?? approval.Item.ResolutionCode ?? "LegacyResolved",
                SignoffStatus = request.Status == ReconciliationBreakQueueStatus.Dismissed ? "dismissed-false-positive" : "ready-for-signoff",
                Disposition = ReconciliationBreakDispositionDto.Resolved,
                DispositionReason = request.OperatorRationale,
                DispositionApprovedBy = request.ResolvedBy,
                DispositionEvidenceHash = dispositionEvidenceHash,
                DisposedAt = now,
                EvidenceLinks = (approval.Item.EvidenceLinks ?? [])
                    .Append($"urn:sha256:{dispositionEvidenceHash}")
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                BlockedOutputs = [],
                SignoffHistory = (item.SignoffHistory ?? []).Concat(
                [
                    new ReconciliationCaseSignoffRecord(request.ResolvedBy, item.RequiredSignoffRole ?? "operator", request.Status == ReconciliationBreakQueueStatus.Dismissed ? "DismissedFalsePositive" : request.Status.ToString(), request.OperatorRationale, now)
                ]).ToArray()
            };

            updated = StampComputedFields(updated, now);
            var state = CaptureState();
            _items[request.BreakId] = updated;
            await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                BreakId: request.BreakId,
                EventType: request.Status == ReconciliationBreakQueueStatus.Resolved ? "Resolved" : "Dismissed",
                PreviousStatus: item.Status,
                NewStatus: updated.Status,
                PreviousLifecycleState: item.LifecycleState,
                NewLifecycleState: updated.LifecycleState,
                OccurredAt: now,
                AssignedTo: updated.AssignedTo,
                ReviewedBy: updated.ReviewedBy,
                ResolvedBy: request.ResolvedBy,
                Note: request.ResolutionNote,
                ExceptionRoute: updated.ExceptionRoute,
                ToleranceBand: updated.ToleranceBand,
                RequiredSignoffRole: updated.RequiredSignoffRole,
                SignoffStatus: updated.SignoffStatus,
                ExternalAccountId: updated.ExternalAccountId,
                CustodianId: updated.CustodianId,
                UpstreamSyncCursor: updated.UpstreamSyncCursor,
                Actor: request.ResolvedBy,
                BeforePayload: JsonSerializer.Serialize(item, _jsonOptions),
                AfterPayload: JsonSerializer.Serialize(updated, _jsonOptions),
                CorrelationId: command.CorrelationId,
                CommandId: command.CommandId,
                Source: command.Source,
                Reason: command.Reason), ct).ConfigureAwait(false);
            var retainedAudit = _auditEvents[^1];
            var successOutcome = CreateTransitionOutcome(
                command,
                inputHash,
                OperationTerminalState.Succeeded,
                startedAt,
                updated,
                null,
                retainedAudit);
            _commandReceipts[command.CommandId] = new CaseworkCommandReceipt(
                command.CommandId,
                command.BreakId,
                command.Action,
                inputHash,
                updated,
                successOutcome,
                AccessScope: scope);
            try
            {
                await PersistSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
            {
                RestoreState(state);
                return CreateLegacyPersistenceFailure(
                    "reconciliation.casework.resolve",
                    request.BreakId,
                    inputHash,
                    startedAt,
                    item,
                    ex);
            }

            return new ReconciliationBreakQueueTransitionResult(ReconciliationBreakQueueTransitionStatus.Success, updated)
            {
                Outcome = successOutcome
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ReconciliationBreakQueueTransitionResult> ApplyCaseworkCommandAsync(
        ReconciliationCaseworkCommand command,
        CancellationToken ct = default)
        => ApplyCaseworkCommandCoreAsync(null, command, ct);

    public Task<ReconciliationBreakQueueTransitionResult> ApplyCaseworkCommandAsync(
        ReconciliationBreakQueueScope scope,
        ReconciliationCaseworkCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ApplyCaseworkCommandCoreAsync(scope, command, ct);
    }

    private Task<ReconciliationBreakQueueTransitionResult> ApplyCaseworkCommandCoreAsync(
        ReconciliationBreakQueueScope? scope,
        ReconciliationCaseworkCommand command,
        CancellationToken ct)
        => RetryOnConcurrencyConflictAsync(() => ApplyCaseworkCommandOnceAsync(scope, command, ct), ct);

    private async Task<ReconciliationBreakQueueTransitionResult> ApplyCaseworkCommandOnceAsync(
        ReconciliationBreakQueueScope? scope,
        ReconciliationCaseworkCommand command,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        var startedAt = DateTimeOffset.UtcNow;
        var inputHash = ComputeCommandInputHash(command);
        if (string.IsNullOrWhiteSpace(command.CommandId))
        {
            return BindTransitionOutcome(
                Invalid(null, "Command id is required.", ReconciliationBreakQueueTransitionErrorCode.InvalidRequest, ["commandId"]),
                command,
                inputHash,
                startedAt);
        }
        if (string.IsNullOrWhiteSpace(command.Actor))
        {
            return BindTransitionOutcome(
                Invalid(null, "Actor is required.", ReconciliationBreakQueueTransitionErrorCode.MissingActor),
                command,
                inputHash,
                startedAt);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var mutationLease = await AcquireBreakScopedMutationLeaseAsync(
                ct, command.BreakId, command.SupersedingBreakId).ConfigureAwait(false);
            ResetCachedState();
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            if (!_items!.TryGetValue(command.BreakId, out var item) ||
                (scope is not null && !scope.Owns(item)))
            {
                return BindTransitionOutcome(
                    ScopeNotFoundResult(),
                    command,
                    inputHash,
                    startedAt);
            }

            if (_commandReceipts.TryGetValue(command.CommandId, out var receipt))
            {
                if (scope is not null && !AccessScopeEquals(receipt.AccessScope, scope))
                {
                    return BindTransitionOutcome(
                        ScopeNotFoundResult(),
                        command,
                        inputHash,
                        startedAt);
                }

                if (!receipt.LegacyUnverified &&
                    string.Equals(receipt.BreakId, command.BreakId, StringComparison.OrdinalIgnoreCase) &&
                    receipt.Action == command.Action &&
                    string.Equals(receipt.InputHashSha256, inputHash, StringComparison.Ordinal))
                {
                    var replayAuditCount = _auditEvents.Count;
                    await AppendCaseworkReplayAuditAsync(
                        command,
                        item,
                        "CaseworkReplayAccepted",
                        "Exact command replay returned the retained terminal receipt without reapplying the transition.",
                        ct).ConfigureAwait(false);
                    try
                    {
                        await PersistSnapshotAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
                    {
                        _auditEvents.RemoveRange(replayAuditCount, _auditEvents.Count - replayAuditCount);
                        return CreatePersistenceFailure(command, inputHash, startedAt, receipt.Result, ex);
                    }
                    var replay = new ReconciliationBreakQueueTransitionResult(
                        ReconciliationBreakQueueTransitionStatus.Success,
                        receipt.Result)
                    {
                        Outcome = receipt.Outcome ?? CreateTransitionOutcome(
                            command,
                            inputHash,
                            OperationTerminalState.Succeeded,
                            startedAt,
                            receipt.Result,
                            null,
                            null)
                    };
                    return replay;
                }

                var conflictAuditCount = _auditEvents.Count;
                const string conflictReason = "Command id was already used for a different reconciliation casework input.";
                await AppendCaseworkReplayAuditAsync(
                        command,
                        item,
                    "CaseworkReplayConflict",
                    conflictReason,
                    ct).ConfigureAwait(false);
                try
                {
                    await PersistSnapshotAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
                {
                    _auditEvents.RemoveRange(conflictAuditCount, _auditEvents.Count - conflictAuditCount);
                    return CreatePersistenceFailure(command, inputHash, startedAt, item, ex);
                }

                return BindTransitionOutcome(new ReconciliationBreakQueueTransitionResult(
                    ReconciliationBreakQueueTransitionStatus.Conflict,
                    item,
                    conflictReason,
                    ReconciliationBreakQueueTransitionErrorCode.CommandIdConflict),
                    command,
                    inputHash,
                    startedAt);
            }

            var successorValidation = ValidateSupersessionSuccessor(item, command, _items);
            if (successorValidation is not null)
            {
                return BindTransitionOutcome(
                    successorValidation,
                    command,
                    inputHash,
                    startedAt);
            }

            var validation = ValidateCloseScopeMutation(item, command)
                ?? ValidateCaseworkCommand(item, command)
                ?? await ValidatePreparerApprovalReferenceAsync(item, command, ct).ConfigureAwait(false);
            if (validation is not null)
            {
                try
                {
                    await AppendCaseworkRejectedAuditAsync(item, command, validation, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
                {
                    return CreatePersistenceFailure(command, inputHash, startedAt, item, ex);
                }

                return BindTransitionOutcome(validation, command, inputHash, startedAt);
            }

            var now = DateTimeOffset.UtcNow;
            var next = ApplyCaseworkMutation(item, command, now);
            next = StatementCaseworkHandoffObligation.MarkPending(item, command, next);
            next = StampComputedFields(next, now);
            var auditCount = _auditEvents.Count;
            _items[command.BreakId] = next;
            var primaryAudit = CreateAudit(command, item, next, now);
            await AppendAuditAsync(primaryAudit, ct).ConfigureAwait(false);
            if (HasSlaChanged(item, next))
            {
                await AppendAuditAsync(CreateAudit(command, item, next, now) with { EventType = next.SlaState == ReconciliationCaseSlaState.Breached ? "SlaBreached" : "SlaChanged" }, ct).ConfigureAwait(false);
            }
            var retainedAudit = _auditEvents[auditCount];
            var successOutcome = CreateTransitionOutcome(
                command,
                inputHash,
                OperationTerminalState.Succeeded,
                startedAt,
                next,
                null,
                retainedAudit);
            _commandReceipts[command.CommandId] = new CaseworkCommandReceipt(
                command.CommandId,
                command.BreakId,
                command.Action,
                inputHash,
                next,
                successOutcome,
                AccessScope: scope);

            try
            {
                await PersistSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
            {
                _items[command.BreakId] = item;
                _auditEvents.RemoveRange(auditCount, _auditEvents.Count - auditCount);
                _commandReceipts.Remove(command.CommandId);
                return CreatePersistenceFailure(command, inputHash, startedAt, item, ex);
            }
            return new ReconciliationBreakQueueTransitionResult(
                ReconciliationBreakQueueTransitionStatus.Success,
                next)
            {
                Outcome = successOutcome
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ReconciliationBulkCaseworkResult> ApplyBulkCaseworkAsync(
        ReconciliationBulkCaseworkRequest request,
        CancellationToken ct = default)
        => ApplyBulkCaseworkCoreAsync(null, request, ct);

    public Task<ReconciliationBulkCaseworkResult> ApplyBulkCaseworkAsync(
        ReconciliationBreakQueueScope scope,
        ReconciliationBulkCaseworkRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ApplyBulkCaseworkCoreAsync(scope, request, ct);
    }

    private Task<ReconciliationBulkCaseworkResult> ApplyBulkCaseworkCoreAsync(
        ReconciliationBreakQueueScope? scope,
        ReconciliationBulkCaseworkRequest request,
        CancellationToken ct)
        => RetryOnConcurrencyConflictAsync(() => ApplyBulkCaseworkOnceAsync(scope, request, ct), ct);

    private async Task<ReconciliationBulkCaseworkResult> ApplyBulkCaseworkOnceAsync(
        ReconciliationBreakQueueScope? scope,
        ReconciliationBulkCaseworkRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = DateTimeOffset.UtcNow;
        var inputHash = ComputeBulkInputHash(request);
        var requestProblem = ValidateBulkRequest(request);
        if (requestProblem is not null)
        {
            return CreateRejectedBulkResult(request, inputHash, startedAt, requestProblem);
        }

        var breakIds = request.BreakIds.ToArray();
        var bulkActionId = request.CommandId;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var mutationLease = await AcquireMutationLeaseAsync(ct).ConfigureAwait(false);
            ResetCachedState();
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var hasCommandResult = _bulkResults.ContainsKey(request.CommandId);
            var hasIdempotencyResult =
                _bulkResultIdsByIdempotencyKey.TryGetValue(request.IdempotencyKey, out var idempotentBulkActionId) &&
                _bulkResults.ContainsKey(idempotentBulkActionId);
            if ((hasCommandResult || hasIdempotencyResult) && scope is not null)
            {
                var retainedBulkActionId = hasCommandResult
                    ? request.CommandId
                    : idempotentBulkActionId!;
                if (!_bulkReceipts.TryGetValue(retainedBulkActionId, out var scopedReceipt) ||
                    !AccessScopeEquals(scopedReceipt.AccessScope, scope))
                {
                    return CreateRejectedBulkResult(
                        request,
                        inputHash,
                        startedAt,
                        "One or more reconciliation cases were not found.",
                        ReconciliationBreakQueueTransitionErrorCode.InvalidRequest);
                }
            }

            if (hasCommandResult || hasIdempotencyResult)
            {
                var retainedBulkActionId = hasCommandResult
                    ? request.CommandId
                    : idempotentBulkActionId!;
                if (hasCommandResult && hasIdempotencyResult &&
                    !string.Equals(request.CommandId, idempotentBulkActionId, StringComparison.OrdinalIgnoreCase))
                {
                    return await RetainBulkReplayConflictAsync(
                        request,
                        inputHash,
                        startedAt,
                        "The command id and idempotency key are already bound to different bulk actions.",
                        scope,
                        ct).ConfigureAwait(false);
                }

                if (_bulkReceipts.TryGetValue(retainedBulkActionId, out var retainedReceipt) &&
                    !retainedReceipt.LegacyUnverified &&
                    string.Equals(retainedReceipt.CommandId, request.CommandId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(retainedReceipt.IdempotencyKey, request.IdempotencyKey, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(retainedReceipt.InputHashSha256, inputHash, StringComparison.Ordinal))
                {
                    var replayAuditCount = _auditEvents.Count;
                    await AppendBulkReplayAuditAsync(
                        request,
                        "BulkActionReplayAccepted",
                        "Exact bulk replay returned the retained terminal receipt without reapplying case mutations.",
                        scope,
                        ct).ConfigureAwait(false);
                    try
                    {
                        await PersistSnapshotAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
                    {
                        _auditEvents.RemoveRange(replayAuditCount, _auditEvents.Count - replayAuditCount);
                        return CreatePersistenceFailedBulkResult(request, inputHash, startedAt, _items!, ex);
                    }
                    return retainedReceipt.Result;
                }

                return await RetainBulkReplayConflictAsync(
                    request,
                    inputHash,
                    startedAt,
                    "The command id or idempotency key was already used for a different reconciliation bulk request.",
                    scope,
                    ct).ConfigureAwait(false);
            }

            ReviewedBulkVersions? reviewedVersions = null;
            if (!request.DryRun && (request.RequireReviewedPreview || request.PreviewBulkActionId is not null))
            {
                reviewedVersions = ReadReviewedBulkVersions(request, scope, inputHash);
                if (reviewedVersions is null)
                    return CreateRejectedBulkResult(request, inputHash, startedAt,
                        "Run a fresh bulk preview for this exact action and execute its eligible cases together.",
                        ReconciliationBreakQueueTransitionErrorCode.InvalidRequest);
            }

            var successorChanged = reviewedVersions?.SuccessorVersion is { } successorVersion
                && (!_items!.TryGetValue(request.SupersedingBreakId!.Trim(), out var successor) || successor.Version != successorVersion);
            var originalItems = new Dictionary<string, ReconciliationBreakQueueItem>(_items!, StringComparer.OrdinalIgnoreCase);
            var auditCount = _auditEvents.Count;
            var beforeBulkPayload = JsonSerializer.Serialize(request, _jsonOptions);
            await AppendAuditAsync(new ReconciliationBreakQueueAuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                BreakId: bulkActionId,
                EventType: "BulkActionRequested",
                PreviousStatus: null,
                NewStatus: ReconciliationBreakQueueStatus.Open,
                PreviousLifecycleState: null,
                NewLifecycleState: ReconciliationCaseLifecycleState.Open,
                OccurredAt: DateTimeOffset.UtcNow,
                AssignedTo: request.Assignee,
                ReviewedBy: null,
                ResolvedBy: null,
                Note: request.Note,
                Actor: request.Actor,
                BeforePayload: beforeBulkPayload,
                CorrelationId: request.CorrelationId,
                CommandId: bulkActionId,
                Source: request.Source,
                Reason: request.Reason)
            {
                TenantId = scope?.TenantId,
                CompanyId = scope?.CompanyId
            }, ct).ConfigureAwait(false);

            var prepared = new List<PreparedBulkCasework>(breakIds.Length);
            var pendingSupersessionEdges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var breakId in breakIds)
            {
                if (!_items!.TryGetValue(breakId, out var item) ||
                    (scope is not null && !scope.Owns(item)))
                {
                    prepared.Add(new PreparedBulkCasework(
                        breakId,
                        null,
                        null,
                        new ReconciliationBreakQueueTransitionResult(
                            ReconciliationBreakQueueTransitionStatus.NotFound,
                            null,
                            "Break was not found.")));
                    continue;
                }

                var command = new ReconciliationCaseworkCommand(
                    BreakId: breakId,
                    Action: request.Action,
                    Actor: request.Actor,
                    CommandId: $"{bulkActionId}:{breakId}",
                    CorrelationId: request.CorrelationId,
                    Source: request.Source,
                    ExpectedVersion: reviewedVersions is not null ? reviewedVersions.Cases[breakId]
                        : request.ExpectedVersions is not null && request.ExpectedVersions.TryGetValue(breakId, out var reviewedVersion)
                            ? reviewedVersion : request.ExpectedVersions is null ? item.Version : -1,
                    Reason: request.Reason,
                    Assignee: request.Assignee,
                    Priority: request.Priority,
                    Status: request.Status,
                    Note: request.Note,
                    RootCauseCode: request.RootCauseCode,
                    ResolutionCode: request.ResolutionCode,
                    EvidenceLinks: request.EvidenceLinks,
                    ActionOrigin: request.ActionOrigin,
                    ApprovalActor: request.ApprovalActor,
                    ApprovalReference: request.ApprovalReference,
                    SupersedingBreakId: request.SupersedingBreakId);
                var review = ManualMatchReview(item, command, request);
                var validation = successorChanged
                    ? new ReconciliationBreakQueueTransitionResult(ReconciliationBreakQueueTransitionStatus.Conflict, item,
                        "The superseding case version changed since preview.", ReconciliationBreakQueueTransitionErrorCode.ConcurrencyConflict)
                    : ValidateCloseScopeMutation(item, command)
                    ?? ValidateSupersessionSuccessor(
                        item,
                        command,
                        _items,
                        pendingSupersessionEdges)
                    ?? (review is null ? ValidateCaseworkCommand(item, command)
                        : ValidateCaseworkCommand(item, review)
                          ?? ValidateCaseworkCommand(ApplyCaseworkMutation(item, review, startedAt), command))
                    ?? await ValidatePreparerApprovalReferenceAsync(item, command, ct).ConfigureAwait(false);
                if (validation is null &&
                    command.Action == ReconciliationCaseworkAction.Supersede &&
                    !string.IsNullOrWhiteSpace(command.SupersedingBreakId))
                {
                    pendingSupersessionEdges[item.BreakId] = command.SupersedingBreakId;
                }
                prepared.Add(new PreparedBulkCasework(breakId, item, command, validation));
            }

            var hasValidationFailures = prepared.Any(static entry => entry.Validation is not null);
            var atomicBatchBlocked = hasValidationFailures && !request.AllowPartialSuccess;
            var results = new List<ReconciliationBulkCaseworkCaseResult>(prepared.Count);
            foreach (var entry in prepared)
            {
                if (entry.Validation is not null)
                {
                    await AppendBulkFailureAuditAsync(request, entry, bulkActionId, scope, ct).ConfigureAwait(false);
                    results.Add(new ReconciliationBulkCaseworkCaseResult(
                        entry.BreakId,
                        Succeeded: false,
                        WouldSucceed: false,
                        Error: entry.Validation.Error,
                        Item: entry.Item));
                    continue;
                }

                if (atomicBatchBlocked)
                {
                    var error = "The case was not changed because another case failed validation and partial success was disabled.";
                    await AppendAuditAsync(CreateAudit(entry.Command!, entry.Item!, entry.Item!, DateTimeOffset.UtcNow) with
                    {
                        EventType = "BulkActionCaseBlocked",
                        Reason = error
                    }, ct).ConfigureAwait(false);
                    results.Add(new ReconciliationBulkCaseworkCaseResult(
                        entry.BreakId,
                        Succeeded: false,
                        WouldSucceed: true,
                        Error: error,
                        Item: entry.Item));
                    continue;
                }

                if (request.DryRun)
                {
                    await AppendAuditAsync(CreateAudit(entry.Command!, entry.Item!, entry.Item!, DateTimeOffset.UtcNow) with
                    {
                        EventType = "BulkActionCaseValidated",
                        Reason = "Dry-run validation succeeded; no case state was changed."
                    }, ct).ConfigureAwait(false);
                    results.Add(new ReconciliationBulkCaseworkCaseResult(
                        entry.BreakId,
                        Succeeded: false,
                        WouldSucceed: true,
                        Error: null,
                        Item: entry.Item));
                    continue;
                }

                var now = DateTimeOffset.UtcNow;
                var before = entry.Item!;
                if (ManualMatchReview(before, entry.Command!, request) is { } review)
                {
                    var investigating = ApplyCaseworkMutation(before, review, now);
                    await AppendAuditAsync(CreateAudit(review, before, investigating, now), ct).ConfigureAwait(false);
                    before = investigating;
                }
                var next = ApplyCaseworkMutation(before, entry.Command!, now);
                if (request.ManualMatchGroup is { } match)
                    next = next with { ManualMatchGroup = match };
                next = StatementCaseworkHandoffObligation.MarkPending(before, entry.Command!, next);
                next = StampComputedFields(next, now);
                _items![entry.BreakId] = next;
                await AppendAuditAsync(CreateAudit(entry.Command!, before, next, now) with { EventType = "BulkActionCaseSucceeded" }, ct).ConfigureAwait(false);
                if (HasSlaChanged(entry.Item!, next))
                {
                    await AppendAuditAsync(CreateAudit(entry.Command!, entry.Item!, next, now) with
                    {
                        EventType = next.SlaState == ReconciliationCaseSlaState.Breached ? "SlaBreached" : "SlaChanged"
                    }, ct).ConfigureAwait(false);
                }
                results.Add(new ReconciliationBulkCaseworkCaseResult(entry.BreakId, true, true, null, next));
            }

            var successCount = results.Count(result => request.DryRun ? result.WouldSucceed : result.Succeeded);
            var failureCount = results.Count - successCount;
            ReconciliationBulkReviewedCaseVersion? reviewedSuccessor = null;
            if (request.DryRun && request.Action == ReconciliationCaseworkAction.Supersede
                && results.Any(static result => result.WouldSucceed && result.Error is null)
                && _items!.TryGetValue(request.SupersedingBreakId!.Trim(), out var target))
            {
                reviewedSuccessor = new ReconciliationBulkReviewedCaseVersion(target.BreakId, target.Version);
                await AppendAuditAsync(CreateAudit(prepared.First(static entry => entry.Validation is null).Command!, target, target,
                    DateTimeOffset.UtcNow) with
                {
                    BreakId = target.BreakId,
                    CommandId = bulkActionId,
                    EventType = "BulkActionSuccessorReviewed"
                }, ct).ConfigureAwait(false);
            }
            var outcome = CreateBulkOutcome(
                request,
                inputHash,
                startedAt,
                results,
                persistenceFailure: null,
                receiptRetained: true);
            var result = new ReconciliationBulkCaseworkResult(
                bulkActionId,
                request.IdempotencyKey,
                request.DryRun,
                breakIds.Length,
                successCount,
                failureCount,
                results.ToArray())
            {
                InputHashSha256 = inputHash,
                Outcome = outcome,
                ReviewProtocol = request.DryRun ? 1 : null,
                ReviewedSuccessor = reviewedSuccessor
            };
            _bulkResults[bulkActionId] = result;
            _bulkResultIdsByIdempotencyKey[request.IdempotencyKey] = bulkActionId;
            _bulkReceipts[bulkActionId] = new BulkCaseworkReceipt(
                bulkActionId,
                request.CommandId,
                request.IdempotencyKey,
                inputHash,
                result,
                AccessScope: scope)
            {
                PreviewBulkActionId = reviewedVersions is null ? null : request.PreviewBulkActionId
            };
            try
            {
                await PersistSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ReconciliationBreakQueueConcurrencyException)
            {
                _items = originalItems;
                _auditEvents.RemoveRange(auditCount, _auditEvents.Count - auditCount);
                _bulkResults.Remove(bulkActionId);
                _bulkResultIdsByIdempotencyKey.Remove(request.IdempotencyKey);
                _bulkReceipts.Remove(bulkActionId);
                return CreatePersistenceFailedBulkResult(request, inputHash, startedAt, originalItems, ex);
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ReconciliationBulkCaseworkResult?> GetBulkCaseworkResultAsync(string bulkActionIdOrIdempotencyKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bulkActionIdOrIdempotencyKey);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            if (_bulkResults.TryGetValue(bulkActionIdOrIdempotencyKey, out var byId))
            {
                return byId;
            }

            return _bulkResultIdsByIdempotencyKey.TryGetValue(bulkActionIdOrIdempotencyKey, out var bulkActionId) &&
                _bulkResults.TryGetValue(bulkActionId, out var byIdempotencyKey)
                    ? byIdempotencyKey
                    : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ReconciliationBulkCaseworkResult?> GetBulkCaseworkResultAsync(
        ReconciliationBreakQueueScope scope,
        string bulkActionIdOrIdempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(bulkActionIdOrIdempotencyKey);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var bulkActionId = _bulkResults.ContainsKey(bulkActionIdOrIdempotencyKey)
                ? bulkActionIdOrIdempotencyKey
                : _bulkResultIdsByIdempotencyKey.GetValueOrDefault(bulkActionIdOrIdempotencyKey);
            if (bulkActionId is null ||
                !_bulkReceipts.TryGetValue(bulkActionId, out var receipt) ||
                !AccessScopeEquals(receipt.AccessScope, scope))
            {
                return null;
            }

            return _bulkResults.GetValueOrDefault(bulkActionId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ReconciliationBreakQueueAuditEvent>> GetAuditHistoryAsync(string breakId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);
        ReconciliationBreakQueueAuditEvent[] all;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            all = _auditEvents.ToArray();
        }
        finally
        {
            _gate.Release();
        }

        return BuildAuditHistory(all, breakId);
    }

    public async Task<IReadOnlyList<ReconciliationBreakQueueAuditEvent>> GetAuditHistoryAsync(
        ReconciliationBreakQueueScope scope,
        string breakId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);
        ReconciliationBreakQueueAuditEvent[] scoped;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            scoped = _auditEvents
                .Where(entry =>
                    string.Equals(entry.TenantId, scope.TenantId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.CompanyId, scope.CompanyId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }

        return BuildAuditHistory(scoped, breakId);
    }

    private static IReadOnlyList<ReconciliationBreakQueueAuditEvent> BuildAuditHistory(
        IReadOnlyList<ReconciliationBreakQueueAuditEvent> all,
        string breakId)
    {
        // Follow "BreakIdMigrated" links so a re-keyed case surfaces its full pre-migration trail,
        // which remains stored immutably under the superseded break id (the migration event carries
        // the prior item — and thus the prior break id — in its BeforePayload).
        var relevantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { breakId };
        var pending = new Queue<string>();
        pending.Enqueue(breakId);
        while (pending.Count > 0)
        {
            var currentId = pending.Dequeue();
            foreach (var migration in all.Where(entry =>
                entry.EventType == "BreakIdMigrated"
                && string.Equals(entry.BreakId, currentId, StringComparison.OrdinalIgnoreCase)))
            {
                var previousId = TryReadBreakIdFromPayload(migration.BeforePayload);
                if (previousId is not null && relevantIds.Add(previousId))
                {
                    pending.Enqueue(previousId);
                }
            }
        }

        return all
            .Where(entry => relevantIds.Contains(entry.BreakId))
            .OrderBy(static entry => entry.Sequence)
            .ThenBy(static entry => entry.OccurredAt)
            .ToArray();
    }

    private static string? TryReadBreakIdFromPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("breakId", out var value)
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }


    public async Task<ReconciliationBreakQueueItem?> RebuildSnapshotFromAuditAsync(string breakId, CancellationToken ct = default)
    {
        var history = await GetAuditHistoryAsync(breakId, ct).ConfigureAwait(false);
        ReconciliationBreakQueueItem? rebuilt = null;
        foreach (var auditEvent in history.OrderBy(static entry => entry.Sequence).ThenBy(static entry => entry.OccurredAt))
        {
            if (string.Equals(auditEvent.EventType, "CaseDeleted", StringComparison.Ordinal))
            {
                rebuilt = null;
                continue;
            }
            if (string.IsNullOrWhiteSpace(auditEvent.AfterPayload))
            {
                continue;
            }

            rebuilt = JsonSerializer.Deserialize<ReconciliationBreakQueueItem>(auditEvent.AfterPayload, _jsonOptions)
                ?? throw new InvalidDataException(
                    $"Reconciliation audit event '{auditEvent.EventId}' retained a null case snapshot.");
        }

        return rebuilt;
    }

    public async Task<ReconciliationBreakQueueItem?> RebuildSnapshotFromAuditAsync(
        ReconciliationBreakQueueScope scope,
        string breakId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var history = await GetAuditHistoryAsync(scope, breakId, ct).ConfigureAwait(false);
        ReconciliationBreakQueueItem? rebuilt = null;
        foreach (var auditEvent in history.OrderBy(static entry => entry.Sequence).ThenBy(static entry => entry.OccurredAt))
        {
            if (string.Equals(auditEvent.EventType, "CaseDeleted", StringComparison.Ordinal))
            {
                rebuilt = null;
                continue;
            }

            if (string.IsNullOrWhiteSpace(auditEvent.AfterPayload))
            {
                continue;
            }

            var candidate = JsonSerializer.Deserialize<ReconciliationBreakQueueItem>(auditEvent.AfterPayload, _jsonOptions)
                ?? throw new InvalidDataException(
                    $"Reconciliation audit event '{auditEvent.EventId}' retained a null case snapshot.");
            if (!scope.Owns(candidate))
            {
                return null;
            }

            rebuilt = candidate;
        }

        return rebuilt;
    }

}
