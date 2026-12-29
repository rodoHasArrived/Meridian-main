using System.Net.Http;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Reconciliation;
using Meridian.Strategies.Services;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.Tests.Support;

internal sealed class FakeWorkstationReconciliationApiClient : IWorkstationReconciliationApiClient
{
    private readonly Dictionary<string, ReconciliationBreakQueueItem> _breakQueueById;
    private readonly Dictionary<string, ReconciliationRunDetail> _runDetailsByRunId;
    private readonly Dictionary<string, ReconciliationRunDetail> _runDetailsByReconciliationRunId;
    private readonly ReconciliationCalibrationSummaryDto? _calibrationSummaryOverride;

    public VerifiedOperationOutcome? ReviewOutcome { get; set; }
    public VerifiedOperationOutcome? ResolveOutcome { get; set; }
    public ISet<string> UnavailableRunIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public Action? LatestRunDetailReadStarted { get; set; }

    /// <summary>Every resolve or dismiss request the workstation sent, in order.</summary>
    public List<ResolveReconciliationBreakRequest> ResolveRequests { get; } = [];

    /// <summary>The governed case taxonomy served to the workstation; mirrors the server's codes by default.</summary>
    public ReconciliationTaxonomySnapshot? CaseTaxonomy { get; set; } = DefaultCaseTaxonomy;

    public static ReconciliationTaxonomySnapshot DefaultCaseTaxonomy { get; } = new(
        Version: 1,
        RootCauses:
        [
            new("BrokerCashTiming", "BrokerCashTiming", 1, true),
            new("CustodianPositionLag", "CustodianPositionLag", 1, true),
            new("LedgerClassification", "LedgerClassification", 1, true),
            new("DismissedFalsePositive", "DismissedFalsePositive", 1, true)
        ],
        ResolutionCodes:
        [
            new("LedgerAdjusted", "LedgerAdjusted", 1, true, ["ledger-event:", "journal:"]),
            new("EvidenceAccepted", "EvidenceAccepted", 1, true, ["report-pack:", "evidence:"]),
            new("DismissedFalsePositive", "DismissedFalsePositive", 1, true),
            new("LegacyResolved", "LegacyResolved", 1, true)
        ]);

    public Task<ReconciliationTaxonomySnapshot?> GetCaseTaxonomyAsync(CancellationToken ct = default)
        => Task.FromResult(CaseTaxonomy);

    /// <summary>Every governed casework command the workstation sent, with the route it targeted.</summary>
    public List<(string RouteTemplate, ReconciliationCaseworkCommand Command)> CaseworkRequests { get; } = [];

    /// <summary>Retained audit history served per break id; a missing id answers as not found.</summary>
    public Dictionary<string, IReadOnlyList<ReconciliationBreakQueueAuditEvent>> AuditHistory { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<WorkstationReconciliationActionResult> ApplyCaseworkAsync(
        string breakId,
        string routeTemplate,
        ReconciliationCaseworkCommand command,
        CancellationToken ct = default)
    {
        if (!_breakQueueById.TryGetValue(breakId, out var item))
        {
            return Task.FromResult(new WorkstationReconciliationActionResult(false, "Break was not found.", null));
        }

        CaseworkRequests.Add((routeTemplate, command));
        if (command.ExpectedVersion != item.Version)
        {
            return Task.FromResult(new WorkstationReconciliationActionResult(false, "Case version conflict.", item));
        }

        var updated = command.Action switch
        {
            ReconciliationCaseworkAction.Assign => item with { AssignedTo = command.Assignee },
            ReconciliationCaseworkAction.Waive => item with { LifecycleState = ReconciliationCaseLifecycleState.Resolved, Status = ReconciliationBreakQueueStatus.Resolved, ResolvedBy = command.Actor },
            ReconciliationCaseworkAction.Supersede => item with { LifecycleState = ReconciliationCaseLifecycleState.Superseded, Status = ReconciliationBreakQueueStatus.Dismissed, SupersedingBreakId = command.SupersedingBreakId },
            ReconciliationCaseworkAction.SignOff => item with { LifecycleState = ReconciliationCaseLifecycleState.SignedOff, Status = ReconciliationBreakQueueStatus.SignedOff, SignedOffBy = command.Actor },
            ReconciliationCaseworkAction.Reopen => item with { LifecycleState = ReconciliationCaseLifecycleState.Reopened, Status = ReconciliationBreakQueueStatus.Open },
            _ => item
        };
        updated = updated with { Version = item.Version + 1, LastUpdatedAt = DateTimeOffset.UtcNow };
        _breakQueueById[breakId] = updated;
        return Task.FromResult(BuildSuccessfulActionResult(updated, null));
    }

    public Task<IReadOnlyList<ReconciliationBreakQueueAuditEvent>?> GetAuditHistoryAsync(string breakId, CancellationToken ct = default)
        => Task.FromResult(AuditHistory.TryGetValue(breakId, out var history) ? history : null);

    public FakeWorkstationReconciliationApiClient(
        IEnumerable<ReconciliationBreakQueueItem>? breakQueueItems = null,
        IEnumerable<ReconciliationRunDetail>? runDetails = null,
        ReconciliationCalibrationSummaryDto? calibrationSummary = null)
    {
        _breakQueueById = (breakQueueItems ?? [])
            .ToDictionary(item => item.BreakId, StringComparer.OrdinalIgnoreCase);
        _runDetailsByRunId = new Dictionary<string, ReconciliationRunDetail>(StringComparer.OrdinalIgnoreCase);
        _runDetailsByReconciliationRunId = new Dictionary<string, ReconciliationRunDetail>(StringComparer.OrdinalIgnoreCase);
        _calibrationSummaryOverride = calibrationSummary;

        foreach (var detail in runDetails ?? [])
        {
            _runDetailsByRunId[detail.Summary.RunId] = detail;
            _runDetailsByReconciliationRunId[Normalize(detail.Summary.ReconciliationRunId)] = detail;
        }
    }

    public Task<ReconciliationCalibrationSummaryDto?> GetCalibrationSummaryAsync(CancellationToken ct = default)
        => Task.FromResult<ReconciliationCalibrationSummaryDto?>(
            _calibrationSummaryOverride ?? BuildCalibrationSummary(_breakQueueById.Values));

    /// <summary>
    /// When set, each returned case carries the permissions the real endpoint publishes for this
    /// user, computed by the server's own <see cref="ReconciliationBreakQueueRepository.GetPermittedCommands"/>.
    /// Off by default, like a host that predates the projection.
    /// </summary>
    public bool PublishPermittedCommands { get; set; }

    public string PermittedCommandsActor { get; set; } = "ops-1";

    public bool PermittedCommandsPrivileged { get; set; } = true;

    public Task<IReadOnlyList<ReconciliationBreakQueueItem>?> GetBreakQueueAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ReconciliationBreakQueueItem>?>(
            _breakQueueById.Values
                .OrderByDescending(item => item.DetectedAt)
                .Select(WithPublishedPermissions)
                .ToArray());

    private ReconciliationBreakQueueItem WithPublishedPermissions(ReconciliationBreakQueueItem item)
        => PublishPermittedCommands
            ? item with
            {
                PermittedCommands = ReconciliationBreakQueueRepository.GetPermittedCommands(
                    item, PermittedCommandsActor, canMutate: true, humanOperator: true, privileged: PermittedCommandsPrivileged)
            }
            : item;

    public Task<IReadOnlyList<StatementRunSummaryDto>> GetStatementRunsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StatementRunSummaryDto>>([]);

    public Task<StatementRunSummaryDto?> GetStatementRunAsync(string runId, CancellationToken ct = default)
        => Task.FromResult<StatementRunSummaryDto?>(null);

    public Task<IReadOnlyList<StatementRunExceptionDto>> GetStatementExceptionsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StatementRunExceptionDto>>([]);

    public Task<IReadOnlyList<StatementBreakDto>> GetOpenStatementBreaksAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StatementBreakDto>>([]);

    public Task<IReadOnlyList<ReconciliationCaseSummaryDto>> GetOpenReconciliationCasesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ReconciliationCaseSummaryDto>>([]);

    public Task<IReadOnlyList<ReconciliationQueueAccountStatusDto>> GetReconciliationQueueStatusAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ReconciliationQueueAccountStatusDto>>([]);

    public Task<ReconciliationRunDetail?> GetLatestRunDetailAsync(string runId, CancellationToken ct = default)
    {
        LatestRunDetailReadStarted?.Invoke();
        ct.ThrowIfCancellationRequested();

        if (UnavailableRunIds.Contains(runId))
        {
            return Task.FromException<ReconciliationRunDetail?>(
                new HttpRequestException($"Run detail is unavailable for '{runId}'."));
        }

        _runDetailsByRunId.TryGetValue(runId, out var detail);
        return Task.FromResult(detail);
    }

    public Task<ReconciliationRunDetail?> GetRunDetailAsync(string reconciliationRunId, CancellationToken ct = default)
    {
        _runDetailsByReconciliationRunId.TryGetValue(Normalize(reconciliationRunId), out var detail);
        return Task.FromResult(detail);
    }

    public Task<WorkstationReconciliationActionResult> ReviewBreakAsync(
        string breakId,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct = default)
    {
        if (!_breakQueueById.TryGetValue(breakId, out var item))
        {
            return Task.FromResult(new WorkstationReconciliationActionResult(false, "Break was not found.", null));
        }

        var updated = item with
        {
            Version = item.Version + 1,
            Status = ReconciliationBreakQueueStatus.InReview,
            AssignedTo = request.AssignedTo,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            ReviewedBy = request.ReviewedBy,
            ReviewedAt = DateTimeOffset.UtcNow
        };
        _breakQueueById[breakId] = updated;
        return Task.FromResult(BuildSuccessfulActionResult(updated, ReviewOutcome));
    }

    public Task<WorkstationReconciliationActionResult> ResolveBreakAsync(
        string breakId,
        ResolveReconciliationBreakRequest request,
        CancellationToken ct = default)
    {
        if (!_breakQueueById.TryGetValue(breakId, out var item))
        {
            return Task.FromResult(new WorkstationReconciliationActionResult(false, "Break was not found.", null));
        }

        ResolveRequests.Add(request);
        if (request.ExpectedVersion.HasValue && request.ExpectedVersion != item.Version)
        {
            return Task.FromResult(new WorkstationReconciliationActionResult(
                false, "Case version conflict. Review the latest case before confirming.", item));
        }

        var updated = item with
        {
            Version = item.Version + 1,
            Status = request.Status,
            RootCauseCode = request.RootCauseCode,
            ResolutionCode = request.ResolutionCode,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            ResolvedBy = request.ResolvedBy,
            ResolvedAt = DateTimeOffset.UtcNow,
            ResolutionNote = request.ResolutionNote
        };
        _breakQueueById[breakId] = updated;
        return Task.FromResult(BuildSuccessfulActionResult(updated, ResolveOutcome));
    }

    private static WorkstationReconciliationActionResult BuildSuccessfulActionResult(
        ReconciliationBreakQueueItem updated,
        VerifiedOperationOutcome? outcome)
        => new(true, null, updated)
        {
            Outcome = outcome,
            OperatorMessage = outcome is null
                ? null
                : WorkstationReconciliationApiClient.BuildOutcomeOperatorMessage(outcome)
        };

    private static string Normalize(string value)
        => value.Replace("-", string.Empty, StringComparison.Ordinal).Trim();

    private static ReconciliationCalibrationSummaryDto BuildCalibrationSummary(
        IEnumerable<ReconciliationBreakQueueItem> breakQueueItems)
    {
        var items = breakQueueItems.ToArray();
        var activeItems = items.Where(static item => item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview).ToArray();
        var missingMetadataCount = activeItems.Count(static item =>
            string.IsNullOrWhiteSpace(item.ExceptionRoute) ||
            string.IsNullOrWhiteSpace(item.ToleranceProfileId) ||
            string.IsNullOrWhiteSpace(item.RequiredSignoffRole));
        var criticalOpenCount = activeItems.Count(static item => item.Severity == ReconciliationBreakSeverity.Critical);
        var pendingSignoffCount = activeItems.Count(static item =>
            !string.IsNullOrWhiteSpace(item.RequiredSignoffRole) &&
            !IsSignedOff(item.SignoffStatus));
        var signedOffCount = items.Count(static item => IsSignedOff(item.SignoffStatus));

        var profiles = items
            .Where(static item =>
                !string.IsNullOrWhiteSpace(item.ToleranceProfileId) &&
                !string.IsNullOrWhiteSpace(item.ExceptionRoute))
            .GroupBy(static item => (item.ToleranceProfileId!, item.ExceptionRoute!))
            .Select(static group => new ReconciliationCalibrationProfileSummaryDto(
                ToleranceProfileId: group.Key.Item1,
                ExceptionRoute: group.Key.Item2,
                HighestSeverity: group.Max(static item => item.Severity),
                MaxToleranceBand: group.Max(static item => item.ToleranceBand),
                TotalBreakCount: group.Count(),
                OpenBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open),
                InReviewBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview),
                ResolvedBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved),
                DismissedBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed),
                PendingSignoffCount: group.Count(static item =>
                    item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview &&
                    !string.IsNullOrWhiteSpace(item.RequiredSignoffRole) &&
                    !IsSignedOff(item.SignoffStatus)),
                SignedOffCount: group.Count(static item => IsSignedOff(item.SignoffStatus)),
                LastUpdatedAt: group.Max(static item => item.LastUpdatedAt)))
            .OrderByDescending(static profile => profile.PendingSignoffCount)
            .ThenByDescending(static profile => profile.OpenBreakCount + profile.InReviewBreakCount)
            .ToArray();

        var status = missingMetadataCount > 0 || criticalOpenCount > 0
            ? ReconciliationCalibrationStatusDto.Blocked
            : activeItems.Length > 0 || pendingSignoffCount > 0
                ? ReconciliationCalibrationStatusDto.ReviewRequired
                : ReconciliationCalibrationStatusDto.Ready;

        return new ReconciliationCalibrationSummaryDto(
            AsOf: DateTimeOffset.UtcNow,
            Status: status,
            Summary: BuildCalibrationSummaryText(items.Length, missingMetadataCount, pendingSignoffCount, activeItems.Length),
            TotalBreakCount: items.Length,
            ActiveBreakCount: activeItems.Length,
            OpenBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open),
            InReviewBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview),
            ResolvedBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved),
            DismissedBreakCount: items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed),
            CriticalOpenBreakCount: criticalOpenCount,
            PendingSignoffCount: pendingSignoffCount,
            SignedOffCount: signedOffCount,
            MissingCalibrationMetadataCount: missingMetadataCount,
            Profiles: profiles)
        {
            BreakCountTrend = activeItems.Length - items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved),
            AutoMatchRate = CalculateAutoMatchRate(items.Length, activeItems.Length),
            T0ClosureRate = CalculateT0ClosureRate(
                items.Length,
                items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved),
                items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed))
        };
    }

    private static decimal CalculateAutoMatchRate(int totalBreakCount, int activeBreakCount)
        => totalBreakCount <= 0 ? 1m : decimal.Round((decimal)Math.Max(0, totalBreakCount - activeBreakCount) / totalBreakCount, 4);

    private static decimal CalculateT0ClosureRate(int totalBreakCount, int resolvedBreakCount, int dismissedBreakCount)
        => totalBreakCount <= 0 ? 1m : decimal.Round((decimal)(resolvedBreakCount + dismissedBreakCount) / totalBreakCount, 4);

    private static string BuildCalibrationSummaryText(
        int totalBreakCount,
        int missingMetadataCount,
        int pendingSignoffCount,
        int activeBreakCount)
    {
        if (totalBreakCount == 0)
        {
            return "No reconciliation breaks require calibration.";
        }

        if (missingMetadataCount > 0)
        {
            return $"{missingMetadataCount} active break(s) need tolerance profile, route, or sign-off metadata.";
        }

        if (pendingSignoffCount > 0)
        {
            return $"{pendingSignoffCount} active break(s) need operator sign-off before calibration can clear.";
        }

        return activeBreakCount > 0
            ? $"{activeBreakCount} active break(s) need calibration review."
            : "All reconciliation calibration items are signed off or closed.";
    }

    private static bool IsSignedOff(string? signoffStatus)
        => string.Equals(signoffStatus, "signed-off", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(signoffStatus, "signed", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(signoffStatus, "approved", StringComparison.OrdinalIgnoreCase);
}
