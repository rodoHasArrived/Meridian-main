using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapResearchProjectEndpoints(RouteGroupBuilder group)
    {
        // Ambiguous submissions must not select a different kind, source or revision by
        // repeating a property. Keep existing Builder request formats unchanged.
        var wire = new StrategyBuilderJsonContext(new JsonSerializerOptions(StrategyBuilderJsonContext.Default.Options)
        {
            AllowDuplicateProperties = false
        });

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchProjects), (HttpContext context, CancellationToken ct) =>
            ResearchAsync(context, wire.ResearchProjectPage, call =>
                call.Projects.ListProjectsAsync(call.Scope, call.IncludeArchived, call.Offset, call.Limit, ct)))
            .WithName("ListResearchProjects").ResearchRead<ResearchPage<ResearchProject>>();

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationResearchProjects), (HttpContext context, CancellationToken ct) =>
            ResearchAsync(context, wire.ResearchProject, async call => await call.Projects.CreateProjectAsync(
                call.Scope, call.Actor, await call.BodyAsync(wire.ResearchProjectInput).ConfigureAwait(false), ct).ConfigureAwait(false),
                StatusCodes.Status201Created))
            .WithName("CreateResearchProject").Accepts<ResearchProjectInput>("application/json")
            .ResearchWrite<ResearchProject>(StatusCodes.Status201Created);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchProjectById), (HttpContext context, string projectId) =>
            ResearchAsync(context, wire.ResearchProject, call => call.Revision is { } revision
                ? call.Projects.GetProjectRevisionAsync(call.Scope, projectId, revision, call.Token)
                : call.Projects.GetProjectAsync(call.Scope, projectId, call.Token)))
            .WithName("GetResearchProject").ResearchRead<ResearchProject>();

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationResearchProjectById), (HttpContext context, string projectId) =>
            ResearchAsync(context, wire.ResearchProject, async call => await call.Projects.UpdateProjectAsync(
                call.Scope, call.Actor, projectId, await call.BodyAsync(wire.ResearchProjectUpdate).ConfigureAwait(false), call.Token).ConfigureAwait(false)))
            .WithName("UpdateResearchProject").Accepts<ResearchProjectUpdate>("application/json")
            .ResearchWrite<ResearchProject>();

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationResearchProjectArchive), (HttpContext context, string projectId) =>
            ResearchAsync(context, wire.ResearchProject, async call => await call.Projects.ArchiveProjectAsync(
                call.Scope, call.Actor, projectId, await call.BodyAsync(wire.ResearchProjectArchive).ConfigureAwait(false), call.Token).ConfigureAwait(false)))
            .WithName("ArchiveResearchProject").Accepts<ResearchProjectArchive>("application/json")
            .ResearchWrite<ResearchProject>();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchExperiments), (HttpContext context, string projectId) =>
            ResearchAsync(context, wire.ResearchExperimentPage, call => call.Projects.ListExperimentsAsync(
                call.Scope, projectId, call.Offset, call.Limit, call.Token)))
            .WithName("ListResearchExperiments").ResearchRead<ResearchPage<ResearchExperiment>>();

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationResearchExperiments), (HttpContext context, string projectId) =>
            ResearchAsync(context, wire.ResearchExperiment, async call => await call.Projects.CreateExperimentAsync(
                call.Scope, call.Actor, projectId, await call.BodyAsync(wire.ResearchExperimentCreate).ConfigureAwait(false), call.Token)
                .ConfigureAwait(false), StatusCodes.Status201Created))
            .WithName("CreateResearchExperiment").Accepts<ResearchExperimentCreate>("application/json")
            .ResearchWrite<ResearchExperiment>(StatusCodes.Status201Created);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchExperimentById),
            (HttpContext context, string projectId, string experimentId) =>
                ResearchAsync(context, wire.ResearchExperiment, call => call.Projects.GetExperimentAsync(
                    call.Scope, projectId, experimentId, call.Token)))
            .WithName("GetResearchExperiment").ResearchRead<ResearchExperiment>();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchLineage),
            (HttpContext context, string projectId, string experimentId) =>
                ResearchAsync(context, wire.ResearchLineage, call => call.Projects.GetLineageAsync(
                    call.Scope, projectId, experimentId, context.Request.Query["attemptId"], call.Token)))
            .WithName("GetResearchLineage").ResearchRead<ResearchLineage>();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchAttempts),
            (HttpContext context, string projectId, string experimentId) =>
                ResearchAsync(context, wire.ResearchAttemptPage, call => call.Projects.ListAttemptsAsync(
                    call.Scope, projectId, experimentId, call.Offset, call.Limit, call.Token)))
            .WithName("ListResearchAttempts").ResearchRead<ResearchPage<ResearchAttempt>>();

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationResearchAttempts),
            (HttpContext context, string projectId, string experimentId) =>
                ResearchAsync(context, wire.ResearchAttempt, async call => await call.Worker.SubmitResearchAsync(
                    call.Scope, call.Actor, projectId, experimentId, await call.BodyAsync(wire.ResearchSubmission).ConfigureAwait(false), call.Token)
                    .ConfigureAwait(false), StatusCodes.Status202Accepted))
            .WithName("SubmitResearchAttempt").Accepts<ResearchSubmission>("application/json")
            .ResearchWrite<ResearchAttempt>(StatusCodes.Status202Accepted);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchAttemptById),
            (HttpContext context, string projectId, string experimentId, string attemptId) =>
                ResearchAsync(context, wire.ResearchAttempt, call => call.Worker.GetResearchAttemptAsync(
                    call.Scope, projectId, experimentId, attemptId, call.Token)))
            .WithName("GetResearchAttempt").ResearchRead<ResearchAttempt>();

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationResearchAttemptCancel),
            (HttpContext context, string projectId, string experimentId, string attemptId) =>
                ResearchAsync(context, wire.ResearchAttempt, call => call.Worker.CancelResearchAsync(
                    call.Scope, call.Actor, projectId, experimentId, attemptId, call.Token)))
            .WithName("CancelResearchAttempt").ResearchWrite<ResearchAttempt>();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchAttemptResult),
            (HttpContext context, string projectId, string experimentId, string attemptId) =>
                ResearchAsync(context, wire.ResearchHistoricalResult, call => call.Projects.GetResultAsync(
                    call.Scope, projectId, experimentId, attemptId, call.Token)))
            .WithName("GetExperimentResult").ResearchRead<ResearchHistoricalResult>();
    }

    private static RouteHandlerBuilder ResearchRead<T>(this RouteHandlerBuilder endpoint) =>
        endpoint.RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
            .ResearchContract<T>(StatusCodes.Status200OK);

    private static RouteHandlerBuilder ResearchWrite<T>(this RouteHandlerBuilder endpoint, int status = StatusCodes.Status200OK) =>
        endpoint.RequirePermission(UserPermission.ManageStrategies)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy).Produces<ResearchError>(413).ResearchContract<T>(status);

    private static RouteHandlerBuilder ResearchContract<T>(this RouteHandlerBuilder endpoint, int status) =>
        endpoint.RequireWorkstationTenantCompanyScope().Produces<T>(status)
            .Produces<ResearchError>(400).Produces(403).Produces<ResearchError>(404).Produces<ResearchError>(409)
            .Produces<ResearchError>(500).Produces<ResearchError>(501).Produces<ResearchError>(503);

    private static async Task<IResult> ResearchAsync<T>(HttpContext context, JsonTypeInfo<T> type,
        Func<ResearchCall, Task<T>> operation, int status = StatusCodes.Status200OK)
    {
        var actor = string.Empty;
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!EndpointAuthorization.TryResolveActor(context, out actor))
                return Results.Unauthorized();
        }
        if (context.RequestServices.GetService<ResearchProjectService>() is not { } service)
            return Problem(new(ResearchErrorCode.StorageUnavailable, "This host does not provide research projects."), 501);

        var scope = ResolveStrategyRunReadScope(context);
        try
        {
            var call = new ResearchCall(context, service, new(scope.TenantId!, scope.CompanyId!), actor);
            return Results.Json(await operation(call).ConfigureAwait(false), type, statusCode: status);
        }
        catch (ResearchException ex)
        {
            return Problem(ex.Error, ex.Error.Code switch
            {
                ResearchErrorCode.InvalidRequest => 400,
                ResearchErrorCode.NotFound => 404,
                ResearchErrorCode.WorkerUnavailable or ResearchErrorCode.StorageUnavailable => 503,
                ResearchErrorCode.IntegrityFailure => 500,
                _ => 409
            });
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Problem(new(ResearchErrorCode.InvalidRequest, "The request exceeds 512 KiB."), 413);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return Problem(new(ResearchErrorCode.IntegrityFailure, "The stored research data could not be verified."), 500);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return Problem(new(ResearchErrorCode.StorageUnavailable, "Research storage is unavailable. Try again later."), 503);
        }

        static IResult Problem(ResearchError error, int code) =>
            Results.Json(error, StrategyBuilderJsonContext.Default.ResearchError, statusCode: code);
    }

    private sealed record ResearchCall(HttpContext Context, ResearchProjectService Projects, ResearchScope Scope, string Actor)
    {
        public CancellationToken Token => Context.RequestAborted;

        public StrategyBuilderStudyRunService Worker => Context.RequestServices.GetService<StrategyBuilderStudyRunService>()
            ?? throw new ResearchException(ResearchErrorCode.WorkerUnavailable, "The study worker is not registered.");

        public int Offset => Number("offset", 0);
        public int Limit => Number("limit", 25);
        public int? Revision => Context.Request.Query.ContainsKey("revision") ? Number("revision", 0) : null;
        public bool IncludeArchived => !Context.Request.Query.TryGetValue("includeArchived", out var value) ? false
            : bool.TryParse(value, out var flag) ? flag : throw Invalid("Use true or false for includeArchived.");

        public async Task<T> BodyAsync<T>(JsonTypeInfo<T> type) where T : class
        {
            const int max = StrategyBuilderStudyRunStore.MaxRequestBytes;
            if (Context.Request.ContentLength > max)
                throw new BadHttpRequestException("Request too large.", StatusCodes.Status413PayloadTooLarge);
            if (Context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size
                && (size.MaxRequestBodySize is null or > max))
                size.MaxRequestBodySize = max;
            var (value, _) = await ReadStrategyBuilderBodyAsync(Context, type).ConfigureAwait(false);
            return value ?? throw Invalid("Supply a JSON request using the research contract.");
        }

        private int Number(string name, int fallback) => !Context.Request.Query.TryGetValue(name, out var value) ? fallback
            : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number
            : throw Invalid($"Use a nonnegative integer for {name}.");

        private static ResearchException Invalid(string message) => new(ResearchErrorCode.InvalidRequest, message);
    }
}
