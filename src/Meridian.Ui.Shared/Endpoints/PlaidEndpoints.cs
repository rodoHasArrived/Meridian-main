using System.Text;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Identity.Auth;
using Meridian.Contracts.Plaid;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Maps Plaid linking, account discovery, and synchronization operations to HTTP endpoints.
/// </summary>
public static partial class PlaidEndpoints
{
    public static void MapPlaidEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Plaid");

        group.MapGet(UiApiRoutes.PlaidItems, async (HttpContext context, IPlaidIngestionService service) =>
        {
            if (!HasPlaidReadAccess(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var items = await service.ListItemsAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(items.Select(PublicItem), jsonOptions);
        })
        .WithName("ListPlaidItems").RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.ViewTrades, UserPermission.ViewDirectLending)
        .Produces<IReadOnlyList<PlaidItemDto>>(StatusCodes.Status200OK);

        group.MapGet(UiApiRoutes.PlaidAccounts, async (string? itemId, HttpContext context, IPlaidIngestionService service) =>
        {
            if (!HasPlaidReadAccess(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var accounts = await service.ListAccountsAsync(itemId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(accounts, jsonOptions);
        })
        .WithName("ListPlaidAccounts").RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.ViewTrades, UserPermission.ViewDirectLending)
        .Produces<IReadOnlyList<PlaidAccountDto>>(StatusCodes.Status200OK);

        group.MapGet(UiApiRoutes.PlaidInstitutionSearch, async (
            string query,
            string? products,
            string? countryCodes,
            string? connectionId,
            HttpContext context,
            IPlaidIngestionService service) =>
        {
            if (!HasPlaidReadAccess(context))
            {
                return EndpointHelpers.Forbidden();
            }

            try
            {
                var result = await service.SearchInstitutionsAsync(
                        query,
                        ParseProducts(products),
                        ParseCsv(countryCodes),
                        connectionId,
                        context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        })
        .WithName("SearchPlaidInstitutions").RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.ViewTrades, UserPermission.ViewDirectLending)
        .Produces<PlaidInstitutionSearchResult>(StatusCodes.Status200OK);

        group.MapPost(UiApiRoutes.PlaidLinkToken, async (
            PlaidLinkTokenRequest request,
            HttpContext context,
            IPlaidIngestionService service) =>
        {
            if (!HasPlaidMutationAccess(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var trusted = request with { UserId = ResolveActor(context) };
            try
            {
                var result = await service.CreateLinkTokenAsync(trusted, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (HttpRequestException) when (trusted.UpdateItemId is not null)
            {
                return Results.Problem("Plaid could not reopen this bank. Try again. If you withdrew access at the bank, it may need to be linked as a new connection.",
                    statusCode: StatusCodes.Status502BadGateway);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        })
        .WithName("CreatePlaidLinkToken").RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidLinkTokenResponse>(StatusCodes.Status200OK);

        group.MapPost(UiApiRoutes.PlaidPublicTokenExchange, async (
            PlaidPublicTokenExchangeRequest request,
            HttpContext context,
            IPlaidIngestionService service) =>
        {
            if (!HasPlaidMutationAccess(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var trusted = request with { RequestedBy = ResolveActor(context) };
            try
            {
                var result = await service.ExchangePublicTokenAsync(trusted, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result with { Item = PublicItem(result.Item) }, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        })
        .WithName("ExchangePlaidPublicToken").RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidPublicTokenExchangeResult>(StatusCodes.Status201Created);

        MapPendingLinks(group, jsonOptions);
        MapInvestmentReviews(group, jsonOptions);

        group.MapPost(UiApiRoutes.PlaidApproveMapping, async (
            string itemId, HttpContext context, IPlaidIngestionService service) =>
        {
            try
            {
                if (service is not IPlaidPendingLinkService links ||
                    !context.Request.Query.TryGetValue("mappingVersion", out var version) ||
                    version.Count != 1 || string.IsNullOrWhiteSpace(version[0]))
                    return EndpointHelpers.Forbidden();
                var item = await links.ApproveReviewedMappingAsync(itemId, version[0], context.RequestAborted).ConfigureAwait(false);
                return Results.Json(PublicItem(item), jsonOptions);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or InvalidDataException or
                JsonException or TimeoutException or OperationCanceledException)
            {
                return Results.Conflict(new { error = "The mapping changed or is unavailable. Review the latest link." });
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
        })
        .WithName("ApprovePlaidMapping").RequireWorkstationTenantCompanyScope().RequireAuthenticatedSession()
        .RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.AdminMaintenance)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidItemDto>(StatusCodes.Status200OK);

        group.MapPost(UiApiRoutes.PlaidItemSync, async (
            string itemId,
            PlaidSyncRequest request,
            HttpContext context,
            IPlaidIngestionService service) =>
        {
            if (!HasPlaidMutationAccess(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var trusted = request with
            {
                ItemId = itemId,
                RequestedBy = ResolveActor(context)
            };
            try
            {
                var result = await service.SyncItemAsync(trusted, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or HttpRequestException)
            {
                return Results.Problem("Plaid synchronization could not finish. Check the item status and retry the read.",
                    statusCode: StatusCodes.Status502BadGateway);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        })
        .WithName("SyncPlaidItem").RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidSyncResult>(StatusCodes.Status200OK);

        group.MapPost(UiApiRoutes.PlaidItemRestoreAccess, async (string itemId, PlaidRestoreAccessRequest? request, HttpContext context,
            IPlaidIngestionService service) =>
        {
            if (!HasPlaidMutationAccess(context))
            {
                return EndpointHelpers.Forbidden();
            }

            try
            {
                var item = await service.RestoreItemAccessAsync(itemId, request?.PublicToken, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(PublicItem(item), jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or HttpRequestException)
            {
                return Results.Problem("Plaid could not confirm this bank's access. Try again.", statusCode: StatusCodes.Status502BadGateway);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        })
        .WithName("RestorePlaidItemAccess").RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidItemDto>(StatusCodes.Status200OK);

        group.MapPost(UiApiRoutes.PlaidWebhook, async (
            HttpContext context,
            IPlaidIngestionService service,
            PlaidOptions options) =>
        {
            // Read the raw bytes rather than a bound JsonElement: the signature covers exactly
            // what Plaid sent, and re-serializing a parsed document would verify a different
            // byte sequence than the one that was signed.
            // DeclareIndependentAuthentication supplies the bounded, unmodified request bytes.
            var rawBody = context.Features.Get<EndpointIndependentAuthenticationMetadata.RequestBody>()!.Bytes;

            var delivery = context.Request.Headers["Plaid-Verification"].ToString();
            var verification = PlaidWebhookVerifier.Verify(
                options,
                delivery,
                rawBody.Span,
                DateTimeOffset.UtcNow);
            if (verification != PlaidWebhookVerifier.VerificationOutcome.Verified)
            {
                // Deliberately uniform and detail-free: telling an unauthenticated caller which
                // check failed helps it iterate towards a forgery.
                return ApiProblemDetails.Unauthorized(context, "The webhook signature could not be verified.");
            }

            JsonElement body;
            try
            {
                using var document = JsonDocument.Parse(rawBody);
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "The webhook payload was not valid JSON." });
            }

            var itemId = GetString(body, "item_id") ?? GetString(body, "itemId") ?? "unknown";
            var webhookType = GetString(body, "webhook_type") ?? GetString(body, "webhookType") ?? "unknown";
            var webhookCode = GetString(body, "webhook_code") ?? GetString(body, "webhookCode") ?? "unknown";
            var webhook = new PlaidWebhookEventDto(
                BuildWebhookEventId(itemId, webhookType, webhookCode, delivery),
                itemId,
                webhookType,
                webhookCode,
                DateTimeOffset.UtcNow,
                PayloadHash: Sha256Digest.Compute(rawBody.Span));
            try
            {
                var result = await service.RecordWebhookAsync(webhook, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
        })
        .WithName("RecordPlaidWebhook")
        .DeclareIndependentAuthentication(
            "Inbound Plaid callback, authenticated by verifying the ES256 Plaid-Verification " +
            "header and the signed body hash against the received bytes; the caller is Plaid, " +
            "never the ambient operator principal, and carries no session to hold a permission.")
        .Produces<PlaidWebhookEventDto>(StatusCodes.Status200OK);

        group.MapPost(UiApiRoutes.PlaidSandboxTransfer, async (
            PlaidTransferRequest request,
            HttpContext context,
            IPlaidTransferService service) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ManageDirectLending) || !EndpointAuthorization.TryResolveActor(context, out _))
            {
                return EndpointHelpers.Forbidden();
            }

            var attributed = request with { RequestedBy = ResolveActor(context) };
            PlaidTransferResult result;
            try
            {
                result = await service.CreateSandboxTransferAsync(attributed, ResolveTransferCaller(context), context.RequestAborted).ConfigureAwait(false);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }

            return Results.Json(result, jsonOptions, statusCode: result.Status switch
            {
                PlaidTransferStatusDto.Created => StatusCodes.Status201Created,
                // The upstream outcome is unknown; the payment stays blocked until it is reconciled.
                PlaidTransferStatusDto.Uncertain => StatusCodes.Status502BadGateway,
                _ => StatusCodes.Status409Conflict
            });
        })
        .WithName("CreatePlaidSandboxTransfer").RequirePermission(UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidTransferResult>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status404NotFound)
        .Produces<PlaidTransferResult>(StatusCodes.Status409Conflict)
        .Produces<PlaidTransferResult>(StatusCodes.Status502BadGateway);

        // Following a transfer needs the same authority as requesting one.
        group.MapGet(UiApiRoutes.PlaidTransfer, (
            Guid pendingPaymentId,
            Guid entityId,
            HttpContext context,
            IPlaidTransferService service) =>
            RespondWithTransferAsync(context, jsonOptions, () => service.GetTransferAsync(
                pendingPaymentId, entityId, ResolveTransferCaller(context), context.RequestAborted)))
        .WithName("GetPlaidTransfer").RequirePermission(UserPermission.ManageDirectLending)
        .Produces<PlaidTransferLifecycleDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost(UiApiRoutes.PlaidTransferStatusRead, (
            Guid pendingPaymentId,
            Guid entityId,
            HttpContext context,
            IPlaidTransferService service) =>
            RespondWithTransferAsync(context, jsonOptions, () => service.RefreshTransferAsync(
                pendingPaymentId, entityId, ResolveTransferCaller(context), context.RequestAborted)))
        .WithName("ReadPlaidTransferStatus").RequirePermission(UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidTransferLifecycleDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status502BadGateway);

        group.MapPost(UiApiRoutes.PlaidTransferResolution, (
            Guid pendingPaymentId,
            Guid entityId,
            PlaidTransferResolutionRequest request,
            HttpContext context,
            IPlaidTransferService service) =>
            RespondWithTransferAsync(context, jsonOptions, () => service.ResolveTransferAsync(
                pendingPaymentId,
                entityId,
                request with
                {
                    ResolvedBy = ResolveActor(context),
                    ActionOrigin = EndpointAuthorization.ResolveTrustedActionOrigin(context, request.ActionOrigin)
                },
                ResolveTransferCaller(context),
                context.RequestAborted)))
        .WithName("ResolvePlaidTransfer").RequirePermission(UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<PlaidTransferLifecycleDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> RespondWithTransferAsync(
        HttpContext context,
        JsonSerializerOptions jsonOptions,
        Func<Task<PlaidTransferLifecycleDto?>> action)
    {
        if (!EndpointAuthorization.HasPermission(context, UserPermission.ManageDirectLending) || !EndpointAuthorization.TryResolveActor(context, out _))
            return EndpointHelpers.Forbidden();

        try
        {
            var transfer = await action().ConfigureAwait(false);
            return transfer is null ? Results.NotFound() : Results.Json(transfer, jsonOptions);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (HumanOperatorRequiredException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or HttpRequestException
            || (ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
        {
            return Results.Problem("Plaid could not report this transfer's status. Nothing was changed; try the read again.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    internal static bool HasPlaidReadAccess(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.ManageCredentials,
            UserPermission.ViewTrades,
            UserPermission.ViewDirectLending);

    private static bool HasPlaidMutationAccess(HttpContext context)
        => EndpointAuthorization.TryResolveActor(context, out _) && EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.ManageCredentials,
            UserPermission.ManageDirectLending,
            UserPermission.AdminMaintenance);

    private static string ResolveActor(HttpContext context)
        => EndpointAuthorization.TryResolveActor(context, out var actor)
            ? actor
            : throw new InvalidOperationException("An authenticated Plaid operator is required.");

    private static PlaidTransferCaller ResolveTransferCaller(HttpContext context)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return new PlaidTransferCaller(tenant.TenantId, tenant.CompanyId);
    }

    private static string? GetString(JsonElement body, string propertyName)
        => body.ValueKind == JsonValueKind.Object &&
           body.TryGetProperty(propertyName, out var property) &&
           property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static IReadOnlyList<string> ParseCsv(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static IReadOnlyList<PlaidProductDto> ParseProducts(string? value)
        => ParseCsv(value)
            .Select(static product => Enum.TryParse<PlaidProductDto>(product, ignoreCase: true, out var parsed)
                ? (PlaidProductDto?)parsed
                : null)
            .Where(static product => product is not null)
            .Select(static product => product!.Value)
            .Distinct()
            .ToArray();

    // Multiple legitimate updates can have identical bodies. The verified claims bind the
    // delivery time to the body digest. Never retain the authentication token itself.
    internal static string BuildWebhookEventId(string itemId, string webhookType, string webhookCode, string delivery)
    {
        var hash = Sha256Digest.ComputeUtf8(delivery[..delivery.LastIndexOf('.')]);
        return $"{itemId}:{webhookType}:{webhookCode}:{hash}";
    }

    private static PlaidItemDto PublicItem(PlaidItemDto item) =>
        item with
        {
            AccessTokenKey = string.Empty,
            TransactionsCursor = null,
            FinancialOwnerKey = null,
            MappingPending = item.PendingExternalAccountId is not null,
            PendingExternalAccountId = null,
            InvestmentBindingKey = null,
            InvestmentRevision = null,
            LastError = null
        };
}
