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

            var scope = ResolveDesignerScope(context);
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

            var scope = ResolveDesignerScope(context);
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

            var scope = ResolveDesignerScope(context);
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

            var scope = ResolveDesignerScope(context);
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
