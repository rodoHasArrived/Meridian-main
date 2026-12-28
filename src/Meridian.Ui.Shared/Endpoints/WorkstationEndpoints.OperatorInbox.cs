using System.Globalization;
using Meridian.Application.Monitoring;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Operator Inbox composition for the workstation API surface: builds the prioritized operator
/// work-item inbox (trading-readiness work items, run-review packets, reconciliation-break work
/// items), continuity metrics, operator navigation routing, and the inbox summary. Split out of
/// the WorkstationEndpoints core partial as a behavior-preserving relocation; the inline inbox
/// route lambda and the shared GetTradingOperatorReadinessAsync / NormalizeOperatorInboxToken
/// helpers remain in core.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static async Task<OperatorInboxDto> BuildOperatorInboxAsync(Guid? fundAccountId, HttpContext context)
    {
        var asOf = DateTimeOffset.UtcNow;

        // The inbox aggregates four families whose own routes carry different permissions, so each
        // contribution is gated by the permission its source route requires -- including the
        // trading-readiness base, which is a contribution like any other rather than a floor. The
        // route admits the union of the four, so leaving this one ungated would hand trading
        // readiness to a caller admitted only for run review, and gating the route on ViewTrades
        // instead would shut every strategy-permitted role out of the run-review items it may read.
        // Without per-contribution gating the single route-level permission would decide the whole
        // payload, and reconciliation break items carry the strategy name, break reason, status and
        // assignee, not merely a count.
        var readiness = EndpointAuthorization.HasPermission(context, UserPermission.ViewTrades)
            ? await GetTradingOperatorReadinessAsync(fundAccountId, context).ConfigureAwait(false)
            : null;
        var workItems = readiness is null
            ? new List<OperatorWorkItemDto>()
            : readiness.WorkItems.Select(AttachOperatorNavigation).ToList();

        if (HasRunReviewInboxPermission(context))
        {
            await AddRunReviewPacketWorkItemsAsync(context, fundAccountId, workItems, asOf).ConfigureAwait(false);
        }

        if (CanViewReconciliationBreakQueue(context))
        {
            await AddReconciliationBreakWorkItemsAsync(context, fundAccountId, workItems, asOf).ConfigureAwait(false);
        }

        if (HasRunReviewInboxPermission(context))
        {
            await AddDiscoveryMonitorWorkItemsAsync(context, workItems).ConfigureAwait(false);
            await AddRunReviewQueueWorkItemsAsync(context, fundAccountId, workItems, asOf).ConfigureAwait(false);
        }

        if (EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster))
        {
            await AddBondStudyMonitorWorkItemsAsync(context, workItems, asOf).ConfigureAwait(false);
        }

        if (EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
        {
            await AddExerciseNoticeWorkItemsAsync(context, workItems, asOf).ConfigureAwait(false);
        }

        if (EndpointAuthorization.HasPermission(context, UserPermission.ManageOrders))
        {
            await AddRiskEscalationWorkItemsAsync(context, workItems).ConfigureAwait(false);
        }

        // Approving needs ManageDirectLending, and the page the row opens needs ViewDirectLending.
        if (EndpointAuthorization.HasPermission(context, UserPermission.ManageDirectLending)
            && EndpointAuthorization.HasPermission(context, UserPermission.ViewDirectLending))
        {
            await AddPaymentApprovalWorkItemsAsync(context, workItems, asOf).ConfigureAwait(false);
        }

        if (EndpointAuthorization.HasPermission(context, UserPermission.ViewDiagnostics))
        {
            await AddRestoreCheckWorkItemAsync(context, workItems, asOf).ConfigureAwait(false);
        }

        var operatorInbox = context.RequestServices.GetService<IOperatorInboxService>();
        if (operatorInbox is not null && HasContributedInboxPermission(context))
        {
            var contributedItems = await operatorInbox.GetItemsAsync(context.RequestAborted).ConfigureAwait(false);
            workItems.AddRange(contributedItems
                .Where(item => CanReceiveContributedInboxItem(context, item))
                .Select(AttachOperatorNavigation));
        }

        PreferCanonicalReconciliationBreakWorkItems(workItems);

        var items = workItems
            .Where(item => !fundAccountId.HasValue || !item.FundAccountId.HasValue || item.FundAccountId == fundAccountId)
            .GroupBy(static item => item.WorkItemId, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group
                .OrderByDescending(static item => item.Tone)
                .ThenByDescending(static item => item.CreatedAt)
                .First())
            .Select(item => OperatorInboxPriorityScoringService.ApplyScore(item, asOf))
            .OrderByDescending(static item => item.PriorityScore)
            .ThenByDescending(static item => item.Tone)
            .ThenBy(static item => item.CreatedAt)
            .ThenBy(static item => item.WorkItemId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        RecordOperatorInboxContinuityMetrics(items);

        var criticalCount = items.Count(static item => item.Tone == OperatorWorkItemToneDto.Critical);
        var warningCount = items.Count(static item => item.Tone == OperatorWorkItemToneDto.Warning);
        var reviewCount = criticalCount + warningCount;

        return new OperatorInboxDto(
            AsOf: asOf,
            Items: items,
            CriticalCount: criticalCount,
            WarningCount: warningCount,
            ReviewCount: reviewCount,
            Summary: BuildOperatorInboxSummary(items, criticalCount, warningCount, readiness?.PortfolioLedgerWorkflowStatus));
    }

    /// <summary>
    /// Run-review packets restate strategy-run detail, so they are contributed only to callers the
    /// run drill-in routes admit.
    /// </summary>
    private static bool HasRunReviewInboxPermission(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.ViewStrategies,
            UserPermission.ManageStrategies);

    /// <summary>
    /// Whether the caller may receive <em>any</em> contributed item. This admits the collection; it is
    /// not authority over everything in it — see <see cref="CanReceiveContributedInboxItem"/>.
    /// </summary>
    private static bool HasContributedInboxPermission(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.ViewDirectLending,
            UserPermission.ManageDirectLending,
            UserPermission.AdminMaintenance);

    /// <summary>
    /// One <see cref="IOperatorInboxService"/> collection carries items from more than one contributor:
    /// the direct-lending accrual worker and the ledger book service both write into it. Admission to
    /// the collection is therefore not authority over every item in it, and appending it wholesale gave
    /// a ViewDirectLending-only caller the ledger-book names, accounting policies, periods, sign-off
    /// roles and tolerances that ride on a period-close item — data the ledger period routes serve only
    /// to ManageDirectLending or AdminMaintenance.
    /// <para>
    /// Kind alone cannot make that separation, because both contributors write
    /// <see cref="OperatorWorkItemKindDto.LedgerPeriodClose"/>. <c>DailyAccrualWorker</c> writes it to
    /// say a loan could not accrue because the period is shut — a direct-lending event, carrying a loan
    /// id and a date and nothing of the book — while <c>PostgresLedgerBookService</c> writes it to
    /// request a sign-off, carrying the book name, accounting basis, policy id and version, required
    /// sign-off role and tolerance profile. Filtering by kind therefore withheld from the
    /// direct-lending desk the one item in the collection that is entirely its own.
    /// </para>
    /// <para>
    /// What separates them is the payload, so that is what is tested: an item scoped to a ledger book,
    /// or carrying any of the period-close governance fields, is the ledger-book item. A future
    /// contributor that adds those fields is caught by the second half even if it never adopts the
    /// scope convention, and one that carries neither is, by construction, not disclosing anything the
    /// narrower ledger-period routes exist to hold back.
    /// </para>
    /// </summary>
    private static bool CanReceiveContributedInboxItem(HttpContext context, OperatorWorkItemDto item)
        => item.Kind != OperatorWorkItemKindDto.LedgerPeriodClose ||
           !CarriesLedgerBookPeriodCloseDetail(item) ||
           EndpointAuthorization.HasAnyPermission(
               context,
               UserPermission.ManageDirectLending,
               UserPermission.AdminMaintenance);

    /// <summary>
    /// Whether a period-close item carries the ledger book's own close detail, as opposed to merely
    /// reporting that a closed period blocked something else.
    /// </summary>
    private static bool CarriesLedgerBookPeriodCloseDetail(OperatorWorkItemDto item)
        => item.Scope?.Contains(LedgerBookScopePrefix, StringComparison.OrdinalIgnoreCase) == true ||
           !string.IsNullOrWhiteSpace(item.RequiredSignoffRole) ||
           !string.IsNullOrWhiteSpace(item.ToleranceProfileId) ||
           !string.IsNullOrWhiteSpace(item.SignoffStatus);

    /// <summary>
    /// The scope prefix <c>PostgresLedgerBookService.BuildPeriodCloseWorkItem</c> stamps on the items it
    /// contributes.
    /// </summary>
    private const string LedgerBookScopePrefix = "ledger-book:";

    private static void PreferCanonicalReconciliationBreakWorkItems(List<OperatorWorkItemDto> workItems)
    {
        var canonicalRunIds = workItems
            .Where(static item =>
                item.Kind == OperatorWorkItemKindDto.ReconciliationBreak &&
                item.WorkItemId.StartsWith("reconciliation-break-", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(item.RunId))
            .Select(static item => item.RunId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (canonicalRunIds.Count == 0)
        {
            return;
        }

        workItems.RemoveAll(item =>
            item.Kind == OperatorWorkItemKindDto.ReconciliationBreak &&
            !item.WorkItemId.StartsWith("reconciliation-break-", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(item.RunId) &&
            canonicalRunIds.Contains(item.RunId));
    }

    private static void RecordOperatorInboxContinuityMetrics(IReadOnlyList<OperatorWorkItemDto> items)
    {
        foreach (var item in items)
        {
            if (item.Tone is not (OperatorWorkItemToneDto.Warning or OperatorWorkItemToneDto.Critical))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.Workspace)
                || string.IsNullOrWhiteSpace(item.TargetRoute)
                || string.IsNullOrWhiteSpace(item.TargetPageTag))
            {
                var failureKind = string.IsNullOrWhiteSpace(item.WorkItemId)
                    ? "missing-navigation"
                    : item.WorkItemId;
                PrometheusMetrics.RecordRunContinuityUnresolvedBlockerLinkage("operator-inbox", failureKind);
            }
        }
    }

    /// <summary>
    /// Saved discovery screens of the caller's tenant and company whose recent runs changed the
    /// shortlist, could not read a previously shortlisted candidate, or failed, and have not been
    /// reviewed. Strategy-view callers may read saved screens, so they receive these. The item
    /// points at the screen; it never proposes an order.
    /// </summary>
    private static async Task AddDiscoveryMonitorWorkItemsAsync(HttpContext context, List<OperatorWorkItemDto> workItems)
    {
        if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
            return;
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!tenant.HasTenantScope || !TenantReadPredicate.IsResolvedTenant(tenant.CompanyId))
            return;

        var scope = ResolveStrategyRunReadScope(context);
        if (string.IsNullOrWhiteSpace(scope.TenantId) || string.IsNullOrWhiteSpace(scope.CompanyId))
            return;

        var screens = await store.ListScreensAsync(scope.TenantId, scope.CompanyId, context.RequestAborted).ConfigureAwait(false);
        foreach (var saved in screens)
        {
            if (BuildDiscoveryMonitorWorkItem(saved) is { } item)
                workItems.Add(item);
        }
    }

    /// <summary>
    /// Paper and live runs of the caller's tenant and company that need a reviewer: a review that
    /// concludes against the run with nothing started since, a review the run no longer matches,
    /// and an ended run nobody reviewed. The same permissions that admit the run-review routes
    /// admit these. An item points at the run's reviews; it promotes, starts and stops nothing.
    /// </summary>
    private static async Task AddRunReviewQueueWorkItemsAsync(
        HttpContext context, Guid? fundAccountId, List<OperatorWorkItemDto> workItems, DateTimeOffset asOf)
    {
        if (context.RequestServices.GetService<StrategyRunReviewQueueService>() is not { } queue)
            return;
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!tenant.HasTenantScope || !TenantReadPredicate.IsResolvedTenant(tenant.CompanyId))
            return;

        try
        {
            var read = await queue
                .GetAsync(ResolveStrategyRunReadScope(context), maxAgeDays: null, StrategyRunReviewQueueService.MaxLimit, context.RequestAborted)
                .ConfigureAwait(false);
            workItems.AddRange(StrategyRunReviewWorkItems.BuildForInbox(read, fundAccountId));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unread queue is reported; it is never shown as an empty one, and one unreadable
            // run does not take the rest of the inbox down with it.
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.OperatorInbox")
                .LogWarning(ex, "Unable to read the run review queue for the operator inbox");
            workItems.Add(StrategyRunReviewWorkItems.BuildUnavailable(asOf));
        }
    }

    internal static OperatorWorkItemDto? BuildDiscoveryMonitorWorkItem(StrategyBuilderDiscoverySavedScreen saved)
    {
        var pending = StrategyBuilderDiscoveryStore.AwaitingReview(saved);
        if (pending.Count == 0)
            return null;

        var newest = pending[0];
        var entered = pending.Where(e => !e.FirstRun).SelectMany(e => e.Entered).Select(c => c.Symbol).Distinct(StringComparer.Ordinal).ToArray();
        var left = pending.SelectMany(e => e.Left).Select(c => c.Symbol).Distinct(StringComparer.Ordinal).ToArray();
        var unresolved = pending.SelectMany(e => e.Unresolved).Select(c => c.Symbol).Distinct(StringComparer.Ordinal).ToArray();
        var failures = pending.Count(e => e.Error is not null);
        var incomplete = pending.Count(e => e.Error is null && !e.Complete);

        var parts = new List<string>();
        if (entered.Length > 0)
            parts.Add($"joined: {string.Join(", ", entered.Take(6))}{(entered.Length > 6 ? $" and {entered.Length - 6} more" : "")}");
        if (left.Length > 0)
            parts.Add($"left: {string.Join(", ", left.Take(6))}{(left.Length > 6 ? $" and {left.Length - 6} more" : "")}");
        if (unresolved.Length > 0)
            parts.Add($"could not be read: {string.Join(", ", unresolved.Take(6))}");
        if (failures > 0)
            parts.Add(failures == 1 ? $"one run failed ({newest.Error ?? pending.First(e => e.Error is not null).Error})" : $"{failures} runs failed");
        if (incomplete > 0)
            parts.Add(incomplete == 1 ? "one run was incomplete" : $"{incomplete} runs were incomplete");

        var membership = entered.Length + left.Length > 0;
        return new OperatorWorkItemDto(
            WorkItemId: BuildOperatorInboxScopedId("discovery-screen", $"{saved.ScreenId}-{newest.RanAt.UtcTicks}"),
            Kind: OperatorWorkItemKindDto.DiscoveryMembershipChange,
            Label: membership ? $"Discovery shortlist changed: {saved.Name}" : $"Discovery screen needs attention: {saved.Name}",
            Detail: $"{pending.Count} unreviewed run{(pending.Count == 1 ? "" : "s")}, latest as of {newest.AsOf:yyyy-MM-dd}; {string.Join("; ", parts)}. "
                + "Review the explanations in Strategy Builder discovery. This is research information, not an instruction to trade.",
            Tone: OperatorWorkItemToneDto.Warning,
            CreatedAt: newest.RanAt,
            AuditReference: saved.ScreenId,
            Workspace: "Strategy",
            TargetRoute: UiApiRoutes.WorkstationStrategyBuilderDiscoverySavedScreens,
            TargetPageTag: "StrategyShell");
    }

    private static async Task AddRunReviewPacketWorkItemsAsync(
        HttpContext context,
        Guid? fundAccountId,
        List<OperatorWorkItemDto> workItems,
        DateTimeOffset asOf)
    {
        var readService = context.RequestServices.GetService<StrategyRunReadService>();
        var reviewPacketService = context.RequestServices.GetService<StrategyRunReviewPacketService>();
        if (readService is null || reviewPacketService is null)
        {
            return;
        }

        try
        {
            var scope = ResolveStrategyRunReadScope(context);
            var authorizedAccount = await ResolveAuthorizedBrokerageAccountAsync(fundAccountId, context).ConfigureAwait(false);
            const int recentRunLimit = 6;
            var runs = fundAccountId.HasValue
                ? await readService.GetRunsAsync(strategyId: null, runType: null, scope: scope, ct: context.RequestAborted).ConfigureAwait(false)
                : await readService.GetRunsAsync(new StrategyRunHistoryQuery(Limit: recentRunLimit), scope, context.RequestAborted).ConfigureAwait(false);

            var reviewRuns = runs
                .Where(run => !fundAccountId.HasValue || run.FundAccountId == fundAccountId)
                .Take(recentRunLimit)
                .Where(ShouldSurfaceRunReviewWorkItems)
                .OrderByDescending(GetRunReviewTimestamp)
                .ToArray();
            var latestReviewRunId = reviewRuns.FirstOrDefault()?.RunId;

            foreach (var run in reviewRuns)
            {
                var runAccount = run.FundAccountId == authorizedAccount ? authorizedAccount : null;
                var packet = await reviewPacketService
                    .GetAsync(run.RunId, scope, runAccount, context.RequestAborted)
                    .ConfigureAwait(false);
                if (packet is null)
                {
                    continue;
                }

                var isLatestReviewRun = string.Equals(run.RunId, latestReviewRunId, StringComparison.OrdinalIgnoreCase);
                var hasStalePromotionAttention = HasStalePromotionAttention(packet);
                workItems.AddRange(packet.WorkItems
                    .Where(item =>
                        item.Tone is OperatorWorkItemToneDto.Warning or OperatorWorkItemToneDto.Critical &&
                        (isLatestReviewRun ||
                         item.Kind != OperatorWorkItemKindDto.PromotionReview ||
                         !hasStalePromotionAttention))
                    .Select(AttachOperatorNavigation));
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            workItems.Add(BuildRunReviewPacketUnavailableWorkItem(asOf));
        }
    }

    private static bool HasStalePromotionAttention(StrategyRunReviewPacketDto packet)
        => packet.Continuity?.ContinuityStatus.HasCashFlow == true &&
           packet.WorkItems.Any(static item =>
            item.Kind == OperatorWorkItemKindDto.ReconciliationBreak &&
            item.WorkItemId.StartsWith("continuity-promotion-target-run-missing-", StringComparison.OrdinalIgnoreCase) &&
            item.Tone is OperatorWorkItemToneDto.Warning or OperatorWorkItemToneDto.Critical);

    private static bool ShouldSurfaceRunReviewWorkItems(StrategyRunSummary run)
        => run.Promotion?.RequiresReview == true ||
           run.Status is StrategyRunStatus.Failed or StrategyRunStatus.Cancelled;

    private static DateTimeOffset GetRunReviewTimestamp(StrategyRunSummary run)
        => run.CompletedAt ?? run.LastUpdatedAt;

    private static OperatorWorkItemDto BuildRunReviewPacketUnavailableWorkItem(DateTimeOffset asOf)
        => new(
            WorkItemId: "run-review-packets-unavailable",
            Kind: OperatorWorkItemKindDto.PromotionReview,
            Label: "Run review packets unavailable",
            Detail: "Trading readiness is still available, but run review-packet work items could not be loaded. Review run-read service health before accepting promotion queue coverage.",
            Tone: OperatorWorkItemToneDto.Warning,
            CreatedAt: asOf,
            Workspace: "Trading",
            TargetRoute: UiApiRoutes.WorkstationOperatorInbox,
            TargetPageTag: "TradingShell");

    private static async Task AddReconciliationBreakWorkItemsAsync(
        HttpContext context,
        Guid? fundAccountId,
        List<OperatorWorkItemDto> workItems,
        DateTimeOffset asOf)
    {
        try
        {
            if (!TryResolveReconciliationBreakQueueScope(context, out var queueScope))
            {
                return;
            }

            var reconciliationBreaks = await GetBreakQueueItemsAsync(
                context.RequestServices,
                queueScope,
                status: null,
                fundAccountId: null,
                ledgerBookId: null,
                ct: context.RequestAborted).ConfigureAwait(false);
            workItems.AddRange(reconciliationBreaks
                .Where(item => !fundAccountId.HasValue || string.IsNullOrWhiteSpace(item.FundAccountId) ||
                    Guid.TryParse(item.FundAccountId, out var owner) && owner == fundAccountId)
                .Where(static item => item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview)
                .Select(MapReconciliationBreakWorkItem));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            workItems.Add(BuildReconciliationBreakQueueUnavailableWorkItem(asOf));
        }
    }

    private static OperatorWorkItemDto BuildReconciliationBreakQueueUnavailableWorkItem(DateTimeOffset asOf)
        => new(
            WorkItemId: "reconciliation-break-queue-unavailable",
            Kind: OperatorWorkItemKindDto.ReconciliationBreak,
            Label: "Reconciliation queue unavailable",
            Detail: "Trading readiness is still available, but reconciliation break work items could not be loaded. Review storage health before accepting accounting queue coverage.",
            Tone: OperatorWorkItemToneDto.Warning,
            CreatedAt: asOf,
            Workspace: "Accounting",
            TargetRoute: UiApiRoutes.ReconciliationBreakQueue,
            TargetPageTag: "AccountingShell");

    private static OperatorWorkItemDto AttachOperatorNavigation(OperatorWorkItemDto item)
    {
        var navigation = ResolveOperatorNavigation(item.Kind, item.FundAccountId);
        return item with
        {
            Workspace = item.Workspace ?? navigation.Workspace,
            TargetRoute = item.TargetRoute ?? navigation.TargetRoute,
            TargetPageTag = item.TargetPageTag ?? navigation.TargetPageTag
        };
    }

    private static OperatorWorkItemDto MapReconciliationBreakWorkItem(ReconciliationBreakQueueItem item)
    {
        var tone = item.Severity switch
        {
            ReconciliationBreakSeverity.Critical => OperatorWorkItemToneDto.Critical,
            ReconciliationBreakSeverity.High or ReconciliationBreakSeverity.Medium => OperatorWorkItemToneDto.Warning,
            _ => OperatorWorkItemToneDto.Info
        };
        var assignment = string.IsNullOrWhiteSpace(item.AssignedTo)
            ? "unassigned"
            : $"assigned to {item.AssignedTo}";
        var status = item.Status == ReconciliationBreakQueueStatus.InReview
            ? "in review"
            : "open";
        var routeDetail = BuildReconciliationRoutingDetail(item);

        return new OperatorWorkItemDto(
            WorkItemId: BuildOperatorInboxScopedId("reconciliation-break", item.BreakId),
            Kind: OperatorWorkItemKindDto.ReconciliationBreak,
            Label: ReconciliationBreakHeadline.Title(item),
            Detail: $"{item.StrategyName}: {item.Reason} The break is {status} and {assignment}. {routeDetail}",
            Tone: tone,
            CreatedAt: item.DetectedAt,
            RunId: item.RunId,
            AuditReference: item.BreakId,
            Workspace: "Accounting",
            TargetRoute: UiApiRoutes.ReconciliationBreakQueue,
            TargetPageTag: "AccountingShell")
        {
            Amount = ReconciliationBreakHeadline.KnownDifference(item)
        };
    }

    private static string BuildReconciliationRoutingDetail(ReconciliationBreakQueueItem item)
    {
        var exceptionRoute = string.IsNullOrWhiteSpace(item.ExceptionRoute)
            ? "operations-triage"
            : item.ExceptionRoute;
        var toleranceProfileId = string.IsNullOrWhiteSpace(item.ToleranceProfileId)
            ? "standard-recon-tolerance"
            : item.ToleranceProfileId;
        var requiredSignoffRole = string.IsNullOrWhiteSpace(item.RequiredSignoffRole)
            ? "Operations reviewer"
            : item.RequiredSignoffRole;
        var signoffStatus = string.IsNullOrWhiteSpace(item.SignoffStatus)
            ? "pending-signoff"
            : item.SignoffStatus;
        var toleranceBand = item.ToleranceBand.HasValue
            ? $" ({item.ToleranceBand.Value.ToString("0.##", CultureInfo.InvariantCulture)} tolerance)"
            : string.Empty;

        return $"Exception route: {exceptionRoute}; tolerance profile {toleranceProfileId}{toleranceBand}; sign-off {signoffStatus} by {requiredSignoffRole}.";
    }

    private static (string Workspace, string TargetRoute, string TargetPageTag) ResolveOperatorNavigation(
        OperatorWorkItemKindDto kind,
        Guid? fundAccountId)
        => kind switch
        {
            OperatorWorkItemKindDto.SecurityMasterCoverage => (
                "Data",
                UiApiRoutes.WorkstationSecurityMasterSearch,
                "DataShell"),
            OperatorWorkItemKindDto.ReconciliationBreak => (
                "Accounting",
                UiApiRoutes.ReconciliationBreakQueue,
                "AccountingShell"),
            OperatorWorkItemKindDto.LedgerPeriodClose => (
                "Accounting",
                UiApiRoutes.ReconciliationBreakQueue,
                "FundReconciliation"),
            OperatorWorkItemKindDto.ReportPackApproval => (
                "Reporting",
                UiApiRoutes.FundReportPacks,
                "ReportingShell"),
            OperatorWorkItemKindDto.BrokerageSync => (
                "Trading",
                fundAccountId.HasValue
                    ? UiApiRoutes.WithParam(UiApiRoutes.FundAccountBrokerageSyncStatus, "accountId", fundAccountId.Value.ToString())
                    : UiApiRoutes.FundAccountBrokerageSyncAccounts,
                "AccountPortfolio"),
            _ => (
                "Trading",
                UiApiRoutes.WorkstationTradingReadiness,
                "TradingShell")
        };

    private static string BuildOperatorInboxSummary(
        IReadOnlyCollection<OperatorWorkItemDto> items,
        int criticalCount,
        int warningCount,
        PortfolioLedgerWorkflowStatusSnapshotDto? statusSnapshot)
    {
        if (items.Count == 0)
        {
            return "No operator work items are open.";
        }

        if (criticalCount > 0)
        {
            return $"{criticalCount} critical and {warningCount} warning work item(s) need review. {statusSnapshot?.Summary}".Trim();
        }

        if (warningCount > 0)
        {
            return $"{warningCount} warning work item(s) need review. {statusSnapshot?.Summary}".Trim();
        }

        return $"{items.Count} informational work item(s) are available. {statusSnapshot?.Summary}".Trim();
    }

    private static string BuildOperatorInboxScopedId(string prefix, string scope)
    {
        var normalizedPrefix = NormalizeOperatorInboxToken(prefix);
        var normalizedScope = NormalizeOperatorInboxToken(scope);
        return string.IsNullOrEmpty(normalizedScope)
            ? normalizedPrefix
            : $"{normalizedPrefix}-{normalizedScope}";
    }
}
