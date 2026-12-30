using System.Data.Common;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.PrivateCapital;
using Meridian.Contracts.Services;
using Meridian.Documents;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.PrivateCapital;
using Meridian.Ui.Shared.Serialization;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private const string PrivateAssetAttestation =
        "Self-attested: the person who records a value also attaches its document. Not independently reviewed.";

    /// <summary>
    /// Dated private valuations. The household, asset and owner are always resolved from the caller's own
    /// structure; an identifier in the route never widens what the caller may read or record.
    /// </summary>
    private static void MapPrivateAssetEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficePrivateAssets), (Guid familyOfficeId, HttpContext context) =>
            PrivateAssetRequestAsync(familyOfficeId, context, async household =>
                Results.Json(await ReadRegisterAsync(household, context).ConfigureAwait(false), FamilyOfficeJsonContext.Default.PrivateAssetRegisterDto)))
        .WithName("GetWorkstationFamilyOfficePrivateAssets")
        .RequireAnyPermission(UserPermission.ViewPrivateCapitalRecords, UserPermission.ManagePrivateCapitalRecords)
        .RequireWorkstationTenantCompanyScope().WithTags("Workstation Family Office")
        .WithDescription("The household's private assets with every dated valuation, its method and document, and whether the latest one is past its age limit.")
        .Produces<PrivateAssetRegisterDto>().Produces(403).Produces(404).Produces(409);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficePrivateAssets), (Guid familyOfficeId, AddPrivateAssetRequest request, HttpContext context) =>
            PrivateAssetRequestAsync(familyOfficeId, context, async household =>
            {
                if (!TryResolvePerson(context, out var actor))
                    return EndpointHelpers.Forbidden();
                var name = request.DisplayName?.Trim();
                if (request.PrivateAssetId == Guid.Empty || string.IsNullOrEmpty(name) || name.Length > 200 || name.Any(char.IsControl))
                    throw new ArgumentException("Name the asset in at most 200 characters.");
                var owner = household.PossibleOwners.FirstOrDefault(item => item.OwnerId == request.OwnerId);
                if (owner is null || !await MayAsync(context, UserPermission.ManageFundStructure, owner).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                var sameName = household.Assets.FirstOrDefault(item => item.Owner.OwnerId == owner.OwnerId
                    && string.Equals(item.DisplayName, name, StringComparison.OrdinalIgnoreCase));
                if (sameName is not null && sameName.PrivateAssetId != request.PrivateAssetId)
                    throw new InvalidOperationException("This owner already has a private asset with that name.");
                if (sameName is null)
                {
                    var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
                    await context.RequestServices.GetRequiredService<IFundStructureService>().AssignNodeAsync(new(request.PrivateAssetId,
                        owner.OwnerId, FamilyOfficeReadService.PrivateAssetAssignmentType, name, clock.GetUtcNow(), actor), context.RequestAborted).ConfigureAwait(false);
                }
                return Results.NoContent();
            }))
        .WithName("AddWorkstationFamilyOfficePrivateAsset").RequirePermission(UserPermission.ManageFundStructure)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope().WithTags("Workstation Family Office")
        .WithDescription("Lists a private asset under one owner of the household. It has no value until a documented valuation is recorded.")
        .Produces(204).Produces(400).Produces(403).Produces(404).Produces(409);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficePrivateAssetValuations), (Guid familyOfficeId, Guid privateAssetId,
            RecordPrivateAssetValuationRequest request, HttpContext context) =>
            PrivateAssetRequestAsync(familyOfficeId, context, async household =>
            {
                if (!TryResolvePerson(context, out var actor))
                    return EndpointHelpers.Forbidden();
                var asset = household.Assets.FirstOrDefault(item => item.PrivateAssetId == privateAssetId);
                if (asset is null || !await MayAsync(context, UserPermission.ManagePrivateCapitalRecords, asset.Owner).ConfigureAwait(false))
                    return Results.NotFound();
                var recorded = await context.RequestServices.GetRequiredService<PrivateAssetValuationService>()
                    .RecordAsync(PrivateAssetScope(context), privateAssetId, actor, request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(recorded, FamilyOfficeJsonContext.Default.PrivateAssetValuationDto, statusCode: StatusCodes.Status201Created);
            }))
        .WithName("RecordWorkstationPrivateAssetValuation").RequirePermission(UserPermission.ManagePrivateCapitalRecords)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope().WithTags("Workstation Family Office")
        .WithDescription("Records one dated value with its method and document. A value without a document is refused; a correction keeps the row it replaces.")
        .Produces<PrivateAssetValuationDto>(201).Produces(400).Produces(403).Produces(404).Produces(409);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficePrivateAssetDocument), (Guid familyOfficeId, Guid privateAssetId,
            Guid valuationId, HttpContext context) =>
            PrivateAssetRequestAsync(familyOfficeId, context, async household =>
            {
                var asset = household.Assets.FirstOrDefault(item => item.PrivateAssetId == privateAssetId);
                if (asset is null || !await MayReadAsync(context, asset.Owner).ConfigureAwait(false))
                    return Results.NotFound();
                var opened = await context.RequestServices.GetRequiredService<PrivateAssetValuationService>()
                    .OpenDocumentAsync(PrivateAssetScope(context), privateAssetId, valuationId, context.RequestAborted).ConfigureAwait(false);
                if (opened is not { } found)
                    return Results.NotFound();
                if (found.Content is null)
                    throw new InvalidOperationException("The document behind this valuation is missing or has changed since it was recorded.");
                context.Response.Headers.XContentTypeOptions = "nosniff";
                // Naming a download file makes it an attachment, so a document never opens inside Meridian.
                return Results.File(found.Content, found.Valuation.DocumentContentType, found.Valuation.DocumentName);
            }))
        .WithName("GetWorkstationPrivateAssetValuationDocument")
        .RequireAnyPermission(UserPermission.ViewPrivateCapitalRecords, UserPermission.ManagePrivateCapitalRecords)
        .RequireWorkstationTenantCompanyScope().WithTags("Workstation Family Office")
        .Produces(200).Produces(403).Produces(404).Produces(409);
    }

    private static async Task<IResult> PrivateAssetRequestAsync(Guid familyOfficeId, HttpContext context, Func<HouseholdPrivateAssets, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.RequestServices.GetService<FamilyOfficeReadService>() is not { } households
            || context.RequestServices.GetService<PrivateAssetValuationService>() is null)
            return Results.Problem("Private asset records are not available on this host.", statusCode: StatusCodes.Status501NotImplemented);
        try
        {
            return await households.GetPrivateAssetsAsync(familyOfficeId, context.RequestAborted).ConfigureAwait(false) is { } household
                ? await action(household).ConfigureAwait(false)
                : Results.NotFound();
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(EndpointHelpers.RefusalDetail(ex), statusCode: StatusCodes.Status400BadRequest);
        }
        catch (EvidenceStorageQuotaExceededException)
        {
            return Results.Problem("There is no room left for this document. Nothing was recorded.", statusCode: StatusCodes.Status409Conflict);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(EndpointHelpers.RefusalDetail(ex), statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or DbException)
        {
            // Do not expose storage paths or connection details.
            return Results.Problem("The retained private asset records could not be read or written. Reload before trying again.", statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<PrivateAssetRegisterDto> ReadRegisterAsync(HouseholdPrivateAssets household, HttpContext context)
    {
        var readable = new Dictionary<Guid, bool>();
        foreach (var owner in household.Assets.Select(static asset => asset.Owner).DistinctBy(static owner => owner.OwnerId))
            readable[owner.OwnerId] = await MayReadAsync(context, owner).ConfigureAwait(false);
        var assets = household.Assets.Where(asset => readable[asset.Owner.OwnerId]).ToArray();
        var standings = await context.RequestServices.GetRequiredService<PrivateAssetValuationService>()
            .ReadAsync(PrivateAssetScope(context), assets.Select(static asset => asset.PrivateAssetId).ToArray(), context.RequestAborted).ConfigureAwait(false);

        var isPerson = TryResolvePerson(context, out _);
        var owners = new List<PrivateAssetOwnerDto>();
        if (isPerson && EndpointAuthorization.HasPermission(context, UserPermission.ManageFundStructure))
        {
            foreach (var owner in household.PossibleOwners)
                if (await MayAsync(context, UserPermission.ManageFundStructure, owner).ConfigureAwait(false))
                    owners.Add(new(owner.OwnerId, owner.DisplayName));
        }

        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        return new PrivateAssetRegisterDto(household.FamilyOfficeId, household.BaseCurrency,
            DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), PrivateAssetValuationPolicy.StaleAfterDays, PrivateAssetValuationPolicy.MaxDocumentBytes,
            [.. assets.Select(asset =>
            {
                var standing = standings[asset.PrivateAssetId];
                return new PrivateAssetDto(asset.PrivateAssetId, asset.DisplayName, asset.Owner.OwnerId, asset.Owner.DisplayName, standing.State,
                    standing.CountsInTotal(household.BaseCurrency), standing.AgeDays, standing.Current, standing.History);
            })],
            owners, household.Assets.Count - assets.Length,
            CanRecord: isPerson && EndpointAuthorization.HasPermission(context, UserPermission.ManagePrivateCapitalRecords),
            CanAddAsset: owners.Count > 0, PrivateAssetAttestation);
    }

    private static async Task<bool> MayReadAsync(HttpContext context, PrivateAssetOwner owner)
        => await MayAsync(context, UserPermission.ViewPrivateCapitalRecords, owner).ConfigureAwait(false)
            || await MayAsync(context, UserPermission.ManagePrivateCapitalRecords, owner).ConfigureAwait(false);

    private static async Task<bool> MayAsync(HttpContext context, UserPermission permission, PrivateAssetOwner owner)
        => EndpointAuthorization.HasPermission(context, permission)
            && await EndpointAuthorization.HasScopedPermissionAsync(context, permission, owner.ScopeKind, owner.OwnerId, context.RequestAborted).ConfigureAwait(false);

    /// <summary>A valuation is one person's statement, so a key or an anonymous session cannot make it.</summary>
    private static bool TryResolvePerson(HttpContext context, out string actor)
        => EndpointAuthorization.TryResolveActor(context, out actor!) && !string.IsNullOrWhiteSpace(actor)
            && !EndpointAuthorization.IsNonSessionPrincipal(context);

    private static PrivateCapitalScope PrivateAssetScope(HttpContext context)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId)
            ? throw new UnauthorizedAccessException("Authenticated tenant and company scope are required.")
            : new(tenant.TenantId, tenant.CompanyId);
    }
}
