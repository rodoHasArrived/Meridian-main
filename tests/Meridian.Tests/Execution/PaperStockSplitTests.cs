using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// Stock splits are durable paper-session records: they persist before the book changes, apply
/// once, survive restart, and land at their ex-date among the fills. 100 shares of ACME bought on
/// Monday 2 November 2026 at $300, followed by a 3-for-1 split going ex on Wednesday 4 November.
/// </summary>
public sealed class PaperStockSplitTests : IDisposable
{
    private const string Acme = "ACME";
    private static readonly Guid AcmeId = Guid.Parse("6f1c8f3e-2b49-4f4f-9d1e-0c4e1f6a7b21");
    private static readonly Guid SplitActionId = Guid.Parse("a3d0b4c2-77b1-4e0e-8f55-2f3c9d10e001");
    private static readonly DateTimeOffset Monday = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly ExDate = new(2026, 11, 4);
    private readonly string _tempDir;

    public PaperStockSplitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "meridian_split_tests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public async Task Split_ScalesQuantityAndKeepsCost_PersistsOnce_AndSurvivesRestart()
    {
        var store = Store();
        await using var service = Service(store);
        var session = await service.CreateSessionAsync(new CreatePaperSessionDto("split", null, 100_000m));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 300m, Monday));

        (await service.RecordSplitAsync(session.SessionId, ThreeForOne())).Should().BeTrue();

        AssertAcme(service.GetActivePortfolio(session.SessionId)!, quantity: 300, costBasis: 100m);
        service.GetActivePortfolio(session.SessionId)!.Positions[Acme].UnrealizedPnl
            .Should().Be(0m, "the $300 mark is rebased to $100 per post-split share, not a $60,000 gain");
        (await service.RecordSplitAsync(session.SessionId, ThreeForOne())).Should().BeFalse("the split is already applied");
        var conflicting = () => service.RecordSplitAsync(session.SessionId, ThreeForOne() with { Ratio = 2m });
        await conflicting.Should().ThrowAsync<InvalidDataException>();
        AssertAcme(service.GetActivePortfolio(session.SessionId)!, quantity: 300, costBasis: 100m);
        service.GetActivePortfolio(session.SessionId)!.Cash.Should().Be(70_000m, "a split moves no cash");

        AssertAcme((await service.ReplaySessionAsync(session.SessionId))!.Positions.Single(static p => p.Symbol == Acme), quantity: 300, costBasis: 100m);

        await using var restarted = Service(Store());
        await restarted.InitialiseAsync();
        AssertAcme(restarted.GetActivePortfolio(session.SessionId)!, quantity: 300, costBasis: 100m);
        restarted.GetRecordedSplitKeys(session.SessionId).Should().ContainSingle().Which.Should().Be(ThreeForOne().Key);
        (await store.LoadSplitsAsync(session.SessionId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Split_AppliesAtItsExDate_SoALaterFillIsNotRescaled()
    {
        // An in-memory session keeps no posted journal, so its book is simply rebuilt by replay.
        await using var service = new PaperSessionPersistenceService(NullLogger<PaperSessionPersistenceService>.Instance);
        var session = await service.CreateSessionAsync(new CreatePaperSessionDto("split", null, 100_000m));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 300m, Monday));
        // Thursday's post-split purchase is recorded before the sweep notices Wednesday's split.
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 50m, 101m, Monday.AddDays(3)));

        (await service.RecordSplitAsync(session.SessionId, ThreeForOne())).Should().BeTrue();

        var position = service.GetActivePortfolio(session.SessionId)!.Positions[Acme];
        position.Quantity.Should().Be(350, "100 x 3 pre-split shares plus 50 bought after the ex-date");
        position.AverageCostBasis.Should().BeApproximately((30_000m + 5_050m) / 350m, 0.0001m);
    }

    [Fact]
    public async Task DurableSession_RefusesASplitBehindAlreadyPostedFills()
    {
        await using var service = Service(Store());
        var session = await service.CreateSessionAsync(new CreatePaperSessionDto("split", null, 100_000m));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 300m, Monday));
        await service.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 50m, 101m, Monday.AddDays(3)));

        var record = () => service.RecordSplitAsync(session.SessionId, ThreeForOne());

        await record.Should().ThrowAsync<NotSupportedException>().WithMessage("*adjust this session manually*");
        service.GetActivePortfolio(session.SessionId)!.Positions[Acme].Quantity.Should().Be(150, "the book is unchanged");
        service.GetRecordedSplitKeys(session.SessionId).Should().BeEmpty();
    }

    [Fact]
    public void SplitRecord_RejectsANonSplitRatio()
    {
        var unit = () => ThreeForOne() with { Ratio = 1m };
        var negative = () => ThreeForOne() with { Ratio = -2m };

        unit().Invoking(static split => split.Validate()).Should().Throw<InvalidDataException>();
        negative().Invoking(static split => split.Validate()).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task CorruptSplitLine_FailsTheLoad_InsteadOfDroppingTheSplit()
    {
        var store = Store();
        await using var service = Service(store);
        var session = await service.CreateSessionAsync(new CreatePaperSessionDto("split", null, 100_000m));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, session.SessionId, "splits.jsonl"), "{not json\n");

        var load = () => store.LoadSplitsAsync(session.SessionId);

        await load.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Sweep_AppliesDueSplitsOnce_AndIgnoresCancelledFutureAndNonSplitActions()
    {
        await using var persistence = Service(Store());
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("split", null, 100_000m));
        await persistence.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 300m, Monday));

        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetCorporateActionsAsync(AcmeId, Arg.Any<CancellationToken>()).Returns(
        [
            Action(SplitActionId, CorporateActionEventTypes.StockSplit, ExDate, splitRatio: 3m),
            Action(Guid.NewGuid(), CorporateActionEventTypes.StockSplit, ExDate.AddDays(10), splitRatio: 2m),
            Action(Guid.NewGuid(), CorporateActionEventTypes.StockSplit, new DateOnly(2026, 10, 1), splitRatio: 4m),
            Action(Guid.NewGuid(), CorporateActionEventTypes.Dividend, ExDate, splitRatio: null, dividend: 1m),
        ]);
        var sweep = Sweep(persistence, securityMaster, now: new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));

        (await sweep.RunOnceAsync()).Should().Be(1, "only the 3-for-1 is effective, due, and after the position opened");
        AssertAcme(persistence.GetActivePortfolio(session.SessionId)!, quantity: 300, costBasis: 100m);
        (await sweep.RunOnceAsync()).Should().Be(0, "the split is already recorded");
    }

    [Theory]
    [InlineData(3, 300)]
    [InlineData(2, 300)]
    public async Task Sweep_TreatsAnAmendmentAsTheSplitAlreadyApplied_NeverASecondSplit(int amendedRatio, long expectedQuantity)
    {
        await using var persistence = Service(Store());
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("split", null, 100_000m));
        await persistence.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 300m, Monday));
        var original = Action(SplitActionId, CorporateActionEventTypes.StockSplit, ExDate, splitRatio: 3m);
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetCorporateActionsAsync(AcmeId, Arg.Any<CancellationToken>()).Returns([original]);
        var sweep = Sweep(persistence, securityMaster, now: new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
        (await sweep.RunOnceAsync()).Should().Be(1);

        // Security Master then amends the split under a new id that supersedes the original.
        var amended = Action(Guid.NewGuid(), CorporateActionEventTypes.StockSplit, ExDate, splitRatio: amendedRatio);
        var amendment = amended with { SupersedesCorpActId = SplitActionId };
        securityMaster.GetCorporateActionsAsync(AcmeId, Arg.Any<CancellationToken>()).Returns([original, amendment]);

        (await sweep.RunOnceAsync()).Should().Be(0, "an amendment is the same split; a changed ratio is refused, not applied again");
        AssertAcme(persistence.GetActivePortfolio(session.SessionId)!, quantity: expectedQuantity, costBasis: 100m);
    }

    [Fact]
    public async Task Sweep_DoesNothing_WhenDisabled()
    {
        await using var persistence = Service(Store());
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("split", null, 100_000m));
        await persistence.RecordFillAsync(session.SessionId, Equity(OrderSide.Buy, 100m, 300m, Monday));
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetCorporateActionsAsync(AcmeId, Arg.Any<CancellationToken>())
            .Returns([Action(SplitActionId, CorporateActionEventTypes.StockSplit, ExDate, splitRatio: 3m)]);

        var sweep = Sweep(persistence, securityMaster, new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero), enabled: false);

        (await sweep.RunOnceAsync()).Should().Be(0);
        AssertAcme(persistence.GetActivePortfolio(session.SessionId)!, quantity: 100, costBasis: 300m);
    }

    private static void AssertAcme(PaperTradingPortfolio portfolio, long quantity, decimal costBasis) =>
        AssertAcme(portfolio.Positions[Acme], quantity, costBasis);

    private static void AssertAcme(IPosition position, long quantity, decimal costBasis)
    {
        position.Quantity.Should().Be(quantity);
        position.AverageCostBasis.Should().Be(costBasis);
    }

    private static PaperSessionSplitRecord ThreeForOne() => PaperSessionSplitRecord.Create(
        PaperTradingPortfolio.DefaultAccountId,
        Acme,
        SplitActionId,
        3m,
        ExDate,
        new DateTimeOffset(ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

    private static CorporateActionDto Action(Guid id, string eventType, DateOnly exDate, decimal? splitRatio, decimal? dividend = null) =>
        new(id, AcmeId, eventType, exDate, PayDate: null, DividendPerShare: dividend, Currency: "USD",
            SplitRatio: splitRatio, NewSecurityId: null, DistributionRatio: null, AcquirerSecurityId: null,
            ExchangeRatio: null, SubscriptionPricePerShare: null, RightsPerShare: null);

    private static PaperStockSplitService Sweep(
        PaperSessionPersistenceService persistence,
        ISecurityMasterQueryService securityMaster,
        DateTimeOffset now,
        bool enabled = true)
    {
        var provider = new ServiceCollection()
            .AddSingleton(persistence)
            .AddSingleton(securityMaster)
            .BuildServiceProvider();
        return new PaperStockSplitService(
            provider,
            Microsoft.Extensions.Options.Options.Create(new PaperStockSplitOptions { Enabled = enabled }),
            NullLogger<PaperStockSplitService>.Instance,
            new FixedTimeProvider(now));
    }

    private JsonlFilePaperSessionStore Store() => new(_tempDir, NullLogger<JsonlFilePaperSessionStore>.Instance);

    private static PaperSessionPersistenceService Service(IPaperSessionStore store) =>
        new(NullLogger<PaperSessionPersistenceService>.Instance, store);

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
