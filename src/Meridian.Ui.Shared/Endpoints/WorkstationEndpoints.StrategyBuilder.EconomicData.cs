using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Operations;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Contracts.ReferenceRates;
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
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<FileFredEconomicDatasetStore>() is not { } store)
                return StrategyBuilderProblem(501, "The retained economic dataset store is not configured.");
            var scope = ResolveStrategyRunReadScope(context);
            try
            {
                // Use only the provider registered by the host's configured rate capability, not a
                // new adapter, environment-key fallback, or caller-selected credential authority.
                var provider = context.RequestServices.GetService<FredHistoricalDataProvider>();
                if (provider is null)
                    return StrategyBuilderProblem(409, "Configure the FRED historical provider before acquiring economic research data.");
                // Resolve the adapter before taking the configuration lease: lazy construction can
                // itself resolve credentials under that lease. Never dispatch until ownership is verified.
                var config = context.RequestServices.GetRequiredService<ConfigStore>();
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                using var acquisition = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, context.RequestAborted);
                using var lease = await config.AcquireWriteLeaseAsync(acquisition.Token).ConfigureAwait(false);
                var binding = await VerifyFredConnectorAsync(context, config, provider, scope.TenantId!, acquisition.Token).ConfigureAwait(false);
                var dataset = await provider.GetEconomicDatasetAsync(request, ct: acquisition.Token).ConfigureAwait(false);
                var finalBinding = await VerifyFredConnectorAsync(context, config, provider, scope.TenantId!, acquisition.Token).ConfigureAwait(false);
                if (binding != finalBinding)
                    throw new InvalidOperationException("FRED credential revision changed during acquisition.");
                var retained = await store.RetainAsync(scope.TenantId!, scope.CompanyId!, actor, dataset, binding,
                    ct: acquisition.Token).ConfigureAwait(false);
                return Results.Json(EconomicPreview(retained), FredEconomicJsonContext.Default.FredEconomicDatasetPreview);
            }
            catch (UnauthorizedAccessException) { return StrategyBuilderProblem(403, "The configured FRED connection is not owned by this tenant."); }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            { return StrategyBuilderProblem(409, "The bounded economic acquisition expired before a complete receipt was retained."); }
            catch (ArgumentException) { return StrategyBuilderProblem(400, "Invalid series, date window, mode or vintage parameters."); }
            catch (NotSupportedException) { return StrategyBuilderProblem(422, "The requested transformation or historical metadata change is not supported."); }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException
                or HttpRequestException or DataProviderException or IOException or TimeoutException)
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
            var scope = ResolveStrategyRunReadScope(context);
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

    // The current binding, live adapter provenance and scoped vault generation must all agree.
    // An environment/config key, missing revision, stale running adapter or another tenant's
    // provider is never usable in this governed lane.
    private static async Task<FredEconomicConnectorBinding> VerifyFredConnectorAsync(HttpContext context,
        ConfigStore config, FredHistoricalDataProvider provider, string tenantId, CancellationToken ct)
    {
        var scope = ProviderRuntimeCredentialService.ResolveScope(config.LoadRequired(), "fred")
            ?? throw new InvalidOperationException("Bind an owned FRED runtime credential connection first.");
        if (!string.Equals(scope.TenantId, tenantId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException();
        var runtime = context.RequestServices.GetRequiredService<ProviderRuntimeCredentialService>();
        var applied = runtime.GetApplicationStatus("fred", scope.ConnectionId, scope.TenantId);
        if (!applied.IsBound || applied.PendingRestart)
            throw new InvalidOperationException("The FRED runtime binding has not reached running adapters.");
        var vault = context.RequestServices.GetRequiredService<IProviderCredentialStore>() as IScopedProviderCredentialStore
            ?? throw new InvalidOperationException("Scoped provider credential status is unavailable.");
        var status = await vault.GetScopedStatusAsync("fred", scope, ct).ConfigureAwait(false);
        var revision = ProviderProvenanceLabels.RuntimeRevision(status.AuditMetadata.GetValueOrDefault("credentialGeneration"));
        var connection = ProviderProvenanceLabels.ConnectionId("fred", tenantId, scope.ConnectionId);
        var environment = ProviderProvenanceLabels.Environment(scope.Environment);
        var actual = ProviderRuntimeProvenance.Find(provider);
        if (status.CredentialState is not (ProviderCredentialStateDto.Configured or ProviderCredentialStateDto.Verified)
            || actual is null || revision is null || actual.RuntimeRevision != revision || actual.Id != connection
            || actual.TenantId != tenantId || actual.Environment != environment)
            throw new InvalidOperationException("The selected FRED adapter does not match the owned credential revision.");
        return new(connection, revision, environment);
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
            dataset.Slices.SelectMany(slice => slice.Observations).Take(100).ToArray(),
            receipt.HasBoundConnector, receipt.HasBoundConnector ? receipt.Connector : null);
    }
}
