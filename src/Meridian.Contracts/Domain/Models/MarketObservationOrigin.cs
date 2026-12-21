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

    public bool? IsOffExchange => ReportingFacilityId.HasValue || Exchange?.IsReportingFacility is true
        ? true : Exchange?.Type == "exchange" ? false : null;
}

public enum QuoteSizeUnit { Unknown, RoundLots, Shares }

/// <summary>A quote is a replacement snapshot, including absent sides. Sizes retain the reported unit.</summary>
public sealed record QuoteOrigin(string Feed, QuoteSizeUnit SizeUnit, ExchangeReference? BidExchange,
    ExchangeReference? AskExchange, DateTimeOffset? ParticipantTime, int? Condition, int[]? Indicators, int? Tape)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BidExchangeCode { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AskExchangeCode { get; init; }
}

/// <summary>Massive US stocks trade dates, including the 2026 consolidated overnight cutover.</summary>
public static class UsEquityTradeDate
{
    public static readonly DateOnly FirstOvernightDate = new(2026, 12, 7);
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    public static DateOnly CalendarDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Eastern).Date);

    public static DateOnly Resolve(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(instant, Eastern);
        var date = DateOnly.FromDateTime(local.Date);
        return date >= FirstOvernightDate.AddDays(-1) && local.Hour >= 21 &&
            local.DayOfWeek is not (DayOfWeek.Friday or DayOfWeek.Saturday)
            ? date.AddDays(1) : date;
    }

    /// <summary>Start of a daily aggregate and of the split-adjustment period for an ex-date.</summary>
    public static DateTimeOffset StartUtc(DateOnly tradeDate)
    {
        var local = tradeDate.ToDateTime(TimeOnly.MinValue);
        if (tradeDate >= FirstOvernightDate)
            local = local.AddHours(-3);
        return TimeZoneInfo.ConvertTimeToUtc(local, Eastern);
    }
}
