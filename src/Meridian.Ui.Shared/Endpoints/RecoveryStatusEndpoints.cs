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
        {
            if (store is null)
                return ApiProblemDetails.ServiceUnavailable(context, "host configuration");
            var logger = loggers.CreateLogger(nameof(RecoveryStatusEndpoints));
            var status = await RecoveryReceiptReader.ReadAsync(store.GetDataRoot(), logger, ct).ConfigureAwait(false);
            return Results.Json(status with { RestoreCheck = await ReadRestoreCheckAsync(store, logger, ct).ConfigureAwait(false) }, jsonOptions);
        })
        .WithName("GetRecoveryStatus").WithTags("Diagnostics")
        .WithDescription("Returns the last recorded backup, restore drill and nightly restore check, and whether recovery objectives were evaluated. Contains no paths.")
        .RequirePermission(UserPermission.ViewDiagnostics)
        .Produces<RecoveryStatusDto>(200)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    internal static async Task<RecoveryRestoreCheckDto?> ReadRestoreCheckAsync(ConfigStore store, ILogger logger, CancellationToken ct)
    {
        try
        {
            return await WorkstationEndpoints.ReadRestoreCheckAsync(store, ct).ConfigureAwait(false) is { } check
                ? new(true, check.Passed, check.CompletedAtUtc, check.LastPassedAtUtc, DateTimeOffset.UtcNow > check.OverdueAtUtc)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(ex, "Unable to read the restore check result");
            return new(Readable: false);
        }
    }
}
