using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

public sealed partial class WorkstationSecurityMasterApiClient
{
    public Task<ApiResponse<AssetOperationsDetailDto>> GetAssetOperationsAsync(Guid securityId, CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<AssetOperationsDetailDto>(SecurityIdRoute(UiApiRoutes.WorkstationAssetOperations, securityId), ct);

    public Task<ApiResponse<AssetPositionMarketValuationDto>> GetAssetMarketValuationAsync(AssetPositionMarketValuationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = ValuationScopeQuery(request);
        query.Add("valuationDate=" + Day(request.ValuationDate));
        query.Add("economicStateId=" + request.EconomicStateId.ToString("D"));
        query.Add("economicStateVersion=" + request.EconomicStateVersion.ToString(CultureInfo.InvariantCulture));
        if (request.SettlementDate is { } settlement)
            query.Add("settlementDate=" + Day(settlement));
        if (request.SelectionReceiptId is { } receipt)
            query.Add("selectionReceiptId=" + receipt.ToString("D"));
        if (request.KnownAt is { } knownAt)
            query.Add("knownAt=" + Uri.EscapeDataString(knownAt.ToString("O", CultureInfo.InvariantCulture)));
        return _apiClient.GetWithResponseAsync<AssetPositionMarketValuationDto>(
            SecurityIdRoute(UiApiRoutes.WorkstationAssetMarketValuation, request.SecurityId) + "?" + string.Join("&", query), ct);
    }

    public Task<ApiResponse<RetainedAssetPositionValuationDto>> RetainAssetMarketValuationAsync(RetainAssetPositionValuationRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<RetainedAssetPositionValuationDto>(
            SecurityIdRoute(UiApiRoutes.WorkstationAssetMarketValuation, request.Valuation.SecurityId) + "/retained", request, ct);

    public Task<ApiResponse<IReadOnlyList<RetainedAssetPositionValuationDto>>> ListRetainedAssetMarketValuationsAsync(AssetPositionMarketValuationRequest scope, CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<IReadOnlyList<RetainedAssetPositionValuationDto>>(RetainedValuationRoute(scope), ct);

    public Task<ApiResponse<RetainedAssetPositionValuationDto>> GetRetainedAssetMarketValuationAsync(AssetPositionMarketValuationRequest scope, string calculationId, CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<RetainedAssetPositionValuationDto>(RetainedValuationRoute(scope, calculationId), ct);

    private static string RetainedValuationRoute(AssetPositionMarketValuationRequest scope, string? calculationId = null)
        => SecurityIdRoute(UiApiRoutes.WorkstationAssetMarketValuation, scope.SecurityId) + "/retained"
            + (calculationId is null ? string.Empty : "/" + Uri.EscapeDataString(calculationId))
            + "?" + string.Join("&", ValuationScopeQuery(scope));

    private static List<string> ValuationScopeQuery(AssetPositionMarketValuationRequest scope) =>
    [
        "positionId=" + scope.PositionId.ToString("D"),
        "ledgerBookId=" + scope.LedgerBookId.ToString("D"),
        "accountId=" + Uri.EscapeDataString(scope.AccountId)
    ];

    private static string Day(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
