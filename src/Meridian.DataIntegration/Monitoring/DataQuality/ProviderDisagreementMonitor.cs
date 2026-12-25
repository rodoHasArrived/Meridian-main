using Meridian.Contracts.DataQuality;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Answers the dispute question from the in-memory window of <see cref="ProviderDiscrepancyHistory"/>, the
/// one record of provider differences: did two providers disagree on a symbol's price beyond tolerance
/// within the <see cref="ProviderDiscrepancyHistory.RecentWindow"/> ending at an instant?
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
/// falls inside the window. The window and the instant are on the history's receipt clock
/// (when this host received each difference), never the providers' event time, so a feed whose
/// clock is skewed cannot move a disagreement into or out of the window. Disagreements received after the
/// instant are ignored (no look-ahead). The answer is display evidence; it never blocks or alters an order.
/// </para>
/// <para>
/// Without a history (the host saves no provider differences) every lookup fails, so orders are journaled
/// as not monitored rather than as free of dispute. The window is in memory only: for the first
/// <see cref="ProviderDiscrepancyHistory.RecentWindow"/> after a restart it holds less than a full window.
/// </para>
/// </remarks>
public sealed class ProviderDisagreementMonitor : IProviderDisagreementSource
{
    private static readonly ILogger Log = LoggingSetup.ForContext<ProviderDisagreementMonitor>();

    private readonly ProviderDiscrepancyHistory? _history;
    private readonly Func<string, CrossProviderToleranceResolution> _resolve;
    private readonly TimeSpan _window = ProviderDiscrepancyHistory.RecentWindow;

    /// <param name="history">The saved provider differences; null when the host keeps none.</param>
    /// <param name="resolveTolerances">The tolerance in force for a symbol now.</param>
    public ProviderDisagreementMonitor(
        ProviderDiscrepancyHistory? history,
        Func<string, CrossProviderToleranceResolution> resolveTolerances)
    {
        _history = history;
        _resolve = resolveTolerances ?? throw new ArgumentNullException(nameof(resolveTolerances));
    }

    /// <summary>Uses the running quality monitor's history and its comparison's live policy and asset-class lookup.</summary>
    public ProviderDisagreementMonitor(DataQualityMonitoringService quality)
        : this((quality ?? throw new ArgumentNullException(nameof(quality))).DiscrepancyHistory, ResolverFor(quality.CrossProvider))
    {
    }

    private static Func<string, CrossProviderToleranceResolution> ResolverFor(CrossProviderComparisonService comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        return symbol => comparison.ResolvePolicy(symbol);
    }

    /// <inheritdoc />
    public ProviderDisagreementEvidence? GetCurrentDisagreement(string symbol)
        => _history is null ? null : GetDisagreement(symbol, _history.Clock.GetUtcNow());

    /// <inheritdoc />
    public ProviderDisagreementLookup LookUpCurrentDisagreement(string symbol)
    {
        if (_history is null || string.IsNullOrWhiteSpace(symbol))
            return ProviderDisagreementLookup.Failed;
        var trimmed = symbol.Trim();
        try
        {
            return ProviderDisagreementLookup.Answered(Evaluate(trimmed, _history.Clock.GetUtcNow()));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Provider disagreement lookup failed for {Symbol}", trimmed);
            return ProviderDisagreementLookup.Failed;
        }
    }

    /// <inheritdoc />
    public ProviderDisagreementEvidence? GetDisagreement(string symbol, DateTimeOffset asOf)
    {
        if (_history is null || string.IsNullOrWhiteSpace(symbol))
            return null;
        var trimmed = symbol.Trim();
        try
        {
            return Evaluate(trimmed, asOf);
        }
        catch (Exception ex)
        {
            // Display-only evidence: a failing lookup must never reach the order path.
            Log.Debug(ex, "Provider disagreement lookup failed for {Symbol}", trimmed);
            return null;
        }
    }

    /// <summary>The dispute answer for a trimmed symbol; throws when the window or the tolerance resolver fails.</summary>
    private ProviderDisagreementEvidence? Evaluate(string trimmed, DateTimeOffset asOf)
    {
        var candidates = _history!.GetRecent(trimmed, asOf - _window, asOf);
        if (candidates.Count == 0)
            return null;

        var resolution = _resolve(trimmed);
        RecentProviderDifference? best = null;
        double bestTolerance = 0;
        var count = 0;
        foreach (var item in candidates)
        {
            if (ToleranceForField(item.Field, resolution.Tolerances) is not { } tolerance
                || (double)item.RelativeDifferencePercent <= tolerance)
                continue;
            count++;
            if (best is not { } held || item.RelativeDifferencePercent > held.RelativeDifferencePercent
                || (item.RelativeDifferencePercent == held.RelativeDifferencePercent && item.ReceivedAt > held.ReceivedAt))
            {
                best = item;
                bestTolerance = tolerance;
            }
        }

        if (best is not { } chosen)
            return null;
        return new ProviderDisagreementEvidence(
            Symbol: trimmed.ToUpperInvariant(),
            Field: chosen.Field,
            Provider1: chosen.Provider1,
            Provider2: chosen.Provider2,
            MagnitudeBasisPoints: decimal.Round(chosen.RelativeDifferencePercent * 100m, 4, MidpointRounding.AwayFromZero),
            TolerancePercent: bestTolerance,
            AssetClass: resolution.AssetClass,
            ObservedAt: chosen.ObservedAt,
            AsOf: asOf,
            WindowSeconds: (int)_window.TotalSeconds,
            DisagreementCount: count,
            RecordedAt: chosen.ReceivedAt);
    }

    /// <summary>The tolerance that governs a price field; null for fields that never put a symbol in dispute.</summary>
    internal static double? ToleranceForField(string? field, CrossProviderTolerances tolerances) => field switch
    {
        "Price" => tolerances.PriceTolerancePercent,
        "BidPrice" or "AskPrice" => tolerances.QuoteTolerancePercent,
        _ => null
    };
}
