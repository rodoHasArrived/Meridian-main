namespace Meridian.Testing.SyntheticFinance;

/// <summary>Independently computed expected outcome of a scenario's activity stream.</summary>
/// <param name="Cash">Opening cash − Σ(quantity × price) − Σ commission + Σ dividends.</param>
/// <param name="Quantities">Signed whole-share position per symbol; flat symbols are omitted.</param>
/// <param name="OpenBasis">Remaining FIFO securities basis per symbol, excluding commission.</param>
/// <param name="Marks">Valuation price per held symbol: the reference close on the last session.</param>
/// <param name="TotalFinancing">Margin financing charged to cash by <see cref="SyntheticFinancingAccrual"/> events (positive = cost).</param>
public sealed record SyntheticPortfolioExpectation(
    decimal OpeningCash,
    decimal Cash,
    IReadOnlyDictionary<string, long> Quantities,
    IReadOnlyDictionary<string, decimal> OpenBasis,
    IReadOnlyDictionary<string, decimal> Marks,
    decimal TotalCommissions,
    decimal TotalDividends,
    decimal RealizedGross,
    decimal TotalFinancing = 0m)
{
    public decimal MarketValue => Quantities.Sum(kv => kv.Value * Marks[kv.Key]);

    public decimal Equity => Cash + MarketValue;

    public decimal UnrealizedGross => MarketValue - OpenBasis.Values.Sum();
}

/// <summary>
/// A deliberately small reference calculator. It shares no code with Meridian's portfolio,
/// ledger or lot engines, so agreement between the two is evidence rather than a tautology.
/// </summary>
/// <remarks>
/// Policies it implements, and therefore asserts of a consumer: immediate cash settlement;
/// commission is a cash outflow kept out of securities basis; FIFO lot relief; a split
/// multiplies lot quantities and leaves lot basis unchanged; a dividend pays the amount per
/// share on the quantity held when it is applied; a financing accrual charges a negative cash
/// balance one day at the world's daily rate (compounding on the next accrual). It does not model
/// shorts, multi-currency, bond accrued interest, or withholding — worlds never contain them.
/// </remarks>
public static class SyntheticPortfolioOracle
{
    public static SyntheticPortfolioExpectation Evaluate(SyntheticScenario scenario)
        => Evaluate(scenario.Spec.OpeningCash, scenario.Activity, symbol => scenario.FinalClose(symbol));

    public static SyntheticPortfolioExpectation Evaluate(SyntheticWorld world)
        => Evaluate(world.OpeningCash, world.Activity, world.FinalMark, world.DailyFinancingRate);

    public static SyntheticPortfolioExpectation Evaluate(
        decimal openingCash,
        IEnumerable<SyntheticActivity> activity,
        Func<string, decimal> mark,
        decimal dailyFinancingRate = 0m)
    {
        var cash = openingCash;
        var financing = 0m;
        var commissions = 0m;
        var dividends = 0m;
        var realized = 0m;
        var lots = new Dictionary<string, List<(decimal Quantity, decimal Basis)>>(StringComparer.Ordinal);

        foreach (var item in activity.OrderBy(a => a.Sequence))
        {
            if (item is SyntheticFinancingAccrual)
            {
                if (cash < 0m)
                {
                    var charge = -cash * dailyFinancingRate;
                    cash -= charge;
                    financing += charge;
                }

                continue;
            }

            var book = lots.TryGetValue(item.Symbol, out var existing) ? existing : lots[item.Symbol] = [];
            switch (item)
            {
                case SyntheticTrade { Quantity: > 0 } buy:
                    cash -= buy.Quantity * buy.Price + buy.Commission;
                    commissions += buy.Commission;
                    book.Add((buy.Quantity, buy.Quantity * buy.Price));
                    break;

                case SyntheticTrade sell:
                    var toClose = (decimal)-sell.Quantity;
                    if (toClose > book.Sum(l => l.Quantity))
                        throw new InvalidOperationException($"Activity {sell.Sequence} sells more {sell.Symbol} than is held; the oracle does not model shorts.");
                    cash += toClose * sell.Price - sell.Commission;
                    commissions += sell.Commission;
                    var relievedBasis = 0m;
                    while (toClose > 0m)
                    {
                        var (quantity, basis) = book[0];
                        var take = Math.Min(quantity, toClose);
                        var portion = take == quantity ? basis : basis * take / quantity;
                        relievedBasis += portion;
                        toClose -= take;
                        if (take == quantity)
                            book.RemoveAt(0);
                        else
                            book[0] = (quantity - take, basis - portion);
                    }

                    realized += -sell.Quantity * sell.Price - relievedBasis;
                    break;

                case SyntheticSplit split:
                    for (var i = 0; i < book.Count; i++)
                        book[i] = (book[i].Quantity * split.Factor, book[i].Basis);
                    break;

                case SyntheticCashDividend dividend:
                    var paid = book.Sum(l => l.Quantity) * dividend.AmountPerShare;
                    cash += paid;
                    dividends += paid;
                    break;

                default:
                    throw new NotSupportedException(item.GetType().Name);
            }
        }

        var held = lots.Where(kv => kv.Value.Sum(l => l.Quantity) != 0m).ToArray();
        return new SyntheticPortfolioExpectation(
            openingCash,
            cash,
            held.ToDictionary(kv => kv.Key, kv => (long)kv.Value.Sum(l => l.Quantity), StringComparer.Ordinal),
            held.ToDictionary(kv => kv.Key, kv => kv.Value.Sum(l => l.Basis), StringComparer.Ordinal),
            held.ToDictionary(kv => kv.Key, kv => mark(kv.Key), StringComparer.Ordinal),
            commissions,
            dividends,
            realized,
            financing);
    }
}
