using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Tests.Contracts.Api;

public sealed class TradeDataResponseTests
{
    [Theory]
    [InlineData(7L, null)]
    [InlineData(9_007_199_254_740_991L, null)]
    [InlineData(9_007_199_254_740_992L, "9007199254740992")]
    [InlineData(9_007_199_254_740_993L, "9007199254740993")]
    [InlineData(long.MaxValue, "9223372036854775807")]
    [InlineData(long.MinValue, "-9223372036854775808")]
    public void SequenceBeyondSafeIntegerRange_AlsoTravelsAsTextWithoutReplacingTheTradeId(long sequence, string? exact)
    {
        var origin = new TradeOrigin("sip", new DateOnly(2026, 12, 7), "9", "C") { AmendmentId = "correction" };
        var at = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var row = new TradeDataResponse("PREF", at, 24.75m, 80, "Unknown", sequence, "ALPACA", "D", origin);
        var wire = JsonSerializer.SerializeToElement(row, JsonSerializerOptions.Web);
        Assert.Equal(sequence, wire.GetProperty("sequenceNumber").GetInt64());
        Assert.Equal("9", wire.GetProperty("origin").GetProperty("tradeId").GetString());
        Assert.Equal(exact is not null, wire.TryGetProperty("sequenceNumberText", out var text));
        if (exact is not null)
            Assert.Equal(exact, text.GetString());
        Assert.Equal(row, wire.Deserialize<TradeDataResponse>(JsonSerializerOptions.Web));
    }
}
