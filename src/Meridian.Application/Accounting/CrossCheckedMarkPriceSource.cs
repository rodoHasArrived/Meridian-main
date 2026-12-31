using System.Globalization;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.FSharp.Ledger;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Ledger;
using Serilog;

namespace Meridian.Application.Accounting;

/// <summary>
/// Grades a closing mark by corroborating it against a second, independent provider. The price
/// always comes from the primary accounting-close source; the second source only votes on how
/// far to trust it, so a corroboration read can never become the booked price.
/// <list type="bullet">
/// <item><b>High</b>: an independent provider reports a raw close for the same session within tolerance.</item>
/// <item><b>Medium</b>: no independent raw close was available. The mark stays admissible.</item>
/// <item><b>Low</b>: an independent raw close disagrees beyond tolerance. The freshness policy's
/// Medium minimum blocks the mark until an operator investigates.</item>
/// </list>
/// Only raw closes are compared: split- or dividend-adjusted research bars would report false
/// disagreements across corporate actions, so a provider without raw bars counts as unavailable.
/// </summary>
public sealed class CrossCheckedMarkPriceSource : IMarkPriceSource
{
    /// <summary>Close tolerance used when the host supplies none (CrossProviderTolerancePolicy default).</summary>
    public const decimal DefaultTolerancePercent = (decimal)CrossProviderTolerancePolicy.DefaultBackfillCloseTolerancePercent;

    private readonly IMarkPriceSource _primary;
    private readonly Func<IReadOnlyList<IHistoricalDataProvider>> _secondaries;
    private readonly decimal _tolerancePercent;
    private readonly ILogger _log;

    public CrossCheckedMarkPriceSource(
        IMarkPriceSource primary,
        Func<IReadOnlyList<IHistoricalDataProvider>> secondaries,
        decimal tolerancePercent = DefaultTolerancePercent,
        ILogger? log = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _secondaries = secondaries ?? throw new ArgumentNullException(nameof(secondaries));
        if (tolerancePercent <= 0m)
            throw new ArgumentOutOfRangeException(nameof(tolerancePercent), "The close tolerance must be positive.");
        _tolerancePercent = tolerancePercent;
        _log = log ?? LoggingSetup.ForContext<CrossCheckedMarkPriceSource>();
    }

    /// <summary>Wraps the registry's accounting-close source with a cross-check against the same registry.</summary>
    public static CrossCheckedMarkPriceSource ForRegistry(
        ProviderRegistry registry,
        decimal tolerancePercent = DefaultTolerancePercent)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return new CrossCheckedMarkPriceSource(
            new RegisteredHistoricalCloseMarkPriceSource(registry),
            registry.GetBackfillProviders,
            tolerancePercent);
    }

    public async Task<MarkPriceQuote?> GetMarkPriceAsync(string symbol, DateOnly asOf, CancellationToken ct = default)
    {
        var quote = await _primary.GetMarkPriceAsync(symbol, asOf, ct).ConfigureAwait(false);
        // A fabricated close is already classified at the unobservable tier; corroborating it
        // against real data would not make it an observation.
        if (quote is null || quote.PriceAsOf is not { } session || quote.Provenance.IsNonReal())
            return quote;

        var check = quote.Price > 0m
            ? await FindIndependentCloseAsync(symbol.Trim(), session, quote.Source, ct).ConfigureAwait(false)
            : null;
        var comparison = ClosingMarks.Compare(quote.Price, check?.Close, _tolerancePercent);
        if (comparison.IsUnavailable)
        {
            return quote with
            {
                Confidence = MinConfidence(quote.Confidence, DailyPortfolioPriceConfidence.Medium),
                EvidenceReference = quote.EvidenceReference + EvidenceSuffixMarker + "unavailable"
            };
        }

        if (!comparison.IsCompared || check is not { } independent)
        {
            // A malformed primary or unrepresentable discrepancy cannot
            // pass as an uncorroborated, but otherwise admissible, mark.
            var reason = comparison.IsInvalidPrice ? "invalidPrice" : "unrepresentable";
            return quote with
            {
                Confidence = DailyPortfolioPriceConfidence.Low,
                EvidenceReference = quote.EvidenceReference + EvidenceSuffixMarker + reason
            };
        }

        var (provider, close) = independent;
        var differencePercent = comparison.DifferencePercent;
        var agrees = comparison.Agrees;
        if (!agrees)
        {
            _log.Warning(
                "Mark for {Symbol} on {Session} disagrees with independent close from {Provider}: {Price} vs {IndependentClose} ({DifferencePercent}% > {TolerancePercent}%)",
                symbol, session, provider, quote.Price, close, decimal.Round(differencePercent, 4), _tolerancePercent);
        }

        return quote with
        {
            Confidence = agrees
                ? quote.Confidence
                : DailyPortfolioPriceConfidence.Low,
            EvidenceReference = quote.EvidenceReference + string.Create(
                CultureInfo.InvariantCulture,
                $"{EvidenceSuffixMarker}{(agrees ? "agrees" : "disagrees")}&crossCheckProvider={Uri.EscapeDataString(provider)}&crossCheckClose={close:G29}&crossCheckDiffPct={decimal.Round(differencePercent, 6):G29}&crossCheckTolerancePct={_tolerancePercent:G29}")
        };
    }

    private async Task<(string Provider, decimal Close)?> FindIndependentCloseAsync(
        string symbol, DateOnly session, string primarySource, CancellationToken ct)
    {
        foreach (var provider in _secondaries())
        {
            ct.ThrowIfCancellationRequested();
            if (provider.IsSimulated || string.Equals(provider.Name, primarySource, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var bars = await provider.GetAdjustedDailyBarsAsync(symbol, session, session, ct).ConfigureAwait(false);
                foreach (var bar in bars.Where(bar => bar.SessionDate == session && bar.AggregateWindow is not { IsPartial: true }
                             && string.Equals(bar.Symbol?.Trim(), symbol, StringComparison.OrdinalIgnoreCase)))
                {
                    // Same source under another registry name is not independent.
                    if (string.Equals(bar.Source, primarySource, StringComparison.OrdinalIgnoreCase)
                        || DataProvenanceExtensions.IsSimulatedOriginToken(bar.Source))
                        continue;

                    HistoricalBar raw;
                    try
                    {
                        raw = bar.ToHistoricalBar(HistoricalPriceBasis.Raw);
                    }
                    catch (InvalidOperationException)
                    {
                        continue;
                    }

                    if (raw.Close > 0m)
                        return (provider.Name, raw.Close);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "Cross-check close lookup failed for {Symbol} on {Session} from {Provider}", symbol, session, provider.Name);
            }
        }

        return null;
    }

    /// <summary>Query-parameter prefix the cross-check appends to a quote's evidence reference.</summary>
    public const string EvidenceSuffixMarker = "&crossCheck=";

    /// <summary>
    /// The source-record part of an evidence reference, without the cross-check verdict. Use it to
    /// compare two references for the same underlying close.
    /// </summary>
    public static string SourceRecordReference(string evidenceReference)
    {
        ArgumentNullException.ThrowIfNull(evidenceReference);
        var index = evidenceReference.IndexOf(EvidenceSuffixMarker, StringComparison.Ordinal);
        return index < 0 ? evidenceReference : evidenceReference[..index];
    }

    private static DailyPortfolioPriceConfidence MinConfidence(
        DailyPortfolioPriceConfidence current, DailyPortfolioPriceConfidence ceiling)
        => !Enum.IsDefined(current) || current < ceiling ? current : ceiling;
}
