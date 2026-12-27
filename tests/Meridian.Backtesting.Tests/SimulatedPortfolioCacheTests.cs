using FluentAssertions;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Guards the cached aggregate views on <see cref="SimulatedPortfolio"/>.
/// </summary>
/// <remarks>
/// <para>
/// Equity and position views are rebuilt from every account, position, and lot. The engine exposes
/// them through <c>IBacktestContext.PortfolioValue</c> and <c>.Positions</c>, so a strategy reading
/// its own equity once per bar previously paid a full rebuild per bar. They are now cached against
/// a state version.
/// </para>
/// <para>
/// The failure mode that matters is not a slow rebuild but a missed invalidation: a stale equity is
/// a silently wrong answer that no downstream assertion would catch. Each test below mutates the
/// portfolio through one of the four mutating members and asserts the views moved with it.
/// </para>
/// </remarks>
public sealed class SimulatedPortfolioCacheTests
{
    private static SimulatedPortfolio CreatePortfolio(decimal initialCash = 100_000m)
        => new(initialCash, new FixedCommissionModel(0m), annualMarginRate: 0.05, annualShortRebateRate: 0.02);

    private static FillEvent Fill(string symbol, long qty, decimal price)
        => new(Guid.NewGuid(), Guid.NewGuid(), symbol, qty, price, 0m, DateTimeOffset.UtcNow);

    // ── Invalidation on each mutating member ─────────────────────────────────

    [Fact]
    public void ProcessFill_InvalidatesPositions()
    {
        var portfolio = CreatePortfolio();
        portfolio.GetCurrentPositions().Should().BeEmpty();

        portfolio.ProcessFill(Fill("SPY", 10, 400m));

        portfolio.GetCurrentPositions().Should().ContainKey("SPY");
        portfolio.GetCurrentPositions()["SPY"].Quantity.Should().Be(10);
    }

    [Fact]
    public void ProcessFill_InvalidatesEquity()
    {
        var portfolio = CreatePortfolio(100_000m);
        portfolio.UpdateLastPrice("SPY", 400m);
        var before = portfolio.ComputeCurrentEquity();

        // Buying at the mark is cash-neutral in equity terms; selling above it is not.
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.UpdateLastPrice("SPY", 500m);

        portfolio.ComputeCurrentEquity().Should().BeGreaterThan(before);
    }

    [Fact]
    public void UpdateLastPrice_InvalidatesEquity()
    {
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.UpdateLastPrice("SPY", 400m);
        var atCost = portfolio.ComputeCurrentEquity();

        portfolio.UpdateLastPrice("SPY", 450m);

        portfolio.ComputeCurrentEquity().Should().Be(atCost + 10 * 50m);
    }

    [Fact]
    public void UpdateLastPrice_InvalidatesAccountSnapshots()
    {
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.UpdateLastPrice("SPY", 400m);
        var before = portfolio.GetAccountSnapshots().Values.Sum(s => s.LongMarketValue);

        portfolio.UpdateLastPrice("SPY", 450m);

        portfolio.GetAccountSnapshots().Values.Sum(s => s.LongMarketValue).Should().BeGreaterThan(before);
    }

    [Fact]
    public void AccrueDailyInterest_InvalidatesEquity()
    {
        // Borrow against the account so there is a margin balance to accrue against.
        var portfolio = CreatePortfolio(10_000m);
        portfolio.ProcessFill(Fill("SPY", 100, 200m));
        portfolio.UpdateLastPrice("SPY", 200m);
        var before = portfolio.ComputeCurrentEquity();

        for (var day = 0; day < 30; day++)
        {
            portfolio.AccrueDailyInterest(new DateOnly(2026, 1, 1).AddDays(day));
        }

        // Margin interest is a cost, so equity must fall — and must not be served from cache.
        portfolio.ComputeCurrentEquity().Should().BeLessThan(before);
    }

    // ── Repeated reads stay consistent ───────────────────────────────────────

    [Fact]
    public void RepeatedReads_WithoutMutation_AreEqual()
    {
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.UpdateLastPrice("SPY", 415m);

        var first = portfolio.ComputeCurrentEquity();
        var second = portfolio.ComputeCurrentEquity();
        var third = portfolio.ComputeCurrentEquity();

        second.Should().Be(first);
        third.Should().Be(first);
    }

    [Fact]
    public void CachedViewsAgreeWithSnapshot()
    {
        // TakeSnapshot and the cached accessors derive from the same builders; if the cache served
        // a stale view to one and not the other, a run's reported equity would disagree with the
        // equity its own strategy observed.
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.ProcessFill(Fill("QQQ", 5, 300m));
        portfolio.UpdateLastPrice("SPY", 420m);
        portfolio.UpdateLastPrice("QQQ", 310m);

        var equity = portfolio.ComputeCurrentEquity();
        var positions = portfolio.GetCurrentPositions();
        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, new DateOnly(2026, 1, 2));

        snapshot.TotalEquity.Should().Be(equity);
        snapshot.Positions.Should().HaveCount(positions.Count);
        snapshot.Positions["SPY"].Quantity.Should().Be(positions["SPY"].Quantity);
        snapshot.Positions["QQQ"].Quantity.Should().Be(positions["QQQ"].Quantity);
    }

    [Fact]
    public void InterleavedMutationAndReads_TrackEveryStep()
    {
        // A read between each mutation is the pattern a per-bar strategy produces, and the one most
        // likely to expose a version that fails to advance.
        var portfolio = CreatePortfolio();
        var observed = new List<decimal>();

        for (var i = 1; i <= 5; i++)
        {
            portfolio.ProcessFill(Fill("SPY", 1, 100m));
            portfolio.UpdateLastPrice("SPY", 100m + (i * 10m));
            observed.Add(portfolio.ComputeCurrentEquity());
        }

        observed.Should().OnlyHaveUniqueItems();
        observed.Should().BeInAscendingOrder();
    }

    [Fact]
    public void PositionsView_ReflectsPositionBeingClosed()
    {
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.GetCurrentPositions().Should().ContainKey("SPY");

        portfolio.ProcessFill(Fill("SPY", -10, 410m));

        portfolio.GetCurrentPositions().Should().NotContainKey("SPY");
    }

    [Fact]
    public void CachedPortfolioViews_RejectCallerMutation()
    {
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("AAPL", 100, 150m));

        var positions = portfolio.GetCurrentPositions();
        var accounts = portfolio.GetAccountSnapshots();

        // Strategy code is user-authored (plugins, QuantScript lambdas), so a cast-and-mutate is
        // reachable. Caching made the returned instance shared with every later reader and with
        // TakeSnapshot, so the view has to be genuinely immutable rather than merely typed as such.
        ((System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<string, Position>>)positions)
            .Invoking(collection => collection.Clear())
            .Should().Throw<NotSupportedException>();

        ((System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<string, FinancialAccountSnapshot>>)accounts)
            .Invoking(collection => collection.Clear())
            .Should().Throw<NotSupportedException>();

        portfolio.GetCurrentPositions().Should().ContainKey("AAPL");
    }
    // ── Price-only re-marking of the positions view ──────────────────────────

    [Fact]
    public void PriceTicks_RemarkOnlyTickedSymbol_AndMatchFullRebuild()
    {
        // A price tick re-marks the cached positions view for that symbol alone. Every read in a
        // long, deterministic sequence of fills (opens, partial closes, flips to short, closes),
        // ticks on held and unheld symbols in mixed case, and accrual days must equal a rebuild
        // from account state: same symbols, same order, same quantities, cost, P&L and lots.
        var portfolio = new SimulatedPortfolio(
            [
                FinancialAccount.CreateDefaultBrokerage(1_000_000m, 0.05, 0.02),
                FinancialAccount.CreateDefaultBrokerage(500_000m, 0.05, 0.02, accountId: "second", displayName: "Second")
            ],
            BacktestDefaults.DefaultBrokerageAccountId,
            new FixedCommissionModel(1m));
        var symbols = new[] { "AAA", "BBB", "CCC", "DDD", "EEE", "FFF" };
        var prices = symbols.ToDictionary(symbol => symbol, _ => 100m);
        var random = new Random(20261207);
        var start = new DateTimeOffset(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);

        for (var step = 0; step < 2_000; step++)
        {
            var symbol = symbols[random.Next(symbols.Length)];
            switch (random.Next(10))
            {
                case 0 or 1:
                    var held = portfolio.GetCurrentPositions().TryGetValue(symbol, out var position) ? position.Quantity : 0;
                    var quantity = held != 0 && random.Next(2) == 0 ? -held - random.Next(-2, 3) : random.Next(-20, 21);
                    if (quantity == 0)
                        quantity = 1;
                    portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), symbol, quantity, prices[symbol], 1m,
                        start.AddMinutes(step), random.Next(3) == 0 ? "second" : null));
                    break;
                case 2:
                    portfolio.AccrueDailyInterest(DateOnly.FromDateTime(start.UtcDateTime).AddDays(step));
                    break;
                default:
                    prices[symbol] = Math.Max(1m, prices[symbol] + random.Next(-300, 301) / 100m);
                    portfolio.UpdateLastPrice(random.Next(2) == 0 ? symbol.ToLowerInvariant() : symbol, prices[symbol]);
                    portfolio.UpdateLastPrice("UNHELD", 50m + step);
                    break;
            }

            if (random.Next(3) != 0)
                AssertPositionsMatchRebuild(portfolio);
        }

        AssertPositionsMatchRebuild(portfolio);
    }

    [Fact]
    public void PriceTick_DoesNotChangeAPositionsViewAlreadyHandedOut()
    {
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.ProcessFill(Fill("QQQ", 5, 300m));
        portfolio.UpdateLastPrice("SPY", 400m);
        portfolio.UpdateLastPrice("QQQ", 300m);
        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, new DateOnly(2026, 1, 2));
        var heldByStrategy = portfolio.GetCurrentPositions();

        portfolio.UpdateLastPrice("SPY", 450m);
        var current = portfolio.GetCurrentPositions();

        current["SPY"].UnrealizedPnl.Should().Be(500m);
        snapshot.Positions["SPY"].UnrealizedPnl.Should().Be(0m, "a retained day-end snapshot is evidence and must not move");
        heldByStrategy["SPY"].UnrealizedPnl.Should().Be(0m);
        current.Should().NotBeSameAs(heldByStrategy);
    }

    [Fact]
    public void PriceTick_ReusesUntickedPositions_AndUnheldTicksReuseTheView()
    {
        // Structural guard for the per-bar cost: a tick rebuilds only its own symbol's position,
        // and a tick on a symbol with no position does not copy the view at all.
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.ProcessFill(Fill("QQQ", 5, 300m));
        var before = portfolio.GetCurrentPositions();

        portfolio.UpdateLastPrice("NOPE", 12m);
        portfolio.GetCurrentPositions().Should().BeSameAs(before);

        portfolio.UpdateLastPrice("SPY", 401m);
        var after = portfolio.GetCurrentPositions();

        after.Should().NotBeSameAs(before);
        after["QQQ"].Should().BeSameAs(before["QQQ"]);
        after["SPY"].Should().NotBeSameAs(before["SPY"]);
        after.Keys.Should().Equal(before.Keys);
    }

    // ── Fill-only re-marking of the positions view ───────────────────────────

    [Fact]
    public void FillThatKeepsASymbolOpen_RemarksOnlyThatSymbol_AndMatchesFullRebuild()
    {
        // Structural guard for the per-fill cost: adding to, partly closing or flipping a position
        // that stays open rebuilds only that symbol's position. Opening or closing a symbol still
        // rebuilds the view.
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(Fill("SPY", 10, 400m));
        portfolio.ProcessFill(Fill("QQQ", 5, 300m));
        portfolio.ProcessFill(Fill("IWM", 7, 200m));
        var before = portfolio.GetCurrentPositions();

        portfolio.ProcessFill(Fill("QQQ", 3, 301m));
        var added = portfolio.GetCurrentPositions();
        added.Should().NotBeSameAs(before);
        added["SPY"].Should().BeSameAs(before["SPY"]);
        added["IWM"].Should().BeSameAs(before["IWM"]);
        added["QQQ"].Quantity.Should().Be(8);
        added.Keys.Should().Equal(before.Keys);
        before["QQQ"].Quantity.Should().Be(5, "a positions view already handed out must not move");
        AssertPositionsMatchRebuild(portfolio);

        portfolio.ProcessFill(Fill("QQQ", -12, 302m));
        var flipped = portfolio.GetCurrentPositions();
        flipped["SPY"].Should().BeSameAs(before["SPY"]);
        flipped["QQQ"].Quantity.Should().Be(-4);
        flipped["QQQ"].OpenLots.Should().ContainSingle().Which.IsShort.Should().BeTrue();
        AssertPositionsMatchRebuild(portfolio);

        portfolio.ProcessFill(Fill("QQQ", 4, 300m));
        var closed = portfolio.GetCurrentPositions();
        closed.Should().NotContainKey("QQQ");
        closed["SPY"].Should().NotBeSameAs(before["SPY"], "closing a symbol rebuilds the view");
        AssertPositionsMatchRebuild(portfolio);

        portfolio.ProcessFill(Fill("QQQ", 2, 300m));
        portfolio.GetCurrentPositions()["QQQ"].Quantity.Should().Be(2);
        AssertPositionsMatchRebuild(portfolio);
    }

    [Fact]
    public void FillAcrossAccounts_ThatNetsASymbolInOrOut_MatchesFullRebuild()
    {
        // Each account keeps its position open, but the aggregate across accounts can net to zero
        // (absent from the view) or away from zero (present). Neither may be served from a re-mark.
        var portfolio = new SimulatedPortfolio(
            [
                FinancialAccount.CreateDefaultBrokerage(1_000_000m, 0.05, 0.02),
                FinancialAccount.CreateDefaultBrokerage(1_000_000m, 0.05, 0.02, accountId: "second", displayName: "Second")
            ],
            BacktestDefaults.DefaultBrokerageAccountId,
            new FixedCommissionModel(0m));
        var at = new DateTimeOffset(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);
        FillEvent AccountFill(string symbol, long qty, string? account) =>
            new(Guid.NewGuid(), Guid.NewGuid(), symbol, qty, 100m, 0m, at, account);

        portfolio.ProcessFill(AccountFill("SPY", 10, null));
        portfolio.ProcessFill(AccountFill("QQQ", 10, null));
        portfolio.ProcessFill(AccountFill("QQQ", -5, "second"));
        portfolio.GetCurrentPositions()["QQQ"].Quantity.Should().Be(5);

        portfolio.ProcessFill(AccountFill("QQQ", -5, null));
        portfolio.GetCurrentPositions().Should().NotContainKey("QQQ", "5 long and 5 short net to no aggregate position");
        AssertPositionsMatchRebuild(portfolio);

        portfolio.ProcessFill(AccountFill("QQQ", 3, null));
        portfolio.GetCurrentPositions()["QQQ"].Quantity.Should().Be(3);
        AssertPositionsMatchRebuild(portfolio);
    }

    // ── Equity read without building account snapshots ───────────────────────

    [Fact]
    public void CurrentEquity_MatchesSnapshotEquity_AndAnIndependentValuation_AtEveryStep()
    {
        // ComputeCurrentEquity no longer builds account snapshots. It must still equal, to the
        // last decimal digit, both the snapshots' equity sum and an independent valuation from
        // the snapshot positions at the last price: across two accounts, longs, shorts, flips,
        // closes, margin interest and a face-value bond quoted in percent of par. Reads alternate
        // between equity-first and snapshots-first so neither cache can mask the other.
        var portfolio = new SimulatedPortfolio(
            [
                FinancialAccount.CreateDefaultBrokerage(1_000_000m, 0.05, 0.02),
                FinancialAccount.CreateDefaultBrokerage(250_000m, 0.05, 0.02, accountId: "second", displayName: "Second")
            ],
            BacktestDefaults.DefaultBrokerageAccountId,
            new FixedCommissionModel(1.25m),
            lotConventions: new Dictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)>
            {
                ["BOND"] = (SecurityLotUnitKind.FaceValue, 1m)
            });
        var symbols = new[] { "AAA", "BBB", "CCC", "BOND" };
        var prices = symbols.ToDictionary(symbol => symbol, _ => 100m);
        var random = new Random(20261208);
        var start = new DateTimeOffset(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);

        for (var step = 0; step < 2_000; step++)
        {
            var symbol = symbols[random.Next(symbols.Length)];
            switch (random.Next(8))
            {
                case 0 or 1:
                    var lot = symbol == "BOND" ? 1_000 : 1;
                    var quantity = random.Next(-15, 16) * lot;
                    if (quantity == 0)
                        quantity = lot;
                    portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), symbol, quantity, prices[symbol], 0m,
                        start.AddMinutes(step), random.Next(3) == 0 ? "second" : null));
                    break;
                case 2:
                    portfolio.AccrueDailyInterest(DateOnly.FromDateTime(start.UtcDateTime).AddDays(step));
                    break;
                default:
                    prices[symbol] = Math.Max(1m, prices[symbol] + random.Next(-250, 251) / 100m);
                    portfolio.UpdateLastPrice(symbol, prices[symbol]);
                    break;
            }

            decimal equity;
            IReadOnlyDictionary<string, FinancialAccountSnapshot> accounts;
            if (random.Next(2) == 0)
            {
                equity = portfolio.ComputeCurrentEquity();
                accounts = portfolio.GetAccountSnapshots();
            }
            else
            {
                accounts = portfolio.GetAccountSnapshots();
                equity = portfolio.ComputeCurrentEquity();
            }

            equity.Should().Be(accounts.Values.Sum(account => account.Equity), "step {0}", step);
            equity.Should().Be(IndependentEquity(accounts.Values, portfolio.LastPrices), "step {0}", step);
        }
    }

    [Fact]
    public void CurrentEquity_AfterAPriceTick_DoesNotCopyPositionsOrLotHistory()
    {
        // Structural guard for the per-bar cost: reading equity after a tick used to rebuild every
        // account snapshot, copying every open lot and the whole closed-lot history. With 600
        // closed lots on the book the read must now allocate nothing that grows with the book.
        var portfolio = CreatePortfolio(10_000_000m);
        for (var i = 0; i < 600; i++)
        {
            portfolio.ProcessFill(Fill("SPY", 10, 400m));
            portfolio.ProcessFill(Fill("SPY", -10, 401m));
        }

        portfolio.ProcessFill(Fill("QQQ", 25, 300m));
        portfolio.GetClosedLots().Should().HaveCount(600);
        portfolio.UpdateLastPrice("QQQ", 301m);
        portfolio.ComputeCurrentEquity();

        portfolio.UpdateLastPrice("QQQ", 302m);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var equity = portfolio.ComputeCurrentEquity();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.Should().BeLessThan(1_024);
        equity.Should().Be(portfolio.GetAccountSnapshots().Values.Sum(account => account.Equity));
    }

    // ── Closed-lot history shared by snapshots ───────────────────────────────

    [Fact]
    public void DayEndSnapshots_KeepTheirOwnClosedLots_WhileSharingHistoryStorage()
    {
        // Each day-end snapshot is retained evidence of the closed lots at that day end. Later
        // closures must not appear in an earlier snapshot, a day without closures shares the
        // previous snapshot's view instead of copying it, and every view matches the history.
        var portfolio = CreatePortfolio(10_000_000m);
        var day = new DateOnly(2026, 1, 2);
        var snapshots = new List<PortfolioSnapshot>();
        var expectedCounts = new List<int>();
        for (var i = 0; i < 40; i++)
        {
            if (i % 4 != 3)
            {
                portfolio.ProcessFill(Fill("SPY", 10, 400m + i));
                portfolio.ProcessFill(Fill("SPY", -10, 401m + i));
            }

            portfolio.UpdateLastPrice("SPY", 401m + i);
            snapshots.Add(portfolio.TakeSnapshot(new DateTimeOffset(day.AddDays(i).ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero), day.AddDays(i)));
            expectedCounts.Add(portfolio.GetClosedLots().Count);
        }

        var history = portfolio.GetClosedLots();
        for (var i = 0; i < snapshots.Count; i++)
        {
            var closed = snapshots[i].Accounts[BacktestDefaults.DefaultBrokerageAccountId].ClosedLots!;
            closed.Should().HaveCount(expectedCounts[i]);
            closed.Should().Equal(history.Take(expectedCounts[i]));
            closed.Select((lot, index) => closed[index]).Should().Equal(closed);
            if (i > 0 && expectedCounts[i] == expectedCounts[i - 1])
                closed.Should().BeSameAs(snapshots[i - 1].Accounts[BacktestDefaults.DefaultBrokerageAccountId].ClosedLots);
        }
    }

    private static decimal IndependentEquity(IEnumerable<FinancialAccountSnapshot> accounts, IReadOnlyDictionary<string, decimal> lastPrices)
    {
        var total = 0m;
        foreach (var account in accounts)
        {
            decimal Value(Position position)
                => position.Quantity * lastPrices.GetValueOrDefault(position.Symbol, position.AverageCostBasis)
                    / (position.Symbol == "BOND" ? 100m : 1m);

            var longMv = account.Positions.Values.Where(position => position.Quantity > 0).Sum(Value);
            var shortMv = account.Positions.Values.Where(position => position.Quantity < 0).Sum(Value);
            total += account.Cash + longMv + shortMv + account.DividendReceivable;
        }

        return total;
    }

    private static void AssertPositionsMatchRebuild(SimulatedPortfolio portfolio)
    {
        var cached = portfolio.GetCurrentPositions();
        var rebuilt = portfolio.RebuildAggregatePositionsForVerification();

        cached.Keys.Should().Equal(rebuilt.Keys);
        foreach (var (symbol, expected) in rebuilt)
        {
            var actual = cached[symbol];
            actual.Symbol.Should().Be(expected.Symbol);
            actual.Quantity.Should().Be(expected.Quantity);
            actual.AverageCostBasis.Should().Be(expected.AverageCostBasis);
            actual.UnrealizedPnl.Should().Be(expected.UnrealizedPnl);
            actual.RealizedPnl.Should().Be(expected.RealizedPnl);
            (actual.OpenLots ?? []).Should().Equal(expected.OpenLots ?? []);
        }
    }
}
