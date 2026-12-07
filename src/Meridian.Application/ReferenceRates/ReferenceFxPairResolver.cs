using System.Globalization;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Application.ReferenceRates;

/// <summary>
/// Derives a conversion rate for one currency pair on one date from a publisher's fixings of that
/// date alone. A pair that does not involve the publisher's base currency is the ratio of two of its
/// fixings; a pair that ends in the base currency is the reciprocal of one. The publisher's own
/// fixing is returned unchanged.
/// </summary>
/// <remarks>
/// The resolver never substitutes another date. When the publisher fixed nothing on the requested
/// date the result has no rate and names the last earlier date with a complete set of fixings, so
/// the choice to use an older rate stays with the operator and is visible in what they approve.
/// </remarks>
public static class ReferenceFxPairResolver
{
    /// <summary>Decimal places a reciprocal or cross rate is rounded to (banker's rounding).</summary>
    public const int DerivedRateDecimals = 10;

    /// <summary>Days before the requested date that are read to name the nearest earlier fixing.</summary>
    public const int LookBackDays = 10;

    public static async Task<ReferenceFxResolutionDto> ResolveAsync(
        IReferenceFxFixingSource source, string fromCurrency, string toCurrency, DateOnly date, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var from = NormalizeCurrency(fromCurrency);
        var to = NormalizeCurrency(toCurrency);
        if (date == default)
            throw new ArgumentException("A rate date is required.");
        var baseCurrency = source.BaseCurrency;
        if (string.Equals(from, to, StringComparison.Ordinal))
            return new(source.Name, from, to, date, ReferenceFxResolutionStatus.SameCurrency, null, null, null, null, null, [], null,
                "Both sides are the same currency, so no reference rate applies.", null, DateTimeOffset.MinValue, null);

        var needed = new[] { from, to }.Where(code => !string.Equals(code, baseCurrency, StringComparison.Ordinal)).ToArray();
        var batch = await source.GetFixingsAsync(needed, date.AddDays(-LookBackDays), date, ct).ConfigureAwait(false);
        return Resolve(batch, from, to, date);
    }

    /// <summary>Resolves the pair from fixings already read. Exposed for callers that hold a batch.</summary>
    public static ReferenceFxResolutionDto Resolve(ReferenceFxFixingBatch batch, string fromCurrency, string toCurrency, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var from = NormalizeCurrency(fromCurrency);
        var to = NormalizeCurrency(toCurrency);
        var baseCurrency = batch.BaseCurrency;
        var needed = new[] { from, to }.Where(code => !string.Equals(code, baseCurrency, StringComparison.Ordinal)).ToArray();
        var byCurrency = needed.ToDictionary(
            static code => code,
            code => batch.Fixings
                .Where(fixing => string.Equals(fixing.QuoteCurrency, code, StringComparison.Ordinal)
                    && string.Equals(fixing.BaseCurrency, baseCurrency, StringComparison.Ordinal))
                .ToDictionary(static fixing => fixing.FixingDate),
            StringComparer.Ordinal);

        ReferenceFxResolutionDto Unresolved(ReferenceFxResolutionStatus status, string message, DateOnly? nearest) =>
            new(batch.Publisher, from, to, date, status, null, null, null, null, null, [], null, message, nearest,
                batch.RetrievedAt, batch.ResponseSha256);

        var unpublished = needed.Where(code => byCurrency[code].Count == 0).ToArray();
        if (unpublished.Length != 0)
            return Unresolved(ReferenceFxResolutionStatus.CurrencyNotPublished,
                $"The publisher returned no {string.Join(" or ", unpublished)} fixing between {batch.From:yyyy-MM-dd} and {batch.To:yyyy-MM-dd}. "
                + "It may not fix this currency.", null);

        if (needed.Any(code => !byCurrency[code].ContainsKey(date)))
        {
            // Only a date on which every needed currency was fixed can stand in, and only if the operator asks for it.
            DateOnly? nearest = byCurrency[needed[0]].Keys
                .Where(candidate => candidate < date && needed.All(code => byCurrency[code].ContainsKey(candidate)))
                .OrderByDescending(static candidate => candidate)
                .Select(static candidate => (DateOnly?)candidate)
                .FirstOrDefault();
            return Unresolved(ReferenceFxResolutionStatus.NoFixingOnDate,
                nearest is { } earlier
                    ? $"The publisher fixed no rate on {date:yyyy-MM-dd}. Its last earlier fixing is dated {earlier:yyyy-MM-dd}; request that date to use it."
                    : $"The publisher fixed no rate on {date:yyyy-MM-dd} or in the {LookBackDays} days before it.",
                nearest);
        }

        var stamp = $"Retrieved {batch.RetrievedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}; response sha256 {batch.ResponseSha256}.";
        if (string.Equals(from, baseCurrency, StringComparison.Ordinal))
        {
            var leg = byCurrency[to][date];
            return new(batch.Publisher, from, to, date, ReferenceFxResolutionStatus.Resolved, ReferenceFxResolutionMethod.Direct,
                leg.Rate, leg.OriginalValue, null, date, [leg],
                $"{Describe(leg)} {stamp}", "The publisher's own fixing, unchanged.", null, batch.RetrievedAt, batch.ResponseSha256);
        }

        if (string.Equals(to, baseCurrency, StringComparison.Ordinal))
        {
            var leg = byCurrency[from][date];
            var rate = decimal.Round(1m / leg.Rate, DerivedRateDecimals, MidpointRounding.ToEven);
            var text = rate.ToString(CultureInfo.InvariantCulture);
            return new(batch.Publisher, from, to, date, ReferenceFxResolutionStatus.Resolved, ReferenceFxResolutionMethod.Inverse,
                rate, text, DerivedRateDecimals, date, [leg],
                $"1 {from} = {text} {to}, the reciprocal of {Describe(leg)} Rounded to {DerivedRateDecimals} decimal places. {stamp}",
                $"The reciprocal of the publisher's {baseCurrency}/{from} fixing, rounded to {DerivedRateDecimals} decimal places.",
                null, batch.RetrievedAt, batch.ResponseSha256);
        }

        var fromLeg = byCurrency[from][date];
        var toLeg = byCurrency[to][date];
        var cross = decimal.Round(toLeg.Rate / fromLeg.Rate, DerivedRateDecimals, MidpointRounding.ToEven);
        var crossText = cross.ToString(CultureInfo.InvariantCulture);
        return new(batch.Publisher, from, to, date, ReferenceFxResolutionStatus.Resolved, ReferenceFxResolutionMethod.Cross,
            cross, crossText, DerivedRateDecimals, date, [fromLeg, toLeg],
            $"1 {from} = {crossText} {to}, the ratio of {Describe(toLeg)} and {Describe(fromLeg)} Rounded to {DerivedRateDecimals} decimal places. {stamp}",
            $"A cross rate through {baseCurrency} from two fixings of the same date, rounded to {DerivedRateDecimals} decimal places.",
            null, batch.RetrievedAt, batch.ResponseSha256);
    }

    private static string Describe(ReferenceFxFixingDto leg) =>
        $"{leg.Publisher.ToUpperInvariant()} reference rate of {leg.FixingDate:yyyy-MM-dd}: 1 {leg.BaseCurrency} = {leg.OriginalValue} {leg.QuoteCurrency} ({leg.SeriesKey}).";

    private static string NormalizeCurrency(string? code)
    {
        var normalized = code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (normalized.Length != 3 || !normalized.All(static c => c is >= 'A' and <= 'Z'))
            throw new ArgumentException("Name each currency by its three-letter code.");
        return normalized;
    }
}
