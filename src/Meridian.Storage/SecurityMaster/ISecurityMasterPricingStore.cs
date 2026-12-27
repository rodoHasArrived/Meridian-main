using System.Collections.Generic;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

/// <summary>A security and a lower-case source ID that a pricing hierarchy consults for it.</summary>
public sealed record SecurityPricingSourceUse(Guid SecurityId, string SourceId);

/// <summary>
/// Persists pricing hierarchies, observations, selections, and retained close price evidence.
/// </summary>
public interface ISecurityMasterPricingStore
{
    Task<SecurityPricingHierarchyDto?> GetHierarchyAsync(Guid securityId, string? accountId, CancellationToken ct = default);
    Task<SecurityPricingHierarchyDto?> GetHierarchyAsOfAsync(Guid securityId, string? accountId, DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null);
    /// <summary>
    /// Lists each distinct security and normalized source ID, from hierarchies in force at
    /// <paramref name="asOf"/> in any account scope, whose source ID ends with <paramref name="sourceIdSuffix"/>.
    /// </summary>
    Task<IReadOnlyList<SecurityPricingSourceUse>> ListHierarchySourcesAsync(string sourceIdSuffix, DateTimeOffset asOf, CancellationToken ct = default);
    Task UpsertHierarchyAsync(SecurityPricingHierarchyDto hierarchy, CancellationToken ct = default);
    Task RecordRawPriceAsync(RecordRawPriceRequest request, CancellationToken ct = default);
    Task RetainPriceSelectionAsync(SecurityPriceGoldenCopyDto selection, string? accountId, CancellationToken ct = default);
    Task<SecurityPriceGoldenCopyDto?> GetPriceSelectionAsync(Guid securityId, string? accountId, Guid receiptId, CancellationToken ct = default);
    Task<IReadOnlyList<SecurityRawPriceDto>> GetRawPricesAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null);
    Task RetainClosePriceSnapshotAsync(SecurityClosePriceSnapshotDto snapshot, CancellationToken ct = default);
    Task RetainClosePriceApprovalAsync(string accountId, string bookId, DateOnly valuationDate, SecurityClosePriceApprovalDto approval, CancellationToken ct = default);
    Task<SecurityClosePriceSetDto?> GetClosePriceSetAsync(string accountId, string bookId, DateOnly valuationDate, Guid snapshotId, CancellationToken ct = default);
    Task<IReadOnlyList<SecurityClosePriceSetDto>> GetClosePriceSetsAsync(string accountId, string bookId, DateOnly valuationDate, CancellationToken ct = default);
}
