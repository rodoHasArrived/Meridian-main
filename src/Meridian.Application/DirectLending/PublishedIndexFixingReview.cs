using System.Globalization;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using SecurityRateUnits = Meridian.Contracts.SecurityMaster.RateUnitNormalizer;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Compares the index fixings recorded for floating-rate loans with the fixings a publisher states,
/// and records published fixings an operator selects. The fixing store stays the only authority for
/// what a scheduled reset uses: this reads the publisher, shows the difference, and writes through
/// the same recording command an operator would otherwise type into.
/// </summary>
/// <remarks>
/// Rules: only an observed fixing in an annual rate unit is comparable (a constant-maturity yield or
/// an index level is not an index fixing); a date the publisher returned nothing for is never filled;
/// a recorded fixing that differs from the publisher is replaced only when the operator names that
/// date for supersession; and every value written is re-read from the publisher, not taken from the
/// request.
/// </remarks>
public static class PublishedIndexFixingReview
{
    /// <summary>Longest window one review or recording request may cover.</summary>
    public const int MaxWindowDays = 366;

    /// <summary>Most dates one recording request may name.</summary>
    public const int MaxDatesPerRequest = 366;

    public static async Task<PublishedIndexFixingReviewDto> BuildAsync(
        IDirectLendingService loans,
        ISecurityRateObservationProvider provider,
        string indexName,
        string? seriesId,
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loans);
        ArgumentNullException.ThrowIfNull(provider);
        var (index, series) = ResolveNames(indexName, seriesId);
        ValidateWindow(from, to);

        var published = await ReadPublishedAsync(provider, series, from, to, ct).ConfigureAwait(false);
        var recorded = (await loans.GetIndexFixingsAsync(index, from, to, ct).ConfigureAwait(false))
            .ToDictionary(static fixing => fixing.ObservationDate);

        var rows = published.Keys.Concat(recorded.Keys).Distinct().Order()
            .Select(date => BuildRow(date, published.GetValueOrDefault(date), recorded.GetValueOrDefault(date)))
            .ToArray();
        var notes = new List<string>
        {
            "Dates with neither a published nor a recorded fixing are not listed. The publisher fixes on its own business days only.",
            "Recording a fixing does not change a reset that was already applied."
        };
        if (!string.Equals(index, series, StringComparison.Ordinal))
            notes.Add($"Loan index '{index}' is being compared with the publisher's '{series}' series because you chose it. Confirm the loan agreements name that rate.");
        if (rows.Any(static row => row.PublishedNote is not null))
            notes.Add("At least one published value carries a publisher note, such as a revision. Read it before recording.");

        return new PublishedIndexFixingReviewDto(
            index, provider.Name, series, !string.Equals(index, series, StringComparison.Ordinal), from, to, rows,
            rows.Count(static row => row.Status == PublishedIndexFixingStatus.NotRecorded),
            rows.Count(static row => row.Status == PublishedIndexFixingStatus.Agrees),
            rows.Count(static row => row.Status == PublishedIndexFixingStatus.Differs),
            rows.Count(static row => row.Status == PublishedIndexFixingStatus.RecordedNotPublished),
            rows.Count(static row => row.Status == PublishedIndexFixingStatus.PublishedAmbiguous),
            published.Values.SelectMany(static group => group).Select(static observation => observation.RetrievedAt)
                .DefaultIfEmpty(DateTimeOffset.UtcNow).Max(),
            notes);
    }

    public static async Task<RecordPublishedIndexFixingsResultDto> RecordAsync(
        IDirectLendingService loans,
        ISecurityRateObservationProvider provider,
        RecordPublishedIndexFixingsRequest request,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loans);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);
        if (string.Equals(provider.Name, "fred", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("FRED is an indicative data distributor, not a verified contractual fixing publisher. Use the authoritative publisher or a separately governed fixing source.");
        if (RateFixingAuthority.RecordingRefusal(provider) is { } refusal)
            throw new InvalidOperationException(refusal);
        if (string.IsNullOrWhiteSpace(actor))
            throw new ArgumentException("Recording a published fixing needs an identified operator.");
        var (index, series) = ResolveNames(request.IndexName, request.SeriesId);
        var supersede = (request.SupersedeDates ?? []).ToHashSet();
        var dates = (request.Dates ?? []).Concat(supersede).Distinct().Order().ToArray();
        if (dates.Length is 0 or > MaxDatesPerRequest || dates.Any(static date => date == default))
            throw new ArgumentException($"Name between one and {MaxDatesPerRequest} observation dates to record.");
        var from = dates[0];
        var to = dates[^1];
        ValidateWindow(from, to);

        // One read of the publisher and one of the store decide every date before anything is written.
        var published = await ReadPublishedAsync(provider, series, from, to, ct).ConfigureAwait(false);
        var recorded = (await loans.GetIndexFixingsAsync(index, from, to, ct).ConfigureAwait(false))
            .ToDictionary(static fixing => fixing.ObservationDate);

        var outcomes = new List<RecordPublishedIndexFixingOutcomeDto>();
        foreach (var date in dates)
        {
            ct.ThrowIfCancellationRequested();
            var row = BuildRow(date, published.GetValueOrDefault(date), recorded.GetValueOrDefault(date));
            switch (row.Status)
            {
                case PublishedIndexFixingStatus.RecordedNotPublished:
                    var existing = recorded.GetValueOrDefault(date);
                    outcomes.Add(new(date, RecordPublishedIndexFixingOutcome.NotPublished,
                        existing is null
                            ? "The publisher returned no fixing for this date, so nothing was recorded."
                            : "The publisher returned no fixing for this date. The recorded fixing was left as it is.",
                        existing));
                    continue;
                case PublishedIndexFixingStatus.PublishedAmbiguous:
                    outcomes.Add(new(date, RecordPublishedIndexFixingOutcome.NotPublished,
                        "The publisher returned more than one value for this date, so none was recorded.", recorded.GetValueOrDefault(date)));
                    continue;
                case PublishedIndexFixingStatus.Agrees:
                    outcomes.Add(new(date, RecordPublishedIndexFixingOutcome.AlreadyAgrees,
                        "The recorded fixing already equals the published one.", recorded[date]));
                    continue;
                case PublishedIndexFixingStatus.Differs when !supersede.Contains(date):
                    outcomes.Add(new(date, RecordPublishedIndexFixingOutcome.RefusedDiffers,
                        "A different fixing is already recorded. It was left as it is; name this date for supersession to replace it.", recorded[date]));
                    continue;
            }

            var observation = published[date][0];
            var sourceRef = string.Create(CultureInfo.InvariantCulture,
                $"{observation.Provider}:{observation.SeriesId}:{observation.ObservationDate:yyyy-MM-dd} = {observation.OriginalValue} {observation.SourceUnits}; retrieved {observation.RetrievedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}");
            try
            {
                var fixing = await loans.RecordIndexFixingAsync(
                    new RecordIndexFixingRequest(index, date, ToDeclaredRate(observation), sourceRef, actor), ct).ConfigureAwait(false);
                outcomes.Add(row.Status == PublishedIndexFixingStatus.Differs
                    ? new(date, RecordPublishedIndexFixingOutcome.Superseded, "The differing fixing was superseded by a new revision from the publisher.", fixing)
                    : new(date, RecordPublishedIndexFixingOutcome.Recorded, "The published fixing was recorded.", fixing));
            }
            catch (DirectLendingCommandException exception)
            {
                outcomes.Add(new(date, RecordPublishedIndexFixingOutcome.Rejected, exception.Message, recorded.GetValueOrDefault(date)));
            }
        }

        var written = outcomes.Count(static outcome =>
            outcome.Outcome is RecordPublishedIndexFixingOutcome.Recorded or RecordPublishedIndexFixingOutcome.Superseded);
        return new(index, provider.Name, series, outcomes, written, outcomes.Count - written);
    }

    private static async Task<Dictionary<DateOnly, List<SecurityRateObservationDto>>> ReadPublishedAsync(
        ISecurityRateObservationProvider provider, string series, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var observations = await provider.GetRateObservationsAsync(series, from, to, ct).ConfigureAwait(false);
        var result = new Dictionary<DateOnly, List<SecurityRateObservationDto>>();
        foreach (var observation in observations)
        {
            if (observation.ObservationDate < from || observation.ObservationDate > to)
                continue;
            if (observation.Kind != SecurityRateObservationKind.ObservedFixing
                || SecurityRateUnits.ToFractionOrNull(observation.Value, observation.Unit) is null)
                throw new InvalidOperationException(
                    $"'{series}' from {provider.Name} is not an observed fixing in an annual rate unit, so it cannot be compared with or recorded as a loan index fixing.");
            if (!result.TryGetValue(observation.ObservationDate, out var group))
                result[observation.ObservationDate] = group = [];
            // The same value restated (for example in two vintages) is one fixing; different values are not.
            if (!group.Any(existing => Fraction(existing) == Fraction(observation)))
                group.Add(observation);
        }

        return result;
    }

    private static PublishedIndexFixingRowDto BuildRow(
        DateOnly date, List<SecurityRateObservationDto>? published, DirectLendingIndexFixingDto? recorded)
    {
        if (published is { Count: > 1 })
            return new(date, PublishedIndexFixingStatus.PublishedAmbiguous, null, null, null,
                $"The publisher returned {published.Count} different values for this date.",
                recorded?.RateFraction, recorded?.Revision, recorded?.SourceRef, recorded?.RecordedBy, null);

        var observation = published is { Count: 1 } ? published[0] : null;
        var publishedFraction = observation is null ? (decimal?)null : Fraction(observation);
        var status = (observation, recorded) switch
        {
            (null, _) => PublishedIndexFixingStatus.RecordedNotPublished,
            (_, null) => PublishedIndexFixingStatus.NotRecorded,
            _ when publishedFraction == recorded!.RateFraction => PublishedIndexFixingStatus.Agrees,
            _ => PublishedIndexFixingStatus.Differs
        };
        var note = observation is not null && observation.Transformation.Contains("revision", StringComparison.OrdinalIgnoreCase)
            ? observation.Transformation
            : null;
        return new(date, status, observation?.OriginalValue, observation?.SourceUnits, publishedFraction, note,
            recorded?.RateFraction, recorded?.Revision, recorded?.SourceRef, recorded?.RecordedBy,
            publishedFraction is { } left && recorded is { } right ? (right.RateFraction - left) * 10_000m : null);
    }

    private static decimal Fraction(SecurityRateObservationDto observation) =>
        SecurityRateUnits.ToFractionOrNull(observation.Value, observation.Unit)
        ?? throw new InvalidOperationException("The published observation has no annual rate unit.");

    private static DeclaredRate ToDeclaredRate(SecurityRateObservationDto observation) => observation.Unit switch
    {
        SecurityRateUnit.Percent => DeclaredRate.Percent(observation.Value),
        SecurityRateUnit.BasisPoints => DeclaredRate.BasisPoints(observation.Value),
        SecurityRateUnit.Fraction => DeclaredRate.Fraction(observation.Value),
        _ => throw new InvalidOperationException("The published observation has no annual rate unit.")
    };

    private static (string Index, string Series) ResolveNames(string? indexName, string? seriesId)
    {
        if (string.IsNullOrWhiteSpace(indexName))
            throw new ArgumentException("Name the loan index whose fixings are being reviewed.");
        var index = indexName.Trim().ToUpperInvariant();
        // With no series named, the publisher is asked for the loan index by its own name. Nothing is guessed.
        var series = string.IsNullOrWhiteSpace(seriesId) ? index : seriesId.Trim().ToUpperInvariant();
        return (index, series);
    }

    private static void ValidateWindow(DateOnly from, DateOnly to)
    {
        if (from == default || to < from)
            throw new ArgumentException("A review needs a start date on or before its end date.");
        if (to.DayNumber - from.DayNumber > MaxWindowDays)
            throw new ArgumentException($"Review at most {MaxWindowDays} days of fixings at a time.");
    }
}
