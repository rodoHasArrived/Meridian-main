using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Application.Monitoring;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Builds a single review packet for Strategy, Trading, and Accounting to inspect
/// the same run, portfolio, ledger, reconciliation, brokerage, and coverage evidence.
/// </summary>
public sealed class StrategyRunReviewPacketService
{
    private readonly StrategyRunReadService _runReadService;
    private readonly StrategyRunContinuityService _continuityService;
    private readonly IServiceProvider _services;
    private readonly ILogger<StrategyRunReviewPacketService> _logger;

    public StrategyRunReviewPacketService(
        StrategyRunReadService runReadService,
        StrategyRunContinuityService continuityService,
        IServiceProvider services,
        ILogger<StrategyRunReviewPacketService> logger)
    {
        _runReadService = runReadService ?? throw new ArgumentNullException(nameof(runReadService));
        _continuityService = continuityService ?? throw new ArgumentNullException(nameof(continuityService));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<StrategyRunReviewPacketDto?> GetAsync(
        string runId,
        Guid? fundAccountId = null,
        CancellationToken ct = default) =>
        GetCoreAsync(runId, scope: null, fundAccountId, ct);

    public Task<StrategyRunReviewPacketDto?> GetAsync(
        string runId,
        StrategyRunReadScope scope,
        Guid? fundAccountId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return GetCoreAsync(runId, scope, fundAccountId, ct);
    }

    private async Task<StrategyRunReviewPacketDto?> GetCoreAsync(
        string runId,
        StrategyRunReadScope? scope,
        Guid? fundAccountId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ct.ThrowIfCancellationRequested();

        var run = scope is null
            ? await _runReadService.GetRunDetailAsync(runId, ct).ConfigureAwait(false)
            : await _runReadService.GetRunDetailAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        var continuityTask = ReadOptionalAsync("continuity", scope is null
            ? _continuityService.GetRunContinuityAsync(runId, ct)
            : _continuityService.GetRunContinuityAsync(runId, scope, ct), ct);
        var fillsTask = ReadOptionalAsync("fills", scope is null
            ? _runReadService.GetFillsAsync(runId, ct)
            : _runReadService.GetFillsAsync(runId, scope, ct), ct);
        var attributionTask = ReadOptionalAsync("attribution", scope is null
            ? _runReadService.GetAttributionAsync(runId, ct)
            : _runReadService.GetAttributionAsync(runId, scope, ct), ct);
        var brokerageTask = ReadOptionalAsync("brokerageSync",
            ResolveBrokerageStatusAsync(fundAccountId == run.Summary.FundAccountId ? fundAccountId : null, ct), ct);

        await Task.WhenAll(continuityTask, fillsTask, attributionTask, brokerageTask).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var continuity = await continuityTask.ConfigureAwait(false);
        RecordContinuityMetrics(continuity);
        var fills = await fillsTask.ConfigureAwait(false);
        var attribution = await attributionTask.ConfigureAwait(false);
        var brokerageStatus = await brokerageTask.ConfigureAwait(false);
        var sources = new List<StrategyRunEvidenceSourceDto>
        {
            new("run", StrategyRunEvidenceSourceDto.Observed, RunRoute(UiApiRoutes.RunsReviewPacket)),
            new("continuity", continuity is null ? StrategyRunEvidenceSourceDto.Unavailable : StrategyRunEvidenceSourceDto.Observed,
                RunRoute(UiApiRoutes.RunsContinuity)),
            new("fills", CollectionState(fills?.FillRowsRetained == true
                ? fills.Fills.Count : null), RunRoute(UiApiRoutes.RunsFills)),
            new("attribution", CollectionState(attribution?.BySymbol.Count),
                RunRoute(UiApiRoutes.RunsAttribution))
        };
        if (fundAccountId is { } accountId)
        {
            // A status record can exist for a link that has never delivered a snapshot.
            // Even an empty successful sync has an observed status. Its counts are account-wide.
            sources.Add(new("brokerageSync", brokerageStatus?.LastSuccessfulSyncAt is null
                ? StrategyRunEvidenceSourceDto.Unavailable : StrategyRunEvidenceSourceDto.Observed,
                UiApiRoutes.WithParam(UiApiRoutes.FundAccountBrokerageSyncStatus, "accountId", accountId.ToString())));
        }

        var workItems = BuildWorkItems(run, continuity, brokerageStatus, fundAccountId, sources);
        // Whether anyone has reviewed the run is a separate question from whether its evidence
        // was read, so the reminder sits beside the evidence items and replaces none of them.
        var reviewItems = await ReadRunReviewWorkItemsAsync(runId, scope, ct).ConfigureAwait(false);
        if (reviewItems.Count > 0)
        {
            workItems = [.. workItems.Concat(reviewItems)
                .OrderByDescending(static item => item.Tone)
                .ThenBy(static item => item.CreatedAt)];
        }

        var warnings = workItems
            .Where(static item => item.Tone is OperatorWorkItemToneDto.Warning or OperatorWorkItemToneDto.Critical)
            .Select(static item => item.Detail)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new StrategyRunReviewPacketDto(
            RunId: runId,
            GeneratedAt: DateTimeOffset.UtcNow,
            Run: run,
            Continuity: continuity,
            Fills: fills,
            Attribution: attribution,
            BrokerageSync: brokerageStatus,
            WorkItems: workItems,
            Warnings: warnings)
        {
            EvidenceSources = sources
        };

        string RunRoute(string route) => UiApiRoutes.WithParam(route, "runId", runId);
    }

    private static string CollectionState(int? count) => count switch
    {
        null => StrategyRunEvidenceSourceDto.Unavailable,
        0 => StrategyRunEvidenceSourceDto.ObservedEmpty,
        _ => StrategyRunEvidenceSourceDto.Observed
    };

    private async Task<T?> ReadOptionalAsync<T>(string source, Task<T?> read, CancellationToken ct) where T : class
    {
        try
        {
            return await read.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.Data.Common.DbException or HttpRequestException)
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "Unable to read optional run evidence source {Source}", source);
            return null;
        }
    }

    private async Task<IReadOnlyList<OperatorWorkItemDto>> ReadRunReviewWorkItemsAsync(
        string runId, StrategyRunReadScope? scope, CancellationToken ct)
    {
        if (_services.GetService(typeof(StrategyRunReviewQueueService)) is not StrategyRunReviewQueueService queue)
            return [];

        try
        {
            var (item, storeUnreadable) = await queue.ReadRunAsync(runId, scope, ct: ct).ConfigureAwait(false);
            var items = new List<OperatorWorkItemDto>();
            // With an unreliable store a run with no item of its own is still held from live promotion.
            if (storeUnreadable is not null)
                items.Add(StrategyRunReviewWorkItems.BuildStoreUnreadable(storeUnreadable, DateTimeOffset.UtcNow));
            if (item is not null && StrategyRunReviewWorkItems.Build(item, includeInformation: true) is { } workItem)
                items.Add(workItem);
            return items;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unread is reported, never shown as nothing to review. The item names no run: the
            // fault is the store's, and the inbox keeps one such item whichever path raised it.
            var safeRunId = runId.Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal);
            _logger.LogWarning(ex, "Unable to read the retained reviews of run {RunId}", safeRunId);
            return [StrategyRunReviewWorkItems.BuildUnavailable(DateTimeOffset.UtcNow)];
        }
    }

    private static void RecordContinuityMetrics(StrategyRunContinuityDetail? continuity)
    {
        if (continuity is null)
        {
            return;
        }

        if (continuity.ContinuityStatus.RunHealth == StrategyRunContinuitySeamHealthStatus.Stale)
        {
            PrometheusMetrics.RecordRunContinuityStaleProjection("operator-inbox", "run-health-stale");
        }

        foreach (var warning in continuity.ContinuityStatus.Warnings)
        {
            switch (warning.Code)
            {
                case "as-of-drift":
                    PrometheusMetrics.RecordRunContinuityStaleProjection("operator-inbox", warning.Code);
                    break;
                case "lineage-parent-source-mismatch":
                case "lineage-promotion-gap":
                    PrometheusMetrics.RecordRunContinuityCrossSurfaceIdentityMismatch("operator-inbox", warning.Code);
                    break;
                case "lineage-missing-parent-with-source":
                case "promotion-target-run-missing":
                case "promotion-lineage-shape-inconsistent":
                    PrometheusMetrics.RecordRunContinuityMissingLineage("operator-inbox", warning.Code);
                    break;
            }
        }
    }

    private async Task<WorkstationBrokerageSyncStatusDto?> ResolveBrokerageStatusAsync(
        Guid? fundAccountId,
        CancellationToken ct)
    {
        if (!fundAccountId.HasValue)
        {
            return null;
        }

        var syncService = _services.GetService(typeof(BrokeragePortfolioSyncService)) as BrokeragePortfolioSyncService;
        return syncService is null
            ? null
            : await syncService.GetStatusAsync(fundAccountId.Value, ct).ConfigureAwait(false);
    }

    private IReadOnlyList<OperatorWorkItemDto> BuildWorkItems(
        StrategyRunDetail run,
        StrategyRunContinuityDetail? continuity,
        WorkstationBrokerageSyncStatusDto? brokerageStatus,
        Guid? fundAccountId,
        IReadOnlyList<StrategyRunEvidenceSourceDto> sources)
    {
        var items = new List<OperatorWorkItemDto>();
        var runId = run.Summary.RunId;

        if (run.Promotion?.RequiresReview == true || run.Summary.Promotion?.RequiresReview == true)
        {
            var promotion = run.Promotion ?? run.Summary.Promotion!;
            items.Add(NewItem(
                "promotion-review",
                OperatorWorkItemKindDto.PromotionReview,
                "Promotion review required",
                promotion.Reason,
                OperatorWorkItemToneDto.Warning,
                runId,
                auditReference: promotion.AuditReference));
        }

        var missingSecurityCount =
            (run.Portfolio?.SecurityMissingCount ?? 0)
            + (run.Ledger?.SecurityMissingCount ?? 0);
        if (missingSecurityCount > 0)
        {
            items.Add(NewItem(
                "security-master-coverage-gap",
                OperatorWorkItemKindDto.SecurityMasterCoverage,
                "Security Master coverage gap",
                $"{missingSecurityCount} run security reference(s) are missing coverage.",
                OperatorWorkItemToneDto.Warning,
                runId));
        }

        if (continuity?.ContinuityStatus.Warnings is { Count: > 0 } continuityWarnings)
        {
            foreach (var warning in continuityWarnings)
            {
                items.Add(NewItem(
                    $"continuity-{warning.Code}",
                    OperatorWorkItemKindDto.ReconciliationBreak,
                    warning.Code,
                    warning.Message,
                    warning.Code.Contains("break", StringComparison.OrdinalIgnoreCase)
                        ? OperatorWorkItemToneDto.Critical
                        : OperatorWorkItemToneDto.Warning,
                    runId));
            }
        }

        if (brokerageStatus is not null && brokerageStatus.Health is not WorkstationBrokerageSyncHealth.Healthy)
        {
            items.Add(NewItem(
                "brokerage-sync-attention",
                OperatorWorkItemKindDto.BrokerageSync,
                "Brokerage sync attention",
                brokerageStatus.Warnings.FirstOrDefault()
                    ?? brokerageStatus.LastError
                    ?? "Brokerage sync is not healthy.",
                brokerageStatus.Health is WorkstationBrokerageSyncHealth.Failed
                    ? OperatorWorkItemToneDto.Critical
                    : OperatorWorkItemToneDto.Warning,
                runId,
                fundAccountId,
                providerId: brokerageStatus.ProviderId));
        }

        foreach (var source in sources.Where(static source => source.State == StrategyRunEvidenceSourceDto.Unavailable))
        {
            var label = source.Source switch
            {
                "brokerageSync" => "Brokerage sync",
                "fills" => "Fill detail",
                "attribution" => "Symbol attribution",
                _ => "Run continuity"
            };
            items.Add(NewItem($"missing-{source.Source}", OperatorWorkItemKindDto.RunEvidenceGap,
                $"{label} unavailable", $"{label} evidence is unavailable for this review.",
                OperatorWorkItemToneDto.Warning, runId) with
            {
                TargetRoute = source.TargetRoute,
                FundAccountId = source.Source == "brokerageSync" ? fundAccountId : null
            });
        }

        if (items.Count == 0)
        {
            items.Add(NewItem(
                "review-packet-ready",
                OperatorWorkItemKindDto.PromotionReview,
                "Review packet ready",
                "Each requested source has a retained observation.",
                OperatorWorkItemToneDto.Success,
                runId));
        }

        _logger.LogDebug("Built review packet work item set for run {RunId}: {Count}", runId, items.Count);
        return items
            .OrderByDescending(static item => item.Tone)
            .ThenBy(static item => item.CreatedAt)
            .ToArray();
    }

    private static OperatorWorkItemDto NewItem(
        string idPrefix,
        OperatorWorkItemKindDto kind,
        string label,
        string detail,
        OperatorWorkItemToneDto tone,
        string? runId,
        Guid? fundAccountId = null,
        string? auditReference = null,
        string? providerId = null)
    {
        var navigation = ResolveNavigation(kind, runId, fundAccountId, providerId);
        var scope = fundAccountId?.ToString("N") ?? runId ?? auditReference ?? label;
        return new(
            WorkItemId: BuildScopedId(idPrefix, scope),
            Kind: kind,
            Label: label,
            Detail: detail,
            Tone: tone,
            CreatedAt: DateTimeOffset.UtcNow,
            RunId: runId,
            FundAccountId: fundAccountId,
            AuditReference: auditReference,
            Workspace: navigation.Workspace,
            TargetRoute: navigation.TargetRoute,
            TargetPageTag: navigation.TargetPageTag);
    }

    private static (string Workspace, string TargetRoute, string TargetPageTag) ResolveNavigation(
        OperatorWorkItemKindDto kind,
        string? runId,
        Guid? fundAccountId,
        string? providerId)
    {
        return kind switch
        {
            OperatorWorkItemKindDto.SecurityMasterCoverage => (
                "Accounting",
                UiApiRoutes.WorkstationSecurityMasterSearch,
                "SecurityMaster"),
            OperatorWorkItemKindDto.ReconciliationBreak or OperatorWorkItemKindDto.ReportPackApproval => (
                "Accounting",
                UiApiRoutes.ReconciliationBreakQueue,
                "FundReconciliation"),
            OperatorWorkItemKindDto.BrokerageSync => (
                "Settings",
                ProviderNavigationRouteMapper.ResolveProviderConnectionSettingsRoute(providerId),
                "ProviderConnectionCenter"),
            _ => (
                "Trading",
                string.IsNullOrWhiteSpace(runId)
                    ? UiApiRoutes.WorkstationTradingReadiness
                    : UiApiRoutes.WithParam(UiApiRoutes.RunsReviewPacket, "runId", runId),
                "TradingShell")
        };
    }

    private static string BuildScopedId(string prefix, string scope)
    {
        var normalizedPrefix = NormalizeIdToken(prefix);
        var normalizedScope = NormalizeIdToken(scope);
        return string.IsNullOrEmpty(normalizedScope)
            ? normalizedPrefix
            : $"{normalizedPrefix}-{normalizedScope}";
    }

    private static string NormalizeIdToken(string value)
    {
        Span<char> buffer = stackalloc char[value.Length];
        var length = 0;
        var previousWasSeparator = false;

        foreach (var character in value.Trim())
        {
            if (char.IsLetterOrDigit(character))
            {
                buffer[length++] = char.ToLowerInvariant(character);
                previousWasSeparator = false;
                continue;
            }

            if (!previousWasSeparator && length > 0)
            {
                buffer[length++] = '-';
                previousWasSeparator = true;
            }
        }

        if (length > 0 && buffer[length - 1] == '-')
        {
            length--;
        }

        return new string(buffer[..length]);
    }
}
