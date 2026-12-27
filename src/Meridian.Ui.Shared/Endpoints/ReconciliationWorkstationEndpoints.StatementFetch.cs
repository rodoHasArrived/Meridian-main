using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    // IB Flex XML exports routinely exceed the 5 MB data-upload cap; statements get their own limit,
    // shared with the CLI import/validate commands so the two paths cannot drift.
    private static void MapStatementFetchEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementFetchPreview), async (
            StatementFetchPreviewRequest request,
            HttpContext context,
            [FromServices] StatementImportService? importService) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (importService is null)
            {
                return StatementConnectorsNotRegistered();
            }

            if (string.IsNullOrWhiteSpace(request.ConnectorId)
                || string.IsNullOrWhiteSpace(request.ExternalAccountId)
                || string.IsNullOrWhiteSpace(request.FundAccountId)
                || string.IsNullOrWhiteSpace(request.SourceInstitution))
            {
                return MissingDataUploadPayload(
                    "statementScope",
                    "Fetch preview requires a connector id, fund account id, source institution, and external account id.");
            }

            var sourceKind = string.IsNullOrWhiteSpace(request.SourceKind)
                ? "broker"
                : request.SourceKind.Trim().ToLowerInvariant();
            if (sourceKind is not ("broker" or "custodian"))
            {
                return MissingDataUploadPayload(
                    "sourceKind",
                    "Statement source kind must be broker or custodian.");
            }

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId)
                || string.IsNullOrWhiteSpace(tenant.CompanyId))
            {
                return EndpointHelpers.Forbidden();
            }

            var scope = new StatementReconciliationReportScope(
                sourceKind,
                request.SourceInstitution,
                request.FundAccountId,
                request.ExternalAccountId,
                default,
                default,
                ToleranceProfileId: null,
                AccountingScope: null);
            var ownershipProblem = await RequireStatementReconciliationReportAccountOwnershipAsync(
                    scope,
                    tenant,
                    context)
                .ConfigureAwait(false);
            if (ownershipProblem is not null)
            {
                return ownershipProblem;
            }

            try
            {
                var document = await importService.FetchDocumentAsync(
                        new StatementFetchRequest(
                            request.ConnectorId,
                            request.ExternalAccountId,
                            request.Since,
                            request.MappingProfileId,
                            ParseFetchDatasets(request.Datasets)),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                var preview = await importService.PreviewAsync(document, request.ConnectorId, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(preview, jsonOptions);
            }
            catch (NotSupportedException ex)
            {
                return MissingDataUploadPayload("connectorId", ex.Message);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                return Results.Problem(
                    title: "Statement fetch account scope mismatch",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status409Conflict);
            }
        })
        .WithName("PreviewStatementFetch").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementImportPreviewDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .Produces(409)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementFetchSchedules), async (
            HttpContext context,
            [FromServices] IStatementFetchScheduleStore? scheduleStore) =>
        {
            if (scheduleStore is null)
            {
                return StatementConnectorsNotRegistered();
            }

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId)
                || string.IsNullOrWhiteSpace(tenant.CompanyId))
            {
                return EndpointHelpers.Forbidden();
            }

            var schedules = (await scheduleStore.ListAsync(context.RequestAborted).ConfigureAwait(false))
                .Where(schedule => IsStatementFetchScheduleOwnedBy(schedule, tenant))
                .ToArray();
            var checkpoints = context.RequestServices.GetService<StatementFetchCheckpointService>();
            var result = new List<StatementFetchScheduleDto>();
            foreach (var schedule in schedules)
            {
                var dto = ToScheduleDto(schedule);
                if (checkpoints != null && await checkpoints.ProgressAsync(schedule, context.RequestAborted)
                        .ConfigureAwait(false) is { } progress)
                    dto = dto with
                    {
                        Progress = new(progress.Version, progress.Status, progress.Attempt, progress.AttemptedAt,
                            progress.RetrievedAt, progress.ImportedAt, progress.Pages, progress.Records,
                            progress.RunId, progress.HasRetainedDocument)
                    };
                result.Add(dto);
            }
            return Results.Json(result, jsonOptions);
        })
        .WithName("ListStatementFetchSchedules").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<StatementFetchScheduleDto>>(200);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementFetchSchedules), async (
            StatementFetchScheduleUpsertRequestDto request,
            HttpContext context,
            [FromServices] IStatementFetchScheduleStore? scheduleStore,
            [FromServices] IStatementReconciliationIntakeAuthority? intakeAuthority) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (scheduleStore is null || intakeAuthority is null)
            {
                return StatementReconciliationReportNotRegistered();
            }

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId)
                || string.IsNullOrWhiteSpace(tenant.CompanyId))
            {
                return EndpointHelpers.Forbidden();
            }

            if (!request.PeriodStart.HasValue
                || !request.PeriodEnd.HasValue
                || request.PeriodEnd.Value < request.PeriodStart.Value)
            {
                return MissingDataUploadPayload(
                    "period",
                    "Statement fetch schedule requires an exact ledger period start and end.");
            }

            // A schedule naming an unknown tolerance profile would fail on every run; refuse it when saved.
            if (await DescribeUnknownToleranceProfileAsync(context, request.ToleranceProfileId).ConfigureAwait(false) is { } toleranceProblem)
            {
                return MissingDataUploadPayload("toleranceProfileId", toleranceProblem);
            }

            var sourceKind = string.IsNullOrWhiteSpace(request.SourceKind)
                ? "broker"
                : request.SourceKind.Trim();
            var endpointScope = new StatementReconciliationReportScope(
                sourceKind,
                request.SourceInstitution,
                request.FundAccountId,
                request.ExternalAccountId,
                request.PeriodStart.Value,
                request.PeriodEnd.Value,
                request.ToleranceProfileId,
                AccountingScope: null);
            var ownershipProblem = await RequireStatementReconciliationReportAccountOwnershipAsync(
                    endpointScope,
                    tenant,
                    context)
                .ConfigureAwait(false);
            if (ownershipProblem is not null)
            {
                return ownershipProblem;
            }

            if (!string.IsNullOrWhiteSpace(request.ScheduleId))
            {
                var existing = (await scheduleStore.ListAsync(context.RequestAborted).ConfigureAwait(false))
                    .FirstOrDefault(candidate => string.Equals(
                        candidate.ScheduleId,
                        request.ScheduleId.Trim(),
                        StringComparison.OrdinalIgnoreCase));
                if (existing is not null
                    && !IsStatementFetchScheduleOwnedBy(existing, tenant)
                    && !IsMatchingLegacyStatementFetchSchedule(existing, request))
                {
                    return Results.NotFound();
                }
            }

            try
            {
                var accountingScope = await intakeAuthority.ResolveAccountingScopeAsync(
                        new StatementReconciliationIntakeScopeRequest(
                            tenant.TenantId,
                            tenant.CompanyId,
                            request.FundAccountId,
                            request.ExternalAccountId,
                            request.SourceInstitution,
                            request.PeriodStart.Value,
                            request.PeriodEnd.Value),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                var saved = await scheduleStore.UpsertAsync(
                        new StatementFetchSchedule(
                            request.ScheduleId ?? string.Empty,
                            request.ConnectorId,
                            request.ExternalAccountId,
                            request.FundAccountId,
                            request.SourceInstitution,
                            request.MappingProfileId,
                            string.IsNullOrWhiteSpace(request.ToleranceProfileId)
                                ? "statement-default"
                                : request.ToleranceProfileId,
                            request.CadenceHours,
                            request.Enabled,
                            SourceKind: sourceKind,
                            TenantId: tenant.TenantId,
                            CompanyId: tenant.CompanyId,
                            PeriodStart: request.PeriodStart,
                            PeriodEnd: request.PeriodEnd,
                            AccountingScope: accountingScope,
                            RollForward: request.RollForward),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(ToScheduleDto(saved), jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return MissingDataUploadPayload("schedule", ex.Message);
            }
            catch (StatementReconciliationIntakeAuthorityException ex)
            {
                return Results.Problem(
                    title: "Statement accounting authority is unavailable",
                    detail: ex.Message,
                    statusCode: string.Equals(
                        ex.Code,
                        "STATEMENT_INTAKE_AUTHORITY_UNAVAILABLE",
                        StringComparison.Ordinal)
                        ? StatusCodes.Status503ServiceUnavailable
                        : StatusCodes.Status409Conflict);
            }
        })
        .WithName("UpsertStatementFetchSchedule").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementFetchScheduleDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .Produces(409)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.ReconciliationStatementFetchScheduleById), async (
            string scheduleId,
            HttpContext context,
            [FromServices] IStatementFetchScheduleStore? scheduleStore) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (scheduleStore is null)
            {
                return StatementConnectorsNotRegistered();
            }

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId)
                || string.IsNullOrWhiteSpace(tenant.CompanyId))
            {
                return EndpointHelpers.Forbidden();
            }

            var schedule = (await scheduleStore.ListAsync(context.RequestAborted).ConfigureAwait(false))
                .FirstOrDefault(candidate =>
                    string.Equals(candidate.ScheduleId, scheduleId?.Trim(), StringComparison.OrdinalIgnoreCase)
                    && IsStatementFetchScheduleOwnedBy(candidate, tenant));
            if (schedule is null)
            {
                return Results.NotFound();
            }

            var deleted = await scheduleStore.DeleteAsync(schedule.ScheduleId, context.RequestAborted).ConfigureAwait(false);
            return deleted ? Results.NoContent() : Results.NotFound();
        })
        .WithName("DeleteStatementFetchSchedule").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces(204)
        .Produces(403)
        .Produces(404)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementFetchScheduleRun), async (
            string scheduleId,
            HttpContext context,
            [FromServices] StatementFetchScheduleRunner? runner,
            [FromServices] IStatementFetchScheduleStore? scheduleStore) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (runner is null || scheduleStore is null)
            {
                return StatementConnectorsNotRegistered();
            }

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId)
                || string.IsNullOrWhiteSpace(tenant.CompanyId))
            {
                return EndpointHelpers.Forbidden();
            }

            var nowUtc = DateTimeOffset.UtcNow;
            var schedule = (await scheduleStore.ListAsync(context.RequestAborted).ConfigureAwait(false))
                .FirstOrDefault(candidate =>
                    string.Equals(candidate.ScheduleId, scheduleId?.Trim(), StringComparison.OrdinalIgnoreCase)
                    && IsStatementFetchScheduleOwnedBy(candidate, tenant));
            if (schedule is null)
            {
                return Results.NotFound();
            }

            var result = await runner.RunScheduleAsync(schedule, nowUtc, context.RequestAborted).ConfigureAwait(false);
            if (result is null)
            {
                var failed = (await scheduleStore.ListAsync(context.RequestAborted).ConfigureAwait(false))
                    .FirstOrDefault(candidate =>
                        string.Equals(candidate.ScheduleId, schedule.ScheduleId, StringComparison.OrdinalIgnoreCase));
                return Results.Problem(
                    title: "Statement fetch ingestion failed",
                    detail: failed?.LastRunStatus
                            ?? "The scheduled statement was not accepted by the reconciliation report authority.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(result, jsonOptions);
        })
        .WithName("RunStatementFetchSchedule").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementImportCommitResultDto>(200)
        .Produces(403)
        .Produces(404)
        .Produces(409)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }
}

// Retain the existing nested CLR request type for OpenAPI and client metadata.
public static partial class WorkstationEndpoints
{
    internal sealed record StatementFetchPreviewRequest(
        string ConnectorId,
        string ExternalAccountId,
        string FundAccountId,
        string SourceInstitution,
        string? SourceKind = "broker",
        DateTimeOffset? Since = null,
        string? MappingProfileId = null,
        string? Datasets = null);
}
