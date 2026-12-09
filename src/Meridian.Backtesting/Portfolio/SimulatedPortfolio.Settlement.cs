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
    /// Refuses, before any state changes, a fill the account's cash-account rules forbid.
    /// </summary>
    private static void EnforceCashAccountRules(AccountState account, FillEvent fill, decimal cashImpact)
    {
        var rules = account.Rules;
        var accountId = account.Account.AccountId;

        if (fill.FilledQuantity > 0 && rules.BuysRequireSettledCash)
        {
            var settled = account.Cash - account.UnsettledProceeds;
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
            if (lot.Quantity < -fill.FilledQuantity)
                throw new FillRejectedException(
                    $"Account '{accountId}' nominated lot {targetLotId:D} holds {lot.Quantity}, less than the {-fill.FilledQuantity} sold.");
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
