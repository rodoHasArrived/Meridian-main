using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Storage.FixedIncome;
using Meridian.Application.FixedIncome;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>Liability profile CSV reading and the duplicate-financing check. Both are read-only and retain nothing.</summary>
    public static void MapLedgerAssetLiabilityImportEndpoints(this WebApplication app)
    {
        OversightRead(app.MapPost(UiApiRoutes.LedgerAccountAssetLiabilityProfileImport, async (
            Guid ledgerBookId, Guid accountId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var request = await BondWorkflowEndpoints.BodyAsync<AlmLiabilityCsvImportRequest>(context).ConfigureAwait(false);
                var result = LiabilityProfileCsvReader.Read(request);
                if (result.Profile is { } profile)
                    result = result with
                    {
                        FinancingCheck = await context.RequestServices.GetRequiredService<LiabilityFinancingCheckService>()
                            .CheckAsync(scope.ForecastScope, scope.Actor, profile, null, context.RequestAborted).ConfigureAwait(false)
                    };
                return Results.Json(result, BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("ReadAccountAssetLiabilityProfileCsv"));

        OversightRead(app.MapGet(UiApiRoutes.LedgerAccountAssetLiabilityFinancingCheck, async (
            Guid ledgerBookId, Guid accountId, string runId, HttpContext context) =>
            await ExecuteAccountOversightAsync(context, ledgerBookId, accountId, false, async scope =>
            {
                var run = await context.RequestServices.GetRequiredService<BondWorkspaceSnapshotStore>()
                    .ReadAsync<AssetLiabilityAnalysisSnapshotDto>(scope.ForecastScope, AssetLiabilitySnapshotKind, runId, context.RequestAborted)
                    .ConfigureAwait(false);
                var profile = run?.Result.ArrangementLiability?.Profile ?? run?.Request.Liabilities;
                return profile is null ? Results.NotFound() : Results.Json(await context.RequestServices.GetRequiredService<LiabilityFinancingCheckService>()
                    .CheckAsync(scope.ForecastScope, scope.Actor, profile, run!.Result.AnalysisStart, context.RequestAborted).ConfigureAwait(false),
                    BondWorkflowEndpoints.Json);
            }).ConfigureAwait(false)).WithName("CheckAccountAssetLiabilityFinancing"));
    }
}
