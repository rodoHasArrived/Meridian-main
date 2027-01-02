using System.Collections.Generic;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Manages pricing hierarchies, raw price observations, and selected Security Master prices.
/// </summary>
public interface ISecurityMasterPricingService
{
    Task<SecurityPricingHierarchyDto?> GetPricingHierarchyAsync(Guid securityId, string? accountId, CancellationToken ct = default);
    Task UpsertPricingHierarchyAsync(SecurityPricingHierarchyDto hierarchy, CancellationToken ct = default);
    Task RecordRawPriceAsync(RecordRawPriceRequest request, CancellationToken ct = default);
    Task<SecurityPriceGoldenCopyDto?> GetGoldenCopyPriceAsync(Guid securityId, string? accountId, CancellationToken ct = default);
    Task<SecurityPriceGoldenCopyDto?> GetGoldenCopyPriceAsOfAsync(Guid securityId, string? accountId, DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null);
    /// <summary>
    /// Evaluates current evidence without retaining or authorizing a selection. A provider without a
    /// read-only evaluation returns no preview. A receipt must be requested separately.
    /// </summary>
    Task<SecurityPriceGoldenCopyDto?> PreviewGoldenCopyPriceAsync(Guid securityId, string? accountId,
        DateTimeOffset asOf, CancellationToken ct = default) => Task.FromResult<SecurityPriceGoldenCopyDto?>(null);

    /// <summary>
    /// Evaluates a price for already selected historical terms with a separate information cutoff.
    /// Implementations must not retain a receipt or fall back to current terms or prices.
    /// </summary>
    Task<SecurityPriceGoldenCopyDto?> PreviewGoldenCopyPriceAsync(SecurityDetailDto security, string? accountId,
        DateTimeOffset asOf, DateTimeOffset knownAt, CancellationToken ct = default)
        => throw new NotSupportedException("This pricing service cannot preview prices at separate cutoffs.");

    /// <summary>Replays an exact retained selection; absent or differently scoped receipts return null.</summary>
    Task<SecurityPriceGoldenCopyDto?> GetGoldenCopySelectionAsync(Guid securityId, string? accountId, Guid receiptId, CancellationToken ct = default);
    /// <summary>Retains one exact choice receipt per eligible source observation for an operator picker.</summary>
    Task<IReadOnlyList<SecurityPriceGoldenCopyDto>> GetObservationSelectionsAsync(Guid securityId, string? accountId,
        DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null);
    Task<IReadOnlyList<SecurityComparisonPriceDto>> GetComparisonPricesAsync(Guid securityId, CancellationToken ct = default);
    Task<SecurityClosePriceSetDto> CreateClosePriceSetAsync(CreateSecurityClosePriceSetRequest request, CancellationToken ct = default);
    Task<SecurityClosePriceSetDto> ApproveClosePriceSetAsync(ApproveSecurityClosePriceSetRequest request, CancellationToken ct = default);
    /// <summary>Returns only the retained version in the exact account/book/date scope.</summary>
    Task<SecurityClosePriceSetDto?> GetClosePriceSetAsync(string accountId, string bookId, DateOnly valuationDate, Guid snapshotId, CancellationToken ct = default);
    /// <summary>Returns every retained version and approval in exact account/book/date scope, ordered by ascending version.</summary>
    Task<IReadOnlyList<SecurityClosePriceSetDto>> GetClosePriceSetsAsync(string accountId, string bookId, DateOnly valuationDate, CancellationToken ct = default);
}
