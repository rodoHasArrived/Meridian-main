using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Security Master reference-data exchange: export a <c>meridian.security-master-exchange</c> v1
/// package (or its CSV renderings) and review a received package against this installation. Both
/// routes are read-only; importing a package goes through the existing governed import routes, which
/// verify the package before any row is planned or created.
/// </summary>
public static partial class SecurityMasterEndpoints
{
    private static void MapSecurityMasterExchangeEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        // GET /api/security-master/exchange/package?format=json|import-csv|crosswalk-csv&includeInactive=false
        group.MapGet(UiApiRoutes.SecurityMasterExchangePackage, async (
            string? format,
            bool? includeInactive,
            HttpContext context,
            [FromServices] SecurityMasterExchangeExporter? exporter,
            CancellationToken ct) =>
        {
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            if (exporter is null)
                return Results.Problem("Exporting needs the Security Master store.", statusCode: StatusCodes.Status501NotImplemented);

            var normalizedFormat = string.IsNullOrWhiteSpace(format) ? "json" : format.Trim().ToLowerInvariant();
            if (normalizedFormat is not ("json" or "import-csv" or "crosswalk-csv"))
                return Results.Problem($"Unknown format '{format}'. Use json, import-csv or crosswalk-csv.", statusCode: StatusCodes.Status400BadRequest);

            var package = await exporter.ExportAsync(actor, includeInactive ?? false, ct: ct).ConfigureAwait(false);
            context.Response.Headers["X-Meridian-Exchange-Schema"] = $"{package.Schema}/v{package.SchemaVersion}";
            context.Response.Headers["X-Meridian-Exchange-Content-Sha256"] = package.ContentSha256;
            if (normalizedFormat == "json")
            {
                return Results.Text(SecurityMasterExchangePackageReader.Serialize(package), "application/json");
            }

            var rendering = normalizedFormat == "import-csv"
                ? SecurityMasterExchangeCsv.RenderImportCsv(package)
                : SecurityMasterExchangeCsv.RenderCrosswalkCsv(package);
            // A CSV rendering is lossy; the header states how much it left out so a caller can fall back
            // to the JSON package rather than assume the file is complete.
            context.Response.Headers["X-Meridian-Exchange-Rows-Written"] = rendering.RowsWritten.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers["X-Meridian-Exchange-Rows-Omitted"] = rendering.Omissions.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Text(rendering.Csv, "text/csv");
        })
        .WithName("ExportSecurityMasterExchangePackage")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterExchangePackage>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status501NotImplemented);

        // POST /api/security-master/exchange/reconcile — verify a received package, dry-run its import and
        // reconcile it against this installation. Writes nothing.
        group.MapPost(UiApiRoutes.SecurityMasterExchangeReconcile, async (
            SecurityMasterExchangeReconcileRequest request,
            HttpContext context,
            [FromServices] SecurityMasterExchangeReviewer? reviewer,
            CancellationToken ct) =>
        {
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            if (reviewer is null)
                return Results.Problem("Reviewing a package needs the Security Master store.", statusCode: StatusCodes.Status501NotImplemented);
            if (request is null || string.IsNullOrWhiteSpace(request.PackageContent))
                return Results.Problem("packageContent is required.", statusCode: StatusCodes.Status400BadRequest);

            var review = await reviewer.ReviewAsync(request.PackageContent, actor, ct).ConfigureAwait(false);
            return review.Verified
                ? Results.Json(review, jsonOptions)
                : Results.Json(review, jsonOptions, statusCode: StatusCodes.Status422UnprocessableEntity);
        })
        .WithName("ReconcileSecurityMasterExchangePackage")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterExchangeReview>(StatusCodes.Status200OK)
        .Produces<SecurityMasterExchangeReview>(StatusCodes.Status422UnprocessableEntity)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status501NotImplemented);
    }
}
