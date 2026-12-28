using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Cross-check retained account and fill evidence before deriving any attribution.</summary>
internal sealed class StrategyStudyAccounting
{
    private readonly Dictionary<string, FinancialAccount> _accounts;
    private readonly string _defaultAccount;
    private readonly StrategyStudyRun _run;

    internal StrategyStudyAccounting(StrategyStudyRun run)
    {
        _run = run;
        var request = run.Result.Request;
        _defaultAccount = request.DefaultBrokerageAccountId;
        _accounts = request.ResolveAccounts().ToDictionary(a => a.AccountId, StringComparer.OrdinalIgnoreCase);
        if (_accounts.Values.Sum(a => a.InitialCash) != request.InitialCash)
            throw new ArgumentException($"Run '{run.RunId}' has inconsistent initial funding.", nameof(run));
    }

    internal bool Reconciles(PortfolioSnapshot close)
    {
        if (close.TotalEquity <= 0m || close.FunctionalCurrency is { } currency && currency != _run.Currency)
            return false;
        // Financing accrues to cash as well as brokerage accounts. Only trade
        // and commission entries require a brokerage account in CheckFills.
        if (close.DayCashFlows.Any(f => f is (TradeCashFlow or CommissionCashFlow
                or CashInterestCashFlow or MarginInterestCashFlow or ShortRebateCashFlow)
            && (f.Timestamp > close.Timestamp || DateOnly.FromDateTime(f.Timestamp.UtcDateTime) != close.Date
                || !_accounts.ContainsKey(f.AccountId ?? _defaultAccount))))
            return false;
        if (close.Accounts.Count == 0)
            return close.TotalEquity == close.Cash + close.LongMarketValue + close.ShortMarketValue + close.DividendReceivable;
        if (close.Accounts.Count != _accounts.Count)
            return false;

        // Mirror the simulator's summation order. Check each account first and
        // sum account equity separately from market values, avoiding reassociation.
        foreach (var (id, a) in close.Accounts)
        {
            if (!_accounts.TryGetValue(id, out var expected) || a.AccountId != expected.AccountId
                || a.Kind != expected.Kind || a.Rules != expected.Rules
                || a.FunctionalCurrency is { } unit && unit != _run.Currency
                || a.Equity != a.Cash + a.LongMarketValue + a.ShortMarketValue + a.DividendReceivable)
                return false;
        }
        var accounts = close.Accounts.Values;
        return close.Cash == accounts.Sum(a => a.Cash)
            && close.MarginBalance == accounts.Sum(a => a.MarginBalance)
            && close.LongMarketValue == accounts.Sum(a => a.LongMarketValue)
            && close.ShortMarketValue == accounts.Sum(a => a.ShortMarketValue)
            && close.DividendReceivable == accounts.Sum(a => a.DividendReceivable)
            && close.TotalEquity == accounts.Sum(a => a.Equity);
    }

    internal bool CheckFills()
    {
        var result = _run.Result;
        var trades = result.CashFlows.OfType<TradeCashFlow>().ToArray();
        var fees = result.CashFlows.OfType<CommissionCashFlow>().ToArray();
        if (trades.Length != result.Fills.Count || result.Fills.Any(f =>
            f.FilledQuantity is 0 or long.MinValue || f.FillPrice < 0m || f.Commission < 0m
            || f.FillId == Guid.Empty || !result.Universe.Contains(f.Symbol)
            || (f.OrderId == Guid.Empty ? f.Commission != 0 || f.DecisionPrice is not null : f.FillPrice == 0))
            || result.Fills.Select(f => f.FillId).Distinct().Count() != result.Fills.Count)
            throw new ArgumentException($"Run '{_run.RunId}' has invalid or missing fills.");

        // The delisting monitor can write off the entire position at zero. Its
        // orderless fills must match the disclosed forced exits, including multiplicity.
        var forced = result.Fills.Where(f => f.OrderId == Guid.Empty)
            .Select(f => (f.Symbol, DateOnly.FromDateTime(f.FilledAt.UtcDateTime), -f.FilledQuantity, f.FillPrice));
        var liquidations = result.BiasDisclosure?.DelistingLiquidations ?? [];
        if (liquidations.Any(l => l.LastDataDate > l.Date
                || l.HaircutPercent != Math.Clamp(result.Request.DelistingHaircutPercent, 0m, 1m))
            || !SameItems(forced, liquidations.Select(l => (l.Symbol, l.Date, l.Quantity, l.Price))))
            throw new ArgumentException($"Run '{_run.RunId}' has unmatched delisting liquidations.");

        // Compare multisets, not aggregate quantities or chronological tie order.
        var executions = result.Fills.Select(f => (Account(f.AccountId), f.Symbol, f.FilledAt, f.FilledQuantity, f.FillPrice));
        var postings = trades.Select(t => (Account(t.AccountId), t.Symbol, t.Timestamp, t.Quantity, t.Price));
        var charged = result.Fills.Where(f => f.Commission != 0)
            .Select(f => (Account(f.AccountId), f.Symbol, f.FilledAt, f.OrderId, -f.Commission));
        var debited = fees.Select(c => (Account(c.AccountId), c.Symbol, c.Timestamp, c.OrderId, c.Amount));
        if (!SameItems(executions, postings) || !SameItems(charged, debited))
            throw new ArgumentException($"Run '{_run.RunId}' has unmatched fills or commissions.");

        var inputs = result.EngineMetadata?.InputCoverage?.SecurityInputs?
            .ToDictionary(i => i.Symbol, StringComparer.OrdinalIgnoreCase);
        var unitPrices = true;
        foreach (var trade in trades)
        {
            var amount = -trade.Quantity * trade.Price;
            if (inputs is not null)
            {
                if (!inputs.TryGetValue(trade.Symbol, out var input)
                    || !BacktestInstrumentSupport.CanPriceLot(input.LotUnit, input.Multiplier))
                    throw new ArgumentException($"Run '{_run.RunId}' has missing or unsupported trade units.");
                if (input.LotUnit == SecurityLotUnitKind.FaceValue)
                {
                    amount /= 100m;
                    unitPrices = false;
                }
            }
            // Without retained lot terms only the unit-price convention is supported.
            if (amount != trade.Amount)
                throw new ArgumentException($"Run '{_run.RunId}' has inconsistent trade principal.");
        }
        return unitPrices;
    }

    private string Account(string? id)
    {
        if (!_accounts.TryGetValue(id ?? _defaultAccount, out var account) || account.Kind != FinancialAccountKind.Brokerage)
            throw new ArgumentException($"Run '{_run.RunId}' has an unknown trading account.");
        return account.AccountId;
    }

    private static bool SameItems<T>(IEnumerable<T> first, IEnumerable<T> second) where T : notnull
    {
        var counts = first.CountBy(x => x).ToDictionary();
        foreach (var key in second)
        {
            if (!counts.TryGetValue(key, out var remaining) || remaining == 0)
                return false;
            counts[key] = remaining - 1;
        }
        return counts.Values.All(x => x == 0);
    }
}
