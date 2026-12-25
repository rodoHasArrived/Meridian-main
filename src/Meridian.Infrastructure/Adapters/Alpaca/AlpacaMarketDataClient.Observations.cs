using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using AggregateTimeframe = Meridian.Domain.Models.AggregateTimeframe;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public partial class AlpacaMarketDataClient
{
    // Control messages have already been examined as one complete frame. Data
    // admission cannot complete, fault or cancel a pending subscription waiter.
    private void AdmitElement(JsonElement element, bool admitted)
    {
        string? kind = null;
        string? symbol = null;
        try
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            if (element.TryGetProperty("T", out var type))
            {
                kind = type.GetString();
                if (kind is not ("success" or "error" or "subscription") &&
                    (!admitted || _canPublish?.Invoke() == false))
                {
                    _tradeCollector.RecordUncommitted(MarketDataSources.Alpaca,
                        element.TryGetProperty("S", out var ticker) && ticker.ValueKind == JsonValueKind.String ? ticker.GetString() : null,
                        element.GetRawText());
                    return;
                }
                if (ProviderId == "alpaca" && kind is "t" or "q" or "c" or "x" or "b" or "u" or "d")
                {
                    symbol = RequiredText(element, "S");
                    var time = SourceTime(element);
                    if (time == default || time > DateTimeOffset.UtcNow.AddMinutes(5))
                        throw new JsonException();
                    if (kind == "t")
                    {
                        // Without the native ID this equity print could survive a cancel
                        // on disk but disappear from the next live session rebuild.
                        if (element.GetProperty("i").GetInt64() <= 0)
                            throw new JsonException();
                        if (element.TryGetProperty("c", out var conditions) && (conditions.ValueKind != JsonValueKind.Array ||
                            conditions.EnumerateArray().Any(c => c.ValueKind != JsonValueKind.String)))
                            throw new JsonException();
                        if (element.TryGetProperty("z", out _))
                            _ = RequiredText(element, "z");
                        if (element.TryGetProperty("x", out _))
                            _ = RequiredText(element, "x");
                    }
                    if (kind == "t" && (element.GetProperty("p").GetDecimal() <= 0 || element.GetProperty("s").GetInt64() <= 0))
                        throw new JsonException();
                    if (kind == "q" && (element.GetProperty("bp").GetDecimal() < 0 || element.GetProperty("ap").GetDecimal() < 0 ||
                        element.GetProperty("ap").GetDecimal() > 0 && element.GetProperty("bp").GetDecimal() > element.GetProperty("ap").GetDecimal() ||
                        element.GetProperty("bs").GetInt64() < 0 || element.GetProperty("as").GetInt64() < 0))
                        throw new JsonException();
                }
            }
            HandleMessage(element);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or
            ArgumentException or KeyNotFoundException or OverflowException)
        {
            RecordParseFailure();
            var safeKind = kind is "t" or "q" or "c" or "x" or "b" or "u" or "d" ? kind : "unknown";
            Log.Warning("Rejected Alpaca {Kind} element ({Reason}). Coverage uncertain", safeKind, error.GetType().Name);
            _tradeCollector.RejectObservation(MarketDataSources.Alpaca, safeKind, symbol);
        }
    }

    private static string RequiredText(JsonElement message, string key)
    {
        var text = message.GetProperty(key).GetString();
        return !string.IsNullOrWhiteSpace(text) && text.Length <= 50 && !text.Any(char.IsControl) && !text.Contains('|')
            ? text : throw new JsonException("Invalid source identifier.");
    }

    private static DateTimeOffset SourceTime(JsonElement message) =>
        message.GetProperty("t").GetDateTimeOffset();

    private void HandleAmendment(JsonElement message, string kind)
    {
        var time = SourceTime(message);
        var symbol = RequiredText(message, "S");
        var venue = RequiredText(message, "x");
        var tape = message.TryGetProperty("z", out _) ? RequiredText(message, "z") : null;
        var correction = kind == "c";
        var original = message.GetProperty(correction ? "oi" : "i").GetInt64();
        var price = message.GetProperty(correction ? "op" : "p").GetDecimal();
        var size = message.GetProperty(correction ? "os" : "s").GetInt64();
        var action = correction ? "correction" : RequiredText(message, "a");
        long? replacement = correction ? message.GetProperty("ci").GetInt64() : null;
        decimal? newPrice = correction ? message.GetProperty("cp").GetDecimal() : null;
        long? newSize = correction ? message.GetProperty("cs").GetInt64() : null;
        if (price <= 0 || size <= 0 || original <= 0 || replacement <= 0 || replacement == original ||
            newPrice <= 0 || newSize <= 0 || !correction && action is not ("C" or "E") ||
            time == default || time > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new JsonException("Invalid trade amendment.");

        static string[]? Conditions(JsonElement row, string key) => row.TryGetProperty(key, out var conditions)
            ? conditions.EnumerateArray().Select(c => c.GetString() ?? throw new JsonException()).ToArray() : null;

        var amendment = new TradeAmendment(time, symbol, Options.Feed, UsEquityTradeDate.CalendarDate(time), venue, tape,
            original.ToString(CultureInfo.InvariantCulture), price, size, Conditions(message, "oc"), action,
            replacement?.ToString(CultureInfo.InvariantCulture), newPrice, newSize, Conditions(message, "cc"));
        _tradeCollector.OnAmendment(MarketDataSources.Alpaca, amendment);
    }

    private void HandleBar(JsonElement message, string kind)
    {
        var symbol = RequiredText(message, "S");
        if (!Subscriptions.HasSubscription(symbol, "trades") && !Subscriptions.HasSubscription("*", "trades"))
            return;
        var start = SourceTime(message);
        var daily = kind == "d";
        var end = daily ? start.AddDays(1) : start.AddMinutes(1);
        var bar = new AggregateBar(symbol, start, end,
            message.GetProperty("o").GetDecimal(), message.GetProperty("h").GetDecimal(),
            message.GetProperty("l").GetDecimal(), message.GetProperty("c").GetDecimal(),
            message.GetProperty("v").GetInt64(), message.GetProperty("vw").GetDecimal(),
            message.GetProperty("n").GetInt32(), daily ? AggregateTimeframe.Day : AggregateTimeframe.Minute,
            MarketDataSources.Alpaca)
        { Feed = Options.Feed, IsPartial = daily };
        // A daily update is a partial window. It is observed before the nominal end.
        if (start == default || start > DateTimeOffset.UtcNow.AddMinutes(5) || bar.Vwap < 0 || bar.TradeCount < 0 ||
            !daily && HasBlockingIssues(ProviderDataQualityValidator.ValidateAggregate(ProviderId, bar, profile: _validationProfile)))
            throw new JsonException("Invalid equity bar.");
        _tradeCollector.PublishBar(bar, daily ? start : end);
    }
}
