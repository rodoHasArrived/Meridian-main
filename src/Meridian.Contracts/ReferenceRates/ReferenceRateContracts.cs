using System.Text.Json.Serialization;

namespace Meridian.Contracts.ReferenceRates;

/// <summary>
/// One published reference exchange fixing, exactly as the publisher stated it:
/// <paramref name="Rate"/> units of <paramref name="QuoteCurrency"/> for one unit of
/// <paramref name="BaseCurrency"/> on <paramref name="FixingDate"/>. It is an observation of a
/// publisher's fixing, not a tradable quote and not an accounting rate until an operator approves it.
/// </summary>
/// <param name="OriginalValue">
/// The published text: units of <paramref name="QuoteCurrency"/> for <paramref name="QuotedUnits"/>
/// units of <paramref name="BaseCurrency"/>.
/// </param>
/// <param name="QuotedUnits">
/// A power of ten above one when the publisher quotes per 10, 100, ... units. <paramref name="Rate"/> is always for one unit.
/// </param>
public sealed record ReferenceFxFixingDto(
    string Publisher,
    string BaseCurrency,
    string QuoteCurrency,
    DateOnly FixingDate,
    decimal Rate,
    string OriginalValue,
    string SeriesKey,
    string? FixingDescription,
    int QuotedUnits = 1);

/// <summary>
/// The fixings one request returned. A date with no row is a date the publisher did not fix;
/// nothing is carried forward into it. <paramref name="BaseCurrency"/> is one side of every fixing:
/// the base side when the publisher counts foreign currency per base unit, the quote side when it
/// counts base currency per foreign unit.
/// </summary>
public sealed record ReferenceFxFixingBatch(
    string Publisher,
    string BaseCurrency,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<ReferenceFxFixingDto> Fixings,
    int ExcludedRowCount,
    DateTimeOffset RetrievedAt,
    string ResponseSha256);

/// <summary>A publisher of reference exchange fixings against one base currency.</summary>
public interface IReferenceFxFixingSource
{
    /// <summary>Stable identifier used in requests and evidence, for example <c>ecb</c>.</summary>
    string Name { get; }

    string DisplayName { get; }

    /// <summary>The currency every fixing of this publisher is quoted against, on either side of the fixing.</summary>
    string BaseCurrency { get; }

    /// <summary>
    /// Fixings for the quote currencies in the inclusive date window. Currencies the publisher does
    /// not fix and dates it did not publish are simply absent from the result.
    /// </summary>
    Task<ReferenceFxFixingBatch> GetFixingsAsync(
        IReadOnlyCollection<string> quoteCurrencies,
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default);
}

[JsonConverter(typeof(JsonStringEnumConverter<ReferenceFxResolutionStatus>))]
public enum ReferenceFxResolutionStatus
{
    /// <summary>The publisher fixed every currency the pair needs on the requested date.</summary>
    Resolved,

    /// <summary>The publisher fixes these currencies but published nothing for the requested date.</summary>
    NoFixingOnDate,

    /// <summary>The publisher returned no fixing for at least one currency anywhere in the look-back window.</summary>
    CurrencyNotPublished,

    /// <summary>Both sides are the same currency; no publisher rate applies.</summary>
    SameCurrency
}

[JsonConverter(typeof(JsonStringEnumConverter<ReferenceFxResolutionMethod>))]
public enum ReferenceFxResolutionMethod
{
    /// <summary>The publisher's own fixing, unchanged.</summary>
    Direct,

    /// <summary>The reciprocal of one publisher fixing.</summary>
    Inverse,

    /// <summary>The ratio of two publisher fixings against the publisher's base currency.</summary>
    Cross
}

/// <summary>
/// A conversion rate for one currency pair on one date, derived only from the publisher's fixings of
/// that date. <see cref="Rate"/> is a direct multiplier: one unit of <see cref="FromCurrency"/> buys
/// that many units of <see cref="ToCurrency"/>. When the publisher did not fix on the date there is
/// no rate; <see cref="NearestEarlierFixingDate"/> names the last date it did, for the operator to
/// request explicitly.
/// </summary>
public sealed record ReferenceFxResolutionDto(
    string Publisher,
    string FromCurrency,
    string ToCurrency,
    DateOnly RequestedDate,
    ReferenceFxResolutionStatus Status,
    ReferenceFxResolutionMethod? Method,
    decimal? Rate,
    string? RateText,
    int? RoundedToDecimals,
    DateOnly? FixingDate,
    IReadOnlyList<ReferenceFxFixingDto> Legs,
    string? Evidence,
    string Message,
    DateOnly? NearestEarlierFixingDate,
    DateTimeOffset RetrievedAt,
    string? ResponseSha256);

[JsonConverter(typeof(JsonStringEnumConverter<ReferenceRateSourceKind>))]
public enum ReferenceRateSourceKind
{
    InterestRateFixings,
    ExchangeRateFixings
}

/// <summary>One series a source publishes, with the unit and currency the publisher states.</summary>
public sealed record ReferenceRateSeriesDto(
    string SeriesId,
    string Description,
    string Unit,
    string? Currency);

/// <summary>
/// What one connected reference-rate source offers. <see cref="Series"/> is empty when the source
/// addresses series by the publisher's own identifiers and has no fixed list.
/// </summary>
public sealed record ReferenceRateSourceDto(
    string Name,
    string DisplayName,
    ReferenceRateSourceKind Kind,
    bool RequiresCredential,
    string? BaseCurrency,
    IReadOnlyList<ReferenceRateSeriesDto> Series,
    string Notes);

/// <summary>Optional self-description for an interest-rate or exchange-rate fixing source.</summary>
public interface IReferenceRateSourceDescriptor
{
    string DisplayName { get; }

    bool RequiresCredential { get; }

    IReadOnlyList<ReferenceRateSeriesDto> Series { get; }

    string Notes { get; }
}
