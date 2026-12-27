using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>Whether a recovery receipt evaluated an objective. Only an evaluated receipt can prove one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecoveryObjectiveStateDto>))]
public enum RecoveryObjectiveStateDto
{
    Unproven,
    Proven,
    Breached
}

/// <summary>One recovery objective. The figures are present only when a receipt evaluated it.</summary>
public sealed record RecoveryObjectiveDto(RecoveryObjectiveStateDto State, double? MeasuredSeconds = null, double? LimitSeconds = null);

/// <summary>One recorded backup or restore drill. It never carries a path, connection or error text.</summary>
public sealed record RecoveryRunDto(DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc, bool Passed);

/// <summary>
/// The last recorded backup and restore drill. A null entry means none was ever recorded here, which does not
/// prove that none was taken.
/// </summary>
/// <param name="Available">False when the recorded receipts could not be read.</param>
/// <param name="UnreadableReceipts">Receipts that were present but could not be understood.</param>
/// <param name="LastBackup">The last backup that passed.</param>
/// <param name="LastBackupFailedAtUtc">A failed backup newer than the last one that passed.</param>
/// <param name="LastDrill">The last restore drill, whether or not it passed.</param>
/// <param name="RecoveryPoint">How much recent data could be lost (RPO), from the last drill.</param>
/// <param name="RecoveryTime">How long recovery took (RTO), from the last drill.</param>
public sealed record RecoveryStatusDto(
    bool Available,
    int UnreadableReceipts,
    RecoveryRunDto? LastBackup,
    DateTimeOffset? LastBackupFailedAtUtc,
    RecoveryRunDto? LastDrill,
    RecoveryObjectiveDto RecoveryPoint,
    RecoveryObjectiveDto RecoveryTime)
{
    /// <summary>The nightly restore check's last result. Null when no check has ever reported to this host.</summary>
    public RecoveryRestoreCheckDto? RestoreCheck { get; init; }
}

/// <summary>The last result of the nightly check that a backup can be restored.</summary>
/// <param name="Readable">False when a result is there but could not be read, so nothing else here is known.</param>
/// <param name="Overdue">True when a later check should have reported by now.</param>
public sealed record RecoveryRestoreCheckDto(
    bool Readable, bool Passed = false, DateTimeOffset? CompletedAtUtc = null, DateTimeOffset? LastPassedAtUtc = null, bool Overdue = false);
