using System.Text.Json;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Api;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The financial arrangement builder: list supported templates, preview a hypothetical arrangement,
/// compare alternatives and preview an amendment. Every call is a calculation only — nothing is
/// stored, no security or loan is created, and no ledger, cash or order effect follows.
/// </summary>
public static class FinancialArrangementEndpoints
{
    public static void MapFinancialArrangementEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("FinancialArrangements");

        group.MapGet(UiApiRoutes.FinancialArrangementTemplates, ([FromServices] IFinancialArrangementWorkbenchService service)
                => Results.Json(service.ListTemplates(), jsonOptions))
            .WithName("ListFinancialArrangementTemplates")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .Produces<IReadOnlyList<FinancialArrangementTemplateDescriptor>>();

        group.MapPost(UiApiRoutes.FinancialArrangementPreview, async (FinancialArrangementPreviewRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(await service.PreviewAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("PreviewFinancialArrangement")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementPreview>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementComparison, async (FinancialArrangementComparisonRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Alternatives is null)
                    return Results.BadRequest("Alternatives to compare are required.");
                return Results.Json(await service.CompareAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("CompareFinancialArrangements")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementComparison>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementAmendmentPreview, (FinancialArrangementAmendmentRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service) =>
            {
                if (request?.Original is null || request.Amendment is null)
                    return Results.BadRequest("An original arrangement and an amendment are required.");
                return Results.Json(service.PreviewAmendment(request), jsonOptions);
            })
            .WithName("PreviewFinancialArrangementAmendment")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementAmendmentPreview>().Produces(StatusCodes.Status400BadRequest);
    }
}
