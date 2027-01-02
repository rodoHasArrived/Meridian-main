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
        => DailyCheckpointFeed(provider, checkSipCutoff: true);

    /// <summary>
    /// Older coverage can identify an adjusted series that needs a coherent refresh.
    /// It cannot certify that a window closed, including on routes that used SIP.
    /// </summary>
    public static IEnumerable<string> SupersededDailyCheckpointFeeds(IHistoricalDataProvider provider)
    {
        var current = DailyCheckpointFeed(provider);
        var legacy = CoverageLabel(provider, PolicyLabels.Display);
        if (current == provider.CoverageFeed)
        {
            // Date-only sources can also hold adjusted prices under the previous policy label.
            if (legacy != current)
                yield return legacy;
            yield break;
        }

        // A feed cutoff and the policy label can migrate independently. Read each
        // distinct earlier identity once, never the currently admitted identity.
        var seen = new HashSet<string>(StringComparer.Ordinal) { current, provider.CoverageFeed };
        yield return provider.CoverageFeed;
        if (seen.Add(legacy))
            yield return legacy;
        foreach (var labels in new[] { PolicyLabels.Current, PolicyLabels.RevisionPins, PolicyLabels.Display })
        {
            foreach (var checkSip in new[] { false, true })
            {
                var beforeSessionDates = DailyCheckpointFeed(provider, checkSip, labels, trackSessionDates: false);
                if (seen.Add(beforeSessionDates))
                    yield return beforeSessionDates;
            }
            var beforeCutoff = DailyCheckpointFeed(provider, checkSipCutoff: false, labels);
            if (seen.Add(beforeCutoff))
                yield return beforeCutoff;
            if (labels != PolicyLabels.Current)
            {
                var afterCutoff = DailyCheckpointFeed(provider, checkSipCutoff: true, labels);
                if (seen.Add(afterCutoff))
                    yield return afterCutoff;
            }
            if (provider is not CompositeHistoricalDataProvider && legacy == provider.CoverageFeed)
                yield break;
        }
    }

    // Revision pins were framed before ordinary allowlists. A composite can contain both.
    private enum PolicyLabels { Display, RevisionPins, Current }

    // A display label can refer to several different policies. Read it only as
    // evidence of prices we may have to replace, never as permission to skip.
    private static string CoverageLabel(IHistoricalDataProvider provider, PolicyLabels labels)
    {
        if (labels == PolicyLabels.Current || provider is not SourcePolicyHistoricalDataProvider policy ||
            (labels == PolicyLabels.RevisionPins && policy.Policy.HasRevisionPins()))
            return provider.CoverageFeed;
        return "policy:" + policy.Policy.Describe();
    }

    // These adapters previously published date-only observations. Keep the
    // pre-migration route digest available for adjusted replacement checks.
    private static bool TracksSessionDate(IHistoricalDataProvider provider) =>
        provider is YahooFinance.YahooFinanceHistoricalDataProvider or AlphaVantage.AlphaVantageHistoricalDataProvider
            || provider is InteractiveBrokers.IBHistoricalDataProvider && provider.DeclaredDailyPriceBasis == HistoricalPriceBasis.FullyAdjusted;

    private static string DailyCheckpointFeed(
        IHistoricalDataProvider provider, bool checkSipCutoff, PolicyLabels labels = PolicyLabels.Current,
        bool trackSessionDates = true)
    {
        const string version = "closed-daily-v1:";
        if (checkSipCutoff && provider is Alpaca.AlpacaHistoricalDataProvider { HistoricalFeed: "sip" })
            return "closed-daily-v2:" + provider.CoverageFeed;
        if (provider is Alpaca.AlpacaHistoricalDataProvider or Polygon.PolygonHistoricalDataProvider ||
            trackSessionDates && TracksSessionDate(provider))
            return version + provider.CoverageFeed;

        // A composite's own feed can be "default" regardless of IEX vs SIP
        // or raw vs adjusted. Bind this proof to the ordered route as well.
        var members = provider switch
        {
            CompositeHistoricalDataProvider composite => composite.Providers,
            SourcePolicyHistoricalDataProvider policy => policy.Sources,
            _ => null
        };
        var label = CoverageLabel(provider, labels);
        if (members is null)
            return label;
        var identity = new System.Text.StringBuilder();
        var affected = false;
        foreach (var member in members)
        {
            // Keep excluded members in the ordered digest. When an old label
            // admits multiple readings, today's pins cannot exclude an earlier read.
            var mayHaveUsedMember = label != provider.CoverageFeed ||
                provider is not SourcePolicyHistoricalDataProvider route || AllowsSource(route, member);
            var feed = DailyCheckpointFeed(member, checkSipCutoff && mayHaveUsedMember, labels,
                trackSessionDates && mayHaveUsedMember);
            // A wrapper's default feed cannot identify an inner policy, even
            // if all of that policy's suppliers report only a date.
            affected |= feed != CoverageLabel(member, labels) ||
                (labels == PolicyLabels.Current && member is SourcePolicyHistoricalDataProvider);
            identity.Append(FormattableString.Invariant($"{member.Name.Length}:{member.Name}{feed.Length}:{feed}"));
        }
        return affected ? version + label + ":" + Sha256Digest.ComputeUtf8(identity.ToString()) : label;
    }

    private static bool AllowsSource(SourcePolicyHistoricalDataProvider route, IHistoricalDataProvider member) =>
        route.Policy.PinnedSources is not { Count: > 0 } pins ||
        pins.Any(pin => pin.Trim().Equals(member.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every adjusted series needs coherent prices. Only some sources attest window closure.</summary>
    public readonly record struct DailyPriceSeries(string Source, string? Feed, HistoricalPriceBasis Basis, bool TracksWindows)
    {
        public bool CanClose(string source, string? feed, HistoricalPriceBasis basis) =>
            TracksWindows && Source.Equals(source, StringComparison.OrdinalIgnoreCase) && Feed == feed && Basis == basis;
    }

    /// <summary>
    /// Identify series that this route can refresh. For a concrete request, use the same
    /// eligibility decision as acquisition. Health can change rank but never eligibility.
    /// </summary>
    public static IEnumerable<DailyPriceSeries> DailySeries(
        IHistoricalDataProvider provider, string? symbol = null, DateOnly? from = null, DateOnly? to = null)
    {
        switch (provider)
        {
            case Alpaca.AlpacaHistoricalDataProvider alpaca:
                return [new(alpaca.Name, alpaca.HistoricalFeed, alpaca.RequestedPriceBasis, true)];
            case Polygon.PolygonHistoricalDataProvider polygon:
                return [new(polygon.Name, null, polygon.DeclaredDailyPriceBasis, true)];
            case CompositeHistoricalDataProvider composite:
                return composite.Providers.SelectMany(member => DailySeries(member, symbol, from, to));
            case SourcePolicyHistoricalDataProvider policy:
                var eligible = symbol is null ? null : HistoricalSourceResolver.Resolve(
                    policy.Policy.ToRequirement(symbol, from, to), policy.Candidates).EligibleInOrder;
                return policy.Sources.Where(member =>
                        eligible?.Contains(member.Name, StringComparer.OrdinalIgnoreCase) ?? AllowsSource(policy, member))
                    .SelectMany(member => DailySeries(member, symbol, from, to));
            default:
                return [new(provider.Name, null, provider.DeclaredDailyPriceBasis, TracksSessionDate(provider))];
        }
    }

    /// <summary>A policy can change delivery routes without changing the adjusted series.</summary>
    public static bool ServesDailySeries(
        IHistoricalDataProvider provider, string source, string? feed, HistoricalPriceBasis basis) =>
        DailySeries(provider).Any(series => series.CanClose(source, feed, basis));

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
