using Meridian.Contracts.AssetOperations;

namespace Meridian.Storage.AssetOperations;

/// <summary>
/// Reads and updates asset operations projections with their write approval.
/// </summary>
public interface IAssetOperationsProjectionStore
{
    Task<AssetOperationsDetailDto?> GetAsync(Guid securityId, CancellationToken ct = default);

    Task UpsertAsync(
        AssetOperationsProjectionDto projection,
        AssetOperationsWriteApprovalDto approval,
        CancellationToken ct = default);
}

internal static class AssetOperationsProjectionRules
{
    internal static void ValidateSubject(AssetOperationsProjectionDto projection)
    {
        if (projection.Subject.SecurityId == Guid.Empty)
        {
            throw new ArgumentException("Asset Operations projections require a non-empty security_id.", nameof(projection));
        }
    }
}
