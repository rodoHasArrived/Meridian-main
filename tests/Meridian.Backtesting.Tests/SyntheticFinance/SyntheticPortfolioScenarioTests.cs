using FluentAssertions;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Ledger;
using Meridian.Testing.SyntheticFinance;

namespace Meridian.Backtesting.Tests.SyntheticFinance;

/// <summary>
/// Replays seeded synthetic scenarios through the real <see cref="SimulatedPortfolio"/> and its
/// double-entry ledger, then compares the result with <see cref="SyntheticPortfolioOracle"/>,
/// which shares no code with either. A failing seed writes a reproduction package (see
/// <see cref="SyntheticScenarioEvidence"/>); rerun it with <c>MERIDIAN_SYNTHETIC_SEEDS=&lt;seed&gt;</c>.
/// </summary>
public sealed class SyntheticPortfolioScenarioTests
{
    private static readonly DateOnly Start = new(2026, 1, 5);

    public static IEnumerable<object[]> Seeds()
        => SyntheticScenarioEvidence.Seeds(Enumerable.Range(1, 40).Select(i => (ulong)i * 7_919UL))
            .Select(seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void GeneratedActivity_ReconcilesPortfolioLedgerAndOracle(ulong seed)
    {
        var scenario = SyntheticScenarioGenerator.Generate(new SyntheticScenarioSpec(
            "portfolio-ledger-oracle", seed, Start, SessionCount: 80, InstrumentCount: 5, TradeCount: 60));

        WithEvidence(scenario, nameof(GeneratedActivity_ReconcilesPortfolioLedgerAndOracle), () =>
        {
            var ledger = new Meridian.Ledger.Ledger();
            var portfolio = SyntheticPortfolioReplay.Run(scenario, ledger);
            var expected = SyntheticPortfolioOracle.Evaluate(scenario);

            AssertMatchesExpectation(portfolio, expected);
            AssertLedgerAgrees(portfolio, ledger, scenario);
        });
    }

    [Fact]
    public void LargerScenario_StillReconcilesAcrossEveryRegimeAndCorporateAction()
    {
        var scenario = SyntheticScenarioGenerator.Generate(new SyntheticScenarioSpec(
            "portfolio-ledger-oracle-large", 20_261_207UL, Start, SessionCount: 504, InstrumentCount: 12, TradeCount: 1_500));

        scenario.Activity.OfType<SyntheticSplit>().Should().ContainSingle();
        scenario.Activity.OfType<SyntheticCashDividend>().Should().ContainSingle();
        scenario.Instruments.Select(i => i.Regime).Distinct().Should().HaveCount(4, "losing and flat instruments are always present");

        WithEvidence(scenario, nameof(LargerScenario_StillReconcilesAcrossEveryRegimeAndCorporateAction), () =>
        {
            var ledger = new Meridian.Ledger.Ledger();
            var portfolio = SyntheticPortfolioReplay.Run(scenario, ledger);
            var expected = SyntheticPortfolioOracle.Evaluate(scenario);

            AssertMatchesExpectation(portfolio, expected);
            AssertLedgerAgrees(portfolio, ledger, scenario);
        });
    }

    [Fact]
    public void ReplayingAScenarioInTwoEnvironments_GivesIdenticalIndependentBooks()
    {
        var spec = new SyntheticScenarioSpec("isolation", 42UL, Start, SessionCount: 40, InstrumentCount: 3, TradeCount: 30);
        var first = SyntheticScenarioGenerator.Generate(spec);
        var second = SyntheticScenarioGenerator.Generate(spec);
        var firstLedger = new Meridian.Ledger.Ledger();
        var secondLedger = new Meridian.Ledger.Ledger();

        var firstPortfolio = SyntheticPortfolioReplay.Run(first, firstLedger);
        var secondPortfolio = SyntheticPortfolioReplay.Run(second, secondLedger);
        secondPortfolio.Cash.Should().Be(firstPortfolio.Cash);
        secondLedger.Journal.Should().HaveCount(firstLedger.Journal.Count);

        // Mutating one environment must leave the other untouched.
        var before = firstPortfolio.Cash;
        secondPortfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), first.Instruments[0].Symbol, 1, 10m, 0m,
            SyntheticPortfolioReplay.FillTime(first.Sessions[^1])));
        firstPortfolio.Cash.Should().Be(before);
        firstLedger.Journal.Should().HaveCount(secondLedger.Journal.Count - 1);
    }

    private static void AssertMatchesExpectation(SimulatedPortfolio portfolio, SyntheticPortfolioExpectation expected)
    {
        portfolio.Cash.Should().Be(expected.Cash, "cash is opening cash less consideration and commission plus dividends");

        portfolio.GetCurrentPositions()
            .Where(kv => kv.Value.Quantity != 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Quantity)
            .Should().BeEquivalentTo(expected.Quantities);

        portfolio.GetOpenLots()
            .GroupBy(lot => lot.Symbol)
            .ToDictionary(g => g.Key, g => g.Sum(lot => lot.CostBasis()))
            .Should().BeEquivalentTo(expected.OpenBasis, "FIFO relief and split basis preservation leave this basis");

        portfolio.ComputeCurrentEquity().Should().Be(expected.Equity, "equity is cash plus positions at the final reference close");
    }

    private static void AssertLedgerAgrees(SimulatedPortfolio portfolio, Meridian.Ledger.Ledger ledger, SyntheticScenario scenario)
    {
        ledger.Journal.Should().NotBeEmpty();
        ledger.Journal.Should().OnlyContain(entry => entry.IsBalanced);
        var lines = ledger.Journal.SelectMany(entry => entry.Lines).ToArray();
        lines.Sum(line => line.Debit).Should().Be(lines.Sum(line => line.Credit), "total debits equal total credits");
        ledger.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(portfolio.Cash);

        var close = SyntheticPortfolioReplay.CloseTime(scenario.Sessions[^1]);
        var snapshot = portfolio.TakeSnapshot(close, scenario.Sessions[^1]);
        BacktestLedgerIntegrityValidator.Validate(ledger, snapshot).Should().BeEmpty();
    }

    private static void WithEvidence(SyntheticScenario scenario, string testName, Action assertions)
    {
        try
        {
            assertions();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var path = SyntheticScenarioEvidence.WriteFailure(scenario, testName, ex);
            throw new InvalidOperationException($"Synthetic scenario seed {scenario.Spec.Seed} failed; reproduction package: {path}", ex);
        }
    }
}

/// <summary>Drives a scenario's activity through <see cref="SimulatedPortfolio"/> in session order.</summary>
internal static class SyntheticPortfolioReplay
{
    // Corporate actions apply before the open, fills during the session, marks at the close.
    public static DateTimeOffset ActionTime(DateOnly session) => new(session.ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero);

    public static DateTimeOffset FillTime(DateOnly session) => new(session.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero);

    public static DateTimeOffset CloseTime(DateOnly session) => new(session.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero);

    public static SimulatedPortfolio Run(SyntheticScenario scenario, Meridian.Ledger.Ledger ledger)
    {
        var portfolio = new SimulatedPortfolio(
            scenario.Spec.OpeningCash,
            new FixedCommissionModel(0m),
            annualMarginRate: 0,
            annualShortRebateRate: 0,
            ledger,
            new DateTimeOffset(scenario.Sessions[0].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero))
        {
            FailOnLedgerIntegrityBreak = true,
        };

        var bySession = scenario.Activity.ToLookup(a => a.Session);
        for (var i = 0; i < scenario.Sessions.Count; i++)
        {
            var session = scenario.Sessions[i];
            foreach (var item in bySession[session].OrderBy(a => a.Sequence))
            {
                switch (item)
                {
                    case SyntheticTrade trade:
                        portfolio.ProcessFill(new FillEvent(trade.FillId, trade.OrderId, trade.Symbol, trade.Quantity,
                            trade.Price, trade.Commission, FillTime(session)));
                        break;
                    case SyntheticSplit split:
                        portfolio.ApplyAssetEvent(new AssetEvent(ActionTime(session), split.Symbol, AssetEventType.Split,
                            PositionFactor: split.Factor, Description: "Synthetic split"));
                        break;
                    case SyntheticCashDividend dividend:
                        portfolio.ApplyAssetEvent(new AssetEvent(ActionTime(session), dividend.Symbol, AssetEventType.Dividend,
                            CashPerShare: dividend.AmountPerShare, Description: "Synthetic dividend"));
                        break;
                }
            }

            foreach (var instrument in scenario.Instruments)
                portfolio.UpdateLastPrice(instrument.Symbol, scenario.ReferenceBars[instrument.Symbol][i].Close);
        }

        return portfolio;
    }
}
