using FluentAssertions;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The effective position intent follows the gateway's precedence: the typed property, then the
/// metadata fallback keys, matched case-insensitively.
/// </summary>
public sealed class PositionIntentMetadataTests
{
    [Theory]
    [InlineData("position_intent", "buy_to_close", PositionIntent.BuyToClose)]
    [InlineData("PositionIntent", "SellToOpen", PositionIntent.SellToOpen)]
    [InlineData("alpaca:position_intent", " sell_to_close ", PositionIntent.SellToClose)]
    [InlineData("position_intent", "hedge", null)]
    public void Resolve_ReadsTheMetadataFallback(string key, string value, PositionIntent? expected)
    {
        var request = Request() with { Metadata = new Dictionary<string, string> { [key] = value } };

        PositionIntentMetadata.Resolve(request).Should().Be(expected);
    }

    [Fact]
    public void Resolve_PrefersTheTypedIntent()
    {
        var request = Request() with
        {
            PositionIntent = PositionIntent.BuyToOpen,
            Metadata = new Dictionary<string, string> { ["position_intent"] = "buy_to_close" }
        };

        PositionIntentMetadata.Resolve(request).Should().Be(PositionIntent.BuyToOpen);
    }

    private static OrderRequest Request() => new()
    {
        Symbol = "AAPL261218C00200000",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 1m,
        LimitPrice = 1m
    };
}
