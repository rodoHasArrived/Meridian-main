using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// The economics a paper stock split must preserve after it is applied: each lot keeps its own
/// split-adjusted cost so a later sale realizes the right gain, a short position's borrowed shares
/// and proceeds scale together, a reverse split consolidates shares without moving cash or value,
/// and a Security Master reverse split reaches open paper positions through the sweep.
/// </summary>
/// <remarks>
/// Guards the failure mode where only the aggregate position is rescaled. Lots priced at pre-split
/// costs then mis-state realized P&amp;L on the first post-split sale (FIFO falls back to the average
/// or a shortfall), and a sign mistake turns a short split into a long. Every session here is a
/// durable, journal-keeping session backed by the JSONL store, as the host runs it. Fictional
/// ticker ACME, USD, no commissions; a cash account, so short proceeds are credited to cash.
/// Week of Monday 2 November 2026; every split goes ex on Wednesday 4 November.
/// </remarks>
public sealed class PaperStockSplitLotEconomicsTests : IDisposable
{
    private const string Acme = "ACME";
    private static readonly Guid AcmeId = Guid.Parse("0b6c1d2e-3f40-4a51-9b62-7c83d94ea5f1");
    private static readonly Guid SplitActionId = Guid.Parse("c2e4a6b8-1d3f-4e5a-8b7c-9d0e1f2a3b4c");
    private static readonly DateTimeOffset Monday = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Tuesday = Monday.AddDays(1);
    private static readonly DateTimeOffset Thursday = Monday.AddDays(3);
    private static readonly DateOnly ExDate = new(2026, 11, 4);
    private const decimal LotPriceTolerance = 0.000_000_01m;
    private readonly string _tempDir;

    public PaperStockSplitLotEconomicsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "meridian_split_lots_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temporary session store.
        }
    }

    [Fact]
    public async Task ThreeForOneSplit_RescalesEachLot_SoAPostSplitFifoSaleRealizesAgainstTheOldestLot()
    {
        // 100 shares at $300 on Monday and 100 at $330 on Tuesday: $63,000 of cost.
        // After a 3-for-1 split the lots are 300 at $100 and 300 at $110. Selling 300 at $120
        // on Thursday consumes the Monday lot first: (120 - 100) x 300 = $6,000 realized.
        // Average-cost relief would give (120 - 105) x 300 = $4,500; an unscaled lot book would
        // price the sale against $300 shares.
        await using var service = Service();
        var session = await service.CreateSessionAsync(new CreatePaperSessionDto("split-lots", null, 100_000m));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 300m, Monday));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 330m, Tuesday));
        var valueBeforeSplit = service.GetActivePortfolio(session.SessionId)!.PortfolioValue;

        (await service.RecordSplitAsync(session.SessionId, Split(3m))).Should().BeTrue();

        var split = service.GetActivePortfolio(session.SessionId)!;
        split.Positions[Acme].Quantity.Should().Be(600);
        split.Positions[Acme].AverageCostBasis.Should().Be(105m, "$63,000 of cost over 600 shares");
        // Entry prices are divided by the ratio, so 1/3 leaves a 28th-decimal residue; quantities
        // and the position's total cost stay exact.
        var lots = split.GetPositionLots(Acme);
        lots.Select(static lot => lot.OpenQuantity).Should().Equal(300m, 300m);
        lots[0].EntryPrice.Should().BeApproximately(100m, LotPriceTolerance, "the Monday lot: $300 / 3");
        lots[1].EntryPrice.Should().BeApproximately(110m, LotPriceTolerance, "the Tuesday lot: $330 / 3");
        split.Cash.Should().Be(37_000m, "a split moves no cash");
        split.PortfolioValue.Should().Be(valueBeforeSplit, "a split changes the share count, not what the holding is worth");

        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Sell, 300m, 120m, Thursday));

        AssertAfterSale(service.GetActivePortfolio(session.SessionId)!);

        await using var restarted = Service();
        await restarted.InitialiseAsync();
        AssertAfterSale(restarted.GetActivePortfolio(session.SessionId)!);

        static void AssertAfterSale(PaperTradingPortfolio portfolio)
        {
            var position = portfolio.Positions[Acme];
            position.Quantity.Should().Be(300);
            position.RealizedPnl.Should().Be(6_000m, "the sale relieves the Monday lot at its split-adjusted $100");
            position.AverageCostBasis.Should().Be(110m, "only the Tuesday lot remains");
            var remaining = portfolio.GetPositionLots(Acme).Should().ContainSingle().Subject;
            remaining.OpenQuantity.Should().Be(300m);
            remaining.EntryPrice.Should().BeApproximately(110m, LotPriceTolerance);
            portfolio.Cash.Should().Be(73_000m, "$37,000 plus $36,000 of sale proceeds");
        }
    }

    [Fact]
    public async Task ThreeForOneSplit_OfAShortPosition_TriplesTheSharesOwed_SoCoveringRealizesTheTrueGain()
    {
        // Short 100 at $300 credits $30,000. After a 3-for-1 split the account owes 300 shares
        // carried at $100 of proceeds each. Covering all 300 at $90 costs $27,000: a $3,000 gain,
        // the same as covering 100 pre-split shares at $270.
        await using var service = Service();
        var session = await service.CreateSessionAsync(new CreatePaperSessionDto("split-short", null, 100_000m));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Sell, 100m, 300m, Monday));
        var valueBeforeSplit = service.GetActivePortfolio(session.SessionId)!.PortfolioValue;

        (await service.RecordSplitAsync(session.SessionId, Split(3m))).Should().BeTrue();

        var split = service.GetActivePortfolio(session.SessionId)!;
        split.Positions[Acme].Quantity.Should().Be(-300, "a split of a short position leaves it short three times as many shares");
        split.Positions[Acme].AverageCostBasis.Should().Be(100m);
        split.Positions[Acme].UnrealizedPnl.Should().Be(0m, "the $300 mark is rebased to $100 per post-split share");
        split.Cash.Should().Be(130_000m, "a split moves no cash");
        split.PortfolioValue.Should().Be(valueBeforeSplit);

        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 300m, 90m, Thursday));

        var covered = service.GetActivePortfolio(session.SessionId)!;
        (covered.Positions.GetValueOrDefault(Acme)?.Quantity ?? 0).Should().Be(0, "covering every post-split share closes the short");
        covered.Cash.Should().Be(103_000m, "$130,000 less $27,000 to buy back 300 shares at $90");
        covered.PortfolioValue.Should().Be(103_000m, "$3,000 of gain on $100,000 of starting cash");
    }

    [Fact]
    public async Task OneForFourReverseSplit_ConsolidatesTheLot_AndASaleRealizesAgainstTheRaisedPerShareCost()
    {
        // 400 shares at $5 ($2,000 of cost). A 1-for-4 reverse split (ratio 0.25) leaves 100 shares
        // at $20. Selling all 100 at $22 realizes (22 - 20) x 100 = $200.
        await using var service = Service();
        var session = await service.CreateSessionAsync(new CreatePaperSessionDto("reverse-split", null, 100_000m));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 400m, 5m, Monday));
        var valueBeforeSplit = service.GetActivePortfolio(session.SessionId)!.PortfolioValue;

        (await service.RecordSplitAsync(session.SessionId, Split(0.25m))).Should().BeTrue();

        var split = service.GetActivePortfolio(session.SessionId)!;
        split.Positions[Acme].Quantity.Should().Be(100);
        split.Positions[Acme].AverageCostBasis.Should().Be(20m, "$2,000 of cost over 100 shares");
        split.GetPositionLots(Acme).Should().ContainSingle()
            .Which.Should().Match<Meridian.Contracts.Api.PositionLotEntry>(static lot => lot.OpenQuantity == 100m && lot.EntryPrice == 20m);
        split.Cash.Should().Be(98_000m, "a reverse split moves no cash");
        split.PortfolioValue.Should().Be(valueBeforeSplit);

        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Sell, 100m, 22m, Thursday));

        var sold = service.GetActivePortfolio(session.SessionId)!;
        (sold.Positions.GetValueOrDefault(Acme)?.Quantity ?? 0).Should().Be(0);
        sold.Cash.Should().Be(100_200m, "$98,000 plus $2,200 of proceeds: a $200 gain");
    }

    [Fact]
    public async Task Sweep_AppliesASecurityMasterReverseSplit_ToTheOpenPaperPosition()
    {
        // Security Master records a 1-for-4 reverse split going ex on Wednesday. The sweep on
        // Thursday applies it to the 400 shares bought on Monday, and only once.
        await using var persistence = Service();
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("reverse-sweep", null, 100_000m));
        await persistence.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 400m, 5m, Monday));
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetCorporateActionsAsync(AcmeId, Arg.Any<CancellationToken>()).Returns(
        [
            new CorporateActionDto(SplitActionId, AcmeId, CorporateActionEventTypes.ReverseStockSplit, ExDate,
                PayDate: null, DividendPerShare: null, Currency: "USD", SplitRatio: 0.25m, NewSecurityId: null,
                DistributionRatio: null, AcquirerSecurityId: null, ExchangeRatio: null,
                SubscriptionPricePerShare: null, RightsPerShare: null),
        ]);
        var sweep = new PaperStockSplitService(
            new ServiceCollection().AddSingleton(persistence).AddSingleton(securityMaster).BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new PaperStockSplitOptions { Enabled = true }),
            NullLogger<PaperStockSplitService>.Instance,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero)));

        (await sweep.RunOnceAsync()).Should().Be(1);
        (await sweep.RunOnceAsync()).Should().Be(0, "the reverse split is already recorded");

        var position = persistence.GetActivePortfolio(session.SessionId)!.Positions[Acme];
        position.Quantity.Should().Be(100, "400 shares consolidated one for four");
        position.AverageCostBasis.Should().Be(20m);
        persistence.GetActivePortfolio(session.SessionId)!.Cash.Should().Be(98_000m);
    }

    private PaperSessionPersistenceService Service() => new(
        NullLogger<PaperSessionPersistenceService>.Instance,
        new JsonlFilePaperSessionStore(_tempDir, NullLogger<JsonlFilePaperSessionStore>.Instance));

    private static PaperSessionSplitRecord Split(decimal ratio) => PaperSessionSplitRecord.Create(
        PaperTradingPortfolio.DefaultAccountId,
        Acme,
        SplitActionId,
        ratio,
        ExDate,
        new DateTimeOffset(ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

    private static ExecutionReport Equity(OrderSide side, decimal quantity, decimal price, DateTimeOffset at) => new()
    {
        OrderId = $"acme-{side}-{at:yyyyMMddHHmm}",
        ReportType = ExecutionReportType.Fill,
        Symbol = Acme,
        Side = side,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = quantity,
        FilledQuantity = quantity,
        FillPrice = price,
        Commission = 0m,
        Timestamp = at,
        AssetClass = "Equity",
        SecurityId = AcmeId,
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
