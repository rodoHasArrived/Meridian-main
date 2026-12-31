using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Backtesting.StrategyBuilder;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Strategy builder endpoints: the vocabulary, validation, saved definitions, and research
/// backtests for strategies described as data.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapStrategyBuilderEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        MapStrategyBuilderEconomicEndpoints(group);
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderCatalog), () =>
            Results.Json(StrategyBuilderCatalog.Describe(), StrategyBuilderJsonContext.Default.StrategyBuilderCatalog))
        .WithName("GetStrategyBuilderCatalog").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyBuilderCatalog>(200);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderExamples), () =>
            Results.Json(StrategyBuilderBacktestService.Examples, StrategyBuilderJsonContext.Default.IReadOnlyListStrategyBuilderExample))
        .WithName("GetStrategyBuilderExamples").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyBuilderExample>>(200);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderValidate), async (HttpContext context) =>
        {
            var (definition, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyDefinition).ConfigureAwait(false);
            if (definition is null)
                return problem!;

            // Without the service there is no Security Master to consult; the definition is still checked.
            var validation = context.RequestServices.GetService<StrategyBuilderBacktestService>() is { } service
                ? await service.ValidateAsync(definition, ct: context.RequestAborted).ConfigureAwait(false)
                : StrategyBuilderValidation.Of(definition);
            return Results.Json(validation, StrategyBuilderJsonContext.Default.StrategyBuilderValidation);
        })
        .WithName("ValidateStrategyBuilderDefinition")
        .DeclareNonMutating("Checks the posted strategy definition in memory with StrategyDefinitionValidator and reads what the Security Master records about its instruments through the read-only query service; nothing is stored. Saving a definition is a separate route.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyBuilderValidation>(200)
        .Produces(400);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDefinitions), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyDefinitionStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            return Results.Json(
                await store.ListAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.IReadOnlyListStrategyBuilderDefinitionSummary);
        })
        .WithName("GetStrategyBuilderDefinitions").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<IReadOnlyList<StrategyBuilderDefinitionSummary>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDefinitionById), async (string definitionId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyDefinitionStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            var saved = await store.GetAsync(scope.TenantId!, scope.CompanyId!, definitionId, context.RequestAborted).ConfigureAwait(false);
            return saved is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The strategy definition was not found.")
                : Results.Json(saved, StrategyBuilderJsonContext.Default.StrategyBuilderSavedDefinition);
        })
        .WithName("GetStrategyBuilderDefinition").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderSavedDefinition>(200)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDefinitions), async (HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderSaveRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (request.Definition is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "A strategy definition is required.");
            if (context.RequestServices.GetService<StrategyDefinitionStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            var (status, saved) = await store.SaveAsync(
                scope.TenantId!, scope.CompanyId!, actor, request.Definition, request.DefinitionId, request.ExpectedRevision,
                context.RequestAborted).ConfigureAwait(false);
            return status switch
            {
                StrategyDefinitionSaveStatus.InvalidId => StrategyBuilderProblem(
                    StatusCodes.Status400BadRequest,
                    "The definition needs an identifier of lower-case letters, digits and hyphens (at most 64), or a name one can be derived from."),
                StrategyDefinitionSaveStatus.Conflict => StrategyBuilderProblem(
                    StatusCodes.Status409Conflict,
                    saved is null
                        ? "The definition no longer exists. Save it as a new definition."
                        : "The saved definition changed. Reopen the latest revision before saving.",
                    saved?.Revision),
                _ => Results.Json(
                    new StrategyBuilderSaveResponse(saved!, StrategyBuilderValidation.Of(saved!.Definition)),
                    StrategyBuilderJsonContext.Default.StrategyBuilderSaveResponse)
            };
        })
        .WithName("SaveStrategyBuilderDefinition").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderSaveResponse>(200)
        .Produces(400)
        .Produces(403)
        .Produces(409)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDefinitionById), async (string definitionId, string? revision, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (string.IsNullOrWhiteSpace(revision))
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "The revision being deleted is required.");
            if (context.RequestServices.GetService<StrategyDefinitionStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            return await store.DeleteAsync(scope.TenantId!, scope.CompanyId!, definitionId, revision, context.RequestAborted).ConfigureAwait(false) switch
            {
                null => StrategyBuilderProblem(StatusCodes.Status404NotFound, "The strategy definition was not found."),
                false => StrategyBuilderProblem(StatusCodes.Status409Conflict, "The saved definition changed. Reopen the latest revision before deleting."),
                true => Results.NoContent()
            };
        })
        .WithName("DeleteStrategyBuilderDefinition").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces(204)
        .Produces(400)
        .Produces(403)
        .Produces(404)
        .Produces(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderRunBacktest), async (HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderBacktestService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var response = await service.RunAsync(request, ct).ConfigureAwait(false);
            return Results.Json(
                response,
                StrategyBuilderJsonContext.Default.StrategyBuilderBacktestResponse,
                statusCode: response.Summary is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("RunStrategyBuilderBacktest")
        .DeclareNonMutating("Replays stored daily bars through the posted strategy definition in memory and returns the result; StrategyBuilderBacktestService writes nothing, records no run, and grants no trading authority.")
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderBacktestResponse>(200)
        .Produces<StrategyBuilderBacktestResponse>(400)
        .Produces(403)
        .Produces(501);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderSweep, "RunStrategyBuilderSweep",
            StrategyBuilderJsonContext.Default.StrategyBuilderSweepRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderSweepResponse,
            (StrategyBuilderResearchService service, StrategyBuilderSweepRequest request, CancellationToken ct) => service.SweepAsync(request, ct),
            response => response.Runs is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderWalkForward, "RunStrategyBuilderWalkForward",
            StrategyBuilderJsonContext.Default.StrategyBuilderWalkForwardRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderWalkForwardResponse,
            (StrategyBuilderResearchService service, StrategyBuilderWalkForwardRequest request, CancellationToken ct) => service.WalkForwardAsync(request, ct),
            response => response.Windows is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderCostSensitivity, "RunStrategyBuilderCostSensitivity",
            StrategyBuilderJsonContext.Default.StrategyBuilderCostSensitivityRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderCostSensitivityResponse,
            (StrategyBuilderResearchService service, StrategyBuilderCostSensitivityRequest request, CancellationToken ct) => service.CostSensitivityAsync(request, ct),
            response => response.Runs is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderProviderSensitivity, "RunStrategyBuilderProviderSensitivity",
            StrategyBuilderJsonContext.Default.StrategyBuilderProviderSensitivityRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderProviderSensitivityResponse,
            (StrategyBuilderResearchService service, StrategyBuilderProviderSensitivityRequest request, CancellationToken ct) => service.ProviderSensitivityAsync(request, ct),
            response => response.Runs is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderDecisiveDays, "RunStrategyBuilderDecisiveDays",
            StrategyBuilderJsonContext.Default.StrategyBuilderDecisiveDaysRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderDecisiveDaysResponse,
            (StrategyBuilderResearchService service, StrategyBuilderDecisiveDaysRequest request, CancellationToken ct) => service.DecisiveDaysAsync(request, ct),
            response => response.Days is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderPeriods, "RunStrategyBuilderPeriods",
            StrategyBuilderJsonContext.Default.StrategyBuilderPeriodRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderPeriodResponse,
            (StrategyBuilderResearchService service, StrategyBuilderPeriodRequest request, CancellationToken ct) => service.PeriodsAsync(request, ct),
            response => response.Periods is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderCombination, "RunStrategyBuilderCombination",
            StrategyBuilderJsonContext.Default.StrategyBuilderCombinationRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderCombinationResponse,
            (StrategyBuilderResearchService service, StrategyBuilderCombinationRequest request, CancellationToken ct) => service.CombineAsync(request, ct),
            response => response.Combined is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderPlacebo, "RunStrategyBuilderPlacebo",
            StrategyBuilderJsonContext.Default.StrategyBuilderPlaceboRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderPlaceboResponse,
            (StrategyBuilderResearchService service, StrategyBuilderPlaceboRequest request, CancellationToken ct) => service.PlaceboAsync(request, ct),
            response => response.Result is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderScanUniverse, "RunStrategyBuilderUniverseScan",
            StrategyBuilderJsonContext.Default.StrategyBuilderUniverseScanRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderUniverseScanResponse,
            (StrategyBuilderScanService service, StrategyBuilderUniverseScanRequest request, CancellationToken ct) => service.ScanUniverseAsync(request, ct),
            response => response.Rows is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderScanSignals, "RunStrategyBuilderSignalScan",
            StrategyBuilderJsonContext.Default.StrategyBuilderSignalScanRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderSignalScanResponse,
            (StrategyBuilderScanService service, StrategyBuilderSignalScanRequest request, CancellationToken ct) => service.ScanSignalsAsync(request, ct),
            response => response.Rows is not null);

        MapStrategyBuilderStudy(
            group, jsonOptions, UiApiRoutes.WorkstationStrategyBuilderScanPairs, "RunStrategyBuilderPairStatistics",
            StrategyBuilderJsonContext.Default.StrategyBuilderPairStatisticsRequest,
            StrategyBuilderJsonContext.Default.StrategyBuilderPairStatisticsResponse,
            (StrategyBuilderScanService service, StrategyBuilderPairStatisticsRequest request, CancellationToken ct) => service.PairStatisticsAsync(request, ct),
            response => response.Rows is not null);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderScanSymbols), async (DateOnly from, DateOnly to, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderScanService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            return Results.Json(
                await service.StoredSymbolsAsync(from, to, context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.IReadOnlyListString);
        })
        .WithName("GetStrategyBuilderScanSymbols").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<string>>(200)
        .Produces(400)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderBarVersions), async (
            string symbols, DateOnly from, DateOnly to, DateTimeOffset? receivedThrough, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderBarVersionService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            var names = symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (StrategyBuilderBarVersionService.Problem(names, from, to) is { } problem)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, problem);
            return Results.Json(
                await service.ListAsync(names, from, to, receivedThrough, context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.StrategyBuilderBarVersionsResponse);
        })
        .WithName("GetStrategyBuilderBarVersions").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyBuilderBarVersionsResponse>(200)
        .Produces(400)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderSavedScans), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderSavedScanStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            return Results.Json(
                await store.ListAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.IReadOnlyListStrategyBuilderSavedScan);
        })
        .WithName("GetStrategyBuilderSavedScans").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<IReadOnlyList<StrategyBuilderSavedScan>>(200)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderSavedScans), async (HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderSaveScanRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (request.Scan?.Definition is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "A scan with a strategy definition is required.");
            if (context.RequestServices.GetService<StrategyBuilderSavedScanStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            var saved = await store.SaveAsync(scope.TenantId!, scope.CompanyId!, actor, request.Name, request.Scan, context.RequestAborted).ConfigureAwait(false);
            return saved is null
                ? StrategyBuilderProblem(StatusCodes.Status409Conflict, $"At most {StrategyBuilderSavedScanStore.MaxScans} scans can be kept. Delete some before saving another.")
                : Results.Json(saved, StrategyBuilderJsonContext.Default.StrategyBuilderSavedScan);
        })
        .WithName("SaveStrategyBuilderScan").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderSavedScan>(200)
        .Produces(400)
        .Produces(403)
        .Produces(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderSavedScanRun), async (string scanId, DateOnly? asOf, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestServices.GetService<StrategyBuilderSavedScanStore>() is not { } store
                || context.RequestServices.GetService<StrategyBuilderScanService>() is not { } scans)
            {
                return StrategyBuilderUnavailable(jsonOptions);
            }

            var scope = ResolveStrategyRunReadScope(context);
            if (await store.GetAsync(scope.TenantId!, scope.CompanyId!, scanId, ct).ConfigureAwait(false) is not { } saved)
                return StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved scan was not found.");

            var result = await scans.ScanSignalsAsync(saved.Scan with { AsOf = asOf }, ct).ConfigureAwait(false);
            if (result.Rows is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, result.Error ?? "The scan could not run.");

            var run = await store.RecordRunAsync(scope.TenantId!, scope.CompanyId!, scanId, result, ct).ConfigureAwait(false);
            return run is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved scan was deleted while it ran.")
                : Results.Json(run, StrategyBuilderJsonContext.Default.StrategyBuilderSavedScanRun);
        })
        .WithName("RunStrategyBuilderSavedScan").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderSavedScanRun>(200)
        .Produces(400)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderSavedScanById), async (string scanId, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestServices.GetService<StrategyBuilderSavedScanStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            return await store.DeleteAsync(scope.TenantId!, scope.CompanyId!, scanId, context.RequestAborted).ConfigureAwait(false)
                ? Results.NoContent()
                : StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved scan was not found.");
        })
        .WithName("DeleteStrategyBuilderSavedScan").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces(204)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDividends), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderDividendStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            return Results.Json(
                await store.ListAsync(context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.IReadOnlyListStrategyBuilderDividendSummary);
        })
        .WithName("GetStrategyBuilderDividends").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyBuilderDividendSummary>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDividendsBySymbol), async (string symbol, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderDividendStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            var history = await store.GetAsync(symbol, context.RequestAborted).ConfigureAwait(false);
            return history is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "No dividend history is recorded for that symbol.")
                : Results.Json(history, StrategyBuilderJsonContext.Default.StrategyBuilderDividendHistory);
        })
        .WithName("GetStrategyBuilderDividendHistory").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyBuilderDividendHistory>(200)
        .Produces(404)
        .Produces(501);

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDividendsBySymbol), async (string symbol, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDividendImportRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDividendStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var result = await store.SaveAsync(symbol, request, actor, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(
                result,
                StrategyBuilderJsonContext.Default.StrategyBuilderDividendImportResult,
                statusCode: result.History is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("SaveStrategyBuilderDividendHistory").RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDividendImportResult>(200)
        .Produces<StrategyBuilderDividendImportResult>(400)
        .Produces(403)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDividendsBySymbol), async (string symbol, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestServices.GetService<StrategyBuilderDividendStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            return await store.DeleteAsync(symbol, context.RequestAborted).ConfigureAwait(false)
                ? Results.NoContent()
                : StrategyBuilderProblem(StatusCodes.Status404NotFound, "No dividend history is recorded for that symbol.");
        })
        .WithName("DeleteStrategyBuilderDividendHistory").RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces(204)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        MapStrategyBuilderDiscoveryEndpoints(group, jsonOptions);
        MapStrategyBuilderEvidenceEndpoints(group, jsonOptions);
        MapResearchUsingPriceEndpoint(group);
        MapStrategyBuilderTrialEndpoints(group, jsonOptions);
        MapStrategyBuilderStudyRunEndpoints(group, jsonOptions);
        MapResearchProjectEndpoints(group);
    }

    /// <summary>Maps one research study: a posted request answered from repeated in-memory backtests.</summary>
    private static void MapStrategyBuilderStudy<TService, TRequest, TResponse>(
        RouteGroupBuilder group,
        JsonSerializerOptions jsonOptions,
        string route,
        string name,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        Func<TService, TRequest, CancellationToken, Task<TResponse>> run,
        Func<TResponse, bool> succeeded)
        where TService : class
        where TRequest : class
    {
        group.MapPost(WorkstationSubroute(route), async (HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, requestType).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<TService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var response = await run(service, request, ct).ConfigureAwait(false);
            return Results.Json(
                response, responseType,
                statusCode: succeeded(response) ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        })
        .WithName(name)
        .DeclareNonMutating("Replays stored daily bars through the posted strategy definition or definitions in memory and returns the comparison; the strategy builder research and scan services write nothing, record no run, and grant no trading authority.")
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<TResponse>(200)
        .Produces<TResponse>(400)
        .Produces(403)
        .Produces(501);
    }

    private static IResult StrategyBuilderUnavailable(JsonSerializerOptions jsonOptions) =>
        StrategyBuilderProblem(StatusCodes.Status501NotImplemented, "The strategy builder is not configured on this host.");

    private static IResult StrategyBuilderProblem(int statusCode, string error, string? currentRevision = null) =>
        Results.Json(new StrategyBuilderError(error, currentRevision), StrategyBuilderJsonContext.Default.StrategyBuilderError, statusCode: statusCode);

    /// <summary>
    /// Reads a request body with the builder's own JSON contract. Returns the value, or a 400
    /// result explaining why the body could not be read.
    /// </summary>
    private static async Task<(T? Value, IResult? Problem)> ReadStrategyBuilderBodyAsync<T>(HttpContext context, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            var value = await JsonSerializer.DeserializeAsync(context.Request.Body, typeInfo, context.RequestAborted).ConfigureAwait(false);
            return value is null
                ? (null, StrategyBuilderProblem(StatusCodes.Status400BadRequest, "A request body is required."))
                : (value, null);
        }
        catch (JsonException ex)
        {
            return (null, StrategyBuilderProblem(StatusCodes.Status400BadRequest, $"The request body is not valid: {ex.Message}"));
        }
    }
}
