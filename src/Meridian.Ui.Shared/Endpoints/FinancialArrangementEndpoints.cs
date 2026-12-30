using System.Text.Json;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Api;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The financial arrangement builder: list supported templates, preview a hypothetical arrangement,
/// compare alternatives (in total and by payment date), lay several arrangements on one obligation ladder,
/// preview an amendment, reconstruct a recorded revision history, project hypothetical calls, puts and prepayments, shift projected floating rates,
/// solve a break-even term, list required fixings and exchange complete
/// calculation evidence. Every call
/// is a calculation only — no server record, security or loan is created, and no ledger, cash or order
/// effect follows. The analyst can retain an exported packet as a file and reproduce its economics.
/// </summary>
public static class FinancialArrangementEndpoints
{
    public static void MapFinancialArrangementEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("FinancialArrangements");

        group.MapGet(UiApiRoutes.FinancialArrangementTemplates, ([FromServices] IFinancialArrangementWorkbenchService service)
                => Results.Json(service.ListTemplates(), jsonOptions))
            .WithName("ListFinancialArrangementTemplates")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .Produces<IReadOnlyList<FinancialArrangementTemplateDescriptor>>();

        group.MapPost(UiApiRoutes.FinancialArrangementRepaymentDesign, (JsonElement body, CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (System.Text.Encoding.UTF8.GetByteCount(body.GetRawText()) > 3 * RepaymentDesign.MaxPacketBytes)
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                try
                {
                    var request = RepaymentDesign.ReadRequest(body);
                    return Results.Json(RepaymentDesign.Evaluate(request, ct), jsonOptions);
                }
                catch (JsonException)
                {
                    return Results.BadRequest("Use a complete repayment design request with exact decimal strings.");
                }
            })
            .WithName("PreviewFinancialArrangementRepaymentDesign")
            .Accepts<RepaymentDesignRequest>("application/json")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<RepaymentDesignResponse>().Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status413PayloadTooLarge);

        group.MapPost(UiApiRoutes.FinancialArrangementPreview, async (FinancialArrangementPreviewRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(await service.PreviewAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("PreviewFinancialArrangement")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementPreview>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementComparison, async (FinancialArrangementComparisonRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Alternatives is null)
                    return Results.BadRequest("Alternatives to compare are required.");
                return Results.Json(await service.CompareAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("CompareFinancialArrangements")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementComparison>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementPeriodComparison, async (FinancialArrangementComparisonRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Alternatives is null)
                    return Results.BadRequest("Alternatives to compare are required.");
                return Results.Json(await service.ComparePeriodsAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("CompareFinancialArrangementPeriods")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementPeriodComparison>().Produces(StatusCodes.Status400BadRequest);

        var coverageJson = FixedIncomeHttpJson.Options(jsonOptions);
        group.MapPost(UiApiRoutes.FinancialArrangementStudyExport, async (JsonElement body,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                try
                {
                    return Results.Text(await service.ExportStudyAsync(FinancialArrangementEvidence.ReadStudyRequest(body), ct).ConfigureAwait(false), "application/json");
                }
                catch (Exception ex) when (ex is not OperationCanceledException && IsAnalysisRefusal(ex))
                {
                    return Results.BadRequest(EndpointHelpers.RefusalDetail(ex));
                }
            })
            .WithName("FinancialArrangementStudyExport")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<ArrangementStudyPacket>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementStudyReplay, (FinancialArrangementEvidenceReplayRequest body,
                CancellationToken ct) =>
            {
                try
                {
                    return Results.Text(FinancialArrangementEvidence.ReplayStudy(body.PackageJson, ct), "application/json");
                }
                catch (Exception ex) when (ex is not OperationCanceledException && IsAnalysisRefusal(ex))
                {
                    return Results.BadRequest(EndpointHelpers.RefusalDetail(ex));
                }
            })
            .WithName("FinancialArrangementStudyReplay")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<ArrangementStudyPacket>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementValuationExport, async (JsonElement body,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                try
                {
                    return Results.Text(await service.ExportValuationAsync(FinancialArrangementEvidence.ReadValuationRequest(body), ct).ConfigureAwait(false), "application/json");
                }
                catch (Exception ex) when (ex is not OperationCanceledException && IsAnalysisRefusal(ex))
                {
                    return Results.BadRequest(EndpointHelpers.RefusalDetail(ex));
                }
            })
            .WithName("FinancialArrangementValuationExport")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<object>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementValuationReplay, (FinancialArrangementEvidenceReplayRequest body,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                try
                {
                    return Results.Text(service.ReplayValuation(body.PackageJson, ct), "application/json");
                }
                catch (Exception ex) when (ex is not OperationCanceledException && IsAnalysisRefusal(ex))
                {
                    return Results.BadRequest(EndpointHelpers.RefusalDetail(ex));
                }
            })
            .WithName("FinancialArrangementValuationReplay")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<object>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementInterim, async (JsonElement body,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                try
                {
                    return Results.Json(await service.InterimAsync(FinancialArrangementEvidence.ReadInterimRequest(body), ct).ConfigureAwait(false), coverageJson);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && IsAnalysisRefusal(ex))
                {
                    return Results.BadRequest(EndpointHelpers.RefusalDetail(ex));
                }
            })
            .WithName("FinancialArrangementInterim")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<ArrangementInterimResult>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementCoverage, async (JsonElement body,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                try
                {
                    var request = FinancialArrangementEvidence.ReadCoverageRequest(body);
                    var ladder = await service.BuildObligationLadderAsync(request.Ladder, ct).ConfigureAwait(false);
                    return Results.Json(FinancialArrangementCoverage.Analyze(ladder, request.Funding, ct), coverageJson);
                }
                catch (JsonException)
                {
                    return Results.BadRequest("Supply complete ladder terms and dated funding. Check required fields, duplicate or unknown terms and exact decimal amounts.");
                }
                catch (OverflowException)
                {
                    return Results.BadRequest("The combined amounts exceed the supported decimal range.");
                }
                catch (ArgumentOutOfRangeException)
                {
                    return Results.BadRequest("Check the date range of the schedule and ladder buckets.");
                }
            })
            .WithName("AnalyzeFinancialArrangementCoverage")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<ArrangementCoverage>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementObligationLadder, async (FinancialArrangementObligationLadderRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Arrangements is null)
                    return Results.BadRequest("Arrangements to lay on the ladder are required.");
                return Results.Json(await service.BuildObligationLadderAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("BuildFinancialArrangementObligationLadder")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementObligationLadder>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementAmendmentPreview, async (FinancialArrangementAmendmentRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Original is null || request.Amendment is null)
                    return Results.BadRequest("An original arrangement and an amendment are required.");
                return Results.Json(await service.PreviewAmendmentAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("PreviewFinancialArrangementAmendment")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementAmendmentPreview>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementRevisionHistory, async (FinancialArrangementRevisionHistoryRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Original is null)
                    return Results.BadRequest("An original arrangement is required.");
                if (request.Amendments?.Count > FinancialArrangementRevisions.MaxAmendments)
                    return Results.BadRequest($"At most {FinancialArrangementRevisions.MaxAmendments} recorded amendments are reconstructed at once.");
                return Results.Json(await service.ReconstructRevisionsAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("ReconstructFinancialArrangementRevisionHistory")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementRevisionHistory>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementValuation, async (ArrangementValuationRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null || request.Basis is null)
                    return Results.BadRequest("An arrangement definition and a discount basis are required.");
                return Results.Json(await service.ValueAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("ValueFinancialArrangement")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<ArrangementValuation>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementRisk, async (ArrangementRiskRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Arrangements is not { Count: > 0 } || request.Arrangements.Any(a => a?.Definition is null || a.Basis is null))
                    return Results.BadRequest("Give each arrangement a definition and a discount basis.");
                return Results.Json(await service.RiskAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("MeasureFinancialArrangementRisk")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<ArrangementPortfolioRisk>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementAccounting, (ArrangementAccountingRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(service.PreviewAccounting(request, ct), jsonOptions);
            })
            .WithName("PreviewFinancialArrangementAccounting")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<ArrangementAccountingPreview>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementEvidenceExport, (JsonElement request,
                [FromServices] IFinancialArrangementWorkbenchService service, HttpContext context, CancellationToken ct) =>
            EndpointHelpers.GuardAsync(async () =>
            {
                ct.ThrowIfCancellationRequested();
                // An optional "scenarios" member retains hypothetical call or prepayment scenarios beside the preview.
                var (admitted, scenarios) = FinancialArrangementEvidence.ReadExportRequest(request);
                var packageJson = scenarios is null
                    ? await service.ExportEvidenceAsync(admitted, ct).ConfigureAwait(false)
                    : await service.ExportEvidenceAsync(admitted, scenarios, ct).ConfigureAwait(false);
                return Results.Text(packageJson, "application/json");
            }, "The arrangement evidence could not be exported.",
                mapException: ex => ex is ArgumentException or InvalidOperationException or OverflowException or JsonException or NotSupportedException
                    ? Results.BadRequest(EndpointHelpers.RefusalDetail(ex)) : null,
                context: context))
            .WithName("ExportFinancialArrangementEvidence")
            .Accepts<FinancialArrangementPreviewRequest>("application/json")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementEvidencePacket>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementEvidenceReplay, (FinancialArrangementEvidenceReplayRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, HttpContext context, CancellationToken ct) =>
            EndpointHelpers.GuardAsync(() =>
            {
                if (string.IsNullOrWhiteSpace(request?.PackageJson))
                    return Task.FromResult<IResult>(Results.BadRequest("An arrangement evidence package is required."));
                var replay = service.ReplayEvidence(request.PackageJson, ct);
                // Keep decimal operands as exact strings for browser inspection; the original packet
                // itself is always transported and downloaded without a JavaScript number round-trip.
                return Task.FromResult<IResult>(Results.Text(FinancialArrangementEvidence.SerializeReplay(replay), "application/json"));
            }, "The arrangement evidence could not be replayed.", context: context))
            .WithName("ReplayFinancialArrangementEvidence")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementEvidenceReplay>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementCallScenarios, (ArrangementCallScenarioRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(service.CallScenarios(request, ct), jsonOptions);
            })
            .WithName("PreviewFinancialArrangementCallScenarios")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementCallScenarios>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementFixingRequirements, async (FinancialArrangementPreviewRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(await service.FixingRequirementsAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("ListFinancialArrangementFixingRequirements")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementFixingInventory>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementPrepaymentScenario, async (ArrangementPrepaymentScenarioRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(await service.PrepaymentScenarioAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("PreviewFinancialArrangementPrepaymentScenario")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementPrepaymentScenario>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementPutScenarios, (ArrangementPutScenarioRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(service.PutScenarios(request, ct), jsonOptions);
            })
            .WithName("PreviewFinancialArrangementPutScenarios")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementPutScenarios>().Produces(StatusCodes.Status400BadRequest);

        group.MapPost(UiApiRoutes.FinancialArrangementRateShifts, async (FinancialArrangementRateShiftRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Definition is null)
                    return Results.BadRequest("An arrangement definition is required.");
                return Results.Json(await service.RateShiftGridAsync(request, ct).ConfigureAwait(false), jsonOptions);
            })
            .WithName("PreviewFinancialArrangementRateShifts")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementRateShiftGrid>().Produces(StatusCodes.Status400BadRequest);

        var breakEvenJsonOptions = FixedIncomeHttpJson.Options(jsonOptions);
        group.MapPost(UiApiRoutes.FinancialArrangementBreakEven, async (FinancialArrangementBreakEvenRequest? request,
                [FromServices] IFinancialArrangementWorkbenchService service, CancellationToken ct) =>
            {
                if (request?.Baseline is null || request.Alternative is null)
                    return Results.BadRequest("A baseline and an alternative arrangement are required.");
                // Decimals are written as exact strings so the solved definition round-trips through the browser
                // without binary floating-point loss; the comparison then recalculates exactly what was solved.
                return Results.Json(await service.BreakEvenAsync(request, ct).ConfigureAwait(false), breakEvenJsonOptions);
            })
            .WithName("SolveFinancialArrangementBreakEven")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ViewDirectLending)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FinancialArrangementBreakEven>().Produces(StatusCodes.Status400BadRequest);
    }

    private static bool IsAnalysisRefusal(Exception ex)
        => ex is ArgumentException or InvalidOperationException or OverflowException or JsonException or NotSupportedException;
}
