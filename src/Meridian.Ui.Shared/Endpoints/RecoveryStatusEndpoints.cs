using System.Text.Json;
using Meridian.Application.Services;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>Shows when a backup and a restore drill were last recorded. It cannot start either.</summary>
public static class RecoveryStatusEndpoints
{
    public static void MapRecoveryStatusEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.DiagnosticsRecovery, async (HttpContext context, [FromServices] ConfigStore? store, ILoggerFactory loggers, CancellationToken ct) =>
            store is null
                ? ApiProblemDetails.ServiceUnavailable(context, "host configuration")
                : Results.Json(await RecoveryReceiptReader.ReadAsync(store.GetDataRoot(), loggers.CreateLogger(nameof(RecoveryStatusEndpoints)), ct)
                    .ConfigureAwait(false), jsonOptions))
        .WithName("GetRecoveryStatus").WithTags("Diagnostics")
        .WithDescription("Returns the last recorded backup and restore drill, and whether recovery objectives were evaluated. Contains no paths.")
        .RequirePermission(UserPermission.ViewDiagnostics)
        .Produces<RecoveryStatusDto>(200)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }
}
