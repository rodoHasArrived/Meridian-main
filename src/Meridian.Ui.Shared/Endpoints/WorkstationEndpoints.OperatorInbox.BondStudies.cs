using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// Scheduled bond-study rechecks awaiting review in the caller's tenant and company. The same
    /// permissions that admit the study routes admit these.
    /// </summary>
    private static async Task AddBondStudyMonitorWorkItemsAsync(HttpContext context, List<OperatorWorkItemDto> workItems, DateTimeOffset asOf)
    {
        if (context.RequestServices.GetService<IBondOpportunityMonitorStore>() is not { } store)
            return;
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!scope.HasTenantScope || !TenantReadPredicate.IsResolvedTenant(scope.CompanyId))
            return;

        var schedules = await store.ListAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false);
        workItems.AddRange(schedules.States.Select(state => BuildBondStudyWorkItem(state.Monitor)).OfType<OperatorWorkItemDto>());
        if (schedules.Unreadable > 0)
            workItems.Add(BondStudyItem("unreadable", "Bond study schedules could not be read",
                $"{schedules.Unreadable} scheduled bond stud{(schedules.Unreadable == 1 ? "y" : "ies")} failed verification and will not be rechecked until repaired.", asOf, null));
    }

    internal static OperatorWorkItemDto? BuildBondStudyWorkItem(BondOpportunityMonitor monitor)
    {
        var pending = monitor.AwaitingReview;
        if (pending.Count == 0)
            return null;
        var newest = pending[0];
        var parts = new List<string>();
        Add("now qualify", pending.SelectMany(run => run.Joined));
        Add("no longer qualify", pending.SelectMany(run => run.Left));
        Add("can no longer be judged", pending.SelectMany(run => run.Unresolved));
        if (pending.FirstOrDefault(run => run.Error is not null) is { } failed)
            parts.Add($"a recheck failed ({failed.Error!.TrimEnd('.')})");
        return BondStudyItem($"{monitor.StudyId:N}-{newest.RanAtUtc.UtcTicks}",
            pending.Any(run => run.Joined.Count + run.Left.Count > 0) ? $"Bond study changed: {monitor.StudyName}" : $"Bond study needs attention: {monitor.StudyName}",
            $"{pending.Count} unreviewed recheck{(pending.Count == 1 ? "" : "s")}, latest as of {newest.AsOf:yyyy-MM-dd}; {string.Join("; ", parts)}. "
                + "This is research information, not an instruction to trade.", newest.RanAtUtc, monitor.StudyId.ToString("D"));

        void Add(string outcome, IEnumerable<BondOpportunityChange> changes)
        {
            // Two bonds can share a name, so they are counted by id and only then named.
            var bonds = changes.DistinctBy(change => change.SecurityId).Select(change => change.DisplayName).ToArray();
            if (bonds.Length > 0)
                parts.Add($"{outcome}: {string.Join(", ", bonds.Take(5))}{(bonds.Length > 5 ? $" and {bonds.Length - 5} more" : "")}");
        }
    }

    private static OperatorWorkItemDto BondStudyItem(string id, string label, string detail, DateTimeOffset createdAt, string? studyId) => new(
        WorkItemId: BuildOperatorInboxScopedId("bond-study", id),
        Kind: OperatorWorkItemKindDto.DiscoveryMembershipChange,
        Label: label,
        Detail: detail,
        Tone: OperatorWorkItemToneDto.Warning,
        CreatedAt: createdAt,
        AuditReference: studyId,
        Workspace: "Accounting",
        TargetRoute: UiApiRoutes.ReferenceDataBondOpportunityStudies,
        TargetPageTag: "BondOpportunities");
}
