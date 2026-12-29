using System.Text;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Core.Serialization;

/// <summary>
/// Reads one stored JSONL record as a <see cref="MarketEvent"/>, including the retired form that
/// scheduled backfills used to store: a bare <see cref="HistoricalBar"/> without an event envelope.
/// </summary>
/// <remarks>
/// Files in the retired form stay on disk unchanged; the envelope is added only while reading. A
/// file can hold both forms, because later batches for a date append to it.
/// </remarks>
public static class StoredMarketEventJson
{
    private static readonly string[] BareBarFields =
        ["symbol", "sessionDate", "open", "high", "low", "close", "volume", "source"];
    private static readonly string[] EnvelopeFields = ["timestamp", "type", "payload", "schemaVersion"];

    /// <summary>
    /// Deserializes a stored record. Validation of ordinary events is left to the caller, as with
    /// <see cref="JsonSerializer"/>.
    /// </summary>
    /// <exception cref="JsonException">The record is not JSON, or is a bare bar with invalid values.</exception>
    public static MarketEvent? Deserialize(string line)
    {
        var evt = JsonSerializer.Deserialize<MarketEvent>(line, MarketDataJsonContext.HighPerformanceOptions);
        // A bare bar binds to an event with neither payload nor timestamp, so ordinary records
        // never pay for the second look.
        return evt is { Payload: null } && evt.Timestamp == default && TryReadBareBar(Encoding.UTF8.GetBytes(line), out var bar)
            ? bar
            : evt;
    }

    /// <summary>
    /// Recognises a bare bar strictly: every field the writer always stored is present and no
    /// envelope field is, so a damaged event is never mistaken for one.
    /// </summary>
    /// <exception cref="JsonException">The record has the bare-bar shape but its values are invalid.</exception>
    public static bool TryReadBareBar(ReadOnlyMemory<byte> utf8, out MarketEvent? evt)
    {
        evt = null;
        using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return false;

        var names = document.RootElement.EnumerateObject()
            .Select(static property => property.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!BareBarFields.All(names.Contains) || EnvelopeFields.Any(names.Contains))
            return false;

        HistoricalBar? bar;
        try
        {
            bar = document.RootElement.Deserialize<HistoricalBar>(MarketDataJsonContext.HighPerformanceOptions);
        }
        catch (ArgumentException ex)
        {
            throw new JsonException("Stored bar has invalid values.", ex);
        }

        if (bar is null || bar.SessionDate == default)
            throw new JsonException("Stored bar has no session date.");

        // "composite" names Meridian's aggregator, never the vendor that supplied the bar.
        var source = MarketDataSources.IsMissing(bar.Source) || bar.Source.Equals("composite", StringComparison.OrdinalIgnoreCase)
            ? MarketDataSources.Unknown
            : bar.Source;
        evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, source, bar.SequenceNumber);
        return true;
    }
}
