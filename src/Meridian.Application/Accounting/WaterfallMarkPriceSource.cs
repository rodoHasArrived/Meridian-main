using System.Threading;
using Meridian.Contracts.Operations;
using Meridian.Core.Logging;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Serilog;

namespace Meridian.Application.Accounting;

/// <summary>
/// One priority tier in a price-source waterfall: a mark-price source, the ASC 820 fair-value
/// level that prices from it should carry, and a human-readable label for evidence and logging.
/// </summary>
/// <param name="Source">The underlying mark-price source (e.g. exchange close, vendor composite, matrix model, manual).</param>
/// <param name="Level">Fair-value level stamped on quotes from this tier when the tier's source did not classify the price itself.</param>
/// <param name="Label">Descriptive tier label (e.g. "exchange-close", "vendor-composite", "matrix-model", "manual").</param>
public sealed record PriceSourceTier(IMarkPriceSource Source, FairValueLevel Level, string Label)
{
    /// <summary>In governed valuation only, allow a lower tier when age alone disqualifies this mark.</summary>
    public bool ContinueIfStale { get; init; }
}

/// <summary>One observed source decision, in the exact order consulted.</summary>
public sealed record MarkTierAttempt(string Label, MarkPriceQuote? Quote, MarkStatus Status, MarkTierAction Action, bool ContinueIfStale);

/// <summary>First available source and the number of tiers consulted, including any misses.
/// No tier can waive the downstream valuation freshness policy.</summary>
public readonly record struct MarkPriceSelection(MarkPriceQuote? Quote, string? TierLabel, int TiersConsulted)
{
    /// <summary>Populated for policy-aware valuation. Rejected evidence cannot be used as a selected quote.</summary>
    public IReadOnlyList<MarkTierAttempt> Attempts { get; init; } = [];
    public MarkPriceQuote? RejectedQuote { get; init; }
    public bool UsedFallback => Quote is not null && TiersConsulted > 1;
}

/// <summary>Source selection scoped to the position and its resolved freshness policy.</summary>
public sealed record PositionMarkSelection(MarkToMarketCarryingValueKey Position, ValuationFreshnessPolicy Policy, MarkPriceSelection Selection);

/// <summary>
/// Resolves the first available quote. During governed valuation an explicitly configured
/// tier may also advance past an otherwise sound stale real mark (exchange close →
/// vendor composite → matrix/model → manual). The resolving tier's <see cref="PriceSourceTier.Level"/>
/// classifies the quote unless the tier's own source already assigned a fair-value level. Returns
/// null when no tier can price the symbol, so the caller surfaces the gap rather than marking at cost.
/// </summary>
public sealed class WaterfallMarkPriceSource : IMarkPriceSource
{
    private readonly IReadOnlyList<PriceSourceTier> _tiers;
    private readonly ILogger _log;

    public WaterfallMarkPriceSource(IReadOnlyList<PriceSourceTier> tiers, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        if (tiers.Count == 0)
            throw new ArgumentException("At least one price-source tier is required.", nameof(tiers));
        if (tiers.Any(static tier => tier is null || tier.Source is null))
            throw new ArgumentException("Every price-source tier and its source must be non-null.", nameof(tiers));

        if (tiers.Any(static tier => string.IsNullOrWhiteSpace(tier.Label)))
            throw new ArgumentException("Every price-source tier requires a label for evidence.", nameof(tiers));

        _tiers = tiers.ToArray();
        _log = log ?? LoggingSetup.ForContext<WaterfallMarkPriceSource>();
    }

    public async Task<MarkPriceQuote?> GetMarkPriceAsync(string symbol, DateOnly asOf, CancellationToken ct = default) =>
        (await SelectAsync(symbol, asOf, ct).ConfigureAwait(false)).Quote;

    /// <summary>Returns the source decision and the corresponding quote in one pass.</summary>
    public ValueTask<MarkPriceSelection> SelectAsync(string symbol, DateOnly asOf, CancellationToken ct = default) =>
        SelectCoreAsync(symbol, asOf, null, ct);

    /// <summary>Consult tiers lazily under the exact policy resolved for preview or posting.</summary>
    public ValueTask<MarkPriceSelection> SelectForValuationAsync(
        string symbol, DateOnly asOf, ValuationFreshnessPolicy policy, CancellationToken ct = default) =>
        SelectCoreAsync(symbol, asOf, policy ?? throw new ArgumentNullException(nameof(policy)), ct);

    private async ValueTask<MarkPriceSelection> SelectCoreAsync(
        string symbol, DateOnly asOf, ValuationFreshnessPolicy? policy, CancellationToken ct)
    {
        List<MarkTierAttempt>? attempts = policy is null ? null : [];
        MarkPriceQuote? firstStale = null;
        var consulted = 0;
        foreach (var tier in _tiers)
        {
            ct.ThrowIfCancellationRequested();

            consulted++;
            var quote = await tier.Source.GetMarkPriceAsync(symbol, asOf, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (quote is not null)
                quote = quote with { Level = FairValueLevelPolicy.Resolve(quote.Level, tier.Level, quote.Provenance) };

            if (policy is not null)
            {
                // Never replace an observed price with a fabricated one. An initial
                // synthetic mark still carries its own unobservable classification.
                var hasEvidence = quote is not null && !string.IsNullOrWhiteSpace(quote.Source)
                    && !string.IsNullOrWhiteSpace(quote.EvidenceReference);
                var real = quote?.Provenance == DataProvenance.Real;
                var decision = policy.EvaluateTier(asOf, quote?.PriceAsOf, quote?.Confidence, quote?.Price,
                    allowStaleFallback: tier.ContinueIfStale && real,
                    supportedEvidence: hasEvidence && (firstStale is null || real));
                attempts!.Add(new(tier.Label, quote, decision.Assessment.Status, decision.Action, tier.ContinueIfStale));
                if (decision.Action == MarkTierAction.Advance)
                {
                    firstStale ??= quote;
                    continue;
                }
                if (decision.Action != MarkTierAction.Select)
                    return new(null, null, consulted) { Attempts = attempts.AsReadOnly(), RejectedQuote = quote };
            }
            if (quote is null)
                continue;

            _log.Debug(
                "Priced {Symbol} as of {AsOf} from tier {Tier} at fair-value {Level} (origin {Provenance})",
                symbol, asOf, tier.Label, quote.Level, quote.Provenance.Token());
            return new(quote, tier.Label, consulted) { Attempts = attempts is null ? [] : attempts.AsReadOnly() };
        }

        _log.Warning("No price-source tier produced a mark for {Symbol} as of {AsOf}", symbol, asOf);
        return new(null, null, consulted) { Attempts = attempts is null ? [] : attempts.AsReadOnly(), RejectedQuote = firstStale };
    }
}
