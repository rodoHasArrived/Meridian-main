using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Ledger;

/// <summary>Whether a valuation line adds to or deducts from net assets.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FundValuationLineKind>))]
public enum FundValuationLineKind
{
    Asset = 0,
    Liability = 1,
}

/// <summary>
/// One component of the valuation a dealing is priced on. A <see langword="null"/>
/// <see cref="Amount"/> means the value is unavailable, which is not the same as zero.
/// </summary>
public sealed record FundValuationLine(string LineId, FundValuationLineKind Kind, decimal? Amount, string Source);

/// <summary>The class's units held by one investor before the dealing.</summary>
public sealed record FundUnitHolding(string InvestorId, decimal Units);

/// <summary>Whether subscription cash has been observed in the fund's account.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FundSubscriptionCashStatus>))]
public enum FundSubscriptionCashStatus
{
    /// <summary>Requested or expected, but no receipt has been confirmed.</summary>
    NotConfirmed = 0,

    /// <summary>Receipt confirmed against the fund's account.</summary>
    Confirmed = 1,
}

[JsonConverter(typeof(JsonStringEnumConverter<FundDealingOrderKind>))]
public enum FundDealingOrderKind
{
    /// <summary>Cash in; units issued at the struck NAV per unit.</summary>
    Subscription = 0,

    /// <summary>Units out; proceeds owed at the struck NAV per unit.</summary>
    Redemption = 1,
}

/// <summary>
/// One subscription (cash amount) or redemption (unit quantity) to deal at a single strike.
/// </summary>
public sealed record FundDealingOrder(
    string OrderId,
    string InvestorId,
    FundDealingOrderKind Kind,
    decimal? CashAmount,
    decimal? Units,
    FundSubscriptionCashStatus CashStatus = FundSubscriptionCashStatus.NotConfirmed);

/// <summary>
/// Everything one dealing strike for one class is priced on: the valuation, the unit register
/// before dealing, the orders and the order identifiers already dealt at earlier strikes.
/// </summary>
public sealed record FundDealingStrikeRequest(
    string FundId,
    string ShareClassId,
    string Currency,
    DateOnly DealingDate,
    DateOnly ValuationDate,
    decimal InceptionNavPerUnit,
    IReadOnlyList<FundValuationLine> Valuation,
    IReadOnlyList<FundUnitHolding> Holdings,
    IReadOnlyList<FundDealingOrder> Orders,
    IReadOnlyList<string>? PreviouslyDealtOrderIds = null);

[JsonConverter(typeof(JsonStringEnumConverter<FundDealingStrikeStatus>))]
public enum FundDealingStrikeStatus
{
    /// <summary>The valuation was complete and every eligible order was dealt.</summary>
    Struck = 0,

    /// <summary>The valuation could not price a dealing; no order was dealt.</summary>
    Blocked = 1,
}

[JsonConverter(typeof(JsonStringEnumConverter<FundDealingOrderOutcome>))]
public enum FundDealingOrderOutcome
{
    /// <summary>Dealt: units issued or cancelled at the struck price.</summary>
    Dealt = 0,

    /// <summary>Subscription held back because its cash receipt is not confirmed; it stays pending.</summary>
    PendingCash = 1,

    /// <summary>Refused: already dealt, a duplicate in this batch, or otherwise invalid.</summary>
    Rejected = 2,

    /// <summary>Not dealt because the strike itself was blocked.</summary>
    NotPriced = 3,
}

/// <summary>What happened to one order at the strike.</summary>
/// <param name="UnitsIssued">Units issued to a subscriber; zero otherwise.</param>
/// <param name="UnitsCancelled">Units cancelled for a redeemer; zero otherwise.</param>
/// <param name="CashAmount">Subscription cash taken in, or redemption proceeds owed.</param>
public sealed record FundDealingOrderResult(
    string OrderId,
    string InvestorId,
    FundDealingOrderKind Kind,
    FundDealingOrderOutcome Outcome,
    decimal UnitsIssued,
    decimal UnitsCancelled,
    decimal CashAmount,
    string Reason);

/// <summary>One investor's position after the dealing.</summary>
public sealed record FundDealingInvestorPosition(
    string InvestorId,
    decimal UnitsBefore,
    decimal UnitsAfter,
    decimal OwnershipBefore,
    decimal OwnershipAfter,
    decimal ValueAfter);

public sealed record FundDealingDiagnostic(string Code, string Message);

/// <summary>
/// The priced result of one dealing. When <see cref="Status"/> is
/// <see cref="FundDealingStrikeStatus.Blocked"/> the NAV figures that could not be established are
/// <see langword="null"/>, never zero, and every order is <see cref="FundDealingOrderOutcome.NotPriced"/>.
/// </summary>
/// <param name="NetAssetsBefore">Valued assets less liabilities before dealing.</param>
/// <param name="NavPerUnit">Price every order in this strike was dealt at.</param>
/// <param name="RedemptionsPayable">Proceeds owed to redeemers; a liability, not paid cash.</param>
/// <param name="RoundingResidual">
/// Value this dealing's unit and cash rounding left with the class:
/// <c>(SubscriptionsReceived − UnitsIssued × NavPerUnit) − (RedemptionsPayable − UnitsCancelled × NavPerUnit)</c>.
/// It accrues to the holders after dealing and is reported, not absorbed.
/// </param>
/// <param name="InputDigest">SHA-256 of the canonical inputs, so a retained strike can be checked against what priced it.</param>
public sealed record FundDealingStrikeResult(
    string FundId,
    string ShareClassId,
    string Currency,
    DateOnly DealingDate,
    DateOnly ValuationDate,
    string Method,
    FundDealingStrikeStatus Status,
    decimal? GrossAssets,
    decimal? Liabilities,
    decimal? NetAssetsBefore,
    decimal UnitsBefore,
    decimal? NavPerUnit,
    decimal? SubscriptionsReceived,
    decimal? RedemptionsPayable,
    decimal UnitsIssued,
    decimal UnitsCancelled,
    decimal UnitsAfter,
    decimal? NetAssetsAfter,
    decimal? NavPerUnitAfter,
    decimal? RoundingResidual,
    IReadOnlyList<string> MissingValuationLineIds,
    IReadOnlyList<FundDealingOrderResult> Orders,
    IReadOnlyList<FundDealingInvestorPosition> Positions,
    IReadOnlyList<FundDealingDiagnostic> Diagnostics,
    string InputDigest);

/// <summary>
/// Prices one single-class dealing: subscriptions issue units and redemptions cancel units at the
/// NAV per unit struck before any order in the batch is applied.
/// </summary>
/// <remarks>
/// <para>Method <c>single-class-forward-pricing-v1</c>. Every order in the strike deals at
/// pre-dealing NAV ÷ units outstanding (or the inception price when no units exist), so
/// subscriptions and redemptions move net assets and units together and do not change the value of
/// a unit: contributed capital never shows up as performance, and redemptions never as a loss.</para>
/// <para>The strike fails closed. Any valuation line without an amount blocks the whole strike, as
/// does a non-positive NAV against outstanding units or net assets that no unit owns; nothing is
/// priced on a partial valuation.
/// Subscriptions deal only on confirmed cash, redemptions cannot exceed the investor's units, and an
/// order identifier already dealt, or repeated in the batch, is rejected so a replay cannot issue
/// units twice.</para>
/// <para>Out of scope by design: fees, equalisation, swing pricing, gates, notice periods and
/// multiple classes. The result is a preview; it posts no journal and changes no register.</para>
/// </remarks>
public static class FundDealingStrikeCalculator
{
    public const string Method = "single-class-forward-pricing-v1";

    public static FundDealingStrikeResult Strike(FundDealingStrikeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FundId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ShareClassId);
        var currency = InvestorCommitment.NormalizeCurrency(request.Currency, nameof(request.Currency));
        if (request.InceptionNavPerUnit <= 0m)
            throw new ArgumentException("The class needs a positive inception NAV per unit.", nameof(request));
        if (request.ValuationDate > request.DealingDate)
            throw new ArgumentException("A dealing cannot be priced on a valuation dated after the dealing date.", nameof(request));
        var valuation = request.Valuation ?? throw new ArgumentException("A dealing needs a valuation.", nameof(request));
        if (valuation.Count == 0)
            throw new ArgumentException("A dealing needs at least one valuation line; an empty valuation is not a zero NAV.", nameof(request));
        var holdings = NormalizeHoldings(request.Holdings);
        var orders = request.Orders ?? [];
        if (orders.Any(static order => order is null))
            throw new ArgumentException("An order in the batch is empty.", nameof(request));

        var diagnostics = new List<FundDealingDiagnostic>();
        var lineIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in valuation)
        {
            if (line is null || string.IsNullOrWhiteSpace(line.LineId))
                throw new ArgumentException("Every valuation line needs an identifier.", nameof(request));
            if (!lineIds.Add(line.LineId.Trim()))
                throw new ArgumentException($"Valuation line '{line.LineId.Trim()}' appears more than once.", nameof(request));
            if (line.Amount is < 0m)
                throw new ArgumentException($"Valuation line '{line.LineId.Trim()}' is negative; record a liability as a liability line.", nameof(request));
        }

        var digest = ComputeDigest(request, currency, holdings, orders);
        var missing = valuation.Where(static line => line.Amount is null)
            .Select(static line => line.LineId.Trim()).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
        var unitsBefore = holdings.Sum(static holding => holding.Units);

        decimal? gross = null, liabilities = null, netBefore = null;
        if (missing.Length > 0)
        {
            diagnostics.Add(new("fund.dealing.valuation-incomplete",
                $"{missing.Length} valuation line(s) have no amount ({string.Join(", ", missing)}). A missing value is not zero, so no NAV was struck and no order was dealt."));
        }
        else
        {
            gross = valuation.Where(static line => line.Kind == FundValuationLineKind.Asset).Sum(static line => line.Amount!.Value);
            liabilities = valuation.Where(static line => line.Kind == FundValuationLineKind.Liability).Sum(static line => line.Amount!.Value);
            netBefore = gross - liabilities;
            if (unitsBefore > 0m && netBefore <= 0m)
                diagnostics.Add(new("fund.dealing.non-positive-nav",
                    $"Net assets of {netBefore} against {unitsBefore} units outstanding cannot price a dealing."));
            if (unitsBefore == 0m && netBefore != 0m)
                diagnostics.Add(new("fund.dealing.unowned-net-assets",
                    $"Net assets of {netBefore} exist with no units outstanding. Dealing at the inception price would hand that value to the first subscribers, so nothing was dealt."));
        }

        if (diagnostics.Count > 0)
        {
            var notPriced = orders.Select(order => new FundDealingOrderResult(order.OrderId, order.InvestorId, order.Kind,
                FundDealingOrderOutcome.NotPriced, 0m, 0m, 0m, "The strike was blocked; this order was not priced.")).ToArray();
            return new FundDealingStrikeResult(request.FundId.Trim(), request.ShareClassId.Trim(), currency,
                request.DealingDate, request.ValuationDate, Method, FundDealingStrikeStatus.Blocked,
                gross, liabilities, netBefore, unitsBefore, null, null, null, 0m, 0m, unitsBefore, null, null, null,
                missing, notPriced, Positions(holdings, holdings, unitsBefore, unitsBefore, null), diagnostics, digest);
        }

        var navPerUnit = NavPerUnitCalculator.ComputeNavPerUnit(netBefore!.Value, unitsBefore, request.InceptionNavPerUnit);
        var after = holdings.ToDictionary(static holding => holding.InvestorId, static holding => holding.Units, StringComparer.Ordinal);
        var dealtBefore = new HashSet<string>((request.PreviouslyDealtOrderIds ?? []).Select(static id => id.Trim()), StringComparer.Ordinal);
        var inBatch = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<FundDealingOrderResult>();
        decimal subscriptions = 0m, redemptions = 0m, issued = 0m, cancelled = 0m;

        // Ordinal order makes a redemption's capacity check independent of how the batch was submitted.
        foreach (var order in orders.OrderBy(static order => order.OrderId?.Trim(), StringComparer.Ordinal))
        {
            var orderId = order.OrderId?.Trim() ?? string.Empty;
            var investorId = order.InvestorId?.Trim() ?? string.Empty;
            FundDealingOrderResult Reject(string reason) =>
                new(orderId, investorId, order.Kind, FundDealingOrderOutcome.Rejected, 0m, 0m, 0m, reason);

            if (orderId.Length == 0 || investorId.Length == 0)
            {
                results.Add(Reject("An order needs an order identifier and an investor."));
                continue;
            }
            if (!inBatch.Add(orderId))
            {
                results.Add(Reject("This order identifier appears earlier in the batch; it was dealt at most once."));
                continue;
            }
            if (dealtBefore.Contains(orderId))
            {
                results.Add(Reject("This order was already dealt at an earlier strike; dealing it again would duplicate its units."));
                continue;
            }

            if (order.Kind == FundDealingOrderKind.Subscription)
            {
                if (order.CashAmount is not > 0m || order.Units is not null)
                {
                    results.Add(Reject("A subscription is a positive cash amount with no unit quantity."));
                    continue;
                }
                if (order.CashStatus != FundSubscriptionCashStatus.Confirmed)
                {
                    results.Add(new(orderId, investorId, order.Kind, FundDealingOrderOutcome.PendingCash, 0m, 0m, 0m,
                        "Cash receipt is not confirmed, so no units were issued; the subscription stays pending."));
                    continue;
                }

                var cash = LedgerCurrencyRoundingFor(order.CashAmount.Value, currency);
                var units = NavPerUnitCalculator.UnitsForSubscription(cash, navPerUnit);
                if (units <= 0m)
                {
                    results.Add(Reject("The cash amount buys less than the smallest unit increment at this price."));
                    continue;
                }
                after[investorId] = after.GetValueOrDefault(investorId) + units;
                subscriptions += cash;
                issued += units;
                results.Add(new(orderId, investorId, order.Kind, FundDealingOrderOutcome.Dealt, units, 0m, cash,
                    $"Issued {units} units at {navPerUnit}."));
            }
            else
            {
                if (order.Units is not > 0m || order.CashAmount is not null)
                {
                    results.Add(Reject("A redemption is a positive unit quantity with no cash amount."));
                    continue;
                }

                var units = NavPerUnitCalculator.RoundUnits(order.Units.Value);
                var held = after.GetValueOrDefault(investorId);
                if (units > held)
                {
                    results.Add(Reject($"The investor holds {held} units, fewer than the {units} requested; nothing was cancelled."));
                    continue;
                }

                var proceeds = NavPerUnitCalculator.CashForRedemption(units, navPerUnit, currency);
                after[investorId] = held - units;
                redemptions += proceeds;
                cancelled += units;
                results.Add(new(orderId, investorId, order.Kind, FundDealingOrderOutcome.Dealt, 0m, units, proceeds,
                    $"Cancelled {units} units at {navPerUnit}; proceeds are payable, not yet paid."));
            }
        }

        var unitsAfter = unitsBefore + issued - cancelled;
        var netAfter = netBefore.Value + subscriptions - redemptions;
        decimal? navAfter = unitsAfter > 0m ? NavPerUnitCalculator.RoundPrice(netAfter / unitsAfter) : null;
        var residual = (subscriptions - issued * navPerUnit) - (redemptions - cancelled * navPerUnit);
        if (unitsAfter == 0m)
            diagnostics.Add(new("fund.dealing.no-units-after", "Every unit was redeemed; the class has no NAV per unit after this dealing."));

        var holdingsAfter = after.Select(static pair => new FundUnitHolding(pair.Key, pair.Value)).ToArray();
        return new FundDealingStrikeResult(request.FundId.Trim(), request.ShareClassId.Trim(), currency,
            request.DealingDate, request.ValuationDate, Method, FundDealingStrikeStatus.Struck,
            gross, liabilities, netBefore, unitsBefore, navPerUnit, subscriptions, redemptions, issued, cancelled,
            unitsAfter, netAfter, navAfter, residual, [], results,
            Positions(holdings, holdingsAfter, unitsBefore, unitsAfter, navPerUnit), diagnostics, digest);
    }

    private static decimal LedgerCurrencyRoundingFor(decimal amount, string currency)
    {
        var rounded = Meridian.Contracts.Ledger.LedgerCurrencyRounding.RoundCurrency(amount, currency);
        if (rounded != amount)
            throw new ArgumentException($"Subscription amount {amount} has more precision than {currency} allows.");
        return rounded;
    }

    private static IReadOnlyList<FundUnitHolding> NormalizeHoldings(IReadOnlyList<FundUnitHolding>? holdings)
    {
        var normalized = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var holding in holdings ?? [])
        {
            if (holding is null || string.IsNullOrWhiteSpace(holding.InvestorId))
                throw new ArgumentException("Every unit holding needs an investor.", nameof(holdings));
            if (holding.Units < 0m)
                throw new ArgumentException($"Investor '{holding.InvestorId.Trim()}' has negative units.", nameof(holdings));
            if (!normalized.TryAdd(holding.InvestorId.Trim(), holding.Units))
                throw new ArgumentException($"Investor '{holding.InvestorId.Trim()}' appears more than once in the register.", nameof(holdings));
        }

        return normalized.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => new FundUnitHolding(pair.Key, pair.Value)).ToArray();
    }

    private static IReadOnlyList<FundDealingInvestorPosition> Positions(IReadOnlyList<FundUnitHolding> before,
        IReadOnlyList<FundUnitHolding> after, decimal unitsBefore, decimal unitsAfter, decimal? navPerUnit)
    {
        var beforeMap = before.ToDictionary(static holding => holding.InvestorId, static holding => holding.Units, StringComparer.Ordinal);
        var afterMap = after.ToDictionary(static holding => holding.InvestorId, static holding => holding.Units, StringComparer.Ordinal);
        return afterMap.Keys.Concat(beforeMap.Keys).Distinct(StringComparer.Ordinal)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .Select(id =>
            {
                var unitsB = beforeMap.GetValueOrDefault(id);
                var unitsA = afterMap.GetValueOrDefault(id);
                return new FundDealingInvestorPosition(id, unitsB, unitsA,
                    unitsBefore > 0m ? Math.Round(unitsB / unitsBefore, 10, MidpointRounding.ToEven) : 0m,
                    unitsAfter > 0m ? Math.Round(unitsA / unitsAfter, 10, MidpointRounding.ToEven) : 0m,
                    navPerUnit is { } price ? Math.Round(unitsA * price, 2, MidpointRounding.ToEven) : 0m);
            })
            .ToArray();
    }

    private static string ComputeDigest(FundDealingStrikeRequest request, string currency,
        IReadOnlyList<FundUnitHolding> holdings, IReadOnlyList<FundDealingOrder> orders)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(Method).Append('|').Append(request.FundId.Trim()).Append('|').Append(request.ShareClassId.Trim())
            .Append('|').Append(currency).Append('|').Append(request.DealingDate.ToString("O"))
            .Append('|').Append(request.ValuationDate.ToString("O")).Append('|').Append(Canonical(request.InceptionNavPerUnit));
        foreach (var line in request.Valuation.OrderBy(static line => line.LineId.Trim(), StringComparer.Ordinal))
            builder.Append("|v:").Append(line.LineId.Trim()).Append(':').Append(line.Kind)
                .Append(':').Append(line.Amount is { } amount ? Canonical(amount) : "missing");
        foreach (var holding in holdings)
            builder.Append("|h:").Append(holding.InvestorId).Append(':').Append(Canonical(holding.Units));
        foreach (var order in orders.OrderBy(static order => order.OrderId?.Trim(), StringComparer.Ordinal))
            builder.Append("|o:").Append(order.OrderId?.Trim()).Append(':').Append(order.InvestorId?.Trim())
                .Append(':').Append(order.Kind).Append(':').Append(order.CashAmount is { } cash ? Canonical(cash) : "-")
                .Append(':').Append(order.Units is { } units ? Canonical(units) : "-").Append(':').Append(order.CashStatus);
        foreach (var id in (request.PreviouslyDealtOrderIds ?? []).Select(static id => id.Trim()).Order(StringComparer.Ordinal))
            builder.Append("|d:").Append(id);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    // 1.50 and 1.5 are the same amount; the digest must not depend on how a caller wrote it.
    private static string Canonical(decimal value) =>
        value.ToString("G29", System.Globalization.CultureInfo.InvariantCulture);
}
