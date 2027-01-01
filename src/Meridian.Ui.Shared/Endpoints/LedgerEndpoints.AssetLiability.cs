using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage.FixedIncome;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    private const string AssetLiabilitySnapshotKind = "asset-liability";
    private const string AssetLiabilityDedicationSnapshotKind = "asset-liability-dedication";

    /// <summary>
    /// Account asset-liability analysis: a hypothetical, read-only calculation over accepted holdings and a
    /// supplied liability profile, retained under its run identity and never rewritten.
    /// </summary>
    public static void MapLedgerAssetLiabilityEndpoints(this WebApplication app)
    {
        OversightRead(app.MapPost(UiApiRoutes.LedgerAccountAssetLiability, async (
            Guid ledgerBookId, Guid accountId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var request = await BondWorkflowEndpoints.AlmBodyAsync<AssetLiabilityAnalysisRequest>(context).ConfigureAwait(false);
                if (request.OpeningLiquidity is null || (request.Liabilities is null) == (request.ArrangementDefinition is null))
                    return Results.BadRequest(new { error = "Supply opening liquidity and exactly one liability source: a manual profile or a hypothetical arrangement." });
                var store = context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>();
                request = request with { RunId = string.IsNullOrWhiteSpace(request.RunId) ? Guid.NewGuid().ToString("D") : request.RunId.Trim() };
                var ct = context.RequestAborted;
                Task<AssetLiabilityAnalysisSnapshotDto?> ReadRunAsync() => store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(
                    scope.ForecastScope, AssetLiabilitySnapshotKind, request.RunId!, ct);
                IResult Retried(AssetLiabilityAnalysisSnapshotDto existing) =>
                    System.Text.Json.JsonSerializer.Serialize(existing.Request) == System.Text.Json.JsonSerializer.Serialize(request)
                        ? Results.Json(existing.Result, BondWorkflowEndpoints.Json)
                        : Results.Conflict(new { error = "This analysis run identity already names different inputs. Start a new run to change inputs." });

                if (await ReadRunAsync().ConfigureAwait(false) is { } retained)
                    return Retried(retained);
                var result = await context.RequestServices.GetRequiredService<IAssetLiabilityAnalysisService>()
                    .AnalyzeAsync(scope.ForecastScope, request, ct).ConfigureAwait(false);
                try
                {
                    await store.RetainAsync(scope.ForecastScope, AssetLiabilitySnapshotKind, result.RunId,
                        new AssetLiabilityAnalysisSnapshotDto(request, result), ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // A concurrent request can publish first. Return that exact analysis on a matching retry.
                    if (await ReadRunAsync().ConfigureAwait(false) is { } winner)
                        return Retried(winner);
                    throw;
                }
                return Results.Json(result, BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("AnalyzeAccountAssetLiability"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiability, async (
            Guid ledgerBookId, Guid accountId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var rows = await context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>()
                    .ListAsync<AssetLiabilityAnalysisSnapshotDto>(scope.ForecastScope, AssetLiabilitySnapshotKind, context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(rows.Select(row => AssetLiabilityRunHistory.Summarize(row.Value.Result))
                    .OrderByDescending(row => row.GeneratedAt).ThenBy(row => row.RunId, StringComparer.Ordinal).ToArray(), BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("ListAccountAssetLiabilityRuns"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiabilityRun, async (
            Guid ledgerBookId, Guid accountId, string runId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var retained = await context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>()
                    .ReadAsync<AssetLiabilityAnalysisSnapshotDto>(scope.ForecastScope, AssetLiabilitySnapshotKind, runId, context.RequestAborted)
                    .ConfigureAwait(false);
                return retained is null ? Results.NotFound() : Results.Json(retained, BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("GetAccountAssetLiabilityRun"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiabilityComparison, async (
            Guid ledgerBookId, Guid accountId, string runId, string otherRunId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var store = context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>();
                var baseline = await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(scope.ForecastScope, AssetLiabilitySnapshotKind, runId,
                    context.RequestAborted).ConfigureAwait(false);
                var compare = await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(scope.ForecastScope, AssetLiabilitySnapshotKind, otherRunId,
                    context.RequestAborted).ConfigureAwait(false);
                return baseline is null || compare is null
                    ? Results.NotFound()
                    : Results.Json(await context.RequestServices.GetRequiredService<IAssetLiabilityAnalysisService>()
                        .CompareAsync(baseline.Result, compare.Result, context.RequestAborted).ConfigureAwait(false), BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("CompareAccountAssetLiabilityRuns"));
        OversightRead(app.MapPost(UiApiRoutes.LedgerAccountAssetLiabilityDedication, async (
            Guid ledgerBookId, Guid accountId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var request = await BondWorkflowEndpoints.AlmBodyAsync<AssetLiabilityDedicationRequest>(context).ConfigureAwait(false);
                if (request.Liabilities is null || request.OpeningLiquidity is null || request.Candidates is null)
                    return Results.BadRequest(new { error = "Supply a liability profile, opening cash and a candidate list (which may be empty)." });
                var store = context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>();
                request = request with { RunId = string.IsNullOrWhiteSpace(request.RunId) ? Guid.NewGuid().ToString("D") : request.RunId.Trim() };
                var ct = context.RequestAborted;
                Task<AssetLiabilityDedicationSnapshotDto?> ReadRunAsync() => store.ReadAsync<AssetLiabilityDedicationSnapshotDto>(
                    scope.ForecastScope, AssetLiabilityDedicationSnapshotKind, request.RunId!, ct);
                IResult Retried(AssetLiabilityDedicationSnapshotDto existing) =>
                    System.Text.Json.JsonSerializer.Serialize(existing.Request) == System.Text.Json.JsonSerializer.Serialize(request)
                        ? Results.Json(existing.Result, BondWorkflowEndpoints.Json)
                        : Results.Conflict(new { error = "This proposal run identity already names different inputs. Start a new run to change inputs." });

                if (await ReadRunAsync().ConfigureAwait(false) is { } retained)
                    return Retried(retained);
                var result = await context.RequestServices.GetRequiredService<IAssetLiabilityDedicationService>()
                    .ProposeAsync(scope.ForecastScope, request, ct).ConfigureAwait(false);
                try
                {
                    await store.RetainAsync(scope.ForecastScope, AssetLiabilityDedicationSnapshotKind, result.RunId,
                        new AssetLiabilityDedicationSnapshotDto(request, result), ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    if (await ReadRunAsync().ConfigureAwait(false) is { } winner)
                        return Retried(winner);
                    throw;
                }
                return Results.Json(result, BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("ProposeAccountAssetLiabilityDedication"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiabilityDedication, async (
            Guid ledgerBookId, Guid accountId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var rows = await context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>()
                    .ListAsync<AssetLiabilityDedicationSnapshotDto>(scope.ForecastScope, AssetLiabilityDedicationSnapshotKind, context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(rows.Select(row => row.Value.Result)
                    .Select(r => new AssetLiabilityDedicationRunSummaryDto(r.RunId, r.GeneratedAt, r.AnalysisStart, r.Currency,
                        r.LiabilityProfileId, r.LiabilityProfileVersion, r.Status, r.NewMoney, r.TotalPurchaseCost, r.CurrentFirstShortfallDate))
                    .OrderByDescending(row => row.GeneratedAt).ThenBy(row => row.RunId, StringComparer.Ordinal).ToArray(), BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("ListAccountAssetLiabilityDedications"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiabilityDedicationRun, async (
            Guid ledgerBookId, Guid accountId, string runId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var retained = await context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>()
                    .ReadAsync<AssetLiabilityDedicationSnapshotDto>(scope.ForecastScope, AssetLiabilityDedicationSnapshotKind, runId, context.RequestAborted)
                    .ConfigureAwait(false);
                return retained is null ? Results.NotFound() : Results.Json(retained, BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("GetAccountAssetLiabilityDedication"));
    }
}
