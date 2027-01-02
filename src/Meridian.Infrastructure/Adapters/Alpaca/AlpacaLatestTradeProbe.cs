using System.Text.Json;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>
/// Checks the required fields of Alpaca's single-symbol latest-trade response.
/// A provider may answer with an old trade while the market is closed or quiet.
/// </summary>
public static class AlpacaLatestTradeProbe
{
    public const string SipEndpoint = "https://data.alpaca.markets/v2/stocks/AAPL/trades/latest?feed=sip";

    /// <summary>Validate a duplicate-free response to the fixed SIP REST probe.</summary>
    public static bool IsAnswer(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Any(field => IsFailureField(field.Name, field.Value)) ||
            root.TryGetProperty("feed", out _) && Text(root, "feed") != "sip" ||
            Text(root, "symbol") != "AAPL" || !root.TryGetProperty("trade", out var trade) ||
            trade.ValueKind != JsonValueKind.Object || !AlpacaObservationTime.TryRead(trade, out var time, out _))
            return false;

        // Check the source clock independently of the elapsed time since the last print.
        if (ProviderDataQualityValidator.ValidateObservationClock(
                "alpaca", "AAPL", time, ProviderValidationProfile.Default, enforceLatency: false).Count != 0)
            return false;

        if (trade.TryGetProperty("u", out _) && Text(trade, "u") != "corrected")
            return false;
        var tape = Text(trade, "z");
        if (tape is not ("A" or "B" or "C" or "N" or "O") ||
            !trade.TryGetProperty("c", out var conditions) || conditions.ValueKind != JsonValueKind.Array)
            return false;

        return trade.TryGetProperty("i", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetUInt64(out _) &&
            trade.TryGetProperty("s", out var size) && size.ValueKind == JsonValueKind.Number &&
            size.TryGetUInt32(out var shares) && shares > 0 &&
            trade.TryGetProperty("p", out var price) && price.ValueKind == JsonValueKind.Number &&
            price.TryGetDecimal(out var value) && value > 0 &&
            Text(trade, "x") is { Length: 1 } exchange && char.IsAsciiLetterOrDigit(exchange[0]) &&
            CanSetLatestPrice(conditions, tape);
    }

    internal static bool IsFailureField(string name, JsonElement value)
        => name is "error" or "errors" or "code" or "message" ||
            name == "status" && (value.ValueKind != JsonValueKind.String || !value.ValueEquals("OK"));

    internal static bool CanSetLatestPrice(JsonElement conditions, string tape)
        => conditions.ValueKind == JsonValueKind.Array &&
            conditions.EnumerateArray().All(flag => CanUpdatePrice(flag, tape));

    // See https://docs.alpaca.markets/us/docs/market-data-faq#how-are-bars-aggregated
    // The latest-trade endpoint excludes conditions that cannot update a minute price.
    // 'B' is a bunched trade on UTP and an average-price print on the other listing tapes.
    // This check applies only to that endpoint. Retain odd lots and notices on the trade tape.
    private static bool CanUpdatePrice(JsonElement flag, string tape)
        => flag.ValueKind == JsonValueKind.String && flag.GetString() switch
        {
            " " or "E" => tape is "A" or "B",
            "@" => tape is "C" or "O",
            "A" or "B" or "D" or "Y" => tape == "C",
            "T" => tape is "A" or "B" or "C" or "O",
            "F" or "K" or "L" or "O" or "X" or "5" or "6" => tape is "A" or "B" or "C",
            _ => false
        };

    private static string? Text(JsonElement row, string field)
        => row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
