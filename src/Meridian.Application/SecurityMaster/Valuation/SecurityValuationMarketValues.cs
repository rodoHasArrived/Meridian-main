using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Calculations;

namespace Meridian.Application.SecurityMaster.Valuation;

/// <summary>
/// Turns a per-unit price and a quantity in the class's lot unit into a market value with the F#
/// market-value functions, so no valuation model re-implements them: a percent-of-par price on
/// face value (par x factor x price / 100) and a currency price on units (units x price).
/// </summary>
internal static class SecurityValuationMarketValues
{
    /// <summary>
    /// Outstanding face relative to original principal on <paramref name="asOfDate"/>, including
    /// completed contractual payments not already reflected in the applicable factor evidence.
    /// Uses the same opening balance as the calculated cash-flow projection.
    /// </summary>
    public static decimal OutstandingFactorAsOf(SecurityDetailDto security, DateOnly asOfDate)
    {
        ArgumentNullException.ThrowIfNull(security);
        var terms = StructuredCashFlowTermsResolver.Resolve(security);
        var principalBasis = terms.PrincipalFace is > 0m ? terms.PrincipalFace.Value : 100m;
        return SecurityPrincipalBalance.OpeningOutstanding(security, terms, asOfDate, roundToCashPrecision: false) / principalBasis;
    }

    public const string MarginedContractCode = "MarginedContractNotValued";
    public const string ContractMultiplierCode = "ContractMultiplierUnavailable";
    public const string ContractQuoteUnitCode = "ContractQuoteUnitUnsupported";

    /// <summary>
    /// The quantity a currency-per-unit quote applies to. Only a class that declares a contract
    /// multiplier (<see cref="SecurityAssetClassDescriptor.LotMultiplierTermKey"/>) or is held in
    /// contracts is changed: its quantity is scaled through <see cref="LotQuantity"/>, and a
    /// missing multiplier is refused. A contract settled by daily variation margin is refused
    /// whatever its multiplier, because its notional is not its market value.
    /// </summary>
    public static bool TryScaleToEconomicUnits(
        SecurityDetailDto security,
        decimal? quantity,
        SecurityPriceUnit unit,
        ICollection<string> diagnostics,
        out decimal? economicUnits,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out SecurityValuationBlockerDto? blocker)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(diagnostics);
        economicUnits = quantity;
        blocker = null;
        if (quantity is not { } held
            || unit == SecurityPriceUnit.Unspecified
            || !SecurityAssetClassCatalog.TryGet(security.AssetClass, out var descriptor)
            || (descriptor.LotMultiplierTermKey is null && descriptor.LotUnit != SecurityLotUnitKind.Contracts))
        {
            return true;
        }

        if (descriptor.SettlesDailyVariationMargin)
        {
            blocker = new(MarginedContractCode,
                $"{descriptor.AssetClass} gains and losses are paid daily as variation margin, so price times quantity is notional, not market value. No quoted market value is shown.");
            return false;
        }

        if (unit != SecurityPriceUnit.CurrencyPerUnit)
        {
            blocker = new(ContractQuoteUnitCode,
                $"{descriptor.AssetClass} contracts are valued from a currency-per-unit quote; the retained price is quoted {unit}.");
            return false;
        }

        if (!LotQuantity.TryFor(security.AssetClass, held, security.AssetSpecificTerms, out var lot, out var error))
        {
            blocker = new(ContractMultiplierCode, error);
            return false;
        }

        economicUnits = lot.EconomicUnits;
        diagnostics.Add(FormattableString.Invariant(
            $"ContractMultiplierApplied: {held} x {lot.Multiplier} ({descriptor.LotMultiplierTermKey}) = {lot.EconomicUnits} units."));
        return true;
    }

    /// <summary>
    /// The market value of <paramref name="quantity"/> at <paramref name="price"/>. A percent-of-par
    /// price is per 100 of current face, so the face-value quantity is scaled by
    /// <paramref name="factor"/> when the model knows the factor its price was quoted on, and
    /// otherwise by <see cref="OutstandingFactorAsOf"/> on <paramref name="asOfDate"/>; the factor is applied once.
    /// </summary>
    public static decimal? Compute(
        SecurityDetailDto security,
        decimal? quantity,
        decimal? price,
        SecurityPriceUnit unit,
        DateOnly asOfDate,
        ICollection<string> diagnostics,
        decimal? factor = null)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(diagnostics);
        if (quantity is not { } units || price is not { } perUnit)
        {
            return null;
        }

        switch (unit)
        {
            case SecurityPriceUnit.PercentOfPar:
                return SecurityCalculations.bondMarketValue(units, factor ?? OutstandingFactorAsOf(security, asOfDate), perUnit);
            case SecurityPriceUnit.CurrencyPerUnit:
                return SecurityCalculations.equityMarketValue(units, perUnit);
            default:
                diagnostics.Add("MarketValueUnavailable: the price carries no quote unit, so quantity cannot be valued.");
                return null;
        }
    }
}
