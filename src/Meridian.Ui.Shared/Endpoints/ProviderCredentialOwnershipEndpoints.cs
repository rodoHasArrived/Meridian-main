using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>Administrative ownership commands shared by the browser and installed workstation.</summary>
public static class ProviderCredentialOwnershipEndpoints
{
    public static void MapProviderCredentialOwnershipEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup(UiApiRoutes.ProviderRoutingConnections).WithTags("Provider Credential Ownership");
        group.RequireWorkstationTenantScope();
        group.RequirePermission(UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig);

        group.MapPost("", (CreateOwnedProviderConnectionRequest request, HttpContext context,
            [FromServices] ProviderConnectionService service) => ExecuteAsync(context, async (tenant, actor) =>
            {
                if (request.Connection?.Accounts is { } accounts)
                {
                    try
                    {
                        ProviderConnectionAccounts.Validate(accounts, request.Connection.ExternalAccountId);
                    }
                    catch (ArgumentException exception)
                    {
                        return AccountsInvalid(exception.Message);
                    }
                }

                return Results.Json(await service.UpsertForTenantAsync(request.Connection!, tenant, request.Environment,
                    context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }))
            .WithName("CreateOwnedProviderConnection").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Changes the institution label only. The label decides which connections may back each other
        // up under SameInstitutionOnly, so it takes the same permissions as creating the connection.
        group.MapPut("/{connectionId}/institution", (string connectionId, SetProviderConnectionInstitutionRequest request,
            HttpContext context, [FromServices] ProviderConnectionService service) => ExecuteAsync(context, async (tenant, actor) =>
            {
                ProviderConnectionDto? updated;
                try
                {
                    updated = await service.SetInstitutionForTenantAsync(connectionId, tenant, request.InstitutionId,
                        context.RequestAborted).ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    return Results.BadRequest(new
                    {
                        code = "InstitutionLabelInvalid",
                        error = "An institution label is at most 120 characters and cannot contain control or invisible characters."
                    });
                }

                return updated is null
                    ? ConnectionNotFound()
                    : Results.Json(updated, jsonOptions);
            }))
            .WithName("SetProviderConnectionInstitution").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithDescription("States, corrects or clears the institution label on one owned connection. Nothing else on the connection changes.")
            .Produces<ProviderConnectionDto>(StatusCodes.Status200OK);

        // Adds the binding a saved connection lacks. The service refuses order capabilities and anything
        // that would replace the host's default source.
        group.MapPost("/{connectionId}/bindings", (string connectionId, BindProviderConnectionCapabilitiesRequest request, HttpContext context,
            [FromServices] ProviderConnectionCapabilityService service) => ExecuteAsync(context, async (tenant, actor) =>
            {
                try
                {
                    return await service.BindForTenantAsync(connectionId, tenant, request.Capabilities ?? [], actor, context.RequestAborted)
                        .ConfigureAwait(false) is { } report
                        ? Results.Json(report, jsonOptions)
                        : ConnectionNotFound();
                }
                catch (ArgumentException)
                {
                    return Results.BadRequest(new { code = "ConnectionBindingInvalid", error = "Choose at least one capability from the connection's own list." });
                }
                catch (InvalidOperationException exception)
                {
                    return Results.Conflict(new { code = "ConnectionBindingRefused", error = exception.Message });
                }
            }))
            .WithName("BindProviderConnectionCapabilities").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithDescription("Adds a routing binding for each named capability of one owned connection. Order capabilities are refused, and a new binding ranks after existing ones.")
            .Produces<ProviderConnectionCapabilityReportDto>(StatusCodes.Status200OK);

        // Undoes one binding. The service refuses order bindings and any binding of another connection.
        group.MapDelete("/{connectionId}/bindings/{bindingId}", (string connectionId, string bindingId, HttpContext context,
            [FromServices] ProviderConnectionCapabilityService service) => ExecuteAsync(context, async (tenant, actor) =>
            {
                try
                {
                    return await service.UnbindForTenantAsync(connectionId, tenant, bindingId, actor, context.RequestAborted)
                        .ConfigureAwait(false) is { } report
                        ? Results.Json(report, jsonOptions)
                        : ConnectionNotFound();
                }
                catch (InvalidOperationException exception)
                {
                    return Results.Conflict(new { code = "ConnectionBindingNotRemoved", error = exception.Message });
                }
            }))
            .WithName("UnbindProviderConnectionCapability").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithDescription("Removes one retained routing binding of one owned connection and returns its updated report. Order bindings are refused.")
            .Produces<ProviderConnectionCapabilityReportDto>(StatusCodes.Status200OK);

        // Asks the institution, with this connection's own login, which accounts it reaches. It saves no
        // account. A POST because each call reaches the institution and is recorded as connection health.
        group.MapPost("/{connectionId}/accounts/discover", (string connectionId, HttpContext context,
            [FromServices] BrokeragePortfolioSyncService service) => ExecuteAsync(context, async (tenant, actor) =>
                await service.DiscoverConnectionAccountsAsync(connectionId, tenant, context.RequestAborted).ConfigureAwait(false) is { } found
                    ? Results.Json(found, jsonOptions)
                    : ConnectionNotFound()))
            .WithName("DiscoverProviderConnectionAccounts").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithDescription("Reads which accounts one owned connection's login reaches, beside those the connection lists. It changes no account list, link or route.")
            .Produces<ProviderConnectionAccountDiscoveryDto>(StatusCodes.Status200OK);

        group.MapPut("/{connectionId}/accounts", (string connectionId, SetProviderConnectionAccountsRequest request,
            HttpContext context, [FromServices] ProviderConnectionService service) => ExecuteAsync(context, async (tenant, actor) =>
            {
                if (request.Accounts is null || request.ExpectedAccounts is null)
                    return AccountsInvalid("Send the accounts to keep and the list they were chosen from.");
                try
                {
                    return await service.SetAccountsForTenantAsync(connectionId, tenant, request.Accounts, request.ExpectedAccounts,
                        context.RequestAborted).ConfigureAwait(false) is { } updated
                        ? Results.Json(updated, jsonOptions)
                        : ConnectionNotFound();
                }
                catch (ArgumentException exception)
                {
                    return AccountsInvalid(exception.Message);
                }
            }))
            .WithName("SetProviderConnectionAccounts").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithDescription("Saves which of the login's accounts one owned connection lists, and whether each one syncs. Order routing does not read this list.")
            .Produces<ProviderConnectionDto>(StatusCodes.Status200OK);

        // Setup needs the account number before a connection exists. The credentials are used for one
        // read-only request and are neither saved nor logged.
        app.MapPost(UiApiRoutes.ProviderRoutingAccountLookup, (ProviderAccountLookupRequestDto request, HttpContext context,
            [FromServices] ProviderConnectionLifecycleService service) => ExecuteAsync(context, async (tenant, actor) =>
                Results.Json(await service.LookUpAccountAsync(request, context.RequestAborted).ConfigureAwait(false), jsonOptions)))
            .WithTags("Provider Credential Ownership")
            .RequireWorkstationTenantScope()
            .RequirePermission(UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig)
            .WithName("LookUpProviderAccount").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithDescription("Uses the submitted credentials for one read-only request and returns the account they belong to. Nothing is saved.")
            .Produces<ProviderAccountLookupResultDto>(StatusCodes.Status200OK);

        // The link moves a manifest connection into the routed connection's institution in the reports,
        // so it takes the same permissions as stating an institution.
        app.MapPut(UiApiRoutes.ProviderRoutingManifestConnectionLink, (string connectionId, SetManifestConnectionLinkRequest request,
            HttpContext context, [FromServices] ManifestConnectionLinkService service) => ExecuteAsync(context, async (tenant, actor) =>
                await service.SetForTenantAsync(connectionId, tenant, request.RoutingConnectionId, actor, context.RequestAborted)
                    .ConfigureAwait(false) is { } link
                    ? Results.Json(link, jsonOptions)
                    : Results.NotFound(new { code = "ConnectionNotFound", error = "No manifest connection with that identity is retained for this tenant." })))
            .WithTags("Provider Credential Ownership")
            .RequireWorkstationTenantScope()
            .RequirePermission(UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig)
            .WithName("SetManifestConnectionLink").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithDescription("Links a connection set up through an integration manifest to one of the tenant's routed connections, or removes the link. It changes no activation state, credential, binding or route.")
            .Produces<Meridian.Contracts.Integrations.ManifestConnectionLinkDto>(StatusCodes.Status200OK);

        group.MapPut("/{connectionId}/runtime-credentials", (string connectionId, BindProviderRuntimeCredentialRequest request,
            HttpContext context, [FromServices] ProviderRuntimeCredentialService service) => ExecuteAsync(context, async (tenant, actor) =>
                Results.Json(await service.BindAsync(request.ProviderId, connectionId, tenant, context.RequestAborted, actor)
                    .ConfigureAwait(false), jsonOptions)))
            .WithName("BindProviderRuntimeCredentials").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/{connectionId}/runtime-credentials/status", (string connectionId, string providerId, HttpContext context,
            [FromServices] ProviderRuntimeCredentialService service) => ExecuteAsync(context, (tenant, actor) =>
                Task.FromResult(Results.Json(service.GetApplicationStatus(providerId, connectionId, tenant), jsonOptions))))
            .WithName("GetProviderRuntimeCredentialApplicationStatus");

        // Opt-in, never hot: the host's applier decides whether running instances can be recycled.
        group.MapPost("/{connectionId}/runtime-credentials/apply", (string connectionId, ApplyProviderRuntimeCredentialRequest request,
            HttpContext context, [FromServices] ProviderRuntimeCredentialService service) => ExecuteAsync(context, async (tenant, actor) =>
                Results.Json(await service.ApplyAsync(request.ProviderId, connectionId, tenant, actor, context.RequestAborted)
                    .ConfigureAwait(false), jsonOptions)))
            .WithName("ApplyProviderRuntimeCredentials").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/{connectionId}/credentials/migration-preview", (string connectionId, string providerId,
            HttpContext context, [FromServices] ProviderRuntimeCredentialService service) => ExecuteAsync(context, async (tenant, actor) =>
                Results.Json(await service.GetMigrationPreviewAsync(providerId, connectionId, tenant, context.RequestAborted)
                    .ConfigureAwait(false), jsonOptions)))
            .WithName("PreviewProviderCredentialOwnershipMigration");

        group.MapPost("/{connectionId}/credentials/migrate", (string connectionId, ProviderCredentialMigrationRequest request,
            HttpContext context, [FromServices] ProviderRuntimeCredentialService service) => TransferAsync(service, connectionId, request, context, false, jsonOptions))
            .WithName("MigrateProviderCredentialOwnership").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
        group.MapPost("/{connectionId}/credentials/rollback", (string connectionId, ProviderCredentialMigrationRequest request,
            HttpContext context, [FromServices] ProviderRuntimeCredentialService service) => TransferAsync(service, connectionId, request, context, true, jsonOptions))
            .WithName("RollbackProviderCredentialOwnership").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
        group.MapPost("/{connectionId}/credentials/finalize", (string connectionId, ProviderCredentialMigrationRequest request,
            HttpContext context, [FromServices] ProviderRuntimeCredentialService service) => ExecuteAsync(context, async (tenant, actor) =>
                Results.Json(await service.FinalizeAsync(request.ProviderId, connectionId, tenant, request.MigrationId, actor, context.RequestAborted)
                    .ConfigureAwait(false), jsonOptions)))
            .WithName("FinalizeProviderCredentialOwnership").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static IResult ConnectionNotFound()
        => Results.NotFound(new { code = "ConnectionNotFound", error = "No connection with that identity is retained for this tenant." });

    private static IResult AccountsInvalid(string error)
        => Results.BadRequest(new { code = "ConnectionAccountsInvalid", error });

    private static Task<IResult> TransferAsync(ProviderRuntimeCredentialService service, string connectionId,
        ProviderCredentialMigrationRequest request, HttpContext context, bool rollback, JsonSerializerOptions jsonOptions)
        => ExecuteAsync(context, async (tenant, actor) => Results.Json(await service.TransferAsync(request.ProviderId,
            connectionId, tenant, request.MigrationId, request.ExpectedGeneration, actor, rollback, context.RequestAborted)
            .ConfigureAwait(false), jsonOptions));

    private static async Task<IResult> ExecuteAsync(HttpContext context, Func<string, string, Task<IResult>> command)
    {
        var permissions = UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig;
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!EndpointAuthorization.HasPermission(context, permissions) || !tenant.HasTenantScope ||
            !EndpointAuthorization.TryResolveActor(context, out var actor))
            return EndpointHelpers.Forbidden();
        try
        {
            return await command(tenant.TenantId!, actor).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
        catch (ArgumentException) { return Results.BadRequest(new { code = "OwnershipRequestInvalid", error = "A valid provider, connection, environment, operation identity and expected credential generation are required." }); }
        catch (InvalidDataException) { return Results.Conflict(new { code = "OwnershipScopeMismatch", error = "Credential ownership does not match the retained account or environment." }); }
        catch (NotSupportedException) { return Results.Conflict(new { code = "VaultMigrationUnsupported", error = "The configured credential vault does not support explicit ownership migration; configure the file-backed vault before transferring ownership." }); }
        catch (ProviderCredentialConflictException) { return Results.Conflict(new { code = "CredentialGenerationConflict", error = "Credential ownership or generation changed since the preview. Reload the retained connection and preview again." }); }
        // Remaining operation refusals carry a specific, operator-facing reason (for example a
        // separate legacy OAuth token that must be migrated first); surface it rather than a generic text.
        catch (InvalidOperationException exception) { return Results.Conflict(new { code = "OwnershipTransferBlocked", error = exception.Message }); }
    }
}
