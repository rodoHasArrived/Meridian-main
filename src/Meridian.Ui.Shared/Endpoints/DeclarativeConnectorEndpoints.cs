using System.Text;
using System.Text.Json;
using Meridian.Application.Backfill;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Read-only operator endpoints for declarative connectors: the registered/disabled/rejected
/// catalog, definition validation (no network, no registration), and the retained configuration
/// revisions and acquisition receipts of an instance — still readable after it is removed.
/// </summary>
public static class DeclarativeConnectorEndpoints
{
    /// <summary>Maps the declarative connector endpoints under the workstation tenant scope.</summary>
    public static void MapDeclarativeConnectorEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Provider Setup");
        group.RequireWorkstationTenantScope();

        group.MapGet(UiApiRoutes.DeclarativeConnectors, async (
            CoreConfigStore store,
            [FromServices] DeclarativeConnectorCatalogService? catalog,
            CancellationToken ct) =>
        {
            var service = catalog ?? new DeclarativeConnectorCatalogService();
            var configured = store.Load().Backfill?.DeclarativeConnectors;
            return Results.Json(await service.GetCatalogAsync(configured, ct).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetDeclarativeConnectors")
        .RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ManageProviders)
        .WithDescription("Registered, disabled, rejected and removed-but-retained declarative provider instances. Never returns secret values.")
        .Produces<DeclarativeConnectorCatalogResponse>(200);

        group.MapPost(UiApiRoutes.DeclarativeConnectorValidate, async (HttpContext context, CancellationToken ct) =>
        {
            var (json, tooLarge) = await ReadBoundedBodyAsync(context.Request, DeclarativeConnectorCatalogService.MaxDefinitionBytes, ct).ConfigureAwait(false);
            var result = tooLarge
                ? DeclarativeConnectorCatalogService.TooLarge()
                : DeclarativeConnectorCatalogService.Validate(json);
            return Results.Json(result, jsonOptions);
        })
        .WithName("ValidateDeclarativeConnectorDefinition")
        .RequirePermission(UserPermission.ManageProviders)
        .WithDescription("Validates a connector definition document and returns its diagnostics, revision and credential-free export. Registers nothing and contacts no provider.")
        .Produces<DeclarativeConnectorValidationResponse>(200)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet(UiApiRoutes.DeclarativeConnectorResolve, async (
            string? symbol,
            string? from,
            string? to,
            string? priceBasis,
            string? currency,
            string? use,
            string? market,
            string? pin,
            string? completeness,
            CoreConfigStore store,
            [FromServices] DeclarativeConnectorCatalogService? catalog,
            [FromServices] TimeProvider? clock,
            CancellationToken ct) =>
        {
            var (requirement, error) = DeclarativeConnectorCatalogService.ParseRequirement(symbol, from, to, priceBasis, currency, use, market, pin, completeness);
            if (requirement is null)
                return Results.BadRequest(new { error });
            var service = catalog ?? new DeclarativeConnectorCatalogService();
            var configured = store.Load().Backfill?.DeclarativeConnectors;
            var resolution = await service.ResolveAsync(requirement, configured, (clock ?? TimeProvider.System).GetUtcNow(), ct).ConfigureAwait(false);
            return Results.Json(resolution, jsonOptions);
        })
        .WithName("ResolveDeclarativeConnectorSources")
        .RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ManageProviders)
        .WithDescription("Explains which declarative instances may serve a historical-bar requirement (price basis, currency, use, market, instrument identity, pinning) and why others are excluded, ordering eligible instances by health from retained receipts. Contacts no provider and never returns a secret value.")
        .Produces<DeclarativeSourceResolutionResponse>(200)
        .Produces(400);

        group.MapPost(UiApiRoutes.DeclarativeConnectorPreview, async (HttpContext context, CancellationToken ct) =>
        {
            var (json, tooLarge) = await ReadBoundedBodyAsync(context.Request, DeclarativeConnectorCatalogService.MaxPreviewBytes, ct).ConfigureAwait(false);
            if (tooLarge)
                return Results.Json(new DeclarativeConnectorPreviewResult(false,
                    [new("$", "too-large", $"Preview requests are limited to {DeclarativeConnectorCatalogService.MaxPreviewBytes / (1024 * 1024)} MiB.")]), jsonOptions);
            DeclarativeConnectorPreviewRequest? request;
            try
            {
                request = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<DeclarativeConnectorPreviewRequest>(json, jsonOptions);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null)
                return Results.Json(new DeclarativeConnectorPreviewResult(false,
                    [new("$", "invalid-request", "Supply {definition, symbol, from?, to?, samplePages[]} as JSON, or {definition, currencies[], from, to, samplePages[]} for exchange-rate fixings.")]), jsonOptions);
            return Results.Json(await DeclarativeConnectorCatalogService.PreviewAsync(request, ct).ConfigureAwait(false), jsonOptions);
        })
        .WithName("PreviewDeclarativeConnectorDefinition")
        .RequirePermission(UserPermission.ManageProviders)
        .WithDescription("Runs a connector definition against pasted sample responses through the production admission pipeline and returns the requests it would send (credentials masked), the bars or exchange-rate fixings it would admit and every refusal. Contacts no provider, reads no secret, registers and retains nothing.")
        .Produces<DeclarativeConnectorPreviewResult>(200)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet(UiApiRoutes.DeclarativeConnectorHealth, async (
            CoreConfigStore store,
            [FromServices] DeclarativeConnectorCatalogService? catalog,
            [FromServices] TimeProvider? time,
            CancellationToken ct) =>
        {
            var service = catalog ?? new DeclarativeConnectorCatalogService();
            var configured = store.Load().Backfill?.DeclarativeConnectors;
            var now = (time ?? TimeProvider.System).GetUtcNow();
            return Results.Json(await service.GetHealthAsync(configured, now, ct: ct).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetDeclarativeConnectorHealth")
        .RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ManageProviders)
        .WithDescription("Health and drift signals of every configured or retained-only declarative instance, derived from retained acquisition receipts. Contacts no provider.")
        .Produces<DeclarativeConnectorHealthResponse>(200);

        group.MapGet(UiApiRoutes.DeclarativeConnectorInstanceHealth, async (
            string instanceId,
            [FromServices] DeclarativeConnectorCatalogService? catalog,
            [FromServices] TimeProvider? time,
            CancellationToken ct) =>
        {
            var service = catalog ?? new DeclarativeConnectorCatalogService();
            try
            {
                var now = (time ?? TimeProvider.System).GetUtcNow();
                return Results.Json(await service.GetInstanceHealthAsync(instanceId, now, ct: ct).ConfigureAwait(false), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetDeclarativeConnectorInstanceHealth")
        .RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ManageProviders)
        .WithDescription("Health and drift signals of one declarative instance from its retained receipts, including after it was disabled or removed.")
        .Produces<DeclarativeInstanceHealthAssessment>(200)
        .Produces(400);

        group.MapGet(UiApiRoutes.DeclarativeConnectorRevisions, async (
            string instanceId,
            CoreConfigStore store,
            [FromServices] DeclarativeConnectorCatalogService? catalog,
            CancellationToken ct) =>
        {
            var service = catalog ?? new DeclarativeConnectorCatalogService();
            try
            {
                var configured = store.Load().Backfill?.DeclarativeConnectors;
                return Results.Json(await service.GetRevisionsAsync(instanceId, configured, ct).ConfigureAwait(false), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetDeclarativeConnectorRevisions")
        .RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ManageProviders)
        .WithDescription("Retained configuration revisions of a declarative instance, including the credential-free definition in force.")
        .Produces<DeclarativeConnectorRevisionsResponse>(200)
        .Produces(400);

        group.MapGet(UiApiRoutes.DeclarativeConnectorReceipts, async (
            string instanceId,
            string? symbol,
            int? limit,
            [FromServices] DeclarativeConnectorCatalogService? catalog,
            CancellationToken ct) =>
        {
            var service = catalog ?? new DeclarativeConnectorCatalogService();
            try
            {
                return Results.Json(await service.GetReceiptsAsync(instanceId, symbol, limit ?? 100, ct).ConfigureAwait(false), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetDeclarativeConnectorReceipts")
        .RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ManageProviders)
        .WithDescription("Retained acquisition receipts of a declarative instance (newest first window, returned oldest first) and observation revisions between them.")
        .Produces<DeclarativeConnectorReceiptsResponse>(200)
        .Produces(400);
    }

    private static async Task<(string? Json, bool TooLarge)> ReadBoundedBodyAsync(HttpRequest request, int maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return (null, true);
            buffer.Write(chunk, 0, read);
        }

        return (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), false);
    }
}
