using Meridian.Contracts.CashFlows;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>
/// The two payments a deliverable FX forward fixes at trade: the base-currency notional, and that
/// notional times the forward rate in the quote currency, both on the value date. Each row carries
/// its own currency; the two are never netted, discounted or converted, and nothing here can post.
/// </summary>
internal static class FxForwardSettlementPreview
{
    public const string Direction = "Directions are for the party that buys the base currency; the other party's are reversed.";
    public const string Undiscounted = "Amounts are the undiscounted contractual payments. They are in two currencies and must not be added together.";

    public static bool Applies(SecurityDetailDto security)
        => string.Equals(SecurityAssetClassCatalog.Canonicalize(security.AssetClass), SecurityAssetClassNames.FxForward, StringComparison.Ordinal);

    /// <summary>The two rows, or the blocker that explains why the retained terms do not give them.</summary>
    public static (IReadOnlyList<ContractualCashFlowEvent> Events, CashFlowCalculationBlocker? Blocker) Project(
        SecurityDetailDto security, ContractualCashFlowRequest request)
    {
        static (IReadOnlyList<ContractualCashFlowEvent>, CashFlowCalculationBlocker?) Refuse(string code, string message)
            => ([], new CashFlowCalculationBlocker(code, message));

        if (request.Exercises is { Count: > 0 } || request.Prepayments is { Count: > 0 } || request.CurvePins is { Count: > 0 })
            return Refuse("ForwardScenarioUnsupported", "An FX forward has no exercise, prepayment or curve input; both payments are fixed by its terms.");

        SecurityTermsEnvelope.EnsureReadableAsAssetSpecificTerms(security.AssetClass, security.AssetSpecificTerms);
        var terms = security.AssetSpecificTerms;
        var baseCurrency = SecurityTermReader.ReadString(terms, "baseCurrency")?.Trim().ToUpperInvariant();
        var quoteCurrency = SecurityTermReader.ReadString(terms, "quoteCurrency")?.Trim().ToUpperInvariant();
        var valueDate = SecurityTermReader.ReadDate(terms, "valueDate", "settlementDate", "maturityDate");
        if (!Iso4217Currencies.IsRecognized(baseCurrency) || !Iso4217Currencies.IsRecognized(quoteCurrency)
            || baseCurrency == quoteCurrency || valueDate is null)
            return Refuse("ContractInputsUnavailable", "The forward needs two different recognized currencies and a value date.");
        if (SecurityTermReader.ReadDecimal(terms, "notional", "notionalAmount") is not { } notional || notional <= 0m)
            return Refuse("ContractInputsUnavailable", "The forward has no positive retained notional; a position quantity is not substituted.");
        if (SecurityTermReader.ReadDecimal(terms, "forwardRate", "rate") is not { } forwardRate || forwardRate <= 0m)
            return Refuse("ContractInputsUnavailable", "The forward has no positive retained forward rate; a spot or market rate is not substituted.");
        if (SecurityTermReader.ReadString(terms, "settlementType") is { } settlement
            && (!SecurityTermConventions.TryParseSettlementMethod(settlement, out var method) || method != SecuritySettlementMethod.Physical))
            return Refuse("ForwardSettlementUnsupported", $"Settlement '{settlement}' does not state an exchange of both currencies; only physical delivery is projected.");
        if (valueDate < request.ValuationDate)
            return Refuse("ForwardAlreadySettled", $"The value date {valueDate:yyyy-MM-dd} is before the valuation date; no payment remains.");
        if (request.Horizon is { } horizon && valueDate > horizon)
            return ([], null);

        decimal quoteAmount;
        try
        { quoteAmount = LedgerCurrencyRounding.RoundCurrency(checked(notional * forwardRate), quoteCurrency!); }
        catch (OverflowException) { return Refuse("AmountOverflow", "Notional times forward rate exceeds the supported decimal range."); }

        return ([
            Payment(CashFlowLegDirection.Receive, baseCurrency!, LedgerCurrencyRounding.RoundCurrency(notional, baseCurrency!)),
            Payment(CashFlowLegDirection.Pay, quoteCurrency!, quoteAmount)
        ], null);

        ContractualCashFlowEvent Payment(CashFlowLegDirection direction, string currency, decimal amount)
        {
            var stream = $"{(direction == CashFlowLegDirection.Receive ? "receive" : "pay")}-{currency}";
            return new ContractualCashFlowEvent(
                $"{stream}:{valueDate:yyyy-MM-dd}", stream, null, valueDate!.Value, null, null,
                OpeningBalance: amount, CashInterest: 0m, CapitalizedInterest: 0m, ScheduledPrincipal: amount,
                ForecastPrepayment: 0m, RedeemedPrincipal: 0m, RedemptionPremium: 0m, PrepaymentPenalty: 0m,
                ClosingBalance: 0m, direction)
            { Currency = currency };
        }
    }
}
