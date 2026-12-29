using System.Text.Json;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Strategy builder discovery: screen stored instruments against typed criteria, compare
/// candidates, keep screens to rerun, freeze shortlists as research populations and backtest a
/// population. Research only: nothing here places, stages or authorises an order.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapStrategyBuilderDiscoveryEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoveryScreen), async (HttpContext context, CancellationToken ct) =>
        {
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var result = await service.ScreenAsync(request, ct).ConfigureAwait(false);
            return Results.Json(result, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryResponse,
                statusCode: result.Rows is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("RunStrategyBuilderDiscoveryScreen")
        .DeclareNonMutating("Reads stored daily bars, the Security Master and retained EDGAR research datasets through read-only paths and evaluates the posted screen in memory; nothing is stored, no run is recorded and no trading authority is granted. Saving a screen or freezing a population are separate routes.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoveryResponse>(200)
        .Produces<StrategyBuilderDiscoveryResponse>(400)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoveryCompare), async (HttpContext context, CancellationToken ct) =>
        {
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryCompareRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var result = await service.CompareAsync(request, ct).ConfigureAwait(false);
            return Results.Json(result, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryCompareResponse,
                statusCode: result.Error is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        })
        .WithName("CompareStrategyBuilderDiscoveryCandidates")
        .DeclareNonMutating("Reads stored daily bars and the Security Master through read-only paths and aligns the posted candidates in memory; nothing is stored.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoveryCompareResponse>(200)
        .Produces<StrategyBuilderDiscoveryCompareResponse>(400)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoverySourceStability), async (HttpContext context, CancellationToken ct) =>
        {
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryStabilityRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var result = await StrategyBuilderDiscoverySourceStability.CheckAsync(service, request, ct).ConfigureAwait(false);
            return Results.Json(result, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryStabilityResponse,
                statusCode: result.Rows is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("CheckStrategyBuilderDiscoverySourceStability")
        .DeclareNonMutating("Reads stored daily bars and the Security Master through read-only paths and evaluates the posted screen once per stored source in memory; nothing is stored, no source is chosen and no trading authority is granted.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoveryStabilityResponse>(200)
        .Produces<StrategyBuilderDiscoveryStabilityResponse>(400)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoveryPortfolioContext), async (HttpContext context, CancellationToken ct) =>
        {
            // Holdings are trade data: the caller must be able to read trades, and sees only the
            // accounts that authority is scoped to, exactly as the portfolio exposure view does.
            if (!HasPermission(context, UserPermission.ViewTrades))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryPortfolioRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            if (context.RequestServices.GetService<IAggregatePortfolioService>() is not { } aggregator)
                return StrategyBuilderProblem(StatusCodes.Status503ServiceUnavailable, "Holdings are not available on this host, so candidates cannot be related to them.");

            var scoped = await FilterToAuthorizedAccountsAsync(context, aggregator.GetAggregatedPositions()).ConfigureAwait(false);
            var holdings = scoped
                .SelectMany(position => position.Contributions.Select(contribution =>
                    new StrategyBuilderDiscoveryHolding(position.Symbol, contribution.Quantity,
                        ContributionGross(contribution), contribution.CostBasisCurrency)))
                .ToArray();
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var result = await StrategyBuilderDiscoveryPortfolioContext.AssessAsync(service, request, holdings, clock.GetUtcNow(), ct).ConfigureAwait(false);
            return Results.Json(result, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryPortfolioResponse,
                statusCode: result.Rows is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("GetStrategyBuilderDiscoveryPortfolioContext")
        .DeclareNonMutating("Reads the caller's account-scoped current holdings and the Security Master through read-only paths and relates the posted candidates to them in memory; nothing is stored, ordered, staged or reserved.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoveryPortfolioResponse>(200)
        .Produces<StrategyBuilderDiscoveryPortfolioResponse>(400)
        .Produces(403)
        .Produces(501)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoverySavedScreens), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            return Results.Json(
                await store.ListScreensAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.IReadOnlyListStrategyBuilderDiscoverySavedScreen);
        })
        .WithName("GetStrategyBuilderDiscoverySavedScreens").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<IReadOnlyList<StrategyBuilderDiscoverySavedScreen>>(200)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoverySavedScreens), async (HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySaveRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (request.Screen is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "A screen is required.");
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            var saved = await store.SaveScreenAsync(scope.TenantId!, scope.CompanyId!, actor, request.Name, request.Screen, context.RequestAborted).ConfigureAwait(false);
            return saved is null
                ? StrategyBuilderProblem(StatusCodes.Status409Conflict, $"At most {StrategyBuilderDiscoveryStore.MaxScreens} screens can be kept. Delete some before saving another.")
                : Results.Json(saved, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen);
        })
        .WithName("SaveStrategyBuilderDiscoveryScreen").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoverySavedScreen>(200)
        .Produces(400)
        .Produces(403)
        .Produces(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoverySavedScreenRun), async (string screenId, DateOnly? asOf, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store
                || context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } service)
            {
                return StrategyBuilderUnavailable(jsonOptions);
            }

            var scope = ResolveStrategyRunReadScope(context);
            if (await store.GetScreenAsync(scope.TenantId!, scope.CompanyId!, screenId, ct).ConfigureAwait(false) is not { } saved)
                return StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved screen was not found.");

            // A cancelled run throws before anything is recorded, so it cannot pass for a complete one.
            var result = await service.ScreenAsync(saved.Screen with { AsOf = asOf }, ct).ConfigureAwait(false);
            if (result.Rows is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, result.Error ?? "The screen could not run.");

            var run = await store.RecordRunAsync(scope.TenantId!, scope.CompanyId!, screenId, result, ct).ConfigureAwait(false);
            return run is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved screen was deleted while it ran.")
                : Results.Json(run, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedRun);
        })
        .WithName("RunStrategyBuilderDiscoverySavedScreen").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoverySavedRun>(200)
        .Produces(400)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoverySavedScreenMonitor), async (string screenId, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryMonitorRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            return await store.SetMonitorAsync(scope.TenantId!, scope.CompanyId!, screenId, request.Enabled, actor, context.RequestAborted).ConfigureAwait(false) is { } saved
                ? Results.Json(saved, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen)
                : StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved screen was not found.");
        })
        .WithName("SetStrategyBuilderDiscoverySavedScreenMonitor").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoverySavedScreen>(200)
        .Produces(400)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoverySavedScreenReview), async (string screenId, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryReviewRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            return await store.MarkReviewedAsync(scope.TenantId!, scope.CompanyId!, screenId, actor, request.Through, context.RequestAborted).ConfigureAwait(false) is { } saved
                ? Results.Json(saved, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoverySavedScreen)
                : StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved screen was not found.");
        })
        .WithName("ReviewStrategyBuilderDiscoverySavedScreenRuns").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderDiscoverySavedScreen>(200)
        .Produces(400)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderDiscoverySavedScreenById), async (string screenId, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            return await store.DeleteScreenAsync(scope.TenantId!, scope.CompanyId!, screenId, context.RequestAborted).ConfigureAwait(false)
                ? Results.NoContent()
                : StrategyBuilderProblem(StatusCodes.Status404NotFound, "The saved screen was not found.");
        })
        .WithName("DeleteStrategyBuilderDiscoverySavedScreen").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces(204)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderPopulations), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            return Results.Json(
                await store.ListPopulationsAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.IReadOnlyListStrategyBuilderResearchPopulation);
        })
        .WithName("GetStrategyBuilderPopulations").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<IReadOnlyList<StrategyBuilderResearchPopulation>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderPopulationById), async (string populationId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            return await store.GetPopulationAsync(scope.TenantId!, scope.CompanyId!, populationId, context.RequestAborted).ConfigureAwait(false) is { } population
                ? Results.Json(population, StrategyBuilderJsonContext.Default.StrategyBuilderResearchPopulation)
                : StrategyBuilderProblem(StatusCodes.Status404NotFound, "The research population was not found.");
        })
        .WithName("GetStrategyBuilderPopulation").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderResearchPopulation>(200)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderPopulations), async (HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderPopulationCreateRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (request.Screen is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "A screen is required.");
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store
                || context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } service)
            {
                return StrategyBuilderUnavailable(jsonOptions);
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            // The shortlist is screened here, not taken from the client, so the population is
            // exactly what the recorded screen selects.
            var result = await service.ScreenAsync(request.Screen, ct).ConfigureAwait(false);
            if (result.Rows is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, result.Error ?? "The screen could not run.");
            if (!result.Complete)
                return StrategyBuilderProblem(StatusCodes.Status409Conflict, "Some candidates could not be read, so the shortlist is not complete and was not frozen. Rerun when the data can be read.");
            if (result.Shortlist is not { Count: > 0 })
                return StrategyBuilderProblem(StatusCodes.Status409Conflict, "The screen shortlists nothing, so there is no population to freeze.");

            var symbols = result.Rows.Select(row => row.Symbol).ToArray();
            var effective = StrategyBuilderDiscoveryService.Effective(request.Screen, result.AsOf, symbols);

            StrategyBuilderPopulationSourceCheck? sourceCheck = null;
            if (request.CrossCheckSources)
            {
                // Same screen, same date, read once per source. The population keeps what each
                // member's standing depended on; it does not choose a source.
                var check = await StrategyBuilderDiscoverySourceStability.CheckAsync(
                    service, new StrategyBuilderDiscoveryStabilityRequest(effective, request.Sources), ct).ConfigureAwait(false);
                if (check.Rows is null)
                    return StrategyBuilderProblem(StatusCodes.Status409Conflict, $"The shortlist could not be cross-checked against each source, so it was not frozen: {check.Error}");
                if (!check.Complete)
                    return StrategyBuilderProblem(StatusCodes.Status409Conflict, "Some candidates could not be read under some source, so the cross-check is not complete and the shortlist was not frozen.");
                sourceCheck = StrategyBuilderDiscoverySourceStability.ForPopulation(check, result);
            }

            var scope = ResolveStrategyRunReadScope(context);
            var population = await store.CreatePopulationAsync(scope.TenantId!, scope.CompanyId!, actor, request.Name, effective, result, sourceCheck, ct).ConfigureAwait(false);
            return population is null
                ? StrategyBuilderProblem(StatusCodes.Status409Conflict, $"At most {StrategyBuilderDiscoveryStore.MaxPopulations} research populations can be kept.")
                : Results.Json(population, StrategyBuilderJsonContext.Default.StrategyBuilderResearchPopulation);
        })
        .WithName("CreateStrategyBuilderPopulation").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderResearchPopulation>(200)
        .Produces(400)
        .Produces(403)
        .Produces(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderPopulationReadiness), async (string populationId, HttpContext context, CancellationToken ct) =>
        {
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderPopulationReadinessRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store
                || context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } discovery)
            {
                return StrategyBuilderUnavailable(jsonOptions);
            }

            var scope = ResolveStrategyRunReadScope(context);
            if (await store.GetPopulationAsync(scope.TenantId!, scope.CompanyId!, populationId, ct).ConfigureAwait(false) is not { } population)
                return StrategyBuilderProblem(StatusCodes.Status404NotFound, "The research population was not found.");

            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var result = await StrategyBuilderPopulationReadiness.CheckAsync(discovery, population, request,
                DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct).ConfigureAwait(false);
            return Results.Json(result, StrategyBuilderJsonContext.Default.StrategyBuilderPopulationReadinessResponse,
                statusCode: result.Members is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("CheckStrategyBuilderPopulationReadiness")
        .DeclareNonMutating("Reads a frozen research population, the Security Master and stored daily bars through read-only paths and judges each member's history against the posted window in memory; the population is not changed, nothing is stored and no trading authority is granted.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderPopulationReadinessResponse>(200)
        .Produces<StrategyBuilderPopulationReadinessResponse>(400)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderPopulationScan), async (string populationId, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderPopulationScanRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (request.Backtest?.Definition is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "A backtest request with a strategy definition is required.");
            if (context.RequestServices.GetService<StrategyBuilderDiscoveryStore>() is not { } store
                || context.RequestServices.GetService<StrategyBuilderDiscoveryService>() is not { } discovery
                || context.RequestServices.GetService<StrategyBuilderScanService>() is not { } scans)
            {
                return StrategyBuilderUnavailable(jsonOptions);
            }

            var scope = ResolveStrategyRunReadScope(context);
            if (await store.GetPopulationAsync(scope.TenantId!, scope.CompanyId!, populationId, ct).ConfigureAwait(false) is not { } population)
                return StrategyBuilderProblem(StatusCodes.Status404NotFound, "The research population was not found.");

            // Economic-qualified research must not select a cohort using observations from the future.
            // The ordinary retrospective comparison remains available, but it is not PIT qualification.
            if (request.Backtest.Definition.Series.Any(series => series.EconomicInput is not null)
                && (population.Screen.AsOf is not { } selectedAsOf || request.Backtest.From <= selectedAsOf))
                return StrategyBuilderProblem(StatusCodes.Status409Conflict,
                    "Economic-qualified population scans must start after the frozen screen date; a retrospective cohort cannot qualify as point-in-time research.");

            // A member is run under its symbol only while that symbol still names the security
            // that was selected; a reassigned ticker would silently backtest something else.
            var excluded = new List<StrategyBuilderPopulationExclusion>();
            var symbols = new List<string>();
            var readinessWarnings = new List<string>();
            HashSet<(string IdentityKey, string Symbol)>? notReady = null;
            if (request.ExcludeNotReady)
            {
                // Backtests replay as-traded bars, so readiness is judged on that basis and on the
                // one source the backtest reads; several sources cannot be judged as one.
                if (request.Backtest.BarSources is { Count: > 1 })
                    return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "Readiness is checked against one bar source. Name at most one source, or backtest without the readiness check.");
                var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
                var readiness = await StrategyBuilderPopulationReadiness.CheckAsync(discovery, population,
                    new StrategyBuilderPopulationReadinessRequest(request.Backtest.From, request.Backtest.To, request.WarmupBars,
                        StrategyBuilderDiscoveryPriceBasis.AsTraded, request.Backtest.BarSources?.FirstOrDefault()),
                    DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct).ConfigureAwait(false);
                if (readiness.Members is null)
                    return StrategyBuilderProblem(StatusCodes.Status400BadRequest, readiness.Error ?? "Readiness could not be checked.");
                if (!readiness.Complete)
                    return StrategyBuilderProblem(StatusCodes.Status409Conflict, "Some members' bars could not be read, so readiness is not known for every member and nothing was backtested. Rerun when the data can be read.");
                notReady = [];
                foreach (var member in readiness.Members.Where(m => m.Verdict == StrategyBuilderReadinessVerdict.NotReady))
                {
                    notReady.Add((member.IdentityKey, member.Symbol));
                    excluded.Add(new StrategyBuilderPopulationExclusion(member.IdentityKey, member.Symbol,
                        $"Not ready for {request.Backtest.From:yyyy-MM-dd} to {request.Backtest.To:yyyy-MM-dd}: " +
                        string.Join(" ", member.Findings.Where(f => f.Effect == StrategyBuilderReadinessEffect.Blocks).Select(f => f.Detail))));
                }

                var limited = readiness.Members.Where(m => m.Verdict == StrategyBuilderReadinessVerdict.Limited).ToArray();
                if (limited.Length > 0)
                    readinessWarnings.Add($"Run although their history is limited: {string.Join("; ", limited.Select(m => $"{m.Symbol} ({string.Join(", ", m.Findings.Where(f => f.Effect == StrategyBuilderReadinessEffect.Limits).Select(f => f.Code))})"))}.");
                readinessWarnings.AddRange(readiness.Warnings ?? []);
            }

            foreach (var member in population.Members)
            {
                if (notReady?.Contains((member.IdentityKey, member.Symbol)) == true)
                    continue;
                if (member.SecurityId is { } selected)
                {
                    var card = await discovery.ResolveAsync(member.Symbol, request.Backtest.To, ct).ConfigureAwait(false);
                    if (card?.SecurityId != selected)
                    {
                        excluded.Add(new StrategyBuilderPopulationExclusion(member.IdentityKey, member.Symbol, card is null
                            ? $"{member.Symbol} does not name a Security Master security on {request.Backtest.To:yyyy-MM-dd}, so the selected security cannot be confirmed."
                            : $"{member.Symbol} names a different security ({card.DisplayName}) on {request.Backtest.To:yyyy-MM-dd} than the one selected."));
                        continue;
                    }
                }

                symbols.Add(member.Symbol);
            }

            if (symbols.Count == 0)
            {
                return StrategyBuilderProblem(StatusCodes.Status409Conflict, "No member of the population can be run under its symbol; the exclusions say why. "
                    + string.Join(" ", excluded.Select(e => $"{e.Symbol}: {e.Reason}")));
            }

            var scan = await scans.ScanUniverseAsync(
                new StrategyBuilderUniverseScanRequest(request.Backtest, new StrategyBuilderScanUniverse(Symbols: symbols), request.Objective), ct).ConfigureAwait(false);
            if (population.Screen.AsOf is { } screenDate && request.Backtest.From <= screenDate)
                scan = scan with { Warnings = [.. scan.Warnings ?? [], "The cohort was selected on or after the first replay date. This retrospective comparison is not prospective point-in-time qualification."] };
            scan = scan with { Warnings = [.. scan.Warnings ?? [], .. readinessWarnings.Where(w => !(scan.Warnings ?? []).Contains(w)), .. population.Limitations] };
            return Results.Json(
                new StrategyBuilderPopulationScanResponse(population.PopulationId, population.ContentHash, scan, excluded),
                StrategyBuilderJsonContext.Default.StrategyBuilderPopulationScanResponse,
                statusCode: scan.Rows is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("ScanStrategyBuilderPopulation")
        .DeclareNonMutating("Reads a frozen research population and replays stored daily bars through the posted definition for each member in memory; the population is not changed, no run is recorded and no trading authority is granted.")
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderPopulationScanResponse>(200)
        .Produces<StrategyBuilderPopulationScanResponse>(400)
        .Produces(403)
        .Produces(404)
        .Produces(409)
        .Produces(501);
    }
}
