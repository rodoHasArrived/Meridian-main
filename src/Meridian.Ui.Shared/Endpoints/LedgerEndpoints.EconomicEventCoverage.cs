using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// Read-only coverage of the economic events posted across every ledger book of one reporting
    /// entity at a cutoff. Optional <c>requiredBookId</c> values declare which books must have posted
    /// each event; without them nothing is treated as missing. Nothing is posted or restated.
    /// </summary>
    private static void MapEconomicEventCoverageEndpoint(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet("/api/ledger/economic-event-coverage", async (
            string? fundProfileId, Guid? fundStructureNodeId, DateTimeOffset? asOf, string? requirementSource, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant) || !EndpointAuthorization.TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            if (string.IsNullOrWhiteSpace(fundProfileId) || fundStructureNodeId is not { } node || node == Guid.Empty)
                return Results.BadRequest(new { error = "Supply the fundProfileId and fundStructureNodeId of one reporting entity." });

            var source = LedgerEconomicEventRequirementSourceDto.Caller;
            if (!string.IsNullOrWhiteSpace(requirementSource)
                && (!Enum.TryParse(requirementSource, ignoreCase: true, out source) || !Enum.IsDefined(source)))
                return Results.BadRequest(new { error = "requirementSource must be Caller or Policy." });

            var required = new List<Guid>();
            foreach (var raw in context.Request.Query["requiredBookId"])
            {
                if (!Guid.TryParse(raw, out var id) || id == Guid.Empty)
                    return Results.BadRequest(new { error = "Each requiredBookId must be a ledger book identity." });
                required.Add(id);
            }

            var journalStore = ResolveJournalStore(context);
            var tenancy = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
            if (journalStore is null || tenancy is null)
                return Results.Problem("Authoritative posted ledger and retained ownership services are required.", statusCode: 503);
            try
            {
                var service = new LedgerEconomicEventCoverageService(journalStore, tenancy);
                // Authorize every book of the entity before anything is read or computed. One book the
                // operator cannot access refuses the whole entity rather than returning a partial view.
                var entityBooks = await service.ListEntityBooksAsync(fundProfileId, node, context.RequestAborted).ConfigureAwait(false);
                if (entityBooks.Count == 0)
                    return Results.NotFound(new { error = "The reporting entity has no ledger books." });
                foreach (var book in entityBooks)
                {
                    if (!await CanAccessPreparationBookAsync(context, book.LedgerBookId).ConfigureAwait(false))
                        return EndpointHelpers.Forbidden();
                }

                var result = await service.GetAsync(tenant.TenantId!, tenant.CompanyId!, fundProfileId, node,
                    asOf ?? DateTimeOffset.UtcNow, required, context.RequestAborted, source).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "The reporting entity has no ledger books." }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or System.Data.Common.DbException)
            {
                return Results.Problem("The retained books could not be safely read. Refresh or restore the retained ledger source.", statusCode: 503);
            }
        }).WithName("GetLedgerEconomicEventCoverage")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending,
                UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<LedgerEconomicEventCoverageDto>(200).Produces(400).Produces(403).Produces(404).Produces(503);
    }
}
