using Meridian.Contracts.Domain.Events;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Domain.Models;

/// <summary>Immutable source message. A correction never becomes a second print.</summary>
public sealed record TradeAmendment(
    DateTimeOffset Timestamp, string Symbol, string Feed, DateOnly TradingDate,
    string Venue, string? Tape, string OriginalId, decimal OriginalPrice, long OriginalSize,
    string[]? OriginalConditions, string Action, string? CorrectedId = null,
    decimal? CorrectedPrice = null, long? CorrectedSize = null, string[]? CorrectedConditions = null)
    : MarketEventPayload
{
    public string Identity()
    {
        static string Codes(string[]? conditions) => conditions is null ? "-" :
            string.Concat(conditions.Select(code => FormattableString.Invariant($"{code.Length}:{code}")));
        return Sha256Digest.ComputeUtf8(FormattableString.Invariant(
            $"amend:v1|{Symbol}|{Feed}|{TradingDate:yyyyMMdd}|{Venue}|{Tape}|{OriginalId}|{OriginalPrice:G29}|{OriginalSize}|{Codes(OriginalConditions)}|{Action}|{CorrectedId}|{CorrectedPrice:G29}|{CorrectedSize}|{Codes(CorrectedConditions)}"));
    }
}
