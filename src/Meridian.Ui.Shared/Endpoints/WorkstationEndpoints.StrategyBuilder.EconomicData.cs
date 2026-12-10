using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Exceptions;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Storage.Backfill;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapStrategyBuilderEconomicEndpoints(RouteGroupBuilder group)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderEconomicDatasets), async (HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, FredEconomicJsonContext.Default.FredEconomicDatasetRequest).ConfigureAwait(false);
            if (request is null) return problem!;
            if (context.RequestServices.GetService<FileFredEconomicDatasetStore>() is not { } store)
                return StrategyBuilderProblem(501, "The retained economic dataset store is not configured.");
            var scope = ResolveDesignerScope(context);
            try
            {
                // Use only the provider registered by the host's configured rate capability, not a
                // new adapter, environment-key fallback, or caller-selected credential authority.
                var provider = context.RequestServices.GetServices<ISecurityRateObservationProvider>()
                    .OfType<FredHistoricalDataProvider>().SingleOrDefault();
                if (provider is null)
                    return StrategyBuilderProblem(409, "Configure the FRED historical provider before acquiring economic research data.");
                var dataset = await provider.GetEconomicDatasetAsync(request, ct: context.RequestAborted).ConfigureAwait(false);
                var retained = await store.RetainAsync(scope.TenantId!, scope.CompanyId!, actor, dataset,
                    ct: context.RequestAborted).ConfigureAwait(false);
                return Results.Json(EconomicPreview(retained), FredEconomicJsonContext.Default.FredEconomicDatasetPreview);
            }
            catch (ArgumentException) { return StrategyBuilderProblem(400, "Invalid series, date window, mode or vintage parameters."); }
            catch (NotSupportedException) { return StrategyBuilderProblem(422, "The requested transformation or historical metadata change is not supported."); }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException
                or HttpRequestException or DataProviderException or IOException or UnauthorizedAccessException)
            {
                // Never return provider URLs, credential-bearing query strings or filesystem paths.
                return StrategyBuilderProblem(409, "Complete economic evidence could not be acquired and retained. Review the configured connection, vintage window and provider availability.");
            }
        }).WithName("AcquireStrategyBuilderEconomicDataset")
            .RequirePermission(UserPermission.ManageStrategies)
            .RequireWorkstationTenantCompanyScope()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FredEconomicDatasetPreview>(200).Produces(400).Produces(403).Produces(409).Produces(422).Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderEconomicDatasetByReceipt), async (string receiptSha256, HttpContext context) =>
        {
            if (context.RequestServices.GetService<FileFredEconomicDatasetStore>() is not { } store)
                return StrategyBuilderProblem(501, "The retained economic dataset store is not configured.");
            var scope = ResolveDesignerScope(context);
            try
            {
                var retained = await store.ReadAsync(scope.TenantId!, scope.CompanyId!, receiptSha256, context.RequestAborted).ConfigureAwait(false);
                return retained is null ? StrategyBuilderProblem(404, "The retained dataset was not found in this scope.")
                    : Results.Json(EconomicPreview(retained), FredEconomicJsonContext.Default.FredEconomicDatasetPreview);
            }
            catch (ArgumentException) { return StrategyBuilderProblem(400, "A canonical receipt digest is required."); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            { return StrategyBuilderProblem(409, "Retained economic evidence is unavailable or corrupt."); }
        }).WithName("GetStrategyBuilderEconomicDataset")
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
            .RequireWorkstationTenantCompanyScope()
            .Produces<FredEconomicDatasetPreview>(200).Produces(400).Produces(404).Produces(409).Produces(501);
    }

    private static FredEconomicDatasetPreview EconomicPreview(RetainedFredEconomicDataset retained)
    {
        var receipt = retained.Receipt;
        var dataset = receipt.Dataset;
        return new(retained.ReceiptSha256, dataset.RequestIdentity, dataset.Request.Mode, dataset.Request.SeriesId,
            dataset.RetrievedAt, receipt.ConnectorRevision, receipt.AdmissionPolicy, dataset.ObservationCount,
            dataset.Slices.Select(slice => slice.NativeUnits).Distinct(StringComparer.Ordinal).ToArray(),
            dataset.Slices.Select(slice => new FredEconomicWindowPreview(slice.VintageStart, slice.VintageEnd,
                slice.NativeUnits, slice.NativeFrequency, slice.SeasonalAdjustment, slice.Observations.Count)).ToArray(),
            dataset.Slices.SelectMany(slice => slice.Observations).Take(100).ToArray());
    }
}
