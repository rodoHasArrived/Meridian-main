using System.Globalization;
using System.Text.Json;
using Meridian.Application.Accounting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Meridian.Contracts.Text.TextPrimitives;
using Meridian.Contracts.Integrity;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Persisted, explicitly configured portfolio scope for one daily valuation schedule.
/// Positions are resolved from named durable account snapshots unless an explicitly timestamped
/// static override is selected; an unqualified retained position list is never replayed.
/// </summary>
public sealed record DailyValuationScheduleWorkItem(
    string ScheduleId,
    string FundProfileId,
    string Currency,
    string Actor,
    Guid LedgerBookId,
    Guid PeriodId,
    DateTimeOffset NextRunAtUtc,
    IReadOnlyList<MarkToMarketPosition> Positions,
    string PolicyId,
    string PolicyName,
    string ValuationMethod,
    string PolicyApprovedBy,
    DateTimeOffset PolicyApprovedAtUtc,
    string Reason,
    int MaximumMarkAgeDays = 3,
    DailyPortfolioPriceConfidence MinimumConfidence = DailyPortfolioPriceConfidence.Medium,
    bool RequireCompleteCoverage = true,
    bool IsEnabled = true,
    string? ClosePeriodId = null,
    string? EntityId = null,
    string? TenantId = null,
    string? CompanyId = null,
    DailyValuationScheduleStateDto State = DailyValuationScheduleStateDto.Scheduled,
    DateTimeOffset? LastRunAtUtc = null,
    DateTimeOffset? LastScheduledForUtc = null,
    Guid? JournalEntryId = null,
    string? LastSummary = null,
    IReadOnlyList<OperationsEvidenceLinkDto>? EvidenceLinks = null,
    IReadOnlyList<string>? Blockers = null,
    IReadOnlyList<DailyValuationPositionSnapshotScope>? PositionSnapshotScopes = null,
    bool UseStaticPositionOverride = false,
    DateTimeOffset? StaticPositionsAsOfUtc = null,
    int MaximumPositionAgeDays = 1,
    string? StaticPositionHash = null,
    IReadOnlyList<Guid>? JournalEntryIds = null,
    string? BatchCorrelationId = null,
    string? CreatedBy = null,
    string? LastConfiguredBy = null)
{
    public IReadOnlyList<OperationsEvidenceLinkDto> EvidenceLinks { get; init; } = EvidenceLinks ?? [];

    public IReadOnlyList<string> Blockers { get; init; } = Blockers ?? [];

    public IReadOnlyList<DailyValuationPositionSnapshotScope> PositionSnapshotScopes { get; init; } =
        PositionSnapshotScopes ?? [];

    public IReadOnlyList<Guid> JournalEntryIds { get; init; } = JournalEntryIds ?? [];

    private readonly IReadOnlyList<DailyValuationExclusionDto>? _exclusions;
    private readonly IReadOnlyList<DailyValuationExcludedHoldingDto>? _excludedHoldings;

    /// <summary>Configured, audited exclusions of securities that the daily mark refuses and another method values.</summary>
    public IReadOnlyList<DailyValuationExclusionDto> Exclusions { get => _exclusions ?? []; init => _exclusions = value; }

    /// <summary>What the latest run left unmarked under <see cref="Exclusions"/>.</summary>
    public IReadOnlyList<DailyValuationExcludedHoldingDto> ExcludedHoldings { get => _excludedHoldings ?? []; init => _excludedHoldings = value; }
}

/// <summary>Durable source of explicitly configured portfolio scopes for EOD valuation.</summary>
public interface IDailyValuationPortfolioSource
{
    Task<IReadOnlyList<DailyValuationScheduleWorkItem>> ListAsync(CancellationToken ct = default);

    Task<DailyValuationScheduleWorkItem?> GetAsync(string scheduleId, CancellationToken ct = default);

    Task<DailyValuationScheduleWorkItem> SaveAsync(
        DailyValuationScheduleWorkItem workItem,
        CancellationToken ct = default);
}

/// <summary>In-memory schedule source used for deterministic scheduling tests and composition.</summary>
public sealed class InMemoryDailyValuationPortfolioSource :
    IDailyValuationPortfolioSource,
    IDailyValuationScheduleStatusSource
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DailyValuationScheduleWorkItem> _items =
        new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<DailyValuationScheduleWorkItem>> ListAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<DailyValuationScheduleWorkItem>>(
                _items.Values
                    .OrderBy(static item => item.NextRunAtUtc)
                    .ThenBy(static item => item.ScheduleId, StringComparer.OrdinalIgnoreCase)
                    .ToArray());
        }
    }

    public Task<DailyValuationScheduleWorkItem?> GetAsync(string scheduleId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        lock (_gate)
        {
            _items.TryGetValue(scheduleId.Trim(), out var item);
            return Task.FromResult(item);
        }
    }

    public Task<DailyValuationScheduleWorkItem> SaveAsync(
        DailyValuationScheduleWorkItem workItem,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = DailyValuationScheduleProjection.Normalize(workItem);
        lock (_gate)
        {
            if (_items.TryGetValue(normalized.ScheduleId, out var existing))
            {
                DailyValuationScheduleProjection.EnsureOwnershipUnchanged(existing, normalized);
            }

            _items[normalized.ScheduleId] = normalized;
        }

        return Task.FromResult(normalized);
    }

    public async Task<DailyValuationScheduleStatusDto> GetStatusAsync(
        string? fundProfileId,
        Guid? ledgerBookId,
        string? periodId,
        CancellationToken ct = default,
        string? entityId = null,
        string? tenantId = null,
        string? companyId = null)
        => DailyValuationScheduleProjection.ProjectStatus(
            await ListAsync(ct).ConfigureAwait(false),
            fundProfileId,
            ledgerBookId,
            periodId,
            entityId,
            tenantId,
            companyId);
}

/// <summary>Atomic JSON-backed daily valuation schedule source.</summary>
public sealed class FileDailyValuationPortfolioSource :
    JsonFileSnapshotStore<FileDailyValuationPortfolioSource.DailyValuationScheduleSnapshot>,
    IDailyValuationPortfolioSource,
    IDailyValuationScheduleStatusSource
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public FileDailyValuationPortfolioSource(string snapshotPath)
        : base(
            string.IsNullOrWhiteSpace(snapshotPath)
                ? throw new ArgumentException("Daily valuation schedule snapshot path is required.", nameof(snapshotPath))
                : snapshotPath,
            JsonOptions)
    {
    }

    protected override DailyValuationScheduleSnapshot CreateEmptySnapshot() => new([]);

    public async Task<IReadOnlyList<DailyValuationScheduleWorkItem>> ListAsync(CancellationToken ct = default)
        => await ReadSnapshotAsync(
            snapshot => snapshot.WorkItems
                .Select(DailyValuationScheduleProjection.HydrateCompatibilityState)
                .OrderBy(static item => item.NextRunAtUtc)
                .ThenBy(static item => item.ScheduleId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            ct).ConfigureAwait(false);

    public async Task<DailyValuationScheduleWorkItem?> GetAsync(
        string scheduleId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        var normalizedScheduleId = scheduleId.Trim();
        return await ReadSnapshotAsync(
            snapshot => snapshot.WorkItems
                .Where(item => string.Equals(item.ScheduleId, normalizedScheduleId, StringComparison.OrdinalIgnoreCase))
                .Select(DailyValuationScheduleProjection.HydrateCompatibilityState)
                .FirstOrDefault(),
            ct).ConfigureAwait(false);
    }

    public async Task<DailyValuationScheduleWorkItem> SaveAsync(
        DailyValuationScheduleWorkItem workItem,
        CancellationToken ct = default)
    {
        var normalized = DailyValuationScheduleProjection.Normalize(workItem);
        return await UpdateSnapshotAsync(
            snapshot =>
            {
                var existing = snapshot.WorkItems.FirstOrDefault(item => string.Equals(
                    item.ScheduleId,
                    normalized.ScheduleId,
                    StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    DailyValuationScheduleProjection.EnsureOwnershipUnchanged(existing, normalized);
                }

                var workItems = snapshot.WorkItems
                    .Where(item => !string.Equals(
                        item.ScheduleId,
                        normalized.ScheduleId,
                        StringComparison.OrdinalIgnoreCase))
                    .Append(normalized)
                    .OrderBy(static item => item.NextRunAtUtc)
                    .ThenBy(static item => item.ScheduleId, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return (new DailyValuationScheduleSnapshot(workItems), normalized);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<DailyValuationScheduleStatusDto> GetStatusAsync(
        string? fundProfileId,
        Guid? ledgerBookId,
        string? periodId,
        CancellationToken ct = default,
        string? entityId = null,
        string? tenantId = null,
        string? companyId = null)
        => DailyValuationScheduleProjection.ProjectStatus(
            await ListAsync(ct).ConfigureAwait(false),
            fundProfileId,
            ledgerBookId,
            periodId,
            entityId,
            tenantId,
            companyId);

    public sealed record DailyValuationScheduleSnapshot(
        IReadOnlyList<DailyValuationScheduleWorkItem> WorkItems);
}

public sealed record DailyValuationScheduledRunResult(
    string ScheduleId,
    DateTimeOffset ScheduledForUtc,
    DailyValuationScheduleStateDto State,
    string Summary,
    Guid? JournalEntryId,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<Guid>? JournalEntryIds = null,
    string? BatchCorrelationId = null)
{
    public IReadOnlyList<Guid> JournalEntryIds { get; init; } = JournalEntryIds ?? [];

    public IReadOnlyList<DailyValuationExcludedHoldingDto> ExcludedHoldings { get; init; } = [];
}

public sealed record DailyValuationScheduledBatchResult(
    DateTimeOffset EvaluatedAtUtc,
    IReadOnlyList<DailyValuationScheduledRunResult> Runs);

/// <summary>
/// Claims and executes due configured portfolios. Every due item advances exactly once per
/// scheduled timestamp; the downstream deterministic draft id makes crash retries idempotent.
/// </summary>
public sealed class DailyValuationScheduledWorker
{
    private readonly IDailyValuationPortfolioSource _portfolioSource;
    private readonly AutomatedJournalIntakeRunner _intakeRunner;
    private readonly DailyValuationPositionService? _positionService;
    private readonly ILogger<DailyValuationScheduledWorker> _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public DailyValuationScheduledWorker(
        IDailyValuationPortfolioSource portfolioSource,
        AutomatedJournalIntakeRunner intakeRunner,
        ILogger<DailyValuationScheduledWorker> logger,
        DailyValuationPositionService? positionService = null)
    {
        _portfolioSource = portfolioSource ?? throw new ArgumentNullException(nameof(portfolioSource));
        _intakeRunner = intakeRunner ?? throw new ArgumentNullException(nameof(intakeRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _positionService = positionService;
    }

    public async Task<DailyValuationScheduledBatchResult> RunDueAsync(
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
        => await RunDueCoreAsync(nowUtc, scope: null, ct).ConfigureAwait(false);

    /// <summary>
    /// Executes due schedules owned by exactly one tenant/company scope. This is the operator-route
    /// seam; the host loop intentionally uses <see cref="RunDueAsync"/> to process every scope.
    /// </summary>
    public async Task<DailyValuationScheduledBatchResult> RunDueForScopeAsync(
        DateTimeOffset nowUtc,
        string? tenantId,
        string? companyId,
        CancellationToken ct = default)
        => await RunDueCoreAsync(
            nowUtc,
            new DailyValuationOwnerScope(
                DailyValuationScheduleProjection.NormalizeOptionalScope(tenantId),
                DailyValuationScheduleProjection.NormalizeOptionalScope(companyId)),
            ct).ConfigureAwait(false);

    private async Task<DailyValuationScheduledBatchResult> RunDueCoreAsync(
        DateTimeOffset nowUtc,
        DailyValuationOwnerScope? scope,
        CancellationToken ct)
    {
        nowUtc = nowUtc.ToUniversalTime();
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var due = (await _portfolioSource.ListAsync(ct).ConfigureAwait(false))
                .Where(static item => item.IsEnabled)
                .Where(item => scope is null || scope.Matches(item))
                .Where(item => item.NextRunAtUtc <= nowUtc)
                .Where(item => item.LastScheduledForUtc != item.NextRunAtUtc ||
                               item.State == DailyValuationScheduleStateDto.Running)
                .OrderBy(static item => item.NextRunAtUtc)
                .ThenBy(static item => item.ScheduleId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var results = new List<DailyValuationScheduledRunResult>(due.Length);

            foreach (var item in due)
            {
                ct.ThrowIfCancellationRequested();
                if (!CanExecute(item))
                {
                    _logger.LogDebug(
                        "Daily valuation schedule remains pending because this host lacks its execution dependencies. ScheduleId={ScheduleId}",
                        item.ScheduleId);
                    continue;
                }

                results.Add(await RunWorkItemAsync(item, nowUtc, ct).ConfigureAwait(false));
            }

            return new DailyValuationScheduledBatchResult(nowUtc, results);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private bool CanExecute(DailyValuationScheduleWorkItem item)
        => _positionService is not null &&
           _positionService.CanResolveConfigured(item) &&
           _intakeRunner.CanRunDailyMarkToMarket;

    private sealed record DailyValuationOwnerScope(string? TenantId, string? CompanyId)
    {
        public bool Matches(DailyValuationScheduleWorkItem item)
            => string.Equals(item.TenantId, TenantId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(item.CompanyId, CompanyId, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DailyValuationScheduledRunResult> RunWorkItemAsync(
        DailyValuationScheduleWorkItem item,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        var scheduledForUtc = item.NextRunAtUtc.ToUniversalTime();
        var running = item with
        {
            State = DailyValuationScheduleStateDto.Running,
            LastScheduledForUtc = scheduledForUtc,
            LastSummary = $"Daily valuation schedule '{item.ScheduleId}' is running for {scheduledForUtc:O}.",
            JournalEntryId = null,
            JournalEntryIds = [],
            BatchCorrelationId = null,
            EvidenceLinks = [],
            Blockers = [],
            ExcludedHoldings = []
        };
        await _portfolioSource.SaveAsync(running, ct).ConfigureAwait(false);

        if (_positionService is null)
        {
            const string blocker = "Daily valuation position resolution is unavailable; no static schedule positions will be replayed implicitly.";
            return await CompleteAsync(
                running,
                nowUtc,
                DailyValuationScheduleStateDto.Blocked,
                blocker,
                journalEntryIds: [],
                batchCorrelationId: null,
                evidenceLinks: [],
                blockers: [blocker],
                ct).ConfigureAwait(false);
        }

        try
        {
            // The host loop runs outside any request, so the ledger refuses it unless it names the
            // schedule's tenant. A schedule without one stays refused where tenants are enforced.
            using var authority = TenantReadPredicate.IsResolvedTenant(item.TenantId)
                ? FundScopeTenantAuthority.Enter(item.TenantId!, $"daily-valuation:{item.ScheduleId}")
                : null;
            var positionResolution = await _positionService
                .ResolveConfiguredAsync(item, scheduledForUtc, ct)
                .ConfigureAwait(false);
            if (!positionResolution.IsReady)
            {
                var blockedSummary = positionResolution.Blockers.Count == 1
                    ? positionResolution.Blockers[0]
                    : $"Daily valuation was blocked by {positionResolution.Blockers.Count} position-scope control(s).";
                return await CompleteAsync(
                    running,
                    nowUtc,
                    DailyValuationScheduleStateDto.Blocked,
                    blockedSummary,
                    journalEntryIds: [],
                    batchCorrelationId: null,
                    positionResolution.EvidenceLinks,
                    positionResolution.Blockers,
                    ct).ConfigureAwait(false);
            }

            foreach (var note in positionResolution.Notes)
            {
                _logger.LogWarning(
                    "Daily valuation left a mark in place. ScheduleId={ScheduleId} Reason={Reason}",
                    item.ScheduleId,
                    note);
            }

            var noteSuffix = positionResolution.Notes.Count == 0
                ? string.Empty
                : $" Review: {string.Join(" ", positionResolution.Notes)}";
            if (positionResolution.Positions.Count == 0)
            {
                return await CompleteAsync(
                    running,
                    nowUtc,
                    DailyValuationScheduleStateDto.NoAdjustment,
                    "Daily valuation completed from an authoritative flat-position snapshot; no unrealized adjustment was required." + noteSuffix,
                    journalEntryIds: [],
                    batchCorrelationId: BuildBatchCorrelationId(item, scheduledForUtc),
                    positionResolution.EvidenceLinks,
                    blockers: [],
                    ct).ConfigureAwait(false);
            }

            var batchCorrelationId = BuildBatchCorrelationId(item, scheduledForUtc);
            var run = await _intakeRunner.RunDailyMarkToMarketIntakeAsync(
                new RunDailyMarkToMarketDraftIntakeRequest(
                    item.FundProfileId,
                    item.Currency,
                    item.Actor,
                    item.LedgerBookId,
                    item.PeriodId,
                    scheduledForUtc,
                    positionResolution.Positions,
                    item.PolicyId,
                    item.PolicyName,
                    item.ValuationMethod,
                    item.PolicyApprovedBy,
                    item.PolicyApprovedAtUtc,
                    item.Reason,
                    item.MaximumMarkAgeDays,
                    item.MinimumConfidence,
                    item.RequireCompleteCoverage,
                    item.EntityId,
                    item.TenantId,
                    item.CompanyId,
                    batchCorrelationId)
                { Exclusions = item.Exclusions, PositionsResolvedBySchedule = true },
                ct).ConfigureAwait(false);
            batchCorrelationId = run.BatchCorrelationId ?? batchCorrelationId;
            var excluded = run.Valuation.ExcludedHoldings;

            var journalEntryIds = run.Intake.Created.Select(static draft => draft.JournalEntryId)
                .Concat(run.Intake.Skipped.Select(static skipped => skipped.JournalEntryId))
                .Where(static id => id != Guid.Empty)
                .Distinct()
                .OrderBy(static id => id)
                .ToArray();
            var evidenceLinks = BuildEvidenceLinks(item, run, positionResolution.EvidenceLinks, nowUtc);
            var markBlockers = run.Valuation.RejectedMarks
                .Select(static rejection => $"{rejection.Symbol}: {rejection.Reason}")
                .ToArray();
            var intakeBlockers = BuildIntakeBlockers(run.Intake);
            var blockers = markBlockers.Concat(intakeBlockers).ToArray();

            // When every holding still owned is excluded, an unreleased mark of a sold one is listed for
            // review but must not stop the excluded values from being confirmed.
            if (run.Valuation.Projection is null && markBlockers.Length > 0
                && (run.Valuation.HeldMarkRejected || excluded.Count == 0))
            {
                return await CompleteAsync(
                    running,
                    nowUtc,
                    DailyValuationScheduleStateDto.Blocked,
                    $"Daily valuation was blocked because {markBlockers.Length} closing mark(s) failed trust policy.",
                    journalEntryIds,
                    batchCorrelationId,
                    evidenceLinks,
                    blockers,
                    ct,
                    excluded).ConfigureAwait(false);
            }

            if (intakeBlockers.Count > 0)
            {
                return await CompleteAsync(
                    running,
                    nowUtc,
                    DailyValuationScheduleStateDto.Blocked,
                    $"Daily valuation retained {intakeBlockers.Count} draft intake blocker(s); the batch is not ready for approval.",
                    journalEntryIds,
                    batchCorrelationId,
                    evidenceLinks,
                    blockers,
                    ct,
                    excluded).ConfigureAwait(false);
            }

            if (run.Valuation.Approvals.Count == 0)
            {
                return await CompleteAsync(
                    running,
                    nowUtc,
                    DailyValuationScheduleStateDto.NoAdjustment,
                    (run.Valuation.Projection is null && excluded.Count > 0
                        ? "Daily valuation marked nothing: every holding is excluded."
                        : "Daily valuation completed with trusted marks and no unrealized adjustment to draft.") + noteSuffix,
                    journalEntryIds: [],
                    batchCorrelationId,
                    evidenceLinks,
                    blockers,
                    ct,
                    excluded).ConfigureAwait(false);
            }

            if (journalEntryIds.Length != run.Valuation.Approvals.Count)
            {
                throw new InvalidOperationException(
                    $"Daily valuation produced {run.Valuation.Approvals.Count} governed draft(s), but intake retained {journalEntryIds.Length} draft id(s).");
            }

            var allAlreadyPosted = run.Intake.Created.Count == 0 &&
                                   run.Intake.Skipped.Count == run.Valuation.Approvals.Count &&
                                   run.Intake.Skipped.All(static skipped =>
                                       skipped.Disposition == AutomatedJournalDraftIntakeDisposition.ExistingDraftGoverned &&
                                       (skipped.ExistingStatus is ManualJournalEntryStatusDto.Posted or
                                           ManualJournalEntryStatusDto.CloseLocked));
            var state = allAlreadyPosted
                ? DailyValuationScheduleStateDto.Posted
                : DailyValuationScheduleStateDto.DraftReady;
            var summary = allAlreadyPosted
                ? $"Daily valuation idempotently confirmed all {journalEntryIds.Length} governed draft(s) in batch '{batchCorrelationId}' were already posted."
                : run.Intake.Created.Count > 0
                ? $"Daily valuation created {run.Intake.Created.Count} governed draft(s) in batch '{batchCorrelationId}' awaiting human approval."
                : $"Daily valuation idempotently reused {journalEntryIds.Length} governed draft(s) in batch '{batchCorrelationId}'.";
            return await CompleteAsync(
                running,
                nowUtc,
                state,
                summary + noteSuffix,
                journalEntryIds,
                batchCorrelationId,
                evidenceLinks,
                blockers,
                ct,
                excluded).ConfigureAwait(false);
        }
        catch (DailyValuationPendingDraftException ex)
        {
            var retainedScheduleIds = ex.PendingBatchCorrelationId is not null &&
                                      string.Equals(
                                          item.BatchCorrelationId,
                                          ex.PendingBatchCorrelationId,
                                          StringComparison.OrdinalIgnoreCase)
                ? item.JournalEntryIds
                : [];
            var retainedIds = retainedScheduleIds
                .Concat(ex.PendingJournalEntryIds)
                .Where(static id => id != Guid.Empty)
                .Distinct()
                .OrderBy(static id => id)
                .ToArray();
            return await CompleteAsync(
                running,
                nowUtc,
                DailyValuationScheduleStateDto.Blocked,
                ex.Message,
                retainedIds,
                ex.PendingBatchCorrelationId ?? BuildRecoveredBatchCorrelationId(item, retainedIds),
                [.. item.EvidenceLinks.Where(link => !link.EvidenceId.StartsWith(ExclusionEvidencePrefix(item), StringComparison.Ordinal)),
                    .. BuildExclusionEvidence(item, ex.ExcludedHoldings, nowUtc)],
                [ex.Message],
                ct,
                ex.ExcludedHoldings).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Scheduled daily valuation failed. ScheduleId={ScheduleId} FundProfileId={FundProfileId} ScheduledForUtc={ScheduledForUtc}",
                item.ScheduleId,
                item.FundProfileId,
                scheduledForUtc);
            var blocker = $"Scheduled daily valuation failed: {ex.Message}";
            return await CompleteAsync(
                running,
                nowUtc,
                DailyValuationScheduleStateDto.Failed,
                blocker,
                journalEntryIds: [],
                batchCorrelationId: null,
                evidenceLinks: [],
                blockers: [blocker],
                ct).ConfigureAwait(false);
        }
    }

    private async Task<DailyValuationScheduledRunResult> CompleteAsync(
        DailyValuationScheduleWorkItem running,
        DateTimeOffset nowUtc,
        DailyValuationScheduleStateDto state,
        string summary,
        IReadOnlyList<Guid> journalEntryIds,
        string? batchCorrelationId,
        IReadOnlyList<OperationsEvidenceLinkDto> evidenceLinks,
        IReadOnlyList<string> blockers,
        CancellationToken ct,
        IReadOnlyList<DailyValuationExcludedHoldingDto>? excludedHoldings = null)
    {
        excludedHoldings ??= [];
        summary = DailyValuationScheduleProjection.WithPartialCoverage(summary, excludedHoldings);
        var completed = running with
        {
            ExcludedHoldings = excludedHoldings,
            NextRunAtUtc = AdvanceToNextRun(running.NextRunAtUtc, nowUtc),
            State = state,
            LastRunAtUtc = nowUtc,
            JournalEntryId = journalEntryIds.FirstOrDefault() is var first && first != Guid.Empty ? first : null,
            JournalEntryIds = journalEntryIds,
            BatchCorrelationId = batchCorrelationId,
            LastSummary = summary,
            EvidenceLinks = evidenceLinks,
            Blockers = blockers
        };
        await _portfolioSource.SaveAsync(completed, ct).ConfigureAwait(false);
        return new DailyValuationScheduledRunResult(
            completed.ScheduleId,
            running.LastScheduledForUtc!.Value,
            state,
            summary,
            completed.JournalEntryId,
            blockers,
            journalEntryIds,
            batchCorrelationId)
        { ExcludedHoldings = excludedHoldings };
    }

    internal static IReadOnlyList<string> BuildIntakeBlockers(AutomatedJournalDraftIntakeResult intake)
    {
        var blockers = intake.Created
            .Where(static draft => draft.Status is
                ManualJournalEntryStatusDto.NeedsFix or
                ManualJournalEntryStatusDto.Rejected or
                ManualJournalEntryStatusDto.Reversed or
                ManualJournalEntryStatusDto.Rebooked)
            .Select(static draft =>
                $"Draft '{draft.JournalEntryId:D}' was retained as {draft.Status} and is not ready for approval.")
            .Concat(intake.Skipped
                .Where(static skipped => skipped.Disposition is
                    AutomatedJournalDraftIntakeDisposition.ProjectionFailed or
                    AutomatedJournalDraftIntakeDisposition.ExistingDraftNeedsFix or
                    AutomatedJournalDraftIntakeDisposition.ExistingDraftRejected or
                    AutomatedJournalDraftIntakeDisposition.ExistingDraftTerminal or
                    AutomatedJournalDraftIntakeDisposition.ExistingDraftReassessmentRequired)
                .Select(static skipped => skipped.Reason))
            .Where(static blocker => !string.IsNullOrWhiteSpace(blocker))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return blockers;
    }

    private static DateTimeOffset AdvanceToNextRun(DateTimeOffset scheduledForUtc, DateTimeOffset nowUtc)
    {
        var next = scheduledForUtc.ToUniversalTime().AddDays(1);
        while (next <= nowUtc)
        {
            next = next.AddDays(1);
        }

        return next;
    }

    private static IReadOnlyList<OperationsEvidenceLinkDto> BuildEvidenceLinks(
        DailyValuationScheduleWorkItem item,
        DailyMarkToMarketIntakeRunResult run,
        IReadOnlyList<OperationsEvidenceLinkDto> positionEvidence,
        DateTimeOffset capturedAtUtc)
    {
        var uris = run.Intake.Created
            .SelectMany(static draft => draft.EvidenceLinks)
            .Concat(run.Valuation.Projection?.Lines.Select(static line => line.EvidenceReference) ?? [])
            .Where(static uri => !string.IsNullOrWhiteSpace(uri))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return positionEvidence.Concat(uris.Select((uri, index) => new OperationsEvidenceLinkDto(
                $"daily-valuation:{item.ScheduleId}:{index + 1}",
                "Trusted daily closing mark",
                uri,
                "daily-valuation-scheduler",
                capturedAtUtc)))
            .Concat(BuildExclusionEvidence(item, run.Valuation.ExcludedHoldings, capturedAtUtc))
            .ToArray();
    }

    private static string ExclusionEvidencePrefix(DailyValuationScheduleWorkItem item) => $"daily-valuation-excluded:{item.ScheduleId}:";

    private static IEnumerable<OperationsEvidenceLinkDto> BuildExclusionEvidence(
        DailyValuationScheduleWorkItem item, IReadOnlyList<DailyValuationExcludedHoldingDto> excluded, DateTimeOffset capturedAtUtc)
        => excluded.Select((holding, index) => new OperationsEvidenceLinkDto(
            $"{ExclusionEvidencePrefix(item)}{index + 1}",
            $"{holding.Symbol} is valued elsewhere: {holding.Rationale}",
            holding.EvidenceReference,
            "daily-valuation-scheduler",
            holding.AuthorizedAtUtc ?? capturedAtUtc));

    private static string BuildBatchCorrelationId(
        DailyValuationScheduleWorkItem item,
        DateTimeOffset scheduledForUtc)
    {
        var seed = FormattableString.Invariant(
            $"daily-valuation-batch|{item.ScheduleId.Trim().ToLowerInvariant()}|{item.FundProfileId.Trim().ToLowerInvariant()}|{item.LedgerBookId:N}|{item.PeriodId:N}|{scheduledForUtc:O}");
        return new Guid(Sha256Digest.ComputeBytesUtf8(seed).AsSpan(0, 16))
            .ToString("D");
    }

    private static string BuildRecoveredBatchCorrelationId(
        DailyValuationScheduleWorkItem item,
        IReadOnlyList<Guid> journalEntryIds)
    {
        var seed = FormattableString.Invariant(
            $"daily-valuation-recovered-batch|{item.ScheduleId.Trim().ToLowerInvariant()}|{string.Join('|', journalEntryIds.Order())}");
        return new Guid(Sha256Digest.ComputeBytesUtf8(seed).AsSpan(0, 16))
            .ToString("D");
    }
}

/// <summary>Minute-cadence host loop for configured EOD valuation schedules.</summary>
public sealed class DailyValuationSchedulerHostedService(
    IServiceProvider services,
    ILogger<DailyValuationSchedulerHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    public Task<DailyValuationScheduledBatchResult> RunOnceAsync(CancellationToken ct = default)
        => services.GetRequiredService<DailyValuationScheduledWorker>()
            .RunDueAsync(DateTimeOffset.UtcNow, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Keep host startup independent from the first valuation tick. Some host/runtime
        // combinations execute BackgroundService code synchronously until its first yield.
        await Task.Yield();

        using var timer = new PeriodicTimer(TickInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var batch = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (batch.Runs.Count > 0)
                {
                    logger.LogInformation(
                        "Daily valuation scheduler executed {RunCount} due schedule(s).",
                        batch.Runs.Count);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Daily valuation scheduler tick failed; retrying on the next interval.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

internal static class DailyValuationScheduleProjection
{
    private const string MissingScopeMessage =
        "No scheduled daily valuation portfolio scope is configured for this close scope.";

    /// <summary>Keeps every status text of a partial batch from reading as complete coverage.</summary>
    public static string WithPartialCoverage(string summary, IReadOnlyList<DailyValuationExcludedHoldingDto> excluded)
        => excluded.Count == 0 ? summary : $"{summary} {DailyValuationExcludedHoldingDto.DescribePartialCoverage(excluded)}";

    public static DailyValuationScheduleWorkItem Normalize(DailyValuationScheduleWorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.ScheduleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.FundProfileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.Currency);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.PolicyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.PolicyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.ValuationMethod);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.PolicyApprovedBy);
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem.Reason);
        if (workItem.LedgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(workItem));
        if (workItem.PeriodId == Guid.Empty)
            throw new ArgumentException("Ledger period id is required.", nameof(workItem));
        if (workItem.MaximumMarkAgeDays < 0)
            throw new ArgumentOutOfRangeException(nameof(workItem), "Maximum mark age cannot be negative.");
        if (workItem.MaximumPositionAgeDays < 0)
            throw new ArgumentOutOfRangeException(nameof(workItem), "Maximum position age cannot be negative.");

        var normalizedPositions = workItem.Positions ?? [];
        var normalizedScopes = (workItem.PositionSnapshotScopes ?? [])
            .Select(static scope => new DailyValuationPositionSnapshotScope(
                string.IsNullOrWhiteSpace(scope.RunId)
                    ? throw new ArgumentException("Position snapshot run id is required.")
                    : scope.RunId.Trim(),
                string.IsNullOrWhiteSpace(scope.AccountId)
                    ? throw new ArgumentException("Position snapshot account id is required.")
                    : scope.AccountId.Trim()))
            .Distinct()
            .OrderBy(static scope => scope.RunId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static scope => scope.AccountId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedScopes.Length > 0 && workItem.UseStaticPositionOverride)
            throw new ArgumentException("Choose durable position snapshots or a static override, not both.", nameof(workItem));

        if (workItem.Exclusions.Any(static exclusion => exclusion.SecurityId == Guid.Empty))
            throw new ArgumentException("A daily valuation exclusion names its security.", nameof(workItem));

        return workItem with
        {
            Exclusions = workItem.Exclusions
                .Select(static exclusion => exclusion with
                {
                    FinancialAccountId = NormalizeOptional(exclusion.FinancialAccountId),
                    Rationale = RequireText(exclusion.Rationale, "Valuation exclusion rationale"),
                    EvidenceReference = RequireText(exclusion.EvidenceReference, "Valuation exclusion evidence"),
                    AuthorizedBy = RequireText(exclusion.AuthorizedBy, "Valuation exclusion actor")
                })
                .DistinctBy(static exclusion => (exclusion.SecurityId, exclusion.FinancialAccountId?.ToUpperInvariant()))
                .ToArray(),
            ScheduleId = workItem.ScheduleId.Trim(),
            FundProfileId = workItem.FundProfileId.Trim(),
            Currency = workItem.Currency.Trim().ToUpperInvariant(),
            Actor = workItem.Actor.Trim(),
            NextRunAtUtc = workItem.NextRunAtUtc.ToUniversalTime(),
            Positions = normalizedPositions,
            PositionSnapshotScopes = normalizedScopes,
            StaticPositionsAsOfUtc = workItem.StaticPositionsAsOfUtc?.ToUniversalTime(),
            StaticPositionHash = workItem.UseStaticPositionOverride
                ? DailyValuationPositionService.ComputeStaticPositionHash(normalizedPositions)
                : null,
            PolicyId = workItem.PolicyId.Trim(),
            PolicyName = workItem.PolicyName.Trim(),
            ValuationMethod = workItem.ValuationMethod.Trim(),
            PolicyApprovedBy = workItem.PolicyApprovedBy.Trim(),
            PolicyApprovedAtUtc = workItem.PolicyApprovedAtUtc.ToUniversalTime(),
            Reason = workItem.Reason.Trim(),
            ClosePeriodId = NormalizeOptional(workItem.ClosePeriodId),
            EntityId = NormalizeOptional(workItem.EntityId),
            TenantId = NormalizeOptional(workItem.TenantId),
            CompanyId = NormalizeOptional(workItem.CompanyId),
            CreatedBy = RequireText(workItem.CreatedBy ?? workItem.Actor, "Schedule creator"),
            LastConfiguredBy = RequireText(
                workItem.LastConfiguredBy ?? workItem.CreatedBy ?? workItem.Actor,
                "Last configured by"),
            LastSummary = NormalizeOptional(workItem.LastSummary),
            EvidenceLinks = workItem.EvidenceLinks ?? [],
            Blockers = workItem.Blockers ?? [],
            JournalEntryIds = (workItem.JournalEntryIds ?? [])
                .Concat(workItem.JournalEntryId.HasValue ? [workItem.JournalEntryId.Value] : [])
                .Where(static id => id != Guid.Empty)
                .Distinct()
                .OrderBy(static id => id)
                .ToArray(),
            BatchCorrelationId = NormalizeOptional(workItem.BatchCorrelationId)
        };
    }

    public static DailyValuationScheduleStatusDto ProjectStatus(
        IReadOnlyList<DailyValuationScheduleWorkItem> items,
        string? fundProfileId,
        Guid? ledgerBookId,
        string? periodId,
        string? entityId = null,
        string? tenantId = null,
        string? companyId = null)
    {
        var normalizedFundProfileId = NormalizeOptional(fundProfileId);
        var normalizedEntityId = NormalizeOptional(entityId);
        var normalizedTenantId = NormalizeOptional(tenantId);
        var normalizedCompanyId = NormalizeOptional(companyId);
        var matching = items
            .Where(item => normalizedFundProfileId is null || string.Equals(
                item.FundProfileId,
                normalizedFundProfileId,
                StringComparison.OrdinalIgnoreCase))
            .Where(item => !ledgerBookId.HasValue || item.LedgerBookId == ledgerBookId.Value)
            .Where(item => MatchesPeriod(item, periodId))
            .Where(item => string.Equals(item.EntityId, normalizedEntityId, StringComparison.OrdinalIgnoreCase))
            .Where(item => string.Equals(item.TenantId, normalizedTenantId, StringComparison.OrdinalIgnoreCase))
            .Where(item => string.Equals(item.CompanyId, normalizedCompanyId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static item => item.IsEnabled)
            .ThenByDescending(static item => item.State is
                DailyValuationScheduleStateDto.Running or
                DailyValuationScheduleStateDto.Scheduled)
            .ThenByDescending(static item => item.LastScheduledForUtc ?? item.LastRunAtUtc)
            .ThenByDescending(static item => item.LastRunAtUtc)
            .ThenBy(static item => item.NextRunAtUtc)
            .ThenBy(static item => item.ScheduleId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (matching is null)
        {
            return new DailyValuationScheduleStatusDto(
                null,
                normalizedFundProfileId,
                ledgerBookId,
                Guid.TryParse(periodId, out var periodGuid) ? periodGuid : null,
                IsConfigured: false,
                IsEnabled: false,
                NextRunAtUtc: null,
                LastRunAtUtc: null,
                DailyValuationScheduleStateDto.NotConfigured,
                MissingScopeMessage,
                JournalEntryId: null,
                EvidenceLinks: [],
                Blockers: [MissingScopeMessage],
                JournalEntryIds: [],
                BatchCorrelationId: null,
                normalizedEntityId,
                normalizedTenantId,
                normalizedCompanyId);
        }

        var state = matching.IsEnabled
            ? matching.State
            : DailyValuationScheduleStateDto.Blocked;
        var blockers = matching.IsEnabled
            ? matching.Blockers
            : matching.Blockers.Append("The configured daily valuation schedule is disabled.").ToArray();
        var summary = matching.IsEnabled
            ? matching.LastSummary ?? $"Daily valuation is scheduled for {matching.NextRunAtUtc:O}."
            : "The configured daily valuation schedule is disabled.";

        return new DailyValuationScheduleStatusDto(
            matching.ScheduleId,
            matching.FundProfileId,
            matching.LedgerBookId,
            matching.PeriodId,
            IsConfigured: true,
            matching.IsEnabled,
            matching.NextRunAtUtc,
            matching.LastRunAtUtc,
            state,
            summary,
            matching.JournalEntryId,
            matching.EvidenceLinks,
            blockers,
            matching.JournalEntryIds,
            matching.BatchCorrelationId,
            matching.EntityId,
            matching.TenantId,
            matching.CompanyId)
        { ExcludedHoldings = matching.ExcludedHoldings };
    }

    public static void EnsureOwnershipUnchanged(
        DailyValuationScheduleWorkItem existing,
        DailyValuationScheduleWorkItem replacement)
    {
        if (!string.Equals(existing.TenantId, replacement.TenantId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(existing.CompanyId, replacement.CompanyId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(existing.FundProfileId, replacement.FundProfileId, StringComparison.OrdinalIgnoreCase) ||
            existing.LedgerBookId != replacement.LedgerBookId ||
            !string.Equals(existing.EntityId, replacement.EntityId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(existing.Currency, replacement.Currency, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(
                existing.CreatedBy ?? existing.Actor,
                replacement.CreatedBy ?? replacement.Actor,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Daily valuation schedule '{existing.ScheduleId}' belongs to a different immutable identity scope.");
        }
    }

    public static string? NormalizeOptionalScope(string? value) => NormalizeOptional(value);

    public static DailyValuationScheduleWorkItem HydrateCompatibilityState(
        DailyValuationScheduleWorkItem workItem)
        => workItem with
        {
            EvidenceLinks = workItem.EvidenceLinks ?? [],
            Blockers = workItem.Blockers ?? [],
            PositionSnapshotScopes = workItem.PositionSnapshotScopes ?? [],
            JournalEntryIds = (workItem.JournalEntryIds ?? [])
                .Concat(workItem.JournalEntryId.HasValue ? [workItem.JournalEntryId.Value] : [])
                .Where(static id => id != Guid.Empty)
                .Distinct()
                .OrderBy(static id => id)
                .ToArray()
        };

    private static bool MatchesPeriod(DailyValuationScheduleWorkItem item, string? periodId)
    {
        var normalized = NormalizeOptional(periodId);
        if (normalized is null)
            return true;
        if (string.Equals(item.ClosePeriodId, normalized, StringComparison.OrdinalIgnoreCase))
            return true;
        if (Guid.TryParse(normalized, out var periodGuid) && item.PeriodId == periodGuid)
            return true;

        var scheduledMonth = item.LastScheduledForUtc ?? item.NextRunAtUtc;
        return string.Equals(
            scheduledMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            normalized,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string RequireText(string? value, string label)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"{label} is required.")
            : value.Trim();
}
