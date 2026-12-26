using Meridian.Identity.Auth;
using Meridian.Reporting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundStructureEndpoints
{
    private static void MapFinancialMovementEndpoints(WebApplication app)
    {
        var json = ReportingIncomeComparisonJsonContext.Default;
        var group = app.MapGroup("/api/fund-structure/reporting/movements")
            .WithTags("Reporting Comparisons").RequireWorkstationTenantScope();
        group.MapGet("/candidates", (Func<HttpContext, Task<IResult>>)(context =>
            IncomeComparisonResult(context, json.IncomeComparisonRuns, (service, access, ct) =>
                service.ListMovementCandidatesAsync(access, ct))))
            .WithName("ListFinancialMovementCandidates")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapGet("/journal-candidates", (Guid ledgerBookId, Guid periodId, Guid journalEntryId, HttpContext context) =>
            IncomeComparisonResult(context, FinancialJournalCandidatesJsonContext.Default.FinancialJournalCandidatesDto,
                async (service, access, ct) => new FinancialJournalCandidatesDto(
                    await service.ListJournalCandidatesAsync(ledgerBookId, periodId, journalEntryId, access, ct).ConfigureAwait(false),
                    HasReportingWorkflowPermission(context) || HasReportingApprovalPermission(context),
                    HasReportingWorkflowPermission(context))))
            .WithName("ListFinancialJournalCandidates")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapGet("/measures", (string baselineRunId, string currentRunId, HttpContext context) =>
            IncomeComparisonResult(context, json.MovementMeasures, (service, access, _) =>
                Task.FromResult(service.ListMovementMeasures(baselineRunId, currentRunId, access))))
            .WithName("ListFinancialMovementMeasures")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapPost("/", (FinancialMovementRequestDto request, HttpContext context) =>
            IncomeComparisonResult(context, json.FinancialMovementComparisonDto, (service, access, ct) =>
                service.CreateMovementAsync(request, access, ct), StatusCodes.Status201Created))
            .WithName("CreateFinancialMovementComparison")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapGet("/{comparisonId}", (string comparisonId, HttpContext context) =>
            IncomeComparisonResult(context, json.FinancialMovementComparisonDto, (service, access, ct) =>
                service.GetMovementAsync(comparisonId, access, ct)))
            .WithName("GetFinancialMovementComparison")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapGet("/{comparisonId}/contributions/{contributionId}", (string comparisonId, string contributionId, HttpContext context) =>
            IncomeComparisonResult(context, json.FinancialMovementSupportDto, (service, access, ct) =>
                service.GetMovementSupportAsync(comparisonId, contributionId, access, ct)))
            .WithName("GetFinancialMovementContributionSupport")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
    }
}
