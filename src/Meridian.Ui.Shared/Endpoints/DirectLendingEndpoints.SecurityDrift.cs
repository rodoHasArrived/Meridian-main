using System.Text.Json;
using Meridian.Application.DirectLending;
using Meridian.Contracts.Api;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Instruments.AssetOperations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class DirectLendingEndpoints
{
    // Read-only: it compares two retained records and corrects neither.
    private static void MapLoanSecurityDriftEndpoint(WebApplication app,
        Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> requireView, JsonSerializerOptions jsonOptions)
        => app.MapGet(UiApiRoutes.DirectLendingSecurityDrift, async (HttpContext context) =>
        {
            var services = context.RequestServices;
            var loans = ResolveService(context);
            if (loans is null)
                return ServiceUnavailable();
            if (services.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>() is not { } securities
                || securities is ISecurityMasterRuntimeStatus { IsAvailable: false })
                return Results.Problem("The Security Master is not configured, so loans cannot be compared with their securities.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
            var report = await LoanSecurityDriftReader.ReadAsync(loans, securities, services.GetService<IDirectLoanReferenceService>(),
                clock.GetUtcNow(), context.RequestAborted).ConfigureAwait(false);
            return Results.Json(report, jsonOptions);
        })
        .WithName("GetDirectLendingSecurityDrift")
        .WithTags("Direct Lending")
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending)
        .AddEndpointFilter(requireView)
        .Produces<LoanSecurityDriftReportDto>().Produces(StatusCodes.Status503ServiceUnavailable);
}
