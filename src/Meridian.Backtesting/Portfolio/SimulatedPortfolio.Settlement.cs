namespace Meridian.Backtesting.Portfolio;

/// <summary>
/// Opt-in cash-account rules: sale proceeds that settle after the trade date, buys limited to
/// settled cash, and closing sells limited to the lot they nominate. With default account rules
/// none of these change a fill.
/// </summary>
internal sealed partial class SimulatedPortfolio
{
    /// <summary>
    /// Moves sale proceeds whose settlement date is on or before <paramref name="date"/> out of
    /// the unsettled balance. The engine calls this at the start of every simulated date.
    /// </summary>
    public void SettleProceeds(DateOnly date)
    {
        foreach (var account in _accounts.Values)
        {
            if (account.PendingSettlements.Count == 0)
                continue;

            var released = account.PendingSettlements.RemoveAll(pending => pending.SettlesOn <= date);
            if (released > 0)
                _stateVersion++;
        }
    }

    /// <summary>
    /// Checks every slice of one all-or-none order before posting the first one.
    /// Slices share an account, symbol, side and nominated lot. Only sells can
    /// add unsettled proceeds, so the settled balance for buys uses the existing
    /// unsettled proceeds throughout. Keep each slice's actual price and fee.
    /// </summary>
    internal void ValidateFullFill(IReadOnlyList<FillEvent> slices)
    {
        var first = slices[0];
        var account = ResolveBrokerageAccount(first.AccountId);
        var quantity = account.Positions.GetValueOrDefault(first.Symbol);
        var cash = account.Cash;
        var previouslySold = 0L;
        foreach (var slice in slices)
        {
            (quantity, _, cash) = ProjectFill(account, slice, quantity, cash, previouslySold);
            if (slice.FilledQuantity < 0)
                previouslySold -= slice.FilledQuantity;
        }
    }

    private (long Quantity, decimal CashImpact, decimal Cash) ProjectFill(
        AccountState account, FillEvent fill, long existingQty, decimal cash, long previouslySold = 0L)
    {
        var accountId = account.Account.AccountId;
        var symbol = fill.Symbol;
        var qty = fill.FilledQuantity;
        var price = fill.FillPrice;
        var commission = fill.Commission;

        // Both the signed position and every lot's positive magnitude must fit in Int64.
        // Check in decimal before addition can wrap or cash is moved.
        var projectedQuantity = (decimal)existingQty + qty;
        if (qty == long.MinValue || Math.Abs(projectedQuantity) > long.MaxValue)
            throw new FillRejectedException("The fill or resulting position exceeds the supported lot quantity.");
        var newQty = (long)projectedQuantity;

        if (_canonicalActions is not null && (newQty < 0 || cash - Money(symbol, qty, price) - commission < 0m))
            throw new FillRejectedException("Canonical raw-price replay permits long positions and fully funded fills only.");

        // Any sell that leaves the position net short opens short exposure, including a sell
        // larger than the current long (long 100, sell 150 => short 50).
        if (qty < 0 && newQty < 0 && !account.Rules.AllowShortSelling)
            throw new FillRejectedException($"Account '{accountId}' does not permit short selling.");

        var cashImpact = -Money(symbol, qty, price) - commission;
        var projectedCash = cash + cashImpact;
        if (projectedCash < 0m && !account.Rules.AllowMargin)
            throw new FillRejectedException($"Account '{accountId}' does not permit margin borrowing.");
        EnforceCashAccountRules(account, fill, cash, cashImpact, previouslySold);

        return (newQty, cashImpact, projectedCash);
    }

    /// <summary>
    /// Refuses, before any state changes, a fill the account's cash-account rules forbid.
    /// </summary>
    private static void EnforceCashAccountRules(
        AccountState account, FillEvent fill, decimal cash, decimal cashImpact, long previouslySold)
    {
        var rules = account.Rules;
        var accountId = account.Account.AccountId;

        if (fill.FilledQuantity > 0 && rules.BuysRequireSettledCash)
        {
            var settled = cash - account.UnsettledProceeds;
            if (-cashImpact > settled)
                throw new FillRejectedException(
                    $"Account '{accountId}' buys only with settled cash; the fill needs {-cashImpact} and {settled} is settled.");
        }

        if (fill.FilledQuantity < 0 && rules.RequireNominatedLot && fill.TargetLotId is { } targetLotId)
        {
            var lot = account.Lots.TryGetValue(fill.Symbol, out var lots)
                ? lots.FirstOrDefault(candidate => candidate.LotId == targetLotId)
                : null;
            if (lot is null)
                throw new FillRejectedException(
                    $"Account '{accountId}' requires the nominated lot {targetLotId:D}, which is not open for {fill.Symbol}.");
            if (lot.Quantity - previouslySold < -fill.FilledQuantity)
                throw new FillRejectedException(
                    $"Account '{accountId}' nominated lot {targetLotId:D} has {lot.Quantity - previouslySold} left, less than the {-fill.FilledQuantity} sold.");
        }
    }

    /// <summary>Records the net proceeds of a sale as unsettled until its settlement date.</summary>
    private static void RecordUnsettledProceeds(AccountState account, FillEvent fill, decimal cashImpact)
    {
        if (fill.FilledQuantity >= 0 || cashImpact <= 0m || account.Rules.SettlementDays == 0)
            return;

        var tradeDate = DateOnly.FromDateTime(fill.FilledAt.UtcDateTime);
        account.PendingSettlements.Add(new PendingSettlement(
            AddWeekdays(tradeDate, account.Rules.SettlementDays),
            cashImpact));
    }

    internal static DateOnly AddWeekdays(DateOnly date, int weekdays)
    {
        var result = date;
        while (weekdays > 0)
        {
            result = result.AddDays(1);
            if (result.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                weekdays--;
        }

        return result;
    }

    private sealed record PendingSettlement(DateOnly SettlesOn, decimal Amount);
}
