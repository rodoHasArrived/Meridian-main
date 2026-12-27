using System.Globalization;
using Meridian.Contracts.Api.Quality;
using Meridian.Core.Config;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Projects a <see cref="CrossProviderComparison"/> into the source-agreement read model shared by
/// the browser and desktop workstations.
/// </summary>
/// <remarks>
/// The projection reports what was recorded and how it was compared. It deliberately drops the
/// comparison's recommended provider, heuristic completeness score and unmeasured latency: none of
/// them is evidence that one source is right, and an unmeasured latency must not read as zero.
/// </remarks>
public static class SourceAgreementProjector
{
    /// <summary>Spacing between consecutive observations that the tracker counts as an interval over threshold.</summary>
    public const int GapThresholdSeconds = 60;

    /// <summary>Most disagreement rows returned; counts always cover every recorded row.</summary>
    public const int MaxDisagreementRows = 250;

    /// <summary>Builds the read model for one symbol, event type and UTC date.</summary>
    /// <param name="comparison">Recorded comparison for the symbol and date.</param>
    /// <param name="config">Comparison window and retention settings of the monitor.</param>
    /// <param name="currentResolution">Tolerances that apply to the symbol now.</param>
    /// <param name="utcHour">Optional detail filter applied before ranking and truncation.</param>
    /// <param name="saved">Differences saved to disk for the day, or null when this host saves none.</param>
    public static SourceAgreementResponse Project(
        CrossProviderComparison comparison,
        CrossProviderConfig config,
        CrossProviderToleranceResolution currentResolution,
        int? utcHour = null,
        SourceAgreementSavedHistory? saved = null)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentNullException.ThrowIfNull(config);

        var providers = comparison.Providers
            .OrderBy(p => p.Provider, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SourceAgreementProviderResponse(
                Provider: p.Provider,
                ObservationCount: p.EventCount,
                FirstObservedAt: p.FirstEvent,
                LastObservedAt: p.LastEvent,
                ObservedSpanSeconds: Math.Round(p.Coverage.TotalSeconds, 3),
                IntervalsOverGapThreshold: p.GapCount))
            .ToArray();

        if (utcHour is < 0 or > 23)
        {
            throw new ArgumentOutOfRangeException(nameof(utcHour));
        }

        var hours = comparison.Discrepancies
            .GroupBy(d => d.Timestamp.UtcDateTime.Hour)
            .OrderBy(group => group.Key)
            .Select(group => new SourceAgreementHour(group.Key,
                group.Count(d => !d.IsInformational), group.Count(d => d.IsInformational)))
            .ToArray();
        var alerting = hours.Sum(hour => hour.AlertCount);
        var informational = comparison.Discrepancies.Count - alerting;
        var disagreements = comparison.Discrepancies
            .Where(d => utcHour is null || d.Timestamp.UtcDateTime.Hour == utcHour)
            .OrderByDescending(d => d.IsInformational ? 0 : 1)
            .ThenByDescending(d => d.Timestamp)
            .Take(MaxDisagreementRows)
            .Select(ToResponse)
            .ToArray();

        var status = ResolveStatus(providers.Length, comparison.ComparisonCount, alerting);
        var tolerances = currentResolution.Tolerances;
        var method = new SourceAgreementMethodResponse(
            ComparisonWindowSeconds: config.ComparisonWindowSeconds,
            GapThresholdSeconds: GapThresholdSeconds,
            RetentionDays: config.RetentionDays,
            PriceTolerancePercent: tolerances.PriceTolerancePercent,
            QuoteTolerancePercent: tolerances.QuoteTolerancePercent,
            VolumeTolerancePercent: tolerances.VolumeTolerancePercent,
            VolumeMode: tolerances.VolumeMode.ToString(),
            AssetClass: currentResolution.AssetClass,
            Retention: $"Held in memory by this host for up to {config.RetentionDays} days and cleared when the host restarts. " +
                "Only streamed observations that named their provider are compared." +
                (saved is null ? string.Empty : " Differences are also saved about once a minute; the saved rows survive a restart."));

        return new SourceAgreementResponse(
            Symbol: comparison.Symbol,
            UtcDate: comparison.Date,
            EventType: comparison.EventType,
            Status: status,
            StatusExplanation: Explain(status, comparison, providers, alerting, informational, config),
            ComparisonsPerformed: comparison.ComparisonCount,
            AlertingDisagreementCount: alerting,
            InformationalDifferenceCount: informational,
            DisagreementsReturned: disagreements.Length,
            Providers: providers,
            Disagreements: disagreements,
            Method: method,
            ComparedAt: comparison.ComparedAt)
        {
            Hours = hours,
            UtcHour = utcHour,
            Saved = saved
        };
    }

    private static string ResolveStatus(int providerCount, int comparisonCount, int alerting)
    {
        if (alerting > 0)
        {
            return SourceAgreementStatuses.DisagreementRecorded;
        }

        return providerCount switch
        {
            0 => SourceAgreementStatuses.NoObservations,
            1 => SourceAgreementStatuses.SingleSource,
            _ => comparisonCount > 0
                ? SourceAgreementStatuses.WithinTolerance
                : SourceAgreementStatuses.NoConcurrentObservations
        };
    }

    private static string Explain(
        string status,
        CrossProviderComparison comparison,
        IReadOnlyList<SourceAgreementProviderResponse> providers,
        int alerting,
        int informational,
        CrossProviderConfig config)
    {
        var scope = $"{comparison.EventType.ToLowerInvariant()} observations for {comparison.Symbol} on {comparison.Date:yyyy-MM-dd} (UTC)";
        var informationalNote = informational > 0
            ? $" {informational} difference(s) were recorded for information only and are not alerts."
            : string.Empty;

        return status switch
        {
            SourceAgreementStatuses.NoObservations =>
                $"No provider recorded {scope} in the retained comparison history.",
            SourceAgreementStatuses.SingleSource =>
                $"Only {providers[0].Provider} recorded {scope}. Agreement cannot be assessed from one source.",
            SourceAgreementStatuses.NoConcurrentObservations =>
                $"{providers.Count} providers recorded {scope}, but no values were compared by this host using the {config.ComparisonWindowSeconds}-second lookback.",
            SourceAgreementStatuses.WithinTolerance =>
                $"{providers.Count} providers recorded {scope}. Their latest observations were compared {comparison.ComparisonCount:N0} time(s) and " +
                "no alerting differences remain in memory. Older differences may have expired or been displaced. This is not proof that either value is correct." + informationalNote,
            _ =>
                $"{alerting} difference(s) above tolerance remain in memory for {scope}." + informationalNote
        };
    }

    private static SourceAgreementDisagreementResponse ToResponse(ProviderDiscrepancy discrepancy)
    {
        var resolution = discrepancy.PolicyResolution;
        return new SourceAgreementDisagreementResponse(
            ObservedAt: discrepancy.Timestamp,
            Field: discrepancy.Field,
            Provider1: discrepancy.Provider1,
            Value1: discrepancy.Value1,
            Provider2: discrepancy.Provider2,
            Value2: discrepancy.Value2,
            AbsoluteDifference: discrepancy.Difference,
            RelativeDifferencePercent: discrepancy.RelativeDifferencePercent is { } relative
                ? Math.Round(relative, 6, MidpointRounding.ToEven)
                : null,
            TolerancePercent: resolution is { } r ? ToleranceFor(discrepancy.Field, r.Tolerances) : null,
            AssetClass: resolution?.AssetClass,
            Severity: discrepancy.Severity.ToString(),
            Informational: discrepancy.IsInformational)
        {
            Inputs = discrepancy.Inputs is { } pair ? ProjectInputs(pair) : null
        };
    }

    private static SourceAgreementInputs ProjectInputs(ComparisonInputs pair)
    {
        var interval = (pair.FirstAt - pair.SecondAt).Duration();
        var milliseconds = interval.Ticks / (decimal)TimeSpan.TicksPerMillisecond;
        return new SourceAgreementInputs(
            pair.TriggerProvider,
            pair.FirstAt.ToUniversalTime(),
            pair.SecondAt.ToUniversalTime(),
            pair.FirstValue.ToString(CultureInfo.InvariantCulture),
            pair.SecondValue.ToString(CultureInfo.InvariantCulture),
            Math.Abs(pair.FirstValue - pair.SecondValue).ToString(CultureInfo.InvariantCulture),
            milliseconds.ToString(CultureInfo.InvariantCulture));
    }

    internal static double? ToleranceFor(string field, CrossProviderTolerances tolerances) => field switch
    {
        "Price" => tolerances.PriceTolerancePercent,
        "BidPrice" or "AskPrice" => tolerances.QuoteTolerancePercent,
        "Volume" => tolerances.VolumeTolerancePercent,
        _ => null
    };
}
