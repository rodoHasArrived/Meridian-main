using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Execution.OrderManagement;

internal sealed partial class OrderAdmissionPolicy
{
    internal const string PermissionUnknown = "ACCOUNT_PERMISSION_UNKNOWN";

    internal AccountPermissionOverrideScope? GetPermissionScope(PreparedOrderAdmission prepared) =>
        OrderAuthorityResolver.Root(prepared.Authority).AccountGrant is { } grant &&
        grant.FundAccountId == prepared.SafeRequest.FundAccountId
            ? _accountPermissions?.GetOverrideScope(grant.FundAccountId, _gateway) : null;

    internal (OrderAdmissionRefusal? Refusal, string? Warning) CheckAccountPermissions(
        PreparedOrderAdmission prepared, bool observationOnly)
    {
        var request = prepared.SafeRequest;
        var account = OrderAuthorityResolver.Root(prepared.Authority).AccountGrant?.FundAccountId;
        if (observationOnly)
            account ??= request.FundAccountId;
        return CheckAccountPermissions(request, account);
    }

    internal (OrderAdmissionRefusal? Refusal, string? Warning) CheckAccountPermissions(
        OrderRequest request, Guid? account, string? excludingOrderId = null)
    {
        if (_executionMode == ExecutionMode.Simulation)
            return default;
        var snapshot = account is { } id && id == request.FundAccountId
            ? _accountPermissions?.GetPermissions(id, request.Symbol, excludingOrderId) : null;
        var asOf = snapshot?.AsOf.ToString("O") ?? "unknown";
        var live = _executionMode == ExecutionMode.Live && _gateway is not IBrokerageConnectionState { IsVerifiedPaperSession: true };

        (OrderAdmissionRefusal?, string?) Issue(string field, bool missing = false)
        {
            var label = missing ? "Account permission unknown" : "Account not entitled";
            var reason = $"{label}: {field} (as of {asOf})";
            return missing && !live ? (null, reason) :
                (new(reason, "account permissions", missing ? PermissionUnknown : "ACCOUNT_NOT_ENTITLED"), null);
        }

        if (snapshot is null)
            return Issue("account snapshot not reported", missing: true);
        if (snapshot.TradingBlocked == true)
            return Issue("TradingBlocked is true");
        var option = IsOption(request);
        if (option && snapshot.OptionsApprovedLevel <= 0)
            return Issue($"OptionsApprovedLevel {snapshot.OptionsApprovedLevel}");
        // A dollar-sized sell has no confirmed unit quantity. Only confirmed available
        // units can establish that a sell is covered when shorting permission is absent.
        var quantityKnown = snapshot.AvailableUnits.HasValue &&
            BrokerNotionalMetadata.TryRead(request.Metadata, request.Quantity) is null;
        var needsShorting = request.Side == OrderSide.Sell && request.Legs is not { Count: > 0 } &&
            (!quantityKnown || snapshot.AvailableUnits < request.Quantity);
        if (needsShorting && snapshot.ShortingEnabled == false && quantityKnown)
            return Issue("ShortingEnabled is false");
        if (needsShorting && snapshot.ShortingEnabled == false && live)
            return Issue("ShortingEnabled is false and covered quantity is unknown");
        if (!snapshot.IsFresh)
            return Issue("account snapshot is stale", missing: true);
        if (snapshot.TradingBlocked is null)
            return Issue("TradingBlocked not reported", missing: true);
        if (option && snapshot.OptionsApprovedLevel is null)
            return Issue("OptionsApprovedLevel not reported", missing: true);
        if (needsShorting && snapshot.ShortingEnabled is null)
            return Issue("ShortingEnabled not reported", missing: true);
        if (needsShorting && snapshot.ShortingEnabled == false)
            return Issue("ShortingEnabled is false and covered quantity is unknown", missing: true);
        return default;
    }

    private static bool IsOption(OrderRequest request) =>
        request.OptionContract is not null || request.PositionIntent.HasValue || request.Legs is { Count: > 0 } ||
        SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, request.Symbol, out _) ||
        request.Metadata?.Any(pair => pair.Key.ToLowerInvariant() switch
        {
            "asset_class" or "assetclass" or "alpaca:asset_class" =>
                ProviderAssetClassCodeCatalog.NormalizeInput(ProviderAssetClassCodeProviders.Alpaca, pair.Value ?? "") ==
                    AlpacaAssetClassCodes.UsOption,
            "sec_type" or "security_type" => ProviderAssetClassCodeCatalog.IsCodeIgnoreCase(
                pair.Value?.Trim(), SecurityAssetClassNames.Option, ProviderAssetClassCodeProviders.InteractiveBrokers),
            "option_instrument_url" => !string.IsNullOrWhiteSpace(pair.Value),
            "order_class" or "orderclass" or "alpaca:order_class" =>
                string.Equals(pair.Value?.Trim(), "mleg", StringComparison.OrdinalIgnoreCase),
            _ => false
        }) == true;
}
