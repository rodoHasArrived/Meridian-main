using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Tests for <see cref="PositionBlotterRowKeys"/>.
/// </summary>
public sealed class PositionBlotterRowKeysTests
{
    private const string Account = "0f8fad5bd9cb469fa16570867728950e";
    private const string OtherAccount = "7c9e6679742540de944be07fc1f90ae7";

    [Fact]
    public void Build_BrokerReadAgain_KeepsTheKeyWhenOnlyTheObservationTokenAndValuesChange()
    {
        var before = Position($"{Account}/token-1", "AAPL", "T-1", quantity: 100m);
        var after = before with { PositionKey = $"{Account}/token-2", Quantity = 150m, UnrealisedPnl = 9m };

        Key(after).Should().Be(Key(before));
    }

    [Fact]
    public void Build_PositionFlipsDirection_IsANewRow()
    {
        var position = Position($"{Account}/token-1", "AAPL", "T-1", quantity: 100m);

        Key(position with { Quantity = -100m, Side = "Sell" }).Should().NotBe(Key(position));
    }

    [Fact]
    public void Build_SamePositionInAnotherAccount_IsADifferentRow()
    {
        var position = Position($"{Account}/token-1", "AAPL", "T-1", quantity: 100m);

        Key(position with { PositionKey = $"{OtherAccount}/token-1" }).Should().NotBe(Key(position));
    }

    [Fact]
    public void Build_DifferentContracts_AreDifferentRows()
    {
        var call = Position($"{Account}/token-1", "AAPL", null, quantity: 1m) with
        {
            AssetClass = "option",
            Expiration = new DateOnly(2027, 1, 15),
            Strike = 150m,
            Right = "Call"
        };

        var keys = PositionBlotterRowKeys.Build(
        [
            call,
            call with { Right = "Put" },
            call with { Strike = 155m },
            call with { Expiration = new DateOnly(2027, 2, 19) }
        ]);

        keys.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Build_PaperSymbolHoldingASlash_IsNotReadAsAnAccount()
    {
        var keys = PositionBlotterRowKeys.Build(
        [
            Position("BTC/USD", "BTC/USD", "BTC/USD", quantity: 1m),
            Position("ETH/USD", "ETH/USD", "ETH/USD", quantity: 1m)
        ]);

        keys.Should().OnlyHaveUniqueItems();
        keys[0].Should().StartWith("\u001F", "the account part is empty");
    }

    [Fact]
    public void Build_PositionsOnlyTheTokenTellsApart_AreStableForOneReadAndReplacedByTheNext()
    {
        var first = Position($"{Account}/token-a", "AAPL", null, quantity: 100m);
        var second = Position($"{Account}/token-b", "AAPL", null, quantity: 50m);

        var keys = PositionBlotterRowKeys.Build([first, second]);
        var reordered = PositionBlotterRowKeys.Build([second, first]);
        var nextRead = PositionBlotterRowKeys.Build(
        [
            first with { PositionKey = $"{Account}/token-c" },
            second with { PositionKey = $"{Account}/token-d" }
        ]);

        keys.Should().OnlyHaveUniqueItems();
        reordered.Should().Equal(keys[1], keys[0]);
        nextRead.Should().NotIntersectWith(keys, "either row could be the other, so neither may keep a selection");
    }

    [Fact]
    public void Build_IdenticalPositions_StillGetUniqueKeys()
    {
        var position = Position($"{Account}/token-a", "AAPL", null, quantity: 100m);

        PositionBlotterRowKeys.Build([position, position, position]).Should().OnlyHaveUniqueItems();
    }

    private static string Key(ExecutionPositionDetailResponse position) =>
        PositionBlotterRowKeys.Build([position]).Single();

    private static ExecutionPositionDetailResponse Position(
        string positionKey,
        string symbol,
        string? tradeId,
        decimal quantity) =>
        new(
            PositionKey: positionKey,
            Symbol: symbol,
            UnderlyingSymbol: symbol,
            ProductDescription: symbol,
            TradeId: tradeId,
            Quantity: quantity,
            AverageCostBasis: 100m,
            MarketPrice: 101m,
            MarketValue: quantity * 101m,
            UnrealisedPnl: quantity,
            RealisedPnl: 0m,
            AssetClass: "equity",
            Side: quantity < 0m ? "Sell" : "Buy");
}
