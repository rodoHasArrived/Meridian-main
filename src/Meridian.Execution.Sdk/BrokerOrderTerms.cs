using System.Globalization;

namespace Meridian.Execution.Sdk;

/// <summary>Outcome of comparing one order term with what a brokerage gateway declares.</summary>
public enum BrokerOrderTermStatus
{
    /// <summary>The gateway declares that it accepts this term.</summary>
    Accepted,

    /// <summary>The gateway declares that it does not accept this term; the order would not be sent.</summary>
    NotAccepted,

    /// <summary>The declaration cannot be applied to this order with what is known.</summary>
    NotAssessed
}

/// <summary>One order term compared with a brokerage gateway's declaration.</summary>
public sealed record BrokerOrderTermFinding(string Code, BrokerOrderTermStatus Status, string Message);

/// <summary>
/// What the caller knows about an order beyond the request itself. Each fact that is not known is
/// left unknown, so the term it governs is reported as not assessed and never refused on a guess.
/// </summary>
/// <param name="QuantityIsUnits">False when the quantity carries dollars or face value, not units.</param>
/// <param name="IsWholeShareInstrument">
/// True when the instrument is known to trade in shares; null when its class is not known. A
/// fractional quantity is only meaningful as "fractional shares" for such an instrument.
/// </param>
/// <param name="IsOptionOrder">Option and multi-leg orders are outside the short-sale and fractional terms.</param>
/// <param name="AvailableUnits">Broker-confirmed units available to sell; null when not reported.</param>
public sealed record BrokerOrderTermFacts(
    bool QuantityIsUnits = true,
    bool? IsWholeShareInstrument = null,
    bool IsOptionOrder = false,
    decimal? AvailableUnits = null);

/// <summary>
/// Compares an order with the terms a brokerage gateway declares it accepts
/// (<see cref="BrokerageCapabilities"/>): order type, time in force, extended-hours session,
/// fractional share quantity and short sale.
/// <para>
/// The declaration is Meridian's adapter stating what it can send. It is not the account's
/// entitlement, which the broker reports separately, and it is not authority to trade.
/// </para>
/// </summary>
public static class BrokerOrderTerms
{
    public const string OrderTypeCode = "BROKER_ORDER_TYPE_NOT_ACCEPTED";
    public const string TimeInForceCode = "BROKER_TIME_IN_FORCE_NOT_ACCEPTED";
    public const string ExtendedHoursCode = "BROKER_EXTENDED_HOURS_NOT_ACCEPTED";
    public const string FractionalQuantityCode = "BROKER_FRACTIONAL_QUANTITY_NOT_ACCEPTED";
    public const string ShortSaleCode = "BROKER_SHORT_SALE_NOT_ACCEPTED";

    /// <summary>
    /// Every term the declaration speaks to for this order, in a fixed order. A term the order
    /// does not use (for example extended hours on a regular-session order) produces no finding.
    /// </summary>
    public static IReadOnlyList<BrokerOrderTermFinding> Assess(
        BrokerageCapabilities capabilities,
        string brokerName,
        OrderRequest request,
        BrokerOrderTermFacts? facts = null)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerName);
        facts ??= new BrokerOrderTermFacts();

        var findings = new List<BrokerOrderTermFinding>(5)
        {
            AssessMembership(
                OrderTypeCode, "order type", request.Type, capabilities.SupportedOrderTypes, brokerName),
            AssessMembership(
                TimeInForceCode, "time in force", request.TimeInForce, capabilities.SupportedTimeInForce, brokerName)
        };

        if (request.SessionIntent == OrderSessionIntent.ExtendedHours)
        {
            findings.Add(capabilities.SupportsExtendedHours
                ? new(ExtendedHoursCode, BrokerOrderTermStatus.Accepted,
                    $"{brokerName} accepts extended-hours orders.")
                : new(ExtendedHoursCode, BrokerOrderTermStatus.NotAccepted,
                    $"{brokerName} does not accept extended-hours orders through this connection."));
        }

        var singleInstrument = !facts.IsOptionOrder && request.Legs is not { Count: > 0 };
        // An instrument known not to trade in shares (FX, face value) is outside this term.
        if (singleInstrument && facts.QuantityIsUnits && !capabilities.SupportsFractionalShares &&
            facts.IsWholeShareInstrument != false && request.Quantity != decimal.Truncate(request.Quantity))
        {
            var quantity = request.Quantity.ToString("G29", CultureInfo.InvariantCulture);
            findings.Add(facts.IsWholeShareInstrument == true
                ? new(FractionalQuantityCode, BrokerOrderTermStatus.NotAccepted,
                    $"{brokerName} does not accept fractional share quantities; the order is for {quantity}.")
                : new(FractionalQuantityCode, BrokerOrderTermStatus.NotAssessed,
                    $"{brokerName} does not accept fractional share quantities, and whether {quantity} of this instrument is a share quantity is not known."));
        }

        if (singleInstrument && request.Side == OrderSide.Sell && !capabilities.SupportsShortSelling)
        {
            if (!facts.QuantityIsUnits || facts.AvailableUnits is not { } available)
            {
                findings.Add(new(ShortSaleCode, BrokerOrderTermStatus.NotAssessed,
                    $"{brokerName} does not accept short sales, and the units available to sell are not known."));
            }
            else if (available < request.Quantity)
            {
                findings.Add(new(ShortSaleCode, BrokerOrderTermStatus.NotAccepted,
                    $"{brokerName} does not accept short sales; the order sells " +
                    $"{request.Quantity.ToString("G29", CultureInfo.InvariantCulture)} against " +
                    $"{available.ToString("G29", CultureInfo.InvariantCulture)} available."));
            }
            else
            {
                findings.Add(new(ShortSaleCode, BrokerOrderTermStatus.Accepted,
                    "The sale is covered by the units the broker reports as available."));
            }
        }

        return findings;
    }

    /// <summary>The first term the gateway declares it does not accept, or null.</summary>
    public static BrokerOrderTermFinding? FirstNotAccepted(IReadOnlyList<BrokerOrderTermFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        foreach (var finding in findings)
        {
            if (finding.Status == BrokerOrderTermStatus.NotAccepted)
                return finding;
        }

        return null;
    }

    // An empty set is a gateway that declared nothing, not one that accepts nothing: refusing
    // every order on it would turn a missing declaration into a trading halt.
    private static BrokerOrderTermFinding AssessMembership<T>(
        string code, string term, T value, IReadOnlySet<T> declared, string brokerName)
        where T : struct, Enum
    {
        if (declared.Count == 0)
        {
            return new(code, BrokerOrderTermStatus.NotAssessed,
                $"{brokerName} declares no accepted {term} values, so {value} could not be checked.");
        }

        if (declared.Contains(value))
            return new(code, BrokerOrderTermStatus.Accepted, $"{brokerName} accepts {term} {value}.");

        var accepted = string.Join(", ", declared.OrderBy(static item => item).Select(static item => item.ToString()));
        return new(code, BrokerOrderTermStatus.NotAccepted,
            $"{brokerName} does not accept {term} {value}. Accepted: {accepted}.");
    }
}
