using Meridian.Execution.Sdk;

namespace Meridian.Risk;

/// <summary>
/// Gross market exposure for a single symbol across the aggregated portfolio.
/// </summary>
/// <param name="Symbol">Ticker symbol.</param>
/// <param name="GrossExposure">Sum of absolute position market values for the symbol.</param>
/// <param name="NetQuantity">Signed net quantity across all contributing runs.</param>
/// <param name="ReferencePrice">Best-available per-share reference price (weighted average cost until live marks flow).</param>
/// <param name="NetNotional">Signed net notional (negative when net short); zero when unknown.</param>
/// <param name="AccountNetNotional">
/// Signed net notional per contributing account/run key. Direction-aware projections need
/// to know which contribution an order actually changes: with a long book in one account
/// and a short book in another, the aggregate net says nothing about whether a given
/// order increases or decreases exposure. Empty when attribution is unavailable.
/// </param>
public sealed record SymbolExposure(
    string Symbol,
    decimal GrossExposure,
    decimal NetQuantity,
    decimal ReferencePrice,
    decimal NetNotional = 0m,
    IReadOnlyDictionary<string, decimal>? AccountNetNotional = null)
{
    /// <summary>
    /// Signed exposure the order's own account carries, for direction-aware projection.
    /// A single contributing account means the aggregate net is that account's net, so the
    /// projection is exact. With several contributing accounts the order's own account must
    /// be identified; when it cannot be, this returns <see langword="null"/> and callers
    /// fall back to the additive worst case rather than assuming a netting that may be wrong.
    /// </summary>
    public decimal? ResolveSignedExposureFor(Guid? fundAccountId)
    {
        if (fundAccountId is { } accountId)
        {
            // An exact match is the order's own book.
            if (AccountNetNotional is not null &&
                AccountNetNotional.TryGetValue(accountId.ToString("D"), out var accountNet))
            {
                return accountNet;
            }

            // No exact match means this fund has no attributed position in the symbol. A
            // single unattributed account is NOT a safe stand-in for it: fills through a
            // shared execution book land under one non-Guid id regardless of owner, so
            // treating that book as this fund's position would let a flat Fund B sell
            // $100k "against" Fund A's $100k long and project near-zero gross instead of
            // the real $200k across the two. Fall back to the additive worst case.
            return null;
        }

        // Unscoped order: the aggregate is exact only when a single account contributes.
        return AccountNetNotional is not { Count: > 1 } ? NetNotional : null;
    }
}

/// <summary>
/// Point-in-time exposure snapshot of the aggregated portfolio, consumed by the
/// portfolio-aware pre-trade rules (gross exposure, concentration, order notional).
/// </summary>
/// <param name="GrossExposure">Portfolio-wide gross exposure (long plus absolute short market value).</param>
/// <param name="NetExposure">Long market value minus short market value.</param>
/// <param name="PortfolioValue">Total portfolio value (cash plus positions) when known; zero otherwise.</param>
/// <param name="SymbolExposures">Per-symbol exposure keyed case-insensitively by symbol.</param>
/// <param name="AsOf">UTC timestamp of the snapshot.</param>
public sealed record PortfolioExposureSnapshot(
    decimal GrossExposure,
    decimal NetExposure,
    decimal PortfolioValue,
    IReadOnlyDictionary<string, SymbolExposure> SymbolExposures,
    DateTimeOffset AsOf)
{
    public bool IsBrokerageSnapshot { get; init; }
    public bool IsComplete { get; init; } = true;
    public Guid? FundAccountId { get; init; }
    public decimal? Cash { get; init; }
    public decimal? BuyingPower { get; init; }
    public string? Currency { get; init; }
    public IReadOnlyDictionary<string, decimal> BrokerHeldQuantities { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, decimal> BrokerAvailableCoveredSaleQuantities { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Coverage each working sell holds, keyed by order ID: the held shares it reserves out of
    /// <see cref="BrokerAvailableCoveredSaleQuantities"/> plus the shares it has already sold. An
    /// amendment of that order carries its full quantity, fills included, so it adds this credit back.
    /// </summary>
    public IReadOnlyDictionary<string, decimal> BrokerWorkingSellCoverageByOrderId { get; init; } =
        new Dictionary<string, decimal>(StringComparer.Ordinal);
    public IReadOnlyList<string> BlockingReasons { get; init; } = [];

    /// <summary>
    /// Account permissions reported by the broker for a brokerage snapshot; null when the latest
    /// snapshot carried no account evidence.
    /// </summary>
    public BrokerageAccountEntitlements? Entitlements { get; init; }

    /// <summary>Snapshot representing an empty (or unavailable) portfolio.</summary>
    public static PortfolioExposureSnapshot Empty { get; } = new(
        GrossExposure: 0m,
        NetExposure: 0m,
        PortfolioValue: 0m,
        SymbolExposures: new Dictionary<string, SymbolExposure>(StringComparer.OrdinalIgnoreCase),
        AsOf: DateTimeOffset.MinValue);

    /// <summary>Returns the exposure entry for <paramref name="symbol"/>, or a zero entry when the symbol is flat.</summary>
    public SymbolExposure GetSymbolExposure(string symbol) =>
        SymbolExposures.TryGetValue(symbol, out var exposure)
            ? exposure
            : new SymbolExposure(symbol, 0m, 0m, 0m);
}

/// <summary>
/// Supplies the live aggregated-portfolio exposure snapshot to portfolio-aware risk rules.
/// Implementations must be cheap enough to call on every pre-trade evaluation and must
/// never throw for an empty portfolio — return <see cref="PortfolioExposureSnapshot.Empty"/> instead.
/// </summary>
public interface IPortfolioExposureProvider
{
    /// <summary>Builds a point-in-time exposure snapshot of the aggregated portfolio.</summary>
    PortfolioExposureSnapshot GetSnapshot();

    /// <summary>
    /// Best-available reference price for <paramref name="symbol"/> even when the portfolio
    /// is flat in it — a live quote mid or last trade. Without this, a market order in a
    /// never-held symbol resolves to no measurable notional and every notional-based rule
    /// approves it unmeasured, while the gateway can still price and execute it.
    /// Implementations without a market-data feed return <see langword="null"/>.
    /// </summary>
    decimal? TryGetReferencePrice(string symbol) => null;

    /// <summary>
    /// Reference price for <b>valuing</b> an order about to route on <paramref name="side"/>. A
    /// midpoint is the right mark for a position already held, but it is not what an
    /// order pays: with a bid of $1 and an ask of $100, a market buy valued at the $50.50
    /// mid measures roughly half of what it will actually route. Implementations that can
    /// see the touch return the executable side of the book; the default falls back to the
    /// symbol mark.
    /// <para>
    /// <b>Deliberately conservative, and therefore not a touch price.</b> An implementation may
    /// return the larger of mark and touch so a sell never under-measures the short it creates —
    /// which on a normal book means it returns the <i>midpoint</i> for a sell, not the bid. That
    /// is correct for notional, exposure, and concentration ceilings, and wrong for any control
    /// that compares an operator's price against the market. Those use
    /// <see cref="TryGetTouchPrice"/>.
    /// </para>
    /// </summary>
    decimal? TryGetExecutablePrice(string symbol, OrderSide side) => TryGetReferencePrice(symbol);

    /// <summary>
    /// The price this order would actually cross at — the ask for a buy, the bid for a sell —
    /// with no conservatism applied in either direction.
    /// <para>
    /// Separate from <see cref="TryGetExecutablePrice"/> because the two want opposite things. A
    /// sizing control must never under-measure, so it takes the larger of mark and touch. A
    /// <i>price</i> control must compare against what the order can actually trade at: measuring a
    /// sell limit against the midpoint makes an ordinary marketable sell at the bid look like it
    /// is priced through the market by half the spread, which on a wide book rejects a perfectly
    /// normal order. Implementations without a two-sided book fall back to the executable price.
    /// </para>
    /// </summary>
    decimal? TryGetTouchPrice(string symbol, OrderSide side) => TryGetExecutablePrice(symbol, side);

    /// <summary>
    /// The most recent trade print for <paramref name="symbol"/>, or <see langword="null"/> when
    /// none is current. Distinct from every quote-derived accessor above: a print is what the
    /// market <i>did</i>, not what it is showing.
    /// </summary>
    decimal? TryGetLastTradePrice(string symbol) => null;

    /// <summary>
    /// The most recent completed bar's close for <paramref name="symbol"/>, or
    /// <see langword="null"/> when none is current. Sits between the print and the quote in
    /// <see cref="TryGetTriggerReferencePrice"/> because that is where the matcher puts it: on a
    /// bar-driven session there is no print to prefer, and the close is what fires a stop.
    /// Implementations without a bar feed return <see langword="null"/>, which degrades the
    /// precedence exactly as the matcher's own does when no bar is present.
    /// </summary>
    decimal? TryGetBarClosePrice(string symbol) => null;

    /// <summary>
    /// The reference a <b>stop trigger</b> is measured against, resolved in the same order the
    /// matcher resolves it: last trade, then bar close, then the crossing side.
    /// <para>
    /// The <i>precedence</i> is the point, not just the sources.
    /// <see cref="Meridian.Execution.PaperMatching.PaperOrderMatchingPolicy"/> fires a stop off
    /// <c>LastTradePrice ?? BarClose</c> and reaches for the touch only when neither exists.
    /// Anything that checks the quote earlier disagrees with it whenever the two differ, and it
    /// does so in both directions: with a 100/120 quote and the last trade at 100, a buy stop at
    /// 105 is resting but reads 4.5% crossed against the 110 midpoint and worse against the 120
    /// ask — a false rejection; while a buy stop above the ask but below the last trade looks
    /// correctly placed as the matcher fires it — a false approval, and an unbounded market order.
    /// </para>
    /// <para>
    /// The bar close earns its place for the same reason: on a bar-driven session there is no
    /// print, and skipping to the quote reproduces the false approval in different clothing — no
    /// print, a 130 close, a 100 ask, and a buy stop at 125 reads as resting while the matcher
    /// triggers it. All three legs, in this order, or the control and the engine disagree
    /// somewhere.
    /// </para>
    /// <para>
    /// This deliberately differs from <see cref="TryGetTouchPrice"/>, which is what a <i>limit</i>
    /// is measured against — a limit trades at the touch, so for a limit the touch is not a
    /// fallback but the answer.
    /// </para>
    /// </summary>
    decimal? TryGetTriggerReferencePrice(string symbol, OrderSide side) =>
        TryGetLastTradePrice(symbol)
        ?? TryGetBarClosePrice(symbol)
        ?? TryGetTouchPrice(symbol, side);
}

/// <summary>Implemented by providers that carry distinct live brokerage account books.</summary>
public interface IAccountScopedPortfolioExposureProvider : IPortfolioExposureProvider
{
    PortfolioExposureSnapshot GetSnapshot(Guid? fundAccountId);
}

/// <summary>
/// Resolves account-scoped exposure when supported and otherwise uses the provider aggregate snapshot.
/// </summary>
public static class PortfolioExposureProviderExtensions
{
    /// <summary>Legacy paper providers retain their existing aggregate behavior.</summary>
    public static PortfolioExposureSnapshot GetSnapshot(this IPortfolioExposureProvider provider, Guid? fundAccountId) =>
        provider is IAccountScopedPortfolioExposureProvider scoped
            ? scoped.GetSnapshot(fundAccountId)
            : provider.GetSnapshot();
}

/// <summary>
/// Broker-reported account permissions used by pre-trade entitlement checks. Null values mean the
/// broker did not report the permission; they are unknown, never "allowed" and never "denied".
/// </summary>
/// <param name="AsOf">When the broker observed the account.</param>
/// <param name="IsFresh">False when the observation is older than the live-sync freshness window.</param>
/// <param name="IsLiveAccount">True for a live (real-money) account; false only when the broker reported paper.</param>
/// <param name="EffectiveOptionsLevel">
/// The options level the account can trade at now: the lower of the broker's approved level and its
/// configured trading level when both are reported (Alpaca's <c>options_trading_level</c>), else
/// whichever is reported.
/// </param>
public sealed record BrokerageAccountEntitlements(
    DateTimeOffset AsOf,
    bool IsFresh,
    bool IsLiveAccount,
    Meridian.Execution.Sdk.BrokerageMarginRegime MarginRegime,
    bool? ShortingEnabled,
    int? EffectiveOptionsLevel,
    bool TradingBlocked,
    decimal? Cash,
    decimal? SettledCash);
