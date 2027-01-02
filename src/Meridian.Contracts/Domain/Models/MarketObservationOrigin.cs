namespace Meridian.Contracts.Domain.Models;

/// <summary>A retained row from the exchange directory. The numeric ID survives a failed lookup.</summary>
public sealed record ExchangeReference(int Id, string AssetClass, string? Name, string? Mic,
    string? OperatingMic, string? Type, string? ReferenceRevision)
{
    public bool IsReportingFacility => Type == "TRF";
}

/// <summary>The event timestamp remains the source's SIP time. Execution and report clocks are independent.</summary>
public sealed record TradeOrigin(string Feed, DateOnly TradingDate, string? TradeId, string? Tape,
    ExchangeReference? Exchange = null, int? ReportingFacilityId = null,
    DateTimeOffset? ParticipantTime = null, DateTimeOffset? ReportingFacilityTime = null,
    long? SipNanoseconds = null, long? ParticipantNanoseconds = null, long? ReportingFacilityNanoseconds = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AmendmentId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AmendmentKnownAt { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RetrievalDigest { get; init; }

    /// <summary>The provider's receipt clock, distinct from the execution and Meridian receipt clocks.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ProviderReceivedTime { get; init; }

    /// <summary>Native SIP facility code. A single space denotes FINRA ADF.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportingFacilityCode { get; init; }

    /// <summary>Nanoseconds after the 100 ns timestamp tick. An absent clock differs from a reported zero.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public byte? NanosecondRemainder { get; init; }

    /// <summary>
    /// UTP identifies FINRA prints by participant, sub-market, symbol, session and trade ID.
    /// This rule is specific to Alpaca's consolidated stock feeds and tape C.
    /// </summary>
    public static bool UsesUtpFacility(string? feed, string? venue, string? tape) =>
        feed is "sip" or "delayed_sip" && venue == "D" && tape == "C";

    /// <summary>
    /// Qualify the venue-local ID when comparing two prints. Without the sub-market
    /// the original SIP clock distinguishes observations, but cannot link an amendment.
    /// The single space is an actual ADF facility code.
    /// </summary>
    public string? UtpPrintScope(string? venue, DateTimeOffset timestamp, bool includeRemainder = true)
    {
        if (!UsesUtpFacility(Feed, venue, Tape))
            return null;
        if (ReportingFacilityCode is { } facility)
            return "f:" + facility;
        var remainder = includeRemainder ? NanosecondRemainder.GetValueOrDefault() : 0;
        return FormattableString.Invariant($"t:{timestamp.UtcTicks}:{remainder}");
    }

    /// <summary>Classification from facility and exchange evidence on the origin alone.</summary>
    public bool? IsOffExchange => ReportingFacilityId.HasValue || ReportingFacilityCode is not null || Exchange?.IsReportingFacility is true
        ? true : Exchange?.Type == "exchange" ? false : null;

    /// <summary>
    /// Include the participant carried on the trade. CTA and UTP identify FINRA with D.
    /// This establishes off-exchange reporting without identifying the ADF or a particular TRF.
    /// </summary>
    public bool? ResolveOffExchange(string? source, string? participant)
    {
        if (IsOffExchange is { } known)
            return known;

        return Exchange is null && participant == "D" && Feed is "sip" or "delayed_sip" &&
            Tape is "A" or "B" or "C" && string.Equals(source, MarketDataSources.Alpaca, StringComparison.OrdinalIgnoreCase)
            ? true : null;
    }
}

public enum QuoteSizeUnit { Unknown, RoundLots, Shares, BaseAsset, Contracts }

/// <summary>A quote is a replacement snapshot, including absent sides. Sizes retain the reported unit.</summary>
public sealed record QuoteOrigin(string Feed, QuoteSizeUnit SizeUnit, ExchangeReference? BidExchange,
    ExchangeReference? AskExchange, DateTimeOffset? ParticipantTime, int? Condition, int[]? Indicators, int? Tape)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BidExchangeCode { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AskExchangeCode { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ConditionCode { get; init; }

    /// <summary>String array reported by equity feeds. Missing and explicitly empty are distinct.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RawConditions { get; init; }

    /// <summary>Native text tape identifier. Numeric feeds use <see cref="Tape"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TapeCode { get; init; }

    /// <summary>Additional nanoseconds after the stored 100 ns tick, from 0 to 99.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public byte NanosecondRemainder { get; init; }

    /// <summary>The provider's receipt clock, distinct from the execution and Meridian receipt clocks.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ProviderReceivedTime { get; init; }

    /// <summary>The channel publishes prices without sizes. Compatibility zeros are not observed quantities.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SizesUnavailable { get; init; }

    /// <summary>Reported quantities in units of the base asset. Null for integer-only feeds.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactBidSize { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactAskSize { get; init; }
}

/// <summary>US stock trade dates, including provider-specific overnight boundaries from December 2026.</summary>
public static class UsEquityTradeDate
{
    /// <summary>Only these Alpaca streams share the US equity reporting day.</summary>
    public static bool IsAlpacaStockFeed(string? feed) =>
        feed is "iex" or "sip" or "delayed_sip" or "boats" or "overnight";

    public static readonly DateOnly FirstOvernightDate = new(2026, 12, 7);
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    public static DateOnly CalendarDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Eastern).Date);

    /// <summary>Alpaca stock daily bars are labelled at New York midnight, independently of the overnight trade date.</summary>
    public static DateTimeOffset CalendarStartUtc(DateOnly date) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), Eastern);

    /// <summary>Massive's consolidated session begins at 21:00 Eastern.</summary>
    public static DateOnly Resolve(DateTimeOffset instant) => Resolve(instant, 21);

    /// <summary>
    /// Alpaca's reporting day rolls at 20:00 Eastern. Overnight ATS trading starts
    /// then, an hour before the NMS exchanges join the session.
    /// </summary>
    public static DateOnly ResolveAlpaca(DateTimeOffset instant) => Resolve(instant, 20);

    private static DateOnly Resolve(DateTimeOffset instant, int startHour)
    {
        var local = TimeZoneInfo.ConvertTime(instant, Eastern);
        var date = DateOnly.FromDateTime(local.Date);
        return date >= FirstOvernightDate.AddDays(-1) && local.Hour >= startHour &&
            local.DayOfWeek is not (DayOfWeek.Friday or DayOfWeek.Saturday)
            ? date.AddDays(1) : date;
    }

    /// <summary>Start of a Massive daily aggregate and of its split-adjustment period for an ex-date.</summary>
    public static DateTimeOffset StartUtc(DateOnly tradeDate)
    {
        var local = tradeDate.ToDateTime(TimeOnly.MinValue);
        if (tradeDate >= FirstOvernightDate)
            local = local.AddHours(-3);
        return TimeZoneInfo.ConvertTimeToUtc(local, Eastern);
    }
}
