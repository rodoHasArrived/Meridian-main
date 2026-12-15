using System.Text.Json;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class BrokerDecisionStudyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-04-10T13:00:00Z");
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly BrokeragePortfolioSnapshotDto Book = new(
        new("alpaca", "A", "Sample", "active", "USD", Now),
        new(1000, 500, 0, "USD"),
        [new("ABC", -5, 100, 100, -500, 0, "us_equity", Currency: "USD")], Now,
        new("alpaca", "A", Now, "USD", "active", BrokerageMarginRegime.RegulationT, 1000, 500, 0),
        IsComplete: true);

    private static StudyPortfolio Evaluate(StudyAssumptions input, BrokeragePortfolioSnapshotDto? snapshot = null,
        OrderState[]? orders = null) =>
        BrokerDecisionStudy.Build(Account, "alpaca", "A", snapshot ?? Book, Now, TimeSpan.FromSeconds(30), input, orders);

    private static OrderState Fill(string run, decimal shares) => new()
    {
        OrderId = run,
        RunId = run,
        FundAccountId = Account,
        BrokerAccountId = "A",
        Symbol = "ABC",
        Quantity = shares,
        FilledQuantity = shares,
        Side = OrderSide.Sell,
        Type = OrderType.Market,
        Status = OrderStatus.Filled
    };

    [Fact]
    public void WithdrawalReplaysOnlyFullyAttributedPositions()
    {
        var terms = new StudyAssumptions(Withdrawal: new("run1", .1m, .5m, 0, 30, 2));
        var report = Evaluate(terms, orders: [Fill("run1", 3), Fill("run2", 2)]);
        Assert.Equal(-50m, report.Result!.Withdrawal!.Full.NetPnl);
        Assert.Equal(-22m, report.Result.Withdrawal.Without.NetPnl);
        Assert.Equal(28m, report.Result.Withdrawal.PnlChange);
        Assert.Equal(588m, report.Result.Withdrawal.Without.MinimumFreeCash);
        Assert.Throws<InvalidDataException>(() => Evaluate(terms, orders: [Fill("run1", 3)]));
        Assert.Throws<InvalidDataException>(() => Evaluate(terms, orders: [Fill("run1", 5) with { BrokerAccountId = "B" }]));
        Assert.Throws<InvalidDataException>(() => Evaluate(terms, orders: [Fill("run2", 5)]));
        Assert.Throws<InvalidDataException>(() => Evaluate(terms));
    }

    [Fact]
    public void RejectsIncompleteStaleFutureDuplicateOrInconsistentPortfolio()
    {
        foreach (var invalid in new[]
        {
            Book with { IsComplete = false },
            Book with { RetrievedAt = Now.AddSeconds(-30) },
            Book with { AccountSnapshot = Book.AccountSnapshot! with { AsOf = Now.AddSeconds(1) } },
            Book with { Positions = [Book.Positions[0], Book.Positions[0]] },
            Book with { Positions = [Book.Positions[0] with { Currency = "EUR" }] },
            Book with { Positions = [Book.Positions[0] with { MarketValue = -450m, MarketPrice = 90m }] }
        })
            Assert.Throws<InvalidDataException>(() => Evaluate(new(), invalid));
    }

    [Fact]
    public void BorrowRateRequiresEvidenceOrExplicitAssumption()
    {
        var thesis = new ShortThesis("abc", 94, 90, 360, 1, 0);
        Assert.Throws<ArgumentException>(() => Evaluate(new(Short: thesis)));
        var input = new StudyAssumptions(Short: thesis with { AssumedAnnualRate = .24m });
        var row = new BrokerageBorrowPositionSnapshotDto("ABC", -5, BrokerageBorrowStatus.Unknown,
            "USD", BorrowRate: .04m, AccountId: "A");
        var report = Evaluate(input, Book with { BorrowPositions = [row] });
        Assert.Equal("Provider", report.RateSource);
        Assert.Equal(20m, report.Result!.Short!.RemainingNet);
        Assert.NotEqual(Evaluate(input).Scope.EvidenceVersion, report.Scope.EvidenceVersion);
        Assert.Throws<InvalidDataException>(() => Evaluate(input, Book with { BorrowPositions = [row with { AccountId = "B" }] }));
    }

    [Fact]
    public void BackupAndLoanUseBrokerLiquidityWithSeparateProvenance()
    {
        var input = new StudyAssumptions(
            Questions: [new("mark", .5m, 10, -10, 0, 0, 1, 0)],
            Amendment: new("loan", 1000, 0, [new(new DateOnly(2026, 5, 1), 0, -100, 0, 1)]),
            Dependency: new(1, 1, [new("outage", .5m, 800, .5m, 100, 0, 0)]));
        Assert.Throws<InvalidDataException>(() => Evaluate(input));
        var blocked = Evaluate(input, Book with { AccountSnapshot = Book.AccountSnapshot! with { TransfersBlocked = true } });
        Assert.Equal(0m, blocked.UsableCash);
        Assert.Equal(800m, blocked.Result!.Dependency!.States.Single().Shortfall);
        var fallback = input with { Dependency = input.Dependency! with { AssumedSettledCash = 5000 } };
        Assert.Equal(1000m, Evaluate(fallback).UsableCash);
        var report = Evaluate(fallback, Book with { AccountSnapshot = Book.AccountSnapshot! with { SettledCash = 600 } });
        Assert.Equal(600m, report.UsableCash);
        Assert.Equal(500m, report.Result!.Dependency!.States.Single().Shortfall);
        Assert.Equal(100m, report.Result.Amendment!.FeeForLiquidity);
        Assert.Equal(4m, report.Result.Information!.Single().NetResolutionValue);
    }

    [Fact]
    public void ReviewsBindOwnerAndExpiryAndUseDistinctIdsAcrossTradingEpisodes()
    {
        var reviews = new StudyReviews();
        var owner = new ReviewOwner(Account, new("tenant", "company"), "operator");
        var portfolio = Evaluate(new(Short: new("ABC", 94, 90, 360, 1, 0, .24m)), orders: []);
        var first = reviews.Issue(owner, Book, portfolio, "paper")!;
        Assert.Null(reviews.Consume(owner with { Actor = "someone" }, first.Id, first.EvidenceVersion, Now));
        Assert.Null(reviews.Consume(owner with { Scope = new("foreign", "company") }, first.Id, first.EvidenceVersion, Now));
        Assert.Null(reviews.Consume(owner, first.Id, "other", Now));
        Assert.Null(reviews.Consume(owner, first.Id, first.EvidenceVersion, first.Expires));
        Assert.Same(first, reviews.Consume(owner, first.Id, first.EvidenceVersion, Now));
        Assert.Null(reviews.Issue(owner, Book with { }, portfolio, "paper"));
        reviews.CompleteSubmission(Account);
        Assert.Null(reviews.Issue(owner, Book, portfolio, "paper"));
        var next = reviews.Issue(owner, Book with { }, portfolio, "paper")!;
        Assert.NotEqual(first.ClientOrderId, next.ClientOrderId);
    }

    [Theory]
    [InlineData("""{"short":{"symbol":"ABC"}}""")]
    [InlineData("""{"questions":[],"questions":[]}""")]
    [InlineData("""{"cash":1000}""")]
    public void ParserRejectsIncompleteDuplicateOrInjectedInputs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.ThrowsAny<JsonException>(() => BrokerDecisionStudy.Parse(doc.RootElement));
    }
}
