using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;

namespace Meridian.Backtesting;

/// <summary>
/// Bridges the governed Security Master ingest pipeline to simulation. Provider proposals and
/// announcements cannot grant accounting authority; only confirmed effective actions are consumed.
/// This is an economic cutoff, not a reconstruction of historical transaction visibility.
/// </summary>
public sealed class SecurityMasterBacktestAssetEventSource(
    ISecurityIdentityQueryService identityQuery,
    ISecurityCorporateActionsQueryService actionQuery,
    ISecurityMasterQueryService? securityQuery = null) : IDisclosingAssetEventSource
{
    public Task<IReadOnlyList<AssetEvent>> GetAssetEventsAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly to, CancellationToken ct = default)
        => LoadAsync(symbols, from, to, ct);

    public async Task<IReadOnlyList<AssetEvent>> LoadAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken ct = default)
        => (await LoadStoredAsync(symbols, from, through, ct).ConfigureAwait(false)).Events;

    Task<StoredAssetEvents> IDisclosingAssetEventSource.LoadStoredAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken ct)
        => LoadStoredAsync(symbols, from, through, ct);

    private Task<StoredAssetEvents> LoadStoredAsync(IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken ct)
        => LoadResolvedAsync(symbols, from, through, (symbol, at, token) => ResolveAsync(symbol, at, through, token), actionQuery,
            securityQuery ?? identityQuery as ISecurityMasterQueryService, ct);

    private async Task<Guid?> ResolveAsync(string symbol, DateTimeOffset at, DateOnly through, CancellationToken ct)
    {
        // The same order as SecurityReplayTerms.ResolveAsync, so the actions are those of the security the engine
        // binds. A point lookup can name another one: on a day nobody held the ticker, it answers with a later holder.
        var start = new AppliedOn(at);
        var end = new AppliedOn(new DateTimeOffset(through, TimeOnly.MaxValue, TimeSpan.Zero));
        switch (await identityQuery.FindTickerOwnersAsync(symbol, start.Instant, end.Instant, ct).ConfigureAwait(false))
        {
            case null:
                return (await identityQuery.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, symbol, null, ct, at).ConfigureAwait(false))?.SecurityId;
            case [var only]:
                return only.SecurityId;
            case []:
                return (await SecurityReplayTerms.FindAssumedOwnerAsync(identityQuery, symbol, end, ct).ConfigureAwait(false))?.Owner.SecurityId;
            default:
                // The engine refuses such a window; other callers get the actions of the opening holding.
                return (await SecurityReplayTerms.FindSoleOwnerAsync(identityQuery, symbol, start, start, ct).ConfigureAwait(false))?.SecurityId;
        }
    }

    // Bind the initial holding once. A later owner of the ticker must never supply
    // this holding's economics, even when the owner changes before the cutoff.
    internal static async Task<StoredAssetEvents> LoadResolvedAsync(
        IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through,
        Func<string, DateTimeOffset, CancellationToken, Task<Guid?>> resolve,
        ISecurityCorporateActionsQueryService actionsQuery, ISecurityMasterQueryService? master,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        if (through < from)
            throw new ArgumentException("Corporate-action cutoff must be on or after the start date.");

        master ??= actionsQuery as ISecurityMasterQueryService;
        var start = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var cutoff = new DateTimeOffset(through.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var retainedAt = DateTimeOffset.UtcNow;
        var result = new List<AssetEvent>();
        var notReplayed = new List<string>();
        var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var processed = new HashSet<Guid>();
        var pending = new Queue<(Guid SecurityId, string Symbol, DateOnly ActiveFrom)>();
        foreach (var symbol in symbols.Where(static symbol => !string.IsNullOrWhiteSpace(symbol))
                     .Select(static symbol => symbol.Trim().ToUpperInvariant())
                     .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var id = await resolve(symbol, start, ct).ConfigureAwait(false);
            if (id.HasValue)
                pending.Enqueue((id.Value, symbol, from));
            else
                unresolved.Add(symbol);
        }

        while (pending.TryDequeue(out var item))
        {
            var (securityId, symbol, activeFrom) = item;
            if (!processed.Add(securityId))
                continue;
            var currentSymbol = symbol;
            var observed = await actionsQuery.GetCorporateActionsIncludingMergedAsync(securityId, ct).ConfigureAwait(false);
            var actions = CorporateActionEffectiveStateProjector.Project(observed, cutoff)
                .Where(static state => !state.IsCancelled &&
                    state.Effective.LifecycleState is null or CorporateActionLifecycleStates.Confirmed)
                .Select(static state => state.Effective)
                .Where(action => action.ExDate >= activeFrom && action.ExDate <= through)
                .DistinctBy(CorporateActionEconomicFingerprint.Compute)
                .OrderBy(static action => action.ExDate)
                .ThenBy(static action => IsTransformation(action.EventType) ? 0 : 1)
                .ThenBy(static action => action.CorpActId).ToArray();

            if (actions.GroupBy(static action => (action.ExDate, action.EventType)).Any(static group => group.Count() > 1))
                throw new InvalidOperationException($"Conflicting corporate-action economics for {symbol}; distinct same-date/type instructions require review before replay.");
            if (actions.Where(static action => IsTransformation(action.EventType))
                .GroupBy(static action => action.ExDate).Any(static group => group.Count() > 1))
                throw new InvalidOperationException($"Multiple same-day corporate-action transformations for {symbol} require reviewed ordering.");

            foreach (var action in actions)
            {
                if (action.SecurityId != securityId)
                    throw new InvalidOperationException($"Corporate action {action.CorpActId} belongs to another security.");
                if (activeFrom > from && action.ExDate == activeFrom)
                    throw InvalidTerms(action, "same-day successor actions require an explicit reviewed event ordering");
                var mapped = await MapAsync(action, currentSymbol, master, notReplayed, ct).ConfigureAwait(false);
                if (mapped is null)
                    continue;
                result.Add(mapped with { EvidenceReferences = [ActionEvidence(action, retainedAt)] });
                if (mapped.TargetSymbol is not null)
                {
                    currentSymbol = mapped.DestinationSymbol;
                    if (SuccessorId(action) is { } successorId && successorId != securityId)
                    {
                        pending.Enqueue((successorId, currentSymbol, action.ExDate));
                        break; // The source security has been absorbed; subsequent events belong to its successor.
                    }
                }
            }
        }

        return new(Merge(new EventHistory(result, unresolved), []), notReplayed);
    }

    // Both adapters share this read. Preserve gaps across the stored/manual merge so a
    // missing identity cannot look like a confirmed history with no events.
    private sealed class EventHistory(IList<AssetEvent> events, IReadOnlySet<string> unresolved)
        : System.Collections.ObjectModel.ReadOnlyCollection<AssetEvent>(events)
    {
        public IReadOnlySet<string> Unresolved { get; } = unresolved;
    }

    internal static void RequireBenchmarkCoverage(IReadOnlyList<AssetEvent>? events, string symbol)
    {
        if (events is EventHistory history && history.Unresolved.Contains(symbol))
            throw new InvalidOperationException($"No Security Master identity for benchmark {symbol} at the start of the run.");
    }

    /// <summary>Deduplicates identical economics and refuses ambiguous stored/manual instructions.</summary>
    public static IReadOnlyList<AssetEvent> Merge(
        IReadOnlyList<AssetEvent> stored, IReadOnlyList<AssetEvent> supplied)
    {
        var result = new List<AssetEvent>();
        foreach (var group in stored.Concat(supplied).GroupBy(static item =>
                     (Symbol: item.Symbol.Trim().ToUpperInvariant(),
                         Date: DateOnly.FromDateTime(item.EffectiveAt.UtcDateTime), item.EventType)))
        {
            var events = group.ToArray();
            var first = events[0];
            if (events.Any(item => item.CashPerShare != first.CashPerShare ||
                    item.PositionFactor != first.PositionFactor || item.ReferencePrice != first.ReferencePrice ||
                    !string.Equals(item.DestinationSymbol, first.DestinationSymbol, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"Conflicting corporate-action economics for {group.Key.Symbol} on {group.Key.Date:yyyy-MM-dd} ({group.Key.EventType}); resolve the source disagreement before replay.");
            result.Add(first with { Symbol = group.Key.Symbol });
        }
        var ordered = result.OrderBy(static item => item.EffectiveAt)
            .ThenBy(static item => item.HasPositionTransformation ? 0 : 1).ToArray();
        return stored is EventHistory history ? new EventHistory(ordered, history.Unresolved) : ordered;
    }

    private static async Task<AssetEvent?> MapAsync(
        CorporateActionDto action, string symbol, ISecurityMasterQueryService? master, List<string> notReplayed, CancellationToken ct)
    {
        var type = CorporateActionEventTypes.Normalize(action.EventType);
        var at = new DateTimeOffset(action.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var description = $"Security Master {action.CorpActId:D}: {type} (ex-date entitlement)";
        switch (type)
        {
            case CorporateActionEventTypes.Dividend:
            case CorporateActionEventTypes.SpecialDividend:
            case CorporateActionEventTypes.ReturnOfCapital:
                var cash = type == CorporateActionEventTypes.ReturnOfCapital
                    ? CorporateActionPayloads.ReadDecimal(action.Payload, CorporateActionPayloads.CapitalReturnPerShare)
                        ?? action.DividendPerShare
                    : action.DividendPerShare;
                if (cash is not >= 0m)
                    throw InvalidTerms(action, "nonnegative per-unit distribution is required");
                // The simulation's account cash is USD; silently treating FX cash as USD would
                // fabricate both return and cash reconciliation. Currency conversion is explicit.
                if (!string.Equals(action.Currency, "USD", StringComparison.OrdinalIgnoreCase))
                    throw InvalidTerms(action, "USD distribution currency is required by this simulation");
                return new AssetEvent(at, symbol,
                    type == CorporateActionEventTypes.ReturnOfCapital ? AssetEventType.ReturnOfCapital : AssetEventType.Dividend,
                    CashPerShare: cash.Value, Description: description);
            case CorporateActionEventTypes.StockSplit:
            case CorporateActionEventTypes.ReverseStockSplit:
                if (action.SplitRatio is not > 0m)
                    throw InvalidTerms(action, "positive split ratio is required");
                return new AssetEvent(at, symbol,
                    type == CorporateActionEventTypes.StockSplit ? AssetEventType.Split : AssetEventType.ReverseSplit,
                    PositionFactor: action.SplitRatio.Value, Description: description);
            case CorporateActionEventTypes.MergerAbsorption:
            case CorporateActionEventTypes.SymbolChange:
                var targetId = SuccessorId(action);
                if (targetId is null || master is null)
                    throw InvalidTerms(action, "a resolvable successor security is required");
                var inTime = await master.GetByIdAsOfAsync(targetId.Value, at, ct).ConfigureAwait(false);
                var target = inTime
                    ?? (await SecurityReplayTerms.ReadAsync(master, targetId.Value, new(at), KnownOn.Now(), ct).ConfigureAwait(false))
                        .LastOrDefault()?.Security;
                if (target?.SecurityId != targetId.Value)
                    throw InvalidTerms(action, "successor details are unavailable or belong to another security");
                var targetSymbol = SuccessorTicker(action, target, at, recordedLater: inTime is null, out var recordedFrom);
                if (type == CorporateActionEventTypes.SymbolChange && targetSymbol == symbol && targetId == action.SecurityId && recordedFrom is { } loaded)
                {
                    // An import knows only the present ticker, which is also the one replayed. Nothing is left to rename.
                    notReplayed.Add(FormattableString.Invariant(
                        $"{symbol} took this ticker on {action.ExDate:yyyy-MM-dd}. The Security Master records no other ticker for it, and this one only from {loaded.UtcDateTime:yyyy-MM-dd}, so the bars stored as {symbol} before the change were taken to be the same security's."));
                    return null;
                }

                if (type == CorporateActionEventTypes.SymbolChange && targetSymbol == symbol)
                    throw InvalidTerms(action, "the successor ticker is unchanged at the effective date");
                var ratio = type == CorporateActionEventTypes.SymbolChange ? 1m : action.ExchangeRatio;
                if (ratio is not > 0m)
                    throw InvalidTerms(action, "positive exchange ratio is required");
                var consideration = CorporateActionPayloads.ReadDecimal(action.Payload, CorporateActionPayloads.CashConsiderationPerUnit) ?? 0m;
                if (consideration != 0m && !string.Equals(action.Currency, "USD", StringComparison.OrdinalIgnoreCase))
                    throw InvalidTerms(action, "USD cash-consideration currency is required by this simulation");
                return new AssetEvent(at, symbol,
                    type == CorporateActionEventTypes.SymbolChange ? AssetEventType.SymbolChange : AssetEventType.Merger,
                    CashPerShare: consideration, PositionFactor: ratio.Value,
                    TargetSymbol: targetSymbol, Description: description);
            case CorporateActionEventTypes.NameChange:
                return null; // Display metadata has no simulation accounting effect.
            default:
                throw InvalidTerms(action, $"automatic {type} simulation accounting is not supported; supply reviewed AssetEvents and disable automatic population");
        }
    }

    private static Guid? SuccessorId(CorporateActionDto action) =>
        action.AcquirerSecurityId ?? action.NewSecurityId ??
        (CorporateActionEventTypes.Normalize(action.EventType) == CorporateActionEventTypes.SymbolChange ? action.SecurityId : null);

    /// <param name="recordedFrom">Set when no ticker is recorded for the day, to the start of the first one, which is then used.</param>
    private static string SuccessorTicker(
        CorporateActionDto action, SecurityDetailDto target, DateTimeOffset at, bool recordedLater, out DateTimeOffset? recordedFrom)
    {
        recordedFrom = null;
        var tickers = target.Identifiers.Where(static id => id.Kind == SecurityIdentifierKind.Ticker).ToArray();
        var active = tickers.Where(id => id.ValidFrom <= at && (id.ValidTo is null || id.ValidTo > at)).ToArray();
        // A successor loaded after the action has its ticker dated from the load, so its first one is used.
        if (active.Length == 0 && recordedLater && tickers.Length > 0 && tickers.All(id => id.ValidFrom > at))
        {
            var first = tickers.Min(static id => id.ValidFrom);
            active = [.. tickers.Where(id => id.ValidFrom == first)];
            recordedFrom = first;
        }

        var hasPrimary = active.Any(id => id.IsPrimary);
        var symbols = active.Where(id => !hasPrimary || id.IsPrimary)
            .Select(id => id.Value.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (symbols.Length > 1)
            throw InvalidTerms(action, "the successor has ambiguous tickers at the effective date");
        if (symbols.Length == 0 || symbols[0].Length == 0)
            throw InvalidTerms(action, "the successor has no ticker at the effective date");
        return symbols[0];
    }

    private static InvalidOperationException InvalidTerms(CorporateActionDto action, string reason) =>
        new($"Corporate action {action.CorpActId:D}: {reason}.");

    internal static JournalEvidenceReference ActionEvidence(CorporateActionDto action, DateTimeOffset retainedAt)
        => new(action.CorpActId.ToString("D"), $"security-master://corporate-actions/{action.CorpActId:D}",
            "Corporate action", "Security Master", retainedAt, "Meridian backtest",
            SubjectId: action.SecurityId.ToString("D"), ContentHash: CorporateActionEconomicFingerprint.Compute(action),
            SourceReference: action.CorpActId.ToString("D"), ReviewStatus: action.LifecycleState, EffectiveDate: action.ExDate,
            SubjectType: "Security");

    private static bool IsTransformation(string eventType) => CorporateActionEventTypes.Normalize(eventType) is
        CorporateActionEventTypes.StockSplit or CorporateActionEventTypes.ReverseStockSplit or
        CorporateActionEventTypes.MergerAbsorption or CorporateActionEventTypes.SymbolChange;
}
