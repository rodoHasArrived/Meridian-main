namespace Meridian.Execution.Events;

public sealed partial class BrokerFillLotBook : IBrokerLotHoldingsSource
{
    // Every resolved fill in the order it was given lots, so holdings can be read as of an earlier time.
    private readonly List<ResolvedBrokerFill> _history = [];

    /// <summary>The ledger book these lots belong to.</summary>
    public Guid LedgerBookId { get; init; }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> DeclaredAsOfAsync(Guid ledgerBookId, string financialAccountId, CancellationToken ct = default)
        => ledgerBookId != Guid.Empty && ledgerBookId == LedgerBookId
            ? (await OpeningLotsAsync(financialAccountId, ct).ConfigureAwait(false))?.AsOf : null;

    /// <inheritdoc />
    public async Task<BrokerLotHoldings> ReadHoldingsAsync(
        string financialAccountId, DateTimeOffset asOf, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(financialAccountId);
        if (await OpeningLotsAsync(financialAccountId, ct).ConfigureAwait(false) is not { } opening)
            return new([], ["The account has no opening lots."]);
        if (asOf < opening.AsOf)
            return new([], [$"The account's broker lots are declared as of {opening.AsOf:O}, after the requested time."]);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var failures = new List<string>();
            var declared = await DeclaredBySecurityAsync(opening, failures, ct).ConfigureAwait(false);
            var positions = new Dictionary<Guid, BrokerLotPosition>();
            // A newer declaration replaces positions whose last fill it already includes.
            foreach (var resolved in _history.Where(resolved =>
                         string.Equals(resolved.Account, opening.FinancialAccountId.Trim(), StringComparison.OrdinalIgnoreCase)
                         && resolved.PositionAfter.LastFillAt >= opening.AsOf && resolved.PositionAfter.LastFillAt <= asOf))
                positions[resolved.SecurityId] = resolved.PositionAfter;

            var holdings = new List<BrokerLotHolding>();
            foreach (var securityId in declared.Keys.Union(positions.Keys).Order().ToArray())
            {
                try
                {
                    var openingLots = declared.GetValueOrDefault(securityId) ?? [];
                    var position = positions.GetValueOrDefault(securityId)
                        ?? new BrokerLotPosition(opening.AsOf, openingLots, openingLots, null, null);
                    if (position.DeclaredAsOf != opening.AsOf || !position.DeclaredLots.SequenceEqual(openingLots))
                        throw new InvalidDataException("its declaration changed after fills used it");
                    var identities = await IdentitiesAsync(securityId, ct).ConfigureAwait(false);
                    if (identities.Values.Any(mergedAt => mergedAt > opening.AsOf))
                        throw new InvalidDataException("a duplicate security was merged after the declaration");

                    // An evening fill already carries the next session's date; its lots are current then.
                    var date = ExchangeTradeDate.CalendarDate(asOf);
                    if (position.LastFillAt is { } lastFillAt && ExchangeTradeDate.For(lastFillAt, _calendar) is var filledOn && filledOn > date)
                        date = filledOn;
                    var lots = await ApplySplitsAsync(static reason => new InvalidDataException(reason),
                        asOf, securityId, identities.Keys, position, date, ct).ConfigureAwait(false);
                    if (lots.Count > 0)
                        holdings.Add(new(securityId, lots.Sum(static lot => lot.Quantity), lots.Sum(static lot => lot.CostBasis)));
                }
                catch (InvalidDataException exception)
                {
                    failures.Add($"Broker lots for security '{securityId:D}' cannot be stated: {exception.Message}.");
                }
            }

            return new(holdings, failures)
            {
                ResolvedSecurities = positions.Keys.ToHashSet(),
                LedgerOpeningOnly = _accounts.ContainsKey(financialAccountId.Trim())
                    ? new HashSet<Guid>() : declared.Keys.Except(positions.Keys).ToHashSet()
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<Guid, List<BrokerLot>>> DeclaredBySecurityAsync(
        BrokerAccountOpeningLots opening, List<string> failures, CancellationToken ct)
    {
        var declaredOn = ExchangeTradeDate.CalendarDate(opening.AsOf);
        var declared = new Dictionary<Guid, List<BrokerLot>>();
        // Ordered as fills see them, so a retained position's declaration compares equal.
        var owners = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (var lot in opening.Lots.OrderBy(static lot => lot.AcquiredAt))
        {
            if (lot.SecurityId is { } stated)
            {
                if (!declared.TryGetValue(stated, out var known))
                    declared[stated] = known = [];
                known.Add(new BrokerLot(lot.AcquiredAt, declaredOn, lot.Quantity, lot.CostBasis));
                continue;
            }

            var ticker = Ticker(lot.Symbol);
            if (!owners.TryGetValue(ticker, out var owner))
            {
                owners[ticker] = owner = await TickerOwnerAsync(ticker, opening.AsOf, declaredOn, fillIdentities: null, ct).ConfigureAwait(false);
                if (owner is null)
                    failures.Add($"The Security Master does not show which one security held the declared ticker {ticker}.");
            }

            if (owner is not { } securityId)
                continue;
            if (!declared.TryGetValue(securityId, out var lots))
                declared[securityId] = lots = [];
            lots.Add(new BrokerLot(lot.AcquiredAt, declaredOn, lot.Quantity, lot.CostBasis));
        }

        return declared;
    }
}
