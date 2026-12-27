using System.Text.Json;
using Meridian.Application.Composition;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class DirectLendingEndpoints
{
    // Scan the original JSON before binding either command shape. After deserialization
    // repeated properties, explicit zero and fallback enum values can be indistinguishable.
    private static async Task<IResult> RunServicerCommandAsync<T>(
        JsonElement body,
        JsonSerializerOptions options,
        HttpContext context,
        Func<T, DirectLendingCommandMetadataDto, string, Task<IResult>> execute)
        where T : class
    {
        if (EndpointAuthorization.IsNonSessionPrincipal(context) ||
            !EndpointAuthorization.TryResolveActor(context, out var actor))
            return ForbiddenStatement();

        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest("Supply a servicer request object.");

        if (!RemittanceIdentity.TryValidateJson(body, out var error))
            return Results.BadRequest(error);

        var command = body.EnumerateObject()
            .FirstOrDefault(p => p.Name.Equals("command", StringComparison.OrdinalIgnoreCase));
        if (command.Value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            return Results.BadRequest("Supply a valid command.");

        if (typeof(T) == typeof(ServicerStatementApplyOutcomeRequestDto))
        {
            var payload = command.Value.ValueKind == JsonValueKind.Object ? command.Value : body;
            if (!payload.EnumerateObject().Any(p => p.Name.Equals("wasApplied", StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False))
                return Results.BadRequest("State explicitly whether the payment was applied.");
        }

        T? request;
        DirectLendingCommandMetadataDto metadata;
        try
        {
            var bindingOptions = options.PropertyNameCaseInsensitive ? options
                : new JsonSerializerOptions(options) { PropertyNameCaseInsensitive = true };
            if (!TryBindCommand<T>(body, bindingOptions, context, out request, out metadata, out error))
                return Results.BadRequest(error);
        }
        catch (JsonException)
        {
            return Results.BadRequest("A servicer request field is malformed.");
        }

        try
        {
            // The direct report writer stores SourceSystem as LoadedBy. Keep correlation
            // metadata, but never let an upload or a header choose the recorded operator.
            return await execute(request!, metadata with { SourceSystem = actor }, actor).ConfigureAwait(false);
        }
        catch (DirectLendingCommandException ex)
        {
            return ToProblem(ex);
        }
    }

    private static Task<IResult> SubmitStatementAsync(
        JsonElement body, JsonSerializerOptions options, HttpContext context, bool previewOnly)
        => RunServicerCommandAsync<ServicerStatementImportRequestDto>(body, options, context, async (request, metadata, actor) =>
        {
            var service = ResolveServicerStatementService(context);
            if (service is null)
                return ServiceUnavailable();

            var policy = context.RequestServices.GetService<IServicerSourcePolicy>();
            if ((request.Kind != ServicerStatementKind.Position || policy?.IsConfigured == true ||
                 request.SourceBindingId is not null || request.SourceAccountId is not null) &&
                policy?.Resolve(request.SourceBindingId, request.SourceAccountId) is null)
                return ForbiddenStatement();

            request = RemittanceIdentity.BindRowKinds(body, request) with { ImportedBy = actor };
            if (previewOnly)
            {
                var preview = await service.PreviewAsync(request, context.RequestAborted).ConfigureAwait(false);
                return preview.Issues.Any(issue => issue.IssueCode == "servicer-statement.scope-forbidden")
                    ? ForbiddenStatement()
                    : Results.Json(preview, options);
            }

            var result = await service.ImportAsync(request, metadata, context.RequestAborted).ConfigureAwait(false);
            return StatementResult(result, options, StatusCodes.Status201Created);
        });

    private static IResult StatementResult(ServicerStatementImportResultDto? result, JsonSerializerOptions options, int success)
    {
        if (result is null)
            return Results.NotFound();
        if (result.Status == "Forbidden" || result.Preview.Issues.Any(issue => issue.IssueCode == "servicer-statement.scope-forbidden"))
            return ForbiddenStatement();

        var status = result.Status switch
        {
            "Conflict" or "ReviewRequired" => StatusCodes.Status409Conflict,
            "Rejected" => StatusCodes.Status400BadRequest,
            _ when result.BatchId == Guid.Empty && success == StatusCodes.Status201Created => StatusCodes.Status400BadRequest,
            _ => success
        };
        return Results.Json(result, options, statusCode: status);
    }

    private static bool CanDispatchServicerPayment(HttpContext context)
    {
        // A retained file cannot make a process-only loan or its receipt durable. The
        // production composition guard also rejects these services at normal startup.
        if (ResolveService(context) is not INonProductionOnlyService)
            return true;
        var environment = context.RequestServices.GetService<IHostEnvironment>();
        var posture = context.RequestServices.GetService<MeridianDeploymentPostureDeclaration>();
        var configuration = context.RequestServices.GetService<CompositionConfiguration>() ?? new CompositionConfiguration();
        return environment is not null && (environment.IsDevelopment() || environment.IsEnvironment("Test")) &&
            posture?.Posture != MeridianDeploymentPosture.ProductionApi &&
            !Enabled("MDC_PACKAGED_BUILD") && !Enabled("MERIDIAN_CUSTOMER_BUILD");

        bool Enabled(string name) => configuration[name]?.Trim().ToLowerInvariant() is "true" or "1" or "yes";
    }

    private static IResult ForbiddenStatement()
        => Results.Problem("Access to this servicer source is denied.", statusCode: StatusCodes.Status403Forbidden);

    private static bool CanAccessPositions(HttpContext context, IEnumerable<Guid> loans)
    {
        var policy = context.RequestServices.GetService<IServicerSourcePolicy>();
        if (policy?.IsConfigured != true)
            return true;

        // Direct position reports have no source selector. They require a unique authorized
        // profile covering every facility when the host has configured source entitlements.
        var source = policy.Resolve(null, null);
        return source is not null && loans.All(id => source.LoanIds.Contains(id));
    }

    private static async Task<bool> CanReadReportAsync(HttpContext context, IDirectLendingService service, Guid batchId)
    {
        var ct = context.RequestAborted;
        var statements = ResolveServicerStatementService(context);
        if (statements is not null)
        {
            // An explicit denial for a tracked report cannot fall through to a less
            // restrictive direct-position check, even for a shared receiving facility.
            var allowed = await statements.CanReadReportAsync(batchId, ct).ConfigureAwait(false);
            if (allowed.HasValue)
                return allowed.Value;
        }

        // Unscoped legacy transactions are never exposed through the low-level API.
        if ((await service.GetServicerTransactionLinesAsync(batchId, ct).ConfigureAwait(false)).Count != 0)
            return false;
        var positions = await service.GetServicerPositionLinesAsync(batchId, ct).ConfigureAwait(false);
        return positions.Count > 0 && CanAccessPositions(context, positions.Select(line => line.LoanId));
    }
}
