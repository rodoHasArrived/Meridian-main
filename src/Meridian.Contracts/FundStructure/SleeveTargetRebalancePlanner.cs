using System.Globalization;
using System.Text.Json.Serialization;

namespace Meridian.Contracts.FundStructure;

/// <summary>One instrument a sleeve wants to hold, as a signed share of the sleeve's capital.</summary>
/// <param name="Symbol">Instrument symbol.</param>
/// <param name="Weight">
/// Fraction of the sleeve's capital, for example 0.25 for a quarter. Negative means a short
/// position and is refused unless the policy allows shorts.
/// </param>
public sealed record SleeveTargetWeight(string Symbol, decimal Weight);

/// <summary>A strategy sleeve's capital and the positions it wants that capital to hold.</summary>
/// <param name="SleeveId">Sleeve or strategy identifier.</param>
/// <param name="Capital">Capital the sleeve is planned on. Analytical; it is not a cash balance.</param>
/// <param name="Targets">Desired positions. Weights left unallocated stay as the sleeve's cash.</param>
public sealed record SleeveTargetBook(string SleeveId, decimal Capital, IReadOnlyList<SleeveTargetWeight> Targets);

/// <summary>A position the parent account actually holds.</summary>
/// <param name="Symbol">Instrument symbol.</param>
/// <param name="Quantity">Signed quantity held: long positive, short negative.</param>
public sealed record SleeveRebalanceHolding(string Symbol, decimal Quantity);

/// <summary>The price a symbol is planned at.</summary>
/// <param name="Symbol">Instrument symbol.</param>
/// <param name="Price">Price per unit in the plan currency.</param>
/// <param name="ObservedAt">When the price was observed; needed when the policy limits price age.</param>
public sealed record SleeveRebalancePrice(string Symbol, decimal Price, DateTimeOffset? ObservedAt = null);

[JsonConverter(typeof(JsonStringEnumConverter<SleeveRebalanceSide>))]
public enum SleeveRebalanceSide
{
    Buy = 0,
    Sell = 1,
}

/// <summary>An order already working in the parent account.</summary>
/// <param name="OrderId">Order identifier.</param>
/// <param name="Symbol">Instrument symbol.</param>
/// <param name="Side">Buy or sell.</param>
/// <param name="RemainingQuantity">Quantity not yet filled.</param>
/// <param name="LimitPrice">Limit price, when the order has one; used to size the cash a buy holds.</param>
public sealed record SleeveRebalanceWorkingOrder(
    string OrderId,
    string Symbol,
    SleeveRebalanceSide Side,
    decimal RemainingQuantity,
    decimal? LimitPrice = null);

[JsonConverter(typeof(JsonStringEnumConverter<SleeveRebalanceUntargetedTreatment>))]
public enum SleeveRebalanceUntargetedTreatment
{
    /// <summary>A holding no sleeve targets is reported and left alone.</summary>
    Leave = 0,

    /// <summary>A holding no sleeve targets is proposed for sale in full.</summary>
    Sell = 1,
}

/// <summary>Limits and assumptions applied to a rebalance plan. Every limit is optional.</summary>
/// <param name="MaximumSymbolWeight">Largest net position in one symbol as a fraction of total sleeve capital.</param>
/// <param name="MinimumTradeNotional">Proposed trades smaller than this are left out.</param>
/// <param name="CostBasisPoints">Assumed cost of trading, in basis points of traded value.</param>
/// <param name="TurnoverBudget">Largest traded value as a fraction of total sleeve capital.</param>
/// <param name="AllowShort">Whether a sleeve may target a short position.</param>
/// <param name="CountSaleProceeds">
/// Whether proceeds of proposed sales may pay for proposed purchases. Off by default, because sale
/// proceeds are not settled cash until they settle.
/// </param>
/// <param name="UntargetedHoldings">What to do with a holding no sleeve targets.</param>
/// <param name="MaximumPriceAgeSeconds">Oldest price the plan will size a trade on, measured from the request's as-of time.</param>
public sealed record SleeveRebalancePolicy(
    decimal? MaximumSymbolWeight = null,
    decimal? MinimumTradeNotional = null,
    decimal? CostBasisPoints = null,
    decimal? TurnoverBudget = null,
    bool AllowShort = false,
    bool CountSaleProceeds = false,
    SleeveRebalanceUntargetedTreatment UntargetedHoldings = SleeveRebalanceUntargetedTreatment.Leave,
    int? MaximumPriceAgeSeconds = null);

/// <summary>Sleeve targets and the parent account's observed state to plan a rebalance from.</summary>
/// <param name="ParentScopeId">Portfolio or fund account the sleeves trade in.</param>
/// <param name="Currency">Currency of the capital, cash and prices.</param>
/// <param name="SettledCash">
/// Settled cash observed in the parent, or <see langword="null"/> when it is not known. Buying
/// power and pending proceeds do not belong here.
/// </param>
/// <param name="BuyingPower">
/// Borrowing-inclusive capacity the broker reports, when known. Reported beside the plan and never
/// used to fund it.
/// </param>
/// <param name="AsOf">Time the plan is prepared for; required when the policy limits price age.</param>
/// <param name="Sleeves">One target book per sleeve.</param>
/// <param name="Holdings">Positions actually held. Omitted symbols are treated as not held.</param>
/// <param name="Prices">Planning prices. A symbol without one is reported and not sized.</param>
/// <param name="WorkingOrders">Orders already working, counted as if they fill.</param>
/// <param name="Policy">Limits and assumptions; defaults apply when omitted.</param>
public sealed record SleeveRebalancePlanRequest(
    string ParentScopeId,
    string Currency,
    decimal? SettledCash,
    decimal? BuyingPower,
    DateTimeOffset? AsOf,
    IReadOnlyList<SleeveTargetBook> Sleeves,
    IReadOnlyList<SleeveRebalanceHolding>? Holdings,
    IReadOnlyList<SleeveRebalancePrice>? Prices,
    IReadOnlyList<SleeveRebalanceWorkingOrder>? WorkingOrders,
    SleeveRebalancePolicy? Policy);

[JsonConverter(typeof(JsonStringEnumConverter<SleeveRebalanceLineStatus>))]
public enum SleeveRebalanceLineStatus
{
    /// <summary>A trade is proposed.</summary>
    Proposed = 0,

    /// <summary>Holdings plus working orders already match the net target.</summary>
    NoChange = 1,

    /// <summary>The difference is smaller than the minimum trade and was left out.</summary>
    BelowMinimum = 2,

    /// <summary>No price was supplied, so nothing was sized.</summary>
    Unpriced = 3,

    /// <summary>The price is older than the policy allows or has no observation time, so nothing was sized.</summary>
    StalePrice = 4,

    /// <summary>The account holds or is working the symbol, and no sleeve targets it; it was left alone.</summary>
    OutsideTargets = 5,
}

/// <summary>What one sleeve wants in one symbol.</summary>
/// <param name="SleeveId">Sleeve identifier.</param>
/// <param name="Weight">Signed fraction of the sleeve's capital.</param>
/// <param name="DesiredNotional">Sleeve capital times the weight.</param>
/// <param name="DesiredQuantity">Whole units that value buys at the planning price; null when the symbol was not sized.</param>
public sealed record SleeveRebalanceContribution(string SleeveId, decimal Weight, decimal DesiredNotional, decimal? DesiredQuantity);

/// <summary>One symbol in a rebalance plan: what sleeves want, what is held and what is proposed.</summary>
/// <param name="Symbol">Instrument symbol.</param>
/// <param name="Status">How the line was resolved.</param>
/// <param name="Price">Planning price; null when none was usable.</param>
/// <param name="HeldQuantity">Signed quantity actually held.</param>
/// <param name="WorkingBuyQuantity">Unfilled quantity of working buys.</param>
/// <param name="WorkingSellQuantity">Unfilled quantity of working sells.</param>
/// <param name="TargetQuantity">Net whole-unit quantity the sleeves want together; null when not sized.</param>
/// <param name="OffsetQuantity">Quantity one sleeve's long cancels against another's short; null when not sized.</param>
/// <param name="Side">Side of the proposed trade.</param>
/// <param name="ProposedQuantity">Quantity needed to reach the net target after working orders fill.</param>
/// <param name="ProposedNotional">Proposed quantity at the planning price.</param>
/// <param name="FundedQuantity">
/// Quantity the available settled cash covers. Equal to the proposed quantity for a sale or a fully
/// funded plan; null when cash was not evaluated.
/// </param>
/// <param name="EstimatedCost">Assumed trading cost of the proposed quantity.</param>
/// <param name="TargetWeightOfCapital">Net target value as a fraction of total sleeve capital.</param>
/// <param name="SleevesOppose">True when one sleeve targets a long and another a short in this symbol.</param>
/// <param name="Contributions">Each sleeve's desired position.</param>
/// <param name="Explanation">Arithmetic behind the line, in words.</param>
public sealed record SleeveRebalanceLine(
    string Symbol,
    SleeveRebalanceLineStatus Status,
    decimal? Price,
    decimal HeldQuantity,
    decimal WorkingBuyQuantity,
    decimal WorkingSellQuantity,
    decimal? TargetQuantity,
    decimal? OffsetQuantity,
    SleeveRebalanceSide? Side,
    decimal? ProposedQuantity,
    decimal? ProposedNotional,
    decimal? FundedQuantity,
    decimal? EstimatedCost,
    decimal? TargetWeightOfCapital,
    bool SleevesOppose,
    IReadOnlyList<SleeveRebalanceContribution> Contributions,
    string Explanation);

/// <summary>How much of a sleeve's capital its targets use.</summary>
public sealed record SleeveRebalanceSleeveSummary(
    string SleeveId,
    decimal Capital,
    decimal TargetedWeight,
    decimal TargetedNotional,
    decimal UntargetedCapital);

[JsonConverter(typeof(JsonStringEnumConverter<SleeveRebalanceFundingStatus>))]
public enum SleeveRebalanceFundingStatus
{
    /// <summary>Available settled cash covers every proposed purchase and the assumed costs.</summary>
    Funded = 0,

    /// <summary>Available settled cash does not cover the plan; purchases were scaled down.</summary>
    Shortfall = 1,

    /// <summary>Settled cash, or the cash a working buy holds, is not known.</summary>
    NotEvaluated = 2,

    /// <summary>The plan proposes no purchase.</summary>
    NothingToFund = 3,
}

/// <summary>Whether the parent's settled cash covers the proposed purchases.</summary>
/// <param name="Status">Outcome of the cash check.</param>
/// <param name="SettledCash">Settled cash as supplied.</param>
/// <param name="WorkingBuyReserve">Cash working buys hold, at their limit price or the planning price.</param>
/// <param name="AvailableCash">Settled cash less the working-buy reserve.</param>
/// <param name="BuyNotional">Value of proposed purchases.</param>
/// <param name="SellNotional">Value of proposed sales.</param>
/// <param name="EstimatedCost">Assumed trading cost of every proposed trade.</param>
/// <param name="CashRequired">Purchases plus costs, less sale proceeds only when the policy counts them.</param>
/// <param name="Shortfall">Cash required beyond what is available; null unless short.</param>
/// <param name="FundedBuyNotional">Value of purchases after scaling to available cash.</param>
/// <param name="BuyingPower">Buying power as supplied. Never used to fund the plan.</param>
public sealed record SleeveRebalanceFunding(
    SleeveRebalanceFundingStatus Status,
    decimal? SettledCash,
    decimal? WorkingBuyReserve,
    decimal? AvailableCash,
    decimal BuyNotional,
    decimal SellNotional,
    decimal EstimatedCost,
    decimal CashRequired,
    decimal? Shortfall,
    decimal? FundedBuyNotional,
    decimal? BuyingPower);

public sealed record SleeveRebalanceDiagnostic(string Code, string Message, string? Symbol = null);

/// <summary>
/// Proposed trades that would move one parent account from what it holds to what its strategy
/// sleeves want together. A proposal only: nothing is ordered, reserved or authorized.
/// </summary>
/// <param name="ParentScopeId">Portfolio or fund account planned.</param>
/// <param name="Currency">Currency of every amount.</param>
/// <param name="Policy">Identifier of the planning policy.</param>
/// <param name="IsComplete">False when a symbol could not be sized, so totals leave it out.</param>
/// <param name="TotalCapital">Sum of sleeve capital.</param>
/// <param name="TradedNotional">Value of proposed purchases and sales together.</param>
/// <param name="Turnover">Traded value as a fraction of total sleeve capital; null when capital is zero.</param>
/// <param name="OffsetNotional">Value sleeves cancel between themselves, which is therefore not traded.</param>
/// <param name="Lines">One line per symbol, in symbol order.</param>
/// <param name="Sleeves">One summary per sleeve, in sleeve order.</param>
/// <param name="Funding">Cash check.</param>
/// <param name="Diagnostics">Findings a reviewer should read before acting.</param>
public sealed record SleeveRebalancePlan(
    string ParentScopeId,
    string Currency,
    string Policy,
    bool IsComplete,
    decimal TotalCapital,
    decimal TradedNotional,
    decimal? Turnover,
    decimal OffsetNotional,
    IReadOnlyList<SleeveRebalanceLine> Lines,
    IReadOnlyList<SleeveRebalanceSleeveSummary> Sleeves,
    SleeveRebalanceFunding Funding,
    IReadOnlyList<SleeveRebalanceDiagnostic> Diagnostics);

/// <summary>
/// Turns several strategy sleeves' target weights into one set of proposed trades for the account
/// they share: sleeve targets are added per symbol, compared with actual holdings and working
/// orders, and the purchases are checked against settled cash.
/// </summary>
/// <remarks>
/// <para>Policy <c>net-targets-whole-units-settled-cash-v1</c>. Each sleeve's desired quantity is
/// its capital times the weight, divided by the planning price and truncated toward zero to a whole
/// unit. Desired quantities are added across sleeves, so a long in one sleeve and a short in another
/// cancel before anything is traded. The proposed trade is the net target less holdings and less
/// working orders counted as if they fill.</para>
/// <para>Purchases are funded from settled cash after the cash working buys already hold. Sale
/// proceeds count only when the policy says so; buying power never does. When cash is short every
/// purchase is scaled by the same factor and truncated to a whole unit. Unknown cash is neither
/// zero nor unlimited: the cash check is not evaluated.</para>
/// <para>A symbol without a usable price is not sized and is left out of every total. Limits on
/// concentration and turnover are reported, never applied by trimming a sleeve's target.</para>
/// </remarks>
public static class SleeveTargetRebalancePlanner
{
    public const string Policy = "net-targets-whole-units-settled-cash-v1";

    /// <summary>Most sleeves one plan accepts.</summary>
    public const int MaximumSleeves = 32;

    /// <summary>Most distinct symbols one plan accepts.</summary>
    public const int MaximumSymbols = 2_000;

    public static SleeveRebalancePlan Plan(SleeveRebalancePlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ParentScopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Currency);
        var currency = request.Currency.Trim().ToUpperInvariant();
        var policy = request.Policy ?? new SleeveRebalancePolicy();
        ValidatePolicy(request, policy);

        var sleeves = ReadSleeves(request, policy);
        var held = ReadHoldings(request);
        var prices = ReadPrices(request);
        var working = ReadWorkingOrders(request);

        var symbols = sleeves.SelectMany(static sleeve => sleeve.Targets.Keys)
            .Concat(held.Keys)
            .Concat(working.Select(static order => order.Symbol))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (symbols.Length > MaximumSymbols)
            throw new ArgumentException($"A rebalance plan covers at most {MaximumSymbols} symbols; {symbols.Length} were supplied.", nameof(request));

        var totalCapital = sleeves.Sum(static sleeve => sleeve.Capital);
        var costRate = (policy.CostBasisPoints ?? 0m) / 10_000m;
        var diagnostics = new List<SleeveRebalanceDiagnostic>();
        var drafts = new List<LineDraft>(symbols.Length);

        foreach (var symbol in symbols)
        {
            var heldQuantity = held.GetValueOrDefault(symbol);
            var workingBuy = working.Where(order => order.Symbol == symbol && order.Side == SleeveRebalanceSide.Buy).Sum(static order => order.RemainingQuantity);
            var workingSell = working.Where(order => order.Symbol == symbol && order.Side == SleeveRebalanceSide.Sell).Sum(static order => order.RemainingQuantity);
            var wanted = sleeves.Where(sleeve => sleeve.Targets.ContainsKey(symbol)).ToArray();
            var draft = new LineDraft(symbol, heldQuantity, workingBuy, workingSell)
            {
                SleevesOppose = wanted.Any(sleeve => sleeve.Targets[symbol] > 0m) && wanted.Any(sleeve => sleeve.Targets[symbol] < 0m),
            };
            drafts.Add(draft);

            if (wanted.Length == 0 && policy.UntargetedHoldings == SleeveRebalanceUntargetedTreatment.Leave)
            {
                draft.Status = SleeveRebalanceLineStatus.OutsideTargets;
                draft.Price = UsablePrice(prices, symbol, request.AsOf, policy, out _);
                draft.Explanation = "No sleeve targets this symbol, so it is left as it is. It still uses the account's cash and risk.";
                diagnostics.Add(new("rebalance.holding-outside-targets",
                    $"{symbol} is held or working in the account and no sleeve targets it. It was left alone.", symbol));
                continue;
            }

            var price = UsablePrice(prices, symbol, request.AsOf, policy, out var priceProblem);
            if (price is null)
            {
                draft.Status = priceProblem == PriceProblem.Stale ? SleeveRebalanceLineStatus.StalePrice : SleeveRebalanceLineStatus.Unpriced;
                draft.Contributions = wanted.Select(sleeve => new SleeveRebalanceContribution(
                    sleeve.SleeveId, sleeve.Targets[symbol], sleeve.Capital * sleeve.Targets[symbol], null)).ToArray();
                draft.Explanation = priceProblem == PriceProblem.Stale
                    ? "The price is older than the policy allows, or carries no observation time, so no quantity was sized."
                    : "No price was supplied, so no quantity was sized. A missing price is not treated as zero.";
                diagnostics.Add(new(priceProblem == PriceProblem.Stale ? "rebalance.price-stale" : "rebalance.price-missing",
                    $"{symbol} was not sized: {(priceProblem == PriceProblem.Stale ? "its price is stale or undated" : "it has no price")}. Totals and the cash check leave it out.", symbol));
                continue;
            }

            draft.Price = price;
            draft.Contributions = wanted.Select(sleeve =>
            {
                var notional = sleeve.Capital * sleeve.Targets[symbol];
                return new SleeveRebalanceContribution(sleeve.SleeveId, sleeve.Targets[symbol], notional, decimal.Truncate(notional / price.Value));
            }).ToArray();
            var longs = draft.Contributions.Where(static item => item.DesiredQuantity > 0m).Sum(static item => item.DesiredQuantity!.Value);
            var shorts = -draft.Contributions.Where(static item => item.DesiredQuantity < 0m).Sum(static item => item.DesiredQuantity!.Value);
            var target = longs - shorts;
            draft.TargetQuantity = target;
            draft.OffsetQuantity = Math.Min(longs, shorts);
            draft.TargetWeight = totalCapital > 0m ? Math.Round(Math.Abs(target) * price.Value / totalCapital, 6, MidpointRounding.ToEven) : null;

            var expected = heldQuantity + workingBuy - workingSell;
            var delta = target - expected;
            var notionalDelta = Math.Abs(delta) * price.Value;
            if (delta == 0m)
            {
                draft.Status = SleeveRebalanceLineStatus.NoChange;
            }
            else if (policy.MinimumTradeNotional is { } minimum && notionalDelta < minimum)
            {
                draft.Status = SleeveRebalanceLineStatus.BelowMinimum;
            }
            else
            {
                draft.Status = SleeveRebalanceLineStatus.Proposed;
                draft.Side = delta > 0m ? SleeveRebalanceSide.Buy : SleeveRebalanceSide.Sell;
                draft.ProposedQuantity = Math.Abs(delta);
                draft.ProposedNotional = notionalDelta;
                draft.EstimatedCost = notionalDelta * costRate;
            }

            draft.Explanation = Explain(draft, target, expected, delta, notionalDelta, policy);
            AddLineDiagnostics(draft, wanted, symbol, target, delta, price.Value, totalCapital, policy, diagnostics);
        }

        var funding = Fund(request, policy, drafts, prices, working, costRate, diagnostics);

        var proposed = drafts.Where(static draft => draft.Status == SleeveRebalanceLineStatus.Proposed).ToArray();
        var traded = proposed.Sum(static draft => draft.ProposedNotional!.Value);
        decimal? turnover = totalCapital > 0m ? Math.Round(traded / totalCapital, 6, MidpointRounding.ToEven) : null;
        if (policy.TurnoverBudget is { } budget && turnover > budget)
            diagnostics.Add(new("rebalance.turnover-over-budget",
                $"Proposed trades are {Text(turnover.Value * 100m)}% of sleeve capital, above the {Text(budget * 100m)}% turnover budget. Nothing was trimmed."));

        var offsetNotional = drafts.Where(static draft => draft.OffsetQuantity > 0m).Sum(static draft => draft.OffsetQuantity!.Value * draft.Price!.Value);
        var isComplete = drafts.All(static draft => draft.Status is not (SleeveRebalanceLineStatus.Unpriced or SleeveRebalanceLineStatus.StalePrice));
        AddCapitalDiagnostic(request, drafts, totalCapital, diagnostics);

        var summaries = sleeves.OrderBy(static sleeve => sleeve.SleeveId, StringComparer.Ordinal).Select(sleeve =>
        {
            var weight = sleeve.Targets.Values.Sum(static value => Math.Abs(value));
            return new SleeveRebalanceSleeveSummary(sleeve.SleeveId, sleeve.Capital, weight, sleeve.Capital * weight, sleeve.Capital * (1m - weight));
        }).ToArray();

        return new SleeveRebalancePlan(request.ParentScopeId.Trim(), currency, Policy, isComplete, totalCapital, traded, turnover,
            offsetNotional, drafts.Select(static draft => draft.ToLine()).ToArray(), summaries, funding, diagnostics);
    }

    private static SleeveRebalanceFunding Fund(
        SleeveRebalancePlanRequest request,
        SleeveRebalancePolicy policy,
        List<LineDraft> drafts,
        Dictionary<string, SleeveRebalancePrice> prices,
        List<WorkingOrder> working,
        decimal costRate,
        List<SleeveRebalanceDiagnostic> diagnostics)
    {
        var buys = drafts.Where(static draft => draft.Side == SleeveRebalanceSide.Buy).ToArray();
        var sells = drafts.Where(static draft => draft.Side == SleeveRebalanceSide.Sell).ToArray();
        var buyNotional = buys.Sum(static draft => draft.ProposedNotional!.Value);
        var sellNotional = sells.Sum(static draft => draft.ProposedNotional!.Value);
        var cost = buys.Concat(sells).Sum(static draft => draft.EstimatedCost!.Value);
        var sellCost = sells.Sum(static draft => draft.EstimatedCost!.Value);
        var proceeds = policy.CountSaleProceeds ? sellNotional : 0m;
        var required = Math.Max(buyNotional + cost - proceeds, 0m);

        decimal? reserve = 0m;
        foreach (var order in working.Where(static order => order.Side == SleeveRebalanceSide.Buy))
        {
            var reservePrice = order.LimitPrice ?? UsablePrice(prices, order.Symbol, request.AsOf, policy, out _);
            if (reservePrice is null)
            {
                reserve = null;
                diagnostics.Add(new("rebalance.working-buy-unpriced",
                    $"Working buy '{order.OrderId}' in {order.Symbol} has no limit price and no usable planning price, so the cash it holds is not known and the cash check was not evaluated.", order.Symbol));
                break;
            }
            reserve += order.RemainingQuantity * reservePrice.Value;
        }

        foreach (var sell in sells)
            sell.FundedQuantity = sell.ProposedQuantity;

        SleeveRebalanceFunding Result(SleeveRebalanceFundingStatus status, decimal? available, decimal? shortfall, decimal? fundedBuys) =>
            new(status, request.SettledCash, reserve, available, buyNotional, sellNotional, cost, required, shortfall, fundedBuys, request.BuyingPower);

        if (request.SettledCash is not { } settled || reserve is not { } held)
        {
            if (request.SettledCash is null)
                diagnostics.Add(new("rebalance.cash-unknown",
                    "Settled cash is not known, so the cash check was not evaluated. Unknown cash is neither zero nor unlimited."));
            foreach (var sell in sells)
                sell.FundedQuantity = null;
            return Result(SleeveRebalanceFundingStatus.NotEvaluated, null, null, null);
        }

        var available = settled - held;
        if (buys.Length == 0)
            return Result(SleeveRebalanceFundingStatus.NothingToFund, available, null, 0m);

        if (required <= available)
        {
            foreach (var buy in buys)
                buy.FundedQuantity = buy.ProposedQuantity;
            return Result(SleeveRebalanceFundingStatus.Funded, available, null, buyNotional);
        }

        // Cash left for purchases after sale costs, shared across purchases in proportion.
        var buyBudget = Math.Max(available - sellCost + proceeds, 0m);
        var buyCashAtFull = buyNotional * (1m + costRate);
        // Multiply before dividing so an exactly affordable quantity is not lost to a repeating quotient.
        foreach (var buy in buys)
            buy.FundedQuantity = buyCashAtFull > 0m ? decimal.Floor(buy.ProposedQuantity!.Value * buyBudget / buyCashAtFull) : 0m;
        var fundedNotional = buys.Sum(static buy => buy.FundedQuantity!.Value * buy.Price!.Value);
        var shortfall = required - available;
        diagnostics.Add(new("rebalance.cash-shortfall",
            $"The plan needs {Text(required)} {request.Currency.Trim().ToUpperInvariant()} and {Text(available)} of settled cash is available after working buys; it is short by {Text(shortfall)}. Purchases were scaled to {Text(fundedNotional)}."
            + (policy.CountSaleProceeds ? string.Empty : " Sale proceeds were not counted because they are not settled.")));
        if (request.BuyingPower is { } buyingPower && buyingPower > Math.Max(available, 0m))
            diagnostics.Add(new("rebalance.funding-would-borrow",
                $"Reported buying power of {Text(buyingPower)} is larger than available settled cash. Using it would borrow; this plan funds purchases from settled cash only."));
        return Result(SleeveRebalanceFundingStatus.Shortfall, available, shortfall, fundedNotional);
    }

    private static void AddLineDiagnostics(
        LineDraft draft,
        Sleeve[] wanted,
        string symbol,
        decimal target,
        decimal delta,
        decimal price,
        decimal totalCapital,
        SleeveRebalancePolicy policy,
        List<SleeveRebalanceDiagnostic> diagnostics)
    {
        if (draft.SleevesOppose)
            diagnostics.Add(new("rebalance.sleeves-oppose",
                $"Sleeves disagree on {symbol}: {string.Join(", ", draft.Contributions.Select(static item => $"{item.SleeveId} {Text(item.DesiredQuantity ?? 0m)}"))}. {Text(draft.OffsetQuantity ?? 0m)} cancel between them and the account would hold the net {Text(target)}.", symbol));

        if (target < 0m)
            diagnostics.Add(new("rebalance.short-target",
                $"The net target in {symbol} is short {Text(-target)}. Borrow availability, margin and financing cost are not evaluated here.", symbol));

        if ((delta > 0m && draft.WorkingSellQuantity > 0m) || (delta < 0m && draft.WorkingBuyQuantity > 0m))
            diagnostics.Add(new("rebalance.working-order-opposes",
                $"{symbol} has a working {(delta > 0m ? "sell" : "buy")} while the plan proposes a {(delta > 0m ? "purchase" : "sale")}. Cancelling the working order would shrink the trade and its cost.", symbol));

        if (policy.MaximumSymbolWeight is { } maximum && totalCapital > 0m)
        {
            var weight = Math.Abs(target) * price / totalCapital;
            if (weight > maximum)
            {
                var alone = wanted.Any(sleeve => Math.Abs(sleeve.Capital * sleeve.Targets[symbol]) / totalCapital > maximum);
                diagnostics.Add(new("rebalance.concentration-exceeded",
                    $"The net target in {symbol} is {Text(Math.Round(weight * 100m, 2, MidpointRounding.ToEven))}% of sleeve capital, above the {Text(maximum * 100m)}% limit. "
                    + (alone ? "At least one sleeve exceeds the limit alone." : "No sleeve exceeds the limit alone; the sleeves do together.")
                    + " Nothing was trimmed.", symbol));
            }
        }
    }

    private static void AddCapitalDiagnostic(SleeveRebalancePlanRequest request, List<LineDraft> drafts, decimal totalCapital, List<SleeveRebalanceDiagnostic> diagnostics)
    {
        if (request.SettledCash is not { } settled)
            return;
        var positions = drafts.Where(static draft => draft.HeldQuantity != 0m).ToArray();
        if (positions.Any(static draft => draft.Price is null))
            return;
        var equity = settled + positions.Sum(static draft => draft.HeldQuantity * draft.Price!.Value);
        if (totalCapital > equity)
            diagnostics.Add(new("rebalance.capital-exceeds-account",
                $"Sleeve capital totals {Text(totalCapital)}; settled cash plus holdings at the planning prices is {Text(equity)}. The sleeves are planned on {Text(totalCapital - equity)} the account does not hold."));
    }

    private static string Explain(LineDraft draft, decimal target, decimal expected, decimal delta, decimal notionalDelta, SleeveRebalancePolicy policy)
    {
        var wants = draft.Contributions.Count == 0
            ? "No sleeve targets it, so the target is 0"
            : $"Sleeves want {string.Join(" + ", draft.Contributions.Select(static item => $"{item.SleeveId} {Text(item.DesiredQuantity ?? 0m)}"))} = {Text(target)}";
        var have = $"held {Text(draft.HeldQuantity)}"
            + (draft.WorkingBuyQuantity > 0m ? $", working buys {Text(draft.WorkingBuyQuantity)}" : string.Empty)
            + (draft.WorkingSellQuantity > 0m ? $", working sells {Text(draft.WorkingSellQuantity)}" : string.Empty)
            + (draft.WorkingBuyQuantity > 0m || draft.WorkingSellQuantity > 0m ? $" = {Text(expected)} once they fill" : string.Empty);
        var outcome = draft.Status switch
        {
            SleeveRebalanceLineStatus.NoChange => "nothing to trade",
            SleeveRebalanceLineStatus.BelowMinimum => $"the difference of {Text(Math.Abs(delta))} is worth {Text(notionalDelta)}, under the {Text(policy.MinimumTradeNotional ?? 0m)} minimum, and was left out",
            _ => $"{(delta > 0m ? "buy" : "sell")} {Text(Math.Abs(delta))} at {Text(draft.Price ?? 0m)} = {Text(notionalDelta)}",
        };
        return $"{wants}; {have}; {outcome}.";
    }

    private enum PriceProblem
    {
        None,
        Missing,
        Stale,
    }

    private static decimal? UsablePrice(
        Dictionary<string, SleeveRebalancePrice> prices,
        string symbol,
        DateTimeOffset? asOf,
        SleeveRebalancePolicy policy,
        out PriceProblem problem)
    {
        if (!prices.TryGetValue(symbol, out var price))
        {
            problem = PriceProblem.Missing;
            return null;
        }
        if (policy.MaximumPriceAgeSeconds is { } maximumAge
            && (price.ObservedAt is not { } observed || observed > asOf!.Value || (asOf.Value - observed).TotalSeconds > maximumAge))
        {
            // A price dated after the plan's as-of time is not one the plan could have observed.
            problem = PriceProblem.Stale;
            return null;
        }
        problem = PriceProblem.None;
        return price.Price;
    }

    private static void ValidatePolicy(SleeveRebalancePlanRequest request, SleeveRebalancePolicy policy)
    {
        if (request.SettledCash is < 0m)
            throw new ArgumentException("Settled cash cannot be negative; an overdraft is a financing question, not a rebalance input.", nameof(request));
        if (request.BuyingPower is < 0m)
            throw new ArgumentException("Buying power cannot be negative.", nameof(request));
        if (policy.MaximumSymbolWeight is <= 0m or > 1m)
            throw new ArgumentException("The maximum symbol weight must be above 0 and at most 1.", nameof(request));
        if (policy.MinimumTradeNotional is < 0m)
            throw new ArgumentException("The minimum trade value cannot be negative.", nameof(request));
        if (policy.CostBasisPoints is < 0m or > 10_000m)
            throw new ArgumentException("Cost must be between 0 and 10,000 basis points.", nameof(request));
        if (policy.TurnoverBudget is < 0m)
            throw new ArgumentException("The turnover budget cannot be negative.", nameof(request));
        if (policy.MaximumPriceAgeSeconds is < 0)
            throw new ArgumentException("The maximum price age cannot be negative.", nameof(request));
        if (policy.MaximumPriceAgeSeconds is not null && request.AsOf is null)
            throw new ArgumentException("A maximum price age needs the plan's as-of time to measure from.", nameof(request));
        if (!Enum.IsDefined(policy.UntargetedHoldings))
            throw new ArgumentException("The treatment of untargeted holdings is not recognized.", nameof(request));
    }

    private static List<Sleeve> ReadSleeves(SleeveRebalancePlanRequest request, SleeveRebalancePolicy policy)
    {
        var sleeves = new List<Sleeve>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var book in request.Sleeves ?? [])
        {
            if (book is null || string.IsNullOrWhiteSpace(book.SleeveId))
                throw new ArgumentException("Every target book needs a sleeve.", nameof(request));
            var id = book.SleeveId.Trim();
            if (!ids.Add(id))
                throw new ArgumentException($"Sleeve '{id}' has more than one target book.", nameof(request));
            if (book.Capital < 0m)
                throw new ArgumentException($"Sleeve '{id}' has negative capital.", nameof(request));

            var targets = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var target in book.Targets ?? [])
            {
                if (target is null || string.IsNullOrWhiteSpace(target.Symbol))
                    throw new ArgumentException($"Sleeve '{id}' has a target without a symbol.", nameof(request));
                var symbol = Normalize(target.Symbol);
                if (target.Weight == 0m)
                    throw new ArgumentException($"Sleeve '{id}' targets {symbol} at a weight of 0; leave the symbol out instead.", nameof(request));
                if (target.Weight < 0m && !policy.AllowShort)
                    throw new ArgumentException($"Sleeve '{id}' targets a short in {symbol} and the policy does not allow shorts.", nameof(request));
                if (!targets.TryAdd(symbol, target.Weight))
                    throw new ArgumentException($"Sleeve '{id}' targets {symbol} more than once.", nameof(request));
            }
            var gross = targets.Values.Sum(static value => Math.Abs(value));
            if (gross > 1m)
                throw new ArgumentException($"Sleeve '{id}' targets {Text(gross * 100m)}% of its capital. Weights above 100% need financing terms this plan does not model.", nameof(request));
            sleeves.Add(new Sleeve(id, book.Capital, targets));
        }
        if (sleeves.Count == 0)
            throw new ArgumentException("A rebalance plan needs at least one sleeve.", nameof(request));
        if (sleeves.Count > MaximumSleeves)
            throw new ArgumentException($"A rebalance plan covers at most {MaximumSleeves} sleeves.", nameof(request));
        return sleeves;
    }

    private static Dictionary<string, decimal> ReadHoldings(SleeveRebalancePlanRequest request)
    {
        var held = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var holding in request.Holdings ?? [])
        {
            if (holding is null || string.IsNullOrWhiteSpace(holding.Symbol))
                throw new ArgumentException("Every holding needs a symbol.", nameof(request));
            var symbol = Normalize(holding.Symbol);
            if (holding.Quantity == 0m)
                continue;
            if (!held.TryAdd(symbol, holding.Quantity))
                throw new ArgumentException($"{symbol} is held more than once; supply one net quantity per symbol.", nameof(request));
        }
        return held;
    }

    private static Dictionary<string, SleeveRebalancePrice> ReadPrices(SleeveRebalancePlanRequest request)
    {
        var prices = new Dictionary<string, SleeveRebalancePrice>(StringComparer.Ordinal);
        foreach (var price in request.Prices ?? [])
        {
            if (price is null || string.IsNullOrWhiteSpace(price.Symbol))
                throw new ArgumentException("Every price needs a symbol.", nameof(request));
            var symbol = Normalize(price.Symbol);
            if (price.Price <= 0m)
                throw new ArgumentException($"The price of {symbol} must be positive. Leave a symbol out when its price is not known.", nameof(request));
            if (!prices.TryAdd(symbol, price))
                throw new ArgumentException($"{symbol} has more than one price.", nameof(request));
        }
        return prices;
    }

    private static List<WorkingOrder> ReadWorkingOrders(SleeveRebalancePlanRequest request)
    {
        var orders = new List<WorkingOrder>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var order in request.WorkingOrders ?? [])
        {
            if (order is null || string.IsNullOrWhiteSpace(order.OrderId) || string.IsNullOrWhiteSpace(order.Symbol))
                throw new ArgumentException("Every working order needs an identifier and a symbol.", nameof(request));
            var id = order.OrderId.Trim();
            if (!ids.Add(id))
                throw new ArgumentException($"Working order '{id}' appears more than once and would be counted twice.", nameof(request));
            if (!Enum.IsDefined(order.Side))
                throw new ArgumentException($"Working order '{id}' has an unrecognized side.", nameof(request));
            if (order.RemainingQuantity <= 0m)
                throw new ArgumentException($"Working order '{id}' must have a positive remaining quantity.", nameof(request));
            if (order.LimitPrice is <= 0m)
                throw new ArgumentException($"Working order '{id}' has a limit price that is not positive.", nameof(request));
            orders.Add(new WorkingOrder(id, Normalize(order.Symbol), order.Side, order.RemainingQuantity, order.LimitPrice));
        }
        return orders;
    }

    private static string Normalize(string symbol) => symbol.Trim().ToUpperInvariant();

    private static string Text(decimal value) => (value / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    private sealed record Sleeve(string SleeveId, decimal Capital, Dictionary<string, decimal> Targets);

    private sealed record WorkingOrder(string OrderId, string Symbol, SleeveRebalanceSide Side, decimal RemainingQuantity, decimal? LimitPrice);

    private sealed class LineDraft(string symbol, decimal heldQuantity, decimal workingBuy, decimal workingSell)
    {
        public string Symbol { get; } = symbol;
        public decimal HeldQuantity { get; } = heldQuantity;
        public decimal WorkingBuyQuantity { get; } = workingBuy;
        public decimal WorkingSellQuantity { get; } = workingSell;
        public SleeveRebalanceLineStatus Status { get; set; }
        public decimal? Price { get; set; }
        public decimal? TargetQuantity { get; set; }
        public decimal? OffsetQuantity { get; set; }
        public SleeveRebalanceSide? Side { get; set; }
        public decimal? ProposedQuantity { get; set; }
        public decimal? ProposedNotional { get; set; }
        public decimal? FundedQuantity { get; set; }
        public decimal? EstimatedCost { get; set; }
        public decimal? TargetWeight { get; set; }
        public bool SleevesOppose { get; set; }
        public IReadOnlyList<SleeveRebalanceContribution> Contributions { get; set; } = [];
        public string Explanation { get; set; } = string.Empty;

        public SleeveRebalanceLine ToLine() => new(Symbol, Status, Price, HeldQuantity, WorkingBuyQuantity, WorkingSellQuantity,
            TargetQuantity, OffsetQuantity, Side, ProposedQuantity, ProposedNotional, FundedQuantity, EstimatedCost, TargetWeight,
            SleevesOppose, Contributions, Explanation);
    }
}
