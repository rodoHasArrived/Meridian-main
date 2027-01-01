using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.FixedIncome;
using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Instruments.FixedIncome;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>Shared retained-input bond analysis. A calculation never grants financial write authority.</summary>
public static class BondWorkflowEndpoints
{
    internal static readonly JsonSerializerOptions Json = CreateJson();

    // Admission only. Retained runs and other bond workflows keep their existing wire policy.
    private static readonly JsonSerializerOptions AlmInput = CreateJson(requireExactInput: true);

    public static void MapBondWorkflowEndpoints(this WebApplication app)
    {
        var read = app.MapGroup(string.Empty)
            .RequireAuthenticatedSession().RequireWorkstationTenantScope()
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster);
        read.MapPost(UiApiRoutes.ReferenceDataBondWorkflow, async (Guid securityId, HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                var request = await BodyAsync<BondWorkflowRequest>(context).ConfigureAwait(false);
                if (request.AccountId is not null)
                    return EndpointHelpers.Forbidden();
                if (request.SecurityId != Guid.Empty && request.SecurityId != securityId)
                    return Results.BadRequest(new { error = "Route and requested security must agree." });
                var result = await context.RequestServices.GetRequiredService<IBondWorkflowService>()
                    .CalculateAsync(request with { SecurityId = securityId }, context.RequestAborted).ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, Json);
            }).ConfigureAwait(false)).WithName("CalculateRetainedBondWorkflow");
        read.MapGet(UiApiRoutes.ReferenceDataBondMarketObservations, async (HttpContext context, string? kind, string? seriesKey,
            Guid? securityId, DateOnly? economicDate, DateOnly? fromDate, DateOnly? throughDate, DateTimeOffset? knownAt) =>
            await ExecuteAsync(async () =>
            {
                BondMarketObservationKind? category = null;
                if (kind is not null)
                {
                    if (!Enum.TryParse<BondMarketObservationKind>(kind, true, out var parsed) || !Enum.IsDefined(parsed))
                        return Results.BadRequest(new { error = "Unknown bond observation kind." });
                    category = parsed;
                }
                var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var rows = await context.RequestServices.GetRequiredService<IBondMarketDataService>().QueryAsync(
                    tenant.TenantId!, new(category, seriesKey, securityId, economicDate, fromDate, throughDate, knownAt),
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Json(rows, Json);
            }).ConfigureAwait(false)).WithName("QueryBondMarketObservations");
        read.MapPost(UiApiRoutes.ReferenceDataBondMarketObservations, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                    return EndpointHelpers.Forbidden();
                var request = await BodyAsync<BondMarketImportRequest>(context).ConfigureAwait(false);
                var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                return Results.Json(await context.RequestServices.GetRequiredService<IBondMarketDataService>()
                    .ImportAsync(tenant.TenantId!, actor, request, context.RequestAborted).ConfigureAwait(false), Json);
            }).ConfigureAwait(false))
            .RequireAnyPermission(UserPermission.ModifySecurityMaster)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy).WithName("ImportBondMarketObservations");
        read.MapPost(UiApiRoutes.ReferenceDataBondMarketObservationsCsv, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                    return EndpointHelpers.Forbidden();
                var request = await BodyAsync<BondMarketCsvImportRequest>(context).ConfigureAwait(false);
                var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                // Row problems are in the result, not an error status: a refused file is an answer, and nothing was stored.
                return Results.Json(await context.RequestServices.GetRequiredService<BondMarketCsvImportService>()
                    .ImportAsync(tenant.TenantId!, actor, request, context.RequestAborted).ConfigureAwait(false), Json);
            }).ConfigureAwait(false))
            .RequireAnyPermission(UserPermission.ModifySecurityMaster)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy).WithName("ImportBondMarketObservationsCsv");
        read.MapGet(UiApiRoutes.ReferenceDataBondConnectionReadiness, async (HttpContext context, string? accountId, Guid? securityId) =>
            await ExecuteAsync(async () => Results.Json(await context.RequestServices
                .GetRequiredService<BondWorkflowConnectionReadinessService>().GetAsync(
                    HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId!, accountId, securityId,
                    context.RequestAborted).ConfigureAwait(false), Json)).ConfigureAwait(false))
            .WithName("GetBondConnectionReadiness");
        read.MapPost(UiApiRoutes.ReferenceDataBondScreen, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () => Results.Json(await context.RequestServices
                .GetRequiredService<IBondScreeningService>().ScreenAsync(
                    HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId!,
                    await BodyAsync<BondScreeningQuery>(context).ConfigureAwait(false), context.RequestAborted)
                .ConfigureAwait(false), Json)).ConfigureAwait(false)).WithName("ScreenBondReference");
        read.MapPost(UiApiRoutes.ReferenceDataBondIdentifierDiscovery, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () => Results.Json(await context.RequestServices.GetRequiredService<BondProviderIntakeService>()
                .DiscoverIdentifierAsync(await BodyAsync<BondIdentifierDiscoveryRequest>(context).ConfigureAwait(false),
                    context.RequestAborted).ConfigureAwait(false), Json)).ConfigureAwait(false))
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy).WithName("DiscoverBondIdentifier");
        read.MapPost(UiApiRoutes.ReferenceDataBondFredImport, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (string.IsNullOrWhiteSpace(scope.CompanyId) || !EndpointAuthorization.TryResolveActor(context, out var actor))
                    return EndpointHelpers.Forbidden();
                return Results.Json(await context.RequestServices.GetRequiredService<BondProviderIntakeService>()
                    .ImportFredAsync(scope.TenantId!, scope.CompanyId, actor,
                        await BodyAsync<BondFredIntakeRequest>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false), Json);
            }).ConfigureAwait(false)).RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.ModifySecurityMaster).RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .WithName("ImportReviewedBondFredObservations");
        read.MapGet(UiApiRoutes.ReferenceDataBondProviderResponse, async (string contentSha256, HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (string.IsNullOrWhiteSpace(scope.CompanyId))
                    return EndpointHelpers.Forbidden();
                var response = await context.RequestServices.GetRequiredService<BondProviderIntakeService>()
                    .GetProviderResponseAsync(scope.TenantId!, scope.CompanyId, contentSha256, context.RequestAborted).ConfigureAwait(false);
                return response is null ? Results.NotFound() : Results.Json(response, Json);
            }).ConfigureAwait(false)).RequireWorkstationTenantCompanyScope().WithName("GetRetainedBondProviderResponse");
        read.MapPost(UiApiRoutes.ReferenceDataBondComparisonPreview, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                var request = await BodyAsync<BondComparisonRequest>(context).ConfigureAwait(false);
                if (request.Bonds?.Any(row => row?.AccountId is not null) == true)
                    return EndpointHelpers.Forbidden();
                return Results.Json(await context.RequestServices.GetRequiredService<IBondComparisonService>()
                    .CompareAsync(request, context.RequestAborted).ConfigureAwait(false), Json);
            }).ConfigureAwait(false)).WithName("PreviewBondComparison");
        MapBondOpportunities(read);
    }

    /// <summary>
    /// Priced bond screens. Screening and rechecking calculate only; saving retains the evaluation
    /// the researcher reviewed. None of them prices a book, stages an order or changes a holding.
    /// </summary>
    private static void MapBondOpportunities(RouteGroupBuilder read)
    {
        read.MapPost(UiApiRoutes.ReferenceDataBondOpportunityScreen, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () => Results.Json(await context.RequestServices
                .GetRequiredService<IBondOpportunityService>().ScreenAsync(
                    HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId!,
                    await BodyAsync<BondOpportunityRequest>(context).ConfigureAwait(false), context.RequestAborted)
                .ConfigureAwait(false), Json)).ConfigureAwait(false)).WithName("ScreenBondOpportunities");
        read.MapGet(UiApiRoutes.ReferenceDataBondOpportunityStudies, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var list = await context.RequestServices.GetRequiredService<IBondOpportunityStudyStore>()
                    .ListAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false);
                if (context.RequestServices.GetService<IBondOpportunityMonitorStore>() is { } store)
                {
                    var schedules = await store.ListAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false);
                    var byStudy = schedules.States.ToDictionary(state => state.Monitor.StudyId, state => state.Monitor);
                    list = new([.. list.Studies.Select(study => byStudy.TryGetValue(study.StudyId, out var monitor)
                        ? study with { Monitored = monitor.Enabled, RunsAwaitingReview = monitor.RunsAwaitingReview } : study)],
                        list.UnreadableStudies + schedules.Unreadable);
                }
                return Results.Json(list, Json);
            }).ConfigureAwait(false)).RequireWorkstationTenantCompanyScope().WithName("ListBondOpportunityStudies");
        read.MapGet(UiApiRoutes.ReferenceDataBondOpportunityStudy, async Task<IResult> (Guid studyId, HttpContext context) =>
            await ExecuteAsync(async () => await StudyAsync(context, studyId).ConfigureAwait(false) is { } study
                ? Results.Json(study, Json) : Results.NotFound()).ConfigureAwait(false))
            .RequireWorkstationTenantCompanyScope().WithName("GetBondOpportunityStudy");
        read.MapPost(UiApiRoutes.ReferenceDataBondOpportunityStudyRecheck, async Task<IResult> (Guid studyId, HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                if (await StudyAsync(context, studyId).ConfigureAwait(false) is not { } study)
                    return Results.NotFound();
                return Results.Json(await context.RequestServices.GetRequiredService<IBondOpportunityService>().RecheckAsync(
                    HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId!, study,
                    await BodyAsync<BondOpportunityRecheckRequest>(context).ConfigureAwait(false), context.RequestAborted)
                    .ConfigureAwait(false), Json);
            }).ConfigureAwait(false)).RequireWorkstationTenantCompanyScope().WithName("RecheckBondOpportunityStudy");
        read.MapGet(UiApiRoutes.ReferenceDataBondOpportunityStudyMonitor, async Task<IResult> (Guid studyId, HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                return await context.RequestServices.GetRequiredService<IBondOpportunityMonitorStore>()
                    .GetAsync(scope.TenantId!, scope.CompanyId!, studyId, context.RequestAborted).ConfigureAwait(false) is { } state
                    ? Results.Json(state.Monitor, Json) : Results.NotFound();
            }).ConfigureAwait(false)).RequireWorkstationTenantCompanyScope().WithName("GetBondOpportunityStudyMonitor");
        ResearchChange(read.MapPost(UiApiRoutes.ReferenceDataBondOpportunityStudyMonitor, async Task<IResult> (Guid studyId, HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                    return EndpointHelpers.Forbidden();
                var body = await BodyAsync<BondOpportunityMonitorRequest>(context).ConfigureAwait(false);
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                return await context.RequestServices.GetRequiredService<BondOpportunityMonitorService>()
                    .SetEnabledAsync(scope.TenantId!, scope.CompanyId!, studyId, body.Enabled, actor, context.RequestAborted).ConfigureAwait(false) is { } monitor
                    ? Results.Json(monitor, Json) : Results.NotFound();
            }).ConfigureAwait(false))).WithName("SetBondOpportunityStudyMonitor");
        ResearchChange(read.MapPost(UiApiRoutes.ReferenceDataBondOpportunityStudyMonitorReview, async Task<IResult> (Guid studyId, HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                    return EndpointHelpers.Forbidden();
                var body = await BodyAsync<BondOpportunityMonitorReviewRequest>(context).ConfigureAwait(false);
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                return await context.RequestServices.GetRequiredService<BondOpportunityMonitorService>()
                    .MarkReviewedAsync(scope.TenantId!, scope.CompanyId!, studyId, body.ThroughUtc, actor, context.RequestAborted).ConfigureAwait(false) is { } monitor
                    ? Results.Json(monitor, Json) : Results.NotFound();
            }).ConfigureAwait(false))).WithName("ReviewBondOpportunityStudyMonitor");
        ResearchChange(read.MapPost(UiApiRoutes.ReferenceDataBondOpportunityStudies, async Task<IResult> (HttpContext context) =>
            await ExecuteAsync(async () =>
            {
                if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                    return EndpointHelpers.Forbidden();
                var body = await BodyAsync<BondOpportunityStudySaveRequest>(context).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Trim().Length > 120 || body.Request is null)
                    return Results.BadRequest(new { error = "Name the study in at most 120 characters and include its request." });
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await context.RequestServices.GetRequiredService<IBondOpportunityService>()
                    .ScreenAsync(scope.TenantId!, body.Request, context.RequestAborted).ConfigureAwait(false);
                if (!string.Equals(result.ContentSha256, body.ExpectedContentSha256, StringComparison.OrdinalIgnoreCase))
                    return Results.Conflict(new { error = "The retained evidence changed since you reviewed this result. Run the screen again before saving it." });
                var study = new BondOpportunityStudy(Guid.NewGuid(), body.Name.Trim(),
                    (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(), actor, result);
                await context.RequestServices.GetRequiredService<IBondOpportunityStudyStore>()
                    .RetainAsync(scope.TenantId!, scope.CompanyId!, study, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(study, Json);
            }).ConfigureAwait(false))).WithName("RetainBondOpportunityStudy");
    }

    /// <summary>Saving, scheduling and reviewing research: company-scoped, for people who may change strategies or reference data.</summary>
    private static RouteHandlerBuilder ResearchChange(RouteHandlerBuilder route) => route
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ManageStrategies, UserPermission.ModifySecurityMaster)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

    private static Task<BondOpportunityStudy?> StudyAsync(HttpContext context, Guid studyId)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return context.RequestServices.GetRequiredService<IBondOpportunityStudyStore>()
            .GetAsync(scope.TenantId!, scope.CompanyId!, studyId, context.RequestAborted);
    }

    internal static Task<T> AlmBodyAsync<T>(HttpContext context) => BodyAsync<T>(context, AlmInput);

    internal static async Task<T> BodyAsync<T>(HttpContext context, JsonSerializerOptions? options = null) =>
        await context.Request.ReadFromJsonAsync<T>(options ?? Json, context.RequestAborted).ConfigureAwait(false)
        ?? throw new ArgumentException("A workflow request body is required.");

    internal static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        { return await action().ConfigureAwait(false); }
        catch (JsonException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (ArgumentException ex) { return Results.UnprocessableEntity(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        catch (InvalidDataException) { return Results.Problem("Retained bond evidence is corrupt or unavailable.", statusCode: 503); }
        catch (TimeoutException) { return Results.Problem("Retained bond evidence is locked; retry shortly.", statusCode: 503); }
    }

    private static JsonSerializerOptions CreateJson(bool requireExactInput = false)
    {
        var options = UiEndpoints.CreateEndpointJsonOptions();
        options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new ExactDecimalConverter(requireExactInput));
        return options;
    }

    private sealed class ExactDecimalConverter(bool requireExactInput) : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            const NumberStyles styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
            if (requireExactInput)
            {
                // The schedule reader also accepts grouped strings and trailing signs.
                // Keep the narrower bond grammar before checking the original digits.
                if (reader.TokenType == JsonTokenType.Number ||
                    (reader.TokenType == JsonTokenType.String &&
                     decimal.TryParse(reader.GetString(), styles, CultureInfo.InvariantCulture, out _)))
                {
                    using var token = JsonDocument.ParseValue(ref reader);
                    if (SecurityScheduleDecimal.TryRead(token.RootElement, out var exact))
                        return exact;
                }
                throw new JsonException("An exact decimal is required. Use an ungrouped value that fits without rounding.");
            }

            return reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var numeric) ? numeric
                : reader.TokenType == JsonTokenType.String && decimal.TryParse(reader.GetString(), styles, CultureInfo.InvariantCulture, out var text) ? text
                : throw new JsonException("An exact decimal amount is required.");
        }

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }
}
