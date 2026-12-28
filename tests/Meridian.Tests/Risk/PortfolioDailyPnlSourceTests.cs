using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Covers the trading-day P&amp;L source behind the daily loss limit: the per-day anchor, its
/// survival across a restart, the day rollover that resets it, the book identity that keeps a
/// fresh book from being measured against another book's anchor, the live re-marking and trading
/// costs a real paper book needs, and the readings it refuses to measure.
/// </summary>
public sealed class PortfolioDailyPnlSourceTests : IDisposable
{
    // 15:00 UTC is 10:00 in New York on the 24th, whichever offset applies.
    private static readonly DateTimeOffset MorningOfThe24th = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"daily-pnl-{Guid.NewGuid():N}");

    private string AnchorPath => Path.Combine(_directory, "risk-rules.daily-pnl-anchor.json");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory must not fail the run.
        }
    }

    private PortfolioDailyPnlSource Source(
        Func<IPortfolioState?> portfolio,
        TimeProvider clock,
        IPortfolioExposureProvider? exposure = null) =>
        new(
            portfolio,
            exposure ?? new MarkProvider(),
            AnchorPath,
            NullLogger<PortfolioDailyPnlSource>.Instance,
            clock);

    /// <summary>A portfolio of no recognised type, measured through its reported value.</summary>
    private static IPortfolioState Book(Func<decimal> equity, params IPosition[] positions)
    {
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.RealisedPnl.Returns(0m);
        portfolio.UnrealisedPnl.Returns(0m);
        portfolio.PortfolioValue.Returns(_ => equity());
        portfolio.Positions.Returns(positions.ToDictionary(static p => p.Symbol, static p => p, StringComparer.OrdinalIgnoreCase));
        return portfolio;
    }

    private static ExecutionReport Fill(string symbol, OrderSide side, decimal quantity, decimal price, decimal commission = 0m) => new()
    {
        OrderId = Guid.NewGuid().ToString("N"),
        ReportType = ExecutionReportType.Fill,
        Symbol = symbol,
        Side = side,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = quantity,
        FilledQuantity = quantity,
        FillPrice = price,
        Commission = commission,
        Timestamp = MorningOfThe24th
    };

    [Fact]
    public void FirstMeasurementOfTheDay_AnchorsAtZeroAndLaterLossesAreMeasuredFromIt()
    {
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var equity = 103_000m;
        var source = Source(() => Book(() => equity), clock);

        var first = source.Measure();
        equity = 101_800m;
        var second = source.Measure();

        first.TradingDate.Should().Be(new DateOnly(2026, 12, 24));
        first.DailyPnl.Should().Be(0m, "yesterday's gain is not today's P&L");
        second.DailyPnl.Should().Be(-1_200m);
        second.AnchoredAt.Should().Be(MorningOfThe24th);
        File.Exists(AnchorPath).Should().BeTrue("the anchor must outlive the process");
    }

    [Fact]
    public void PositionBook_IsReMarkedAtTheLiveMark()
    {
        // The book still values AAPL at its 100 cost (unrealized 0); the live mark is what counts.
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var marks = new MarkProvider(("AAPL", 100m));
        var source = Source(() => Book(() => 100_000m, new HeldPosition("AAPL", 1_000)), clock, marks);
        source.Measure().DailyPnl.Should().Be(0m);

        marks.Set("AAPL", 97m);

        source.Measure().DailyPnl.Should().Be(-3_000m, "an open loss counts at the live mark, not at the stale book price");
    }

    [Fact]
    public void PaperBook_OpenLossAfterAFill_CountsAtTheLiveMark()
    {
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var paper = new PaperTradingPortfolio(100_000m);
        var marks = new MarkProvider(("AAPL", 100m));
        var source = Source(() => paper, clock, marks);
        paper.ApplyFill(Fill("AAPL", OrderSide.Buy, 1_000m, 100m));
        source.Measure().DailyPnl.Should().Be(0m);

        marks.Set("AAPL", 97m);
        var measured = source.Measure();

        paper.UnrealisedPnl.Should().Be(0m, "nothing re-prices the host book between its own fills");
        measured.DailyPnl.Should().Be(-3_000m, "the limit must see the open loss the live feed reports");
    }

    [Fact]
    public void PaperBook_ShortPositionLoss_CountsAtTheLiveMark()
    {
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var paper = new PaperTradingPortfolio(100_000m);
        var marks = new MarkProvider(("TSLA", 50m));
        var source = Source(() => paper, clock, marks);
        paper.ApplyFill(Fill("TSLA", OrderSide.Sell, 100m, 50m));
        source.Measure().DailyPnl.Should().Be(0m);

        marks.Set("TSLA", 55m);

        source.Measure().DailyPnl.Should().Be(-500m);
    }

    [Fact]
    public void PaperBook_TradingCostsCountAgainstTheDay()
    {
        // Break-even round trips: realized and unrealized P&L stay at zero, the commissions do not.
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var paper = new PaperTradingPortfolio(100_000m);
        var marks = new MarkProvider(("AAPL", 100m));
        var source = Source(() => paper, clock, marks);
        source.Measure().DailyPnl.Should().Be(0m);

        for (var trip = 0; trip < 40; trip++)
        {
            paper.ApplyFill(Fill("AAPL", OrderSide.Buy, 10m, 100m, commission: 5m));
            paper.ApplyFill(Fill("AAPL", OrderSide.Sell, 10m, 100m, commission: 5m));
        }

        (paper.RealisedPnl + paper.UnrealisedPnl).Should().Be(0m, "the costs never enter realized P&L");
        source.Measure().DailyPnl.Should().Be(-400m, "commission paid is money the account lost today");
    }

    [Fact]
    public void PaperBook_HeldPositionWithoutALiveMark_IsUnmeasurable()
    {
        var paper = new PaperTradingPortfolio(100_000m);
        paper.ApplyFill(Fill("MSFT", OrderSide.Buy, 10m, 400m));
        var source = Source(() => paper, new FakeTimeProvider(MorningOfThe24th), new MarkProvider(("AAPL", 190m)));

        var measurement = source.Measure();

        measurement.DailyPnl.Should().BeNull();
        measurement.UnmeasurableReason.Should().Contain("MSFT");
    }

    [Fact]
    public void PaperBook_OffsettingAccountsStillNeedAMark()
    {
        // Long in one account and short in the other nets to zero, yet each leg moves with the market.
        var paper = new PaperTradingPortfolio([
            new AccountDefinition("a", "A", AccountKind.Brokerage, 50_000m),
            new AccountDefinition("b", "B", AccountKind.Brokerage, 50_000m)]);
        paper.ApplyFill("a", Fill("AAPL", OrderSide.Buy, 10m, 100m));
        paper.ApplyFill("b", Fill("AAPL", OrderSide.Sell, 10m, 100m));
        var source = Source(() => paper, new FakeTimeProvider(MorningOfThe24th), new MarkProvider());

        source.Measure().DailyPnl.Should().BeNull("a held leg without a mark cannot be valued");
    }

    [Fact]
    public void PaperBook_FreshBookAfterARestart_IsReAnchoredNotMeasuredAgainstTheOldBook()
    {
        // The first book ended yesterday up 8,000; today's anchor is its 108,000 equity.
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var marks = new MarkProvider(("AAPL", 100m));
        var before = new PaperTradingPortfolio(100_000m);
        before.ApplyFill(Fill("AAPL", OrderSide.Buy, 1_000m, 100m));
        marks.Set("AAPL", 108m);
        Source(() => before, clock, marks).Measure().DailyPnl.Should().Be(0m);

        // The in-memory host restarts at 11:00 with a fresh, flat book.
        clock.Advance(TimeSpan.FromHours(1));
        var after = new PaperTradingPortfolio(100_000m);
        var restarted = Source(() => after, clock, marks);
        var measured = restarted.Measure();

        measured.DailyPnl.Should().Be(0m, "a fresh book has lost nothing; the old book's 8,000 is not today's loss");
        measured.AnchoredAt.Should().Be(MorningOfThe24th.AddHours(1));
        after.ApplyFill(Fill("AAPL", OrderSide.Buy, 100m, 108m));
        marks.Set("AAPL", 100m);
        restarted.Measure().DailyPnl.Should().Be(-800m, "the new book is measured from where it was anchored");
    }

    [Fact]
    public void PaperBook_SameBookAcrossASourceRestart_KeepsTheDaysLoss()
    {
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var marks = new MarkProvider(("AAPL", 100m));
        var paper = new PaperTradingPortfolio(100_000m);
        paper.ApplyFill(Fill("AAPL", OrderSide.Buy, 1_000m, 100m));
        Source(() => paper, clock, marks).Measure();
        marks.Set("AAPL", 98m);
        clock.Advance(TimeSpan.FromHours(1));

        var measured = Source(() => paper, clock, marks).Measure();

        measured.DailyPnl.Should().Be(-2_000m);
        measured.AnchoredAt.Should().Be(MorningOfThe24th);
    }

    [Fact]
    public void PaperBook_EconomicHistoryIdentity_FollowsTheCanonicalAccountAndNotTheInstance()
    {
        var first = new PaperTradingPortfolio(100_000m);
        var second = new PaperTradingPortfolio(100_000m);
        var canonicalBefore = new PaperTradingPortfolio([new AccountDefinition("acct-1", "Canonical", AccountKind.Brokerage, 0m)]);
        var canonicalAfter = new PaperTradingPortfolio([new AccountDefinition("acct-1", "Canonical", AccountKind.Brokerage, 0m)]);
        canonicalBefore.RequireCanonicalRecovery(null);
        canonicalAfter.RequireCanonicalRecovery(null);

        first.EconomicHistoryIdentity.Should().NotBe(second.EconomicHistoryIdentity, "an in-memory book is a new history");
        canonicalBefore.EconomicHistoryIdentity.Should().Be(
            canonicalAfter.EconomicHistoryIdentity, "a book restored from the posted ledger continues its account");
    }

    [Fact]
    public void PaperBook_CanonicalBookBeforeRecovery_IsUnmeasurableAndTakesNoAnchor()
    {
        var paper = new PaperTradingPortfolio([new AccountDefinition("acct-1", "Canonical", AccountKind.Brokerage, 0m)]);
        paper.RequireCanonicalRecovery(null);
        var source = Source(() => paper, new FakeTimeProvider(MorningOfThe24th));

        var measurement = source.Measure();

        measurement.DailyPnl.Should().BeNull("an empty book awaiting recovery would anchor the day at nothing");
        measurement.UnmeasurableReason.Should().Contain("recovery");
        File.Exists(AnchorPath).Should().BeFalse();
    }

    [Fact]
    public void BookWithoutPositiveEquity_IsUnmeasurable()
    {
        Source(() => Book(() => 0m), new FakeTimeProvider(MorningOfThe24th)).Measure().DailyPnl.Should().BeNull();
    }

    [Fact]
    public void AnchorFromAnEarlierBasis_IsReTaken()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(
            AnchorPath,
            """{"TradingDate":"2026-12-24","Basis":"cumulative-pnl","Value":8000,"AnchoredAt":"2026-12-24T14:00:00+00:00"}""");
        var source = Source(() => Book(() => 100_000m), new FakeTimeProvider(MorningOfThe24th));

        var measured = source.Measure();

        measured.DailyPnl.Should().Be(0m, "a reading on another basis is not comparable");
        measured.AnchoredAt.Should().Be(MorningOfThe24th);
    }

    [Fact]
    public void RestartDuringTheDay_KeepsMeasuringFromTheSameAnchor()
    {
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var equity = 100_000m;
        var book = Book(() => equity);
        Source(() => book, clock).Measure();
        equity = 98_000m;
        clock.Advance(TimeSpan.FromHours(2));

        var afterRestart = Source(() => book, clock).Measure();

        afterRestart.DailyPnl.Should().Be(-2_000m, "a restart must not forget a loss already taken today");
        afterRestart.AnchoredAt.Should().Be(MorningOfThe24th);
    }

    [Fact]
    public void DayRollover_ReanchorsAndResetsTheLoss()
    {
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var equity = 100_000m;
        var book = Book(() => equity);
        var source = Source(() => book, clock);
        source.Measure();
        equity = 95_000m;
        source.Measure().DailyPnl.Should().Be(-5_000m);

        clock.Advance(TimeSpan.FromDays(1));
        var nextDay = source.Measure();

        nextDay.TradingDate.Should().Be(new DateOnly(2026, 12, 25));
        nextDay.DailyPnl.Should().Be(0m, "the limit is per trading day");
        Source(() => book, clock).Measure().AnchoredAt.Should().Be(
            MorningOfThe24th.AddDays(1), "the new day's anchor is the one persisted");
    }

    [Fact]
    public void TradingDay_IsTheEasternCalendarDate()
    {
        // 03:00 UTC on the 25th is still the evening of the 24th in New York.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero));
        var source = Source(() => Book(() => 100_000m), clock);

        source.Measure().TradingDate.Should().Be(new DateOnly(2026, 12, 24));
    }

    [Fact]
    public void NoPortfolioState_IsUnmeasurable()
    {
        var source = Source(() => null, new FakeTimeProvider(MorningOfThe24th));

        var measurement = source.Measure();

        measurement.DailyPnl.Should().BeNull();
        measurement.UnmeasurableReason.Should().Contain("portfolio state");
        File.Exists(AnchorPath).Should().BeFalse("an unmeasurable reading must never become the day's anchor");
    }

    [Fact]
    public void HeldPositionWithoutALiveMark_IsUnmeasurable()
    {
        var source = Source(
            () => Book(() => 100_000m, new HeldPosition("MSFT", 10)),
            new FakeTimeProvider(MorningOfThe24th),
            new MarkProvider(("AAPL", 190m)));

        var measurement = source.Measure();

        measurement.DailyPnl.Should().BeNull("unrealized P&L on an unmarked position is a stale guess");
        measurement.UnmeasurableReason.Should().Contain("MSFT");
    }

    [Fact]
    public void HeldPositionsWithLiveMarks_AreMeasured()
    {
        var source = Source(
            () => Book(() => 100_000m, new HeldPosition("AAPL", 10), new HeldPosition("MSFT", 0)),
            new FakeTimeProvider(MorningOfThe24th),
            new MarkProvider(("AAPL", 190m)));

        source.Measure().DailyPnl.Should().Be(0m, "a flat line needs no mark");
    }

    [Fact]
    public void UnreadableAnchor_FailsClosedForThatDayOnly_ThenTheNextDayReanchors()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(AnchorPath, "{ not json");
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var source = Source(() => Book(() => 100_000m), clock);

        var today = source.Measure();
        today.DailyPnl.Should().BeNull("whether the unreadable anchor was today's is unknowable");
        today.UnmeasurableReason.Should().Contain("anchor");
        File.ReadAllText(AnchorPath).Should().Be("{ not json", "the evidence is not overwritten on the day it is unreadable");

        clock.Advance(TimeSpan.FromDays(1));
        source.Measure().DailyPnl.Should().Be(0m, "one bad write must not become a permanent outage");
    }

    [Fact]
    public void AnchorMissingRequiredFields_IsTreatedAsUnreadable()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(AnchorPath, "{}");
        var source = Source(() => Book(() => 100_000m), new FakeTimeProvider(MorningOfThe24th));

        source.Measure().DailyPnl.Should().BeNull();
    }

    [Theory]
    [InlineData(100400)] // A 500 deposit can hide a 100 loss.
    [InlineData(99500)]  // A 500 withdrawal need not be a loss.
    [InlineData(100000)] // Unchanged equity cannot establish zero trading P&L either.
    public async Task BrokerEquityWithoutCashFlows_DoesNotAuthorizeOpeningOrders(int endingEquity)
    {
        var broker = Substitute.For<INonCumulativePnlPortfolioState>();
        broker.PortfolioValue.Returns(100_000m);
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var marks = new MarkProvider(PortfolioExposureSnapshot.Empty with { IsComplete = true });
        var source = Source(() => broker, clock, marks);

        source.Measure().DailyPnl.Should().BeNull();
        broker.PortfolioValue.Returns((decimal)endingEquity);
        var measured = source.Measure();
        measured.DailyPnl.Should().BeNull();
        measured.UnmeasurableReason.Should().Contain("external cash-flow");

        var confirmedReduction = false;
        var rule = new DailyLossLimitRule(source, new DailyLossLimitOptions { MaxDailyLoss = 100m },
            _ => confirmedReduction, NullLogger<DailyLossLimitRule>.Instance);
        var order = new OrderRequest { Symbol = "AAPL", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1m };
        var opening = await rule.EvaluateAsync(order);
        opening.IsApproved.Should().BeFalse();
        opening.Code.Should().Be(DailyLossLimitRule.UnmeasurableCode);

        confirmedReduction = true;
        var reduction = await rule.EvaluateAsync(order);
        reduction.IsApproved.Should().BeTrue();
        reduction.Code.Should().Be(DailyLossLimitRule.ReductionAdmittedCode);
        File.Exists(AnchorPath).Should().BeFalse();
    }

    [Fact]
    public void BrokerProjection_DoesNotReplaceAnExistingBooksAnchor()
    {
        var clock = new FakeTimeProvider(MorningOfThe24th);
        var equity = 100_000m;
        var book = Book(() => equity);
        Source(() => book, clock).Measure().DailyPnl.Should().Be(0m);
        var anchor = File.ReadAllText(AnchorPath);
        var broker = Substitute.For<INonCumulativePnlPortfolioState>();
        broker.PortfolioValue.Returns(250_000m);

        Source(() => broker, clock).Measure().DailyPnl.Should().BeNull();
        File.ReadAllText(AnchorPath).Should().Be(anchor);
        equity -= 300m;
        Source(() => book, clock).Measure().DailyPnl.Should().Be(-300m);
    }

    [Fact]
    public void NonCumulativePortfolio_WithIncompleteBrokerEvidence_IsUnmeasurable()
    {
        var broker = Substitute.For<INonCumulativePnlPortfolioState>();
        broker.PortfolioValue.Returns(100_000m);
        broker.Positions.Returns(new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase));
        var incomplete = PortfolioExposureSnapshot.Empty with
        {
            IsComplete = false,
            BlockingReasons = ["Broker positions are stale."]
        };
        var source = Source(() => broker, new FakeTimeProvider(MorningOfThe24th), new MarkProvider(incomplete));

        var measurement = source.Measure();

        measurement.DailyPnl.Should().BeNull();
        measurement.UnmeasurableReason.Should().Contain("stale");
    }

    [Fact]
    public void NonCumulativePortfolio_WithoutEquity_IsUnmeasurable()
    {
        var broker = Substitute.For<INonCumulativePnlPortfolioState>();
        broker.PortfolioValue.Returns(0m);
        broker.Positions.Returns(new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase));

        Source(() => broker, new FakeTimeProvider(MorningOfThe24th)).Measure().DailyPnl.Should().BeNull();
    }

    [Fact]
    public void AnchorPathBeside_IsNamedAfterTheSnapshot()
    {
        var path = PortfolioDailyPnlSource.AnchorPathBeside(Path.Combine(_directory, "risk-rules.json"));

        path.Should().Be(Path.Combine(_directory, "risk-rules.daily-pnl-anchor.json"));
    }

    private sealed record HeldPosition(string Symbol, long Quantity) : IPosition
    {
        public decimal AverageCostBasis => 100m;
        public decimal UnrealizedPnl => 0m;
        public decimal RealizedPnl => 0m;
    }

    private sealed class MarkProvider : IPortfolioExposureProvider
    {
        private readonly PortfolioExposureSnapshot _snapshot;
        private readonly Dictionary<string, decimal> _marks;

        public void Set(string symbol, decimal mark) => _marks[symbol] = mark;

        public MarkProvider(params (string Symbol, decimal Mark)[] marks)
            : this(PortfolioExposureSnapshot.Empty, marks)
        {
        }

        public MarkProvider(PortfolioExposureSnapshot snapshot, params (string Symbol, decimal Mark)[] marks)
        {
            _snapshot = snapshot;
            _marks = marks.ToDictionary(static m => m.Symbol, static m => m.Mark, StringComparer.OrdinalIgnoreCase);
        }

        public PortfolioExposureSnapshot GetSnapshot() => _snapshot;

        public decimal? TryGetReferencePrice(string symbol) => _marks.TryGetValue(symbol, out var mark) ? mark : null;
    }
}
