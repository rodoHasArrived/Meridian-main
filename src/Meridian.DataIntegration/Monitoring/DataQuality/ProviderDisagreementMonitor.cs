using Meridian.Contracts.DataQuality;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Answers the dispute question from the store's in-memory index: did two providers disagree on a
/// symbol's price beyond tolerance within the dispute window ending at an instant?
/// </summary>
/// <remarks>
/// <para>
/// Only price fields count (<c>Price</c>, <c>BidPrice</c>, <c>AskPrice</c>); volume and informational
/// differences never put a symbol in dispute. A retained disagreement qualifies only when its relative
/// difference also exceeds the tolerance resolved for the symbol's asset class at query time, so a later
/// loosening narrows the answer. Recorded evidence cannot be widened: a tightening cannot reveal
/// differences that were inside the tolerance when they were compared, because those were never recorded.
/// </para>
/// <para>
/// The comparison records disagreements, not agreements, so a dispute ends when no qualifying record
/// falls inside the window. Disagreements observed after the instant are ignored (no look-ahead).
/// The answer is display evidence; it never blocks or alters an order.
/// </para>
/// </remarks>
public sealed class ProviderDisagreementMonitor : IProviderDisagreementSource
{
    private static readonly ILogger Log = LoggingSetup.ForContext<ProviderDisagreementMonitor>();

    private readonly JsonlProviderDiscrepancyStore _store;
    private readonly Func<string, CrossProviderToleranceResolution> _resolve;
    private readonly TimeSpan _window;

    public ProviderDisagreementMonitor(
        JsonlProviderDiscrepancyStore store,
        Func<string, CrossProviderToleranceResolution> resolveTolerances)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _resolve = resolveTolerances ?? throw new ArgumentNullException(nameof(resolveTolerances));
        _window = TimeSpan.FromSeconds(store.Options.DisputeWindowSeconds);
    }

    /// <summary>Uses the running comparison monitor's live policy and asset-class lookup.</summary>
    public ProviderDisagreementMonitor(JsonlProviderDiscrepancyStore store, CrossProviderComparisonService comparison)
        : this(store, ResolverFor(comparison))
    {
    }

    private static Func<string, CrossProviderToleranceResolution> ResolverFor(CrossProviderComparisonService comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        return symbol => comparison.ResolvePolicy(symbol);
    }

    /// <inheritdoc />
    public ProviderDisagreementEvidence? GetDisagreement(string symbol, DateTimeOffset asOf)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return null;
        var trimmed = symbol.Trim();
        try
        {
            var candidates = _store.GetRecent(trimmed, asOf - _window, asOf);
            if (candidates.Count == 0)
                return null;

            var resolution = _resolve(trimmed);
            ProviderDiscrepancyRecord? best = null;
            double bestTolerance = 0;
            var count = 0;
            foreach (var record in candidates)
            {
                if (record.IsInformational || record.RelativeDifferencePercent is not { } difference
                    || ToleranceForField(record.Field, resolution.Tolerances) is not { } tolerance
                    || (double)difference <= tolerance)
                    continue;
                count++;
                if (best is null || difference > best.RelativeDifferencePercent
                    || (difference == best.RelativeDifferencePercent && record.ObservedAt > best.ObservedAt))
                {
                    best = record;
                    bestTolerance = tolerance;
                }
            }

            if (best is null)
                return null;
            return new ProviderDisagreementEvidence(
                Symbol: best.Symbol,
                Field: best.Field,
                Provider1: best.Provider1,
                Provider2: best.Provider2,
                MagnitudeBasisPoints: decimal.Round(best.RelativeDifferencePercent!.Value * 100m, 4, MidpointRounding.AwayFromZero),
                TolerancePercent: bestTolerance,
                AssetClass: resolution.AssetClass,
                ObservedAt: best.ObservedAt,
                AsOf: asOf,
                WindowSeconds: (int)_window.TotalSeconds,
                DisagreementCount: count);
        }
        catch (Exception ex)
        {
            // Display-only evidence: a failing lookup must never reach the order path.
            Log.Debug(ex, "Provider disagreement lookup failed for {Symbol}", trimmed);
            return null;
        }
    }

    /// <summary>The tolerance that governs a price field; null for fields that never put a symbol in dispute.</summary>
    internal static double? ToleranceForField(string? field, CrossProviderTolerances tolerances) => field switch
    {
        "Price" => tolerances.PriceTolerancePercent,
        "BidPrice" or "AskPrice" => tolerances.QuoteTolerancePercent,
        _ => null
    };
}
