using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

using ContractPayload = Meridian.Contracts.Domain.Events.MarketEventPayload;

namespace Meridian.DataIntegration.Canonicalization;

/// <summary>
/// Default canonicalization implementation that resolves symbols, maps condition codes,
/// and normalizes venue identifiers using in-memory lookup tables.
/// Follows the <c>with</c> expression pattern established by <see cref="Domain.Events.MarketEvent.StampReceiveTime"/>.
/// </summary>
public sealed class EventCanonicalizer : IEventCanonicalizer
{
    private readonly ICanonicalSymbolRegistry _symbols;
    private readonly ConditionCodeMapper _conditions;
    private readonly VenueMicMapper _venues;
    private readonly ICanonicalSecurityIdLookup? _securityIdLookup;

    /// <summary>The stamp shared by newly enriched observations and runtime metrics.</summary>
    public byte Version { get; }

    public EventCanonicalizer(
        ICanonicalSymbolRegistry symbols,
        ConditionCodeMapper conditions,
        VenueMicMapper venues,
        byte version = 1,
        ICanonicalSecurityIdLookup? securityIdLookup = null)
    {
        _symbols = symbols ?? throw new ArgumentNullException(nameof(symbols));
        _conditions = conditions ?? throw new ArgumentNullException(nameof(conditions));
        _venues = venues ?? throw new ArgumentNullException(nameof(venues));
        Version = CanonicalMappingTables.ResolveVersion(conditions, venues, version);
        _securityIdLookup = securityIdLookup;
    }

    /// <inheritdoc />
    public MarketEvent Canonicalize(MarketEvent raw, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(raw);

        // Skip heartbeats and already-canonicalized events
        if (raw.Type == MarketEventType.Heartbeat || raw.CanonicalizationVersion > 0)
            return raw;

        // Symbol resolution: use provider-aware resolution first, fall back to generic
        var providerCanonical = _symbols.TryResolve(raw.Symbol, raw.Source);
        var canonicalSymbol = string.IsNullOrWhiteSpace(providerCanonical)
            ? _symbols.ResolveToCanonical(raw.Symbol)
            : providerCanonical;

        // Security Master cross-reference: tag with security_id from the seed lookup
        // (cache hit only — no DB round-trip on the hot path).
        var securityId = canonicalSymbol is not null
            ? _securityIdLookup?.TryGetSecurityId(canonicalSymbol)
            : null;

        // Venue normalization
        // Matched pre-v4 tables can be replayed at their original stamp.
        // Those builds used the provider alone, even when a row carried a feed or tape.
        var feedAware = Version >= 4;
        var useStockCodes = !feedAware || raw.Payload is not Trade print || HasStockCodes(raw.Source, print.Origin);
        var canonicalVenue = raw.Payload switch
        {
            Trade { Origin: { } origin } execution when (feedAware
                ? origin.ResolveOffExchange(raw.Source, execution.Venue)
                : origin.IsOffExchange) is true => null,
            Trade { Origin.Exchange: { } reference } => reference.Type == "exchange" ? reference.Mic : null,
            Trade execution when feedAware => useStockCodes
                ? _venues.TryMapVenue(execution.Venue, raw.Source, execution.Origin?.Feed) : null,
            BboQuotePayload { Origin: { } legacy } when !feedAware => legacy.BidExchange?.Mic == legacy.AskExchange?.Mic
                ? legacy.BidExchange?.Mic : null,
            BboQuotePayload { Origin: { } origin } quote => SharedQuoteVenue(raw.Source, quote, origin),
            // A rolling window may span several venues. Its raw venue describes the triggering trade.
            OrderFlowStatistics when feedAware && IsMultiMarketProvider(raw.Source) => null,
            _ => _venues.TryMapVenue(ExtractVenue(raw.Payload), raw.Source)
        };

        var result = raw with
        {
            CanonicalSymbol = canonicalSymbol,
            SecurityId = securityId,
            CanonicalVenue = canonicalVenue,
            CanonicalizationVersion = Version,
            Tier = raw.Tier < MarketEventTier.Enriched ? MarketEventTier.Enriched : raw.Tier
        };

        // Condition code mapping: apply for Trade payloads that carry raw conditions.
        if (useStockCodes && raw.Payload is Trade trade && trade.RawConditions is { Length: > 0 })
        {
            var (canonical, _) = _conditions.MapConditions(raw.Source, trade.RawConditions, feedAware ? trade.Origin?.Tape : null);
            result = result with { Payload = trade with { CanonicalConditions = canonical } };
        }

        return result;
    }

    private string? SharedQuoteVenue(string provider, BboQuotePayload quote, QuoteOrigin origin)
    {
        if (!quote.HasBid || !quote.HasAsk)
            return null;

        if (origin.BidExchange is not null || origin.AskExchange is not null)
        {
            // A provider reference wins over any fallback table, including an unresolved ID.
            return origin.BidExchange is { Type: "exchange", Mic: { } mic }
                && origin.AskExchange is { Type: "exchange" } ask && ask.Mic == mic ? mic : null;
        }

        if (!string.Equals(provider, MarketDataSources.Alpaca, StringComparison.OrdinalIgnoreCase))
            return null;
        var bid = _venues.TryMapVenue(origin.BidExchangeCode, provider, origin.Feed);
        return bid is not null && bid == _venues.TryMapVenue(origin.AskExchangeCode, provider, origin.Feed)
            ? bid : null;
    }

    private static bool IsMultiMarketProvider(string provider) =>
        string.Equals(provider, MarketDataSources.Alpaca, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, MarketDataSources.Polygon, StringComparison.OrdinalIgnoreCase);

    // Older trade rows predate feed provenance. Keep their provider-level lookup.
    // Explicit option and crypto feeds use different alphabets for the same codes.
    private static bool HasStockCodes(string provider, TradeOrigin? origin)
    {
        if (origin is null)
            return true;
        if (string.Equals(provider, MarketDataSources.Alpaca, StringComparison.OrdinalIgnoreCase))
            return UsEquityTradeDate.IsAlpacaStockFeed(origin.Feed);
        if (string.Equals(provider, MarketDataSources.Polygon, StringComparison.OrdinalIgnoreCase))
            return origin.Feed is "stocks" or "stocks:live" or "stocks:delayed" or "stocks:rest";
        return true;
    }

    /// <summary>
    /// Extracts the venue string from a market event payload, if present.
    /// </summary>
    private static string? ExtractVenue(ContractPayload payload) => payload switch
    {
        Trade trade => trade.Venue,
        BboQuotePayload bbo => bbo.Venue,
        LOBSnapshot lob => lob.Venue,
        L2SnapshotPayload l2 => l2.Venue,
        OrderFlowStatistics ofs => ofs.Venue,
        IntegrityEvent integrity => integrity.Venue,
        _ => null
    };
}
