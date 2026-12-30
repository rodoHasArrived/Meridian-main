using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Events;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Domain.Models;

/// <summary>The price being reported. These are distinct from opening and closing trades.</summary>
public enum EquityPriceReportKind : byte
{
    OfficialOpen = 1,
    OfficialClose = 2,
    CorrectedConsolidatedClose = 3
}

/// <summary>
/// A price announcement carried by a trade channel. ReportedSize is evidence,
/// never executable quantity. The report time need not identify the session
/// whose price is being announced. Retain the source clock without assigning
/// an execution date or changing any provider bar.
/// </summary>
public sealed record EquityPriceReport(
    DateTimeOffset Timestamp, string Symbol, EquityPriceReportKind ReportKind,
    string Feed, string Venue, string Tape, string NativeId, decimal Price, long ReportedSize,
    string[] Conditions, byte NanosecondRemainder, bool IsHistorical,
    string? ReportingFacilityCode = null, string? ProviderUpdate = null) : MarketEventPayload
{
    /// <summary>For Massive, retain the native tape, exchange reference, facility and independent clocks.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TradeOrigin? Origin { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SequenceNumber { get; init; }

    /// <summary>The source's decimal report quantity. This also contributes no execution volume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactReportedSize { get; init; }

    /// <summary>
    /// Alpaca stock conditions on CTA/UTP tapes. O and 6 are actual trades.
    /// Do not interpret an options condition or a Polygon code using this table.
    /// </summary>
    public static EquityPriceReportKind? ClassifyAlpaca(string? tape, string[]? conditions)
    {
        if (tape is not ("A" or "B" or "C") || conditions is null)
            return null;
        foreach (var code in conditions)
        {
            switch (code)
            {
                case "M":
                    return EquityPriceReportKind.OfficialClose;
                case "Q":
                    return EquityPriceReportKind.OfficialOpen;
                case "9":
                    return EquityPriceReportKind.CorrectedConsolidatedClose;
            }
        }
        return null;
    }

    /// <summary>
    /// Massive stock condition modifiers with "Update Volume" set to "No".
    /// The auction trades themselves (including 8, 9, 17 and 19) remain executions.
    /// See https://massive.com/glossary/conditions-indicators.
    /// </summary>
    public static EquityPriceReportKind? ClassifyPolygon(string[]? conditions)
    {
        if (conditions is null)
            return null;
        foreach (var code in conditions)
        {
            switch (code)
            {
                case "15":
                    return EquityPriceReportKind.OfficialClose;
                case "16":
                    return EquityPriceReportKind.OfficialOpen;
                case "38":
                    return EquityPriceReportKind.CorrectedConsolidatedClose;
            }
        }
        return null;
    }

    /// <summary>Independent of page position, file name, receipt time and redelivery order.</summary>
    public string Identity()
    {
        static string Field(string? value) => value is null ? "-" :
            FormattableString.Invariant($"{value.Length}:{value}");
        var codes = string.Concat(Conditions.Select(Field));
        // A directory refresh can change a venue label. Use the source's numeric
        // ID when supplied, and leave the page digest out of the observation key.
        var venue = Origin?.Exchange is { } x ? FormattableString.Invariant($"exchange:{x.Id}") : Venue;
        var clocks = Origin is { } origin ? FormattableString.Invariant(
            $"|{SequenceNumber}|{ExactReportedSize:G29}|{origin.ReportingFacilityId}|{origin.SipNanoseconds}|{origin.ParticipantNanoseconds}|{origin.ReportingFacilityNanoseconds}|{origin.ParticipantTime?.UtcTicks}|{origin.ReportingFacilityTime?.UtcTicks}") : null;
        return Sha256Digest.ComputeUtf8(FormattableString.Invariant(
            $"price-report:v1|{Field(Symbol)}|{Field(Feed)}|{IsHistorical}|{(byte)ReportKind}|{Timestamp.UtcTicks}|{NanosecondRemainder}|{Field(venue)}|{Field(Tape)}|{Field(NativeId)}|{Price:G29}|{ReportedSize}|{Field(codes)}|{Field(ReportingFacilityCode)}|{Field(ProviderUpdate)}{clocks}"));
    }
}
