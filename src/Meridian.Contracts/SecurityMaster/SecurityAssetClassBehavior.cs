namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// What an asset class is and does, answered once per class. Every flag derives from the class's
/// declaration (<see cref="SecurityAssetClassDeclarations"/>, which generates the F# registry), its
/// <see cref="SecurityAssetClassDescriptor"/> or its term schema, so a screen cannot disagree with
/// the catalog. <see cref="InstrumentTypeDescriptorCatalog"/> still answers provider routing
/// (provider security type, capabilities), which is a fact about a market-data instrument type.
/// </summary>
/// <param name="IsDerivative">The class is a listed or OTC derivative.</param>
/// <param name="IsTradeable">Holdings of the class are bought and sold in a market.</param>
/// <param name="RequiresUnderlying">
/// A record of the class must name what it depends on: a required term links an underlying, a
/// reference entity or, for a derivative, an index. An optional reference is not a requirement.
/// </param>
/// <param name="ProducesCashFlows">
/// The class declares cash flows (<see cref="SecurityCashFlowBehavior"/> other than None). False
/// means Meridian schedules or records none for the class; it does not say settlement moves no cash.
/// </param>
/// <param name="PaysContractualCoupon">The class pays a contractual coupon or interest calculated from its terms.</param>
/// <param name="RequiresLotTracking">
/// Positions are held as lots. False for currency amounts and for bilateral contracts, which carry
/// contract records instead.
/// </param>
/// <param name="RequiresContractMultiplier">Lots are sized in contracts or the class declares a multiplier term.</param>
public sealed record SecurityAssetClassBehavior(
    bool IsDerivative,
    bool IsTradeable,
    bool RequiresUnderlying,
    bool ProducesCashFlows,
    bool PaysContractualCoupon,
    bool RequiresLotTracking,
    bool RequiresContractMultiplier)
{
    private static readonly SecurityAssetClassBehavior Unknown = new(false, false, false, false, false, false, false);

    private static readonly IReadOnlyDictionary<string, SecurityAssetClassBehavior> ByAssetClass =
        SecurityAssetClassDeclarations.All.ToDictionary(
            static declaration => declaration.Name,
            static declaration => Derive(declaration),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>The behaviour of a canonical class name or registered alias; an unknown class claims nothing.</summary>
    public static SecurityAssetClassBehavior For(string? assetClass)
        => SecurityAssetClassCatalog.TryGet(assetClass, out var descriptor)
           && ByAssetClass.TryGetValue(descriptor.AssetClass, out var behavior)
            ? behavior
            : Unknown;

    private static SecurityAssetClassBehavior Derive(SecurityAssetClassDeclaration declaration)
    {
        var descriptor = SecurityAssetClassCatalog.GetOrDefault(declaration.Name);
        var requiresUnderlying = SecurityAssetTermsSchema.Fields(declaration.Name).Any(field =>
            field.Required && field.UnderlyingRole switch
            {
                SecurityUnderlyingRole.Underlying or SecurityUnderlyingRole.ReferenceEntity => true,
                SecurityUnderlyingRole.Index => declaration.IsDerivative,
                _ => false
            });

        return new SecurityAssetClassBehavior(
            IsDerivative: declaration.IsDerivative,
            IsTradeable: descriptor.IsTradeable,
            RequiresUnderlying: requiresUnderlying,
            ProducesCashFlows: descriptor.CashFlowBehavior != SecurityCashFlowBehavior.None,
            PaysContractualCoupon: descriptor.CashFlowBehavior.IsCalculatedFromTerms() && !descriptor.PaysNoContractualCoupon,
            RequiresLotTracking: descriptor.LotUnit != SecurityLotUnitKind.CurrencyAmount && !descriptor.TradesAsBilateralContract,
            RequiresContractMultiplier: descriptor.LotUnit == SecurityLotUnitKind.Contracts || descriptor.LotMultiplierTermKey is not null);
    }
}
