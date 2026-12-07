using System.Globalization;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Ledger;
using Meridian.Testing.SyntheticFinance;

namespace Meridian.Backtesting.Tests.SyntheticFinance;

/// <summary>The production state a world leaves behind, plus every control finding raised while it ran.</summary>
internal sealed record SyntheticWorldRun(
    SimulatedPortfolio Portfolio,
    Meridian.Ledger.Ledger Ledger,
    SyntheticObservedBook Book,
    IReadOnlyList<string> ControlFindings);

/// <summary>
/// Runs a <see cref="SyntheticWorld"/> through the real <see cref="SimulatedPortfolio"/> and its
/// double-entry ledger, then reads the book back and runs the production controls
/// (<see cref="BacktestLedgerIntegrityValidator"/>, journal balance, ledger/portfolio cash agreement).
/// Nothing here computes an expected value; expectations come from the oracle or the world's source.
/// </summary>
internal static class SyntheticWorldHarness
{
    // Same intraday convention as SyntheticPortfolioReplay: actions before the open, fills during
    // the session, marks at the close. Financing accrues on the session date itself.
    public static DateTimeOffset ActionTime(DateOnly session) => SyntheticPortfolioReplay.ActionTime(session);

    public static DateTimeOffset FillTime(DateOnly session) => SyntheticPortfolioReplay.FillTime(session);

    public static DateTimeOffset CloseTime(DateOnly session) => SyntheticPortfolioReplay.CloseTime(session);

    public static SyntheticWorldRun Run(SyntheticWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var ledger = new Meridian.Ledger.Ledger();
        var portfolio = new SimulatedPortfolio(
            world.OpeningCash,
            new FixedCommissionModel(0m),
            annualMarginRate: (double)(world.DailyFinancingRate * 365m),
            annualShortRebateRate: 0,
            ledger,
            new DateTimeOffset(world.Sessions[0].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1));

        var bySession = world.Activity.ToLookup(a => a.Session);
        foreach (var session in world.Sessions)
        {
            foreach (var item in bySession[session].OrderBy(a => a.Sequence))
                Apply(portfolio, item);

            if (world.Closes.TryGetValue(session, out var marks))
            {
                foreach (var (symbol, close) in marks.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    portfolio.UpdateLastPrice(symbol, close);
            }
        }

        var last = world.Sessions[^1];
        // TakeSnapshot runs BacktestLedgerIntegrityValidator and retains its breaks.
        portfolio.TakeSnapshot(CloseTime(last), last);
        var findings = new List<string>();
        findings.AddRange(portfolio.LedgerIntegrityBreaks.Select(b => "ledger integrity: " + b.Check + " " + b.Message));
        findings.AddRange(ledger.Journal.Where(j => !j.IsBalanced).Select(j => "unbalanced journal: " + j.Description));
        var ledgerCash = ledger.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId));
        if (ledgerCash != portfolio.Cash)
            findings.Add(string.Create(CultureInfo.InvariantCulture, $"ledger cash {ledgerCash} differs from portfolio cash {portfolio.Cash}"));

        var book = new SyntheticObservedBook(
            portfolio.Cash,
            portfolio.GetCurrentPositions().Where(kv => kv.Value.Quantity != 0)
                .ToDictionary(kv => kv.Key, kv => kv.Value.Quantity, StringComparer.Ordinal),
            portfolio.GetOpenLots().GroupBy(lot => lot.Symbol)
                .ToDictionary(g => g.Key, g => g.Sum(lot => lot.CostBasis()), StringComparer.Ordinal),
            portfolio.ComputeCurrentEquity());
        return new SyntheticWorldRun(portfolio, ledger, book, findings);
    }

    /// <summary>
    /// Runs the faulted world and classifies the result against the clean world's oracle
    /// expectation. A refusal is recorded only for the input-validation exceptions the portfolio
    /// raises on purpose; anything else propagates as a test failure.
    /// </summary>
    public static SyntheticFaultDetection Detect(SyntheticFaultedWorld faulted)
    {
        ArgumentNullException.ThrowIfNull(faulted);
        var expected = SyntheticPortfolioOracle.Evaluate(faulted.Clean);
        SyntheticWorldRun run;
        try
        {
            run = Run(faulted.Faulted);
        }
        catch (Exception ex) when (ex is FillRejectedException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return SyntheticFaultDetection.Classify(faulted, ex, [], []);
        }

        return SyntheticFaultDetection.Classify(faulted, null, run.ControlFindings,
            SyntheticExpectationComparer.Differences(run.Book, expected));
    }

    private static void Apply(SimulatedPortfolio portfolio, SyntheticActivity item)
    {
        switch (item)
        {
            case SyntheticTrade trade:
                portfolio.ProcessFill(new FillEvent(trade.FillId, trade.OrderId, trade.Symbol, trade.Quantity,
                    trade.Price, trade.Commission, FillTime(trade.Session)));
                break;
            case SyntheticSplit split:
                portfolio.ApplyAssetEvent(new AssetEvent(ActionTime(split.Session), split.Symbol, AssetEventType.Split,
                    PositionFactor: split.Factor, Description: "Synthetic split"));
                break;
            case SyntheticCashDividend dividend:
                portfolio.ApplyAssetEvent(new AssetEvent(ActionTime(dividend.Session), dividend.Symbol, AssetEventType.Dividend,
                    CashPerShare: dividend.AmountPerShare, Description: "Synthetic dividend"));
                break;
            case SyntheticFinancingAccrual financing:
                portfolio.AccrueDailyInterest(financing.Session);
                break;
            default:
                throw new NotSupportedException(item.GetType().Name);
        }
    }
}
