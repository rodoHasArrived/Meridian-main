using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Tests.Contracts.Api;

public sealed class TradeDataResponseTests
{
    private static TradeDataResponse FinraReport() =>
        new("PREF", new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero), 24.75m, 80, "Unknown", 9_007_199_254_740_993L,
            "ALPACA", "D", new TradeOrigin("sip", new DateOnly(2026, 12, 7), "9", "C"), 80m, "first");

    [Theory]
    [InlineData("sequenceNumberText", "\"9007199254740992\"")]
    [InlineData("sequenceNumberText", "\"9\"")]
    [InlineData("isOffExchange", "false")]
    public void WireFields_CannotContradictSequenceOrParticipant(string field, string contradiction)
    {
        var wire = JsonSerializer.SerializeToNode(FinraReport(), JsonSerializerOptions.Web)!.AsObject();
        Assert.True(wire.ContainsKey(field));
        wire[field] = System.Text.Json.Nodes.JsonNode.Parse(contradiction);
        Assert.Throws<JsonException>(() => wire.Deserialize<TradeDataResponse>(JsonSerializerOptions.Web));
    }

    [Fact]
    public void LegacyResponse_RecoversExactFieldsAndRecomputesThemOnRecordCopies()
    {
        var original = FinraReport();
        var wire = JsonSerializer.SerializeToNode(original, JsonSerializerOptions.Web)!.AsObject();
        Assert.True(wire.Remove("sequenceNumberText"));
        Assert.True(wire.Remove("isOffExchange"));

        var restored = wire.Deserialize<TradeDataResponse>(JsonSerializerOptions.Web)!;
        Assert.Equal(original, restored);
        Assert.True(restored.IsOffExchange);
        Assert.Equal("9007199254740993", restored.SequenceNumberText);

        var changed = restored with { SequenceNumber = 123, Venue = "V" };
        Assert.Null(changed.IsOffExchange);
        Assert.Null(changed.SequenceNumberText);
        changed.Deconstruct(Symbol: out var symbol, Timestamp: out var at, Price: out var price,
            Size: out var size, Aggressor: out var side, SequenceNumber: out var sequence,
            StreamId: out var stream, Venue: out var venue, Origin: out var origin,
            ExactSize: out var exact, ArrivalId: out var arrival);
        Assert.Equal(123, sequence);
        Assert.Equal("V", venue);
        Assert.Equal("9", origin!.TradeId);
        Assert.Equal(changed, new TradeDataResponse(symbol, at, price, size, side, sequence, stream, venue, origin, exact, arrival));
    }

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
