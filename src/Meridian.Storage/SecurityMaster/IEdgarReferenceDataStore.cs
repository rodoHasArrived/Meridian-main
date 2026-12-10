using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

/// <summary>
/// Retains EDGAR ticker associations, filer records, and reference data for subsequent lookup.
/// </summary>
public interface IEdgarReferenceDataStore
{
    Task SaveTickerAssociationsAsync(IReadOnlyList<EdgarTickerAssociation> associations, CancellationToken ct = default);

    Task<IReadOnlyList<EdgarTickerAssociation>> LoadTickerAssociationsAsync(CancellationToken ct = default);

    Task SaveFilerAsync(EdgarFilerRecord record, CancellationToken ct = default);

    Task<EdgarFilerRecord?> LoadFilerAsync(string cik, CancellationToken ct = default);

    Task SaveFactsAsync(EdgarFactsRecord record, CancellationToken ct = default);

    Task<EdgarFactsRecord?> LoadFactsAsync(string cik, CancellationToken ct = default);

    /// <summary>Retain immutable research inputs and return their content identity.</summary>
    Task<string> SaveResearchDatasetAsync(EdgarFilerRecord filer, EdgarFactsRecord facts, CancellationToken ct = default)
        => throw new NotSupportedException("Immutable EDGAR research persistence is unavailable.");

    Task<EdgarResearchDataset?> LoadResearchDatasetAsync(string cik, string datasetId, CancellationToken ct = default)
        => Task.FromResult<EdgarResearchDataset?>(null);

    Task SaveSecurityDataAsync(EdgarSecurityDataRecord record, CancellationToken ct = default);

    Task<EdgarSecurityDataRecord?> LoadSecurityDataAsync(string cik, CancellationToken ct = default);
}
