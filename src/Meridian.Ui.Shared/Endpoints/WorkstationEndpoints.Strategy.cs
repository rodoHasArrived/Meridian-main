using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.RunStudies;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Api;
using Meridian.Contracts.StrategyEngine;
using Meridian.Contracts.Workstation;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.QuantScript.Compilation;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Research;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Strategy Designer and Strategy Engine endpoints for the workstation API surface,
/// split out of the WorkstationEndpoints core partial as a capability group.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapStrategyDesignerEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationPaperReplay),
            (string scenario, int latencyMs, int participationPercent) =>
            {
                if (scenario is not ("depth" or "spread" or "outage") || latencyMs is < 0 or > 1000 ||
                    participationPercent is < 1 or > 100)
                    return Results.BadRequest("Invalid synthetic replay inputs.");

                return Results.Json(PaperReplayLab.Synthetic(scenario, latencyMs, participationPercent), jsonOptions);
            })
            .WithName("CompareSyntheticPaperReplay")
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
            .Produces<PaperReplayComparison>(200)
            .Produces(400);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerTemplates), (HttpContext context) =>
        {
            var service = context.RequestServices.GetService<StrategyDesignService>();
            return service is null
                ? StrategyDesignerUnavailable(jsonOptions)
                : Results.Json(service.GetTemplates(), jsonOptions);
        })
        .WithName("GetStrategyDesignerTemplates").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyDesignTemplate>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerFieldCatalog), (HttpContext context) =>
        {
            var service = context.RequestServices.GetService<StrategyDesignService>();
            return service is null
                ? StrategyDesignerUnavailable(jsonOptions)
                : Results.Json(service.GetFieldCatalog(), jsonOptions);
        })
        .WithName("GetStrategyDesignerFieldCatalog").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyDesignFieldCatalogItem>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerDrafts), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<ScopedStrategyDesignStore>() is { } scoped)
            {
                var scope = ResolveStrategyRunReadScope(context);
                var ownedDrafts = await scoped.ListAsync(scope, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(ownedDrafts.Select(draft => WithRetainedStrategyId(draft, scope)).ToArray(), jsonOptions);
            }

            var repository = context.RequestServices.GetService<IStrategyDesignRepository>();
            if (repository is null)
            {
                return StrategyDesignerUnavailable(jsonOptions);
            }

            var drafts = await repository.ListDraftsAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(drafts, jsonOptions);
        })
        .WithName("GetStrategyDesignerDrafts").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<IReadOnlyList<StrategyDesignDraftSummary>>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerDraftById), async (string documentId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<ScopedStrategyDesignStore>() is { } scoped)
            {
                var ownedDraft = await scoped.GetAsync(ResolveStrategyRunReadScope(context), documentId, revision: null,
                    context.RequestAborted).ConfigureAwait(false);
                return ownedDraft is null
                    ? Results.NotFound(new { error = "Strategy design draft was not found." })
                    : Results.Json(ownedDraft, jsonOptions);
            }

            var repository = context.RequestServices.GetService<IStrategyDesignRepository>();
            if (repository is null)
            {
                return StrategyDesignerUnavailable(jsonOptions);
            }

            var document = await repository.GetAsync(documentId, context.RequestAborted).ConfigureAwait(false);
            return document is null
                ? Results.NotFound(new { error = "Strategy design draft was not found." })
                : Results.Json(document, jsonOptions);
        })
        .WithName("GetStrategyDesignerDraft").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyDesignDocument>(200)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerDrafts), async (StrategyDesignDraftSaveRequest? request, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (request?.Document is null)
            {
                return Results.BadRequest(new { error = "A strategy design document is required." });
            }

            var service = context.RequestServices.GetService<StrategyDesignService>();
            if (service is null)
            {
                return StrategyDesignerUnavailable(jsonOptions);
            }

            var document = service.Normalize(request.Document);
            var validation = service.Validate(document);
            var scoped = context.RequestServices.GetService<ScopedStrategyDesignStore>();
            if (scoped is not null)
            {
                if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                    return Results.Unauthorized();

                var saved = await scoped.SaveAsync(ResolveStrategyRunReadScope(context), actor, document,
                    request.ExpectedRevision, context.RequestAborted).ConfigureAwait(false);
                if (saved is null)
                    return Results.Conflict(new { error = "The saved draft changed. Reopen the latest revision before saving." });
                document = saved;
            }
            else if (context.RequestServices.GetService<IStrategyDesignRepository>() is { } repository)
            {
                if (validation.IsValid && context.RequestServices.GetService<Meridian.Strategies.Artifacts.StrategyArtifactRegistry>() is { } artifacts)
                {
                    await artifacts.RetainAsync(Meridian.Strategies.Artifacts.StrategyArtifact.FromDesigner(document),
                        context.RequestAborted).ConfigureAwait(false);
                }
                await repository.SaveAsync(document, context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                return StrategyDesignerUnavailable(jsonOptions);
            }
            var summary = StrategyDesignService.CreateDraftSummary(document);
            var response = new StrategyDesignDraftSaveResponse(
                document,
                scoped is null ? summary : WithRetainedStrategyId(summary, ResolveStrategyRunReadScope(context)),
                validation,
                service.BuildRunTrace(document, validation));
            return Results.Json(response, jsonOptions);
        })
        .WithName("SaveStrategyDesignerDraft").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyDesignDraftSaveResponse>(200)
        .Produces(400)
        .Produces(403)
        .Produces(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerValidate), (StrategyDesignDocument? document, HttpContext context) =>
        {
            if (document is null)
            {
                return Results.BadRequest(new { error = "A strategy design document is required." });
            }

            var service = context.RequestServices.GetService<StrategyDesignService>();
            if (service is null)
            {
                return StrategyDesignerUnavailable(jsonOptions);
            }

            var normalized = service.Normalize(document);
            return Results.Json(service.Validate(normalized), jsonOptions);
        })
        .WithName("ValidateStrategyDesignerDocument").DeclareNonMutating("Normalizes and validates the posted design document in memory; StrategyDesignService holds only a field catalog and templates and persists nothing.").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyDesignValidationResult>(200)
        .Produces(400)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerPreview), (StrategyDesignDocument? document, HttpContext context) =>
        {
            if (document is null)
            {
                return Results.BadRequest(new { error = "A strategy design document is required." });
            }

            var service = context.RequestServices.GetService<StrategyDesignService>();
            if (service is null)
            {
                return StrategyDesignerUnavailable(jsonOptions);
            }

            var normalized = service.Normalize(document);
            var preview = service.Preview(normalized);
            return preview.Validation.IsValid
                ? Results.Json(preview, jsonOptions)
                : Results.Json(preview, jsonOptions, statusCode: StatusCodes.Status400BadRequest);
        })
        .WithName("PreviewStrategyDesignerDocument").DeclareNonMutating("Normalizes and previews the posted design document in memory; the preview is computed from the body and StrategyDesignService persists nothing. Saving a design is a separate route.").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyDesignPreviewResult>(200)
        .Produces(400)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerReplay),
            () => Results.Json(DesignerReplay.Template(), jsonOptions))
            .WithName("GetDesignerObservationTemplate")
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
            .Produces<StrategyDesignDocument>(200);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerReplay), (
            DesignerReplayRequest request, CancellationToken ct) =>
        {
            var replay = DesignerReplay.Run(request, ct);
            return Results.Json(replay, jsonOptions, statusCode: replay.Error is null ? 200 : 400);
        })
        .WithName("ReplayDesignerObservations")
        .DeclareNonMutating("Evaluates only supplied observations in memory without persisting runs or submitting orders.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<DesignerReplayResult>(200)
        .Produces<DesignerReplayResult>(400);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyDesignerRunBacktest), async (
            StrategyDesignRunBacktestRequest? request,
            HttpContext context,
            CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (request?.Document is null)
            {
                return Results.BadRequest(new { error = "A strategy design document is required." });
            }

            if (!StrategyRunEvidenceLoop.TryCreateRequired(
                    request.Document.DocumentId,
                    request.OperatorAcceptanceCriteria,
                    request.RetainedEvidenceReferences,
                    request.AccountingRecordReferences,
                    request.ApprovalReferences,
                    request.PaperValidationReferences,
                    request.GovernedReportReferences,
                    out var evidenceLoop,
                    out var evidenceValidationError))
            {
                return Results.BadRequest(new { error = evidenceValidationError });
            }

            var service = context.RequestServices.GetService<StrategyDesignService>();
            if (service is null)
            {
                return StrategyDesignerUnavailable(jsonOptions);
            }

            if (context.RequestServices.GetService<ScopedStrategyDesignStore>() is { } scopedStore)
                return await RunScopedDesignerAsync(request, evidenceLoop!, scopedStore, service, context, jsonOptions, ct)
                    .ConfigureAwait(false);

            if (request.FundAccountId is { } account &&
                (account == Guid.Empty || !await EndpointAuthorization.HasScopedPermissionAsync(
                    context, UserPermission.ExecuteTrades, AccessScopeKindDto.Account, account, ct).ConfigureAwait(false)))
                return EndpointHelpers.Forbidden();

            var document = service.Normalize(request.Document);
            var preview = service.Preview(document);
            if (!preview.Validation.IsValid)
            {
                return Results.Json(
                    CreateBacktestResponse(document, preview, null, new Dictionary<string, string>(), "Validation failed."),
                    jsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (document.Version == StrategyDesignService.RulesVersion)
                return Results.BadRequest(new { error = "Rules replay requires the scoped Designer and a saved revision." });

            var runner = context.RequestServices.GetService<IScriptRunner>();
            var repository = context.RequestServices.GetService<IStrategyRepository>();
            if (runner is null)
            {
                return Results.Json(
                    new
                    {
                        error = "Quant Lab is not enabled on this host. Set QuantLab:Enabled to true to enable.",
                        quantLabEnabled = false
                    },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (repository is null)
            {
                return Results.Json(
                    new
                    {
                        error = "Strategy run persistence is not enabled on this host.",
                        strategyRunPersistenceEnabled = false
                    },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var parameters = request.Parameters is null
                ? new Dictionary<string, object?>()
                : request.Parameters.ToDictionary(
                    static item => item.Key,
                    static item => (object?)item.Value,
                    StringComparer.OrdinalIgnoreCase);
            var storage = context.RequestServices.GetService<Meridian.Storage.StorageOptions>();
            using var readLease = storage is null ? null
                : await Meridian.Storage.Lifecycle.MarketDataEvidenceLock.AcquireReadLeaseAsync(storage.RootPath, ct).ConfigureAwait(false);
            var result = await runner.RunAsync(preview.Compiled.Source, parameters, ct).ConfigureAwait(false);
            var metrics = result.Metrics.ToDictionary(
                static item => item.Key,
                static item => item.Value,
                StringComparer.OrdinalIgnoreCase);
            var capturedBacktest = result.CapturedBacktests.Count == 1
                ? result.CapturedBacktests[0]
                : null;
            var biasDisclosure = StrategyRunReadService.MapBiasDisclosure(capturedBacktest?.BiasDisclosure);
            if (!result.Success)
            {
                return Results.Json(
                    CreateBacktestResponse(document, preview, null, metrics, result.RuntimeError, biasDisclosure),
                    jsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (capturedBacktest is null)
            {
                return Results.Json(
                    CreateBacktestResponse(
                        document,
                        preview,
                        null,
                        metrics,
                        $"QuantScript execution captured {result.CapturedBacktests.Count} BacktestResult values; exactly one is required."),
                    jsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // Refused here rather than at activation: LiveStrategyCatalog resolves an exact built-in
            // factory id before consulting any fallback, so a run recorded under one of these ids
            // would trade the built-in strategy and never reach the designer source that carries
            // this document's gates, sizing, and risk guards (PRD-020).
            if (DesignerDocumentRevision.IsReservedDocumentId(document.DocumentId))
            {
                return Results.Json(
                    CreateBacktestResponse(
                        document,
                        preview,
                        null,
                        metrics,
                        $"Designer document id '{document.DocumentId}' collides with a built-in live strategy. A run "
                        + "recorded under this id would activate the built-in strategy instead of this design, "
                        + "bypassing its gates, sizing, and risk guards. Rename the document before running it.",
                        biasDisclosure),
                    jsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var runId = Guid.NewGuid().ToString("N");
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var entry = (StrategyRunEntry
                .StartWithEvidence(
                    document.DocumentId,
                    document.Name,
                    RunType.Backtest,
                    runId,
                    datasetReference: document.DatasetReference,
                    feedReference: "strategy-designer:v1",
                    engine: "QuantScript",
                    parameterSet: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["designerDocumentId"] = document.DocumentId,
                        ["datasetFingerprint"] = preview.Compiled.DatasetFingerprint,
                        ["cellCount"] = document.Cells.Count.ToString(CultureInfo.InvariantCulture),
                        ["workstationTenantId"] = scope.TenantId ?? string.Empty,
                        ["workstationCompanyId"] = scope.CompanyId ?? string.Empty,

                        // The document's universe is carried as 'symbols' because promotion copies
                        // this parameter set verbatim and LiveTradingEngine.ResolveUniverse reads
                        // only 'symbol'/'symbols'. Without it a promoted designer run defers for
                        // having no trading universe, or silently trades the host's DefaultSymbols
                        // instead of the design's own (PRD-020).
                        ["symbols"] = string.Join(",", document.Universe),

                        // Pins activation to this exact revision: the design repository returns the
                        // latest saved draft for a document id, so an edit made after this backtest
                        // would otherwise become what a promoted run trades.
                        [DesignerDocumentRevision.ParameterKey] = DesignerDocumentRevision.ComputeHash(document)
                    },
                    operatorAcceptanceCriteria: evidenceLoop.OperatorAcceptanceCriteria,
                    retainedEvidenceReferences: evidenceLoop.RetainedEvidenceReferences,
                    accountingRecordReferences: evidenceLoop.AccountingRecordReferences,
                    approvalReferences: evidenceLoop.ApprovalReferences,
                    paperValidationReferences: evidenceLoop.PaperValidationReferences,
                    governedReportReferences: evidenceLoop.GovernedReportReferences))
                .Complete(capturedBacktest with
                {
                    ProviderProvenance = ResearchProviderProvenance.FromWorkerResult(capturedBacktest, DateTimeOffset.UtcNow)
                });
            if (request.FundAccountId is { } fundAccount)
            {
                var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var scoped = new Dictionary<string, string>(entry.ParameterSet!, StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(tenant.TenantId) && !string.IsNullOrWhiteSpace(tenant.CompanyId))
                {
                    scoped["workstationTenantId"] = tenant.TenantId;
                    scoped["workstationCompanyId"] = tenant.CompanyId;
                }
                entry = entry with { FundAccountId = fundAccount, ParameterSet = scoped };
                entry = entry with { InputHashSha256 = StrategyRunEntry.ComputeAccountBoundInputHash(entry) };
            }
            if (context.RequestServices.GetService<Meridian.Strategies.Artifacts.StrategyArtifactRegistry>() is { } artifacts)
            {
                var artifact = Meridian.Strategies.Artifacts.StrategyArtifact.FromDesigner(
                    document, request.Parameters, capturedBacktest.Request);
                entry = entry.WithStrategyArtifact(await artifacts.RetainAsync(artifact, ct).ConfigureAwait(false));
            }
            await repository.RecordRunAsync(entry, ct).ConfigureAwait(false);

            return Results.Json(CreateBacktestResponse(document, preview, runId, metrics, null, biasDisclosure) with
            {
                ProviderProvenance = entry.ProviderProvenance
            }, jsonOptions);
        })
        .WithName("RunStrategyDesignerBacktest").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyDesignRunBacktestResponse>(200)
        .Produces(400)
        .Produces(403)
        .Produces(503);
    }

    private static StrategyDesignDraftSummary WithRetainedStrategyId(StrategyDesignDraftSummary draft, StrategyRunReadScope scope)
        => draft with { RetainedStrategyId = DesignerStrategyVersion.ComputeStrategyId(scope, draft.DocumentId) };

    private static async Task<IResult> RunScopedDesignerAsync(
        StrategyDesignRunBacktestRequest request,
        StrategyRunEvidenceLoop evidenceLoop,
        ScopedStrategyDesignStore store,
        StrategyDesignService designService,
        HttpContext context,
        JsonSerializerOptions jsonOptions,
        CancellationToken ct)
    {
        if (request.FundAccountId is not { } accountId || accountId == Guid.Empty ||
            request.From is not { } from || request.To is not { } to ||
            string.IsNullOrWhiteSpace(request.Document.DocumentId) || string.IsNullOrWhiteSpace(request.Document.Revision))
            return Results.BadRequest(new { error = "Save the design and select an execution account and historical dates before running." });

        if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            return Results.Unauthorized();

        if (await ExecutionEndpoints.RequireExecutionFundAccountAccessAsync(accountId, UserPermission.ManageStrategies,
                context, jsonOptions).ConfigureAwait(false) is { } denied)
            return denied;

        var scope = ResolveStrategyRunReadScope(context);
        var document = await store.GetAsync(scope, request.Document.DocumentId, revision: null, ct).ConfigureAwait(false);
        if (document is null || !string.Equals(document.Revision, request.Document.Revision, StringComparison.Ordinal))
            return Results.Conflict(new { error = "Reopen the latest saved revision before running the design." });

        var service = context.RequestServices.GetService<DesignerBacktestService>();
        if (service is null)
            return StrategyDesignerUnavailable(jsonOptions);

        var preview = designService.Preview(document);
        preview = preview with { Trace = preview.Trace.Where(static step => step.StepId != "quant-script").ToArray() };
        try
        {
            var run = await service.RunAsync(document, scope, actor, accountId, from, to, evidenceLoop, ct,
                request.CostPresetId, request.Parameters).ConfigureAwait(false);
            var runMetrics = run.Metrics!.Metrics;
            var metrics = new Dictionary<string, string>
            {
                ["Fill count"] = run.RetainedFillCount.ToString(CultureInfo.InvariantCulture),
                ["Net P&L"] = runMetrics.NetPnl.ToString(CultureInfo.InvariantCulture),
                ["Final equity"] = runMetrics.FinalEquity.ToString(CultureInfo.InvariantCulture)
            };
            if (run.OutputMetadata.TryGetValue("designerRecentOrders", out var orders))
            {
                metrics["Complete selections"] = run.OutputMetadata["designerSelections"];
                metrics["Unresolved orders"] = run.OutputMetadata["designerUnresolvedOrders"];
                var submissions = JsonSerializer.Deserialize<StrategyDesignRunTraceEntry[]>(orders) ?? [];
                preview = preview with { Trace = [.. preview.Trace, .. submissions] };
            }
            var response = CreateBacktestResponse(document, preview, run.RunId, metrics, null,
                StrategyRunReadService.MapBiasDisclosure(run.Metrics.BiasDisclosure)) with
            {
                StrategyVersionSha256 = DesignerStrategyVersion.Read(run),
                DataSnapshotSha256 = run.ParameterSet?.GetValueOrDefault(DesignerStrategyVersion.DataSnapshotKey),
                DataProvenanceToken = run.DataProvenanceToken,
                ProviderProvenance = run.ProviderProvenance,
                PromotionCandidatePath = string.Equals(run.DataProvenanceToken, "real", StringComparison.Ordinal)
                    ? $"/api/promotion/evaluate/{run.RunId}" : null
            };
            return Results.Json(response, jsonOptions);
        }
        catch (DesignerBacktestBlockedException ex)
        {
            return Results.Json(CreateBacktestResponse(document, preview, null, new Dictionary<string, string>(), ex.Message),
                jsonOptions, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static StrategyDesignRunBacktestResponse CreateBacktestResponse(
        StrategyDesignDocument document,
        StrategyDesignPreviewResult preview,
        string? runId,
        IReadOnlyDictionary<string, string> metrics,
        string? runtimeError,
        BiasDisclosureDto? biasDisclosure = null)
    {
        var success = runId is not null && runtimeError is null;
        var trace = preview.Trace
            .Concat([
                new StrategyDesignRunTraceEntry(
                    "record-run",
                    "Record StrategyRunEntry",
                    success ? "complete" : "blocked",
                    success
                        ? $"Recorded backtest run {runId} for promotion review."
                        : runtimeError ?? "Backtest did not produce a recorded run.",
                    OccurredAt: DateTimeOffset.UtcNow)
            ])
            .ToArray();

        return new StrategyDesignRunBacktestResponse(
            success,
            runId,
            document.DocumentId,
            document.Name,
            preview.Validation,
            preview.Compiled,
            trace,
            preview.Rows,
            metrics,
            runtimeError,
            success ? $"/api/promotion/evaluate/{runId}" : null,
            success ? $"/api/workstation/runs/{runId}/review-packet" : null,
            biasDisclosure);
    }

    private static IResult StrategyDesignerUnavailable(JsonSerializerOptions jsonOptions)
        => Results.Json(
            new { error = "Strategy Designer services are not registered." },
            jsonOptions,
            statusCode: StatusCodes.Status501NotImplemented);

    private static void MapStrategyEngineEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        // Read-only arithmetic over two retained runs in the caller's scope; it writes nothing.
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsResearchComparison), async (string runId, string? researchRunId, HttpContext context) =>
        {
            var repository = context.RequestServices.GetService<IStrategyRepository>();
            if (repository is null)
            {
                return Results.Problem("Strategy run repository is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var comparison = await new StrategyRunResearchComparisonService(repository)
                .GetAsync(runId, researchRunId, ResolveStrategyRunReadScope(context), context.RequestAborted)
                .ConfigureAwait(false);
            return comparison is null
                ? Results.NotFound()
                : Results.Json(comparison, jsonOptions);
        })
        .WithName("GetRunResearchComparison")
        .Produces<StrategyRunResearchComparisonDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapPost(WorkstationSubroute(UiApiRoutes.RunsPortfolioStudy), async (StrategyRunPortfolioStudyRequest? request, HttpContext context) =>
        {
            var readService = context.RequestServices.GetService<StrategyRunReadService>();
            if (readService is null)
            {
                return Results.Problem("Strategy run service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (request is null)
            {
                return Results.BadRequest(new { error = "Name the runs to study." });
            }

            try
            {
                var study = await new StrategyRunPortfolioStudyService(readService)
                    .StudyAsync(request, ResolveStrategyRunReadScope(context), context.RequestAborted)
                    .ConfigureAwait(false);
                return study is null
                    ? Results.NotFound(new { error = "One or more run IDs not found." })
                    : Results.Json(study, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message.Split(" (Parameter", 2)[0] });
            }
        })
        .WithName("StudyRunsAsPortfolio").DeclareNonMutating("Adds the daily values several retained strategy runs already hold and returns the result; StrategyRunPortfolioStudyService reads through StrategyRunReadService.GetAuthorizedRunAsync and writes nothing.")
        .Produces<StrategyRunPortfolioStudyDto>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        // The reviews retained for a run and whether the latest still describes it. Writes nothing.
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsReviews), async (string runId, int? maxAgeDays, HttpContext context) =>
        {
            var reviews = context.RequestServices.GetService<StrategyRunReviewService>();
            if (reviews is null)
                return Results.Problem("Strategy run review service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            if (maxAgeDays is < 1 or > 3650)
                return Results.BadRequest(new { error = "maxAgeDays must be between 1 and 3650." });

            var history = await reviews
                .GetAsync(runId, ResolveStrategyRunReadScope(context), maxAgeDays, context.RequestAborted)
                .ConfigureAwait(false);
            return history is null ? Results.NotFound() : Results.Json(history, jsonOptions);
        })
        .WithName("GetRunReviews")
        .Produces<StrategyRunReviewHistoryDto>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        // Retains one review. It records a reading; it promotes, starts and stops nothing.
        group.MapPost(WorkstationSubroute(UiApiRoutes.RunsReviews), async (string runId, RecordStrategyRunReviewRequest? request, HttpContext context) =>
        {
            var reviews = context.RequestServices.GetService<StrategyRunReviewService>();
            if (reviews is null)
                return Results.Problem("Strategy run review service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            if (request is null)
                return Results.BadRequest(new { error = "A review is required." });

            var result = await reviews
                .RecordAsync(runId, request, actor, ResolveStrategyRunReadScope(context), context.RequestAborted)
                .ConfigureAwait(false);
            return result?.Status switch
            {
                null => Results.NotFound(),
                StrategyRunReviewTokens.ResultRecorded => Results.Json(result, jsonOptions, statusCode: StatusCodes.Status201Created),
                StrategyRunReviewTokens.ResultConflict => Results.Json(result, jsonOptions, statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(result, jsonOptions, statusCode: StatusCodes.Status400BadRequest)
            };
        })
        .WithName("RecordRunReview")
        .Produces<StrategyRunReviewResultDto>(201)
        .Produces<StrategyRunReviewResultDto>(400)
        .Produces(401)
        .Produces(404)
        .Produces<StrategyRunReviewResultDto>(409)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequirePermission(UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // What a paper or live run has done so far. It reads retained observations and the trading
        // engine's current activity, and pauses, stops and writes nothing.
        MapAccountingEvidence(group, jsonOptions);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsMonitoring), async (string runId, DateTimeOffset? asOf, HttpContext context) =>
        {
            var monitoring = context.RequestServices.GetService<StrategyRunMonitoringService>();
            if (monitoring is null)
                return Results.Problem("Strategy run monitoring service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            if (asOf > (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow())
                return Results.BadRequest(new { error = "asOf must not be in the future." });

            var reading = await monitoring
                .GetAsync(runId, ResolveStrategyRunReadScope(context), asOf, context.RequestAborted)
                .ConfigureAwait(false);
            return reading is null ? Results.NotFound() : Results.Json(reading, jsonOptions);
        })
        .WithName("GetRunMonitoring")
        .Produces<StrategyRunMonitoringDto>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        // Which paper and live runs need a reviewer. It reads the retained runs and reviews of the
        // caller's tenant and company and writes nothing.
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunReviewQueue), async (int? maxAgeDays, int? limit, HttpContext context) =>
        {
            var queue = context.RequestServices.GetService<StrategyRunReviewQueueService>();
            if (queue is null)
                return Results.Problem("Strategy run review queue service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            if (maxAgeDays is < 1 or > 3650)
                return Results.BadRequest(new { error = "maxAgeDays must be between 1 and 3650." });
            if (limit is < 1 or > StrategyRunReviewQueueService.MaxLimit)
                return Results.BadRequest(new { error = $"limit must be between 1 and {StrategyRunReviewQueueService.MaxLimit}." });

            var result = await queue
                .GetAsync(ResolveStrategyRunReadScope(context), maxAgeDays, limit ?? StrategyRunReviewQueueService.DefaultLimit, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetRunReviewQueue")
        .Produces<StrategyRunReviewQueueDto>(200)
        .Produces(400)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyEngineDefinitions), (HttpContext context) =>
        {
            var registry = context.RequestServices.GetService<StrategyEngineRegistry>();
            return registry is null
                ? StrategyEngineUnavailable(jsonOptions)
                : Results.Json(registry.GetDefinitions(), jsonOptions);
        })
        .WithName("GetStrategyEngineDefinitions").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyEngineDefinition>>(200)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyEngineValidateRun), (
            StrategyEngineValidateRunRequest? request,
            HttpContext context) =>
        {
            if (request?.RunRequest is null)
            {
                return Results.BadRequest(new { error = "A strategy run request is required." });
            }

            var validation = context.RequestServices.GetService<StrategyEngineValidationService>();
            if (validation is null)
            {
                return StrategyEngineUnavailable(jsonOptions);
            }

            var result = validation.Validate(request.RunRequest, request.DataAvailability ?? []);
            return result.IsValid
                ? Results.Json(result, jsonOptions)
                : Results.Json(result, jsonOptions, statusCode: StatusCodes.Status400BadRequest);
        })
        .WithName("ValidateStrategyEngineRun").DeclareNonMutating("Validates a posted run request against the engine registry and the supplied data availability; StrategyEngineValidationService holds only the registry and does not start or record a run.").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyEngineValidationResult>(200)
        .Produces<StrategyEngineValidationResult>(400)
        .Produces(501);
    }

    private static IResult StrategyEngineUnavailable(JsonSerializerOptions jsonOptions)
        => Results.Json(
            new { error = "Strategy Engine services are not registered." },
            jsonOptions,
            statusCode: StatusCodes.Status501NotImplemented);

    internal static StrategyRunReadScope ResolveStrategyRunReadScope(HttpContext context)
    {
        var accessor = context.RequestServices.GetService<IWorkstationTenantContextAccessor>();
        var tenantContext = accessor is not null && accessor.TryGetCurrent(out var current)
            ? current
            : HttpContextWorkstationTenantContextAccessor.Resolve(context);

        return new StrategyRunReadScope(tenantContext.TenantId, tenantContext.CompanyId);
    }

    internal static async ValueTask<object?> RequireStrategyRunReadAccessAsync(
        EndpointFilterInvocationContext invocationContext,
        EndpointFilterDelegate next)
    {
        var httpContext = invocationContext.HttpContext;
        var runId = httpContext.Request.RouteValues["runId"]?.ToString();
        var readService = httpContext.RequestServices.GetService<StrategyRunReadService>();
        if (readService is null)
        {
            return Results.Problem(
                "Strategy run service is not registered.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        if (string.IsNullOrWhiteSpace(runId) ||
            !await readService.IsRunAccessibleAsync(
                    runId,
                    ResolveStrategyRunReadScope(httpContext),
                    httpContext.RequestAborted)
                .ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        return await next(invocationContext).ConfigureAwait(false);
    }

    private static async Task<bool> AreStrategyRunsAccessibleAsync(
        StrategyRunReadService readService,
        IEnumerable<string> runIds,
        StrategyRunReadScope scope,
        CancellationToken ct)
    {
        foreach (var runId in runIds
                     .Where(static id => !string.IsNullOrWhiteSpace(id))
                     .Distinct(StringComparer.Ordinal))
        {
            if (!await readService.IsRunAccessibleAsync(runId, scope, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    private sealed record StrategyEngineValidateRunRequest(
        StrategyEngineRunRequest RunRequest,
        IReadOnlyList<StrategyEngineDataAvailability>? DataAvailability);
}
