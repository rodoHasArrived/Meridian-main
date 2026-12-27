using FluentAssertions;
using FsCheck.Xunit;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Ledger;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Replays generated trades, commissions and dividends and requires ledger cash to equal portfolio cash
/// exactly at every day-end snapshot.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LedgerCashPropertyTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Symbols = ["AAA", "BBB", "CCC"];
    private const decimal InitialCash = 1_000_000m;
    private const string AccountId = BacktestDefaults.DefaultBrokerageAccountId;

    [Property(MaxTest = 100)]
    public void LedgerCashEqualsPortfolioCashAtEverySnapshot(int[] seeds)
    {
        var ledger = new Meridian.Ledger.Ledger();
        // No interest rates, so cash moves only with the trades and dividends tracked below.
        var portfolio = new SimulatedPortfolio(InitialCash, new FixedCommissionModel(0), 0, 0, ledger, Start)
        { FailOnLedgerIntegrityBreak = true };
        var expectedCash = InitialCash;
        var held = Symbols.ToDictionary(static symbol => symbol, static _ => 0L);

        var days = Math.Min(seeds.Length, 25);
        for (var day = 0; day <= days; day++)
        {
            if (day < days)
            {
                var seed = Math.Abs((long)seeds[day]);
                var symbol = Symbols[seed % Symbols.Length];
                // Signed quantities let a position open, extend, reduce, close or flip to short.
                var quantity = (seed / 3 % 201) - 100;
                var price = 1m + (seed / 7 % 50_000 / 100m);
                var commission = seed / 11 % 500 / 100m;
                if (quantity != 0)
                {
                    portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), symbol, quantity, price, commission,
                        Start.AddDays(day).AddHours(15)));
                    expectedCash -= (quantity * price) + commission;
                    held[symbol] += quantity;
                }

                if (seed % 5 == 0)
                {
                    portfolio.ApplyAssetEvent(new(Start.AddDays(day).AddHours(16), symbol, AssetEventType.Dividend, CashPerShare: 0.25m));
                    expectedCash += held[symbol] * 0.25m;
                }
            }

            var at = Start.AddDays(day).AddHours(23);
            var snapshot = portfolio.TakeSnapshot(at, DateOnly.FromDateTime(at.UtcDateTime));

            snapshot.Cash.Should().Be(expectedCash);
            ledger.GetBalanceAsOf(LedgerAccounts.CashAccount(AccountId), at).Should().Be(snapshot.Cash);
        }

        portfolio.LedgerIntegrityBreaks.Should().BeEmpty();
        ledger.Journal.Should().OnlyContain(static entry => entry.IsBalanced);
    }
}
