using System.Text.Json;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Application.FundStructure;
using Meridian.Identity.Auth;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Services;
using Meridian.Contracts.Reconciliation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Maps fund-account management and brokerage synchronization operations with account-specific authorization.
/// </summary>
public static partial class FundAccountEndpoints
{
    public static void MapFundAccountEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        MapThreeWayReconciliationEndpoints(app, jsonOptions);
        MapMarginLoanHistory(app, jsonOptions);
        MapBrokerageRefresh(app, jsonOptions);
        var group = app.MapGroup("/api/fund-accounts").WithTags("Fund Accounts");

        // The brokerage-sync READ routes are mapped on app rather than through this group. Their own
        // authority is CanAccessFundAccountBrokerageSyncAsync, which requires scoped ViewTrades, and the
        // group filter admits only AdminMaintenance or ManageDirectLending -- so the two gates were
        // nearly disjoint, the handler check was unreachable, and a ViewTrades operator who discovered
        // an account through DiscoverBrokerageSyncAccounts was refused the detail it linked to. The
        // brokerage mutations stay in the group and keep the management-only gate.
        group.AddEndpointFilter(RequireFundAccountAccess);
        MapPhysicalAccountProfile(group);
        MapTreasuryEvidence(group, jsonOptions);
        MapStatementTieOut(group, jsonOptions);
        MapObservedBalance(group, jsonOptions);
        MapExternalLiabilities(app, jsonOptions);

        // ── Account CRUD ─────────────────────────────────────────────────────

        group.MapPost("/", async (JsonElement body, HttpContext context) =>
        {
            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            var request = JsonSerializer.Deserialize(body.GetRawText(), FundStructureContractsJsonContext.Default.CreateAccountRequest);
            if (request is null)
                return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);

            var scopeGuard = await RequireScopedCreateAccountAccessAsync(request, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var result = await service.CreateAccountAsync(request, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions, statusCode: StatusCodes.Status201Created);
        })
        .WithName("CreateFundAccount").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountSummaryDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest);

        group.MapGet("/{accountId:guid}", async (Guid accountId, HttpContext context) =>
        {
            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var result = await queryService.GetAccountAsync(accountId, context.RequestAborted).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
        })
        .WithName("GetFundAccount").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountSummaryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/", async (HttpContext context) =>
        {
            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var q = context.Request.Query;
            var type = Enum.TryParse<AccountTypeDto>(q["accountType"], true, out var parsedType) ? parsedType : (AccountTypeDto?)null;
            var isActive = q.ContainsKey("activeOnly") ? q["activeOnly"] != "false" : true;
            var currency = q["currency"].FirstOrDefault();
            var accountId = TryParseGuidFilter(q["accountId"].FirstOrDefault());
            var fundId = TryParseGuidFilter(q["fundId"].FirstOrDefault());
            var entityId = TryParseGuidFilter(q["entityId"].FirstOrDefault());

            var scopeGuard = await RequireScopedAccountQueryAccessAsync(accountId, fundId, entityId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var results = await queryService.ListAccountsAsync(type, isActive, currency, context.RequestAborted).ConfigureAwait(false);
            if (accountId.HasValue)
            {
                results = results.Where(account => account.AccountId == accountId.Value).ToList();
            }

            if (fundId.HasValue)
            {
                results = results.Where(account => account.FundId == fundId.Value).ToList();
            }

            if (entityId.HasValue)
            {
                results = results.Where(account => account.EntityId == entityId.Value).ToList();
            }

            return Results.Json(results, jsonOptions);
        })
        .WithName("QueryFundAccounts").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<AccountSummaryDto>>(StatusCodes.Status200OK);

        group.MapGet("/fund/{fundId:guid}", async (Guid fundId, HttpContext context) =>
        {
            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var scopeGuard = await RequireScopedFundAccessAsync(fundId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var result = await queryService.GetFundAccountsAsync(fundId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetFundAccounts").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<FundAccountsDto>(StatusCodes.Status200OK);

        app.MapGet("/api/funds/{fundId:guid}/accounts", async (Guid fundId, string? accountType, string? status, HttpContext context) =>
        {
            var query = context.RequestServices.GetService<IFundAccountTraversalQueryService>();
            if (query is null)
            {
                return ServiceUnavailable();
            }

            var parsedType = Enum.TryParse<AccountTypeDto>(accountType, ignoreCase: true, out var typeValue)
                ? typeValue
                : (AccountTypeDto?)null;
            var activeOnly = !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(status, "suspended", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(status, "closed", StringComparison.OrdinalIgnoreCase);

            var scopeGuard = await RequireScopedFundAccessAsync(fundId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var accounts = await query.GetFundAccountsAsync(fundId, parsedType, activeOnly, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(accounts, jsonOptions);
        })
        .WithName("GetFundAccountsByOwnershipTraversal").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<AccountSummaryDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status403Forbidden)
        .AddEndpointFilter(RequireFundAccountAccess);

        group.MapPatch("/{accountId:guid}/custodian-details", async (Guid accountId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            var request = JsonSerializer.Deserialize(body.GetRawText(), FundStructureContractsJsonContext.Default.UpdateCustodianAccountDetailsRequest);
            if (request is null)
                return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);

            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            try
            {
                var result = await service.UpdateCustodianDetailsAsync(accountId, request, context.RequestAborted).ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
            }
            catch (AccountStatusPolicyException ex)
            {
                return StatusPolicyConflict(ex);
            }
        })
        .WithName("UpdateCustodianAccountDetails").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountSummaryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPatch("/{accountId:guid}/bank-details", async (Guid accountId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            var request = JsonSerializer.Deserialize(body.GetRawText(), FundStructureContractsJsonContext.Default.UpdateBankAccountDetailsRequest);
            if (request is null)
                return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);

            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            try
            {
                var result = await service.UpdateBankDetailsAsync(accountId, request, context.RequestAborted).ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
            }
            catch (AccountStatusPolicyException ex)
            {
                return StatusPolicyConflict(ex);
            }
        })
        .WithName("UpdateBankAccountDetails").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountSummaryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("/{accountId:guid}", async (Guid accountId, HttpContext context) =>
        {
            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var deactivatedBy))
            {
                return Results.Unauthorized();
            }

            var result = await service.DeactivateAccountAsync(accountId, deactivatedBy, context.RequestAborted).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
        })
        .WithName("DeactivateFundAccount").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountSummaryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        // ── Brokerage read-side sync ──────────────────────────────────────────

        app.MapGet("/api/fund-accounts/brokerage-sync/accounts", async (HttpContext context) =>
        {
            if (!HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var accounts = await sync.DiscoverAccountsAsync(
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct),
                    includeUnlinkedAccounts: EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance),
                    ct: context.RequestAborted,
                    tenantId: owner.TenantId, companyId: owner.CompanyId)
                .ConfigureAwait(false);
            return Results.Json(accounts, jsonOptions);
        })
        .WithName("DiscoverBrokerageSyncAccounts")
        .WithTags("Fund Accounts")
        .RequirePermission(UserPermission.ViewTrades)
        .Produces<IReadOnlyList<WorkstationBrokerageAccountDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet(Meridian.Contracts.Api.UiApiRoutes.FundAccountBrokerageSyncDiscovery, async (HttpContext context) =>
        {
            if (!HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var discovery = await sync.DiscoverAccountDiagnosticsAsync(
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct),
                    ct: context.RequestAborted,
                    tenantId: owner.TenantId, companyId: owner.CompanyId)
                .ConfigureAwait(false);
            return Results.Json(discovery, jsonOptions);
        })
        .WithName("GetBrokerageSyncDiscovery")
        .WithTags("Fund Accounts")
        .RequirePermission(UserPermission.ViewTrades)
        .Produces<BrokerageAccountDiscoveryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet("/api/portfolio/household", async (string? provider, Guid? fundAccountId, HttpContext context) =>
        {
            if (!HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var household = await sync.GetHouseholdAsync(
                    provider,
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct, fundAccountId),
                    ct: context.RequestAborted, passportTenantId: tenant.TenantId, passportCompanyId: tenant.CompanyId)
                .ConfigureAwait(false);
            return Results.Json(household, jsonOptions);
        })
        .WithName("GetBrokerageHouseholdPortfolio").RequirePermission(UserPermission.ViewTrades)
        .Produces<BrokerageHouseholdPortfolioDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet(Meridian.Contracts.Api.UiApiRoutes.PortfolioBrokerReportedAccounts, async (HttpContext context) =>
        {
            if (!HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var states = await sync.GetReportedAccountStatesAsync(
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(states, jsonOptions);
        })
        .WithName("GetBrokerReportedAccountStates").RequirePermission(UserPermission.ViewTrades)
        .WithDescription("Returns what each linked broker last reported about its account (status, permissions, blocks, headline balances) from retained sync views. No broker is contacted.")
        .Produces<BrokerReportedAccountStateDto[]>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet(Meridian.Contracts.Api.UiApiRoutes.PortfolioBrokerFinancingCapacity, async (HttpContext context) =>
        {
            if (!HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var states = await sync.GetReportedAccountStatesAsync(
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct),
                    context.RequestAborted)
                .ConfigureAwait(false);
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            return Results.Json(BrokerFinancingCapacity.Build(states, clock.GetUtcNow(), sync.StaleAfter), jsonOptions);
        })
        .WithName("GetBrokerFinancingCapacity").RequirePermission(UserPermission.ViewTrades)
        .WithDescription("Returns each linked broker account's last reported borrowing, cash and margin room, with borrowing totalled per environment and currency. Retained sync views only; no broker is contacted, nothing is converted and nothing is authorized.")
        .Produces<BrokerFinancingCapacityDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet(Meridian.Contracts.Api.UiApiRoutes.PortfolioBrokerAccountChanges, async (HttpContext context) =>
        {
            if (!HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var log = await sync.GetAccountChangeLogAsync(
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct),
                    clock.GetUtcNow(),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(log, jsonOptions);
        })
        .WithName("GetBrokerAccountChanges").RequirePermission(UserPermission.ViewTrades)
        .WithDescription("Returns what changed in each linked broker account's reported permissions, restrictions, reported figures and margin condition between retained syncs, newest first. Retained sync evidence only; no broker is contacted and nothing is authorized or blocked.")
        .Produces<BrokerAccountChangeLogDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet(Meridian.Contracts.Api.UiApiRoutes.ProviderRoutingConnectionEntitlements, async (HttpContext context) =>
        {
            // The report joins connection configuration with broker-reported account state, so the
            // caller needs the permission for each and sees only the fund accounts it may see.
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ManageCredentials) || !HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!tenant.HasTenantScope)
                return EndpointHelpers.Forbidden();

            var capabilities = context.RequestServices
                .GetService<Meridian.Application.ProviderRouting.ProviderConnectionCapabilityService>();
            var sync = ResolveBrokerageSyncService(context);
            if (capabilities is null || sync is null)
                return BrokerageSyncUnavailable();

            var reports = await capabilities.GetReportsForTenantAsync(tenant.TenantId!, context.RequestAborted).ConfigureAwait(false);
            var states = await sync.GetReportedAccountStatesAsync(
                    (fundAccountIds, ct) => ResolveAccessibleBrokerageFundAccountsAsync(fundAccountIds, context, ct),
                    context.RequestAborted)
                .ConfigureAwait(false);
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var result = Meridian.Application.ProviderRouting.ProviderConnectionEntitlementReportBuilder.Build(
                reports, states, clock.GetUtcNow(), sync.StaleAfter,
                report => Meridian.Application.ProviderRouting.ProviderHistoricalAccessVerdict.Read(
                    Meridian.Infrastructure.Adapters.Core.ProviderHistoricalAccessLog.Shared, tenant.TenantId!, report.ProviderFamilyId, report.ConnectionId));
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetProviderRoutingConnectionEntitlements").RequirePermission(UserPermission.ManageCredentials)
        .WithDescription("Returns, for each connection the tenant owns, what its adapter declares, what configuration would route, and what the institution last reported about the linked accounts (blocks, permissions), and whether the vendor last answered or refused historical requests made with the connection's own key. Retained evidence only; no institution is contacted and nothing is authorized.")
        .Produces<Meridian.Contracts.Api.ProviderConnectionEntitlementReportDto[]>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet("/api/fund-accounts/{accountId:guid}/brokerage-sync/status", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var status = await sync.GetStatusAsync(accountId, context.RequestAborted, owner.TenantId, owner.CompanyId).ConfigureAwait(false);
            return Results.Json(status, jsonOptions);
        })
        .WithName("GetAccountBrokerageSyncStatus").WithTags("Fund Accounts").RequirePermission(UserPermission.ViewTrades)
        .Produces<WorkstationBrokerageSyncStatusDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented);

        group.MapPost("/{accountId:guid}/brokerage-sync/link", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context, requireWriteAccess: true).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var request = await ReadBrokerageLinkRequestAsync(context, jsonOptions).ConfigureAwait(false);
            if (request is null)
                return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);

            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var link = await sync.LinkAccountAsync(accountId, request, context.RequestAborted,
                owner.TenantId, owner.CompanyId).ConfigureAwait(false);
            return link is null
                ? Results.Problem("Fund account or brokerage account link is invalid.", statusCode: StatusCodes.Status400BadRequest)
                : Results.Json(link, jsonOptions, statusCode: StatusCodes.Status201Created);
        })
        .WithName("LinkAccountBrokerageSync").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Accepts<BrokerageAccountLinkRequestDto>("application/json")
        .Produces<WorkstationBrokerageAccountLinkDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status501NotImplemented);

        group.MapGet("/{accountId:guid}/brokerage-sync/link/history", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var history = await sync.GetLinkHistoryAsync(accountId, context.RequestAborted, owner.TenantId, owner.CompanyId).ConfigureAwait(false);
            return history is null
                ? Results.NotFound()
                : Results.Json(history, jsonOptions);
        })
        .WithName("GetAccountBrokerageLinkHistory").RequirePermission(UserPermission.ViewTrades)
        .Produces<BrokerageAccountLinkHistoryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status501NotImplemented);

        group.MapPost("/{accountId:guid}/brokerage-sync/run", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context, requireWriteAccess: true).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var request = await ReadBrokerageSyncRequestAsync(context, jsonOptions).ConfigureAwait(false)
                ?? new WorkstationBrokerageSyncRunRequestDto();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var status = await sync.RunSyncAsync(accountId, request, context.RequestAborted, tenant.TenantId, tenant.CompanyId).ConfigureAwait(false);
            return Results.Json(status, jsonOptions);
        })
        .WithName("RunAccountBrokerageSync").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Accepts<WorkstationBrokerageSyncRunRequestDto>("application/json")
        .Produces<WorkstationBrokerageSyncStatusDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapGet("/api/fund-accounts/{accountId:guid}/brokerage-sync/positions", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var positions = await sync.GetPositionsAsync(accountId, context.RequestAborted, owner.TenantId, owner.CompanyId).ConfigureAwait(false);
            return Results.Json(positions, jsonOptions);
        })
        .WithName("GetAccountBrokerageSyncPositions").WithTags("Fund Accounts").RequirePermission(UserPermission.ViewTrades)
        .Produces<IReadOnlyList<FundAccountBrokeragePositionDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapGet("/api/fund-accounts/{accountId:guid}/brokerage-sync/contract-multipliers", async (Guid accountId, HttpContext context) =>
        {
            if ((!EndpointAuthorization.HasPermission(context, UserPermission.ViewSecurityMaster)
                && !EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster))
                || !await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            var terms = context.RequestServices.GetService<ISecurityTermsValidTimeReader>();
            if (sync is null || context.RequestServices.GetService<ISecurityMasterQueryService>() is not IRecordedIdentifierBatchReader master
                || terms is null)
                return Results.Problem("Contract review requires brokerage sync and Security Master history.",
                    statusCode: StatusCodes.Status501NotImplemented);

            BrokerageContractReviewDto? review;
            try
            {
                review = await sync.ReviewContractMultipliersAsync(accountId, master, terms, context.RequestAborted).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                return Results.Problem("Consistent Security Master history is unavailable.", statusCode: StatusCodes.Status501NotImplemented);
            }
            return review is null
                ? Results.Problem("Sync this account to obtain a current, complete broker snapshot for its active link.",
                    statusCode: StatusCodes.Status409Conflict)
                : Results.Json(review, jsonOptions);
        })
        .WithName("ReviewAccountBrokerageContractMultipliers").WithTags("Fund Accounts").RequirePermission(UserPermission.ViewTrades)
        .Produces<BrokerageContractReviewDto>()
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapGet("/api/fund-accounts/{accountId:guid}/brokerage-sync/activity", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            var owner = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var view = await sync.GetActivityAsync(accountId, context.RequestAborted, owner.TenantId, owner.CompanyId).ConfigureAwait(false);
            return view is null
                ? Results.NotFound()
                : Results.Json(view with { AccountAliasDigests = null, CashHistoryChecksum = null }, jsonOptions);
        })
        .WithName("GetAccountBrokerageSyncActivity").WithTags("Fund Accounts").RequirePermission(UserPermission.ViewTrades)
        .Produces<FundAccountBrokerageSyncActivityDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status501NotImplemented);

        group.MapPost("/{accountId:guid}/brokerage-sync/reconcile-ledger", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context, requireWriteAccess: true).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var reconciliation = ResolveProviderLedgerReconciliationService(context);
            if (reconciliation is null)
                return ProviderLedgerReconciliationUnavailable();

            var request = await ReadProviderLedgerReconciliationRequestAsync(context, jsonOptions).ConfigureAwait(false)
                ?? new ProviderLedgerReconciliationRequestDto();
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.Unauthorized();
            }
            if (request.SignedOffBreakKeys is { Count: > 0 } || !string.IsNullOrWhiteSpace(request.SignedOffBy))
            {
                return Results.Problem(
                    "Reconciliation sign-off cannot be asserted by this request. Use the governed reconciliation casework action with retained approval evidence.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var serverBoundRequest = request with
            {
                RequestedBy = actor.Trim(),
                SignedOffBreakKeys = [],
                SignedOffBy = null
            };
            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var accessScope = new ReconciliationBreakQueueScope(
                tenantContext.TenantId!,
                tenantContext.CompanyId!);
            var detail = await reconciliation
                .RunAsync(accountId, accessScope, serverBoundRequest, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(detail, jsonOptions);
        })
        .WithName("RunProviderLedgerReconciliation").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Accepts<ProviderLedgerReconciliationRequestDto>("application/json")
        .Produces<ProviderLedgerReconciliationDetailDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        app.MapGet("/api/fund-accounts/{accountId:guid}/brokerage-sync/reconciliation/latest", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var reconciliation = ResolveProviderLedgerReconciliationService(context);
            if (reconciliation is null)
                return ProviderLedgerReconciliationUnavailable();

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var accessScope = new ReconciliationBreakQueueScope(
                tenantContext.TenantId!,
                tenantContext.CompanyId!);
            var detail = await reconciliation
                .GetLatestAsync(accountId, accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return detail is null
                ? Results.NotFound()
                : Results.Json(detail, jsonOptions);
        })
        .WithName("GetLatestProviderLedgerReconciliation").WithTags("Fund Accounts").RequirePermission(UserPermission.ViewTrades)
        .Produces<ProviderLedgerReconciliationDetailDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet("/{accountId:guid}/close-readiness", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var closeReadiness = ResolveFundAccountCloseReadinessService(context);
            if (closeReadiness is null)
                return FundAccountCloseReadinessUnavailable();

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var accessScope = new ReconciliationBreakQueueScope(
                tenantContext.TenantId!,
                tenantContext.CompanyId!);
            var result = await closeReadiness
                .GetAsync(accountId, accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return result is null
                ? Results.NotFound()
                : Results.Json(result, jsonOptions);
        })
        .WithName("GetFundAccountCloseReadiness").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<FundAccountCloseReadinessDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet("/{accountId:guid}/performance", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            if (!TryReadCashWindow(context.Request.Query, out var from, out var to))
                return Results.BadRequest("Use ordered UTC dates in yyyy-MM-dd format with a representable following day.");
            var performance = await sync.GetPerformanceAsync(accountId, from, to, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(performance, jsonOptions);
        })
        .WithName("GetAccountBrokeragePerformance").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<BrokeragePortfolioPerformanceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status501NotImplemented);

        group.MapGet("/{accountId:guid}/value-bridge", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            if (!TryReadCashWindow(context.Request.Query, out var from, out var to))
                return Results.BadRequest("Use ordered UTC dates in yyyy-MM-dd format with a representable following day.");
            var bridge = await sync.GetValueBridgeAsync(accountId, from, to, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(bridge, jsonOptions);
        })
        .WithName("GetAccountBrokerageValueBridge").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .WithDescription("Explains the change in a linked account's value between two recorded balance dates from retained cash activity. No broker is contacted.")
        .Produces<BrokerageValueBridgeDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status501NotImplemented);

        group.MapGet("/{accountId:guid}/cash-flow", async (Guid accountId, HttpContext context) =>
        {
            if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var sync = ResolveBrokerageSyncService(context);
            if (sync is null)
                return BrokerageSyncUnavailable();

            if (!TryReadCashWindow(context.Request.Query, out var from, out var to))
                return Results.BadRequest("Use ordered UTC dates in yyyy-MM-dd format with a representable following day.");
            var cashFlow = await sync.GetCashFlowAsync(accountId, from, to, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(cashFlow, jsonOptions);
        })
        .WithName("GetAccountBrokerageCashFlow").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<BrokerageCashFlowSummaryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status501NotImplemented);

        // ── Balance snapshots ─────────────────────────────────────────────────

        group.MapPost("/{accountId:guid}/balance-snapshots", async (Guid accountId, JsonElement body, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            var request = JsonSerializer.Deserialize(body.GetRawText(), FundStructureContractsJsonContext.Default.RecordAccountBalanceSnapshotRequest);
            if (request is null)
                return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);
            if (request.AccountId != accountId)
                return AccountRouteMismatch();
            var source = request.Source?.Trim();
            if (string.Equals(source, BankBalanceEvidence.ValidatedPlaidSource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, BankBalanceEvidence.ValidatedPlaidTestSource, StringComparison.OrdinalIgnoreCase))
                return Results.Problem("This balance source is reserved for validated provider ingestion.", statusCode: StatusCodes.Status400BadRequest);
            if (ObservedBalanceSource.IsObserved(source))
                return Results.Problem("This balance source is reserved for a reviewed read-only balance.", statusCode: StatusCodes.Status400BadRequest);
            // Only provider ingestion can say when an institution updated a balance or when it was read.
            request = request with { ProviderBalanceAt = null, FetchedAt = null };

            try
            {
                var result = await service.RecordBalanceSnapshotAsync(request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (AccountStatusPolicyException ex)
            {
                return StatusPolicyConflict(ex);
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        })
        .WithName("RecordAccountBalanceSnapshot").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountBalanceSnapshotDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest);

        group.MapGet("/{accountId:guid}/balance-snapshots", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var q = context.Request.Query;
            DateOnly? from = DateOnly.TryParse(q["from"], out var f) ? f : null;
            DateOnly? to = DateOnly.TryParse(q["to"], out var t) ? t : null;

            var results = await queryService.GetBalanceTimelineAsync(accountId, from, to, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(results, jsonOptions);
        })
        .WithName("GetAccountBalanceHistory").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<AccountBalanceSnapshotDto>>(StatusCodes.Status200OK);

        group.MapGet("/{accountId:guid}/balance-snapshots/latest", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var result = await queryService.GetLatestBalanceSnapshotAsync(accountId, context.RequestAborted).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
        })
        .WithName("GetLatestAccountBalanceSnapshot").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountBalanceSnapshotDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        // ── Sync history and readiness ───────────────────────────────────────

        group.MapGet("/{accountId:guid}/sync-history", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var capability = context.Request.Query["capability"].FirstOrDefault();
            var results = await queryService.GetSyncHistoryAsync(accountId, capability, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(results, jsonOptions);
        })
        .WithName("GetAccountSyncHistory").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<AccountSyncHistoryEntryDto>>(StatusCodes.Status200OK);

        group.MapGet("/{accountId:guid}/readiness", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var result = await queryService.GetReadinessAsync(accountId, context.RequestAborted).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
        })
        .WithName("GetAccountReadiness").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountReadinessSnapshotDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        // ── Statement ingestion ───────────────────────────────────────────────

        group.MapPost("/{accountId:guid}/custodian-statements", async (Guid accountId, JsonElement body, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            try
            {
                var request = JsonSerializer.Deserialize(body.GetRawText(), FundStructureContractsJsonContext.Default.IngestCustodianStatementRequest);
                if (request is null)
                    return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);
                if (request.AccountId != accountId || request.Lines is null
                    || request.Lines.Any(line => line is null || line.AccountId != accountId))
                    return AccountRouteMismatch();

                var result = await service.IngestCustodianStatementAsync(request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (AccountStatusPolicyException ex)
            {
                return StatusPolicyConflict(ex);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        })
        .WithName("IngestCustodianStatement").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<CustodianStatementBatchDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest);

        group.MapGet("/{accountId:guid}/custodian-positions", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            if (!DateOnly.TryParse(context.Request.Query["asOfDate"], out var asOfDate))
                return Results.Problem("'asOfDate' query parameter is required (YYYY-MM-DD).", statusCode: StatusCodes.Status400BadRequest);

            var results = await queryService.GetCustodianPositionsAsync(accountId, asOfDate, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(results, jsonOptions);
        })
        .WithName("GetCustodianPositions").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<CustodianPositionLineDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest);

        group.MapPost("/{accountId:guid}/bank-statements", async (Guid accountId, JsonElement body, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            try
            {
                var request = JsonSerializer.Deserialize(body.GetRawText(), FundStructureContractsJsonContext.Default.IngestBankStatementRequest);
                if (request is null)
                    return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);
                if (request.AccountId != accountId || request.Lines is null
                    || request.Lines.Any(line => line is null || line.AccountId != accountId))
                    return AccountRouteMismatch();

                var result = await service.IngestBankStatementAsync(request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (AccountStatusPolicyException ex)
            {
                return StatusPolicyConflict(ex);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        })
        .WithName("IngestBankStatement").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<BankStatementBatchDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest);

        group.MapGet("/{accountId:guid}/bank-statement-lines", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var q = context.Request.Query;
            DateOnly? from = DateOnly.TryParse(q["from"], out var f) ? f : null;
            DateOnly? to = DateOnly.TryParse(q["to"], out var t) ? t : null;

            var results = await queryService.GetBankStatementLinesAsync(accountId, from, to, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(results, jsonOptions);
        })
        .WithName("GetBankStatementLines").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<BankStatementLineDto>>(StatusCodes.Status200OK);

        group.MapGet("/{accountId:guid}/bank-balance-review", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
                return scopeGuard;

            var query = ResolveQueryService(context);
            if (query is null)
                return ServiceUnavailable();

            var ct = context.RequestAborted;
            var account = await query.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            if (account is null)
                return Results.NotFound();
            if (account.AccountType != AccountTypeDto.Bank)
                return Results.Text("null", "application/json");

            var reviewDate = DateOnly.FromDateTime(DateTime.UtcNow);
            var snapshot = await query.GetLatestBalanceSnapshotAsync(accountId, ct).ConfigureAwait(false);
            if (snapshot?.AsOfDate > reviewDate)
            {
                var history = await query.GetBalanceTimelineAsync(accountId, null, reviewDate, ct).ConfigureAwait(false);
                snapshot = BankBalanceEvidence.LatestEligibleSnapshot(history, reviewDate);
            }
            var evidence = await query.GetBankStatementEvidenceAsync(accountId,
                new BankStatementEvidenceScope.Review(snapshot?.AsOfDate, reviewDate, account.BaseCurrency), ct).ConfigureAwait(false);
            return Results.Json(BankBalanceEvidence.Build(account, snapshot, evidence.Lines, reviewDate), jsonOptions);
        })
        .WithName("GetFundAccountBankBalanceReview").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<BankBalanceReviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        // ── Reconciliation ────────────────────────────────────────────────────

        group.MapPost("/{accountId:guid}/reconcile", async (Guid accountId, JsonElement body, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var service = ResolveManagementService(context);
            if (service is null)
                return ServiceUnavailable();

            var request = JsonSerializer.Deserialize(body.GetRawText(), FundStructureContractsJsonContext.Default.ReconcileAccountRequest);
            if (request is null)
                return Results.Problem("Request body is required.", statusCode: StatusCodes.Status400BadRequest);
            if (request.AccountId != accountId)
                return AccountRouteMismatch();

            var result = await service.ReconcileAccountAsync(request, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions, statusCode: StatusCodes.Status201Created);
        })
        .WithName("ReconcileFundAccount").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<AccountReconciliationRunDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest);

        group.MapGet("/{accountId:guid}/reconciliation-runs", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var results = await queryService.GetReconciliationRunsAsync(accountId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(results, jsonOptions);
        })
        .WithName("GetAccountReconciliationRuns").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<AccountReconciliationRunDto>>(StatusCodes.Status200OK);


        group.MapGet("/{accountId:guid}/reconciliation-queue-status", async (Guid accountId, HttpContext context) =>
        {
            var scopeGuard = await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var runs = await queryService.GetReconciliationRunsAsync(accountId, context.RequestAborted).ConfigureAwait(false);
            var latestRun = runs.OrderByDescending(run => run.AsOfDate).ThenByDescending(run => run.RequestedAt).FirstOrDefault();
            var results = await queryService.GetReconciliationResultsForAccountsAsync([accountId], ct: context.RequestAborted)
                .ConfigureAwait(false);
            var activeBreaks = results.Where(result => result.IsOpenBreak).ToArray();
            var unresolvedBreaks = activeBreaks.Length;
            var latestResults = latestRun is null ? [] : results.Where(result => result.ReconciliationRunId == latestRun.ReconciliationRunId).ToArray();
            var verified = latestResults.Length > 0 && latestResults.All(result => result.IsMatch);
            var signOffReady = unresolvedBreaks == 0 && verified;
            var evidenceRuns = activeBreaks.Select(result => result.ReconciliationRunId)
                .Concat(latestRun is null ? [] : new[] { latestRun.ReconciliationRunId }).Distinct();

            var payload = new ReconciliationQueueAccountStatusDto(
                AccountId: accountId,
                AccountCode: latestRun?.AccountId.ToString("D") ?? "unknown",
                QueueState: unresolvedBreaks > 0 ? "Blocked" : signOffReady ? "Ready" : "Unverified",
                UnresolvedBreakCount: unresolvedBreaks,
                SignOffReady: signOffReady,
                NextBestAction: unresolvedBreaks > 0 ? "Resolve unresolved breaks before sign-off."
                    : signOffReady ? "Proceed with operator sign-off." : "Supply independent reconciliation evidence before sign-off.",
                BlockerReason: unresolvedBreaks > 0 ? "One or more unresolved reconciliation breaks remain."
                    : signOffReady ? "None" : "Latest reconciliation lacks verified matching evidence.",
                EvidenceLinks: evidenceRuns.Select(runId => $"/api/fund-accounts/reconciliation-runs/{runId}/results").ToArray());

            return Results.Json(payload, jsonOptions);
        })
        .WithName("GetAccountReconciliationQueueStatus").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<ReconciliationQueueAccountStatusDto>(StatusCodes.Status200OK);

        group.MapGet("/reconciliation-runs/{runId:guid}/results", async (Guid runId, HttpContext context) =>
        {
            var queryService = ResolveQueryService(context);
            if (queryService is null)
                return ServiceUnavailable();

            var scopeGuard = await RequireScopedReconciliationRunAccessAsync(runId, queryService, context).ConfigureAwait(false);
            if (scopeGuard is not null)
            {
                return scopeGuard;
            }

            var results = await queryService.GetReconciliationResultsAsync(runId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(results, jsonOptions);
        })
        .WithName("GetAccountReconciliationResults").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .Produces<IReadOnlyList<AccountReconciliationResultDto>>(StatusCodes.Status200OK);
    }

    private static IResult StatusPolicyConflict(AccountStatusPolicyException ex) => Results.Json(new
    {
        error = "account_status_policy_violation",
        status = ex.Status.ToString(),
        operation = ex.Operation,
        backfillAttempted = ex.BackfillAttempted,
        detail = ex.Message
    }, statusCode: StatusCodes.Status409Conflict);

    private static IResult AccountRouteMismatch() =>
        Results.Problem(
            "The accountId in the request body must match the accountId route value.",
            statusCode: StatusCodes.Status400BadRequest);

    private static IAccountManagementService? ResolveManagementService(HttpContext context) =>
        context.RequestServices.GetService<IAccountManagementService>()
        ?? context.RequestServices.GetService<IFundAccountService>() as IAccountManagementService;

    private static IAccountQueryService? ResolveQueryService(HttpContext context) =>
        context.RequestServices.GetService<IAccountQueryService>()
        ?? context.RequestServices.GetService<IFundAccountService>() as IAccountQueryService;

    private static BrokeragePortfolioSyncService? ResolveBrokerageSyncService(HttpContext context) =>
        context.RequestServices.GetService<BrokeragePortfolioSyncService>();

    private static ProviderLedgerReconciliationService? ResolveProviderLedgerReconciliationService(HttpContext context) =>
        context.RequestServices.GetService<ProviderLedgerReconciliationService>();

    private static FundAccountCloseReadinessService? ResolveFundAccountCloseReadinessService(HttpContext context) =>
        context.RequestServices.GetService<FundAccountCloseReadinessService>();

    private static Guid? TryParseGuidFilter(string? raw)
    {
        return Guid.TryParse(raw, out var parsed) ? parsed : null;
    }

    private static ValueTask<object?> RequireFundAccountAccess(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!EndpointAuthorization.TryGetPermissions(context.HttpContext, out _))
        {
            return ValueTask.FromResult<object?>(Results.Unauthorized());
        }

        if (EndpointAuthorization.HasAnyPermission(
                context.HttpContext,
                UserPermission.AdminMaintenance,
                UserPermission.ManageDirectLending))
        {
            return next(context);
        }

        return ValueTask.FromResult<object?>(EndpointHelpers.Forbidden());
    }

    private static async Task<IResult?> RequireScopedCreateAccountAccessAsync(
        CreateAccountRequest request,
        HttpContext context)
    {
        var scopes = new List<(AccessScopeKindDto Kind, Guid Id)>();
        if (request.FundId.HasValue)
        {
            scopes.Add((AccessScopeKindDto.Fund, request.FundId.Value));
        }

        if (request.SleeveId.HasValue)
        {
            scopes.Add((AccessScopeKindDto.Sleeve, request.SleeveId.Value));
        }

        if (request.VehicleId.HasValue)
        {
            scopes.Add((AccessScopeKindDto.Vehicle, request.VehicleId.Value));
        }

        if (request.EntityId.HasValue)
        {
            scopes.Add((AccessScopeKindDto.LegalEntity, request.EntityId.Value));
        }

        if (scopes.Count == 0)
        {
            return EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance)
                ? null
                : EndpointHelpers.Forbidden();
        }

        foreach (var scope in scopes)
        {
            var guard = await RequireScopedFundAccountAccessAsync(scope.Kind, scope.Id, context).ConfigureAwait(false);
            if (guard is not null)
            {
                return guard;
            }
        }

        return null;
    }

    private static async Task<IResult?> RequireScopedAccountQueryAccessAsync(
        Guid? accountId,
        Guid? fundId,
        Guid? entityId,
        HttpContext context)
    {
        if (accountId.HasValue)
        {
            return await RequireScopedAccountAccessAsync(accountId.Value, context).ConfigureAwait(false);
        }

        if (fundId.HasValue)
        {
            return await RequireScopedFundAccessAsync(fundId.Value, context).ConfigureAwait(false);
        }

        if (entityId.HasValue)
        {
            return await RequireScopedFundAccountAccessAsync(
                AccessScopeKindDto.LegalEntity,
                entityId.Value,
                context).ConfigureAwait(false);
        }

        return EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance)
            ? null
            : EndpointHelpers.Forbidden();
    }

    private static Task<IResult?> RequireScopedFundAccessAsync(Guid fundId, HttpContext context)
        => RequireScopedFundAccountAccessAsync(AccessScopeKindDto.Fund, fundId, context);

    private static Task<IResult?> RequireScopedAccountAccessAsync(Guid accountId, HttpContext context)
        => RequireScopedFundAccountAccessAsync(AccessScopeKindDto.Account, accountId, context);

    private static async Task<IResult?> RequireScopedReconciliationRunAccessAsync(
        Guid runId,
        IAccountQueryService queryService,
        HttpContext context)
    {
        var accounts = await queryService.ListAccountsAsync(null, null, null, context.RequestAborted).ConfigureAwait(false);
        foreach (var account in accounts)
        {
            var runs = await queryService.GetReconciliationRunsAsync(account.AccountId, context.RequestAborted).ConfigureAwait(false);
            if (runs.Any(run => run.ReconciliationRunId == runId))
            {
                return await RequireScopedAccountAccessAsync(account.AccountId, context).ConfigureAwait(false);
            }
        }

        return Results.NotFound();
    }

    private static async Task<IResult?> RequireScopedFundAccountAccessAsync(
        AccessScopeKindDto scopeKind,
        Guid scopeId,
        HttpContext context)
    {
        if (!EndpointAuthorization.TryGetPermissions(context, out _))
        {
            return Results.Unauthorized();
        }

        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
        {
            return null;
        }

        var allowed = await EndpointAuthorization.HasScopedPermissionAsync(
            context,
            UserPermission.ManageDirectLending,
            scopeKind,
            scopeId,
            context.RequestAborted).ConfigureAwait(false);

        return allowed ? null : EndpointHelpers.Forbidden();
    }

    private static IResult ServiceUnavailable() =>
        Results.Problem("Fund account service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

    private static IResult BrokerageSyncUnavailable() =>
        Results.Problem("Brokerage sync service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

    private static IResult ProviderLedgerReconciliationUnavailable() =>
        Results.Problem("Provider-ledger reconciliation service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

    private static IResult FundAccountCloseReadinessUnavailable() =>
        Results.Problem("Fund account close readiness service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

    private static bool HasBrokerageSyncAccess(HttpContext context)
        => EndpointAuthorization.HasPermission(context, UserPermission.ViewTrades);

    private static async Task<IReadOnlySet<Guid>> ResolveAccessibleBrokerageFundAccountsAsync(
        IReadOnlyCollection<Guid> candidateIds,
        HttpContext context,
        CancellationToken ct,
        Guid? requestedAccountId = null)
    {
        if (candidateIds.Count == 0 || !HasBrokerageSyncAccess(context))
        {
            return new HashSet<Guid>();
        }

        var queryService = ResolveQueryService(context);
        if (queryService is null)
        {
            return new HashSet<Guid>();
        }

        Guid[] existingIds;
        if (requestedAccountId is { } requested)
        {
            var account = candidateIds.Contains(requested)
                ? await queryService.GetAccountAsync(requested, ct).ConfigureAwait(false) : null;
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var registry = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
            var owner = account is { IsActive: true, FundId: { } fund } && registry is not null
                ? await registry.ResolveAsync(fund.ToString("D"), ct).ConfigureAwait(false) : null;
            if (account?.AccountId != requested || owner is null ||
                !string.Equals(owner.FundProfileId, account.FundId?.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                !owner.IsHeldBy(tenant.TenantId) ||
                !string.Equals(owner.CompanyId?.Trim(), tenant.CompanyId, StringComparison.OrdinalIgnoreCase))
            {
                return new HashSet<Guid>();
            }

            existingIds = [requested];
        }
        else
        {
            var candidateSet = candidateIds.ToHashSet();
            var accessible = new HashSet<Guid>();
            var visibility = new Dictionary<Guid, bool>();
            foreach (var account in await queryService.ListAccountsAsync(null, null, null, ct).ConfigureAwait(false))
            {
                if (!candidateSet.Contains(account.AccountId))
                    continue;
                if (account.FundId is { } fund)
                {
                    if (!visibility.TryGetValue(fund, out var visible))
                    {
                        visible = await IsBrokerageFundVisibleAsync(context, fund, ct).ConfigureAwait(false);
                        visibility.Add(fund, visible);
                    }
                    if (!visible)
                        continue;
                }
                accessible.Add(account.AccountId);
            }
            existingIds = accessible.ToArray();
        }
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
        {
            return existingIds.ToHashSet();
        }

        return await EndpointAuthorization.AuthorizeScopedManyAsync(
                context,
                UserPermission.ViewTrades,
                AccessScopeKindDto.Account,
                existingIds,
                ct)
            .ConfigureAwait(false);
    }

    internal static async Task<bool> CanAccessFundAccountBrokerageSyncAsync(
        Guid accountId,
        HttpContext context,
        bool requireWriteAccess = false)
    {
        if (!EndpointAuthorization.TryGetPermissions(context, out var permissions)
            || !permissions.HasFlag(UserPermission.ViewTrades))
        {
            return false;
        }

        if (requireWriteAccess
            && !permissions.HasFlag(UserPermission.ExecuteTrades)
            && !permissions.HasFlag(UserPermission.ManageOrders))
        {
            return false;
        }

        if (!EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
        {
            var requiredScopedPermission = requireWriteAccess
                ? (permissions.HasFlag(UserPermission.ExecuteTrades)
                    ? UserPermission.ExecuteTrades
                    : UserPermission.ManageOrders)
                : UserPermission.ViewTrades;
            if (!await EndpointAuthorization.HasScopedPermissionAsync(
                    context,
                    requiredScopedPermission,
                    AccessScopeKindDto.Account,
                    accountId,
                    context.RequestAborted).ConfigureAwait(false))
            {
                return false;
            }
        }

        var queryService = ResolveQueryService(context);
        if (queryService is null)
        {
            return false;
        }

        var account = await queryService.GetAccountAsync(accountId, context.RequestAborted).ConfigureAwait(false);
        return account is not null && account.AccountId == accountId
            && (account.FundId is not { } fund || await IsBrokerageFundVisibleAsync(context, fund, context.RequestAborted).ConfigureAwait(false));
    }

    // An account grant cannot override a fund already owned by another tenant. Use the registry's
    // read-only visibility rule without claiming unbound funds or changing account assignments.
    private static async Task<bool> IsBrokerageFundVisibleAsync(HttpContext context, Guid fund, CancellationToken ct)
    {
        if (context.RequestServices.GetService<IFundProfileTenancyRegistry>() is not { } registry)
            return true;
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return !string.IsNullOrWhiteSpace(tenant.TenantId)
            && await registry.IsAccessibleAsync(fund.ToString("D"), tenant.TenantId, tenant.CompanyId, ct).ConfigureAwait(false);
    }

    internal static bool TryReadCashWindow(IQueryCollection query, out DateOnly? from, out DateOnly? to)
    {
        static bool Read(IQueryCollection query, string name, out DateOnly? date)
        {
            date = null;
            if (!query.TryGetValue(name, out var values))
                return true;
            if (values.Count != 1 || !DateOnly.TryParseExact(values[0], "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed)
                || parsed == DateOnly.MaxValue)
                return false;
            date = parsed;
            return true;
        }

        to = null;
        return Read(query, "from", out from) && Read(query, "to", out to) && !(from > to);
    }

    private static async Task<WorkstationBrokerageSyncRunRequestDto?> ReadBrokerageSyncRequestAsync(
        HttpContext context,
        JsonSerializerOptions jsonOptions)
    {
        // A null Content-Length means the transport did not declare a length (for example,
        // chunked HTTP or TestServer), not that the request has no body. Only an explicit zero
        // is empty; otherwise deserialize so the operation's server-side guards see every field.
        if (context.Request.ContentLength == 0)
        {
            return null;
        }

        return await JsonSerializer.DeserializeAsync<WorkstationBrokerageSyncRunRequestDto>(
                context.Request.Body,
                jsonOptions,
                context.RequestAborted)
            .ConfigureAwait(false);
    }

    private static async Task<ProviderLedgerReconciliationRequestDto?> ReadProviderLedgerReconciliationRequestAsync(
        HttpContext context,
        JsonSerializerOptions jsonOptions)
    {
        if (context.Request.ContentLength == 0)
        {
            return null;
        }

        return await JsonSerializer.DeserializeAsync<ProviderLedgerReconciliationRequestDto>(
                context.Request.Body,
                jsonOptions,
                context.RequestAborted)
            .ConfigureAwait(false);
    }

    private static async Task<BrokerageAccountLinkRequestDto?> ReadBrokerageLinkRequestAsync(
        HttpContext context,
        JsonSerializerOptions jsonOptions)
    {
        if (context.Request.ContentLength == 0)
        {
            return null;
        }

        return await JsonSerializer.DeserializeAsync<BrokerageAccountLinkRequestDto>(
                context.Request.Body,
                jsonOptions,
                context.RequestAborted)
            .ConfigureAwait(false);
    }
}
