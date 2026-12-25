using System.Text.Json.Serialization;

namespace Meridian.Contracts.Backfill;

/// <summary>What can be done about a queued backfill the host stopped during.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BackfillInterruptionState>))]
public enum BackfillInterruptionState
{
    /// <summary>Stored coverage does not contain every requested date. The missing ranges can be requested once.</summary>
    RangesMissing = 0,

    /// <summary>Stored coverage already contains every requested date.</summary>
    NothingMissing = 1,

    /// <summary>Stored coverage could not be read, so what is missing is unknown and nothing is offered.</summary>
    CoverageUnavailable = 2,

    /// <summary>The missing ranges were already requested as another job.</summary>
    AlreadyResubmitted = 3
}

/// <summary>Dates, inclusive, that stored coverage does not contain for one symbol.</summary>
public sealed record BackfillUncoveredRange(string Symbol, DateOnly From, DateOnly To);

/// <summary>
/// The uncovered part of one interrupted backfill. <paramref name="ConfirmationCode"/> is present only
/// when the ranges can be requested, and names exactly the ranges shown.
/// </summary>
public sealed record BackfillInterruptionRecovery(
    string ExecutionId,
    BackfillInterruptionState State,
    string Message,
    IReadOnlyList<BackfillUncoveredRange> Ranges,
    string? ConfirmationCode = null,
    string? ResubmissionId = null,
    string? ResubmissionStatus = null);

/// <summary>Confirms the ranges the operator reviewed.</summary>
public sealed record BackfillInterruptionConfirmation(string? ConfirmationCode);
