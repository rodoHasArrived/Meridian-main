using System.Globalization;
using System.Text;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Etl;
using Meridian.Contracts.Integrity;
using Meridian.DataIntegration.Canonicalization;
using Meridian.Domain.Events;

namespace Meridian.DataIntegration.Etl;

/// <summary>Resolves the built-in partner CSV schema definitions by schema identifier.</summary>
public sealed class PartnerSchemaRegistry : IPartnerSchemaRegistry
{
    private static readonly IReadOnlyDictionary<string, CsvSchemaDefinition> Schemas =
        new Dictionary<string, CsvSchemaDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["partner.trades.csv.v1"] = new()
            {
                SchemaId = "partner.trades.csv.v1",
                HasHeaderRow = true,
                Delimiter = ',',
                Columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["timestamp"] = "timestamp",
                    ["symbol"] = "symbol",
                    ["price"] = "price",
                    ["size"] = "size",
                    ["venue"] = "venue",
                    ["sequence"] = "sequence",
                    ["aggressor"] = "aggressor"
                }
            },
            ["bank.statement.csv.v1"] = new()
            {
                SchemaId = "bank.statement.csv.v1",
                HasHeaderRow = true,
                Delimiter = ',',
                Columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["transaction_date"] = "transaction_date",
                    ["value_date"] = "value_date",
                    ["amount"] = "amount",
                    ["currency"] = "currency",
                    ["transaction_type"] = "transaction_type",
                    ["description"] = "description",
                    ["reference"] = "reference",
                    ["closing_balance"] = "closing_balance"
                }
            },
            ["bank.transactions.csv.v1"] = new()
            {
                SchemaId = "bank.transactions.csv.v1",
                HasHeaderRow = true,
                Delimiter = ',',
                Columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["transaction_date"] = "transaction_date",
                    ["amount"] = "amount",
                    ["currency"] = "currency",
                    ["transaction_type"] = "transaction_type",
                    ["description"] = "description",
                    ["reference"] = "reference"
                }
            }
        };

    public CsvSchemaDefinition GetCsvSchema(string schemaId)
        => Schemas.TryGetValue(schemaId, out var schema)
            ? schema
            : throw new InvalidOperationException($"Unsupported ETL schema '{schemaId}'.");

    public bool IsSupported(string schemaId) => Schemas.ContainsKey(schemaId);
}

/// <summary>Converts parsed partner records into canonical market events or explicit rejection outcomes.</summary>
public sealed class EtlNormalizationService
{
    private readonly IEventCanonicalizer _canonicalizer;

    public EtlNormalizationService(IEventCanonicalizer canonicalizer)
    {
        _canonicalizer = canonicalizer;
    }

    public ValueTask<NormalizationOutcome> NormalizeAsync(EtlJobDefinition definition, PartnerRecordEnvelope record, CancellationToken ct = default)
    {
        if (!string.Equals(definition.PartnerSchemaId, "partner.trades.csv.v1", StringComparison.OrdinalIgnoreCase))
        {
            return ValueTask.FromResult(new NormalizationOutcome
            {
                Disposition = EtlRecordDisposition.Rejected,
                RejectCode = "unsupported_schema",
                RejectMessage = $"Unsupported schema '{definition.PartnerSchemaId}'."
            });
        }

        try
        {
            if (!record.Fields.TryGetValue("timestamp", out var timestampRaw) ||
                !DateTime.TryParse(timestampRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTimestamp))
            {
                return ValueTask.FromResult(Reject("invalid_timestamp", "Missing or invalid timestamp."));
            }

            if (!TryResolveTimestamp(parsedTimestamp, timestampRaw!, definition.SourceTimeZoneId, out var timestamp, out var timestampReject))
                return ValueTask.FromResult(timestampReject!);

            if (!record.Fields.TryGetValue("symbol", out var symbol) || string.IsNullOrWhiteSpace(symbol))
                return ValueTask.FromResult(Reject("missing_symbol", "Symbol is required."));

            if (!record.Fields.TryGetValue("price", out var priceRaw) || !decimal.TryParse(priceRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var price))
                return ValueTask.FromResult(Reject("invalid_price", "Price is required and must be numeric."));

            if (!record.Fields.TryGetValue("size", out var sizeRaw) || !long.TryParse(sizeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
                return ValueTask.FromResult(Reject("invalid_size", "Size is required and must be numeric."));

            var venue = record.Fields.TryGetValue("venue", out var venueRaw) ? venueRaw : null;
            var aggressor = ParseAggressor(record.Fields.TryGetValue("aggressor", out var aggressorRaw) ? aggressorRaw : null);
            var seq = record.Fields.TryGetValue("sequence", out var seqRaw) && long.TryParse(seqRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeq)
                ? parsedSeq
                : record.RecordIndex;

            var trade = new Trade(timestamp, symbol!, price, size, aggressor, seq, record.SourceFileName, venue);
            var evt = MarketEvent.Trade(timestamp, symbol!, trade, definition.LogicalSourceName, seq).StampReceiveTime(timestamp);
            evt = _canonicalizer.Canonicalize(evt, ct);

            return ValueTask.FromResult(new NormalizationOutcome
            {
                Disposition = EtlRecordDisposition.Accepted,
                Event = evt,
                RecordHash = ComputeRecordHash(record.SourceFileChecksum, record.RecordIndex)
            });
        }
        catch (Exception ex)
        {
            return ValueTask.FromResult(Reject("normalization_error", ex.Message));
        }
    }

    /// <summary>
    /// A partner timestamp with no UTC offset is ambiguous. It used to be assumed UTC, which
    /// silently shifted every row of a partner that writes local exchange time
    /// (data-pipeline-010). It now resolves only through the job's declared source time zone.
    /// </summary>
    private static bool TryResolveTimestamp(
        DateTime parsed,
        string raw,
        string? sourceTimeZoneId,
        out DateTimeOffset timestamp,
        out NormalizationOutcome? reject)
    {
        reject = null;
        if (parsed.Kind != DateTimeKind.Unspecified)
        {
            // Z or an explicit offset: the instant is unambiguous.
            timestamp = DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            return true;
        }

        timestamp = default;
        if (string.IsNullOrWhiteSpace(sourceTimeZoneId))
        {
            reject = Reject("ambiguous_timestamp",
                "Timestamp has no UTC offset and the job declares no sourceTimeZoneId.");
            return false;
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(sourceTimeZoneId.Trim(), out var zone))
        {
            reject = Reject("unknown_time_zone", $"Unknown sourceTimeZoneId '{sourceTimeZoneId}'.");
            return false;
        }

        if (zone.IsInvalidTime(parsed) || zone.IsAmbiguousTime(parsed))
        {
            reject = Reject("ambiguous_timestamp",
                $"Timestamp '{raw}' does not name a single instant in time zone '{zone.Id}' (daylight-saving transition).");
            return false;
        }

        timestamp = new DateTimeOffset(parsed, zone.GetUtcOffset(parsed)).ToUniversalTime();
        return true;
    }

    private static NormalizationOutcome Reject(string code, string message) => new()
    {
        Disposition = EtlRecordDisposition.Rejected,
        RejectCode = code,
        RejectMessage = message
    };

    private static AggressorSide ParseAggressor(string? value)
        => value?.Trim().ToUpperInvariant() switch
        {
            "BUY" or "B" => AggressorSide.Buy,
            "SELL" or "S" => AggressorSide.Sell,
            _ => AggressorSide.Unknown
        };

    private static string ComputeRecordHash(string checksum, long index)
        => Sha256Digest.ComputeUtf8($"{checksum}:{index}")[..24];
}
