using System.Collections.Generic;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// No-op implementations for the Security Master reference-data governance services, registered
/// when <c>MERIDIAN_SECURITY_MASTER_CONNECTION_STRING</c> is not configured.
/// </summary>

public sealed class NullSecurityMasterPricingService : ISecurityMasterPricingService
{
    private static readonly IReadOnlyList<SecurityComparisonPriceDto> _empty =
        Array.Empty<SecurityComparisonPriceDto>();

    public Task<SecurityPricingHierarchyDto?> GetPricingHierarchyAsync(
        Guid securityId, string? accountId, CancellationToken ct = default)
        => Task.FromResult<SecurityPricingHierarchyDto?>(null);

    public Task UpsertPricingHierarchyAsync(
        SecurityPricingHierarchyDto hierarchy, CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable pricing hierarchy.");

    public Task RecordRawPriceAsync(RecordRawPriceRequest request, CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable raw price recording.");

    public Task<SecurityPriceGoldenCopyDto?> GetGoldenCopyPriceAsync(
        Guid securityId, string? accountId, CancellationToken ct = default)
        => Task.FromResult<SecurityPriceGoldenCopyDto?>(null);

    public Task<SecurityPriceGoldenCopyDto?> GetGoldenCopyPriceAsOfAsync(
        Guid securityId, string? accountId, DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null)
        => Task.FromResult<SecurityPriceGoldenCopyDto?>(null);

    public Task<SecurityPriceGoldenCopyDto?> GetGoldenCopySelectionAsync(
        Guid securityId, string? accountId, Guid receiptId, CancellationToken ct = default)
        => Task.FromResult<SecurityPriceGoldenCopyDto?>(null);

    public Task<IReadOnlyList<SecurityPriceGoldenCopyDto>> GetObservationSelectionsAsync(Guid securityId, string? accountId,
        DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null)
        => Task.FromResult<IReadOnlyList<SecurityPriceGoldenCopyDto>>([]);

    public Task<IReadOnlyList<SecurityComparisonPriceDto>> GetComparisonPricesAsync(
        Guid securityId, CancellationToken ct = default)
        => Task.FromResult(_empty);

    public Task<SecurityClosePriceSetDto> CreateClosePriceSetAsync(CreateSecurityClosePriceSetRequest request, CancellationToken ct = default)
        => throw new InvalidOperationException("Security Master is not configured; durable close-price snapshots are unavailable.");

    public Task<SecurityClosePriceSetDto> ApproveClosePriceSetAsync(ApproveSecurityClosePriceSetRequest request, CancellationToken ct = default)
        => throw new InvalidOperationException("Security Master is not configured; durable close-price approval is unavailable.");

    public Task<SecurityClosePriceSetDto?> GetClosePriceSetAsync(string accountId, string bookId, DateOnly valuationDate, Guid snapshotId, CancellationToken ct = default)
        => Task.FromResult<SecurityClosePriceSetDto?>(null);

    public Task<IReadOnlyList<SecurityClosePriceSetDto>> GetClosePriceSetsAsync(string accountId, string bookId, DateOnly valuationDate, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityClosePriceSetDto>>(Array.Empty<SecurityClosePriceSetDto>());
}

/// <summary>
/// Supplies unavailable cash-flow results and refuses unsupported cash-flow mutations.
/// </summary>
public sealed class NullSecurityMasterCashFlowService : ISecurityMasterCashFlowService
{
    public Task<SecurityCashFlowSourceDto?> GetCashFlowSourceAsync(
        Guid securityId, CancellationToken ct = default)
        => Task.FromResult<SecurityCashFlowSourceDto?>(null);

    public Task<bool> UpsertCashFlowSourceAsync(
        UpsertCashFlowSourceRequest request, CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable cash flow source management.");

    public Task<StructuredCashFlowProjectionDto?> GetProjectionAsync(
        Guid securityId, StructuredCashFlowScenario scenario, CancellationToken ct = default)
        => Task.FromResult<StructuredCashFlowProjectionDto?>(null);

    public Task<StructuredCashFlowProjectionDto?> GetProjectionAsOfAsync(
        Guid securityId, StructuredCashFlowScenario scenario, DateTimeOffset asOf, CancellationToken ct = default)
        => Task.FromResult<StructuredCashFlowProjectionDto?>(null);


}

/// <summary>
/// Supplies empty entitlement reads and refuses entitlement mutations when storage is unavailable.
/// </summary>
public sealed class NullDataVendorEntitlementService : IDataVendorEntitlementService
{
    private static readonly IReadOnlyList<DataVendorEntitlementDto> _empty =
        Array.Empty<DataVendorEntitlementDto>();

    public Task<IReadOnlyList<DataVendorEntitlementDto>> GetAllAsync(CancellationToken ct = default)
        => Task.FromResult(_empty);

    public Task<IReadOnlyList<DataVendorEntitlementDto>> GetExpiringAsync(
        int withinDays, CancellationToken ct = default)
        => Task.FromResult(_empty);

    public Task<DataVendorEntitlementDto> UpsertAsync(
        UpsertDataVendorEntitlementRequest request, CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable data vendor entitlement management.");

    public Task DeactivateAsync(Guid entitlementId, string actor, CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable data vendor entitlement management.");
}

/// <summary>
/// Returns no retained quality report and rejects quality checks when Security Master is unavailable.
/// </summary>
public sealed class NullSecurityMasterDataQualityService : ISecurityMasterDataQualityService
{
    public Task<SecurityMasterQualityReportDto> RunQualityChecksAsync(CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable data quality checks.");

    public Task<SecurityMasterQualityReportDto?> GetLatestReportAsync(CancellationToken ct = default)
        => Task.FromResult<SecurityMasterQualityReportDto?>(null);
}

/// <summary>
/// Rejects structured-credit reclassification reports when Security Master is unavailable.
/// </summary>
public sealed class NullSecurityMasterStructuredCreditReclassificationService : ISecurityMasterStructuredCreditReclassificationService
{
    public Task<StructuredCreditReclassificationReportDto> BuildReportAsync(CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable the structured-credit reclassification report.");
}

/// <summary>
/// Rejects classification drift reports when Security Master is unavailable.
/// </summary>
public sealed class NullSecurityMasterClassificationDriftReportService : ISecurityMasterClassificationDriftReportService
{
    public Task<SecurityClassificationDriftReportDto> BuildReportAsync(CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable the classification drift report.");
}

/// <summary>
/// Rejects CustomAsset profile promotion reports when Security Master is unavailable.
/// </summary>
public sealed class NullSecurityMasterProfilePromotionService : ISecurityMasterProfilePromotionService
{
    public Task<SecurityMasterProfilePromotionReportDto> BuildReportAsync(string profileId, CancellationToken ct = default)
        => throw new InvalidOperationException(
            "Security Master is not configured. Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to enable the CustomAsset profile promotion report.");
}
