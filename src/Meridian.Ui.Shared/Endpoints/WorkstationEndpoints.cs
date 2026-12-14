using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Application.Monitoring;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Application.ProviderRouting;
using Meridian.DataIntegration.Monitoring;
using Meridian.Reporting;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Identity.Auth;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.StrategyEngine;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Collectors;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Instruments.AssetOperations;
using Meridian.QuantScript.Compilation;
using Meridian.Storage.Export;
using Meridian.Storage.Backfill;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Query;
using Meridian.Storage.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Contracts.Reconciliation;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ContractSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Endpoints for the desktop workstation API surface.
/// </summary>
public static partial class WorkstationEndpoints
{
    private const int MaxRunComparisonRequestIds = 10;
    private const int SecurityCoveragePreviewLimit = 5;
    private const int MaxOperatorInboxTokenLength = 256;
    private const string WorkstationStructuredXlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string WorkstationApiRoutePrefix = "/api/workstation";
    private const string PortfolioApiRoutePrefix = "/api/portfolio";
    public static void MapWorkstationEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("/api/workstation")
            .WithTags("Workstation")
            .RequireWorkstationTenantScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSession), async (HttpContext context) =>
        {
            return await BuildSessionPayloadAsync(context).ConfigureAwait(false);
        })
        .WithName("GetWorkstationSession").RequireAuthenticatedSessionOrScopedLocalOperatorRead();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearch), async (HttpContext context) =>
        {
            var payload = await BuildStrategyPayloadAsync(context).ConfigureAwait(false);
            return payload is null
                ? StrategyReadServiceUnavailable()
                : Results.Ok(payload);
        })
        .WithName("GetWorkstationResearch").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<WorkstationStrategyPayload>(200)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategy), async (HttpContext context) =>
        {
            var payload = await BuildStrategyPayloadAsync(context).ConfigureAwait(false);
            return payload is null
                ? StrategyReadServiceUnavailable()
                : Results.Ok(payload);
        })
        .WithName("GetWorkstationStrategy").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<WorkstationStrategyPayload>(200)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchBriefing), async (HttpContext context) =>
        {
            var briefing = await BuildStrategyBriefingAsync(context).ConfigureAwait(false);
            return briefing is null
                ? StrategyReadServiceUnavailable()
                : Results.Json(ToResearchBriefingDto(briefing), jsonOptions);
        })
        .WithName("GetWorkstationResearchBriefing").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<ResearchBriefingDto>(200)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBriefing), async (HttpContext context) =>
        {
            var briefing = await BuildStrategyBriefingAsync(context).ConfigureAwait(false);
            return briefing is null
                ? StrategyReadServiceUnavailable()
                : Results.Json(briefing, jsonOptions);
        })
        .WithName("GetWorkstationStrategyBriefing").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyBriefingDto>(200)
        .Produces(503);

        // Governed Security Master write surface lives under /api/security-master (not /api/workstation),
        // so it maps its own tenant-scoped group directly on the app.
        MapSecurityMasterWorkbenchEndpoints(app, jsonOptions);
        MapSecurityRateRepairEndpoints(app, jsonOptions);

        MapAssetMarketValuationEndpoints(group, jsonOptions);
        MapStreamEndpoints(group, jsonOptions);
        MapStrategyDesignerEndpoints(group, jsonOptions);
        MapStrategyBuilderEndpoints(group, jsonOptions);
        MapStrategyEngineEndpoints(group, jsonOptions);
        MapFeatureCapabilityEndpoints(group, jsonOptions);
        MapExtensibilityEndpoints(group, jsonOptions);
        MapCloseReadinessEndpoints(group, jsonOptions);
        MapFinancialRecordExplorerEndpoints(group, jsonOptions);
        MapRecordSearchEndpoint(group, jsonOptions);
        MapOperatorTriageEndpoints(group, jsonOptions);
        MapBookReceiptQueueEndpoints(group, jsonOptions);
        MapCloseChecklistHistoryEndpoints(group, jsonOptions);
        MapApprovalCollaborationEndpoints(group, jsonOptions);
        MapWorkstationChartEvidenceEndpoints(group, jsonOptions);
        MapRunLedgerQueryEndpoints(group);
        MapFamilyOfficeEndpoints(group);
        MapDataUploadEndpoints(group, jsonOptions);
        MapDataOperationsAssuranceEndpoints(group);
        MapStatementConnectorEndpoints(group, jsonOptions);
        MapStatementLineageEndpoints(group, jsonOptions);
        MapFinancingCostEndpoints(group, jsonOptions);
        MapMarginStressEndpoints(group, jsonOptions);
        MapCashTransferTraceEndpoints(group, jsonOptions);
        MapProviderIntegrationEndpoints(group, jsonOptions);
        MapIBResultEndpoints(group, jsonOptions);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowSummary), async (
            bool? hasOperatingContext,
            string? operatingContext,
            string? fundProfileId,
            string? fundAccountId,
            string? fundDisplayName,
            HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkstationWorkflowSummaryService>();
            if (service is null)
            {
                return Results.Problem("Workflow summary service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var summary = await service
                .GetAsync(
                    hasOperatingContext: hasOperatingContext ?? false,
                    operatingContextDisplayName: operatingContext,
                    fundProfileId: fundProfileId,
                    fundAccountId: fundAccountId,
                    fundDisplayName: fundDisplayName,
                    // The browser sends a fund account, not a fund profile, so the run load is not
                    // narrowed by the query alone. The resolved request tenant is what bounds it.
                    tenantId: HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId,
                    companyId: EndpointAuthorization.ResolveCompanyId(context),
                    ct: context.RequestAborted, readScope: WorkstationWorkflowReadScope.ForRequest(context))
                .ConfigureAwait(false);
            return Results.Json(summary, jsonOptions);
        })
        .WithName("GetWorkstationWorkflowSummary").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ViewStrategies, UserPermission.ManageStrategies, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageStorage, UserPermission.AdminMaintenance, UserPermission.ViewConfig, UserPermission.ModifyConfig)
        .Produces<OperatorWorkflowHomeSummary>(200)
        .Produces(403)
        .Produces(501)
        // Admission is the union of the projection's family sets, plus the permissions of every card the
        // projection adds unconditionally: reporting, portfolio and settings. Portfolio's ViewTrades and
        // reporting's pair are already family sets, but the settings card had no representative here, so
        // a ViewConfig-only operator was refused a summary the desktop lane composed for it in-process.
        // The ownership gate takes the same set (SEC-005 slice 3b) -- it skips its check for callers
        // lacking the permissions handed to it, so a wider declaration with a narrower gate would stop
        // checking fund ownership for exactly the callers the widening admitted.
        .RequireFundProfileTenantScope(UserPermission.ViewTrades, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ViewStrategies, UserPermission.ManageStrategies, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageStorage, UserPermission.AdminMaintenance, UserPermission.ViewConfig, UserPermission.ModifyConfig);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowLibrary), (HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkflowLibraryService>();
            if (service is null)
            {
                var fallback = new WorkflowLibraryService(WorkflowRegistry.CreateDefault());
                return Results.Json(fallback.GetLibrary(), jsonOptions);
            }

            return Results.Json(service.GetLibrary(), jsonOptions);
        })
        .WithName("GetWorkstationWorkflowLibrary").DeclareOpenRead("Static workflow catalog from WorkflowRegistry; carries no deployment, account or tenant state.")
        .Produces<WorkflowLibraryDto>(200);

        MapCollateralEndpoints(group, jsonOptions);
        MapOperatorScopePreferenceEndpoints(group, jsonOptions);
        MapOperatorPreferencesEndpoints(group, jsonOptions);
        MapLocalFirstWorkspaceEndpoints(group, jsonOptions);
        MapScopeOptionEndpoints(group, jsonOptions);
        MapOperatorSurfaceVisitEndpoints(group, jsonOptions);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowPresets), async (HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkflowPresetService>();
            if (service is null)
            {
                return Results.Problem("Workflow preset service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var library = await service.GetLibraryAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(library, jsonOptions);
        })
        .WithName("GetWorkstationWorkflowPresets").RequireAuthenticatedSessionOrScopedLocalOperatorRead()
        .Produces<WorkflowPresetLibraryDto>(200)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowPresets), async (WorkflowPresetSaveRequest request, HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkflowPresetService>();
            if (service is null)
            {
                return Results.Problem("Workflow preset service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            WorkflowPresetMutationResult result;
            try
            {
                result = await service.SaveAsync(request, context.RequestAborted).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            return result.Success
                ? Results.Json(result.Preset, jsonOptions)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithName("SaveWorkstationWorkflowPreset").RequireAuthenticatedSession()
        .Produces<WorkflowPresetDto>(200)
        .Produces(400)
        .Produces(501);

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowPresetById), async (
            string presetId,
            WorkflowPresetSaveRequest request,
            HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkflowPresetService>();
            if (service is null)
            {
                return Results.Problem("Workflow preset service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            WorkflowPresetMutationResult result;
            try
            {
                result = await service
                    .SaveAsync(request with { PresetId = presetId }, context.RequestAborted)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            return result.Success
                ? Results.Json(result.Preset, jsonOptions)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithName("UpdateWorkstationWorkflowPreset").RequireAuthenticatedSession()
        .Produces<WorkflowPresetDto>(200)
        .Produces(400)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowPresetPin), async (
            string presetId,
            WorkflowPresetPinRequest request,
            HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkflowPresetService>();
            if (service is null)
            {
                return Results.Problem("Workflow preset service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var result = await service.SetPinnedAsync(presetId, request.IsPinned, context.RequestAborted).ConfigureAwait(false);
            if (result.NotFound)
            {
                return Results.NotFound(new { error = result.Error });
            }

            return result.Success
                ? Results.Json(result.Preset, jsonOptions)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithName("PinWorkstationWorkflowPreset").RequireAuthenticatedSession()
        .Produces<WorkflowPresetDto>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowPresetUsed), async (string presetId, HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkflowPresetService>();
            if (service is null)
            {
                return Results.Problem("Workflow preset service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var result = await service.MarkUsedAsync(presetId, context.RequestAborted).ConfigureAwait(false);
            if (result.NotFound)
            {
                return Results.NotFound(new { error = result.Error });
            }

            return result.Success
                ? Results.Json(result.Preset, jsonOptions)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithName("MarkWorkstationWorkflowPresetUsed").RequireAuthenticatedSession()
        .Produces<WorkflowPresetDto>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationWorkflowPresetById), async (string presetId, HttpContext context) =>
        {
            var service = context.RequestServices.GetService<WorkflowPresetService>();
            if (service is null)
            {
                return Results.Problem("Workflow preset service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var deleted = await service.DeleteAsync(presetId, context.RequestAborted).ConfigureAwait(false);
            return deleted
                ? Results.NoContent()
                : Results.NotFound(new { error = $"Workflow preset '{presetId}' was not found." });
        })
        .WithName("DeleteWorkstationWorkflowPreset").RequireAuthenticatedSession()
        .Produces(204)
        .Produces(404)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationTrading), async (Guid? fundAccountId, HttpContext context) =>
        {
            if (!await CanReadTradingAccountAsync(fundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var payload = await BuildTradingPayloadAsync(context, fundAccountId).ConfigureAwait(false);
            return payload is null
                ? WorkstationServiceUnavailable(
                    "Trading data is unavailable: no execution portfolio state, order manager, or strategy run read service is registered.")
                : Results.Ok(payload);
        })
        .WithName("GetWorkstationTrading").RequirePermission(UserPermission.ViewTrades)
        .Produces<WorkstationTradingPayload>(200)
        .Produces(403)
        .Produces(503)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationTradingReadiness), async (Guid? fundAccountId, HttpContext context) =>
        {
            if (!await CanReadTradingAccountAsync(fundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var readiness = await GetTradingOperatorReadinessAsync(fundAccountId, context).ConfigureAwait(false);
            return Results.Json(readiness, jsonOptions);
        })
        .WithName("GetWorkstationTradingReadiness").RequirePermission(UserPermission.ViewTrades)
        .Produces<TradingOperatorReadinessDto>(200)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationTradingBrokerageRecovery), async (
            TradingBrokerageRecoveryRequestDto request, HttpContext context) =>
        {
            if (request.FundAccountId == Guid.Empty)
            {
                return Results.BadRequest(new { error = "Select a fund account before synchronizing broker state." });
            }

            if (!await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(
                    request.FundAccountId, context, requireWriteAccess: true).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            var sync = context.RequestServices.GetService<LiveBrokeragePortfolioSyncService>();
            var links = context.RequestServices.GetService<BrokeragePortfolioSyncService>();
            if (sync is null || links is null)
            {
                return WorkstationServiceUnavailable("Brokerage portfolio recovery is unavailable.");
            }

            var link = await links.GetStatusAsync(request.FundAccountId, context.RequestAborted).ConfigureAwait(false);
            if (!link.IsLinked || !string.Equals(link.ProviderId, "alpaca", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(link.ExternalAccountId))
            {
                return Results.Conflict(new { error = "Link this account to the active Alpaca brokerage account before recovery." });
            }

            await sync.SynchronizeAsync(request.FundAccountId, link.ExternalAccountId, context.RequestAborted)
                .ConfigureAwait(false);
            var readiness = await GetTradingOperatorReadinessAsync(request.FundAccountId, context).ConfigureAwait(false);
            return Results.Json(readiness, jsonOptions);
        })
        .WithName("SynchronizeTradingBrokerageRecovery")
        .RequireAnyPermission(UserPermission.ExecuteTrades, UserPermission.ManageOrders)
        .Produces<TradingOperatorReadinessDto>(200)
        .Produces(400)
        .Produces(403)
        .Produces(409)
        .Produces(503)
        .RequireWorkstationTenantCompanyScope();


        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationOperatorInbox), async (Guid? fundAccountId, HttpContext context) =>
        {
            if (!await CanReadTradingAccountAsync(fundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var inbox = await BuildOperatorInboxAsync(fundAccountId, context).ConfigureAwait(false);
            return Results.Json(inbox, jsonOptions);
        })
        .WithName("GetWorkstationOperatorInbox").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewStrategies, UserPermission.ManageStrategies, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<OperatorInboxDto>(200)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();

        // A3: one count per quantity for every screen. The route admits the union of the three source
        // routes' permissions; each count is then gated by its own source's permission.
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationCrossScreenCounts), async (Guid? fundAccountId, HttpContext context) =>
        {
            var counts = await BuildCrossScreenCountsAsync(fundAccountId, context).ConfigureAwait(false);
            return Results.Json(counts, jsonOptions);
        })
        .WithName("GetWorkstationCrossScreenCounts").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageStorage, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<WorkstationCrossScreenCountsDto>(200)
        .RequireWorkstationTenantCompanyScope();

        // UX Phase A: one definition per headline figure, read by the browser and WPF workstations.
        // The catalog describes figures, not data, so any workstation reader may load it.
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationKpiDefinitions), () => Results.Json(WorkstationKpiDefinitions.Catalog, jsonOptions))
        .WithName("GetWorkstationKpiDefinitions").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewStrategies, UserPermission.ManageStrategies, UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageStorage, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<WorkstationKpiDefinitionsDto>(200);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationDataOperations), async (HttpContext context) =>
        {
            var payload = await BuildDataPayloadAsync(context).ConfigureAwait(false);
            return payload is null
                ? DataReadServicesUnavailable()
                : Results.Ok(payload);
        })
        .WithName("GetWorkstationDataOperations").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageStorage)
        .Produces<WorkstationDataPayload>(200)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationData), async (HttpContext context) =>
        {
            var payload = await BuildDataPayloadAsync(context).ConfigureAwait(false);
            return payload is null
                ? DataReadServicesUnavailable()
                : Results.Ok(payload);
        })
        .WithName("GetWorkstationData").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageStorage)
        .Produces<WorkstationDataPayload>(200)
        .Produces(503);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationDataQuery), async (DataQueryRequest request, HttpContext context) =>
        {
            var queryService = context.RequestServices.GetService<DuckDbQueryService>();
            if (queryService is null)
            {
                return Results.Problem(
                    "The data query service is not available.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var options = context.RequestServices
                .GetService<IOptionsMonitor<DataQueryOptions>>()?.CurrentValue
                ?? new DataQueryOptions();
            if (!options.Enabled)
            {
                return Results.Problem(
                    "The data query workbench is disabled.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            // Guard violations and SQL errors are part of the result payload (Success=false)
            // so the workbench can render them inline without parsing problem responses.
            var result = await ExecuteRetainedWorkstationQueryAsync(queryService, request.Sql, options, context)
                .ConfigureAwait(false);
            return Results.Ok(result);
        })
        .WithName("PostWorkstationDataQuery").RequirePermission(UserPermission.ViewHistoricalData).DeclareNonMutating("SqlStatementGuard admits one SELECT-family statement with no embedded semicolon and a blocked-keyword list, so this is a read whose query does not fit in a URL.")
        .Produces<DataQueryResult>(200)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationDataReplacementCost), (HttpContext context) =>
        {
            var estimate = TryBuildDataReplacementCostEstimate(context);
            return estimate is null
                ? Results.Problem(
                    "Storage catalog is not available.",
                    statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(estimate);
        })
        .WithName("GetWorkstationDataReplacementCost").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.ViewDiagnostics, UserPermission.ManageStorage)
        .Produces<DataReplacementCostEstimate>(200)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationGovernance), async (HttpContext context) =>
        {
            var payload = await BuildAccountingPayloadAsync(context).ConfigureAwait(false);
            return payload is null
                ? StrategyReadServiceUnavailable()
                : Results.Ok(payload);
        })
        .WithName("GetWorkstationGovernance").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<WorkstationAccountingPayload>(200)
        .Produces(503)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationAccounting), async (HttpContext context) =>
        {
            var payload = await BuildAccountingPayloadAsync(context).ConfigureAwait(false);
            return payload is null
                ? StrategyReadServiceUnavailable()
                : Results.Ok(payload);
        })
        .WithName("GetWorkstationAccounting").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<WorkstationAccountingPayload>(200)
        .Produces(503)
        .RequireWorkstationTenantCompanyScope();

        MapReportingAuthorityEndpoints(group, jsonOptions);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationPortfolio), async (HttpContext context) =>
        {
            var payload = await BuildPortfolioPayloadAsync(context).ConfigureAwait(false);
            return Results.Json(payload, jsonOptions);
        })
        .WithName("GetWorkstationPortfolio").RequirePermission(UserPermission.ViewTrades)
        .Produces<WorkstationPortfolioPayload>(200);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationPortfolioSummary), async (string? fundAccountId, string? strategyId, string? entity, HttpContext context) =>
        {
            var payload = await BuildPortfolioSummaryPayloadAsync(context, fundAccountId, strategyId, entity).ConfigureAwait(false);
            return Results.Json(payload, jsonOptions);
        })
        .WithName("GetWorkstationPortfolioSummary").RequirePermission(UserPermission.ViewTrades)
        .Produces<WorkstationPortfolioSummaryPayload>(200);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationPortfolioMultiAssetCoverage), async (string? fundAccountId, string? entity, string? assetClass, HttpContext context) =>
        {
            var payload = await BuildMultiAssetCoveragePayloadAsync(context, fundAccountId, entity, assetClass).ConfigureAwait(false);
            return Results.Json(payload, jsonOptions);
        })
        .WithName("GetWorkstationPortfolioMultiAssetCoverage").RequirePermission(UserPermission.ViewTrades)
        .Produces<MultiAssetCoverageSummaryDto>(200)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationAssetOperations), async (Guid securityId, HttpContext context) =>
        {
            var payload = await BuildAssetOperationsPayloadAsync(context, securityId).ConfigureAwait(false);
            return payload is null
                ? Results.NotFound()
                : Results.Json(payload, jsonOptions);
        })
        .WithName("GetWorkstationAssetOperations").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<AssetOperationsDetailDto>(200)
        .Produces(404);

        MapOperationsContinuityRecordEndpoints(group, jsonOptions);

        MapReconciliationRecordEndpoints(group, jsonOptions);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsLedger), async (string runId, DateTimeOffset? asOf, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var summary = asOf.HasValue
                ? await readService.GetLedgerSummaryAsync(runId, asOf.Value, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false)
                : await readService.GetLedgerSummaryAsync(runId, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return summary is null
                ? Results.NotFound()
                : Results.Json(summary, jsonOptions);
        })
        .WithName("GetRunLedger").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<LedgerSummary>(200)
        .Produces(404)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        MapRunLedgerExportEndpoint(group);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsContinuity), async (string runId, HttpContext context) =>
        {
            var continuityService = context.RequestServices.GetService<StrategyRunContinuityService>();
            if (continuityService is null)
            {
                return Results.Problem("Strategy run continuity service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var detail = await continuityService.GetRunContinuityAsync(
                    runId,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return detail is null
                ? Results.NotFound()
                : Results.Json(new StrategyRunContinuityDto(
                    detail.Run,
                    detail.Lineage,
                    detail.CashFlow,
                    detail.Reconciliation,
                    detail.ContinuityStatus), jsonOptions);
        })
        .WithName("GetRunContinuity").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyRunContinuityDto>(200)
        .Produces(404)
        .Produces(501)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsReviewPacket), async (string runId, Guid? fundAccountId, HttpContext context) =>
        {
            var reviewPacketService = context.RequestServices.GetService<StrategyRunReviewPacketService>();
            if (reviewPacketService is null)
            {
                return Results.Problem("Strategy run review packet service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (fundAccountId is { } selectedAccount &&
                !await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(selectedAccount, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var packet = await reviewPacketService.GetAsync(
                    runId,
                    ResolveStrategyRunReadScope(context),
                    fundAccountId,
                    context.RequestAborted)
                .ConfigureAwait(false);
            return packet is null
                ? Results.NotFound()
                : Results.Json(packet, jsonOptions);
        })
        .WithName("GetRunReviewPacket")
        .Produces<StrategyRunReviewPacketDto>(200)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsStrategyVersionDiff), async (string runId, string? againstRunId, HttpContext context) =>
        {
            var diffService = context.RequestServices.GetService<StrategyVersionDiffService>();
            if (diffService is null)
            {
                return Results.Problem("Strategy version comparison service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var diff = await diffService.GetAsync(
                    runId,
                    againstRunId,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return diff is null
                ? Results.NotFound()
                : Results.Json(diff, jsonOptions);
        })
        .WithName("GetRunStrategyVersionDiff")
        .Produces<StrategyVersionDiffDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsRevisionAssessment), async (string runId, string? againstRunId, HttpContext context) =>
        {
            var assessmentService = context.RequestServices.GetService<StrategyRevisionAssessmentService>();
            if (assessmentService is null)
            {
                return Results.Problem("Strategy revision assessment service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var assessment = await assessmentService.GetAsync(
                    runId,
                    againstRunId,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return assessment is null
                ? Results.NotFound()
                : Results.Json(assessment, jsonOptions);
        })
        .WithName("GetRunRevisionAssessment")
        .Produces<StrategyRevisionAssessmentDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsEquityCurve), async (string runId, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var curve = await readService.GetEquityCurveAsync(
                    runId,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return curve is null
                ? Results.NotFound()
                : Results.Json(curve, jsonOptions);
        })
        .WithName("GetRunEquityCurve").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<EquityCurveSummary>(200)
        .Produces(404)
        .Produces(501)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsFills), async (string runId, string? symbol, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var summary = await readService.GetFillsAsync(
                    runId,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            if (summary is null)
            {
                return Results.NotFound();
            }

            // Without retained rows there is nothing to filter, and counting the empty list would
            // report zero fills as fact; return the run-level totals with FillRowsRetained = false.
            if (!string.IsNullOrWhiteSpace(symbol) && summary.FillRowsRetained)
            {
                var filtered = summary with
                {
                    Fills = summary.Fills
                        .Where(f => string.Equals(f.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                        .ToArray(),
                    TotalFills = summary.Fills
                        .Count(f => string.Equals(f.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                };
                return Results.Json(filtered, jsonOptions);
            }

            return Results.Json(summary, jsonOptions);
        })
        .WithName("GetRunFills").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<RunFillSummary>(200)
        .Produces(404)
        .Produces(501)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsAttribution), async (string runId, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var attribution = await readService.GetAttributionAsync(
                    runId,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return attribution is null
                ? Results.NotFound()
                : Results.Json(attribution, jsonOptions);
        })
        .WithName("GetRunAttribution").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<RunAttributionSummary>(200)
        .Produces(404)
        .Produces(501)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsAttributionPeriodComparison), async (string runId, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var rawPeriodEnd = context.Request.Query["periodEnd"].FirstOrDefault();
            DateOnly? periodEnd = null;
            if (!string.IsNullOrWhiteSpace(rawPeriodEnd))
            {
                if (!DateOnly.TryParseExact(rawPeriodEnd, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
                {
                    return Results.Problem("periodEnd must be a date in yyyy-MM-dd form.", statusCode: StatusCodes.Status400BadRequest);
                }

                periodEnd = parsed;
            }

            var comparison = await readService.GetAttributionPeriodComparisonAsync(
                    runId,
                    periodEnd,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return comparison is null
                ? Results.NotFound()
                : Results.Json(comparison, jsonOptions);
        })
        .WithName("GetRunAttributionPeriodComparison").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<PeriodComparisonDto>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsLedgerTrialBalance), async (
            string runId,
            DateTimeOffset? asOf,
            string? accountType,
            string? fundId,
            string? entityId,
            string? sleeveId,
            string? strategyId,
            string? portfolioId,
            string? ledgerBookId,
            string? bookId,
            string? accountId,
            string? investorId,
            string? capitalAccountId,
            Guid? instrumentId,
            string? taxLotId,
            string? costCenterId,
            string? counterpartyId,
            string? organizationId,
            string? customerId,
            string? vendorId,
            string? projectId,
            HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var summary = asOf.HasValue
                ? await readService.GetLedgerSummaryAsync(runId, asOf.Value, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false)
                : await readService.GetLedgerSummaryAsync(runId, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            if (summary is null)
            {
                return Results.NotFound();
            }

            var lines = string.IsNullOrWhiteSpace(accountType)
                ? summary.TrialBalance
                : summary.TrialBalance
                    .Where(l => string.Equals(l.AccountType, accountType, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            var externalGlDimensions = BuildExternalGlDimensionFilter(context.Request.Query);
            lines = lines
                .Where(line => MatchesLedgerDimensionFilter(
                    line.Dimensions,
                    fundId,
                    entityId,
                    sleeveId,
                    strategyId,
                    portfolioId,
                    NormalizeOptional(ledgerBookId) ?? NormalizeOptional(bookId),
                    accountId,
                    investorId,
                    capitalAccountId,
                    instrumentId,
                    taxLotId,
                    costCenterId,
                    counterpartyId,
                    organizationId,
                    customerId,
                    vendorId,
                    projectId,
                    externalGlDimensions))
                .ToArray();
            return Results.Json(lines, jsonOptions);
        })
        .WithName("GetRunLedgerTrialBalance").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<LedgerTrialBalanceLine>>(200)
        .Produces(404)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsLedgerJournal), async (
            string runId,
            DateTimeOffset? asOf,
            DateTimeOffset? from,
            DateTimeOffset? to,
            string? fundId,
            string? entityId,
            string? sleeveId,
            string? strategyId,
            string? portfolioId,
            string? ledgerBookId,
            string? bookId,
            string? accountId,
            string? investorId,
            string? capitalAccountId,
            Guid? instrumentId,
            string? taxLotId,
            string? costCenterId,
            string? counterpartyId,
            string? organizationId,
            string? customerId,
            string? vendorId,
            string? projectId,
            HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var summary = asOf.HasValue
                ? await readService.GetLedgerSummaryAsync(runId, asOf.Value, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false)
                : await readService.GetLedgerSummaryAsync(runId, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            if (summary is null)
            {
                return Results.NotFound();
            }

            IEnumerable<LedgerJournalLine> entries = summary.Journal;
            if (from.HasValue)
            {
                entries = entries.Where(e => e.Timestamp >= from.Value);
            }

            if (to.HasValue)
            {
                entries = entries.Where(e => e.Timestamp <= to.Value);
            }

            var externalGlDimensions = BuildExternalGlDimensionFilter(context.Request.Query);
            entries = entries.Where(entry => MatchesLedgerDimensionFilter(
                entry.Dimensions,
                fundId,
                entityId,
                sleeveId,
                strategyId,
                portfolioId,
                NormalizeOptional(ledgerBookId) ?? NormalizeOptional(bookId),
                accountId,
                investorId,
                capitalAccountId,
                instrumentId,
                taxLotId,
                costCenterId,
                counterpartyId,
                organizationId,
                customerId,
                vendorId,
                projectId,
                externalGlDimensions));

            return Results.Json(entries.ToArray(), jsonOptions);
        })
        .WithName("GetRunLedgerJournal").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<LedgerJournalLine>>(200)
        .Produces(404)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        MapSecurityMasterReadEndpoints(group, jsonOptions);

        // --- Multi-run comparison and diff ---

        group.MapPost(WorkstationSubroute(UiApiRoutes.RunsCompare), async (RunComparisonRequest request, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }
            var comparisonService = context.RequestServices.GetService<StrategyRunComparisonService>()
                ?? new StrategyRunComparisonService(readService);

            if (request.RunIds is not { Count: >= 2 })
            {
                return Results.BadRequest(new { error = "At least two run IDs are required for comparison." });
            }

            if (request.RunIds.Count > MaxRunComparisonRequestIds)
            {
                return Results.BadRequest(new { error = $"A maximum of {MaxRunComparisonRequestIds} run IDs can be compared per request." });
            }

            var scope = ResolveStrategyRunReadScope(context);
            if (!await AreStrategyRunsAccessibleAsync(
                    readService,
                    request.RunIds,
                    scope,
                    context.RequestAborted)
                .ConfigureAwait(false))
            {
                return Results.NotFound(new { error = "One or more run IDs were not found." });
            }

            var comparison = await comparisonService.CompareRunsAsync(
                    request,
                    scope,
                    context.RequestAborted)
                .ConfigureAwait(false);
            if (request.Modes is { Count: > 0 })
            {
                var parsedModes = ParseModes(request.Modes);
                if (parsedModes is { Count: > 0 })
                {
                    var modeFilter = new HashSet<StrategyRunMode>(parsedModes);
                    comparison = comparison.Where(row => modeFilter.Contains(row.Mode)).ToArray();
                }
            }

            return Results.Json(comparison, jsonOptions);
        })
        .WithName("CompareRuns").DeclareNonMutating("Compares retained strategy runs and returns the comparison; the handler resolves the caller read scope, checks the runs are accessible, and calls StrategyRunComparisonService.CompareRunsAsync, which holds only StrategyRunReadService.").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyRunComparison>>(200)
        .Produces(400)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.RunsDiff), async (RunDiffRequest request, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }
            var comparisonService = context.RequestServices.GetService<StrategyRunComparisonService>()
                ?? new StrategyRunComparisonService(readService);
            var scope = ResolveStrategyRunReadScope(context);
            if (!await AreStrategyRunsAccessibleAsync(
                    readService,
                    [request.BaseRunId, request.TargetRunId],
                    scope,
                    context.RequestAborted)
                .ConfigureAwait(false))
            {
                return Results.NotFound(new { error = "One or both run IDs not found." });
            }

            var diff = await comparisonService.BuildDiffAsync(
                    request,
                    scope,
                    context.RequestAborted)
                .ConfigureAwait(false);
            if (diff is null)
            {
                return Results.NotFound(new { error = "One or both run IDs not found." });
            }

            return Results.Json(diff, jsonOptions);
        })
        .WithName("DiffRuns").DeclareNonMutating("Diffs two retained strategy runs and returns the result; same read path as CompareRuns, through StrategyRunComparisonService.BuildDiffAsync.").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyRunDiff>(200)
        .Produces(404)
        .Produces(501);

        app.MapGet(UiApiRoutes.StrategyRunsByStrategy, async (string strategyId, string? type, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            RunType? runType = null;
            if (!string.IsNullOrWhiteSpace(type) &&
                Enum.TryParse<RunType>(type, ignoreCase: true, out var parsed))
            {
                runType = parsed;
            }

            var runs = await readService.GetRunsAsync(
                    strategyId,
                    runType,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(runs, jsonOptions);
        })
        .WithName("GetStrategyRuns")
        .WithTags("Strategies")
        .Produces<IReadOnlyList<StrategyRunSummary>>(200)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunHistory), async (
            string? mode,
            StrategyRunStatus? status,
            string? strategyId,
            int? limit,
            HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var modes = ParseModes(mode);
            var runs = await readService.GetRunsAsync(
                    new StrategyRunHistoryQuery(
                        Modes: modes,
                        Status: status,
                        StrategyId: strategyId,
                        Limit: Math.Clamp(limit ?? 50, 1, 500)),
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(runs, jsonOptions);
        })
        .WithName("GetWorkstationRunHistory").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyRunSummary>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsTimeline), async (
            string? mode,
            StrategyRunStatus? status,
            string? strategyId,
            int? limit,
            HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var modes = ParseModes(mode);
            var query = new StrategyRunHistoryQuery(
                Modes: modes,
                Status: status,
                StrategyId: strategyId,
                Limit: Math.Clamp(limit ?? 100, 1, 500));

            var timeline = await readService.GetMergedTimelineAsync(
                    query,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(timeline, jsonOptions);
        })
        .WithName("GetWorkstationMergedRunTimeline").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyRunTimelineEntry>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsLineageTimeline), async (
            string? mode,
            StrategyRunStatus? status,
            string? strategyId,
            int? limit,
            HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var modes = ParseModes(mode);
            var query = new StrategyRunHistoryQuery(
                Modes: modes,
                Status: status,
                StrategyId: strategyId,
                Limit: Math.Clamp(limit ?? 100, 1, 500));

            var timeline = await readService.GetLineageTimelineAsync(
                    query,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(
                timeline.Where(static entry => entry.EventType != StrategyRunLineageEventType.ReplayVerified).ToArray(),
                jsonOptions);
        })
        .WithName("GetWorkstationRunLineageTimeline").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyRunLineageTimelineEntry>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsSweeps), async (int? limit, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var sweeps = await readService.GetSweepResultGroupsAsync(
                    limit ?? 25,
                    ResolveStrategyRunReadScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(sweeps, jsonOptions);
        })
        .WithName("GetWorkstationSweepResults").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategySweepResultGroup>>(200)
        .Produces(501);

        app.MapGet(UiApiRoutes.StrategyRunsCompare, async (string? ids, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (string.IsNullOrWhiteSpace(ids))
            {
                return Results.BadRequest(new { error = "At least two run IDs are required. Use ?ids=a,b" });
            }

            var runIds = ids
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();

            if (runIds.Length < 2)
            {
                return Results.BadRequest(new { error = "At least two run IDs are required for comparison." });
            }

            if (runIds.Length > MaxRunComparisonRequestIds)
            {
                return Results.BadRequest(new { error = $"A maximum of {MaxRunComparisonRequestIds} run IDs can be compared per request." });
            }

            var scope = ResolveStrategyRunReadScope(context);
            if (!await AreStrategyRunsAccessibleAsync(
                    readService,
                    runIds,
                    scope,
                    context.RequestAborted)
                .ConfigureAwait(false))
            {
                return Results.NotFound(new { error = "One or more run IDs were not found." });
            }

            var comparison = await readService.GetRunComparisonDtosAsync(
                    runIds,
                    scope,
                    ct: context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(comparison, jsonOptions);
        })
        .WithName("CompareStrategyRuns")
        .WithTags("Strategies")
        .Produces<IReadOnlyList<RunComparisonDto>>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        // --- Portfolio cash-flow projections ---


        var portfolioGroup = app.MapGroup("/api/portfolio").WithTags("Portfolio");

        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioCashFlows), async (
            string runId,
            DateTimeOffset? asOf,
            string? currency,
            int? bucketDays,
            HttpContext context) =>
        {
            var projectionService = context.RequestServices.GetService<CashFlowProjectionService>();
            if (projectionService is null)
            {
                return Results.Problem(
                    "Cash flow projection service is not registered.",
                    statusCode: StatusCodes.Status501NotImplemented);
            }

            var summary = await projectionService
                .GetAsync(runId, asOf, currency, bucketDays, context.RequestAborted)
                .ConfigureAwait(false);

            return summary is null
                ? Results.NotFound()
                : Results.Json(summary, jsonOptions);
        })
        .WithName("GetPortfolioCashFlows").RequireAnyPermission(UserPermission.ViewTrades, UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<RunCashFlowSummary>(200)
        .Produces(404)
        .Produces(501);

        MapCrossStrategyPortfolioRoutes(portfolioGroup, jsonOptions);
        app.MapGet("/workstation", (IWebHostEnvironment environment) => ServeWorkstationIndex(environment))
            .DeclareOpenRead("Browser workstation shell HTML; it carries no operator data, and the session middleware redirects an unauthenticated caller to /login before it is served. Every governed read the loaded shell then makes is declared on its own route.").ExcludeFromDescription();

        app.MapGet("/workstation/{*path}", (string? path, IWebHostEnvironment environment) =>
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.HasExtension(path))
                return ServeWorkstationIndex(environment);

            // Serve static assets (JS, CSS, etc.) directly from wwwroot/workstation/.
            // UseStaticFiles() middleware runs after routing in WebApplication, so the
            // catch-all route must serve these files explicitly.
            var root = environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot");
            var workstationRoot = Path.GetFullPath(Path.Combine(root, "workstation"));
            var normalizedPath = path.Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalizedPath))
                return Results.NotFound();

            var filePath = Path.GetFullPath(Path.Combine(workstationRoot, normalizedPath));
            var rootWithSeparator = workstationRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!filePath.StartsWith(rootWithSeparator, StringComparison.Ordinal) || !File.Exists(filePath))
                return Results.NotFound();

            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            var contentType = ext switch
            {
                ".js" => "application/javascript",
                ".css" => "text/css",
                ".png" => "image/png",
                ".svg" => "image/svg+xml",
                ".ico" => "image/x-icon",
                ".woff" => "font/woff",
                ".woff2" => "font/woff2",
                _ => "application/octet-stream"
            };
            return Results.File(filePath, contentType);
        }).DeclareOpenRead("Browser workstation shell fallback and its static assets from wwwroot/workstation; same shell and same reasoning as /workstation.").ExcludeFromDescription();
    }

    private static async Task<TradingOperatorReadinessDto> GetTradingOperatorReadinessAsync(
        Guid? fundAccountId,
        HttpContext context)
    {
        var readinessService = context.RequestServices.GetService<TradingOperatorReadinessService>();
        if (readinessService is null)
        {
            var logger = context.RequestServices.GetService<Microsoft.Extensions.Logging.ILogger<TradingOperatorReadinessService>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TradingOperatorReadinessService>.Instance;
            readinessService = new TradingOperatorReadinessService(context.RequestServices, logger);
        }

        var authorizedPaperAccountId = await ResolveAuthorizedBrokerageAccountAsync(fundAccountId, context).ConfigureAwait(false);
        return await readinessService.GetAsync(
            fundAccountId,
            ResolveStrategyRunReadScope(context),
            context.RequestAborted,
            authorizedPaperAccountId).ConfigureAwait(false);
    }

    private static async Task<Guid?> ResolveAuthorizedBrokerageAccountAsync(Guid? accountId, HttpContext context) =>
        accountId is { } selectedAccount &&
        await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(selectedAccount, context).ConfigureAwait(false)
            ? selectedAccount
            : null;

    private static Task<bool> CanReadTradingAccountAsync(Guid? fundAccountId, HttpContext context) =>
        fundAccountId.HasValue && context.RequestServices.GetService<LiveBrokeragePortfolioSyncService>()?.IsActive == true
            ? FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(fundAccountId.Value, context)
            : Task.FromResult(true);

    private static string NormalizeOperatorInboxToken(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var output = new StringBuilder(Math.Min(trimmed.Length, MaxOperatorInboxTokenLength));
        var previousWasSeparator = false;
        var producedCharacters = 0;

        foreach (var character in trimmed)
        {
            if (producedCharacters >= MaxOperatorInboxTokenLength)
            {
                break;
            }

            if (char.IsLetterOrDigit(character))
            {
                output.Append(char.ToLowerInvariant(character));
                previousWasSeparator = false;
                producedCharacters++;
                continue;
            }

            if (!previousWasSeparator && output.Length > 0)
            {
                output.Append('-');
                previousWasSeparator = true;
                producedCharacters++;
            }
        }

        if (output.Length > 0 && output[^1] == '-')
        {
            output.Length--;
        }

        return output.ToString();
    }

    private static string BuildTradingBrokerageNotes(
        StrategyRunSummary? run,
        bool hasLiveExecutionState,
        BrokerageConfiguration? brokerageConfiguration)
    {
        if (hasLiveExecutionState)
        {
            return "Live execution state from PaperTradingPortfolio and OrderManagementSystem.";
        }

        if (run?.Mode == StrategyRunMode.Paper && run.Promotion?.SuggestedNextMode == StrategyRunMode.Live)
        {
            var brokerageValidation = BrokerageValidationEvaluator.Evaluate(brokerageConfiguration);
            return brokerageValidation.HasBlockingGap
                ? $"Paper promotion is complete. Live promotion remains blocked. {brokerageValidation.Summary}"
                : $"Paper promotion is complete. {brokerageValidation.Summary}";
        }

        return "Paper gateway not active. Start a paper session to see live position and order data.";
    }

    /// <summary>
    /// The provider rows the Data workspace lists. Shared with the cross-screen counts endpoint so
    /// its provider-health count is counted over exactly these rows.
    /// </summary>
    private static async Task<WorkstationDataProviderRecord[]> BuildDataProviderRecordsAsync(
        HttpContext context,
        Meridian.Application.UI.ConfigStore? configStore)
    {
        var routingConnectionService = context.RequestServices.GetService<ProviderConnectionService>();
        var routingBindingService = context.RequestServices.GetService<ProviderBindingService>();
        var routingTrustService = context.RequestServices.GetService<ProviderTrustScoringService>();
        var metricsStatus = configStore?.TryLoadProviderMetrics();
        // Routing connections, bindings and trust snapshots follow connectionRows: their direct
        // /api/provider-routing reads require ManageCredentials, which the Data workspace does not admit.
        var canManageCredentials = HasPermission(context, UserPermission.ManageCredentials);
        var routingTenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        // Provider readiness mirrors GET /api/providers/connections: a tenant-scoped request includes the
        // tenant's own connection credentials, so a scoped save is reflected here as it is in Settings.
        var connectionRows = canManageCredentials
            ? await LoadOptionalDataProviderEvidenceAsync<ProviderConnectionRowDto>(context, "Provider connections", async () =>
            {
                var lifecycle = context.RequestServices.GetService<ProviderConnectionLifecycleService>();
                if (lifecycle is null)
                    return [];

                return routingTenant.HasTenantScope
                    ? await lifecycle.GetConnectionsForTenantAsync(routingTenant.TenantId!, context.RequestAborted).ConfigureAwait(false)
                    : await lifecycle.GetConnectionsAsync(context.RequestAborted).ConfigureAwait(false);
            }).ConfigureAwait(false)
            : [];
        // Routing reads mirror the direct /api/provider-routing endpoints: they are filtered to the
        // authenticated tenant's retained connections, and a request without tenant scope sees none.
        var canReadRouting = canManageCredentials && routingTenant.HasTenantScope;
        var routingConnections = canReadRouting && routingConnectionService is not null
            ? await routingConnectionService.GetConnectionsForTenantAsync(routingTenant.TenantId!, context.RequestAborted).ConfigureAwait(false)
            : [];
        var routingBindings = canReadRouting && routingBindingService is not null
            ? await routingBindingService.GetBindingsForTenantAsync(routingTenant.TenantId!, context.RequestAborted).ConfigureAwait(false)
            : [];
        var trustSnapshots = canReadRouting && routingTrustService is not null
            ? await routingTrustService.GetTrustSnapshotsForTenantAsync(routingTenant.TenantId!, context.RequestAborted).ConfigureAwait(false)
            : [];
        // Readiness also depends on the connection read. A failed read leaves only independent evidence.
        var readinessRows = connectionRows is null
            ? null
            : await LoadDataProviderReadinessRowsAsync(context).ConfigureAwait(false);
        return BuildWorkstationDataProviderRecords(
            metricsStatus,
            connectionRows ?? [],
            routingConnections,
            routingBindings,
            trustSnapshots,
            readinessRows,
            asOf: DateTimeOffset.UtcNow,
            exposeConnectionSummaries: canManageCredentials && connectionRows is not null);
    }

    // The same permissions GET /api/providers/readiness admits, so the list never shows a caller a
    // readiness-derived status the browser's own readiness read would refuse them.
    private static readonly UserPermission[] DataProviderReadinessPermissions =
        [UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders,
         UserPermission.ManageCredentials, UserPermission.AdminMaintenance];

    /// <summary>
    /// Readiness rows for the provider list. The browser's Data page shows each provider the worse
    /// of its listed and readiness status; listing with the same rule here keeps the cross-screen
    /// "Providers healthy" count equal to what that page shows.
    /// </summary>
    private static async Task<IReadOnlyList<ProviderReadinessRowDto>?> LoadDataProviderReadinessRowsAsync(HttpContext context)
    {
        if (!DataProviderReadinessPermissions.Any(permission => HasPermission(context, permission)))
        {
            return [];
        }

        return await LoadOptionalDataProviderEvidenceAsync<ProviderReadinessRowDto>(context, "Provider readiness", async () =>
        {
            // Hosts without the shared configuration store do not offer readiness enrichment.
            if (context.RequestServices.GetService<Meridian.Ui.Shared.Services.ConfigStore>() is null)
                return [];

            var readinessService = context.RequestServices.GetService<ProviderReadinessService>();
            if (readinessService is null)
                return [];

            var readiness = await readinessService.GetReadinessAsync(context.RequestAborted).ConfigureAwait(false);
            return readiness.Providers;
        }).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<T>?> LoadOptionalDataProviderEvidenceAsync<T>(
        HttpContext context, string evidence, Func<Task<IReadOnlyList<T>>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            // Repository failures can contain connection details. Log the type without the payload.
            context.RequestServices.GetService<ILoggerFactory>()
                ?.CreateLogger("Meridian.Ui.Shared.Endpoints.WorkstationEndpoints")
                .LogWarning("{Evidence} unavailable ({FailureType}).", evidence, ex.GetType().Name);
            return null;
        }
    }

    // Returns null when neither the strategy run read service nor the configuration store is
    // registered so the route can respond 503 instead of serving fabricated provider/backfill data.
    private static async Task<WorkstationDataPayload?> BuildDataPayloadAsync(HttpContext context)
    {
        var readService = context.RequestServices.GetService<StrategyRunReadService>();
        var configStore = context.RequestServices.GetService<Meridian.Application.UI.ConfigStore>();
        var kernelObservability = context.RequestServices.GetService<KernelObservabilityService>()?.GetSnapshot();

        if (readService is null && configStore is null)
        {
            return null;
        }

        var runs = readService is not null
            ? (await readService.GetRunsAsync(ct: context.RequestAborted).ConfigureAwait(false)).ToArray()
            : [];
        var reviewRuns = runs.Count(static run => run.Promotion?.RequiresReview == true || run.Status is StrategyRunStatus.Failed or StrategyRunStatus.Cancelled);

        // --- Providers (real data from metrics store when available) ---
        var providers = await BuildDataProviderRecordsAsync(context, configStore).ConfigureAwait(false);
        // The headline card counts the rows listed below, with the cross-screen definition; it used
        // to read the metrics store's own tally, which disagreed with the list beside it.
        var healthyProviderCount = CrossScreenCountDefinitions
            .CountProviderHealth(providers.Select(static provider => provider.Status))
            .Healthy;

        var backfills = LoadOptionalDataBackfillRows(context, configStore);

        var metrics = new List<WorkstationMetricCard>
        {
            new("providers-healthy", "Providers Healthy", healthyProviderCount.ToString(CultureInfo.InvariantCulture), "0", healthyProviderCount > 0 ? "success" : "default"),
            new("ops-review", "Needs Review", reviewRuns.ToString(CultureInfo.InvariantCulture), reviewRuns == 0 ? "0" : $"+{reviewRuns}", reviewRuns == 0 ? "default" : "warning"),
            new("kernel-critical-jumps", "Kernel Jump Alerts", GetKernelActiveAlertCount(kernelObservability).ToString(CultureInfo.InvariantCulture), FormatKernelJumpAlertDelta(kernelObservability), GetKernelJumpAlertTone(kernelObservability))
        };

        // The coordinator runs one backfill at a time, so the figure is 0 or 1. When the coordinator
        // is absent or cannot be read the card is withheld: strategy runs are not backfills, and no
        // count is not a count of zero. No "exports ready" card is served because nothing on this
        // host counts exports.
        if (TryCountRunningBackfills(context) is { } runningBackfills)
        {
            metrics.Insert(1, new WorkstationMetricCard(
                "backfills-running",
                "Backfills Running",
                runningBackfills.ToString(CultureInfo.InvariantCulture),
                "0",
                "default"));
        }

        var replacementCost = TryBuildDataReplacementCostEstimate(context);
        if (replacementCost is { ConservativeEstimateUsd: > 0m })
        {
            metrics.Add(new WorkstationMetricCard(
                "data-replacement-cost",
                "Est. Replacement Cost",
                FormatCompactUsd(replacementCost.ConservativeEstimateUsd),
                $"{replacementCost.TotalGigabytes.ToString("0.#", CultureInfo.InvariantCulture)} GB local",
                "success"));
        }

        return new WorkstationDataPayload(
            Metrics: metrics,
            Providers: providers,
            Backfills: backfills,
            Exports: [],
            UploadTemplates: BuildDataUploadTemplateCatalog(),
            KernelObservability: BuildKernelObservabilityPayload(kernelObservability));
    }

    private static int? TryCountRunningBackfills(HttpContext context)
    {
        try
        {
            return context.RequestServices.GetService<BackfillCoordinator>() is { } coordinator
                ? coordinator.GetProgress()?.IsActive == true ? 1 : 0
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.RequestServices.GetService<ILoggerFactory>()
                ?.CreateLogger("Meridian.Ui.Shared.Endpoints.WorkstationEndpoints")
                .LogWarning("Backfill activity unavailable ({FailureType}).", ex.GetType().Name);
            return null;
        }
    }

    private static IReadOnlyList<WorkstationDataBackfillRecord> LoadOptionalDataBackfillRows(
        HttpContext context, Meridian.Application.UI.ConfigStore? configStore)
    {
        context.RequestAborted.ThrowIfCancellationRequested();
        var backfills = new List<WorkstationDataBackfillRecord>();
        try
        {
            var backfillStore = context.RequestServices.GetService<BackfillCoordinator>()?.GetReceiptStore()
                ?? (configStore is null ? null : new BackfillStatusStore(configStore.GetDataRoot()));
            var tenantId = HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId;
            var retained = backfillStore?.ReadRecentRetainedResults(50, tenantId) ?? [];
            backfills.AddRange(retained.Select(BuildRetainedBackfillRow));

            if (backfillStore?.TryReadLegacySummary() is { } legacy)
            {
                var legacyId = "BF-" + Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
                {
                    legacy.Provider,
                    legacy.CompletedUtc,
                    legacy.From,
                    legacy.To,
                    legacy.Symbols
                }))[..16];
                backfills.Add(BuildBackfillRow(legacyId, legacy.Symbols,
                    legacy.From, legacy.To, legacy.Provider, legacy.Success, legacy.CompletedUtc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.RequestServices.GetService<ILoggerFactory>()
                ?.CreateLogger("Meridian.Ui.Shared.Endpoints.WorkstationEndpoints")
                .LogWarning("Backfill evidence unavailable ({FailureType}).", ex.GetType().Name);
        }

        context.RequestAborted.ThrowIfCancellationRequested();
        return backfills;
    }

    private static WorkstationDataBackfillRecord BuildBackfillRow(string id, IReadOnlyList<string> symbols,
        DateOnly? from, DateOnly? to, string provider, bool success, DateTimeOffset completed)
    {
        var symbolSummary = symbols.Count > 0
            ? string.Join(", ", symbols.Take(3)) + (symbols.Count > 3 ? " …" : "")
            : "Unknown symbols";
        var days = from.HasValue && to.HasValue ? $"{to.Value.DayNumber - from.Value.DayNumber + 1}d" : "—";
        var age = DateTimeOffset.UtcNow - completed;
        var updatedAt = age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes}m ago" : $"{(int)age.TotalHours}h ago";
        return new(id, $"{symbolSummary} / {days}", provider, success ? "Completed" : "Failed", success ? "100%" : "Error", updatedAt);
    }

    internal static WorkstationDataBackfillRecord BuildRetainedBackfillRow(RetainedBackfillResult result)
    {
        var receipt = result.Receipt;
        var providers = receipt.Providers.Where(provider => provider.ResponsesWithData > 0 || provider.StaleResponsesAccepted > 0)
            .Select(provider => provider.ProviderId).ToArray();
        var providerLabel = providers.Length > 0 ? string.Join(", ", providers) : receipt.RoutingDecision;
        return BuildBackfillRow($"BF-{receipt.ReceiptId:N}", receipt.Request.Symbols, receipt.Request.From,
            receipt.Request.To, providerLabel, result.Success, receipt.CompletedUtc) with
        { ProviderProvenance = receipt };
    }

    /// <summary>
    /// Builds the replacement-cost estimate from the storage catalog, or returns
    /// <see langword="null"/> when the catalog service is unavailable or the meter is disabled.
    /// </summary>
    private static DataReplacementCostEstimate? TryBuildDataReplacementCostEstimate(HttpContext context)
    {
        var catalogService = context.RequestServices.GetService<IStorageCatalogService>();
        if (catalogService is null)
            return null;

        var options = context.RequestServices
            .GetService<IOptionsMonitor<DataReplacementCostOptions>>()?.CurrentValue
            ?? new DataReplacementCostOptions();
        if (!options.Enabled)
            return null;

        return DataReplacementCostEstimator.Estimate(catalogService.GetCatalog(), options);
    }

    private static string FormatCompactUsd(decimal usd) => usd switch
    {
        >= 1_000_000m => "$" + (usd / 1_000_000m).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1_000m => "$" + (usd / 1_000m).ToString("0.0", CultureInfo.InvariantCulture) + "k",
        _ => "$" + usd.ToString("0", CultureInfo.InvariantCulture)
    };

    private static bool MatchesLedgerDimensionFilter(
        LedgerDimensionSetDto? dimensions,
        string? fundId,
        string? entityId,
        string? sleeveId,
        string? strategyId,
        string? portfolioId,
        string? bookId,
        string? accountId,
        string? investorId,
        string? capitalAccountId,
        Guid? instrumentId,
        string? taxLotId,
        string? costCenterId,
        string? counterpartyId,
        string? organizationId,
        string? customerId,
        string? vendorId,
        string? projectId,
        IReadOnlyDictionary<string, string>? externalGlDimensions = null)
        => MatchesDimensionValue(fundId, dimensions?.FundId)
           && MatchesDimensionValue(entityId, dimensions?.EntityId)
           && MatchesDimensionValue(sleeveId, dimensions?.SleeveId)
           && MatchesDimensionValue(strategyId, dimensions?.StrategyId)
           && MatchesDimensionValue(portfolioId, dimensions?.PortfolioId)
           && MatchesDimensionValue(bookId, dimensions?.BookId)
           && MatchesDimensionValue(accountId, dimensions?.AccountId)
           && MatchesDimensionValue(investorId, dimensions?.InvestorId)
           && MatchesDimensionValue(capitalAccountId, dimensions?.CapitalAccountId)
           && MatchesDimensionValue(instrumentId?.ToString("D"), dimensions?.InstrumentId?.ToString("D"))
           && MatchesDimensionValue(taxLotId, dimensions?.TaxLotId)
           && MatchesDimensionValue(costCenterId, dimensions?.CostCenterId)
           && MatchesDimensionValue(counterpartyId, dimensions?.CounterpartyId)
           && MatchesDimensionValue(organizationId, dimensions?.OrganizationId)
           && MatchesDimensionValue(customerId, dimensions?.CustomerId)
           && MatchesDimensionValue(vendorId, dimensions?.VendorId)
           && MatchesDimensionValue(projectId, dimensions?.ProjectId)
           && MatchesExternalGlDimensions(externalGlDimensions, dimensions?.ExternalGlDimensions);

    private static bool MatchesDimensionValue(string? requested, string? actual)
        => string.IsNullOrWhiteSpace(requested) ||
           string.Equals(actual, requested.Trim(), StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, string> BuildExternalGlDimensionFilter(IQueryCollection query)
    {
        var dimensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, values) in query)
        {
            const string prefix = "externalGl.";
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                key.Length > prefix.Length)
            {
                var value = values.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    dimensions[key[prefix.Length..].Trim()] = value.Trim();
                }
            }
        }

        var externalGlDimensionKey = NormalizeOptional(query["externalGlDimensionKey"].FirstOrDefault());
        var externalGlDimensionValue = NormalizeOptional(query["externalGlDimensionValue"].FirstOrDefault());
        if (externalGlDimensionKey is not null && externalGlDimensionValue is not null)
        {
            dimensions[externalGlDimensionKey] = externalGlDimensionValue;
        }

        return dimensions;
    }

    private static bool MatchesExternalGlDimensions(
        IReadOnlyDictionary<string, string>? requested,
        IReadOnlyDictionary<string, string>? actual)
    {
        if (requested is null || requested.Count == 0)
        {
            return true;
        }

        if (actual is null || actual.Count == 0)
        {
            return false;
        }

        foreach (var (key, expectedValue) in requested)
        {
            if (!actual.TryGetValue(key, out var actualValue) ||
                !string.Equals(actualValue, expectedValue, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    // The cross-account view nets positions and loses ownership. Only attach the
    // additional financial evidence to an unscoped, unambiguous single book.
    private static (decimal? Cash, IReadOnlyList<IPosition> Positions, bool IncludeExact) ReadPositionEvidence(
        IPortfolioState? portfolio, HttpContext context)
    {
        if (portfolio is null)
            return (null, [], false);

        var scoped = context.Request.Query.ContainsKey("fundAccountId")
            || context.Request.Query.ContainsKey("strategyId") || context.Request.Query.ContainsKey("entity");
        // The aggregate view carries the economic multiplier used when the position was
        // booked. A replayed legacy future may have a different physical contract size.
        var book = portfolio.Positions;
        var positions = book.Values.ToArray();
        if (!scoped && portfolio is PaperTradingPortfolio paper
            && paper.GetAllAccountSnapshots() is [{ AccountId: PaperTradingPortfolio.DefaultAccountId } account]
            && account.Positions.Count == book.Count
            && account.Positions.All(position => position.OwnerQuantities.Count == 0
                && book.TryGetValue(position.Symbol, out var entry) && entry.ExactQuantity == position.ExactQuantity))
        {
            return (account.Cash, positions, true);
        }

        var includeExact = !scoped && portfolio is not (BrokeragePortfolioState or IMultiAccountPortfolioState)
            && positions.All(static position => position.OwnerQuantities.Count == 0);
        return (portfolio.Cash, positions, includeExact);
    }

    private static async Task<WorkstationPortfolioPayload> BuildPortfolioPayloadAsync(HttpContext context)
    {
        var readService = context.RequestServices.GetService<StrategyRunReadService>();
        var portfolio = context.RequestServices.GetService<IPortfolioState>();
        var oms = context.RequestServices.GetService<IOrderManager>();
        if (oms is Meridian.Execution.OrderManagementSystem { ScopedPaperBook: { } paper } &&
            !await ExecutionEndpoints.CanAccessScopedPaperBookAsync(context, paper, UserPermission.ViewTrades).ConfigureAwait(false))
        {
            portfolio = null;
            oms = null;
        }
        var brokerageConfiguration = context.RequestServices.GetService<BrokerageConfiguration>();
        var quoteCollector = context.RequestServices.GetService<QuoteCollector>();
        var tradeCollector = context.RequestServices.GetService<TradeDataCollector>();

        // Resolve all runs for the run-linked equity panel
        StrategyRunSummary[] allRuns = [];
        StrategyRunDetail?[] runDetailsForCashFlow = [];
        if (readService is not null)
        {
            allRuns = (await readService
                    .GetRunsAsync(new StrategyRunHistoryQuery(Limit: 12), context.RequestAborted)
                    .ConfigureAwait(false))
                .ToArray();

            // Fetch details for the most recent runs to power the cash-flow summary.
            // Mirrors the Accounting workspace pattern; bounded to avoid amplifying load.
            var cashFlowRuns = allRuns.Take(6).ToArray();
            runDetailsForCashFlow = cashFlowRuns.Length == 0
                ? []
                : await Task.WhenAll(cashFlowRuns.Select(run =>
                        readService.GetRunDetailAsync(run.RunId, context.RequestAborted)))
                    .ConfigureAwait(false);
        }

        // --- Metrics ---
        var realisedPnl = portfolio?.RealisedPnl ?? allRuns.FirstOrDefault()?.NetPnl ?? 0m;
        var unrealisedPnl = portfolio?.UnrealisedPnl ?? 0m;
        var totalPnl = realisedPnl + unrealisedPnl;
        var pnlTone = totalPnl >= 0m ? "success" : "warning";

        var (cash, holdings, includeExact) = ReadPositionEvidence(portfolio, context);
        var metrics = new WorkstationMetricCard[]
        {
            new("portfolio-net-pnl", "Net P&L", FormatCurrency(totalPnl), totalPnl >= 0m ? "+session" : "-session", pnlTone),
            new("portfolio-cash", "Cash", cash.HasValue ? FormatCurrency(cash.Value) : "—", "0%", "default",
                FinancialValue: WorkstationFinancialValueDto.FromDecimal(includeExact ? cash : null, "Cash",
                    unavailableReason: portfolio is null ? "Portfolio unavailable" : "Scoped balance unavailable")),
            new("portfolio-value", "Portfolio Value", portfolio is not null ? FormatCurrency(portfolio.PortfolioValue) : "—", "0%", "default"),
            new("portfolio-runs", "Linked Runs", allRuns.Length.ToString(CultureInfo.InvariantCulture), "0%", "default")
        };

        // --- Positions (live mark drives MarkPrice / UnrealizedPnl / Exposure) ---
        var positions = holdings
            .Select(pos => BuildTradingPositionRow(
                pos, ResolveLiveMark(pos.Symbol, quoteCollector, tradeCollector), includeExact))
            .ToArray();

        // --- Risk state ---
        var grossExposure = 0m;
        var netExposureValue = 0m;
        var riskState = "Healthy";
        var riskSummary = "Portfolio exposure is within configured paper thresholds.";
        IReadOnlyList<string> activeGuardrails = [];
        IReadOnlyList<WorkstationRiskGuardrail> guardrails = [];

        if (portfolio is not null)
        {
            (grossExposure, netExposureValue) = ComputeFilledExposure(
                holdings,
                symbol => ResolveLiveMark(symbol, quoteCollector, tradeCollector));

            switch (ClassifyFilledBookRisk(totalPnl, portfolio.PortfolioValue))
            {
                case FilledBookRiskBand.Constrained:
                    riskState = "Constrained";
                    riskSummary = "Portfolio has breached the 5% drawdown threshold.";
                    break;
                case FilledBookRiskBand.Observe:
                    riskState = "Observe";
                    riskSummary = "Exposure nearing guardrail limits.";
                    break;
            }
        }

        var runtimeRisk = await ResolveRuntimeRiskDescriptorAsync(context).ConfigureAwait(false);
        if (runtimeRisk is not null)
        {
            riskState = runtimeRisk.State;
            riskSummary = runtimeRisk.Summary;
            activeGuardrails = runtimeRisk.ActiveGuardrails;
            guardrails = runtimeRisk.Guardrails;
        }

        var risk = new WorkstationTradingRiskState(
            State: riskState,
            Summary: riskSummary,
            NetExposure: portfolio is not null ? FormatCurrency(netExposureValue) : "—",
            GrossExposure: portfolio is not null ? FormatCurrency(grossExposure) : "—",
            Var95: "—",
            MaxDrawdown: portfolio is not null ? FormatRatioOrDash(totalPnl, portfolio.PortfolioValue) : "—",
            BuyingPowerUsed: portfolio is not null ? FormatRatioOrDash(grossExposure, portfolio.BuyingPower) : "—",
            ActiveGuardrails: activeGuardrails,
            Guardrails: guardrails);

        // --- Brokerage state ---
        var brokerageValidation = BrokerageValidationEvaluator.Evaluate(brokerageConfiguration);
        var latestRun = allRuns.FirstOrDefault(static r => r.Mode == StrategyRunMode.Paper) ?? allRuns.FirstOrDefault();
        var brokerage = new WorkstationTradingBrokerageState(
            Provider: brokerageValidation.GatewayDisplayName,
            Account: latestRun is not null && !string.IsNullOrWhiteSpace(latestRun.PortfolioId) ? latestRun.PortfolioId : "—",
            Environment: latestRun?.Mode == StrategyRunMode.Live ? "live" : "paper",
            Connection: portfolio is not null ? "Connected" : "Disconnected",
            LastHeartbeat: portfolio is not null ? "live" : "—",
            OrderIngress: oms is not null ? "healthy" : "—",
            FillFeed: portfolio is not null ? "healthy" : "—",
            Notes: [BuildTradingBrokerageNotes(latestRun, portfolio is not null, brokerageConfiguration)]);

        // --- Run-linked equity rows ---
        var runs = allRuns.Select(static run => new WorkstationPortfolioRunRow(
            RunId: run.RunId,
            StrategyName: run.StrategyName,
            Engine: run.Engine.ToString(),
            Mode: run.Mode.ToString().ToLowerInvariant(),
            Status: run.Status.ToString(),
            Pnl: run.NetPnl.HasValue ? FormatCurrency(run.NetPnl.Value) : "—",
            Sharpe: "—",
            Dataset: run.DatasetReference ?? "—",
            Window: run.StartedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            LastUpdated: run.LastUpdatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            Notes: BuildRunNotes(run),
            PromotionState: run.Promotion?.State.ToString())).ToArray();

        return new WorkstationPortfolioPayload(
            Metrics: metrics,
            Positions: positions,
            Risk: risk,
            Brokerage: brokerage,
            Runs: runs,
            CashFlow: BuildAccountingWorkspaceCashFlowSummary(runDetailsForCashFlow));
    }

    private static async Task<WorkstationPortfolioSummaryPayload> BuildPortfolioSummaryPayloadAsync(HttpContext context, string? fundAccountId, string? strategyId, string? entity)
    {
        var started = DateTimeOffset.UtcNow;
        var basePayload = await BuildPortfolioPayloadAsync(context).ConfigureAwait(false);
        var cards = new List<WorkstationMetricCard>(basePayload.Metrics)
        {
            new("portfolio-exposure", "Gross Exposure", basePayload.Risk.GrossExposure, "live", "default"),
            new("portfolio-net-exposure", "Net Exposure", basePayload.Risk.NetExposure, "live", "default")
        };

        var serialized = JsonSerializer.Serialize(basePayload);
        var stale = string.Equals(basePayload.Brokerage.Connection, "Disconnected", StringComparison.OrdinalIgnoreCase);

        return new WorkstationPortfolioSummaryPayload(
            FundAccountId: string.IsNullOrWhiteSpace(fundAccountId) ? "all" : fundAccountId!,
            StrategyId: string.IsNullOrWhiteSpace(strategyId) ? "all" : strategyId!,
            Entity: string.IsNullOrWhiteSpace(entity) ? "portfolio" : entity!,
            ConsolidatedCards: cards,
            Positions: basePayload.Positions,
            Risk: basePayload.Risk,
            Telemetry: new WorkstationPortfolioSummaryTelemetry(
                RefreshLatencyMs: (long)Math.Max(0, (DateTimeOffset.UtcNow - started).TotalMilliseconds),
                PayloadSizeBytes: System.Text.Encoding.UTF8.GetByteCount(serialized),
                IsStale: stale,
                StaleReason: stale ? "brokerage-disconnected" : null,
                AsOfUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            DrillThroughRoutes: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["positions"] = $"/portfolio/positions?fundAccountId={Uri.EscapeDataString(string.IsNullOrWhiteSpace(fundAccountId) ? "all" : fundAccountId!)}&strategyId={Uri.EscapeDataString(string.IsNullOrWhiteSpace(strategyId) ? "all" : strategyId!)}&entity={Uri.EscapeDataString(string.IsNullOrWhiteSpace(entity) ? "portfolio" : entity!)}",
                ["trades"] = $"/trading?fundAccountId={Uri.EscapeDataString(string.IsNullOrWhiteSpace(fundAccountId) ? "all" : fundAccountId!)}&strategyId={Uri.EscapeDataString(string.IsNullOrWhiteSpace(strategyId) ? "all" : strategyId!)}"
            });
    }

    private static async Task<MultiAssetCoverageSummaryDto> BuildMultiAssetCoveragePayloadAsync(
        HttpContext context,
        string? fundAccountId,
        string? entity,
        string? assetClass)
    {
        var service = context.RequestServices.GetService<IMultiAssetCoverageReadService>();
        if (service is null)
        {
            service = new MultiAssetCoverageReadService(new SecurityMasterOperationalReadinessService());
        }

        if (!TryResolveReconciliationBreakQueueScope(context, out var scope))
        {
            throw new InvalidOperationException(
                "A tenant- and company-scoped workstation request context is required.");
        }

        return await service
            .GetCoverageAsync(fundAccountId, entity, assetClass, scope, context.RequestAborted)
            .ConfigureAwait(false);
    }

    private static async Task<AssetOperationsDetailDto?> BuildAssetOperationsPayloadAsync(
        HttpContext context,
        Guid securityId)
    {
        var service = context.RequestServices.GetService<IAssetOperationsQueryService>()
            ?? new AssetOperationsReadService();
        return await service.GetOperationsAsync(securityId, context.RequestAborted).ConfigureAwait(false);
    }

    private static string ResolveModeVariant(StrategyRunMode? mode)
        => mode switch
        {
            StrategyRunMode.Paper => "paper",
            StrategyRunMode.Live => "live",
            _ => "research"
        };

    private static WorkstationAccountingRunRecord BuildAccountingRunCard(
        StrategyRunSummary run,
        StrategyRunDetail? detail,
        ReconciliationRunDetail? reconciliation,
        KernelObservabilitySnapshot? kernelObservability)
    {
        return new WorkstationAccountingRunRecord(
            RunId: run.RunId,
            StrategyName: run.StrategyName,
            Mode: run.Mode.ToString().ToLowerInvariant(),
            Status: run.Status.ToString(),
            LastUpdated: FormatRelativeTime(run.LastUpdatedAt),
            AuditReference: run.AuditReference,
            LedgerReference: run.LedgerReference,
            PortfolioId: run.PortfolioId,
            BreakCount: reconciliation?.Summary.BreakCount ?? 0,
            OpenBreakCount: reconciliation?.Summary.OpenBreakCount ?? 0,
            ReconciliationStatus: MapReconciliationStatus(reconciliation),
            Governance: new WorkstationAccountingRunGovernancePayload(
                HasAuditTrail: run.Governance?.HasAuditTrail ?? false,
                HasPortfolio: run.Governance?.HasPortfolio ?? false,
                HasLedger: run.Governance?.HasLedger ?? false,
                DatasetReference: run.Governance?.DatasetReference,
                FeedReference: run.Governance?.FeedReference),
            SecurityCoverage: BuildSecurityCoverage(detail),
            CashFlow: BuildAccountingRunCashFlowSummary(detail),
            LatestReconciliation: reconciliation is null
                ? null
                : new WorkstationAccountingRunReconciliationPayload(
                    ReconciliationRunId: reconciliation.Summary.ReconciliationRunId,
                    BreakCount: reconciliation.Summary.BreakCount,
                    OpenBreakCount: reconciliation.Summary.OpenBreakCount,
                    MatchCount: reconciliation.Summary.MatchCount,
                    HasTimingDrift: reconciliation.Summary.HasTimingDrift,
                    SecurityIssueCount: reconciliation.Summary.SecurityIssueCount,
                    HasSecurityCoverageIssues: reconciliation.Summary.HasSecurityCoverageIssues,
                    LastUpdated: FormatRelativeTime(reconciliation.Summary.CreatedAt),
                    Tone: reconciliation.Summary.BreakCount == 0 && !reconciliation.Summary.HasSecurityCoverageIssues ? "success" : "warning"),
            KernelObservability: BuildKernelObservabilityPayload(kernelObservability));
    }

    private static int GetKernelActiveAlertCount(KernelObservabilitySnapshot? snapshot)
        => snapshot?.ActiveAlertCount ?? 0;

    private static int GetKernelTotalAlertCount(KernelObservabilitySnapshot? snapshot)
        => snapshot?.AlertCount ?? 0;

    private static string GetKernelJumpAlertTone(KernelObservabilitySnapshot? snapshot)
        => GetKernelActiveAlertCount(snapshot) == 0 ? "success" : "warning";

    private static string FormatKernelJumpAlertDelta(KernelObservabilitySnapshot? snapshot)
        => $"{GetKernelTotalAlertCount(snapshot).ToString(CultureInfo.InvariantCulture)} total";

    private static WorkstationKernelObservabilityPayload BuildKernelObservabilityPayload(KernelObservabilitySnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return new WorkstationKernelObservabilityPayload(
                UpdatedAtUtc: null,
                DeterminismChecksEnabled: false,
                ActiveAlerts: 0,
                TotalAlerts: 0,
                Alerts: 0,
                Domains: Array.Empty<WorkstationKernelDomainPayload>());
        }

        return new WorkstationKernelObservabilityPayload(
            UpdatedAtUtc: snapshot.UpdatedAtUtc,
            DeterminismChecksEnabled: snapshot.DeterminismChecksEnabled,
            ActiveAlerts: snapshot.ActiveAlertCount,
            TotalAlerts: snapshot.AlertCount,
            Alerts: snapshot.AlertCount,
            Domains: snapshot.Domains.Select(static domain => new WorkstationKernelDomainPayload(
                Domain: domain.Domain,
                Evaluations: domain.Evaluations,
                ThroughputPerMinute: domain.ThroughputPerMinute,
                LatencyMs: new WorkstationKernelLatencyPayload(
                    P50: domain.Latency.P50Ms,
                    P95: domain.Latency.P95Ms,
                    P99: domain.Latency.P99Ms),
                ReasonCoveragePercent: domain.ReasonCodeCoveragePercent,
                Drift: new WorkstationKernelDriftPayload(
                    Score: domain.ScoreDrift,
                    Severity: domain.SeverityDrift,
                    Methodology: "totalVariationDistance"),
                CriticalSeverityRate: new WorkstationKernelCriticalSeverityRatePayload(
                    ShortWindow: domain.CriticalRateShortWindow,
                    LongWindow: domain.CriticalRateLongWindow,
                    ShortWindowSamples: domain.CriticalRateShortWindowSamples,
                    LongWindowSamples: domain.CriticalRateLongWindowSamples,
                    JumpAlertActive: domain.CriticalJumpActive,
                    JumpAlertCount: domain.CriticalJumpAlertCount,
                    AlertThresholds: new WorkstationKernelAlertThresholdsPayload(
                        MinimumSampleCount: domain.CriticalJumpThresholds.MinimumSampleCount,
                        MinimumShortRate: domain.CriticalJumpThresholds.MinimumShortRate,
                        ZeroBaselineShortRate: domain.CriticalJumpThresholds.ZeroBaselineShortRate,
                        RelativeMultiplier: domain.CriticalJumpThresholds.RelativeMultiplier,
                        AbsoluteIncrease: domain.CriticalJumpThresholds.AbsoluteIncrease)),
                DeterminismMismatches: domain.DeterminismMismatches,
                LastUpdatedUtc: domain.LastUpdatedUtc)).ToArray());
    }

    private static string MapReconciliationStatus(ReconciliationRunDetail? reconciliation)
    {
        if (reconciliation is null)
        {
            return "NotStarted";
        }

        if (reconciliation.Summary.OpenBreakCount > 0)
        {
            return "BreaksOpen";
        }

        if (reconciliation.Summary.HasSecurityCoverageIssues)
        {
            return "SecurityCoverageOpen";
        }

        if (reconciliation.Summary.BreakCount > 0)
        {
            return "Resolved";
        }

        return "Balanced";
    }

    private static WorkstationReportingPayload BuildReportingPayload(HttpContext? context = null) =>
        context is null
            ? BuildUnavailableReportingPayload(BuildUnavailableReportingCapability(
                deployment: null,
                "The reporting workspace request context is unavailable."))
            : BuildEmbeddedReportingPayload(context);

    private static WorkstationReportingPayload BuildUnavailableReportingPayload(
        ReportingDeploymentCapabilityDto? deployment) =>
        new(
            ProfileCount: 0,
            RecommendedProfiles: [],
            Profiles: [],
            ReportPackDistributions: [],
            Summary: "Authoritative reporting is unavailable. Review the reporting deployment capability and readiness checks.",
            Templates: [],
            RecentRuns: [],
            DeploymentCapability: deployment);

    private static ReportAccessQueryContext BuildReportAccessQueryContext(HttpContext context)
    {
        var actor = EndpointAuthorization.TryResolveActor(context, out var resolvedActor)
            ? resolvedActor
            : null;
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return new ReportAccessQueryContext(
            ActorPrincipalId: actor,
            GroupPrincipalIds: EndpointAuthorization.ResolveReportGroupPrincipalIds(context),
            CompanyId: EndpointAuthorization.ResolveCompanyId(context),
            HasGlobalOverride: EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance),
            TenantId: tenant.TenantId,
            RequireBoundScope: true);
    }

    private static string BuildRunNotes(StrategyRunSummary run)
    {
        if (run.Promotion?.RequiresReview == true)
        {
            return run.Promotion.State switch
            {
                StrategyRunPromotionState.CandidateForPaper => "Completed backtest awaiting paper review.",
                StrategyRunPromotionState.CandidateForLive => "Paper run pending live promotion review.",
                StrategyRunPromotionState.RequiresCompletion => "Run must complete before promotion review can proceed.",
                _ => "Run is flagged for Accounting review."
            };
        }

        if (!string.IsNullOrWhiteSpace(run.LedgerReference) && !string.IsNullOrWhiteSpace(run.PortfolioId))
        {
            return "Run has portfolio and ledger drill-in coverage.";
        }

        if (!string.IsNullOrWhiteSpace(run.LedgerReference))
        {
            return "Run includes ledger drill-in coverage.";
        }

        if (!string.IsNullOrWhiteSpace(run.PortfolioId))
        {
            return "Run includes portfolio drill-in coverage.";
        }

        return run.Status switch
        {
            StrategyRunStatus.Running => "Active run with live workspace telemetry.",
            StrategyRunStatus.Completed => "Completed run available for comparison and export.",
            StrategyRunStatus.Failed => "Run completed with errors requiring review.",
            _ => "Run is available for workstation review."
        };
    }

    private static string FormatWindow(DateTimeOffset startedAt, DateTimeOffset? completedAt)
    {
        var end = completedAt ?? DateTimeOffset.UtcNow;
        var span = end - startedAt;

        if (span.TotalDays >= 1)
        {
            return $"{(int)Math.Round(span.TotalDays)}d";
        }

        if (span.TotalHours >= 1)
        {
            return $"{(int)Math.Round(span.TotalHours)}h";
        }

        if (span.TotalMinutes >= 1)
        {
            return $"{(int)Math.Round(span.TotalMinutes)}m";
        }

        return "0m";
    }

    private static string FormatRelativeTime(DateTimeOffset timestamp)
    {
        var span = DateTimeOffset.UtcNow - timestamp;

        if (span.TotalMinutes < 1)
        {
            return "just now";
        }

        if (span.TotalHours < 1)
        {
            return $"{(int)Math.Round(span.TotalMinutes)}m ago";
        }

        if (span.TotalDays < 1)
        {
            return $"{(int)Math.Round(span.TotalHours)}h ago";
        }

        return $"{(int)Math.Round(span.TotalDays)}d ago";
    }

    private static string FormatReturn(decimal? totalReturn, decimal? netPnl)
    {
        if (totalReturn is not null)
        {
            return FormatPercent(totalReturn.Value);
        }

        if (netPnl is not null)
        {
            return FormatCurrency(netPnl.Value);
        }

        return "n/a";
    }

    private static string FormatSharpeProxy(StrategyRunSummary run)
    {
        if (run.TotalReturn is null && run.NetPnl is null)
        {
            return "n/a";
        }

        var proxy = (run.TotalReturn ?? 0m) * 12m;
        if (run.NetPnl is not null)
        {
            proxy += Math.Sign(run.NetPnl.Value) * 0.25m;
        }

        return proxy.ToString("0.00", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Resolves the freshest available mark price for a symbol so that workstation
    /// position rows can display live unrealized P&amp;L and exposure instead of placeholders.
    /// Priority: BBO mid (or far-touch when one side is missing) → most recent trade
    /// price → null (caller falls back to cost basis).
    /// </summary>
    internal static decimal? ResolveLiveMark(string symbol, QuoteCollector? quotes, TradeDataCollector? trades)
        => ResolveLiveMarkWithObservation(symbol, quotes, trades).Price;

    private static (decimal? Price, DateOnly? ObservedOn) ResolveLiveMarkWithObservation(string symbol, QuoteCollector? quotes, TradeDataCollector? trades)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return (null, null);
        }

        if (quotes is not null && quotes.TryGet(symbol, out var bbo) && bbo is not null)
        {
            if (bbo.MidPrice is { } mid && mid > 0m)
            {
                return (mid, DateOnly.FromDateTime(bbo.Timestamp.UtcDateTime));
            }
            if (bbo.AskPrice > 0m)
            {
                return (bbo.AskPrice, DateOnly.FromDateTime(bbo.Timestamp.UtcDateTime));
            }
            if (bbo.BidPrice > 0m)
            {
                return (bbo.BidPrice, DateOnly.FromDateTime(bbo.Timestamp.UtcDateTime));
            }
        }

        if (trades is not null)
        {
            var recent = trades.GetRecentTrades(symbol, 1);
            if (recent.Count > 0 && recent[0].Price > 0m)
            {
                return (recent[0].Price, DateOnly.FromDateTime(recent[0].Timestamp.UtcDateTime));
            }
        }

        return (null, null);
    }

    private static string FormatPercent(decimal value)
        => $"{(value >= 0 ? "+" : string.Empty)}{(value * 100m).ToString("0.0", CultureInfo.InvariantCulture)}%";

    private static string FormatCurrency(decimal value)
    {
        var sign = value >= 0 ? "+" : "-";
        var absolute = Math.Abs(value);
        var scaled = absolute;
        var suffix = string.Empty;

        if (absolute >= 1_000_000m)
        {
            scaled = absolute / 1_000_000m;
            suffix = "M";
        }
        else if (absolute >= 1_000m)
        {
            scaled = absolute / 1_000m;
            suffix = "K";
        }

        return $"{sign}${scaled.ToString("0.##", CultureInfo.InvariantCulture)}{suffix}";
    }

    private static async Task<IReadOnlyList<ReconciliationBreakQueueItem>> GetBreakQueueItemsAsync(
        IServiceProvider services,
        ReconciliationBreakQueueScope scope,
        string? status,
        string? fundAccountId,
        Guid? ledgerBookId,
        CancellationToken ct)
    {
        var repository = services.GetService<IReconciliationBreakQueueRepository>()
            ?? throw new InvalidOperationException(
                "Reconciliation break queue repository is not registered.");
        return await GetBreakQueueItemsAsync(repository, scope, status, fundAccountId, ledgerBookId, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ReconciliationBreakQueueItem>> GetBreakQueueItemsAsync(
        IReconciliationBreakQueueRepository? repository,
        ReconciliationBreakQueueScope scope,
        string? status,
        string? fundAccountId,
        Guid? ledgerBookId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);

        ReconciliationBreakQueueStatus? parsed = null;
        if (Enum.TryParse<ReconciliationBreakQueueStatus>(status, ignoreCase: true, out var statusValue))
        {
            parsed = statusValue;
        }

        var items = await repository.GetAllAsync(scope, parsed, ct).ConfigureAwait(false);
        return items
            .Where(item => string.IsNullOrWhiteSpace(fundAccountId) ||
                           string.Equals(item.FundAccountId, fundAccountId, StringComparison.OrdinalIgnoreCase))
            .Where(item => !ledgerBookId.HasValue || item.LedgerBookId == ledgerBookId.Value)
            .ToArray();
    }

    private static Guid? ParseOptionalGuid(string? value)
        => Guid.TryParse(value, out var parsed) ? parsed : null;

    private static ReconciliationCalibrationSummaryDto BuildReconciliationCalibrationSummary(
        IReadOnlyList<ReconciliationBreakQueueItem> items,
        DateTimeOffset asOf)
    {
        var totalBreakCount = items.Count;
        var openBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open);
        var inReviewBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview);
        var resolvedBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved);
        var dismissedBreakCount = items.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed);
        var activeBreakCount = openBreakCount + inReviewBreakCount;
        var criticalOpenBreakCount = items.Count(static item =>
            (item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview) &&
            item.Severity == ReconciliationBreakSeverity.Critical);
        var pendingSignoffCount = items.Count(static item => RequiresCalibrationSignoff(item));
        var signedOffCount = items.Count(static item => IsSignedOff(item));
        var missingCalibrationMetadataCount = items.Count(static item => HasMissingCalibrationMetadata(item));

        var status = DetermineReconciliationCalibrationStatus(
            totalBreakCount,
            activeBreakCount,
            criticalOpenBreakCount,
            pendingSignoffCount,
            missingCalibrationMetadataCount);
        var profiles = items
            .GroupBy(static item => (
                Profile: NormalizeCalibrationValue(item.ToleranceProfileId, "unassigned-profile"),
                Route: NormalizeCalibrationValue(item.ExceptionRoute, "operations-triage")))
            .Select(BuildCalibrationProfileSummary)
            .OrderByDescending(static profile => profile.HighestSeverity)
            .ThenBy(static profile => profile.ToleranceProfileId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static profile => profile.ExceptionRoute, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ReconciliationCalibrationSummaryDto(
            AsOf: asOf,
            Status: status,
            Summary: BuildReconciliationCalibrationSummaryText(
                status,
                totalBreakCount,
                activeBreakCount,
                criticalOpenBreakCount,
                pendingSignoffCount,
                missingCalibrationMetadataCount,
                profiles.Length),
            TotalBreakCount: totalBreakCount,
            ActiveBreakCount: activeBreakCount,
            OpenBreakCount: openBreakCount,
            InReviewBreakCount: inReviewBreakCount,
            ResolvedBreakCount: resolvedBreakCount,
            DismissedBreakCount: dismissedBreakCount,
            CriticalOpenBreakCount: criticalOpenBreakCount,
            PendingSignoffCount: pendingSignoffCount,
            SignedOffCount: signedOffCount,
            MissingCalibrationMetadataCount: missingCalibrationMetadataCount,
            Profiles: profiles)
        {
            BreakCountTrend = activeBreakCount - resolvedBreakCount,
            AutoMatchRate = CalculateAutoMatchRate(totalBreakCount, activeBreakCount),
            T0ClosureRate = CalculateT0ClosureRate(totalBreakCount, resolvedBreakCount, dismissedBreakCount),
            BreakCountAlertThreshold = 25,
            AutoMatchRateAlertThreshold = 0.85m,
            T0ClosureRateAlertThreshold = 0.90m,
            RootCauses = ReconciliationRootCauseReport.Build(items)
        };
    }

    private static async Task<ReconciliationBreakQueueTransitionResult> ReviewBreakAsync(
        IServiceProvider services,
        ReconciliationBreakQueueScope scope,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct)
    {
        var repository = services.GetService<IReconciliationBreakQueueRepository>();
        return await ReviewBreakAsync(repository, scope, request, ct).ConfigureAwait(false);
    }

    private static async Task<ReconciliationBreakQueueTransitionResult> ReviewBreakAsync(
        IReconciliationBreakQueueRepository? repository,
        ReconciliationBreakQueueScope scope,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct)
    {
        if (repository is null)
        {
            return new ReconciliationBreakQueueTransitionResult(
                ReconciliationBreakQueueTransitionStatus.NotFound,
                Item: null,
                Error: "Reconciliation break queue repository is not registered.");
        }

        return await repository.StartReviewAsync(scope, request, ct).ConfigureAwait(false);
    }

    private static string ResolveCurrentActor(HttpContext context)
    {
        if (context.Items[LoginSessionMiddleware.CurrentUserKey] is string currentUser && !string.IsNullOrWhiteSpace(currentUser))
        {
            return currentUser;
        }

        if (context.User.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(context.User.Identity.Name))
        {
            return context.User.Identity.Name!;
        }

        return "operator";
    }

    /// <summary>
    /// Who may read reconciliation break records, wherever they surface: the break-queue routes, and
    /// the operator inbox, which contributes the same records as work items.
    /// <para>
    /// Deliberately a superset of <see cref="HasReconciliationMutationPermission"/> -- a profile that
    /// can act on casework must be able to load the queue it acts on, and a permission override need
    /// not match the bundled roles, so ManageDirectLending cannot be assumed to arrive alongside the
    /// view grants.
    /// </para>
    /// <para>
    /// ViewTrades is deliberately absent. It cannot act on casework at all, and the records carry
    /// strategy and run identifiers, variances, reasons, assignees, sign-off history, counterparties
    /// and resolution notes. Kept here rather than only on the route declarations because the inbox
    /// reaches these records without passing one: a helper the declarations disagree with is not a
    /// stricter gate, it is an unreachable check on one path and an open one on the other.
    /// </para>
    /// </summary>
    private static bool CanViewReconciliationBreakQueue(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.ViewDirectLending, UserPermission.ManageDirectLending,
            UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance);

    private static bool CanMutateReconciliationBreakQueue(HttpContext context)
        => HasReconciliationMutationPermission(context);

    private static bool HasPermission(HttpContext context, UserPermission requiredPermission)
        => EndpointAuthorization.HasPermission(context, requiredPermission);

    private static bool HasReconciliationMutationPermission(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.AdminMaintenance,
            UserPermission.ManageDirectLending,
            UserPermission.ModifySecurityMaster);

    private static bool HasOperationsContinuityReadPermission(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.ViewDirectLending,
            UserPermission.ViewSecurityMaster,
            UserPermission.ManageDirectLending,
            UserPermission.ModifySecurityMaster,
            UserPermission.AdminMaintenance);

    private static bool HasOperationsContinuityMutationPermission(HttpContext context)
        => HasReconciliationMutationPermission(context);

    private static bool HasFundAccountEvidenceMutationPermission(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.AdminMaintenance,
            UserPermission.ManageDirectLending);

    private static bool HasGovernedWorkflowReopenPermission(HttpContext context)
        => EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance);

    private static bool HasSecurityMasterOverrideApprovalPermission(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.AdminMaintenance,
            UserPermission.ModifySecurityMaster);

    private static bool TryResolveCurrentUser(HttpContext context, out string currentUser)
        => EndpointAuthorization.TryResolveActor(context, out currentUser);

    private static StrategyRunStatus? ParseStrategyRunStatus(string? status)
        => Enum.TryParse<StrategyRunStatus>(status, ignoreCase: true, out var parsed) ? parsed : null;

    private static OperationsWorkflowStatusDto? ParseOperationsWorkflowStatus(string? status)
        => Enum.TryParse<OperationsWorkflowStatusDto>(status, ignoreCase: true, out var parsed) ? parsed : null;

    private static IResult MissingOperationsPayload(string field, string message)
        => Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [field] = [message]
        });

    private static IResult OperationsTransitionResult(OperationsTransitionResultDto result, JsonSerializerOptions jsonOptions)
    {
        if (result.Success)
        {
            return Results.Json(result, jsonOptions);
        }

        return result.ErrorCode switch
        {
            "NOT_FOUND" => Results.NotFound(result),
            "VERSION_MISMATCH" => Results.Conflict(result),
            "WORKFLOW_ALREADY_EXISTS" => Results.Conflict(result),
            "INVALID_STATE_TRANSITION" => Results.Conflict(result),
            _ => Results.Json(result, jsonOptions, statusCode: StatusCodes.Status400BadRequest)
        };
    }

    private static async Task<IResult> GetRunContinuityResultAsync(string runId, HttpContext context, JsonSerializerOptions jsonOptions)
    {
        var continuityService = context.RequestServices.GetService<StrategyRunContinuityService>();
        if (continuityService is null)
        {
            return Results.Problem("Strategy run continuity service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
        }

        var detail = await continuityService.GetRunContinuityAsync(runId, context.RequestAborted).ConfigureAwait(false);
        return detail is null
            ? Results.NotFound()
            : Results.Json(new StrategyRunContinuityDto(
                detail.Run,
                detail.Lineage,
                detail.CashFlow,
                detail.Reconciliation,
                detail.ContinuityStatus), jsonOptions);
    }

    private static IResult ServeWorkstationIndex(IWebHostEnvironment environment)
    {
        var root = environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot");
        var indexPath = Path.Combine(root, "workstation", "index.html");

        return File.Exists(indexPath)
            ? Results.File(indexPath, "text/html")
            : Results.NotFound(new
            {
                error = "Workstation bundle not found.",
                message = "Build the canonical tree (src/Meridian.Ui/wwwroot/workstation) with 'npm --prefix src/Meridian.Ui/dashboard run build' before opening /workstation."
            });
    }

    private sealed record ProviderTrustRationalePayload(
        string Status,
        string TrustScore,
        string SignalSource,
        string ReasonCode,
        string RecommendedAction,
        string GateImpact);
}
