using System.Text.Json;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class SecurityMasterEndpoints
{
    /// <summary>
    /// Lists the lots and posted journals a source proposal could affect. Read-only: it does not consult
    /// the acceptance gate, because a correction the gate would refuse still needs to be understood.
    /// </summary>
    private static void MapCorporateActionImpactEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(UiApiRoutes.SecurityMasterCorporateActionSourceProposalImpact, async (
            Guid proposalId,
            HttpContext context,
            [FromServices] ICorporateActionOperationsService operations,
            CancellationToken ct) =>
        {
            if (!TryResolveCorporateActionScope(context, out var scope))
            {
                return CorporateActionProblem(context, new CorporateActionScopeMismatchException(
                    "A tenant- and company-scoped workstation request context is required."));
            }

            var services = context.RequestServices;
            var securities = services.GetService<ISecurityMasterQueryService>();
            var positions = services.GetService<IInstrumentPositionProjectionStore>();
            var ledger = services.GetService<ILedgerJournalStore>();
            var tenancy = services.GetService<IFundProfileTenancyRegistry>();
            if (securities is null || positions is null || ledger is null || tenancy is null)
            {
                return Results.Problem(
                    "The impact preview needs the Security Master, book positions, the durable ledger and book ownership.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var logger = services.GetService<ILoggerFactory>()?.CreateLogger<CorporateActionImpactPreviewService>()
                ?? NullLogger<CorporateActionImpactPreviewService>.Instance;
            var service = new CorporateActionImpactPreviewService(
                operations, securities, positions, ledger, tenancy,
                (books, token) => LedgerBookAccessScopes.ReadableAsync(context, UserPermission.ViewLedgerReports, books, token),
                logger);
            try
            {
                var preview = await service.GetAsync(proposalId, scope.TenantId, scope.CompanyId, ct).ConfigureAwait(false);
                return preview is null
                    ? CorporateActionProblem(context, new CorporateActionNotFoundException("Corporate-action source proposal", proposalId))
                    : Results.Json(preview, jsonOptions);
            }
            catch (CorporateActionOperationException exception)
            {
                return CorporateActionProblem(context, exception);
            }
        })
        .WithName("GetCorporateActionSourceProposalImpact")
        .RequireAllPermissions(UserPermission.ViewCorporateActions, UserPermission.ViewLedgerReports)
        .RequireWorkstationTenantCompanyScope()
        .Produces<CorporateActionImpactPreviewDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }
}
