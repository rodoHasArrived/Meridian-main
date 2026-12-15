namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Optional current-detail read capability. Missing identities are omitted and duplicate
/// IDs share a result. No historical or cross-statement snapshot is implied.
/// </summary>
public interface ICurrentSecurityBatchReader
{
    const int MaxBatchSize = 256;

    Task<IReadOnlyDictionary<Guid, SecurityDetailDto>> GetCurrentDetailsAsync(
        IReadOnlyCollection<Guid> securityIds, CancellationToken ct = default);
}
