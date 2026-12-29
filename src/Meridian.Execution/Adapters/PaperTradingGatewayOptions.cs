namespace Meridian.Execution.Adapters;

/// <summary>
/// Configuration options for <see cref="PaperTradingGateway"/>.
/// Bind from <c>appsettings.json</c> using the <see cref="SectionKey"/> section.
/// </summary>
public sealed class PaperTradingGatewayOptions
{
    /// <summary>Configuration section key for <c>IOptions</c> binding.</summary>
    public const string SectionKey = "PaperTrading:Gateway";

    /// <summary>
    /// Share each displayed BBO across native orders, allowing partial executions.
    /// Feed sizes must be in order units. Mutually exclusive with RequireDisplayedMarketSize.
    /// </summary>
    public bool ShareDisplayedLiquidity { get; set; }

    /// <summary>
    /// For feeds reporting size in order units, require a two-sided, uncrossed quote
    /// covering each native market ticket. This per-ticket check does not reserve depth.
    /// </summary>
    public bool RequireDisplayedMarketSize { get; set; }

    /// <summary>
    /// Whether market-style orders may fill at <see cref="ScaffoldMarketFillPrice"/> when no
    /// live feed price is available. Off by default: a fabricated fill price produces
    /// plausible-looking but meaningless paper P&amp;L, so the gateways fail closed and reject
    /// priceless market orders unless this is explicitly enabled.
    /// </summary>
    public bool AllowScaffoldMarketFills { get; set; }

    /// <summary>
    /// Notional fill price used for market-style orders when no live feed price is available
    /// and <see cref="AllowScaffoldMarketFills"/> is enabled. Every fill priced from this
    /// value produces meaningless paper P&amp;L, and the gateway logs a warning the first
    /// time it is used.
    /// </summary>
    public decimal ScaffoldMarketFillPrice { get; set; } = 1m;

    /// <summary>
    /// Maximum age, in seconds, of a quote or trade print that may still price, trigger, or
    /// fill a paper order. Unset (the default) applies no freshness window: orders match
    /// against the feed cache as it is, however old. When set, a market order whose only tick
    /// data is older than this is rejected, resting orders do not fill or trigger off it, and
    /// scaffold pricing does not stand in for it. Bar-only symbols are unaffected. Must be
    /// positive when set. See <see cref="PaperMatching.PaperObservationFreshnessPolicy"/>.
    /// </summary>
    public int? MaxObservationAgeSeconds { get; set; }

    /// <summary>
    /// Reject face-value bond fills unless shared analytics supplies reconciled clean/dirty
    /// prices and purchased accrued interest for the exact security and settlement date.
    /// Opt in for supported bond demonstrations; unset preserves legacy clean-only fallback.
    /// This does not enable canonical bond accounting or change short-sale entitlement rules.
    /// </summary>
    public bool RequireBondAccruedInterest { get; set; }
}
