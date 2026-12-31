using Meridian.Contracts.Backfill;
using Meridian.Contracts.Integrity;
using Meridian.ProviderSdk;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Optional capability of a <see cref="IHistoricalDataProvider"/>: daily bars returned together with
/// the evidence of the acquisition that produced them (completeness, refused rows, requested
/// windows never asked for, and the retained receipt identity). The evidence belongs to the call,
/// so concurrent acquisitions from one provider never see each other's evidence.
/// </summary>
/// <remarks>
/// <see cref="IHistoricalDataProvider.GetDailyBarsAsync"/> must return the same bars as
/// <see cref="AcquireDailyBarsAsync"/>. Providers that do not implement this interface are
/// classified <see cref="HistoricalAcquisitionCompleteness.Unattested"/> by
/// <see cref="HistoricalAcquisitionEvidence.AcquireAsync"/>.
/// </remarks>
public interface IHistoricalAcquisitionEvidenceProvider : IHistoricalDataProvider
{
    /// <summary>Acquires daily bars and returns them with this acquisition's evidence.</summary>
    Task<HistoricalDailyBarAcquisition> AcquireDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default);
}

/// <summary>Uniform evidence-bearing acquisition over evidence-capable and legacy providers.</summary>
public static class HistoricalAcquisitionEvidence
{
    /// <summary>
    /// Without a market calendar, an adjusted refresh may span an ordinary
    /// weekend. Even one missing weekday needs separate closure evidence.
    /// This check does not write coverage for any unobserved date.
    /// </summary>
    public static bool CoversDailySessions(DateOnly from, DateOnly through, IEnumerable<DateOnly> observations,
        HistoricalSessionSchedule? schedule)
    {
        var observed = observations.ToHashSet();
        if (schedule is not null)
            return schedule.Sessions.All(date => date < from || date > through || observed.Contains(date));
        for (var current = from.DayNumber; current <= through.DayNumber; current++)
        {
            var date = DateOnly.FromDayNumber(current);
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !observed.Contains(date))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Earlier daily checkpoints could close a session on its first publication.
    /// Keep the old entries intact and use separate resume evidence on affected routes.
    /// </summary>
    public static string DailyCheckpointFeed(IHistoricalDataProvider provider)
    {
        const string version = "closed-daily-v1:";
        if (provider is Alpaca.AlpacaHistoricalDataProvider or Polygon.PolygonHistoricalDataProvider)
            return version + provider.CoverageFeed;

        // A composite's own feed can be "default" regardless of IEX vs SIP
        // or raw vs adjusted. Bind this proof to the ordered route as well.
        var members = provider switch
        {
            CompositeHistoricalDataProvider composite => composite.Providers,
            SourcePolicyHistoricalDataProvider policy => policy.Sources,
            _ => null
        };
        if (members is null)
            return provider.CoverageFeed;
        var identity = new System.Text.StringBuilder();
        var affected = false;
        foreach (var member in members)
        {
            var feed = DailyCheckpointFeed(member);
            affected |= feed != member.CoverageFeed;
            identity.Append(FormattableString.Invariant($"{member.Name.Length}:{member.Name}{feed.Length}:{feed}"));
        }
        return affected ? version + provider.CoverageFeed + ":" + Sha256Digest.ComputeUtf8(identity.ToString())
            : provider.CoverageFeed;
    }

    /// <summary>A policy can change delivery routes without changing the adjusted series.</summary>
    public static bool ServesDailySeries(
        IHistoricalDataProvider provider, string source, string? feed, HistoricalPriceBasis basis) =>
        provider switch
        {
            Alpaca.AlpacaHistoricalDataProvider alpaca =>
                source.Equals(alpaca.Name, StringComparison.OrdinalIgnoreCase) &&
                feed == alpaca.HistoricalFeed && basis == alpaca.RequestedPriceBasis,
            Polygon.PolygonHistoricalDataProvider polygon =>
                source.Equals(polygon.Name, StringComparison.OrdinalIgnoreCase) &&
                feed is null && basis == polygon.DeclaredDailyPriceBasis,
            CompositeHistoricalDataProvider composite =>
                composite.Providers.Any(candidate => ServesDailySeries(candidate, source, feed, basis)),
            SourcePolicyHistoricalDataProvider policy =>
                policy.Sources.Any(candidate => ServesDailySeries(candidate, source, feed, basis)),
            _ => false
        };

    internal static HistoricalAcquisitionAttestation WithOpenDays(
        HistoricalAcquisitionAttestation evidence, IEnumerable<DateOnly> sessions)
    {
        var gaps = sessions.Distinct().Order()
            .Select(static date => new HistoricalAcquisitionGap(date, date, HistoricalAcquisitionGap.OpenDailyWindow)).ToArray();
        // These observations are valid evidence. A day can be unfinished even
        // when no row was rejected and the page chain was complete.
        if (gaps.Length == 0 || evidence.Completeness == HistoricalAcquisitionCompleteness.Failed ||
            (evidence.Completeness == HistoricalAcquisitionCompleteness.Partial && evidence.Gaps.Count == 0))
            return evidence;
        return evidence with
        {
            Completeness = HistoricalAcquisitionCompleteness.Partial,
            Gaps = evidence.Gaps.Union(gaps).ToArray()
        };
    }

    /// <summary>
    /// Acquires daily bars from <paramref name="provider"/>. A provider without evidence capability
    /// is asked through <see cref="IHistoricalDataProvider.GetDailyBarsAsync"/> and its acquisition
    /// is explicitly classified unattested rather than assumed complete.
    /// </summary>
    public static async Task<HistoricalDailyBarAcquisition> AcquireAsync(
        IHistoricalDataProvider provider, string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider is IHistoricalAcquisitionEvidenceProvider evidence)
            return await evidence.AcquireDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);

        HistoricalAcquisitionAttestation? source = null;
        var bars = provider is CompositeHistoricalDataProvider composite
            ? await composite.GetDailyBarsAsync(symbol, from, to, capture: null, ct,
                observeAcquisition: accepted => source = accepted).ConfigureAwait(false)
            : await provider.GetDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return new(bars, WithOpenDays(source ?? HistoricalAcquisitionAttestation.Unattested(provider.Name, bars.Count),
            bars.Where(static bar => bar.AggregateWindow is { IsPartial: true }).Select(static bar => bar.SessionDate)));
    }
}
