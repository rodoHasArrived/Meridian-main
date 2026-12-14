namespace Meridian.Execution.Sdk;

/// <summary>
/// Resolves the position intent a broker gateway will route for an order: the typed
/// <see cref="OrderRequest.PositionIntent"/> first, then the metadata fallback the Alpaca gateway
/// accepts (<c>position_intent</c>, <c>positionIntent</c>, <c>alpaca:position_intent</c>).
/// </summary>
public static class PositionIntentMetadata
{
    /// <summary>Metadata keys carrying a position intent, in precedence order.</summary>
    public static IReadOnlyList<string> Keys { get; } = ["position_intent", "positionIntent", "alpaca:position_intent"];

    /// <summary>
    /// The effective position intent, or <see langword="null"/> when none is stated or the metadata
    /// value is not a recognized intent.
    /// </summary>
    public static PositionIntent? Resolve(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.PositionIntent ?? TryRead(request.Metadata);
    }

    /// <summary>Reads a position intent from metadata, matching keys case-insensitively as the gateway does.</summary>
    public static PositionIntent? TryRead(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
            return null;

        foreach (var key in Keys)
        {
            foreach (var (candidateKey, candidateValue) in metadata)
            {
                if (!string.Equals(candidateKey, key, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(candidateValue))
                    continue;

                return candidateValue.Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant() switch
                {
                    "buytoopen" => PositionIntent.BuyToOpen,
                    "buytoclose" => PositionIntent.BuyToClose,
                    "selltoopen" => PositionIntent.SellToOpen,
                    "selltoclose" => PositionIntent.SellToClose,
                    _ => null
                };
            }
        }

        return null;
    }
}
