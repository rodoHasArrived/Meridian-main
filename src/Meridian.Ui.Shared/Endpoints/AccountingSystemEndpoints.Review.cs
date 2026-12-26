using System.Text.Json;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class AccountingSystemEndpoints
{
    internal static void MapExternalGlReviewEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(UiApiRoutes.ExternalGlReviewWorkspace, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, int? offset, int? limit) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, async (service, scope, actor, ct) =>
            {
                var value = await service.WorkspaceAsync(scope, HasAccountingCertificationAccess(http), offset ?? 0, limit ?? 50, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("GetExternalGlReviewWorkspace").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<ExternalGlReviewWorkspaceDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure);

        group.MapGet(UiApiRoutes.ExternalGlReviewRevision, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, string revisionId) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, (service, scope, actor, ct) =>
            {
                var value = service.Revision(scope, revisionId);
                return Task.FromResult<IResult>(value is null ? Results.NotFound() : Results.Json(value, jsonOptions));
            }))
            .WithName("GetExternalGlReviewRevision").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<ExternalGlReviewEvidenceDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure);

        group.MapGet(UiApiRoutes.ExternalGlReviewRun, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, string runId) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, (service, scope, actor, ct) =>
            {
                var value = service.GetRun(scope, runId);
                return Task.FromResult<IResult>(value is null ? Results.NotFound() : Results.Json(value, jsonOptions));
            }))
            .WithName("GetExternalGlReviewRun").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<ExternalGlReviewRunDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure);

        group.MapGet(UiApiRoutes.ExternalGlReviewVerifications, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, string packageId) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, (service, scope, actor, ct) =>
            {
                var value = service.VerificationHistory(scope, packageId);
                return Task.FromResult<IResult>(Results.Json(value, jsonOptions));
            }))
            .WithName("GetExternalGlReviewVerifications").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<IReadOnlyList<ExternalGlVerificationDto>>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure);

        group.MapGet(UiApiRoutes.ExternalGlReviewDownload, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, string packageId) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, true, async (service, scope, actor, ct) =>
            {
                var value = await service.DownloadAsync(scope, packageId, ct).ConfigureAwait(false);
                return Results.File(value, "text/csv; charset=utf-8", $"meridian-gl-{packageId[..16]}.csv");
            }))
            .WithName("GetExternalGlReviewDownload").RequirePermission(UserPermission.AdminMaintenance)
            .Produces(StatusCodes.Status200OK, contentType: "text/csv")
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundProfileTenantScope(UserPermission.AdminMaintenance);

        group.MapPost(UiApiRoutes.ExternalGlReviewDraftPolicy, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, ExternalGlPolicyDraftDto request) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, true, async (service, scope, actor, ct) =>
            {
                var value = await service.DraftAsync(scope, request, actor, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewDraftPolicy").RequirePermission(UserPermission.AdminMaintenance)
            .Produces<ExternalGlPolicyDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ExternalGlReviewCertifyPolicy, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, ExternalGlPolicyCertificationDto request) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, true, async (service, scope, actor, ct) =>
            {
                var value = await service.CertifyAsync(scope, request, actor, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewCertifyPolicy").RequirePermission(UserPermission.AdminMaintenance)
            .Produces<ExternalGlPolicyDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ExternalGlReviewCapture, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, Guid periodId) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, async (service, scope, actor, ct) =>
            {
                var value = await service.CaptureAsync(scope, periodId, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewCapture").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<ExternalGlReviewRevisionDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ExternalGlReviewStart, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, ExternalGlReviewRunRequestDto request) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, async (service, scope, actor, ct) =>
            {
                var value = await service.StartAsync(scope, request, actor, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewStart").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<ExternalGlReviewRunDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ExternalGlReviewResume, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, string runId) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, async (service, scope, actor, ct) =>
            {
                var value = await service.ResumeAsync(scope, runId, actor, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewResume").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<ExternalGlReviewRunDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ExternalGlReviewPrepareTransfer, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, ExternalGlReviewExportRequestDto request) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, true, async (service, scope, actor, ct) =>
            {
                var value = await service.PrepareExportAsync(scope, request, actor, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewPrepareTransfer").RequirePermission(UserPermission.AdminMaintenance)
            .Produces<ExternalGlReviewExportDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ExternalGlReviewApproveTransfer, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, ExternalGlReviewExportApprovalDto request) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, true, async (service, scope, actor, ct) =>
            {
                var value = await service.ApproveExportAsync(scope, request, actor, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewApproveTransfer").RequirePermission(UserPermission.AdminMaintenance)
            .Produces<ExternalGlReviewExportDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ExternalGlReviewVerifyTransfer, (HttpContext http, string providerId, string fundProfileId,
            Guid ledgerBookId, ExternalGlReviewVerificationRequestDto request) =>
            WithReviewAsync(http, providerId, fundProfileId, ledgerBookId, false, async (service, scope, actor, ct) =>
            {
                var value = await service.VerifyAsync(scope, request, actor, ct).ConfigureAwait(false);
                return Results.Json(value, jsonOptions);
            }))
            .WithName("PostExternalGlReviewVerifyTransfer").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .Produces<ExternalGlReviewExportDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

    }

    // Resolve both the operator and the company on the server. A permitted role alone cannot
    // establish ownership. Unbound funds and unknown companies have no review surface.
    private static async Task<IResult> WithReviewAsync(HttpContext http, string providerId, string fundProfileId,
        Guid ledgerBookId, bool admin, Func<ExternalGlReviewService, ExternalGlReviewScope, string, CancellationToken, Task<IResult>> action)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(http);
        if (!HasAccountingAccess(http) || admin && !HasAccountingCertificationAccess(http)
            || !EndpointAuthorization.TryResolveActor(http, out var actor) || string.IsNullOrWhiteSpace(actor)
            || !TenantReadPredicate.IsResolvedTenant(tenant.TenantId) || !TenantReadPredicate.IsResolvedTenant(tenant.CompanyId)
            || string.IsNullOrWhiteSpace(fundProfileId) || string.IsNullOrWhiteSpace(providerId) || ledgerBookId == Guid.Empty)
            return EndpointHelpers.Forbidden();
        var ct = http.RequestAborted;
        var services = http.RequestServices;
        if (services.GetService<IFundProfileTenancyRegistry>() is not { } registry ||
            services.GetService<ExternalGlReviewService>() is not { } review)
            return Results.Problem("External ledger review is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        var owner = await registry.ResolveAsync(fundProfileId, ct).ConfigureAwait(false);
        if (owner?.IsHeldBy(tenant.TenantId) != true ||
            !string.Equals(owner.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(owner.CompanyId, tenant.CompanyId, StringComparison.OrdinalIgnoreCase))
            return EndpointHelpers.Forbidden();
        var scope = new ExternalGlReviewScope(providerId, fundProfileId, ledgerBookId, tenant.TenantId!, tenant.CompanyId!);
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            await review.VerifyBookAsync(scope, ct).ConfigureAwait(false);
            return await action(review, scope, actor, ct).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            return Results.Problem("Check the selected dates, mapping rows, identifiers and evidence references.", statusCode: 400);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem("The selected evidence is unavailable, stale or inconsistent. Refresh this book and check its review controls.", statusCode: 409);
        }
        catch (IOException)
        {
            return Results.Problem("Retained external ledger evidence is unavailable.", statusCode: 503);
        }
    }
}
