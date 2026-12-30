using Meridian.Backtesting.FillModels;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Engine;

/// <summary>Resolves what each symbol is, and the grid it trades on, before a replay starts.</summary>
public sealed partial class BacktestEngine
{
    /// <summary>
    /// Pre-flight check: resolves every symbol in the universe against the Security Master
    /// before the event loop starts.  When a symbol is absent and
    /// <see cref="BacktestRequest.FailOnUnknownSymbols"/> is <see langword="true"/>, throws
    /// so the caller gets a clear error before wasting time on a long replay.
    /// When <see langword="false"/> (default), logs a warning and continues.
    /// A security recorded only after the window is replayed on its later-recorded terms, and is reported in
    /// <paramref name="recordedLater"/> (<see cref="SecurityReplayTerms"/>).
    /// Returns the lists of missing and Inactive symbols for the bias-disclosure report, and why each recorded
    /// ticker without a certain owner was replayed as plain shares.
    /// </summary>
    private async Task<(IReadOnlyList<string> Missing, IReadOnlyList<string> Inactive,
        IReadOnlyList<string> OwnerUnknown,
        IReadOnlyDictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)> LotConventions)> PreResolveUniverseAsync(
        IReadOnlySet<string> universe,
        BacktestRequest request,
        DateTimeOffset universeAsOf,
        Dictionary<string, SecurityDetailDto?> resolvedIdentities,
        Dictionary<string, (ReplayIdentityLookup Lookup, SecurityIdentityClaim? Owner)> ownership,
        Dictionary<string, ReplaySecurityResolution> recordedLater,
        KnownOn knownOn,
        CancellationToken ct)
    {
        var definitions = new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase);
        if (_securityIdentity is null || universe.Count == 0)
            return ([], [], [], ResolveLotConventions(definitions));

        var missing = new List<string>();
        var inactive = new List<string>();
        var ownerUnknown = new List<string>();

        var from = new DateTimeOffset(request.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var through = new DateTimeOffset(request.To.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        foreach (var symbol in universe)
        {
            ct.ThrowIfCancellationRequested();
            // Positions are keyed by symbol. Combining two owners would transfer holdings,
            // lot conventions and trading rules between unrelated instruments.
            var owners = await _securityIdentity.FindTickerOwnersAsync(symbol, from, through, ct).ConfigureAwait(false);
            if (owners is { Count: > 1 })
                throw new InvalidOperationException(
                    $"Backtest aborted: ticker {symbol} has multiple Security Master owners during {request.From:yyyy-MM-dd} to {request.To:yyyy-MM-dd} UTC " +
                    $"({string.Join(", ", owners.Select(owner => owner.SecurityId))}). Split the replay by security or resolve the conflicting identifier windows.");

            var lookup = owners is null ? ReplayIdentityLookup.PointOnly : ReplayIdentityLookup.WindowChecked;
            SecurityDetailDto? detail;
            try
            {
                detail = await _securityIdentity.GetByIdentifierAsync(
                    SecurityIdentifierKind.Ticker, symbol, provider: null, ct, asOfUtc: universeAsOf).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && owners is null && !request.FailOnUnknownSymbols)
            {
                lookup = ReplayIdentityLookup.PointFailed;
                logger.LogWarning(ex, "Point lookup for {Symbol} failed during pre-flight.", symbol);
                detail = null;
            }

            // Later-recorded terms, a contested ticker and a missing one are told apart in one place.
            // Unknown terms are never assumed to be shares while a record says otherwise.
            var resolution = await SecurityReplayTerms.ResolveAsync(_securityIdentity,
                securityMasterQueryService as ISecurityMasterQueryService, symbol, new(from), new(through), new(universeAsOf), knownOn,
                owners, detail, request.RequireTermsRecordedByEnd, ct).ConfigureAwait(false);
            if (resolution.Refusal is { } refusal)
                throw new InvalidOperationException($"Backtest aborted: {refusal}");
            detail = resolution.Security;
            if (resolution.Evidence is { } evidence)
            {
                recordedLater[symbol] = resolution;
                logger.LogInformation(
                    "Backtest symbol {Symbol} (SecurityId={SecurityId}) uses terms recorded after the replay ended, on basis {Basis}",
                    symbol, detail!.SecurityId, evidence.Basis);
            }

            // Coverage, lot conventions, positions and trading rules share one resolution.
            ownership[symbol] = (lookup, owners?.SingleOrDefault());
            resolvedIdentities[symbol] = detail;
            if (resolution.OwnerUnknown is { } unknown)
            {
                ownerUnknown.Add(unknown);
                logger.LogWarning("Backtest symbol {Symbol} has no certain owner: {Reason}", symbol, unknown);
            }
            else if (detail is null)
            {
                missing.Add(symbol);
                logger.LogWarning(
                    "Backtest symbol {Symbol} is not registered in the Security Master. " +
                    "Price adjustments and tick-size resolution will be unavailable for this symbol.",
                    symbol);
            }
            else
            {
                definitions[symbol] = detail;
                if (detail.Status == SecurityStatusDto.Inactive)
                {
                    inactive.Add(symbol);
                    logger.LogWarning(
                        "Backtest symbol {Symbol} (SecurityId={SecurityId}) is marked Inactive in the Security Master. " +
                        "It may represent a delisted or renamed instrument.",
                        symbol, detail.SecurityId);
                }
            }
        }

        if (ownerUnknown.Count > 0 && request.FailOnUnknownSymbols)
            throw new InvalidOperationException($"Backtest aborted: FailOnUnknownSymbols=true. {string.Join(" ", ownerUnknown)}");

        if (missing.Count > 0 && request.FailOnUnknownSymbols)
        {
            throw new InvalidOperationException(
                $"Backtest aborted: {missing.Count} symbol(s) not found in the Security Master " +
                $"and FailOnUnknownSymbols=true. Missing: {string.Join(", ", missing)}. " +
                "Import the securities via POST /api/security-master/import or set FailOnUnknownSymbols=false to warn and continue.");
        }

        return (missing, inactive, ownerUnknown, ResolveLotConventions(definitions));
    }

    /// <summary>
    /// The warm-up may reach back to a day when the ticker named another security, whose bars would then join
    /// the strategy's series. Returns the first day from which every ticker named only its current security,
    /// and the tickers that moved the start there; the given start and none when nothing changed hands.
    /// </summary>
    private async Task<(DateOnly Start, IReadOnlyList<string> Tickers)> FirstWarmupDayWithCurrentOwnersAsync(
        IReadOnlySet<string> universe, DateOnly warmupStart, BacktestRequest request,
        IReadOnlyDictionary<string, (ReplayIdentityLookup Lookup, SecurityIdentityClaim? Owner)> ownership,
        IReadOnlyDictionary<string, SecurityDetailDto?> resolvedIdentities, CancellationToken ct)
    {
        var start = warmupStart;
        var tickers = new List<string>();
        foreach (var symbol in universe.Order(StringComparer.OrdinalIgnoreCase))
        {
            // Only a reader that can list owners over a window can see a change; the evidence says which was used.
            if (_securityIdentity is null || !ownership.TryGetValue(symbol, out var owned) || owned.Lookup != ReplayIdentityLookup.WindowChecked)
                continue;
            // A duplicate that was merged into the current owner is the same security under its earlier id.
            var windows = await _securityIdentity.FindClaimWindowsAsync(SecurityIdentifierKind.Ticker, symbol, ct).ConfigureAwait(false) ?? [];
            var current = (owned.Owner?.SecurityId ?? resolvedIdentities.GetValueOrDefault(symbol)?.SecurityId) is { } id
                ? SecurityIdentityClaims.SurvivorId(windows, id) : (Guid?)null;
            if (await NamesOnlyCurrentAsync(warmupStart).ConfigureAwait(false))
                continue;

            // A shorter period never has more owners, so the first clean day can be searched for.
            var (first, last) = (warmupStart.DayNumber + 1, request.From.DayNumber);
            while (first < last)
            {
                var middle = first + (last - first) / 2;
                if (await NamesOnlyCurrentAsync(DateOnly.FromDayNumber(middle)).ConfigureAwait(false))
                    last = middle;
                else
                    first = middle + 1;
            }

            var clean = DateOnly.FromDayNumber(first);
            if (clean > start)
                (start, tickers) = (clean, []);
            if (clean == start)
                tickers.Add(symbol);

            async Task<bool> NamesOnlyCurrentAsync(DateOnly from) =>
                (await _securityIdentity.FindTickerOwnersAsync(symbol, AppliedOn.StartOf(from).Instant,
                    AppliedOn.StartOf(request.From).Instant.AddTicks(-1), ct).ConfigureAwait(false) ?? [])
                .All(owner => SecurityIdentityClaims.SurvivorId(windows, owner.SecurityId) == current);
        }

        return (start, tickers);
    }

    private static BiasDisclosureItem? BuildRecordedLaterDisclosure(IReadOnlyList<ReplaySecurityInput> inputs) =>
        inputs.Where(static row => row.TermsRecordedLater is not null).ToArray() is { Length: > 0 } rows
            ? new BiasDisclosureItem("security-terms-recorded-later", BiasSeverity.Caution,
                $"{rows.Length} symbol(s) use terms recorded after the replay ended",
                DescribeRecordedLater([.. rows.Select(static row => (row.Symbol, row.TermsRecordedLater!))], rows[0].IdentityAsOf))
            : null;

    /// <summary>The same disclosure for a benchmark the run did not trade, which is not part of its inputs.</summary>
    private static BiasDisclosureReport WithBenchmarkTermsDisclosure(
        BiasDisclosureReport disclosure, BenchmarkRelativeMetrics? benchmark, BenchmarkActionBasis basis)
    {
        if (benchmark is not { Status: BenchmarkMetricsStatuses.Available } || basis.TermsRecordedLater is not { } later)
            return disclosure;

        var item = new BiasDisclosureItem("benchmark-terms-recorded-later", BiasSeverity.Caution,
            $"Benchmark {benchmark.BenchmarkSymbol} uses terms recorded after the replay ended",
            DescribeRecordedLater([(benchmark.BenchmarkSymbol, later)], basis.IdentityAsOf));
        return disclosure with
        {
            Items = disclosure.Items.Append(item).OrderByDescending(static entry => entry.Severity).ToList()
        };
    }

    private static string DescribeRecordedLater(IReadOnlyList<(string Symbol, ReplayTermsRecordedLater Later)> rows, DateTimeOffset identityAsOf)
    {
        static string List(IReadOnlyCollection<(string Symbol, ReplayTermsRecordedLater Later)> items, Func<ReplayTermsRecordedLater, string?> note) =>
            string.Join(", ", items.Take(10).Select(row => note(row.Later) is { } text ? $"{row.Symbol} ({text})" : row.Symbol))
            + (items.Count > 10 ? ", …" : string.Empty);
        static string Day(DateTimeOffset at) => FormattableString.Invariant($"{at.UtcDateTime:yyyy-MM-dd}");
        (string Symbol, ReplayTermsRecordedLater Later)[] On(SecurityAppliedTermsBasis basis) => [.. rows.Where(row => row.Later.Basis == basis)];

        var lastDay = Day(identityAsOf);
        var dated = On(SecurityAppliedTermsBasis.EarliestRecorded);
        var assumed = rows.Where(static row => row.Later.TickerRecordedFrom is not null).ToArray();
        var current = On(SecurityAppliedTermsBasis.CurrentDefinition);
        var text = $"The Security Master had recorded nothing about these by {lastDay}: {List(rows, static later => later.RecordedAt is { } at ? $"recorded {Day(at)}" : null)}. ";
        if (dated.Length < rows.Count)
            text += "The run used the terms that applied on that date as known when it ran, so later corrections are included. ";
        if (dated.Length > 0)
            text += $"No recorded terms reach back that far for {List(dated, static later => $"terms from {Day(later.AppliesFrom)}")}, so the earliest recorded definition was used; a term that changed before then would not show. ";
        if (assumed.Length > 0)
            text += $"Nobody is recorded as the holder of {List(assumed, static later => $"ticker from {Day(later.TickerRecordedFrom!.Value)}")} during the run; the only security recorded with the ticker was assumed. If another one held it then, the terms and corporate actions are wrong. ";
        if (current.Length > 0)
            text += $"No dated history could be read for {List(current, static _ => null)}, so today's definition was used; a term changed since then would not show. ";
        return text + "Set RequireTermsRecordedByEnd to refuse instead.";
    }

    private async Task<ReplayTickHistory> ResolveTickSizesAsync(
        IReadOnlyDictionary<string, SecurityDetailDto?> identities, DateTimeOffset asOfOffset, DateOnly from, DateOnly to,
        IReadOnlyDictionary<string, ReplaySecurityResolution> recordedLater, CancellationToken ct)
    {
        var result = new ReplayTickHistory();
        if (securityMasterQueryService is null || identities.Count == 0)
            return result;

        var through = new DateTimeOffset(to.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        foreach (var (symbol, detail) in identities)
        {
            ct.ThrowIfCancellationRequested();
            if (detail is null)
                continue;
            // The recorded history is empty by definition here; take the grids that applied instead.
            if (recordedLater.GetValueOrDefault(symbol)?.RecordedLater is { } applied && applied.All(static terms => terms.TradingParameters is not null))
            {
                result.AddApplied(symbol, applied, AppliedOn.StartOf(from));
                continue;
            }
            try
            {
                if (securityMasterQueryService is ISecurityTradingParameterHistory history)
                {
                    var rows = await history.GetTradingParameterHistoryAsync(detail.SecurityId, through, ct).ConfigureAwait(false);
                    result.Add(symbol, detail.SecurityId, rows);
                }
                else
                {
                    // Preserve the point-only adapter contract. It cannot establish a grid
                    // for earlier fills, even if it returns an older timestamp.
                    var point = await securityMasterQueryService.GetTradingParametersAsync(detail.SecurityId, asOfOffset, ct).ConfigureAwait(false);
                    result.Add(symbol, detail.SecurityId,
                        point is not null && point.AsOf <= asOfOffset ? [point] : [], asOfOffset);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Failed(symbol);
                logger.LogWarning(ex, "Failed to resolve tick size for symbol {Symbol}; using default", symbol);
            }
        }

        return result;
    }
}
