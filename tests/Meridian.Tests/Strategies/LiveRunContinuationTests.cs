using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;
using Tokens = Meridian.Contracts.Workstation.StrategyRunMonitoringTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// What a restarted run is valued from. The run begins with 100,000 and trades, in this order:
/// buys 100 AAPL at 50.10 for 1.25; buys 100 AAPL at 51 with no commission stated; sells 50 AAPL at
/// 55 for 0.75; buys 2 contracts (x100) at 2.50 for a stated 0; sells 10 MSFT short at 20 for a
/// stated 0. By hand: cash 100,000 - 5,011.25 - 5,100 + 2,749.25 - 500 + 200 = 92,338. Valued at
/// AAPL 60, the contract 3 and MSFT 22 it holds 9,000 + 600 - 220, so its equity is 101,718.
/// </summary>
public sealed class LiveRunContinuationTests : IDisposable
{
    private const string RunId = "restarted-run";
    private const string Account = "run-account";
    private const decimal Capital = 100_000m;
    private const decimal Cash = 92_338m;
    private const decimal Equity = 101_718m;
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-run-continuation", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task OrderlyRestart_RebuildsWhatTheRunHeld_AndItsResultCoversTheWholeRun()
    {
        await TradeAsync();

        var (continuation, gap) = await ReadAsync([Observe()]);

        gap.Should().BeNull();
        var book = continuation!.Book.Value(static _ => null);
        (book.Cash, book.Equity).Should().Be((Cash, Equity));
        book.Positions.ToDictionary(pair => pair.Key, pair => pair.Value.Quantity)
            .Should().Equal(new Dictionary<string, long> { ["AAPL"] = 150, ["AAPL-C"] = 2, ["MSFT"] = -10 });
        // A price from the feed replaces the retained one: 150 x 61 rather than 150 x 60.
        continuation.Book.Value(static symbol => symbol == "AAPL" ? 61m : null).Equity.Should().Be(Equity + 150m);

        var activatedAt = Start.AddDays(3);
        var tracker = LiveRunMetricsTracker.Continue(continuation, activatedAt);
        tracker.ReadProgress().Should().Be(new LiveRunProgress(Equity, activatedAt, 0m, 0m, 0, 0m, 0m, 0m, 0),
            "an observation counts from its own activation");

        var result = tracker.Build("BrokerPaper", new HashSet<string>(), Equity, new Meridian.Ledger.Ledger(), Start.AddDays(4));
        (result.Metrics.InitialCapital, result.Metrics.NetPnl, result.Metrics.TotalCommissions).Should().Be((Capital, 1_718m, 2m));
        result.Metrics.TotalReturn.Should().Be(0.01718m);
        result.Request.From.Should().Be(new DateOnly(2026, 3, 2));
        result.Fills.Select(fill => (fill.Symbol, fill.FilledQuantity, fill.FillPrice, fill.Commission, fill.ObservedCosts!.CommissionReported))
            .Should().Equal(
                ("AAPL", 100, 50.10m, 1.25m, true), ("AAPL", 100, 51m, 0m, false), ("AAPL", -50, 55m, 0.75m, true),
                ("AAPL-C", 2, 2.50m, 0m, true), ("MSFT", -10, 20m, 0m, true));
        result.CashFlows.Sum(flow => flow.Amount).Should().Be(Cash - Capital);
    }

    public static TheoryData<string, StrategyRunObservationDto, int, string?> Unproven => new()
    {
        { "did not end in order", Observe() with { Kind = Tokens.ObservationDayClose }, 0, "a1" },
        { "did not end in order", Observe() with { Kind = Tokens.ObservationFailed }, 0, "a1" },
        { "order still open", Observe() with { OrdersWorking = 1 }, 0, "a1" },
        { "order still open", Observe() with { OrdersAwaitingApproval = 1 }, 0, "a1" },
        { "fills are not all known", Observe() with { OrdersNotAccounted = 1 }, 0, "a1" },
        { "whole financial account", Observe() with { DescribesWholeAccount = true }, 0, "a1" },
        { "already been active", Observe() with { ResumesRun = true }, 0, "a1" },
        { "latest activation has no observation", Observe(), 0, "a2" },
        { "latest activation has no observation", Observe(), 0, null },
        { "cannot be read", Observe(), 1, "a1" },
        { "number of fills differ", Observe() with { Cash = Cash + 0.01m }, 0, "a1" },
        { "number of fills differ", Observe() with { FillCount = 4 }, 0, "a1" },
        { "number of fills differ", Observe() with { StartingCapital = Capital + 1m }, 0, "a1" },
        { "gives an equity of", Observe() with { Equity = Equity - 0.01m }, 0, "a1" },
        { "no price for", Observe() with { HoldingMarks = null }, 0, "a1" },
        { "no price for MSFT", Observe() with { HoldingMarks = new Dictionary<string, decimal> { ["AAPL"] = 60m, ["AAPL-C"] = 3m } }, 0, "a1" }
    };

    [Theory]
    [MemberData(nameof(Unproven))]
    public async Task RestartWhoseHoldingsAreNotProven_ContinuesNothing_AndSaysWhy(
        string reason, StrategyRunObservationDto last, int unreadable, string? lastActivationId)
    {
        await TradeAsync();

        var (continuation, gap) = await ReadAsync([last], unreadable, lastActivationId);

        continuation.Should().BeNull();
        gap.Should().Contain(reason);
    }

    [Fact]
    public async Task FillsThatCannotStandForTheRun_ContinueNothing()
    {
        (await ReadAsync([Observe()])).Gap.Should().Contain("no journal", "nothing was journaled");
        (await ReadAsync([])).Continuation.Should().BeNull();

        await TradeAsync();
        (await ReadAsync([Observe()], stoppedInOrder: false)).Gap.Should().Contain("without recording");
        (await ReadAsync([])).Gap.Should().Contain("no observation");
        // The broker reported this one after its order was retired, so no observation counted it.
        await using (var journal = await OpenAsync())
        {
            journal.PostFill(Guid.NewGuid(), orderId: null, Report("AAPL", ExecutionSdk.OrderSide.Buy, 1m, 50m, 0m), 1m, untracked: true);
            await journal.FlushAsync();
        }

        (await ReadAsync([Observe()])).Gap.Should().Contain("no longer tracking");
    }

    [Fact]
    public async Task JournalThatBeganAtARecovery_ContinuesNothing()
    {
        await using (var journal = await OpenAsync(recovered: true))
        {
            journal.PostOpeningCapital(Capital, Start);
            await journal.FlushAsync();
        }

        (await ReadAsync([Observe()])).Gap.Should().Contain("starts after it had already been active");
    }

    /// <summary>
    /// The run began with 100 and stood at 90 when its host stopped during 3 March. It closed that
    /// day at 95 and stood at 101 two days later, so its largest fall between day closes is 5.
    /// </summary>
    [Fact]
    public void DayResumedAfterARestart_IsClosedOnce_AndTheFallSpansTheRestart()
    {
        var closes = new[] { (new DateOnly(2026, 3, 2), 100m), (new DateOnly(2026, 3, 3), 90m) };
        // One share bought on each day: only the second belongs to the day that goes on.
        LiveRunRetainedFill Bought(int day, decimal price) => new(
            new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "AAPL", 1, price, 0m, Start.AddDays(day)), 1m);
        LiveRunMetricsTracker Continued() => LiveRunMetricsTracker.Continue(new LiveRunContinuation(
            new LiveRunHistory(100m, Start, [Bought(0, 11m), Bought(1, 12m)]), new LiveRunBook(100m, Account, null), closes, 90m, 7), Start.AddDays(1));

        var resumed = Continued();
        resumed.ReadProgress().MaxDrawdown.Should().Be(10m, "the day is not closed yet, and 90 is the last known equity");
        Close(resumed, 3, 95m);
        Close(resumed, 5, 101m);
        var result = Build(resumed, 101m);
        (result.Metrics.MaxDrawdown, result.Metrics.MaxDrawdownPercent, result.Metrics.MaxDrawdownRecoveryDays).Should().Be((5m, 0.05m, 2));
        result.Snapshots.Should().HaveCount(2);
        result.Snapshots.Select(snapshot => snapshot.DayCashFlows.Sum(flow => flow.Amount)).Should().Equal(-12m, 0m);
        result.TotalEventsProcessed.Should().Be(7);

        // Restarted on a later day, or ended without seeing another one, 90 closed 3 March.
        var later = Continued();
        Close(later, 4, 95m);
        var ended = Build(later, 95m);
        ended.Metrics.MaxDrawdown.Should().Be(10m);
        ended.Snapshots.Should().ContainSingle().Which.DayCashFlows.Should().BeEmpty();
        Build(Continued(), 90m).Metrics.MaxDrawdown.Should().Be(10m);

        static void Close(LiveRunMetricsTracker tracker, int day, decimal equity) => tracker.RecordDayEnd(
            new DateOnly(2026, 3, day), equity, equity, new Dictionary<string, Position>(), new Dictionary<string, FinancialAccountSnapshot>());
        static BacktestResult Build(LiveRunMetricsTracker tracker, decimal equity) =>
            tracker.Build("BrokerPaper", new HashSet<string>(), equity, new Meridian.Ledger.Ledger(), Start.AddDays(4));
    }

    private static StrategyRunObservationDto Observe() => new(
        "a1-2", RunId, "a1", Start, ResumesRun: false, Tokens.ObservationEnded, Sequence: 2, new DateOnly(2026, 3, 2), Start.AddHours(6),
        StartingCapital: Capital, Cash: Cash, Equity: Equity, DescribesWholeAccount: false, MaxDrawdown: 0m, MaxDrawdownFraction: 0m,
        OpenPositions: 3, FillCount: 5, TradedNotional: 0m, FillPrincipal: 0m, Commissions: 2m, FillsWithReportedCommission: 4,
        EventsProcessed: 7, LastMarketEventAt: Start.AddHours(5), OrdersPlaced: 5, OrdersRefused: 0, OrdersAwaitingApproval: 0, OrdersWorking: 0,
        HoldingMarks: new Dictionary<string, decimal> { ["AAPL"] = 60m, ["AAPL-C"] = 3m, ["MSFT"] = 22m });

    private async Task TradeAsync()
    {
        await using var journal = await OpenAsync();
        journal.PostOpeningCapital(Capital, Start);
        Post("AAPL", ExecutionSdk.OrderSide.Buy, 100m, 50.10m, 1.25m);
        Post("AAPL", ExecutionSdk.OrderSide.Buy, 100m, 51m, null);
        Post("AAPL", ExecutionSdk.OrderSide.Sell, 50m, 55m, 0.75m);
        Post("AAPL-C", ExecutionSdk.OrderSide.Buy, 2m, 2.50m, 0m, 100m);
        Post("MSFT", ExecutionSdk.OrderSide.Sell, 10m, 20m, 0m);
        await journal.FlushAsync();

        void Post(string symbol, ExecutionSdk.OrderSide side, decimal quantity, decimal price, decimal? commission, decimal multiplier = 1m) =>
            journal.PostFill(Guid.NewGuid(), Guid.NewGuid(), Report(symbol, side, quantity, price, commission, multiplier), multiplier);
    }

    private static ExecutionSdk.ExecutionReport Report(
        string symbol, ExecutionSdk.OrderSide side, decimal quantity, decimal price, decimal? commission, decimal multiplier = 1m) => new()
        {
            OrderId = $"order-{symbol}",
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            Symbol = symbol,
            Side = side,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            OrderQuantity = quantity,
            FilledQuantity = quantity,
            FillPrice = price,
            Commission = commission,
            LotMultiplier = multiplier,
            Timestamp = Start.AddMinutes(1)
        };

    private Task<LiveRunJournal> OpenAsync(bool recovered = false) => LiveRunJournal.OpenAsync(
        new FileLedgerJournalLogFactory(Path.Combine(_root, "journals")), RunId, "synthetic", Account, recovered);

    private async Task<(LiveRunContinuation? Continuation, string? Gap)> ReadAsync(
        IReadOnlyList<StrategyRunObservationDto> observations, int unreadable = 0, string? lastActivationId = "a1", bool stoppedInOrder = true)
    {
        await using var journal = await OpenAsync();
        return LiveRunContinuation.Read(journal, new StrategyRunObservationLoad(observations, unreadable), lastActivationId, stoppedInOrder, Account, "Paper");
    }
}
