using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Application.Integrations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static class FinancialSyncEndpoints
{
    public static void MapFinancialSyncEndpoints(this WebApplication app, JsonSerializerOptions json)
    {
        var group = app.MapGroup("").WithTags("Financial sync");
        UserPermission[] mutate = [UserPermission.ManageCredentials, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance];
        UserPermission[] read = [.. mutate, UserPermission.ViewDirectLending, UserPermission.ViewTrades];

        async Task<IResult> Execute(HttpContext ctx, Func<FinancialSyncMonitorService, CancellationToken, Task<object>> action)
        {
            var required = HttpMethods.IsGet(ctx.Request.Method) ? read : mutate;
            if (!EndpointAuthorization.TryResolveActor(ctx, out _) || !EndpointAuthorization.HasAnyPermission(ctx, required))
                return EndpointHelpers.Forbidden();
            var service = ctx.RequestServices.GetService<FinancialSyncMonitorService>();
            if (service is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            try
            {
                return Results.Json(await action(service, ctx.RequestAborted).ConfigureAwait(false), json);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "Review the synchronization request and reason." }); }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
            {
                return Results.Problem("The run or connection changed. Check storage, ownership and migration readiness, then refresh.",
                    statusCode: StatusCodes.Status409Conflict);
            }
        }

        group.MapGet(UiApiRoutes.FinancialSyncConnections, (Func<HttpContext, Task<IResult>>)(ctx =>
            Execute(ctx, async (service, ct) => await service.ConnectionsAsync(ct).ConfigureAwait(false))))
            .WithName("ListFinancialSyncConnections").RequireWorkstationTenantCompanyScope().RequireAnyPermission(read);

        group.MapGet(UiApiRoutes.FinancialSyncRuns, (HttpContext ctx, string itemId, int? offset, int? limit) =>
            Execute(ctx, async (service, ct) => await service.RunsAsync(itemId, offset ?? 0, limit ?? 25, ct).ConfigureAwait(false)))
            .WithName("ListFinancialSyncRuns").RequireWorkstationTenantCompanyScope().RequireAnyPermission(read);

        group.MapGet(UiApiRoutes.FinancialSyncRun, (HttpContext ctx, Guid runId, string itemId) =>
            Execute(ctx, async (service, ct) => await service.DetailAsync(itemId, runId, ct).ConfigureAwait(false)))
            .WithName("GetFinancialSyncRun").RequireWorkstationTenantCompanyScope().RequireAnyPermission(read);

        group.MapGet(UiApiRoutes.FinancialSyncExceptions, (HttpContext ctx, Guid runId, string itemId) =>
            Execute(ctx, async (service, ct) => (await service.DetailAsync(itemId, runId, ct).ConfigureAwait(false)).Detail.Exceptions))
            .WithName("ListFinancialSyncExceptions").RequireWorkstationTenantCompanyScope().RequireAnyPermission(read);

        group.MapPost(UiApiRoutes.FinancialSyncRetry, (HttpContext ctx, Guid runId, FinancialRecoveryRequest request) =>
            Execute(ctx, async (service, ct) => await service.RecoverAsync(runId, request, false, ct).ConfigureAwait(false)))
            .WithName("RetryFinancialSync").RequireWorkstationTenantCompanyScope().RequireAnyPermission(mutate)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.FinancialSyncRevalidate, (HttpContext ctx, Guid runId, FinancialRecoveryRequest request) =>
            Execute(ctx, async (service, ct) => await service.RecoverAsync(runId, request, true, ct).ConfigureAwait(false)))
            .WithName("RevalidateFinancialSync").RequireWorkstationTenantCompanyScope().RequireAnyPermission(mutate)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.FinancialSyncResolve, (HttpContext ctx, Guid exceptionId, FinancialResolutionRequest request) =>
            Execute(ctx, async (service, ct) => await service.ResolveAsync(exceptionId, request, ct).ConfigureAwait(false)))
            .WithName("ResolveFinancialSyncIssue").RequireWorkstationTenantCompanyScope().RequireAnyPermission(mutate)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }
}

/// <summary>Resolve authorization from the current HTTP request on every access and final recheck.</summary>
internal sealed class HttpFinancialSyncCaller(IHttpContextAccessor http) : IFinancialSyncCaller
{
    public Task<bool> CanViewHoldingsAsync(Guid id) => http.HttpContext is { } context
        ? FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(id, context) : Task.FromResult(false);

    public bool CanManageLinks => http.HttpContext is { } context &&
        !EndpointAuthorization.IsNonSessionPrincipal(context) &&
        EndpointAuthorization.HasAnyPermission(context, UserPermission.ManageCredentials, UserPermission.AdminMaintenance);

    public (string TenantId, string CompanyId, string Actor) RequireIdentity()
    {
        var context = HttpContextWorkstationTenantContextAccessor.Resolve(http.HttpContext ?? throw PlaidSyncScopeResolver.Denied());
        if (!context.HasTenantScope || string.IsNullOrWhiteSpace(context.CompanyId) || string.IsNullOrWhiteSpace(context.Actor))
            throw PlaidSyncScopeResolver.Denied();
        return (context.TenantId!, context.CompanyId, context.Actor);
    }

    public async Task<bool> CanAccessAsync(Guid id, CancellationToken ct, bool mutation = false)
    {
        var context = http.HttpContext ?? throw PlaidSyncScopeResolver.Denied();
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
            return true;
        var permissions = !mutation && HttpMethods.IsGet(context.Request.Method)
            ? new[] { UserPermission.ManageDirectLending, UserPermission.ManageCredentials, UserPermission.ViewTrades, UserPermission.ViewDirectLending }
            : new[] { UserPermission.ManageDirectLending, UserPermission.ManageCredentials };
        foreach (var permission in permissions)
        {
            if (await EndpointAuthorization.HasScopedPermissionAsync(context, permission, AccessScopeKindDto.Account, id, ct).ConfigureAwait(false))
                return true;
        }
        return false;
    }
}
