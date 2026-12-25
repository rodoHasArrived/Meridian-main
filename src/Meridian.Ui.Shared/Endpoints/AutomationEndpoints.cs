using System.Text.Json;
using Meridian.Application.Automation;
using Meridian.Application.Scheduling;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.Storage.Maintenance;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rows = System.Collections.Generic.IReadOnlyList<Meridian.Contracts.Workstation.AutomationScheduleDto>;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The read-only automation board. Each source keeps the permission and tenant filter of the page
/// that owns it, so the board never shows a caller more than that page would.
/// </summary>
public static partial class AutomationEndpoints
{
    private const string MinuteRule = "Missed when it was due more than 15 minutes ago and no finished run is recorded since.";
    private const string HourlyRule = "Missed when it was due more than 3 hours ago and no finished run is recorded since.";
    private const string BackfillRule = "Missed when it was due more than 6 hours ago and no finished run is recorded since.";

    private static readonly UserPermission[] BackfillReaders = [UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill];
    private static readonly UserPermission[] ReportReaders =
        [UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance];
    private static readonly UserPermission[] StatementReaders =
        [UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance];
    private static readonly UserPermission[] LedgerReaders = [UserPermission.AdminMaintenance, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports];
    // These two lists also accept the older fund-accounting grant; the recurring journal list does not.
    private static readonly UserPermission[] JournalAutomationReaders = [.. LedgerReaders, UserPermission.ManageDirectLending];
    private static readonly UserPermission[] BondReaders = [UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster];
    private static readonly UserPermission[] StrategyReaders = [UserPermission.ViewStrategies, UserPermission.ManageStrategies];

    private static readonly UserPermission[] AnyReader = [.. new[]
    {
        BackfillReaders, ReportReaders, StatementReaders, JournalAutomationReaders, BondReaders, StrategyReaders,
        [UserPermission.ViewDiagnostics, UserPermission.ViewTrades]
    }.SelectMany(permissions => permissions).Distinct()];

    public static void MapAutomationEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.DiagnosticsAutomation, async (HttpContext context, ILoggerFactory loggers, CancellationToken ct) =>
        {
            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var board = await AutomationBoard.BuildAsync(Sources(context, now), now, loggers.CreateLogger(nameof(AutomationEndpoints)), ct).ConfigureAwait(false);
            return Results.Json(board, jsonOptions);
        })
        .WithName("GetAutomationBoard").WithTags("Diagnostics")
        .WithDescription("Lists the schedules the caller may see, their last results and next runs. Names every source that could not be read. Starts nothing.")
        .RequireAnyPermission(AnyReader)
        .RequireWorkstationTenantCompanyScope()
        .Produces<AutomationBoardDto>(200);
    }

    internal static IReadOnlyList<AutomationSource> Sources(HttpContext context, DateTimeOffset now)
    {
        var services = context.RequestServices;
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var (tenant, company) = (scope.TenantId!, scope.CompanyId!);
        var reportAccess = FundStructureEndpoints.BuildReportAccessQueryContext(context);

        AutomationSource Source<T>(string id, string name, string rule, UserPermission[] readers, Func<T, CancellationToken, Task<Rows>> read)
            where T : class
        {
            var permitted = EndpointAuthorization.HasAnyPermission(context, readers);
            // A caller without permission never causes the owning service to be built or read.
            var registered = services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(T));
            return new(id, name, rule, permitted, permitted && registered ? ct => read(services.GetRequiredService<T>(), ct) : null);
        }

        return
        [
            Source<BackfillScheduleManager>("backfills", "Historical data backfills", BackfillRule, BackfillReaders, (manager, _) =>
                Task.FromResult<Rows>([.. manager.GetAllSchedules().Select(schedule => AutomationScheduleRows.From(schedule,
                    services.GetRequiredService<BackfillExecutionHistory>().GetExecutionsForSchedule(schedule.ScheduleId), now))])),
            Source<ReportingScheduleService>("reports", "Scheduled reports", MinuteRule, ReportReaders, (reports, _) =>
                Task.FromResult<Rows>([.. reports.ListSchedules(reportAccess, 500)
                    .Select(schedule => From(schedule, now))])),
            Source<IStatementFetchScheduleStore>("statements", "Statement collection", MinuteRule, StatementReaders, async (store, ct) =>
                [.. (await store.ListAsync(ct).ConfigureAwait(false)).Where(schedule => Owned(schedule.TenantId, schedule.CompanyId))
                    .Select(schedule => AutomationScheduleRows.From(schedule, now))]),
            Source<ArchiveMaintenanceScheduleManager>("maintenance", "Archive maintenance", MinuteRule, [UserPermission.AdminMaintenance], (manager, _) =>
                Task.FromResult<Rows>([.. manager.GetAllSchedules().Select(schedule => AutomationScheduleRows.From(schedule,
                    manager.ExecutionHistory.GetExecutionsForSchedule(schedule.ScheduleId), now))])),
            Source<IRecurringJournalStore>("recurring-journals", "Accruals, fees, depreciation and other recurring journals", MinuteRule, LedgerReaders, async (store, ct) =>
            {
                await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
                return AutomationScheduleRows.From(session, tenant, company, now);
            }),
            Source<IAutomatedJournalScheduleStore>("monthly-journals", "Monthly fee and dividend journals", MinuteRule, JournalAutomationReaders, async (store, ct) =>
                [.. (await store.ListAsync(ct).ConfigureAwait(false)).Where(item => Owned(item.TenantId, item.CompanyId)).Select(item => From(item, now))]),
            Source<IDailyValuationPortfolioSource>("valuations", "Daily valuations", MinuteRule, JournalAutomationReaders, async (store, ct) =>
                [.. (await store.ListAsync(ct).ConfigureAwait(false)).Where(item => Owned(item.TenantId, item.CompanyId)).Select(item => From(item, now))]),
            Source<IBondOpportunityMonitorStore>("bond-studies", "Bond study rechecks", HourlyRule, BondReaders, async (store, ct) =>
            {
                var monitors = await store.ListAsync(tenant, company, ct).ConfigureAwait(false);
                var studies = services.GetRequiredService<IBondOpportunityStudyStore>();
                var rows = new List<AutomationScheduleDto>();
                foreach (var monitor in monitors.States)
                    rows.Add(AutomationScheduleRows.From(monitor,
                        await studies.GetAsync(tenant, company, monitor.Monitor.StudyId, ct).ConfigureAwait(false), now));
                if (monitors.Unreadable > 0)
                    rows.Add(new("unreadable-bond-studies", $"Bond studies that could not be read: {monitors.Unreadable}", AutomationKindDto.BondRecheck,
                        AutomationStateDto.Unknown, null, "Not known", null, "Their stored schedules failed verification and are not being rechecked."));
                return rows;
            }),
            Source<StrategyBuilderDiscoveryStore>("discovery", "Strategy discovery screens", HourlyRule, StrategyReaders, async (store, ct) =>
                [.. (await store.ListScreensAsync(tenant, company, ct).ConfigureAwait(false)).Where(saved => saved.Monitor is not null).Select(saved => From(saved, now))]),
            Source<ProviderLedgerDailyReconciliationOptions>("provider-ledger", "Daily broker-to-ledger comparison", ProviderLedgerRule, [UserPermission.ViewTrades], async (options, ct) =>
            {
                var rows = new List<AutomationScheduleDto>();
                var reconciliation = services.GetRequiredService<ProviderLedgerReconciliationService>();
                foreach (var target in options.Targets.Where(target => Owned(target.TenantId, target.CompanyId)))
                {
                    if (!await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(target.AccountId, context).ConfigureAwait(false))
                        continue;
                    var latest = await reconciliation.GetLatestAsync(target.AccountId, new ReconciliationBreakQueueScope(tenant, company), ct).ConfigureAwait(false);
                    rows.Add(From(target, options, latest, now));
                }
                return rows;
            })
        ];

        bool Owned(string? rowTenant, string? rowCompany) =>
            TenantReadPredicate.IsResolvedTenant(rowTenant) && TenantReadPredicate.IsResolvedTenant(rowCompany) &&
            string.Equals(rowTenant!.Trim(), tenant.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(rowCompany!.Trim(), company.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
