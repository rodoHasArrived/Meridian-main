using Meridian.Contracts.Backtesting;
using Meridian.Domain.Events;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;

namespace Meridian.Backtesting.Engine;

/// <summary>What a run reads from storage about its symbols before the replay starts.</summary>
public sealed partial class BacktestEngine
{
    /// <summary>
    /// Explicit request events always win. Otherwise, when the request opts in, events come from
    /// the configured source. The opt-in fails closed rather than silently running without events
    /// or counting each action twice on back-adjusted prices.
    /// </summary>
    private async Task<IReadOnlyList<AssetEvent>?> ResolveAssetEventsAsync(
        BacktestRequest request,
        IReadOnlyCollection<string> universe,
        List<string> symbolChangesNotReplayed,
        CancellationToken ct)
    {
        if (request.CorporateActionMode == BacktestCorporateActionMode.RawPricesWithCanonicalEvents ||
            request.AssetEvents is not null || !request.PopulateAssetEventsFromSecurityMaster)
        {
            return request.AssetEvents;
        }

        if (request.AdjustForCorporateActions)
        {
            throw new InvalidOperationException(
                "PopulateAssetEventsFromSecurityMaster requires AdjustForCorporateActions = false: " +
                "back-adjusted prices already contain dividends and splits, so applying them as asset events would count them twice.");
        }

        var source = assetEventSource ?? AssetEventSource;
        if (source is null)
        {
            throw new InvalidOperationException(
                "PopulateAssetEventsFromSecurityMaster was requested but no Security Master asset-event source is configured on this host.");
        }

        var (assetEvents, notReplayed) = await StoredAssetEvents.LoadAsync(source, universe, request.From, request.To, ct).ConfigureAwait(false);
        symbolChangesNotReplayed.AddRange(notReplayed);
        logger.LogInformation(
            "Populated {Count} asset events from the Security Master for {SymbolCount} symbols",
            assetEvents.Count,
            universe.Count);
        return assetEvents;
    }

    /// <summary>
    /// Stored corporate actions between the start of a warm-up and the window. They are never posted,
    /// because nothing is held then; they say where the warm-up's unadjusted prices change level.
    /// Actions that cannot be read are reported rather than ending the run: a strategy that carries
    /// no prices into the window is unaffected.
    /// </summary>
    private async Task<(IReadOnlyList<AssetEvent> Actions, string? Error)> LoadWarmupActionsAsync(
        BacktestRequest request,
        IBacktestAssetEventSource? storedActionSource,
        IReadOnlySet<string> universe,
        DateOnly warmupStart,
        CancellationToken ct)
    {
        var source = storedActionSource
            ?? (request.PopulateAssetEventsFromSecurityMaster && request.AssetEvents is null ? assetEventSource ?? AssetEventSource : null);
        if (source is null)
            return ([], null);

        try
        {
            var stored = await source.GetAssetEventsAsync(universe.ToArray(), warmupStart, request.From.AddDays(-1), ct).ConfigureAwait(false);
            var supplied = (request.AssetEvents ?? [])
                .Where(action => DateOnly.FromDateTime(action.EffectiveAt.UtcDateTime) is var date && date >= warmupStart && date < request.From)
                .ToArray();
            return (SecurityMasterBacktestAssetEventSource.Merge(stored, supplied), null);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Corporate actions during the warm-up from {WarmupFrom} could not be read", warmupStart);
            return ([], ex.Message);
        }
    }

    /// <summary>
    /// The last date inside the window on which each symbol recorded as delisted has stored data, so
    /// a gap in the middle of its history is not taken for the delisting. Only the delisting sweep
    /// reads these dates; no later price reaches the strategy.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, DateOnly>> FindDelistedDataEndsAsync(
        IReadOnlyList<string> replaySymbols,
        BacktestRequest request,
        IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions,
        StudyReplayInputs? studyInputs,
        CancellationToken ct)
    {
        var ends = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        var delisted = replaySymbols
            .Where(symbol => request.DelistedSymbols?.Contains(symbol, StringComparer.OrdinalIgnoreCase) == true)
            .ToArray();
        if (delisted.Length == 0)
            return ends;

        var streams = await BuildSymbolStreamsAsync(
            delisted, request with { AdjustForCorporateActions = false }, ct, verifiedPartitions: verifiedPartitions, studyInputs: studyInputs).ConfigureAwait(false);
        foreach (var stream in streams)
        {
            await foreach (var evt in stream.WithCancellation(ct).ConfigureAwait(false))
            {
                var date = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
                if (!ends.TryGetValue(evt.EffectiveSymbol, out var latest) || latest < date)
                    ends[evt.EffectiveSymbol] = date;
            }
        }

        return ends;
    }

    /// <summary>Stored events of one source root: the study's shared bars when it holds them, otherwise a read of the files.</summary>
    private static async IAsyncEnumerable<MarketEvent> ReadStoredEventsAsync(
        string root,
        IReadOnlyDictionary<string, int> symbols,
        DateOnly from,
        DateOnly to,
        IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions,
        BacktestInputEvidence? inputEvidence,
        StudyReplayInputs? studyInputs,
        IReadOnlySet<string>? allowedSources,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Task InspectAsync(IAsyncEnumerable<MarketEvent> rows, CancellationToken token) =>
            inputEvidence?.InspectAdjustedVersionsAsync(
                FilterBySymbolsAndDate(rows, symbols, from, to, allowedSources, studyInputs?.Substitution, token), token) ?? Task.CompletedTask;

        if (studyInputs is not null &&
            await studyInputs.FindAsync(root, symbols, from, to, verifiedPartitions, ct).ConfigureAwait(false) is { Bars: { } capture } shared)
        {
            inputEvidence?.RecordSharedRead(shared.ReadAt);
            var rows = capture.Read(from, to);
            if (inputEvidence is not null)
                await InspectAsync(rows.ToAsyncEnumerable(), ct).ConfigureAwait(false);
            foreach (var evt in rows)
                yield return evt;
            inputEvidence?.RecordExcluded(capture.Excluded(from, to));
            yield break;
        }

        var replayer = new JsonlReplayer(root, symbols, from, to)
        {
            OrderByReceipt = true,
            InspectAdjustedVersionsAsync = inputEvidence is null ? null : InspectAsync,
            VerifiedPartitions = verifiedPartitions
        };
        await foreach (var evt in replayer.ReadEventsAsync(ct).ConfigureAwait(false))
            yield return evt;
        inputEvidence?.RecordExcluded(replayer.NonDailyBarsExcluded);
    }
}
