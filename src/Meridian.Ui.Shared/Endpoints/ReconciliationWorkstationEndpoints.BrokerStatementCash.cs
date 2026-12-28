using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Meridian.FinancialOperations.Reconciliation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private static void MapBrokerStatementCashEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        var route = WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunBrokerCash);
        group.MapGet(route, (string runId, string? reviewId, HttpContext context) =>
            BrokerStatementCashAsync(context, jsonOptions, runId, reviewId))
            .WithName("GetBrokerStatementCash")
            .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
            .Produces<BrokerStatementCashQueueDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();

        group.MapPost(route, (string runId, HttpContext context) =>
            BrokerStatementCashAsync(context, jsonOptions, runId, null, compare: true))
            .WithName("CompareBrokerStatementCash")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<BrokerStatementCashQueueDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunBrokerCashInvestigate),
            (string runId, BrokerStatementCashInvestigationDto request, HttpContext context) =>
                BrokerStatementCashAsync(context, jsonOptions, runId, null, investigation: request))
            .WithName("InvestigateBrokerStatementCash")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<BrokerStatementCashQueueDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();

        // Opening a case is an operator's request for one named finding. The body carries keys only; the
        // case is built from the retained review, and no journal is created here.
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunBrokerCashCases),
            (string runId, BrokerStatementCashCaseRequestDto request, HttpContext context) =>
                BrokerStatementCashAsync(context, jsonOptions, runId, request.ReviewId, openCase: request))
            .WithName("CreateBrokerStatementCashCase")
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<BrokerStatementCashQueueDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();
    }

    private static async Task<IResult> BrokerStatementCashAsync(HttpContext context, JsonSerializerOptions jsonOptions,
        string runId, string? reviewId, bool compare = false, BrokerStatementCashInvestigationDto? investigation = null,
        BrokerStatementCashCaseRequestDto? openCase = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!CanViewReconciliationBreakQueue(context) || !TryResolveReconciliationBreakQueueScope(context, out var access))
            return EndpointHelpers.Forbidden();
        var ct = context.RequestAborted;
        var reconciliation = context.RequestServices.GetService<IReconciliationApiService>();
        var service = context.RequestServices.GetService<BrokerStatementCashService>();
        if (reconciliation is null || service is null)
            return Results.Problem("Broker cash reconciliation is unavailable.", statusCode: 501);

        try
        {
            var run = await reconciliation.GetStatementRunAuthorizationAsync(runId, access, ct).ConfigureAwait(false);
            if (run is null || run.RunId != runId)
                return Results.NotFound();
            if (!await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(run.FundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var canInvestigate = EndpointAuthorization.TryResolveActor(context, out var actor)
                && !EndpointAuthorization.IsNonSessionPrincipal(context) &&
                (HasPermission(context, UserPermission.AdminMaintenance) ||
                    (HasPermission(context, UserPermission.ManageDirectLending)
                    && context.RequestServices.GetService<IScopedAuthorizationService>() is not null
                    && await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ManageDirectLending,
                        AccessScopeKindDto.Account, run.FundAccountId, ct).ConfigureAwait(false)));
            var scope = new BrokerCashScope(access.TenantId, access.CompanyId, run);
            var cases = context.RequestServices.GetService<IReconciliationBreakQueueRepository>();
            var canCreateCase = canInvestigate && cases is not null && CanMutateReconciliationBreakQueue(context);
            async Task<IResult> QueueAsync(BrokerStatementCashQueueDto queue) => Results.Json(
                await WithBrokerCashCasesAsync(cases, access, queue, canCreateCase, ct).ConfigureAwait(false), jsonOptions);

            if (openCase is not null)
            {
                if (!canInvestigate || !CanMutateReconciliationBreakQueue(context))
                    return EndpointHelpers.Forbidden();
                if (cases is null)
                    return Results.Problem("The reconciliation case queue is unavailable.", statusCode: 501);
                if (string.IsNullOrWhiteSpace(openCase.ReviewId) || string.IsNullOrWhiteSpace(openCase.RowId))
                    return Results.NotFound();
                var reviewed = await service.ReadAsync(scope, openCase.ReviewId, canInvestigate, ct).ConfigureAwait(false);
                await OpenBrokerCashCaseAsync(cases, access, scope, reviewed, openCase.RowId, actor,
                    (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(), ct).ConfigureAwait(false);
                return await QueueAsync(reviewed).ConfigureAwait(false);
            }
            if (!compare && investigation is null)
                return await QueueAsync(await service.ReadAsync(scope, reviewId, canInvestigate, ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (!canInvestigate)
                return EndpointHelpers.Forbidden();
            if (investigation is not null)
                return await QueueAsync(await service.InvestigateAsync(scope, investigation, actor, ct).ConfigureAwait(false)).ConfigureAwait(false);

            var validation = await reconciliation.GetStatementRunValidationAsync(runId, access, ct).ConfigureAwait(false);
            if (validation is not { IsBlocked: false } || validation.RunId != runId)
                throw new BrokerCashReviewException("Verify statement validation before comparing broker cash.");
            var result = await service.CompareAsync(scope, actor, async (import, _) =>
                await RequireStatementReconciliationReportAccountOwnershipAsync(
                    import.FundAccountId, import.SourceInstitution, import.ExternalAccountId,
                    HttpContextWorkstationTenantContextAccessor.Resolve(context), context).ConfigureAwait(false) is null,
                ct).ConfigureAwait(false);
            return await QueueAsync(result).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (BrokerCashReviewException ex)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or JsonException or NotSupportedException or InvalidOperationException or TimeoutException or OverflowException)
        {
            // Do not expose storage paths, provider messages or external account identifiers.
            return Results.Problem("Cannot verify cash evidence. Check retained sources and reload the review before retrying.", statusCode: 409);
        }
    }

    /// <summary>
    /// Opens the finding's case, or leaves the one already open for the same entry as casework has it.
    /// Repeating the request never creates a second case and never replays a changed create.
    /// </summary>
    private static async Task OpenBrokerCashCaseAsync(IReconciliationBreakQueueRepository cases, ReconciliationBreakQueueScope access,
        BrokerCashScope scope, BrokerStatementCashQueueDto reviewed, string rowId, string actor, DateTimeOffset now, CancellationToken ct)
    {
        var row = reviewed.Selected?.Rows.SingleOrDefault(candidate => candidate.RowId == rowId) ?? throw new KeyNotFoundException();
        var retained = await cases.GetAllAsync(access, ct: ct).ConfigureAwait(false);
        if (BrokerStatementCashCaseFactory.FindCase(retained, scope.Run.RunId, reviewed.Selected!, row) is not null)
            return;
        var used = retained.Select(static candidate => candidate.BreakId).ToHashSet(StringComparer.Ordinal);
        var item = BrokerStatementCashCaseFactory.Create(scope, reviewed.Selected!, row, now, actor, used.Contains)
            ?? throw new KeyNotFoundException();
        try
        {
            await cases.CreateIfMissingAsync(access, item, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (!ct.IsCancellationRequested)
        {
            // Another operator may have opened it first. Otherwise the queue refused it, for example
            // because the accounting period is closed.
            if (await cases.GetByIdAsync(access, item.BreakId, ct).ConfigureAwait(false) is null)
                throw new BrokerCashReviewException("The case was not opened. Check that the accounting period is open, then try again.");
        }
    }

    /// <summary>Marks each finding that already has a case, as the case queue has it now.</summary>
    private static async Task<BrokerStatementCashQueueDto> WithBrokerCashCasesAsync(IReconciliationBreakQueueRepository? cases,
        ReconciliationBreakQueueScope access, BrokerStatementCashQueueDto queue, bool canCreateCase, CancellationToken ct)
    {
        if (cases is null || queue.Selected is not { } review)
            return queue with { CanCreateCase = canCreateCase };
        var opened = (await cases.GetAllAsync(access, ct: ct).ConfigureAwait(false))
            .Where(static item => item.SourceType == BrokerStatementCashCaseFactory.SourceType).ToArray();
        return queue with
        {
            CanCreateCase = canCreateCase,
            Selected = review with
            {
                Rows = review.Rows.Select(row => BrokerStatementCashCaseFactory.FindCase(opened, queue.RunId, review, row) is { } item
                    ? row with
                    {
                        Case = new(item.BreakId, item.Status.ToString(), !BrokerStatementCashCaseFactory.IsRaisedFrom(item, row))
                    } : row).ToArray()
            }
        };
    }
}
