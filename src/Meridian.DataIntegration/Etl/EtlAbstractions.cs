using Meridian.Contracts.Etl;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Pipeline;
using Meridian.Domain.Events;
using Meridian.Storage.Packaging;

namespace Meridian.DataIntegration.Etl;

/// <summary>Creates ETL jobs, retrieves their retained definitions, and executes configured runs.</summary>
public interface IEtlJobService
{
    Task<IngestionJob> CreateJobAsync(EtlJobDefinition definition, CancellationToken ct = default);
    Task<EtlJobDefinition?> GetDefinitionAsync(string jobId, CancellationToken ct = default);
    Task<EtlRunResult> RunAsync(string jobId, CancellationToken ct = default);
}

/// <summary>Exports artifacts for an ingestion job using its ETL delivery definition.</summary>
public interface IEtlExportService
{
    Task<EtlExportResult> ExportAsync(IngestionJob job, EtlJobDefinition definition, CancellationToken ct = default);
}

/// <summary>Coordinates ingestion job creation, state transitions, and checkpoint persistence for ETL runs.</summary>
public interface IEtlIngestionJobCoordinator
{
    Task<IngestionJob> CreateJobAsync(
        IngestionWorkloadType workloadType,
        string[] symbols,
        string provider,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        IngestionSla? sla = null,
        CancellationToken ct = default);

    IngestionJob? GetJob(string jobId);

    Task<bool> TransitionAsync(
        string jobId,
        IngestionJobState newState,
        string? errorMessage = null,
        CancellationToken ct = default);

    Task UpdateCheckpointAsync(
        string jobId,
        IngestionCheckpointToken checkpoint,
        CancellationToken ct = default);
}

/// <summary>Publishes normalized market events, exposes deduplication counts, and flushes pending writes.</summary>
public interface IEtlEventPipeline
{
    long DeduplicatedCount { get; }
    ValueTask PublishAsync(MarketEvent evt, CancellationToken ct = default);
    Task FlushAsync(CancellationToken ct = default);
}

/// <summary>Carries a normalized event or rejection details with the source record disposition and hash.</summary>
public sealed class NormalizationOutcome
{
    public required EtlRecordDisposition Disposition { get; init; }
    public MarketEvent? Event { get; init; }
    public string? RejectCode { get; init; }
    public string? RejectMessage { get; init; }
    public string? RecordHash { get; init; }
}

/// <summary>Summarizes a verified ETL run outcome, record counts, diagnostics, and optional export result.</summary>
public sealed class EtlRunResult
{
    public required VerifiedOperationOutcome Outcome { get; init; }
    public bool Success => Outcome.IsSuccessful;
    public EtlRunStatus Status => Success
        ? EtlRunStatus.Completed
        : RecordsAccepted > 0
            ? EtlRunStatus.Partial
            : EtlRunStatus.Failed;
    public int FilesProcessed { get; init; }
    public long RecordsProcessed { get; init; }
    public long RecordsAccepted { get; init; }
    public long RecordsRejected { get; init; }
    public long RecordsDeduplicated { get; init; }
    public long RecordsOutsideDateRange { get; init; }
    public string[] Errors { get; init; } = [];
    public string[] Warnings { get; init; } = [];
    public EtlExportResult? ExportResult { get; init; }
}

public enum EtlRunStatus
{
    Failed,
    Partial,
    Completed
}

/// <summary>Carries export success, artifact paths, optional package output, and failure details.</summary>
public sealed class EtlExportResult
{
    public bool Success { get; init; }
    public string[] ArtifactPaths { get; init; } = [];
    public PackageResult? PackageResult { get; init; }
    public string? Error { get; init; }
}
