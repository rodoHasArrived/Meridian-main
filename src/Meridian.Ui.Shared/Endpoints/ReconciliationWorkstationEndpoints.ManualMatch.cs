using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private static void MapStatementManualMatchEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunManualMatch),
                (string runId, HttpContext context,
                    [FromServices] IReconciliationApiService? reconciliation,
                    [FromServices] IStatementRunWorkflowService? runs,
                    [FromServices] IReconciliationBreakQueueRepository? queue) =>
                    StatementManualMatchAsync(runId, null, context, jsonOptions,
                        reconciliation, runs, queue, casework: null, intake: null))
            .WithName("GetStatementManualMatch")
            .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster,
                UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
            .Produces<StatementManualMatchWorkspaceDto>(200)
            .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunManualMatch),
                (string runId, StatementManualMatchRequestDto request, HttpContext context,
                    [FromServices] IReconciliationApiService? reconciliation,
                    [FromServices] IStatementRunWorkflowService? runs,
                    [FromServices] IReconciliationBreakQueueRepository? queue,
                    [FromServices] IStatementReconciliationCaseworkHandoffService? casework,
                    [FromServices] IStatementReconciliationIntakeAuthority? intake) =>
                    StatementManualMatchAsync(runId, request, context, jsonOptions,
                        reconciliation, runs, queue, casework, intake))
            .WithName("RecordStatementManualMatch")
            .RequireAnyPermission(UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
            .Produces<StatementManualMatchWorkspaceDto>(200)
            .ProducesProblem(400).Produces(403).Produces(404).ProducesProblem(409)
            .RequireWorkstationTenantCompanyScope();
    }

    private static async Task<IResult> StatementManualMatchAsync(string runId, StatementManualMatchRequestDto? request,
        HttpContext context, JsonSerializerOptions jsonOptions,
        IReconciliationApiService? reconciliation,
        IStatementRunWorkflowService? runs,
        IReconciliationBreakQueueRepository? queue,
        IStatementReconciliationCaseworkHandoffService? casework,
        IStatementReconciliationIntakeAuthority? intake)
    {
        if (!TryResolveReconciliationBreakQueueScope(context, out var scope) || !CanViewReconciliationBreakQueue(context))
            return EndpointHelpers.Forbidden();
        var human = EndpointAuthorization.DeriveActionOriginFromPrincipal(context) == OperationsActionOriginDto.HumanOperator;
        var canMatch = CanMutateReconciliationBreakQueue(context) && human;
        if (request is not null && !canMatch)
            return EndpointHelpers.Forbidden();
        if (!TryResolveCurrentUser(context, out var actor))
            return Results.Unauthorized();

        var ct = context.RequestAborted;
        if (reconciliation is null || runs is null || queue is null)
            return Results.Problem("The governed statement queue is unavailable.", statusCode: 503);
        var authority = await reconciliation.GetStatementRunAuthorizationAsync(runId, scope, ct).ConfigureAwait(false);
        if (authority is null)
            return Results.NotFound();
        var run = await runs.GetAsync(authority.RunId, ct).ConfigureAwait(false);
        if (run?.Import.AccountingScope is not { } accounting || run.Import.ImportId != authority.RunId
            || !Guid.TryParse(run.Import.FundAccountId, out var account) || account != authority.FundAccountId
            || accounting.LedgerBookId != authority.LedgerBookId || accounting.AccountingPeriodId != authority.AccountingPeriodId
            || accounting.AsOfDate != authority.AsOfDate || run.Import.StatementPeriodStart != authority.PeriodStart
            || run.Import.StatementPeriodEnd != authority.PeriodEnd
            || !string.Equals(accounting.FundProfileId, authority.FundProfileId, StringComparison.OrdinalIgnoreCase))
            return Results.NotFound();
        if (run.MatchArtifactSha256 is null || run.CaseMatchEvidence is null)
            return Results.Problem("This run has no verified transaction allocations. Open casework to review its evidence.", statusCode: 409);

        async Task<StatementManualMatchWorkspaceDto> ReadWorkspaceAsync()
        {
            var rows = await queue.GetAllAsync(scope, ct: ct).ConfigureAwait(false);
            var workspace = StatementManualMatching.Project(run, rows, canMatch);
            var pending = rows.Where(row => row.ManualMatchGroup is { } group
                    && StatementManualMatching.BelongsToRun(row, run)
                    && StatementCaseworkHandoffObligation.HasPending(row, $"{group.MatchGroupId}:{row.BreakId}"))
                .Select(row => row.ManualMatchGroup!).DistinctBy(group => group.MatchGroupId).ToArray();
            return workspace with
            {
                PendingGroupIds = pending.Select(group => group.MatchGroupId).ToArray(),
                RetryableGroupIds = pending.Where(group => canMatch && group.Actor == actor)
                    .Select(group => group.MatchGroupId).ToArray()
            };
        }

        var workspace = await ReadWorkspaceAsync().ConfigureAwait(false);
        if (request is null)
            return Results.Json(workspace, jsonOptions);
        if (casework is null || intake is null)
            return Results.Problem("The governed statement handoff is unavailable.", statusCode: 503);

        StatementManualMatchGroupDto match;
        try
        {
            match = StatementManualMatching.Prepare(workspace, request, actor, DateTimeOffset.UtcNow);
            var current = await intake.ResolveAccountingScopeAsync(new(scope.TenantId, scope.CompanyId, run.Import.FundAccountId,
                run.Import.ExternalAccountId, run.Import.SourceInstitution, authority.PeriodStart, authority.PeriodEnd, accounting), ct)
                .ConfigureAwait(false);
            if (current != accounting)
                return Results.Problem("The authorized accounting scope has changed. Refresh the run.", statusCode: 409);
        }
        catch (ArgumentException error)
        {
            return Results.Problem(error.Message, statusCode: 400);
        }
        catch (InvalidOperationException error)
        {
            return Results.Problem(error.Message, statusCode: 409);
        }
        var command = StatementManualMatching.BuildCommand(match);
        if (await FindAdjustmentResolutionBlockerAsync(context, scope, command.BreakIds, ct).ConfigureAwait(false) is { } blocker)
            return Results.Problem(blocker, statusCode: 409);

        try
        {
            var preview = command with
            {
                DryRun = true,
                CommandId = command.PreviewBulkActionId!,
                IdempotencyKey = command.PreviewBulkActionId!,
                PreviewBulkActionId = null
            };
            var checkedCases = await casework.ApplyBulkAsync(scope, preview, ct).ConfigureAwait(false);
            if (checkedCases.SucceededCount != command.BreakIds.Count)
                return MatchFailure(checkedCases);
            var saved = await casework.ApplyBulkAsync(scope, command, ct).ConfigureAwait(false);
            if (saved.SucceededCount != command.BreakIds.Count)
                return MatchFailure(saved);
        }
        catch (StatementReconciliationCaseworkHandoffException)
        {
            return Results.Problem("The match needs a statement evidence handoff. Retry this exact selection and rationale.", statusCode: 503);
        }

        var updated = await ReadWorkspaceAsync().ConfigureAwait(false);
        if (updated.PendingGroupIds.Contains(match.MatchGroupId) || !updated.Groups.Any(group => group.MatchGroupId == match.MatchGroupId))
            return Results.Problem("The match handoff is unverified. Refresh cases before continuing.", statusCode: 503);
        return Results.Json(updated, jsonOptions);

        static IResult MatchFailure(ReconciliationBulkCaseworkResult result) =>
            Results.Problem(result.Results.FirstOrDefault(item => item.Error is not null)?.Error
                ?? "Match refused. Refresh the cases and review the selection.", statusCode: 409);
    }
}
