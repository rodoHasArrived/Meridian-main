using Meridian.Contracts.Api;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Snapshot of Security Master ingest activity for UI/API status surfaces.
/// </summary>
public sealed record SecurityMasterIngestStatusSnapshot(
    SecurityMasterActiveImportStatus? ActiveImport,
    SecurityMasterCompletedImportStatus? LastCompleted)
{
    public SecurityMasterInterruptedImport? LastInterrupted { get; init; }
}

/// <summary>
/// Active Security Master ingest progress.
/// </summary>
public sealed record SecurityMasterActiveImportStatus(
    string FileExtension,
    int Total,
    int Processed,
    int Imported,
    int Skipped,
    int Failed,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Summary for the last completed Security Master ingest.
/// </summary>
public sealed record SecurityMasterCompletedImportStatus(
    string FileExtension,
    int Total,
    int Processed,
    int Imported,
    int Skipped,
    int Failed,
    int? ConflictsDetected,
    int ErrorCount,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc)
{
    public string? FileError { get; init; }
    public bool? ConflictComparisonAvailable { get; init; }
    public int UnconfirmedWrites { get; init; }
    public int DraftsStaged { get; init; }
    public int CreationsRefused { get; init; }

    internal static SecurityMasterCompletedImportStatus FromResult(
        string fileExtension, DateTimeOffset startedAtUtc, SecurityMasterImportResult result)
    {
        var countedRows = result.Imported + result.Skipped + result.Failed + result.DraftsStaged;
        return new SecurityMasterCompletedImportStatus(
            fileExtension, countedRows, countedRows, result.Imported, result.Skipped, result.Failed,
            result.ConflictsDetected, result.Errors.Count, startedAtUtc, DateTimeOffset.UtcNow)
        {
            ConflictComparisonAvailable = result.ConflictComparisonAvailable,
            UnconfirmedWrites = result.UnconfirmedWrites,
            DraftsStaged = result.DraftsStaged,
            CreationsRefused = result.CreationsRefused,
            FileError = result.FileError is null ? null : "Import file refused. See the import result for details."
        };
    }
}

/// <summary>
/// Exposes runtime Security Master ingest status.
/// </summary>
public interface ISecurityMasterIngestStatusService
{
    /// <summary>
    /// Gets the latest ingest status snapshot.
    /// </summary>
    SecurityMasterIngestStatusSnapshot GetSnapshot();
}
