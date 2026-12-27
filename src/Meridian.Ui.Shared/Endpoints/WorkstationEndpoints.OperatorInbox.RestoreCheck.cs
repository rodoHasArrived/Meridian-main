using System.Globalization;
using Meridian.Application.Services;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// Warns when the nightly restore check failed or stopped reporting. A host that never ran the
    /// check gets no item: only a check that has reported once says when the next is due.
    /// </summary>
    private static async Task AddRestoreCheckWorkItemAsync(HttpContext context, List<OperatorWorkItemDto> workItems, DateTimeOffset asOf)
    {
        if (context.RequestServices.GetService<ConfigStore>() is not { } store)
            return;

        try
        {
            var status = await ReadRestoreCheckAsync(store, context.RequestAborted).ConfigureAwait(false);
            if (status is not null && BuildRestoreCheckWorkItem(status, asOf) is { } item)
                workItems.Add(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Unknown is reported as unknown; it must not read as "backups are fine".
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.OperatorInbox")
                .LogWarning(ex, "Unable to read the restore check result for the operator inbox");
            workItems.Add(RestoreCheckItem("unreadable", "The last restore check result could not be read",
                "It is not known whether the latest backup can be restored. Run the nightly restore check again.",
                OperatorWorkItemToneDto.Warning, asOf));
        }
    }

    /// <summary>The latest nightly result in the data roots the check may have used, or null when none ever reported.</summary>
    internal static Task<RestoreCheckStatus?> ReadRestoreCheckAsync(ConfigStore store, CancellationToken ct)
    {
        var variable = Environment.GetEnvironmentVariable("MDC_DATA_ROOT");
        string[] roots = string.IsNullOrWhiteSpace(variable) ? [store.GetDataRoot()] : [store.GetDataRoot(), variable];
        return RestoreCheckStatusReader.ReadLatestAsync(roots, ct);
    }

    internal static OperatorWorkItemDto? BuildRestoreCheckWorkItem(RestoreCheckStatus status, DateTimeOffset asOf)
    {
        var overdue = asOf > status.OverdueAtUtc;
        if (status.Passed && !overdue)
            return null;

        var lastProven = status.LastPassedAtUtc is { } passed
            ? $"A backup was last proven restorable on {Utc(passed)}."
            : "No backup has been proven restorable yet.";
        var stopped = overdue ? $" No check has reported since {Utc(status.CompletedAtUtc)}, so also check its schedule." : "";
        return status.Passed
            ? RestoreCheckItem($"stopped-{status.OverdueAtUtc.UtcTicks}", "The nightly restore check has stopped running",
                $"{lastProven} The next check was due by {Utc(status.OverdueAtUtc)}. Check its scheduled task on the backup machine.",
                OperatorWorkItemToneDto.Warning, status.OverdueAtUtc)
            : RestoreCheckItem($"failed-{(status.FailingSinceUtc ?? status.CompletedAtUtc).UtcTicks}{(overdue ? "-stopped" : "")}", "The nightly restore check failed",
                $"{lastProven} {(status.ConsecutiveFailures > 1 ? $"The last {status.ConsecutiveFailures} checks failed." : "The latest check failed.")}{stopped} "
                    + "The reason is in restore-check-status.json in the backup folder.",
                OperatorWorkItemToneDto.Critical, status.CompletedAtUtc);

        static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
    }

    // Acknowledgements are kept by id, so each new run of failures needs its own.
    private static OperatorWorkItemDto RestoreCheckItem(string id, string label, string detail, OperatorWorkItemToneDto tone, DateTimeOffset createdAt) => new(
        WorkItemId: BuildOperatorInboxScopedId("restore-check", id),
        Kind: OperatorWorkItemKindDto.BackupRecovery,
        Label: label,
        Detail: detail,
        Tone: tone,
        CreatedAt: createdAt,
        Workspace: "Settings",
        TargetRoute: "/settings/diagnostics",
        TargetPageTag: "Diagnostics");
}
