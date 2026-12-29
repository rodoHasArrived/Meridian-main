using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Application.Monitoring;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Application.ProviderRouting;
using Meridian.DataIntegration.Monitoring;
using Meridian.Reporting;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Identity.Auth;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.StrategyEngine;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Collectors;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Instruments.AssetOperations;
using Meridian.QuantScript.Compilation;
using Meridian.Storage.Export;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Query;
using Meridian.Storage.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Contracts.Reconciliation;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ContractSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// Collateral ingest and exposure. Split out of the main map so the endpoint file stays under the
    /// no-new-god-file cap; the retention, tenant-partitioning and newest-wins rules these two routes
    /// depend on are documented on <see cref="Services.CollateralIngestionBuffer"/>.
    /// </summary>
    private static void MapCollateralEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationCollateralIngest), async (
            IReadOnlyList<CollateralInputRow> rows,
            HttpContext context) =>
        {
            if (!HasOperationsContinuityMutationPermission(context))
            {
                return Results.Forbid();
            }

            // Before anything reads it. A body of `null` binds to a null list and an element of `null`
            // survives into the list, both of which are well-formed JSON the deserializer accepts --
            // so a malformed delivery would fault on the first dereference and answer 500, when the
            // whole point of validating here is that a producer gets told what to fix.
            if (rows is null)
            {
                return Results.BadRequest(new { error = "The request body must be an array of collateral rows." });
            }

            const int maxRowsPerRequest = 1_000;
            if (rows.Count > maxRowsPerRequest)
            {
                return Results.BadRequest(new { error = $"A maximum of {maxRowsPerRequest} collateral rows can be ingested per request." });
            }

            var buffer = context.RequestServices.GetService<CollateralIngestionBuffer>();
            var journal = context.RequestServices.GetService<CollateralObservationJournal>();
            if (buffer is null && journal is null)
            {
                return Results.Accepted(value: new { ingested = 0, buffered = false });
            }

            // Validated before it can be retained. A non-consuming buffer keeps whatever it accepts, so
            // one malformed row poisons every later read for that tenant: a null counterparty survives
            // into BuildSnapshots, whose GroupBy key reaches ResolvePolicy and throws, and the row stays
            // until eviction. A future-dated AsOf is the same shape of problem -- newest-wins would make
            // it permanently authoritative and freeze that exposure.
            if (!CollateralDeliveryValidator.TryValidate(rows, out var rejection))
            {
                return Results.BadRequest(new { error = rejection });
            }

            // One call, not a loop: a delivery replaces the exposures it restates, so ingesting row by
            // row would make the batch overwrite itself. Scoped to the tenant the server resolved,
            // never the payload -- the buffer is a singleton, so an unscoped write reaches every tenant.
            var scope = CollateralTenantScope.ForRequest(context);
            CollateralIngestOutcome outcome;
            try
            {
                if (journal is null)
                    outcome = buffer!.IngestBatch(scope, rows);
                else
                {
                    if (!CollateralObservationJournal.Scoped(scope) || !EndpointAuthorization.TryResolveActor(context, out var actor)
                        || string.IsNullOrWhiteSpace(actor))
                        return EndpointHelpers.Forbidden();
                    outcome = await journal.AppendAsync(scope, rows, actor, context.RequestAborted).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (CollateralObservationJournal.StorageFailure(ex))
            {
                return Results.Problem("Collateral delivery is unconfirmed. Check retained observations before retrying.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            if (outcome == CollateralIngestOutcome.ObservationExceedsWindow)
            {
                // The one thing the buffer cannot absorb. Observations are evicted whole, so an
                // observation past the window would delete itself and report that counterparty as
                // absent -- and answering 202 for the request that crossed the line is what would make
                // that silent. Refused instead, with what is already held left intact.
                return Results.BadRequest(new
                {
                    error = $"This delivery would leave one exposure holding more than the {CollateralIngestionBuffer.MaxBufferedRows:N0}-row retention window; nothing from it was retained. Narrow the exposure or report it as separate identities."
                });
            }

            return Results.Accepted(value: new { ingested = rows.Count, buffered = true, durable = journal is not null });
        })
        .WithName("IngestCollateralRows").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces(202)
        .Produces(400)
        .Produces(403)
        .Produces(429).Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationCollateralExposure), async (HttpContext context) =>
        {
            if (!HasOperationsContinuityReadPermission(context))
            {
                return Results.Forbid();
            }

            var service = context.RequestServices.GetRequiredService<CollateralExposureService>();
            var buffer = context.RequestServices.GetService<CollateralIngestionBuffer>();
            var scope = CollateralTenantScope.ForRequest(context);
            context.Response.Headers.CacheControl = "no-store";
            if (context.RequestServices.GetService<CollateralObservationJournal>() is not { } journal)
                return Results.Json(BuildCollateralExposureSnapshot(service, buffer?.SnapshotCurrent(scope) ?? []), jsonOptions);
            if (!CollateralObservationJournal.Scoped(scope))
                return EndpointHelpers.Forbidden();
            try
            {
                var rows = await journal.ReadAsync(scope, context.RequestAborted).ConfigureAwait(false);
                var result = BuildCollateralExposureSnapshot(service, rows);
                return Results.Json(result with { IngestionMode = rows.Count == 0 ? "retained observations (empty)" : "retained observations" },
                    jsonOptions);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (CollateralObservationJournal.StorageFailure(ex))
            {
                return Results.Problem("Retained collateral is unavailable. Check the observation journal and storage.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithName("GetWorkstationCollateralExposure").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<ExposureSnapshotDto>(200)
        .Produces(403).Produces(503);
    }
}
