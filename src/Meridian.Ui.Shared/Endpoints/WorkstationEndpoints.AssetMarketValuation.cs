using System.Text.Json;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapAssetMarketValuationEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationAssetMarketValuation), async (
            Guid securityId, Guid positionId, Guid ledgerBookId, string accountId, DateOnly valuationDate,
            Guid economicStateId, long economicStateVersion, DateTimeOffset? knownAt, DateOnly? settlementDate,
            Guid? selectionReceiptId, HttpContext context) =>
        {
            var request = new AssetPositionMarketValuationRequest(securityId, positionId, ledgerBookId,
                accountId, valuationDate, economicStateId, economicStateVersion, knownAt)
            { SettlementDate = settlementDate, SelectionReceiptId = selectionReceiptId };
            if (!ValidValuationRequest(request))
                return InvalidValuationScope();
            var (book, error) = await ResolveValuationBookAsync(context, ledgerBookId).ConfigureAwait(false);
            if (error is not null)
                return error;
            var service = ComposePositionValuation(context, book!, request.AccountId);
            if (service is null)
                return ValuationUnavailable("Retained position, pricing and valuation services are required.");
            var result = await service.ValueAsync(request, book!, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetWorkstationAssetMarketValuation")
        .RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster,
            UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
        // The existing pricing read retains its policy-selection receipt.
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<AssetPositionMarketValuationDto>().Produces(400).Produces(403).Produces(429).Produces(503);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationAssetMarketValuationsRetained), async (
            Guid securityId, RetainAssetPositionValuationRequest? request, HttpContext context) =>
        {
            if (request?.Valuation is not { } valuation || valuation.SecurityId != securityId
                || !ValidValuationRequest(valuation) || !Sha256Digest.IsCanonical(request.ExpectedCalculationId))
                return InvalidValuationScope();
            if (valuation.SelectionReceiptId is null || valuation.SettlementDate is null)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                { ["priceReceipt"] = ["Pin the preview's exact retained price receipt and settlement date before saving."] });
            var (book, error) = await ResolveValuationBookAsync(context, valuation.LedgerBookId).ConfigureAwait(false);
            if (error is not null)
                return error;
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            var service = ComposePositionValuation(context, book!, valuation.AccountId);
            var store = context.RequestServices.GetService<IEvidenceArtifactStore>();
            if (service is null || store is null)
                return ValuationUnavailable("Retained valuation and Evidence Vault services are required.");
            var result = await service.ValueAsync(valuation, book!, context.RequestAborted).ConfigureAwait(false);
            if (result.CalculationId != request.ExpectedCalculationId)
                return Results.Problem("Source evidence changed after preview. Recalculate and review the new explanation before saving.", statusCode: 409);
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                var saved = await store.RetainAssetPositionValuationAsync(result,
                    tenant.TenantId!, tenant.CompanyId!, actor, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(saved, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or JsonException)
            { return ValuationEvidenceError(ex); }
        })
        .WithName("RetainWorkstationAssetMarketValuation")
        .RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster,
            UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<RetainedAssetPositionValuationDto>(201).Produces(400).Produces(403).Produces(409).Produces(429).Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationAssetMarketValuationsRetained), async (
            Guid securityId, Guid positionId, Guid ledgerBookId, string accountId, HttpContext context) =>
        {
            if (!ValidValuationScope(securityId, positionId, ledgerBookId, accountId))
                return InvalidValuationScope();
            var (_, error) = await ResolveValuationBookAsync(context, ledgerBookId).ConfigureAwait(false);
            if (error is not null)
                return error;
            var store = context.RequestServices.GetService<IEvidenceArtifactStore>();
            if (store is null)
                return ValuationUnavailable("The configured Evidence Vault is required to reopen original explanations.");
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                var results = await store.ListAssetPositionValuationsAsync(securityId, positionId,
                    ledgerBookId, accountId, tenant.TenantId!, tenant.CompanyId!, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(results, jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or JsonException)
            { return ValuationEvidenceError(ex); }
        })
        .WithName("ListRetainedWorkstationAssetMarketValuations")
        .RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster,
            UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
        .Produces<IReadOnlyList<RetainedAssetPositionValuationDto>>().Produces(400).Produces(403).Produces(409).Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationAssetMarketValuationRetained), async (
            Guid securityId, string calculationId, Guid positionId, Guid ledgerBookId, string accountId, HttpContext context) =>
        {
            if (!ValidValuationScope(securityId, positionId, ledgerBookId, accountId) || !Sha256Digest.IsCanonical(calculationId))
                return InvalidValuationScope();
            var (_, error) = await ResolveValuationBookAsync(context, ledgerBookId).ConfigureAwait(false);
            if (error is not null)
                return error;
            var store = context.RequestServices.GetService<IEvidenceArtifactStore>();
            if (store is null)
                return ValuationUnavailable("The configured Evidence Vault is required to reopen original explanations.");
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                var result = await store.GetAssetPositionValuationAsync(securityId, positionId,
                    ledgerBookId, accountId, tenant.TenantId!, tenant.CompanyId!, calculationId, context.RequestAborted).ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or JsonException)
            { return ValuationEvidenceError(ex); }
        })
        .WithName("GetRetainedWorkstationAssetMarketValuation")
        .RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster,
            UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
        .Produces<RetainedAssetPositionValuationDto>().Produces(400).Produces(403).Produces(404).Produces(409).Produces(503);
    }

    private static bool ValidValuationScope(Guid securityId, Guid positionId, Guid bookId, string? accountId)
        => securityId != Guid.Empty && positionId != Guid.Empty && bookId != Guid.Empty
            && !string.IsNullOrWhiteSpace(accountId) && accountId.Length <= 256;
    private static bool ValidValuationRequest(AssetPositionMarketValuationRequest request)
        => ValidValuationScope(request.SecurityId, request.PositionId, request.LedgerBookId, request.AccountId)
            && request.EconomicStateId != Guid.Empty && request.EconomicStateVersion > 0
            && request.ValuationDate != default && request.ValuationDate != DateOnly.MaxValue;
    private static IResult InvalidValuationScope() => Results.ValidationProblem(new Dictionary<string, string[]>
    { ["scope"] = ["Exact security, position, book, account, date and positive economic-state identity/version are required."] });
    private static IResult ValuationUnavailable(string message) => Results.Problem(message, statusCode: 503);
    private static IResult ValuationEvidenceError(Exception exception) => exception switch
    {
        InvalidOperationException => Results.Problem(exception.Message, statusCode: 409),
        NotSupportedException => ValuationUnavailable("The configured Evidence Vault does not support retained valuation explanations. Configure a store with this capability before saving or reopening."),
        _ => ValuationUnavailable("Retained calculation storage is unavailable. Restore its configured evidence source before retrying.")
    };

    private static AssetPositionMarketValuationService? ComposePositionValuation(HttpContext context, LedgerBookDto book, string accountId)
    {
        var services = context.RequestServices;
        var positions = services.GetService<IInstrumentPositionProjectionStore>();
        var securities = services.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
        var pricing = services.GetService<ISecurityMasterPricingService>();
        var models = services.GetServices<ISecurityValuationModel>().ToArray();
        if (positions is null || securities is null || pricing is null
            || pricing is Meridian.Application.SecurityMaster.NullSecurityMasterPricingService || models.Length == 0)
            return null;
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return new(positions, securities, models, pricing, services.GetService<ILedgerJournalStore>(),
            services.GetService<IBusinessDayCalendarSource>(), services.GetService<IBondCalculationPolicy>(),
            services.GetService<IBondIncomePreparationEvidenceStore>(),
            new(tenant.TenantId!, tenant.CompanyId!, accountId, book.LedgerBookId.ToString("D"), book.BaseCurrency));
    }

    internal static async Task<(LedgerBookDto? Book, IResult? Error)> ResolveValuationBookAsync(HttpContext context, Guid ledgerBookId)
    {
        // Authenticated ownership and scoped authorization precede all position, price and evidence reads.
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!tenant.HasTenantScope || string.IsNullOrWhiteSpace(tenant.CompanyId))
            return (null, EndpointHelpers.Forbidden());
        var books = context.RequestServices.GetService<ILedgerBookService>();
        var tenancy = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
        if (books is null || tenancy is null)
            return (null, ValuationUnavailable("Owned ledger books and tenancy resolution are required."));
        LedgerBookDto? book;
        try
        { book = await books.GetBookAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return (null, EndpointHelpers.Forbidden()); }
        if (book is null || book.LedgerBookId != ledgerBookId || string.IsNullOrWhiteSpace(book.FundProfileId))
            return (null, EndpointHelpers.Forbidden());
        var owner = await tenancy.ResolveAsync(book.FundProfileId, context.RequestAborted).ConfigureAwait(false);
        if (owner is null || owner.FundProfileId != book.FundProfileId || owner.TenantId != tenant.TenantId || owner.CompanyId != tenant.CompanyId)
            return (null, EndpointHelpers.Forbidden());
        var kind = book.FundStructureNodeKind == FundStructureNodeKindDto.Entity ? "LegalEntity" : book.FundStructureNodeKind.ToString();
        if (book.FundStructureNodeId == Guid.Empty || !Enum.TryParse<AccessScopeKindDto>(kind, out var scopeKind))
            return (null, EndpointHelpers.Forbidden());
        foreach (var permission in new[] { UserPermission.ViewTrades, UserPermission.ViewSecurityMaster,
            UserPermission.ModifySecurityMaster, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance })
            if (EndpointAuthorization.HasPermission(context, permission) && await EndpointAuthorization.HasScopedPermissionAsync(
                context, permission, scopeKind, book.FundStructureNodeId, context.RequestAborted).ConfigureAwait(false))
                return (book, null);
        return (null, EndpointHelpers.Forbidden());
    }
}
