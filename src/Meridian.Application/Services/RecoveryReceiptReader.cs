using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Services;

/// <summary>
/// Reads the receipts <c>build/scripts/recovery</c> leaves in the data root: the summaries written with
/// <c>-PublishReceiptSummary</c>, and evaluated receipts saved there by <c>validate-recovery-receipt.ps1</c>.
/// It reports what they say and never repeats their paths or error text.
/// </summary>
public static class RecoveryReceiptReader
{
    public const string FolderName = "_recovery-receipts";
    private const long MaximumReceiptBytes = 256 * 1024;

    public static async Task<RecoveryStatusDto> ReadAsync(string dataRoot, ILogger logger, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var receipts = new List<RecoveryReceipt>();
        var unreadable = 0;
        try
        {
            if (!Directory.Exists(dataRoot))
                return Unavailable();
            var folder = Path.Combine(dataRoot, FolderName);
            foreach (var file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json") : [])
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var receipt = stream.Length > MaximumReceiptBytes ? null
                        : await JsonSerializer.DeserializeAsync(stream, RecoveryReceiptJsonContext.Default.RecoveryReceipt, ct).ConfigureAwait(false);
                    if (receipt is { SchemaVersion: 2, StartedAtUtc: not null } && receipt.Mode is "Backup" or "Restore" or "Drill")
                        receipts.Add(receipt);
                    else
                        unreadable++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    logger.LogWarning(ex, "Could not read a recovery receipt");
                    unreadable++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not list recovery receipts");
            return Unavailable();
        }

        // A drill that made its own backup counts; one that used a kept backup reports that backup's earlier time.
        var backup = receipts.Where(receipt => receipt is { Mode: "Backup" or "Drill", Passed: true, BackupCompletedAtUtc: not null } &&
                receipt.BackupCompletedAtUtc >= receipt.StartedAtUtc)
            .MaxBy(receipt => receipt.BackupCompletedAtUtc);
        var failedBackup = receipts.Where(receipt => receipt is { Mode: "Backup", Passed: false } &&
                (backup is null || receipt.StartedAtUtc > backup.BackupCompletedAtUtc))
            .Max(receipt => receipt.CompletedAtUtc ?? receipt.StartedAtUtc);
        // An evaluated copy of a drill has the same start time as the original.
        var drills = receipts.Where(receipt => receipt.Mode == "Drill").ToArray();
        var lastDrillStart = drills.Max(receipt => receipt.StartedAtUtc);
        var lastDrill = drills.Where(receipt => receipt.StartedAtUtc == lastDrillStart).ToArray();
        return new(true, unreadable,
            backup is null ? null : new(backup.StartedAtUtc!.Value, backup.BackupCompletedAtUtc, true),
            failedBackup,
            lastDrill is [var drill, ..] ? new(drill.StartedAtUtc!.Value, drill.CompletedAtUtc, lastDrill.All(receipt => receipt.Passed)) : null,
            Objective(lastDrill, receipt => (receipt.RpoStatus, receipt.MeasuredRpoSeconds, receipt.EffectiveMaximumRpoSeconds)),
            Objective(lastDrill, receipt => (receipt.RtoStatus, receipt.MeasuredRtoSeconds, receipt.EffectiveMaximumRtoSeconds)));
    }

    private static RecoveryStatusDto Unavailable() =>
        new(false, 0, null, null, null, new(RecoveryObjectiveStateDto.Unproven), new(RecoveryObjectiveStateDto.Unproven));

    private static RecoveryObjectiveDto Objective(RecoveryReceipt[] receipts, Func<RecoveryReceipt, (string? Status, double? Measured, double? Limit)> read)
    {
        foreach (var (status, measured, limit) in receipts.Where(receipt => receipt.Passed).Select(read)
                     .Where(value => value.Measured >= 0 && value.Limit > 0))
        {
            // The words and the figures must agree; a receipt that contradicts itself proves nothing.
            if (status == "breached" && measured > limit)
                return new(RecoveryObjectiveStateDto.Breached, measured, limit);
            if (status == "proven" && measured <= limit)
                return new(RecoveryObjectiveStateDto.Proven, measured, limit);
        }
        return new(RecoveryObjectiveStateDto.Unproven);
    }
}

internal sealed record RecoveryReceipt(
    int SchemaVersion,
    string? Mode,
    string? Status,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? BackupCompletedAtUtc,
    string? RpoStatus,
    string? RtoStatus,
    double? MeasuredRpoSeconds,
    double? MeasuredRtoSeconds,
    double? EffectiveMaximumRpoSeconds,
    double? EffectiveMaximumRtoSeconds)
{
    [JsonIgnore]
    public bool Passed => Status == "passed";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RecoveryReceipt))]
internal sealed partial class RecoveryReceiptJsonContext : JsonSerializerContext;
