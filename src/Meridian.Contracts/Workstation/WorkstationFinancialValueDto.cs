using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Meridian.Contracts.Workstation;

[JsonConverter(typeof(FinancialAvailabilityConverter))]
public enum WorkstationFinancialAvailability
{
    Unavailable = 1,
    Complete,
    Partial,
    Stale
}

public sealed class FinancialAvailabilityConverter()
    : JsonStringEnumConverter<WorkstationFinancialAvailability>(allowIntegerValues: false);

/// <summary>
/// Evidence for one value, independent of display rounding and of every other metric's coverage.
/// Complete describes source coverage only. It does not establish mark freshness or readiness.
/// A null currency denotes an unknown currency or a non-monetary quantity.
/// </summary>
public sealed record WorkstationFinancialValueDto(
    string? ExactValue,
    string? Currency,
    string? Basis,
    DateTimeOffset? ObservedAtUtc,
    WorkstationFinancialAvailability Availability,
    int? CoveredCount = null,
    int? TotalCount = null,
    string? UnavailableReason = null)
{
    // Keep the wire representation as text, including scale, even on deserialization.
    public string? ExactValue { get; } = Validate(ExactValue, Availability, CoveredCount, TotalCount);
    public string? Currency { get; } = NormalizeCurrency(Currency);
    public DateTimeOffset? ObservedAtUtc { get; } = ObservedAtUtc?.ToUniversalTime();
    public WorkstationFinancialAvailability Availability { get; } = Availability;
    public int? CoveredCount { get; } = CoveredCount;
    public int? TotalCount { get; } = TotalCount;

    public static WorkstationFinancialValueDto FromDecimal(
        decimal? value, string basis, string? currency = null, DateTimeOffset? observedAt = null,
        string? unavailableReason = null) => new(
            value?.ToString(CultureInfo.InvariantCulture),
            currency,
            basis,
            observedAt,
            value.HasValue ? WorkstationFinancialAvailability.Complete : WorkstationFinancialAvailability.Unavailable,
            UnavailableReason: value.HasValue ? null : unavailableReason);

    private static string? NormalizeCurrency(string? currency)
    {
        var code = currency?.Trim();
        return code is { Length: 3 } && code.All(char.IsAsciiLetter) ? code.ToUpperInvariant() : null;
    }

    private static string? Validate(string? value, WorkstationFinancialAvailability availability, int? covered, int? total)
    {
        if (!Enum.IsDefined(availability)
            || (availability == WorkstationFinancialAvailability.Unavailable) != (value is null)
            || (value is not null && !Regex.IsMatch(value, @"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?\z", RegexOptions.NonBacktracking)))
        {
            throw new ArgumentException("Availability must agree with canonical decimal text.", nameof(value));
        }

        if (covered.HasValue != total.HasValue || covered < 0 || total < covered
            || (availability == WorkstationFinancialAvailability.Complete && covered != total)
            || (availability == WorkstationFinancialAvailability.Partial && !(covered > 0 && covered < total)))
        {
            throw new ArgumentException("Coverage must agree with the reported availability.", nameof(covered));
        }

        return value;
    }
}
