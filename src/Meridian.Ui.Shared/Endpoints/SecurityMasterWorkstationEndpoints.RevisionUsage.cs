using System.Text.Json;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.FundStructure;
using Meridian.Identity.Auth;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Ui.Shared.Evidence;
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
                services.GetService<IStrategyRepository>(),
                services.GetService<StrategyBuilderEvidenceStore>(),
                services.GetService<ReportPackWorkflowService>(),
                services.GetService<ILoggerFactory>()?.CreateLogger<SecurityRevisionUsageReader>());
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var vault = services.GetService<IEvidenceArtifactStore>();
            var ledger = services.GetService<ILedgerJournalStore>() as ILedgerSecurityRevisionReader;
            var signedIn = EndpointAuthorization.IsInteractiveOperatorSession(context);
            async Task<string?> ReadableFundAsync(Guid book)
                => (await ResolveRevisionBookAsync(context, book, requireValuation: false).ConfigureAwait(false))?.FundProfileId;

            var access = new SecurityRevisionUsageAccess(
                ResolveStrategyRunReadScope(context),
                signedIn && LedgerEndpoints.HasLedgerReadPermission(context) && services.GetService<ILedgerBookService>() is not null,
                EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewStrategies, UserPermission.ManageStrategies),
                EndpointAuthorization.HasPermission(context, UserPermission.ViewReporting) ? BuildReportAccessQueryContext(context) : null,
                ReadableFundAsync,
                vault is not null && signedIn
                    ? (limit, ct) => vault.FindBondValuationsByRevisionAsync(securityId, version, tenant.TenantId!, tenant.CompanyId!,
                        book => ResolveRevisionBookAsync(context, book, requireValuation: true),
                        limit, ct)
                    : null,
                ledger is not null && signedIn
                    ? (limit, ct) => ledger.FindLotAndJournalUsesAsync(securityId, version, tenant.TenantId!, tenant.CompanyId!,
                        ReadableFundAsync, limit, ct)
                    : null);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(await reader.ReadAsync(securityId, version, access, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetSecurityMasterRevisionUsage")
        .WithTags("Security Master")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .RequireWorkstationTenantCompanyScope()
        .Produces<SecurityRevisionUsageDto>()
        .Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status403Forbidden).Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status503ServiceUnavailable);

    private static async Task<LedgerBookDto?> ResolveRevisionBookAsync(HttpContext context, Guid bookId, bool requireValuation)
    {
        var book = await LedgerEndpoints.ResolveAccessiblePreparationBookAsync(context, bookId).ConfigureAwait(false);
        if (book is null || book.FundStructureNodeId == Guid.Empty || !Enum.IsDefined(book.FundStructureNodeKind)
            || string.IsNullOrWhiteSpace(book.FundProfileId))
            return null;
        // A scoped grant to view an instrument alone cannot authorize its ledger evidence.
        // A valuation also has to pass its own read gate for this exact book and fund.
        if (requireValuation && (await ResolveValuationBookAsync(context, bookId).ConfigureAwait(false)).Book != book)
            return null;
        var kind = book.FundStructureNodeKind == FundStructureNodeKindDto.Entity ? "LegalEntity" : book.FundStructureNodeKind.ToString();
        if (!Enum.TryParse<AccessScopeKindDto>(kind, out var scope))
            return null;
        foreach (var permission in new[] { UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports,
            UserPermission.ManageDirectLending, UserPermission.AdminMaintenance })
            if (EndpointAuthorization.HasPermission(context, permission) && await EndpointAuthorization.HasScopedPermissionAsync(
                context, permission, scope, book.FundStructureNodeId, context.RequestAborted).ConfigureAwait(false))
                return book;
        return null;
    }
}
