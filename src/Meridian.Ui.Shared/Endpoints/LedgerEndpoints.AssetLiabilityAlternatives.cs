using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Storage.FixedIncome;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    private const string AssetLiabilityAlternativesSnapshotKind = "asset-liability-alternatives";

    /// <summary>
    /// Hypothetical portfolio alternatives against one retained asset-liability run of the same account. The base run
    /// is only read; each evaluation is retained under its own run identity and never rewritten.
    /// </summary>
    public static void MapLedgerAssetLiabilityAlternativeEndpoints(this WebApplication app)
    {
        OversightRead(app.MapPost(UiApiRoutes.LedgerAccountAssetLiabilityAlternatives, async (
            Guid ledgerBookId, Guid accountId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var request = await BondWorkflowEndpoints.AlmBodyAsync<AssetLiabilityAlternativesRequest>(context).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(request.BaseRunId) || request.Alternatives is null)
                    return Results.BadRequest(new { error = "Supply the retained base run and a list of alternatives." });
                request = request with
                {
                    BaseRunId = request.BaseRunId.Trim(),
                    RunId = string.IsNullOrWhiteSpace(request.RunId) ? Guid.NewGuid().ToString("D") : request.RunId.Trim()
                };
                var ct = context.RequestAborted;
                var store = context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>();
                Task<AssetLiabilityAlternativesSnapshotDto?> ReadRunAsync() => store.ReadAsync<AssetLiabilityAlternativesSnapshotDto>(
                    scope.ForecastScope, AssetLiabilityAlternativesSnapshotKind, request.RunId!, ct);
                IResult Retried(AssetLiabilityAlternativesSnapshotDto existing) =>
                    JsonSerializer.Serialize(existing.Request) == JsonSerializer.Serialize(request)
                        ? Results.Json(existing.Result, BondWorkflowEndpoints.Json)
                        : Results.Conflict(new { error = "This evaluation run identity already names different inputs. Start a new run to change inputs." });

                if (await ReadRunAsync().ConfigureAwait(false) is { } retained)
                    return Retried(retained);
                var baseRun = await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(scope.ForecastScope, AssetLiabilitySnapshotKind,
                    request.BaseRunId, ct).ConfigureAwait(false);
                if (baseRun is null)
                    return Results.NotFound(new { error = "The base asset-liability run is not retained for this account." });
                var result = await context.RequestServices.GetRequiredService<IAssetLiabilityAlternativeService>()
                    .EvaluateAsync(scope.ForecastScope, baseRun, request, ct).ConfigureAwait(false);
                try
                {
                    await store.RetainAsync(scope.ForecastScope, AssetLiabilityAlternativesSnapshotKind, result.RunId,
                        new AssetLiabilityAlternativesSnapshotDto(request, result), ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // A concurrent request can publish first. Return that exact evaluation on a matching retry.
                    if (await ReadRunAsync().ConfigureAwait(false) is { } winner)
                        return Retried(winner);
                    throw;
                }
                return Results.Json(result, BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("EvaluateAccountAssetLiabilityAlternatives"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiabilityAlternatives, async (
            Guid ledgerBookId, Guid accountId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var rows = await context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>()
                    .ListProjectedAsync<AssetLiabilityAlternativesSnapshotDto, AssetLiabilityAlternativesRunSummaryDto>(
                        scope.ForecastScope, AssetLiabilityAlternativesSnapshotKind, snapshot =>
                        {
                            var r = snapshot.Result;
                            return new(r.RunId, r.GeneratedAt, r.BaseRunId, r.AnalysisStart,
                                r.Alternatives.Select(a => a.Definition.Name).ToArray());
                        }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(rows.Select(row => row.Value)
                    .OrderByDescending(row => row.GeneratedAt).ThenBy(row => row.RunId, StringComparer.Ordinal).ToArray(), BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("ListAccountAssetLiabilityAlternatives"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiabilityAlternativesRun, async (
            Guid ledgerBookId, Guid accountId, string runId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var retained = await context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>()
                    .ReadAsync<AssetLiabilityAlternativesSnapshotDto>(scope.ForecastScope, AssetLiabilityAlternativesSnapshotKind, runId, context.RequestAborted)
                    .ConfigureAwait(false);
                return retained is null ? Results.NotFound() : Results.Json(retained, BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("GetAccountAssetLiabilityAlternatives"));
    }
}
