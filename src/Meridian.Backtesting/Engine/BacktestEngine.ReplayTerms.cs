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
    /// A security whose owner is known but whose terms were recorded later is replayed on the terms that
    /// applied, and is reported in <paramref name="recordedLater"/>.
    /// Returns the lists of missing and Inactive symbols for the bias-disclosure report.
    /// </summary>
    private async Task<(IReadOnlyList<string> Missing, IReadOnlyList<string> Inactive,
        IReadOnlyDictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)> LotConventions)> PreResolveUniverseAsync(
        IReadOnlySet<string> universe,
        BacktestRequest request,
        DateTimeOffset universeAsOf,
        Dictionary<string, SecurityDetailDto?> resolvedIdentities,
        Dictionary<string, (ReplayIdentityLookup Lookup, SecurityIdentityClaim? Owner)> ownership,
        Dictionary<string, IReadOnlyList<SecurityAppliedTerms>> recordedLater,
        KnownOn knownOn,
        CancellationToken ct)
    {
        var definitions = new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase);
        if (_securityIdentity is null || universe.Count == 0)
            return ([], [], ResolveLotConventions(definitions));

        var missing = new List<string>();
        var inactive = new List<string>();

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

            if (owners is not null && detail is not null && (owners.Count == 0 || owners[0].SecurityId != detail.SecurityId))
                throw new InvalidOperationException(
                    $"Backtest aborted: ticker {symbol} resolved to {detail.SecurityId} without a matching ownership claim in the replay window. Check identifier validity dates.");

            // The owner is known but nothing had been recorded about it by the last day: the usual case
            // for a replay of years before the load. Unknown terms are never assumed to be shares.
            if (detail is null && owners is [var owner])
            {
                var appliedOn = new AppliedOn(universeAsOf);
                if (request.RequireTermsRecordedByEnd)
                    throw new InvalidOperationException($"Backtest aborted: {SecurityReplayTerms.NotRecordedReason(symbol, owner.SecurityId, appliedOn)}");
                var applied = await SecurityReplayTerms.ReadAsync(_securityIdentity, owner.SecurityId, appliedOn, knownOn, ct,
                    securityMasterQueryService as ISecurityMasterQueryService).ConfigureAwait(false);
                if (applied.Count == 0)
                    throw new InvalidOperationException($"Backtest aborted: {SecurityReplayTerms.NoTermsReason(symbol, owner.SecurityId, appliedOn)}");
                recordedLater[symbol] = applied;
                detail = applied[^1].Security;
                logger.LogInformation(
                    "Backtest symbol {Symbol} (SecurityId={SecurityId}) uses terms recorded after the replay ended, on basis {Basis}",
                    symbol, owner.SecurityId, applied[^1].Basis);
            }

            // Coverage, lot conventions, positions and trading rules share one resolution.
            ownership[symbol] = (lookup, owners?.SingleOrDefault());
            resolvedIdentities[symbol] = detail;
            if (detail is null)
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

        if (missing.Count > 0 && request.FailOnUnknownSymbols)
        {
            throw new InvalidOperationException(
                $"Backtest aborted: {missing.Count} symbol(s) not found in the Security Master " +
                $"and FailOnUnknownSymbols=true. Missing: {string.Join(", ", missing)}. " +
                "Import the securities via POST /api/security-master/import or set FailOnUnknownSymbols=false to warn and continue.");
        }

        return (missing, inactive, ResolveLotConventions(definitions));
    }

    /// <summary>Evidence that a symbol's terms were recorded after the replay, or null when they were recorded in time.</summary>
    private static ReplayTermsRecordedLater? RecordedLaterEvidence(IReadOnlyList<SecurityAppliedTerms>? applied) =>
        applied is [.., var terms] ? new(terms.Basis, terms.AppliesFrom, terms.RecordedAt) : null;

    private static BiasDisclosureItem? BuildRecordedLaterDisclosure(IReadOnlyList<ReplaySecurityInput> inputs)
    {
        var rows = inputs.Where(static row => row.TermsRecordedLater is not null).ToArray();
        if (rows.Length == 0)
            return null;
        static string Names(IReadOnlyCollection<ReplaySecurityInput> items) =>
            string.Join(", ", items.Take(10).Select(static row => row.TermsRecordedLater!.RecordedAt is { } at
                ? FormattableString.Invariant($"{row.Symbol} (recorded {at.UtcDateTime:yyyy-MM-dd})") : row.Symbol)) + (items.Count > 10 ? ", …" : string.Empty);

        var text = FormattableString.Invariant(
            $"The Security Master had recorded nothing about these by {rows[0].IdentityAsOf.UtcDateTime:yyyy-MM-dd}: {Names(rows)}. The run used the terms that applied on that date as known when it ran, so later corrections are included. Set RequireTermsRecordedByEnd to refuse instead.");
        var current = rows.Where(static row => row.TermsRecordedLater!.Basis == SecurityAppliedTermsBasis.CurrentDefinition).ToArray();
        if (current.Length > 0)
            text += $" No dated history could be read for {Names(current)}, so today's definition was used; a term changed since then would not show.";
        return new BiasDisclosureItem("security-terms-recorded-later", BiasSeverity.Caution,
            $"{rows.Length} symbol(s) use terms recorded after the replay ended", text);
    }

    private async Task<ReplayTickHistory> ResolveTickSizesAsync(
        IReadOnlyDictionary<string, SecurityDetailDto?> identities, DateTimeOffset asOfOffset, DateOnly to,
        IReadOnlyDictionary<string, IReadOnlyList<SecurityAppliedTerms>> recordedLater, CancellationToken ct)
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
            if (recordedLater.TryGetValue(symbol, out var applied) && applied.All(static terms => terms.TradingParameters is not null))
            {
                result.AddApplied(symbol, applied);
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
