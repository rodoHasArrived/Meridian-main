using System.Text.Json;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Storage.AssetOperations;
using Meridian.Strategies.Interfaces;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class SecurityMasterWorkstationEndpoints
{
    // Read-only. Security Master view permission opens the list; each part of it also needs the
    // permission of the records it names, and is reported as untraced without it.
    private static void MapSecurityRevisionUsageEndpoint(WebApplication app, JsonSerializerOptions jsonOptions)
        => app.MapGet(UiApiRoutes.SecurityMasterRevisionUsage, async (Guid securityId, long version, HttpContext context) =>
        {
            if (version < 1)
                return Results.BadRequest(new { error = "A security version is 1 or higher." });
            var services = context.RequestServices;
            if (services.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>() is not { } securities
                || securities is ISecurityMasterRuntimeStatus { IsAvailable: false })
                return WorkbenchServiceUnavailable();
            var security = await securities.GetByIdAsync(securityId, context.RequestAborted).ConfigureAwait(false);
            if (security is null || version > security.Version)
                return Results.NotFound();

            var reader = new SecurityRevisionUsageReader(
                services.GetService<IAssetAccountingEventProjectionStore>(),
                services.GetService<ISecurityCashFlowReceiptStore>(),
                services.GetService<IStrategyRepository>(),
                services.GetService<StrategyBuilderEvidenceStore>(),
                services.GetService<ReportPackWorkflowService>(),
                services.GetService<ILoggerFactory>()?.CreateLogger<SecurityRevisionUsageReader>());
            var access = new SecurityRevisionUsageAccess(
                ResolveStrategyRunReadScope(context),
                LedgerEndpoints.HasLedgerReadPermission(context) && services.GetService<ILedgerBookService>() is not null,
                EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewStrategies, UserPermission.ManageStrategies),
                EndpointAuthorization.HasPermission(context, UserPermission.ViewReporting) ? BuildReportAccessQueryContext(context) : null,
                async book => (await LedgerEndpoints.ResolveAccessiblePreparationBookAsync(context, book).ConfigureAwait(false))?.FundProfileId);
            return Results.Json(await reader.ReadAsync(securityId, version, access, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetSecurityMasterRevisionUsage")
        .WithTags("Security Master")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .RequireWorkstationTenantCompanyScope()
        .Produces<SecurityRevisionUsageDto>()
        .Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status403Forbidden).Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status503ServiceUnavailable);
}
