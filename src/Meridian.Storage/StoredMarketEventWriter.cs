using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;

namespace Meridian.Storage;

internal static class StoredMarketEventWriter
{
    private static readonly Lazy<JsonTypeInfo<MarketEvent>> SourceFields = new(CreateSourceFields);

    internal static string Serialize(MarketEvent item, JsonSerializerOptions? options = null)
    {
        try
        {
            return options is null
                ? JsonSerializer.Serialize(item, MarketDataJsonContext.Default.MarketEvent)
                : JsonSerializer.Serialize(item, options);
        }
        catch (OverflowException) when (item.Payload is HistoricalBar)
        {
            // The source prices and quantity still fit individually. Only the
            // calculated fields are optional and can be derived by readers.
            return JsonSerializer.Serialize(item, SourceFields.Value);
        }
    }

    internal static void WriteTo(Utf8JsonWriter writer, MarketEvent item, JsonSerializerOptions? options = null)
    {
        // A writer may already own part of the next record on failure. Select
        // the contract before emitting any bytes, including on the replay spool.
        if (item.Payload is HistoricalBar bar && OverflowsDerivedField(bar))
            JsonSerializer.Serialize(writer, item, SourceFields.Value);
        else if (options is null)
            HighPerformanceJson.WriteTo(writer, item);
        else
            JsonSerializer.Serialize(writer, item, options);
    }

    private static bool OverflowsDerivedField(HistoricalBar bar)
    {
        try
        {
            _ = bar.ChangePercent;
            _ = bar.TypicalPrice;
            _ = bar.Notional;
            return false;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    private static JsonTypeInfo<MarketEvent> CreateSourceFields()
    {
        var options = new JsonSerializerOptions(MarketDataJsonContext.Default.Options)
        {
            // Select metadata serialization even for the envelope. The generated
            // fast writer delegates its payload to the unmodified default context.
            Encoder = JavaScriptEncoder.Default,
            TypeInfoResolver = MarketDataJsonContext.Default.WithAddedModifier(static info =>
            {
                if (info.Type != typeof(HistoricalBar))
                    return;

                for (var i = info.Properties.Count - 1; i >= 0; i--)
                {
                    if (info.Properties[i].Name is "changePercent" or "typicalPrice" or "notional")
                        info.Properties.RemoveAt(i);
                }
            })
        };
        options.MakeReadOnly();
        return (JsonTypeInfo<MarketEvent>)options.GetTypeInfo(typeof(MarketEvent));
    }
}
