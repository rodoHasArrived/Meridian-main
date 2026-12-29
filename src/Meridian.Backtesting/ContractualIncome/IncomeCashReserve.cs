using Meridian.Contracts.CashFlows;

namespace Meridian.Backtesting.ContractualIncome;

/// <summary>Cash left after all withdrawals through Date. Receipts settle before same-day withdrawals.</summary>
public sealed record IncomeCoverage(DateOnly Date, decimal Withdrawal, decimal BaseCash, decimal StressCash);

/// <summary>Keep every cumulative cash balance nonnegative in both paths, without selling residual marks.</summary>
internal sealed class IncomeCashReserve
{
    private readonly IncomeCoverage[] _balances;
    private readonly DateOnly _start;
    private readonly DateOnly _horizon;

    internal IReadOnlyList<IncomeCoverage> Coverage => _balances;

    internal IncomeCashReserve(DateOnly start, DateOnly horizon, decimal capital,
        IReadOnlyDictionary<DateOnly, decimal>? withdrawals, bool requireHorizon = false)
    {
        _start = start;
        _horizon = horizon;
        withdrawals ??= new Dictionary<DateOnly, decimal>();
        if (!requireHorizon && withdrawals.Count == 0)
        {
            _balances = [];
            return;
        }

        if (withdrawals.Any(x => x.Key <= start || x.Key > horizon || x.Value <= 0)
            || withdrawals.Values.Sum() > capital)
            throw new ArgumentException("Withdrawals must be positive, inside the holding period and covered by starting capital.");

        // Include the horizon even without a final withdrawal so funding paid there is covered.
        var cash = capital;
        _balances = withdrawals.Keys.Append(horizon).Distinct().Order().Select(date =>
        {
            var amount = withdrawals.GetValueOrDefault(date);
            cash -= amount;
            return new IncomeCoverage(date, amount, cash, cash);
        }).ToArray();
    }

    internal int Allocate(int requested, decimal cost, ContractualCashFlowRun baseline,
        ContractualCashFlowRun stress, decimal baseFunding = 0, decimal stressFunding = 0)
    {
        if (_balances.Length == 0 || requested == 0)
            return requested;

        var left = CashImpact(baseline, cost, baseFunding);
        var right = CashImpact(stress, cost, stressFunding);
        var units = requested;
        for (var i = 0; i < _balances.Length; i++)
        {
            units = Limit(units, _balances[i].BaseCash, left[i]);
            units = Limit(units, _balances[i].StressCash, right[i]);
        }
        for (var i = 0; i < _balances.Length; i++)
        {
            var row = _balances[i];
            _balances[i] = row with
            {
                BaseCash = row.BaseCash + units * left[i],
                StressCash = row.StressCash + units * right[i]
            };
        }
        return units;
    }

    private static int Limit(int units, decimal available, decimal impact)
    {
        if (impact >= 0 || -impact * units <= available)
            return units;
        var limit = (int)decimal.Floor(available / -impact);
        return -impact * limit > available ? limit - 1 : limit;
    }

    internal decimal[] CashImpact(ContractualCashFlowRun run, decimal cost, decimal funding)
    {
        var impact = new decimal[_balances.Length];
        var cash = -cost;
        var events = run.Result.Events;
        var index = 0;
        for (var i = 0; i < impact.Length; i++)
        {
            var date = _balances[i].Date;
            while (index < events.Count && events[index].Date <= date)
            {
                var payment = events[index++];
                if (payment.Date > _start)
                    cash += payment.NetCash;
            }
            impact[i] = date == _horizon ? cash - funding : cash;
        }
        return impact;
    }
}
