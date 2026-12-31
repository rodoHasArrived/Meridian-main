using System.Collections.Immutable;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Core.Config;
using Meridian.Execution.Logging;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Cross-validates bars returned by one provider against a second provider for the
/// <see cref="CompositeHistoricalDataProvider"/>, logging any material price discrepancies and returning a typed
/// <see cref="ProviderCrossValidationResult"/> for the run's provenance receipt.
/// Extracted so the composite provider does not own validation logic directly
/// (single-responsibility collaborator). Validation is best-effort: failures are logged and
/// never propagate to the data path.
/// </summary>
internal sealed class CrossProviderValidator
{
    private readonly IReadOnlyList<IHistoricalDataProvider> _providers;
    private readonly Func<string, string, CancellationToken, Task<string>> _resolveSymbolForProvider;
    private readonly ILogger _log;
    private readonly Func<CrossProviderTolerancePolicy> _policy;
    private readonly Func<IHistoricalDataProvider, CancellationToken, ValueTask<IDisposable?>> _admit;
    private readonly Action<IHistoricalDataProvider, Exception> _recordFailure;

    /// <param name="admitComparison">
    /// Applies the caller's admission controls to the comparison request. Returns a lease held for the
    /// request, or null to skip the comparison without calling the provider. Defaults to always admitting.
    /// </param>
    /// <param name="recordComparisonFailure">Feeds a failed comparison request back into the caller's provider state.</param>
    public CrossProviderValidator(
        IReadOnlyList<IHistoricalDataProvider> providers,
        Func<string, string, CancellationToken, Task<string>> resolveSymbolForProvider,
        ILogger log,
        Func<CrossProviderTolerancePolicy>? policy = null,
        Func<IHistoricalDataProvider, CancellationToken, ValueTask<IDisposable?>>? admitComparison = null,
        Action<IHistoricalDataProvider, Exception>? recordComparisonFailure = null)
    {
        _providers = providers;
        _resolveSymbolForProvider = resolveSymbolForProvider;
        _log = log;
        _policy = policy ?? (static () => CrossProviderTolerancePolicy.Default);
        _admit = admitComparison ?? (static (_, _) => ValueTask.FromResult<IDisposable?>(NoLease.Instance));
        _recordFailure = recordComparisonFailure ?? (static (_, _) => { });
    }

    /// <summary>The tolerance policy that the next comparison will use.</summary>
    public CrossProviderTolerancePolicy CurrentPolicy => _policy();

    /// <summary>
    /// Validate <paramref name="bars"/> (from <paramref name="sourceProvider"/>) against the first
    /// other available provider, comparing closes on the policy's number of bars (default: first 5
    /// bars, 1%) against the policy's backfill close tolerance.
    /// </summary>
    /// <returns>
    /// A typed outcome. A missing, empty, failed or non-overlapping comparison is reported as such and
    /// never as agreement. Symbols that fail the receipt symbol allowlist are recorded as
    /// <see cref="WithheldSymbol"/>.
    /// </returns>
    public async Task<ProviderCrossValidationResult> ValidateAsync(
        IReadOnlyList<HistoricalBar> bars,
        string symbol,
        DateOnly? from,
        DateOnly? to,
        string sourceProvider,
        CancellationToken ct)
    {
        var policy = _policy();
        var receiptSymbol = ProviderProvenanceLabels.IsSymbol(symbol) ? symbol : WithheldSymbol;
        var sourceId = ProviderProvenanceLabels.ProviderId(sourceProvider);

        ProviderCrossValidationResult Result(string? comparisonId, string status, int compared = 0, int discrepancies = 0,
            ImmutableArray<ProviderCrossValidationDiscrepancy>? samples = null) =>
            new(receiptSymbol, sourceId, comparisonId, status, compared, discrepancies,
                policy.BackfillCloseTolerancePercent, policy.BackfillBarsToCompare, samples ?? []);

        var sourceIsSimulated = _providers.FirstOrDefault(p =>
            string.Equals(p.Name, sourceProvider, StringComparison.OrdinalIgnoreCase))?.IsSimulated ?? false;
        var validationProvider = _providers.FirstOrDefault(p =>
            !string.Equals(p.Name, sourceProvider, StringComparison.OrdinalIgnoreCase) && p.IsSimulated == sourceIsSimulated);
        if (validationProvider is null)
            return Result(null, ProviderCrossValidationStatus.NoComparisonProvider);

        var comparisonId = ProviderProvenanceLabels.ProviderId(validationProvider.Name);
        try
        {
            // Resolve the symbol for the validation provider too — providers can use
            // different symbol formats (e.g. "AAPL" vs "aapl.us"), and validating with
            // the unresolved symbol silently compares against the wrong (or no) data.
            var resolvedSymbol = await _resolveSymbolForProvider(symbol, validationProvider.Name, ct).ConfigureAwait(false);
            using var lease = await _admit(validationProvider, ct).ConfigureAwait(false);
            if (lease is null)
                return Result(comparisonId, ProviderCrossValidationStatus.ComparisonSkipped);

            IReadOnlyList<HistoricalBar> validationBars;
            try
            {
                validationBars = validationProvider is Polygon.PolygonHistoricalDataProvider polygon
                    ? (await polygon.AcquireResolvedDailyAsync(symbol, resolvedSymbol, from, to, ct).ConfigureAwait(false)).Bars
                    : await validationProvider.GetDailyBarsAsync(resolvedSymbol, from, to, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                _recordFailure(validationProvider, ex);
                throw;
            }

            if (validationBars.Count == 0)
                return Result(comparisonId, ProviderCrossValidationStatus.ComparisonEmpty);

            var tolerance = (decimal)policy.BackfillCloseTolerancePercent / 100m;
            var sourceBars = UniqueSessions(bars.Where(bar => string.Equals(bar.Symbol, symbol, StringComparison.OrdinalIgnoreCase)));
            var compared = policy.BackfillBarsToCompare is { } limit ? sourceBars.Take(limit) : sourceBars;
            var bySession = UniqueSessions(validationBars
                .Where(bar => string.Equals(bar.Symbol, resolvedSymbol, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(bar.Symbol, symbol, StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(bar => bar.SessionDate);
            var barsCompared = 0;
            var discrepancies = 0;
            var samples = ImmutableArray.CreateBuilder<ProviderCrossValidationDiscrepancy>();
            foreach (var bar in compared)
            {
                if (!bySession.TryGetValue(bar.SessionDate, out var matchingBar) ||
                    bar.PriceBasis == HistoricalPriceBasis.Unknown || !Enum.IsDefined(bar.PriceBasis) ||
                    bar.PriceBasis != matchingBar.PriceBasis || bar.Close == 0)
                    continue;

                barsCompared++;
                var closeDiff = Math.Abs(bar.Close - matchingBar.Close) / bar.Close;
                if (closeDiff <= tolerance)
                    continue;

                discrepancies++;
                if (samples.Count < ProviderCrossValidationResult.MaxSamples)
                    samples.Add(new(bar.SessionDate, bar.Close, matchingBar.Close, MidpointBps(bar.Close, matchingBar.Close)));
                _log.Debug("Price discrepancy on {Date}: {Provider1}={Price1}, {Provider2}={Price2}",
                    bar.SessionDate, sourceProvider, bar.Close, validationProvider.Name, matchingBar.Close);
            }

            if (discrepancies > 0)
            {
                _log.Warning("Found {Count} price discrepancies between {Provider1} and {Provider2} for {Symbol} above {TolerancePercent}%",
                    discrepancies, sourceProvider, validationProvider.Name, LogSanitizer.Sanitize(symbol), policy.BackfillCloseTolerancePercent);
            }

            var status = barsCompared == 0
                ? ProviderCrossValidationStatus.NotCompared
                : discrepancies > 0 ? ProviderCrossValidationStatus.Discrepant : ProviderCrossValidationStatus.Agreed;
            return Result(comparisonId, status, barsCompared, discrepancies, samples.ToImmutable());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Cross-validation failed for {Symbol}", LogSanitizer.Sanitize(symbol));
            return Result(comparisonId, ProviderCrossValidationStatus.ComparisonFailed);
        }
    }

    private static IEnumerable<HistoricalBar> UniqueSessions(IEnumerable<HistoricalBar> bars)
        => bars.Where(static bar => bar.AggregateWindow is not { IsPartial: true })
            .GroupBy(bar => bar.SessionDate)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single());

    private sealed class NoLease : IDisposable
    {
        public static readonly NoLease Instance = new();
        public void Dispose() { }
    }

    /// <summary>Symbol label recorded when the requested symbol fails the receipt allowlist.</summary>
    public const string WithheldSymbol = "withheld";

    /// <summary>Absolute close difference in basis points against the midpoint of both closes.</summary>
    internal static decimal MidpointBps(decimal source, decimal comparison)
    {
        var midpoint = (source + comparison) / 2m;
        return midpoint == 0m ? 0m : Math.Round(Math.Abs(source - comparison) / midpoint * 10_000m, 2);
    }
}
