using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Api;
using static Meridian.Contracts.Text.TextPrimitives;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Wpf.Models;
using UtcFormat = Meridian.Ui.Services.FormatHelpers;

namespace Meridian.Wpf.Services;

/// <summary>
/// Defines fund reconciliation snapshot and detail queries and operator review, resolution, and dismissal actions.
/// </summary>
public interface IFundReconciliationWorkbenchService
{
    Task<FundReconciliationWorkbenchSnapshot> GetSnapshotAsync(string fundProfileId, CancellationToken ct = default);

    Task<ReconciliationBreakQueueItem?> GetBankCaseAsync(string breakId, CancellationToken ct = default)
        => Task.FromResult<ReconciliationBreakQueueItem?>(null);

    Task<FundReconciliationDetailModel?> GetBreakDetailAsync(
        FundReconciliationBreakQueueRow breakRow,
        string baseCurrency,
        CancellationToken ct = default);

    Task<FundReconciliationDetailModel?> GetRunDetailAsync(
        FundReconciliationRunRow runRow,
        string baseCurrency,
        CancellationToken ct = default);

    Task<WorkstationReconciliationActionResult> StartReviewAsync(
        FundReconciliationBreakQueueRow breakRow,
        string operatorName,
        string? note,
        CancellationToken ct = default);

    Task<WorkstationReconciliationActionResult> ResolveAsync(
        FundReconciliationBreakQueueRow breakRow,
        string operatorName,
        string note,
        FundReconciliationResolutionDecision decision,
        CancellationToken ct = default);

    Task<WorkstationReconciliationActionResult> DismissAsync(
        FundReconciliationBreakQueueRow breakRow,
        string operatorName,
        string note,
        CancellationToken ct = default);

    Task<WorkstationReconciliationActionResult> ApplyCaseworkAsync(
        FundReconciliationBreakQueueRow breakRow,
        FundReconciliationCaseworkRequest request,
        CancellationToken ct = default);

    Task<IReadOnlyList<FundReconciliationAuditRow>> GetAuditHistoryAsync(
        FundReconciliationBreakQueueRow breakRow,
        CancellationToken ct = default);
}

/// <summary>
/// Loads fund reconciliation queues and detail and submits operator review, resolution, and dismissal actions.
/// </summary>
public sealed class FundReconciliationWorkbenchService : IFundReconciliationWorkbenchService
{
    private readonly ReconciliationReadService _reconciliationReadService;
    private readonly IFundAccountService _fundAccountService;
    private readonly StrategyRunWorkspaceService _runWorkspaceService;
    private readonly IWorkstationReconciliationApiClient _apiClient;

    private readonly DesktopAuthenticationSession? _authenticationSession;

    public FundReconciliationWorkbenchService(
        ReconciliationReadService reconciliationReadService,
        IFundAccountService fundAccountService,
        StrategyRunWorkspaceService runWorkspaceService,
        IWorkstationReconciliationApiClient apiClient,
        DesktopAuthenticationSession? authenticationSession = null)
    {
        _reconciliationReadService = reconciliationReadService ?? throw new ArgumentNullException(nameof(reconciliationReadService));
        _fundAccountService = fundAccountService ?? throw new ArgumentNullException(nameof(fundAccountService));
        _runWorkspaceService = runWorkspaceService ?? throw new ArgumentNullException(nameof(runWorkspaceService));
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _authenticationSession = authenticationSession;
    }

    private string ResolveActorLabel() =>
        _authenticationSession?.CurrentActor is { Length: > 0 } actor ? actor : "desktop-user";

    public async Task<FundReconciliationWorkbenchSnapshot> GetSnapshotAsync(string fundProfileId, CancellationToken ct = default)
    {
        var reconciliationReadTask = _reconciliationReadService.GetAsync(fundProfileId, ct);
        var calibrationSummaryTask = ReadOptionalWorkstationAsync(
            token => _apiClient.GetCalibrationSummaryAsync(fundProfileId, token),
            (ReconciliationCalibrationSummaryDto?)null,
            ct);
        var breakQueueTask = ReadOptionalWorkstationAsync<IReadOnlyList<ReconciliationBreakQueueItem>>(
            async token => await _apiClient.GetBreakQueueAsync(token).ConfigureAwait(false)
                ?? throw new HttpRequestException("Get reconciliation break queue returned no data."),
            Array.Empty<ReconciliationBreakQueueItem>(),
            ct);
        var runsTask = _runWorkspaceService.GetRecordedRunsAsync(ct);
        var taxonomyTask = ReadOptionalWorkstationAsync(
            token => _apiClient.GetCaseTaxonomyAsync(token),
            (ReconciliationTaxonomySnapshot?)null,
            ct);

        await Task.WhenAll(reconciliationReadTask, calibrationSummaryTask, breakQueueTask, runsTask, taxonomyTask).ConfigureAwait(false);

        var reconciliationRead = await reconciliationReadTask.ConfigureAwait(false);
        var summary = reconciliationRead.Summary;
        var calibrationRead = await calibrationSummaryTask.ConfigureAwait(false);
        var runs = await runsTask.ConfigureAwait(false);
        var relevantRuns = runs
            .Where(run => string.Equals(run.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var runIds = relevantRuns
            .Select(run => run.RunId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runNames = relevantRuns.ToDictionary(run => run.RunId, run => run.StrategyName, StringComparer.OrdinalIgnoreCase);

        var breakQueueRead = await breakQueueTask.ConfigureAwait(false);
        var breakQueue = breakQueueRead.Value;
        var scopedBreakQueue = breakQueue
            .Where(item => string.IsNullOrWhiteSpace(item.FundProfileId)
                ? runIds.Contains(item.RunId)
                : string.Equals(item.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var breakQueueItems = scopedBreakQueue
            .Select(item => MapBreakQueueRow(item, runNames))
            .OrderBy(static item => GetBreakQueuePriority(item.Status))
            .ThenByDescending(item => item.Variance)
            .ThenByDescending(item => item.DetectedAt)
            .ToArray();

        var runRows = summary.RecentRuns
            .Select(MapRunRow)
            .OrderBy(item => item.HasOpenExceptions ? 0 : 1)
            .ThenByDescending(item => item.SecurityIssueCount)
            .ThenByDescending(item => item.RequestedAt)
            .ToArray();
        // A derived zero-break/Ready posture is valid only when both server reads succeeded.
        // Empty fallbacks after an outage are not evidence that calibration is ready.
        var scopedCalibrationSummary = breakQueueRead.Available && calibrationRead.Available
            ? BuildCalibrationSummary(scopedBreakQueue, calibrationRead.Value)
            : null;
        var calibrationProfiles = (scopedCalibrationSummary?.Profiles ?? [])
            .Select(MapCalibrationProfileRow)
            .OrderByDescending(item => item.PendingSignoffCount)
            .ThenByDescending(item => item.ActiveBreakCount)
            .ThenBy(item => item.ToleranceProfileId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ExceptionRoute, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new FundReconciliationWorkbenchSnapshot(
            Summary: summary,
            CalibrationSummary: scopedCalibrationSummary,
            CalibrationProfiles: calibrationProfiles,
            BreakQueueItems: breakQueueItems,
            RunRows: runRows,
            RefreshedAt: DateTimeOffset.UtcNow,
            InReviewBreakCount: breakQueueItems.Count(item => item.Status == ReconciliationBreakQueueStatus.InReview),
            ReadAvailability: reconciliationRead.Availability,
            KnownRunCount: reconciliationRead.KnownRunCount,
            MissingRunCount: reconciliationRead.MissingRunCount,
            UnavailableRunCount: reconciliationRead.UnavailableRunCount,
            BreakQueueReadAvailable: breakQueueRead.Available,
            CalibrationReadAvailable: calibrationRead.Available)
        {
            CaseTaxonomy = (await taxonomyTask.ConfigureAwait(false)).Value
        };
    }

    public Task<ReconciliationBreakQueueItem?> GetBankCaseAsync(string breakId, CancellationToken ct = default)
        => _apiClient.GetCaseAsync(breakId, ct);

    public async Task<FundReconciliationDetailModel?> GetBreakDetailAsync(
        FundReconciliationBreakQueueRow breakRow,
        string baseCurrency,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(breakRow);

        var detail = await _apiClient.GetLatestRunDetailAsync(breakRow.RunId, ct).ConfigureAwait(false);
        return detail is null ? null : BuildStrategyDetail(detail, baseCurrency, breakRow, ResolveActorLabel());
    }

    public async Task<FundReconciliationDetailModel?> GetRunDetailAsync(
        FundReconciliationRunRow runRow,
        string baseCurrency,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runRow);

        if (runRow.SourceType == FundReconciliationSourceType.AccountRun)
        {
            var results = await _fundAccountService
                .GetReconciliationResultsAsync(runRow.ReconciliationRunId, ct)
                .ConfigureAwait(false);
            return BuildAccountDetail(runRow, results, baseCurrency, ResolveActorLabel());
        }

        ReconciliationRunDetail? detail = null;
        if (!string.IsNullOrWhiteSpace(runRow.RunId))
        {
            detail = await _apiClient.GetLatestRunDetailAsync(runRow.RunId, ct).ConfigureAwait(false);
        }

        detail ??= await _apiClient.GetRunDetailAsync(runRow.ReconciliationRunId.ToString("N"), ct).ConfigureAwait(false);
        return detail is null ? null : BuildStrategyDetail(detail, baseCurrency, focusBreak: null, ResolveActorLabel(), runOverride: runRow);
    }

    public Task<WorkstationReconciliationActionResult> StartReviewAsync(
        FundReconciliationBreakQueueRow breakRow,
        string operatorName,
        string? note,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(breakRow);

        return _apiClient.ReviewBreakAsync(
            breakRow.BreakId,
            new ReviewReconciliationBreakRequest(
                BreakId: breakRow.BreakId,
                AssignedTo: operatorName,
                ReviewedBy: operatorName,
                ReviewNote: note),
            ct);
    }

    // reconciliation-001: resolve and dismiss send the case version the operator reviewed, so the server
    // runs its guarded casework checks (version, taxonomy, resolution evidence) instead of the unguarded
    // legacy path that stamped "LegacyResolved". Dismiss records the server's DismissedFalsePositive codes
    // and, like the browser, needs no independent approval.
    public Task<WorkstationReconciliationActionResult> ResolveAsync(
        FundReconciliationBreakQueueRow breakRow,
        string operatorName,
        string note,
        FundReconciliationResolutionDecision decision,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(breakRow);
        ArgumentNullException.ThrowIfNull(decision);

        return _apiClient.ResolveBreakAsync(
            breakRow.BreakId,
            new ResolveReconciliationBreakRequest(
                BreakId: breakRow.BreakId,
                Status: ReconciliationBreakQueueStatus.Resolved,
                ResolvedBy: operatorName,
                ResolutionNote: AppendEvidence(note, decision.EvidenceReference),
                OperatorRationale: note)
            {
                ExpectedVersion = breakRow.Version,
                RootCauseCode = decision.RootCauseCode,
                ResolutionCode = decision.ResolutionCode
            },
            ct);
    }

    // Notes provide context. Only retained links can establish that the ledger was adjusted.
    internal static string AppendEvidence(string note, string? evidenceReference)
        => string.IsNullOrWhiteSpace(evidenceReference)
            ? note
            : $"{note} Evidence: {evidenceReference.Trim()}";

    public Task<WorkstationReconciliationActionResult> DismissAsync(
        FundReconciliationBreakQueueRow breakRow,
        string operatorName,
        string note,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(breakRow);

        return _apiClient.ResolveBreakAsync(
            breakRow.BreakId,
            new ResolveReconciliationBreakRequest(
                BreakId: breakRow.BreakId,
                Status: ReconciliationBreakQueueStatus.Dismissed,
                ResolvedBy: operatorName,
                ResolutionNote: note,
                OperatorRationale: note)
            {
                ExpectedVersion = breakRow.Version
            },
            ct);
    }

    // reconciliation-006: assign, waive, supersede, sign-off and reopen go through the same governed
    // casework routes as the browser, carrying the reviewed case version and a human-operator origin.
    public Task<WorkstationReconciliationActionResult> ApplyCaseworkAsync(
        FundReconciliationBreakQueueRow breakRow,
        FundReconciliationCaseworkRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(breakRow);
        ArgumentNullException.ThrowIfNull(request);

        var (routeTemplate, command) = BuildCaseworkCommand(breakRow, request);
        return _apiClient.ApplyCaseworkAsync(breakRow.BreakId, routeTemplate, command, ct);
    }

    internal static (string RouteTemplate, ReconciliationCaseworkCommand Command) BuildCaseworkCommand(
        FundReconciliationBreakQueueRow breakRow,
        FundReconciliationCaseworkRequest request)
    {
        var (action, route) = request.Action switch
        {
            FundReconciliationCaseworkAction.Assign => (ReconciliationCaseworkAction.Assign, UiApiRoutes.ReconciliationBreakAssign),
            FundReconciliationCaseworkAction.Waive => (ReconciliationCaseworkAction.Waive, UiApiRoutes.ReconciliationBreakWaive),
            FundReconciliationCaseworkAction.Supersede => (ReconciliationCaseworkAction.Supersede, UiApiRoutes.ReconciliationBreakSupersede),
            FundReconciliationCaseworkAction.SignOff => (ReconciliationCaseworkAction.SignOff, UiApiRoutes.ReconciliationBreakSignOff),
            FundReconciliationCaseworkAction.Reopen => (ReconciliationCaseworkAction.Reopen, UiApiRoutes.ReconciliationBreakReopen),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.Action, "Unsupported casework action.")
        };

        var reason = NormalizeOptional(request.Reason);
        var evidence = NormalizeOptional(request.EvidenceReference);
        var command = new ReconciliationCaseworkCommand(
            BreakId: breakRow.BreakId,
            Action: action,
            Actor: request.OperatorName.Trim(),
            CommandId: Guid.NewGuid().ToString("N"),
            CorrelationId: Guid.NewGuid().ToString("N"),
            Source: "wpf-workstation",
            ExpectedVersion: breakRow.Version,
            Reason: reason,
            Assignee: NormalizeOptional(request.Assignee),
            Note: reason,
            EvidenceLinks: evidence is null ? null : [evidence],
            Privileged: request.Privileged,
            ActionOrigin: OperationsActionOriginDto.HumanOperator,
            ApprovalActor: NormalizeOptional(request.ApprovalActor),
            ApprovalReference: NormalizeOptional(request.ApprovalReference),
            SupersedingBreakId: NormalizeOptional(request.SupersedingBreakId));
        return (route, command);
    }

    public async Task<IReadOnlyList<FundReconciliationAuditRow>> GetAuditHistoryAsync(
        FundReconciliationBreakQueueRow breakRow,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(breakRow);

        var history = await _apiClient.GetAuditHistoryAsync(breakRow.BreakId, ct).ConfigureAwait(false);
        return history is null ? [] : BuildAuditRows(history);
    }

    internal static IReadOnlyList<FundReconciliationAuditRow> BuildAuditRows(IEnumerable<ReconciliationBreakQueueAuditEvent> history)
        => history
            .OrderByDescending(static entry => entry.OccurredAt)
            .Select(static entry => new FundReconciliationAuditRow(
                EventType: Humanize(entry.EventType),
                LifecycleText: entry.PreviousLifecycleState is { } previous && previous != entry.NewLifecycleState
                    ? $"{previous} -> {entry.NewLifecycleState}"
                    : entry.NewLifecycleState.ToString(),
                ActorText: FirstNonBlank(entry.Actor, entry.ResolvedBy, entry.ReviewedBy, entry.AssignedTo) ?? "system",
                OccurredAtText: FormatTimestamp(entry.OccurredAt),
                NoteText: string.IsNullOrWhiteSpace(entry.Note) ? string.Empty : entry.Note.Trim()))
            .ToArray();

    private static async Task<OptionalWorkstationRead<T>> ReadOptionalWorkstationAsync<T>(
        Func<CancellationToken, Task<T>> readAsync,
        T fallback,
        CancellationToken ct)
    {
        try
        {
            return new OptionalWorkstationRead<T>(
                await readAsync(ct).ConfigureAwait(false),
                Available: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new OptionalWorkstationRead<T>(fallback, Available: false);
        }
    }

    private readonly record struct OptionalWorkstationRead<T>(T Value, bool Available);

    private static ReconciliationCalibrationSummaryDto BuildCalibrationSummary(
        IReadOnlyList<ReconciliationBreakQueueItem> items,
        ReconciliationCalibrationSummaryDto? baseline)
    {
        var asOf = baseline?.AsOf ?? DateTimeOffset.UtcNow;
        var totalBreakCount = items.Count;
        var openBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open);
        var inReviewBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview);
        var resolvedBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved);
        var dismissedBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed);
        var activeBreakCount = openBreakCount + inReviewBreakCount;
        var criticalOpenBreakCount = items.Count(static item =>
            item.Severity == ReconciliationBreakSeverity.Critical &&
            (item.Status == ReconciliationBreakQueueStatus.Open || item.Status == ReconciliationBreakQueueStatus.InReview));
        var pendingSignoffCount = items.Count(static item => IsPendingSignoff(item.SignoffStatus));
        var signedOffCount = items.Count(static item =>
            string.Equals(item.SignoffStatus, "SignedOff", StringComparison.OrdinalIgnoreCase));
        var missingCalibrationMetadataCount = items.Count(static item =>
            string.IsNullOrWhiteSpace(item.ExceptionRoute) ||
            string.IsNullOrWhiteSpace(item.ToleranceProfileId));

        var profiles = items
            .GroupBy(static item => (
                ToleranceProfileId: string.IsNullOrWhiteSpace(item.ToleranceProfileId) ? "unassigned-profile" : item.ToleranceProfileId!,
                ExceptionRoute: string.IsNullOrWhiteSpace(item.ExceptionRoute) ? "operations-triage" : item.ExceptionRoute!))
            .Select(group => new ReconciliationCalibrationProfileSummaryDto(
                ToleranceProfileId: group.Key.ToleranceProfileId,
                ExceptionRoute: group.Key.ExceptionRoute,
                HighestSeverity: group.Max(static item => item.Severity),
                MaxToleranceBand: group.Max(static item => item.ToleranceBand),
                TotalBreakCount: group.Count(),
                OpenBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open),
                InReviewBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview),
                ResolvedBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved),
                DismissedBreakCount: group.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed),
                PendingSignoffCount: group.Count(static item => IsPendingSignoff(item.SignoffStatus)),
                SignedOffCount: group.Count(static item => string.Equals(item.SignoffStatus, "SignedOff", StringComparison.OrdinalIgnoreCase)),
                LastUpdatedAt: group.Max(static item => item.LastUpdatedAt)))
            .OrderByDescending(static profile => profile.HighestSeverity)
            .ThenBy(static profile => profile.ToleranceProfileId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static profile => profile.ExceptionRoute, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var status = criticalOpenBreakCount > 0
            ? ReconciliationCalibrationStatusDto.Blocked
            : pendingSignoffCount > 0 || missingCalibrationMetadataCount > 0
                ? ReconciliationCalibrationStatusDto.ReviewRequired
                : ReconciliationCalibrationStatusDto.Ready;

        var summary = $"{activeBreakCount:N0} active break(s) across {profiles.Length:N0} calibration profile(s); {pendingSignoffCount:N0} pending sign-off, {missingCalibrationMetadataCount:N0} missing metadata.";

        return new ReconciliationCalibrationSummaryDto(
            AsOf: asOf,
            Status: status,
            Summary: summary,
            TotalBreakCount: totalBreakCount,
            ActiveBreakCount: activeBreakCount,
            OpenBreakCount: openBreakCount,
            InReviewBreakCount: inReviewBreakCount,
            ResolvedBreakCount: resolvedBreakCount,
            DismissedBreakCount: dismissedBreakCount,
            CriticalOpenBreakCount: criticalOpenBreakCount,
            PendingSignoffCount: pendingSignoffCount,
            SignedOffCount: signedOffCount,
            MissingCalibrationMetadataCount: missingCalibrationMetadataCount,
            Profiles: profiles)
        {
            BreakCountTrend = activeBreakCount - resolvedBreakCount,
            // reconciliation-011: the server measures auto-match from statement-run outcomes for this fund;
            // the desktop does not derive it from how many breaks were later resolved.
            AutoMatchRate = baseline?.AutoMatchRate ?? 0m,
            AutoMatchRateMeasured = baseline?.AutoMatchRateMeasured ?? false,
            AutoMatch = baseline?.AutoMatch,
            T0ClosureRate = CalculateT0ClosureRate(totalBreakCount, resolvedBreakCount, dismissedBreakCount),
            BreakCountAlertThreshold = 25,
            AutoMatchRateAlertThreshold = 0.85m,
            T0ClosureRateAlertThreshold = 0.90m
        };
    }
    private static decimal CalculateT0ClosureRate(int totalBreakCount, int resolvedBreakCount, int dismissedBreakCount)
        => totalBreakCount <= 0 ? 1m : decimal.Round((decimal)(resolvedBreakCount + dismissedBreakCount) / totalBreakCount, 4);

    private static FundReconciliationBreakQueueRow MapBreakQueueRow(
        ReconciliationBreakQueueItem item,
        IReadOnlyDictionary<string, string> runNames)
    {
        var strategyName = string.IsNullOrWhiteSpace(item.StrategyName) && runNames.TryGetValue(item.RunId, out var resolvedName)
            ? resolvedName
            : item.StrategyName;
        var explanation = item.BreakExplanation;

        return new FundReconciliationBreakQueueRow(
            BreakId: item.BreakId,
            RunId: item.RunId,
            StrategyName: strategyName ?? item.RunId,
            DisplayLabel: string.IsNullOrWhiteSpace(strategyName)
                ? item.RunId
                : $"{strategyName} · {TrimMiddle(item.RunId)}",
            Status: item.Status,
            StatusLabel: Humanize(item.Status),
            StatusIcon: GetQueueStatusIcon(item.Status),
            CategoryLabel: Humanize(item.Category),
            Variance: item.Variance,
            VarianceText: FormatQueueVariance(item),
            Reason: item.Reason,
            AssignedToLabel: string.IsNullOrWhiteSpace(item.AssignedTo) ? "Unassigned" : item.AssignedTo,
            DetectedAt: item.DetectedAt,
            DetectedAtText: FormatTimestamp(item.DetectedAt),
            LastUpdatedAt: item.LastUpdatedAt,
            LastUpdatedAtText: FormatTimestamp(item.LastUpdatedAt),
            ReviewedBy: item.ReviewedBy,
            ReviewedAt: item.ReviewedAt,
            ResolvedBy: item.ResolvedBy,
            ResolvedAt: item.ResolvedAt,
            ResolutionNote: item.ResolutionNote,
            Severity: item.Severity,
            ExceptionRouteLabel: string.IsNullOrWhiteSpace(item.ExceptionRoute) ? "Unrouted" : item.ExceptionRoute,
             ToleranceProfileLabel: string.IsNullOrWhiteSpace(item.ToleranceProfileId) ? "Unassigned" : item.ToleranceProfileId,
             RequiredSignoffRoleLabel: string.IsNullOrWhiteSpace(item.RequiredSignoffRole) ? "Not configured" : item.RequiredSignoffRole,
             SignoffStatusLabel: Humanize(item.SignoffStatus),
             ExplanationSummary: string.IsNullOrWhiteSpace(explanation?.Summary)
                 ? item.ExplainabilitySummary ?? item.Reason
                 : explanation.Summary,
            SourceSystemsLabel: JoinOrDefault(explanation?.SourceSystems, "Not reported"),
            ProbableCauseLabel: string.IsNullOrWhiteSpace(explanation?.ProbableCause) ? "Not reported" : explanation.ProbableCause,
            LedgerImpactLabel: string.IsNullOrWhiteSpace(explanation?.LedgerImpact) ? "Not reported" : explanation.LedgerImpact,
             SuggestedNextActionLabel: string.IsNullOrWhiteSpace(explanation?.SuggestedNextAction)
                 ? item.RecommendedAction ?? "Review evidence, assign owner, and move the break through the governed case lifecycle."
                 : explanation.SuggestedNextAction,
             EvidenceLinksLabel: JoinOrDefault(explanation?.EvidenceLinks, "No evidence links reported"),
             PriorityLabel: Humanize(item.Priority),
             SlaBadge: BuildSlaBadge(item),
             AgeBandLabel: string.IsNullOrWhiteSpace(item.AgeBand) ? "0-4h" : item.AgeBand,
            BreachStateLabel: Humanize(item.SlaState),
            RootCauseCodeLabel: string.IsNullOrWhiteSpace(item.RootCauseCode) ? "Unset" : item.RootCauseCode,
            ResolutionCodeLabel: string.IsNullOrWhiteSpace(item.ResolutionCode) ? "Unset" : item.ResolutionCode,
            CommentCount: item.CommentCount,
             EvidenceCount: item.EvidenceCount,
             LastActivityText: item.LastActivityAt.HasValue ? FormatTimestamp(item.LastActivityAt.Value) : FormatTimestamp(item.LastUpdatedAt),
             SignOffChecklist: BuildSignOffChecklist(item))
        {
            Lineage = item.Lineage,
            Version = item.Version,
            LifecycleState = item.LifecycleState,
            PermittedCommands = item.PermittedCommands,
            HasBankEvidence = item.StatementEvidence?.Match.BankActivity is not null,
            HasLinkedAdjustment = Meridian.Strategies.Services.ReconciliationBreakAdjustmentService.HasJournalLink(item)
                || (item.EvidenceLinks ?? []).Any(link => link.StartsWith("ledger-event:", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(link["ledger-event:".Length..]))
        };
    }

    internal static string FormatMonetaryTotal(decimal? amount, string? currency, string? unavailableReason)
    {
        if (unavailableReason is not null || !amount.HasValue)
            return "Unavailable";
        if (amount == 0m && currency is null)
            return "No monetary breaks";
        return string.IsNullOrWhiteSpace(currency) ? "Unavailable" : FormatCurrency(amount, currency);
    }

    internal static string FormatQueueVariance(ReconciliationBreakQueueItem item)
    {
        if (item.Measures is not { Count: > 0 })
            return FormatCurrency(item.Variance, "USD");
        if (item.Measures.Count > 1)
            return "Multiple measures";
        var measure = item.Measures[0];
        if (measure.UnavailableReason is not null || measure.Variance is null)
            return "Unavailable";
        var unit = string.IsNullOrWhiteSpace(measure.Unit) || measure.Unit == "currency"
            ? "Currency unavailable" : measure.Unit;
        return $"{measure.Variance.Value.ToString("G29", System.Globalization.CultureInfo.InvariantCulture)} {unit}";
    }

    private static string JoinOrDefault(IReadOnlyList<string>? values, string fallback)
    {
        var nonBlankValues = values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
        if (nonBlankValues is null || nonBlankValues.Length == 0)
        {
            return fallback;
        }

        return string.Join(", ", nonBlankValues);
    }

    private static string BuildSlaBadge(ReconciliationBreakQueueItem item)
        => item.SlaDueAt.HasValue
           ? $"{Humanize(item.SlaState)} · due {FormatTimestamp(item.SlaDueAt.Value)}"
           : Humanize(item.SlaState);

    private static string BuildSignOffChecklist(ReconciliationBreakQueueItem item)
    {
        var checks = new List<string>();
        checks.Add(string.IsNullOrWhiteSpace(item.RootCauseCode) ? "root cause missing" : "root cause captured");
        checks.Add(string.IsNullOrWhiteSpace(item.ResolutionCode) ? "resolution code missing" : "resolution coded");
        checks.Add(item.EvidenceCount > 0 ? $"{item.EvidenceCount} evidence link(s)" : "evidence missing");
        checks.Add(item.SignedOffAt.HasValue ? "signed off" : "dual-control sign-off pending");
        return string.Join("; ", checks);
    }

    private static FundReconciliationCalibrationProfileRow MapCalibrationProfileRow(
        ReconciliationCalibrationProfileSummaryDto profile)
    {
        var activeBreakCount = profile.OpenBreakCount + profile.InReviewBreakCount;
        return new FundReconciliationCalibrationProfileRow(
            ToleranceProfileId: profile.ToleranceProfileId,
            ExceptionRoute: profile.ExceptionRoute,
            HighestSeverity: profile.HighestSeverity,
            HighestSeverityLabel: Humanize(profile.HighestSeverity),
            MaxToleranceBand: profile.MaxToleranceBand,
            MaxToleranceBandText: profile.MaxToleranceBand.HasValue ? profile.MaxToleranceBand.Value.ToString("N2") : "-",
            TotalBreakCount: profile.TotalBreakCount,
            ActiveBreakCount: activeBreakCount,
            PendingSignoffCount: profile.PendingSignoffCount,
            SignedOffCount: profile.SignedOffCount,
            LastUpdatedAtText: FormatTimestamp(profile.LastUpdatedAt));
    }

    private static bool IsPendingSignoff(string? signoffStatus)
        => string.Equals(signoffStatus, "Pending", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(signoffStatus, "PendingSignoff", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(signoffStatus, "pending-signoff", StringComparison.OrdinalIgnoreCase);

    private static FundReconciliationRunRow MapRunRow(FundReconciliationItem item)
    {
        var sourceType = string.Equals(item.ScopeLabel, "Strategy Run", StringComparison.OrdinalIgnoreCase)
            ? FundReconciliationSourceType.StrategyRun
            : FundReconciliationSourceType.AccountRun;
        var primaryLabel = sourceType == FundReconciliationSourceType.StrategyRun
            ? item.StrategyName ?? item.AccountDisplayName
            : item.AccountDisplayName;
        var secondaryLabel = sourceType == FundReconciliationSourceType.StrategyRun
            ? TrimMiddle(item.RunId)
            : item.AccountId == Guid.Empty ? "Account run" : TrimMiddle(item.AccountId.ToString("N"));

        return new FundReconciliationRunRow(
            RowKey: sourceType == FundReconciliationSourceType.StrategyRun
                ? $"strategy:{item.RunId}"
                : $"account:{item.ReconciliationRunId:N}",
            ReconciliationRunId: item.ReconciliationRunId,
            AccountId: item.AccountId,
            SourceType: sourceType,
            ScopeLabel: sourceType == FundReconciliationSourceType.StrategyRun ? "Strategy" : "Account",
            ScopeIcon: sourceType == FundReconciliationSourceType.StrategyRun ? "\u2699" : "\u25A3",
            PrimaryLabel: primaryLabel,
            SecondaryLabel: secondaryLabel,
            Status: item.Status,
            StatusLabel: Humanize(item.Status),
            StatusIcon: GetRunStatusIcon(item),
            AsOfDate: item.AsOfDate,
            AsOfDateText: item.AsOfDate.ToString("yyyy-MM-dd"),
            TotalChecks: item.TotalChecks,
            TotalMatched: item.TotalMatched,
            TotalBreaks: item.TotalBreaks,
            BreakAmountTotal: item.BreakAmountTotal,
            BreakAmountText: FormatMonetaryTotal(item.ComparableBreakAmountTotal, item.BreakAmountCurrency, item.BreakAmountUnavailableReason),
            RequestedAt: item.RequestedAt,
            RequestedAtText: FormatTimestamp(item.RequestedAt),
            CompletedAt: item.CompletedAt,
            CompletedAtText: item.CompletedAt.HasValue ? FormatTimestamp(item.CompletedAt.Value) : "Pending",
            SecurityIssueCount: item.SecurityIssueCount,
            HasSecurityCoverageIssues: item.HasSecurityCoverageIssues,
            CoverageLabel: item.CoverageLabel,
            StrategyName: item.StrategyName,
            RunId: item.RunId);
    }

    private static FundReconciliationDetailModel BuildStrategyDetail(
        ReconciliationRunDetail detail,
        string baseCurrency,
        FundReconciliationBreakQueueRow? focusBreak,
        string fallbackActorLabel,
        FundReconciliationRunRow? runOverride = null)
    {
        var strategyName = runOverride?.PrimaryLabel
            ?? focusBreak?.StrategyName
            ?? detail.Summary.RunId;
        var lastUpdated = detail.Summary.CreatedAt;
        var exceptionRows = detail.Breaks
            .SelectMany(breakItem => MapStrategyBreakMeasures(breakItem, baseCurrency,
                focusBreak?.BreakId.EndsWith($":{breakItem.CheckId}", StringComparison.OrdinalIgnoreCase) == true))
            .ToArray();
        var allChecks = detail.Matches
            .SelectMany(match => MapStrategyMatchMeasures(match, baseCurrency))
            .Concat(exceptionRows)
            .ToArray();

        var securityCoverage = (detail.SecurityCoverageIssues ?? [])
            .Select(issue => new FundReconciliationSecurityCoverageRow(
                Source: issue.Source,
                Symbol: issue.Symbol,
                AccountName: issue.AccountName ?? "\u2014",
                Reason: issue.Reason))
            .ToArray();

        var auditRows = new List<FundReconciliationAuditTrailRow>
        {
            new(
                Timestamp: detail.Summary.CreatedAt,
                TimestampText: FormatTimestamp(detail.Summary.CreatedAt),
                Title: "Reconciliation recorded",
                Description: $"{detail.Summary.MatchCount} matched checks and {detail.Summary.BreakCount} break(s) were captured.",
                ActorLabel: "workstation"),
            new(
                Timestamp: detail.Summary.PortfolioAsOf ?? detail.Summary.CreatedAt,
                TimestampText: FormatTimestamp(detail.Summary.PortfolioAsOf ?? detail.Summary.CreatedAt),
                Title: "Portfolio as of",
                Description: FormatTimestamp(detail.Summary.PortfolioAsOf),
                ActorLabel: "portfolio"),
            new(
                Timestamp: detail.Summary.LedgerAsOf ?? detail.Summary.CreatedAt,
                TimestampText: FormatTimestamp(detail.Summary.LedgerAsOf ?? detail.Summary.CreatedAt),
                Title: "Ledger as of",
                Description: FormatTimestamp(detail.Summary.LedgerAsOf),
                ActorLabel: "ledger")
        };

        if (focusBreak?.ReviewedAt is not null)
        {
            auditRows.Add(new FundReconciliationAuditTrailRow(
                Timestamp: focusBreak.ReviewedAt.Value,
                TimestampText: FormatTimestamp(focusBreak.ReviewedAt.Value),
                Title: "Break moved to review",
                Description: string.IsNullOrWhiteSpace(focusBreak.AssignedToLabel)
                    ? "Assigned for review."
                    : $"Assigned to {focusBreak.AssignedToLabel}.",
                ActorLabel: focusBreak.ReviewedBy ?? fallbackActorLabel));
        }

        if (focusBreak?.ResolvedAt is not null)
        {
            auditRows.Add(new FundReconciliationAuditTrailRow(
                Timestamp: focusBreak.ResolvedAt.Value,
                TimestampText: FormatTimestamp(focusBreak.ResolvedAt.Value),
                Title: "Break closed",
                Description: string.IsNullOrWhiteSpace(focusBreak.ResolutionNote)
                    ? "Resolution note was not captured."
                    : focusBreak.ResolutionNote,
                ActorLabel: focusBreak.ResolvedBy ?? fallbackActorLabel));
        }

        auditRows.Sort(static (left, right) => right.Timestamp.CompareTo(left.Timestamp));

        var monetaryTotal = ReconciliationMonetaryTotal.FromBreaks(detail.Breaks);
        return new FundReconciliationDetailModel(
            SourceType: FundReconciliationSourceType.StrategyRun,
            DetailKey: runOverride?.RowKey ?? $"strategy:{detail.Summary.RunId}",
            Title: strategyName,
            Subtitle: $"Strategy run reconciliation · {detail.Summary.RunId}",
            StatusLabel: GetStrategyStatusLabel(detail.Summary),
            CoverageSummary: detail.Summary.HasSecurityCoverageIssues
                ? $"{detail.Summary.SecurityIssueCount} security coverage issue(s) remain open."
                : "Security Master coverage is aligned for this run.",
            LastUpdatedText: FormatTimestamp(lastUpdated),
            AccountId: null,
            ReconciliationRunId: Guid.TryParse(detail.Summary.ReconciliationRunId, out var parsedGuid) ? parsedGuid : Guid.Empty,
            RunId: detail.Summary.RunId,
            FocusBreakId: focusBreak?.BreakId,
            SupportsBreakActions: focusBreak is not null,
            TotalChecks: detail.Summary.MatchCount + detail.Summary.BreakCount,
            TotalMatched: detail.Summary.MatchCount,
            TotalBreaks: detail.Summary.BreakCount,
            BreakAmountTotal: monetaryTotal.Amount ?? 0m,
            SecurityIssueCount: detail.Summary.SecurityIssueCount,
            EmptyExceptionsText: "No open strategy-run exceptions remain for this reconciliation.",
            EmptySecurityCoverageText: "Security coverage is fully aligned for this strategy-run reconciliation.",
            ExceptionRows: exceptionRows,
            AllCheckRows: allChecks,
            SecurityCoverageRows: securityCoverage,
            AuditRows: auditRows)
        { BreakAmountDisplayOverride = FormatMonetaryTotal(monetaryTotal.Amount, monetaryTotal.Currency, monetaryTotal.UnavailableReason) };
    }

    private static FundReconciliationDetailModel BuildAccountDetail(
        FundReconciliationRunRow runRow,
        IReadOnlyList<AccountReconciliationResultDto> results,
        string baseCurrency,
        string fallbackActorLabel)
    {
        // Shared active-blocker contract: a result superseded or resolved by a later reconciliation
        // is history, not an open exception, even though its own outcome stays "Break".
        var exceptionRows = results
            .Where(result => !result.IsMatch && result.SupersededByResultId is null)
            .Select(result => MapAccountResult(result, baseCurrency))
            .ToArray();
        var allRows = results
            .Select(result => MapAccountResult(result, baseCurrency))
            .ToArray();
        var auditRows = new[]
        {
            new FundReconciliationAuditTrailRow(
                Timestamp: runRow.RequestedAt,
                TimestampText: runRow.RequestedAtText,
                Title: "Account reconciliation requested",
                Description: $"{runRow.TotalChecks} check(s) were evaluated for {runRow.PrimaryLabel}.",
                ActorLabel: fallbackActorLabel),
            new FundReconciliationAuditTrailRow(
                Timestamp: runRow.CompletedAt ?? runRow.RequestedAt,
                TimestampText: runRow.CompletedAtText,
                Title: "Account reconciliation status",
                Description: runRow.StatusLabel,
                ActorLabel: "account-service")
        };

        return new FundReconciliationDetailModel(
            SourceType: FundReconciliationSourceType.AccountRun,
            DetailKey: runRow.RowKey,
            Title: runRow.PrimaryLabel,
            Subtitle: $"Account reconciliation · {runRow.AsOfDateText}",
            StatusLabel: runRow.StatusLabel,
            CoverageSummary: "Account-level reconciliation does not currently expose Security Master coverage metadata.",
            LastUpdatedText: runRow.CompletedAtText,
            AccountId: runRow.AccountId == Guid.Empty ? null : runRow.AccountId,
            ReconciliationRunId: runRow.ReconciliationRunId,
            RunId: null,
            FocusBreakId: null,
            SupportsBreakActions: false,
            TotalChecks: runRow.TotalChecks,
            TotalMatched: runRow.TotalMatched,
            TotalBreaks: runRow.TotalBreaks,
            BreakAmountTotal: runRow.BreakAmountTotal,
            SecurityIssueCount: 0,
            EmptyExceptionsText: "No account-level review items are open for this reconciliation run.",
            EmptySecurityCoverageText: "Security coverage detail is only available on strategy-run reconciliation items.",
            ExceptionRows: exceptionRows,
            AllCheckRows: allRows,
            SecurityCoverageRows: [],
            AuditRows: auditRows)
        { BreakAmountDisplayOverride = runRow.BreakAmountText };
    }

    internal static IReadOnlyList<FundReconciliationCheckDetailRow> MapStrategyBreakMeasures(
        ReconciliationBreakDto item, string baseCurrency, bool highlighted = false) => MapStrategyMeasures(new(
            RowKey: item.CheckId,
            CheckLabel: item.Label,
            CategoryLabel: Humanize(item.Category),
            StatusLabel: Humanize(item.Status),
            StatusIcon: GetBreakStatusIcon(item.Status),
            SourceLabel: item.MissingSource,
            ExpectedAmountText: FormatCurrency(item.ExpectedAmount, baseCurrency),
            ActualAmountText: FormatCurrency(item.ActualAmount, baseCurrency),
            VarianceText: FormatCurrency(Math.Abs(item.Variance), baseCurrency),
            Reason: item.Reason,
            ExpectedAsOfText: FormatTimestamp(item.ExpectedAsOf),
            ActualAsOfText: FormatTimestamp(item.ActualAsOf),
            IsHighlighted: highlighted), item.Measures);

    internal static IReadOnlyList<FundReconciliationCheckDetailRow> MapStrategyMatchMeasures(
        ReconciliationMatchDto item, string baseCurrency) => MapStrategyMeasures(new(
            RowKey: $"match:{item.CheckId}",
            CheckLabel: item.Label,
            CategoryLabel: "Matched",
            StatusLabel: "Matched",
            StatusIcon: "\u2713",
            SourceLabel: $"{item.ExpectedSource} \u2192 {item.ActualSource}",
            ExpectedAmountText: FormatCurrency(item.ExpectedAmount, baseCurrency),
            ActualAmountText: FormatCurrency(item.ActualAmount, baseCurrency),
            VarianceText: FormatCurrency(Math.Abs(item.Variance), baseCurrency),
            Reason: "Matched",
            ExpectedAsOfText: FormatTimestamp(item.ExpectedAsOf),
            ActualAsOfText: FormatTimestamp(item.ActualAsOf)), item.Measures);

    private static IReadOnlyList<FundReconciliationCheckDetailRow> MapStrategyMeasures(
        FundReconciliationCheckDetailRow row, IReadOnlyList<ReconciliationBreakMeasureDto>? measures)
    {
        if (measures is not { Count: > 0 })
            return [row];
        return measures.Select(measure =>
        {
            var label = measure.Kind switch
            {
                ReconciliationBreakMeasureKindDto.Quantity => "Quantity",
                ReconciliationBreakMeasureKindDto.CostBasis => "Cost basis",
                _ => "Value"
            };
            string FormatMeasure(decimal? value) => value.HasValue
                ? $"{value.Value.ToString("G29", System.Globalization.CultureInfo.InvariantCulture)} {measure.Unit}".TrimEnd()
                : "Unavailable";
            return row with
            {
                RowKey = $"{row.RowKey}:{measure.Kind}",
                CheckLabel = $"{row.CheckLabel} · {label}",
                ExpectedAmountText = FormatMeasure(measure.Expected),
                ActualAmountText = FormatMeasure(measure.Actual),
                VarianceText = FormatMeasure(measure.Variance),
                ToleranceText = FormatMeasure(measure.Tolerance),
                Reason = string.IsNullOrWhiteSpace(measure.UnavailableReason)
                    ? row.Reason : $"{row.Reason} {measure.UnavailableReason}"
            };
        }).ToArray();
    }

    private static FundReconciliationCheckDetailRow MapAccountResult(AccountReconciliationResultDto result, string baseCurrency)
        => new(
            RowKey: result.ResultId.ToString("N"),
            CheckLabel: result.CheckLabel,
            CategoryLabel: result.Category,
            StatusLabel: result.IsMatch || result.SupersededByResultId is null ? result.Status
                : result.ResolvedAt is not null ? "Resolved" : "Superseded",
            StatusIcon: result.IsMatch || result.SupersededByResultId is not null ? "\u2713" : "\u26A0",
            SourceLabel: result.Category,
            ExpectedAmountText: FormatCurrency(result.ExpectedAmount, baseCurrency),
            ActualAmountText: FormatCurrency(result.ActualAmount, baseCurrency),
            VarianceText: FormatCurrency(result.Variance.HasValue ? Math.Abs(result.Variance.Value) : null, baseCurrency),
            Reason: result.Reason,
            ExpectedAsOfText: "\u2014",
            ActualAsOfText: "\u2014");

    private static int GetBreakQueuePriority(ReconciliationBreakQueueStatus status) => status switch
    {
        ReconciliationBreakQueueStatus.Open => 0,
        ReconciliationBreakQueueStatus.InReview => 1,
        ReconciliationBreakQueueStatus.Resolved => 2,
        ReconciliationBreakQueueStatus.Dismissed => 3,
        _ => 4
    };

    private static string GetStrategyStatusLabel(ReconciliationRunSummary summary)
    {
        if (summary.OpenBreakCount > 0)
        {
            return "Breaks open";
        }

        if (summary.HasSecurityCoverageIssues)
        {
            return "Security coverage open";
        }

        return "Matched";
    }

    private static string GetQueueStatusIcon(ReconciliationBreakQueueStatus status) => status switch
    {
        ReconciliationBreakQueueStatus.Open => "\u26A0",
        ReconciliationBreakQueueStatus.InReview => "\u25F7",
        ReconciliationBreakQueueStatus.Resolved => "\u2713",
        ReconciliationBreakQueueStatus.Dismissed => "\u2715",
        _ => "\u2022"
    };

    private static string GetRunStatusIcon(FundReconciliationItem item)
    {
        if (item.TotalBreaks > 0)
        {
            return "\u26A0";
        }

        if (item.HasSecurityCoverageIssues)
        {
            return "\u2691";
        }

        return "\u2713";
    }

    private static string GetBreakStatusIcon(ReconciliationBreakStatus status) => status switch
    {
        ReconciliationBreakStatus.Open => "\u26A0",
        ReconciliationBreakStatus.Investigating => "\u25F7",
        ReconciliationBreakStatus.Resolved => "\u2713",
        ReconciliationBreakStatus.Matched => "\u2713",
        _ => "\u2022"
    };

    private static string Humanize<TEnum>(TEnum value)
        where TEnum : struct, Enum
        => Humanize(value.ToString());

    private static string Humanize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "\u2014";
        }

        var buffer = new List<char>(value.Length * 2);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character is '_' or '-')
            {
                buffer.Add(' ');
                continue;
            }

            if (index > 0 &&
                char.IsUpper(character) &&
                buffer.Count > 0 &&
                buffer[^1] != ' ')
            {
                buffer.Add(' ');
            }

            buffer.Add(character);
        }

        return string.Join(' ',
            new string(buffer.ToArray())
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(token => char.ToUpperInvariant(token[0]) + token[1..].ToLowerInvariant()));
    }

    private static string FormatCurrency(decimal? amount, string currencyCode)
        => amount.HasValue
            ? $"{currencyCode} {amount.Value:N2}"
            : "\u2014";

    private static string FormatTimestamp(DateTimeOffset? value)
        => value.HasValue
            ? UtcFormat.FormatDisplayTimestamp(value.Value)
            : "\u2014";

    private static string TrimMiddle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "\u2014";
        }

        if (value.Length <= 14)
        {
            return value;
        }

        return $"{value[..6]}\u2026{value[^6..]}";
    }
}
