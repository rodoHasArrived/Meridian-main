using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Massive quotes a KPI as the signed company figure divided by the listing's scale.
/// A negative scale inverts the comparison, as for loss per share derived from earnings.
/// </summary>
public sealed record KpiOptionTerms(string CompanyTicker, string Metric, string ReportingPeriod, string ReportTime, decimal Scale)
{
    internal static bool IsSupportedScale(decimal scale) =>
        scale is >= -1_000_000_000_000m and <= 1_000_000_000_000m && scale != 0m && decimal.IsInteger(scale);
}

/// <summary>
/// Reported value in original, signed company units before scaling or inversion, with
/// the identity of the supporting document. A settlement already expressed in quoted
/// KPI units must be converted back to those original units before supplying evidence.
/// </summary>
public sealed record BinarySettlementEvidence(string NativeTicker, string CompanyTicker, string? Metric,
    string? ReportingPeriod, DateOnly EffectiveDate, decimal ReportedValue, DateTimeOffset AvailableAt, string DocumentHash,
    DateTimeOffset? OfficialEquityCloseAt = null);

/// <summary>
/// A research observation, deliberately separate from tradable OptionContractSpec. No exercise,
/// valuation, accounting, implied-volatility or order-routing interface is implemented.
/// </summary>
public sealed record BinaryOptionResearchObservation(
    string NativeTicker, string UnderlyingTicker, string Exchange, DateOnly Expiration, OptionRight Right,
    decimal Strike, decimal PayoutUsd, KpiOptionTerms? Kpi, DateOnly? AsOf, DateTimeOffset ReceivedAt,
    string ReferenceHash)
{
    /// <summary>The strike expressed in the same signed units as the supporting evidence.</summary>
    public decimal Threshold => Strike * (Kpi?.Scale ?? 1m);

    /// <summary>Provider prices are per dollar of payout. This is an indicative premium before fees.</summary>
    public decimal PremiumUsd(decimal pricePerDollar) => pricePerDollar is >= 0 and <= 1
        ? PayoutUsd * pricePerDollar : throw new ArgumentOutOfRangeException(nameof(pricePerDollar));

    /// <summary>
    /// Fixed-payout scenario only. A tie requires explicit exchange rules. Missing, mismatched or
    /// future evidence cannot establish even an indicative outcome. Never books a cash flow.
    /// </summary>
    public decimal? IndicativePayoutUsd(BinarySettlementEvidence? evidence, DateTimeOffset knownBy)
    {
        if (evidence is null || !Sha256Digest.IsCanonical(evidence.DocumentHash) ||
            evidence.AvailableAt == default || evidence.AvailableAt > knownBy || ReceivedAt == default || ReceivedAt > knownBy ||
            UsEquityTradeDate.CalendarDate(knownBy) < Expiration ||
            Kpi is null && (evidence.OfficialEquityCloseAt is not { } close || close > evidence.AvailableAt ||
                UsEquityTradeDate.CalendarDate(close) != Expiration) ||
            Kpi is not null && (evidence.OfficialEquityCloseAt.HasValue || !KpiOptionTerms.IsSupportedScale(Kpi.Scale)) ||
            evidence.NativeTicker != NativeTicker || evidence.CompanyTicker != (Kpi?.CompanyTicker ?? UnderlyingTicker) ||
            evidence.Metric != Kpi?.Metric || evidence.ReportingPeriod != Kpi?.ReportingPeriod ||
            evidence.EffectiveDate != Expiration ||
            Kpi is null && evidence.ReportedValue < 0)
            return null;

        // Compare in the reported units to avoid rounding a quotient near the strike.
        // Multiplying by a negative scale reverses the direction of the inequality.
        var comparison = evidence.ReportedValue.CompareTo(Threshold);
        if (Kpi is { Scale: < 0m })
            comparison = -comparison;
        return Right switch
        {
            OptionRight.Call when comparison != 0 => comparison > 0 ? PayoutUsd : 0m,
            OptionRight.Put when comparison != 0 => comparison < 0 ? PayoutUsd : 0m,
            _ => null
        };
    }
}

public sealed partial class PolygonOptionsChainProvider
{
    private static readonly SearchValues<char> BinaryTickerCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");

    /// <summary>
    /// Single-reference research lookup. It cannot supply a standard contract or enrich the
    /// tradeable chain. A requested reference date is separate from when it was actually observed.
    /// </summary>
    public async Task<BinaryOptionResearchObservation> GetBinaryResearchContractAsync(
        string nativeTicker, DateOnly? asOf = null, CancellationToken ct = default)
    {
        ValidateRequest(nativeTicker, ct);
        if (!nativeTicker.StartsWith("O:", StringComparison.Ordinal) || nativeTicker.Length is < 18 or > 23 ||
            nativeTicker.AsSpan(2).IndexOfAnyExcept(BinaryTickerCharacters) >= 0 ||
            asOf > DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime))
            throw Failure(0, "invalid-binary-query");

        var path = $"{ReferencePath}/{Uri.EscapeDataString(nativeTicker)}";
        var url = asOf is { } date ? $"{path}?as_of={FormatDate(date)}" : path;
        var page = await ReadPageAsync(url, path, PolygonOptionsJsonContext.Default.PolygonSingleContractResponse, 0, ct)
            .ConfigureAwait(false);
        if (page.Value.Status != "OK" || page.Value.NextUrl is not null || page.Value.Results is not { } row ||
            row.Ticker != nativeTicker || row.Type != "binary" || row.UnderlyingType is not ("equity" or "kpi") ||
            row.ExerciseStyle != "european" || row.Correction is not (null or 0) ||
            row.ContractType is not ("call" or "put") || row.StrikePrice is not (>= 0m and <= 99999.999m) ||
            row.PrimaryExchange is not { Length: 4 } mic || !mic.All(char.IsAsciiLetterUpper) ||
            !IsTicker(row.UnderlyingTicker) ||
            !DateOnly.TryParseExact(row.ExpirationDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry))
            throw Failure(0, "unsupported-binary-terms");

        var right = row.ContractType == "call" ? OptionRight.Call : OptionRight.Put;
        var strike = row.StrikePrice.Value;
        var encodedStrike = strike * 1000;
        var suffix = FormattableString.Invariant($"{expiry:yyMMdd}{(right == OptionRight.Call ? 'C' : 'P')}{(int)encodedStrike:D8}");
        if (decimal.Truncate(encodedStrike) != encodedStrike || !nativeTicker.EndsWith(suffix, StringComparison.Ordinal))
            throw Failure(0, "binary-identity-mismatch");

        var kpi = row.UnderlyingType == "kpi";
        var payout = kpi ? 1m : 100m;
        if (row.AdditionalUnderlyings is not { ValueKind: JsonValueKind.Array } legs || legs.GetArrayLength() != 1 ||
            legs[0] is not { ValueKind: JsonValueKind.Object } leg ||
            !leg.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("currency") ||
            !leg.TryGetProperty("underlying", out var currency) || currency.ValueKind != JsonValueKind.String || !currency.ValueEquals("USD") ||
            !leg.TryGetProperty("amount", out var amount) || amount.ValueKind != JsonValueKind.Number ||
            !amount.TryGetDecimal(out var cash) || cash != payout || row.SharesPerContract != cash)
            throw Failure(0, "unsupported-binary-payout");

        KpiOptionTerms? terms = null;
        if (kpi)
        {
            if (!nativeTicker.StartsWith("O:K", StringComparison.Ordinal) ||
                !nativeTicker.AsSpan(2, nativeTicker.Length - 17).SequenceEqual(row.UnderlyingTicker) ||
                !IsTicker(row.CompanyTicker) ||
                string.IsNullOrWhiteSpace(row.Metric) || row.Metric.Length > 160 || row.Metric.Any(char.IsControl) ||
                row.ReportingPeriod is not { Length: 6 } period || !period[..4].All(char.IsAsciiDigit) ||
                period[4] != 'Q' || period[5] is < '1' or > '4' || row.ReportTime is not ("AM" or "PM") ||
                row.Scale is not { } scale || !KpiOptionTerms.IsSupportedScale(scale))
                throw Failure(0, "invalid-kpi-terms");
            terms = new(row.CompanyTicker!, row.Metric, period, row.ReportTime, scale);
        }
        else if (!nativeTicker.StartsWith("O:B1", StringComparison.Ordinal) || row.CompanyTicker is not null ||
            row.Metric is not null || row.ReportingPeriod is not null || row.ReportTime is not null || row.Scale is not null)
            throw Failure(0, "conflicting-binary-terms");

        var hash = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(row, PolygonOptionsJsonContext.Default.PolygonContractReference));
        return new(nativeTicker, row.UnderlyingTicker!, mic, expiry, right, strike, cash, terms, asOf, page.ReceivedAt, hash);

        static bool IsTicker(string? value) => value is { Length: > 0 and <= 32 } &&
            value.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c is '.' or '-');
    }
}
