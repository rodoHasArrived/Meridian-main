using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Defines ingestion of SEC EDGAR data into the Security Master workflow.
/// </summary>
public interface IEdgarIngestOrchestrator
{
    Task<EdgarIngestResult> IngestAsync(EdgarIngestRequest request, CancellationToken ct = default);

    /// <summary>
    /// Runs the ingest with a way to stage a governed creation draft, the seam the import planner uses.
    /// It is called for a new security only while the Institutional governance profile is in force; a
    /// caller without one has its new securities refused under that profile, never created directly.
    /// </summary>
    Task<EdgarIngestResult> IngestAsync(
        EdgarIngestRequest request,
        Func<CreateSecurityRequest, CancellationToken, Task<Guid>>? stageDraft,
        CancellationToken ct);
}
