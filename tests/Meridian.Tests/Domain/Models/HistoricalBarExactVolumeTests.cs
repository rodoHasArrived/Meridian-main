using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Backfill;

namespace Meridian.Tests.Models;

/// <summary>DL-23: a fractional volume was cut to a whole number without a marker.</summary>
[Trait("Category", "Unit")]
public sealed class HistoricalBarExactVolumeTests
{
    [Fact]
    public void AvailabilitySurvivesReplayAndDistinguishesZeroInReceipts()
    {
        var zero = new HistoricalBar("ABC", new(2024, 1, 2), 10, 10, 10, 10, 0);
        Assert.Equal(0m, zero.TradedQuantity);
        Assert.Equal(0m, zero.Notional);
        var legacy = JsonSerializer.Serialize(Event(zero), MarketDataJsonContext.Default.MarketEvent);
        Assert.DoesNotContain("volumeStatus", legacy, StringComparison.OrdinalIgnoreCase);
        var bars = new[] { zero, zero with { VolumeStatus = VolumeAvailability.Unavailable },
            zero with { VolumeStatus = VolumeAvailability.NotApplicable } };
        foreach (var bar in bars.Skip(1))
        {
            var line = JsonSerializer.Serialize(Event(bar), MarketDataJsonContext.Default.MarketEvent);
            var read = (HistoricalBar)JsonSerializer.Deserialize(line, MarketDataJsonContext.Default.MarketEvent)!.Payload;
            Assert.Equal(bar.VolumeStatus, read.VolumeStatus);
            Assert.Null(read.TradedQuantity);
            Assert.Null(read.Notional);
            Assert.Throws<InvalidOperationException>(() => read.Quantity);
        }
        Assert.Equal(3, bars.Select(b => BackfillBatchRevision.HashRow(Event(b))).Distinct().Count());
        Assert.Equal(3, bars.Select(b => DeclarativeConnectorEvidence.ComputeBarsDigest([b])).Distinct().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => zero with { VolumeStatus = (VolumeAvailability)255 });
    }

    private static readonly HistoricalBar Whole = new("NVDA", new DateOnly(2024, 6, 7), 100m, 101m, 99m, 100m, 1_234,
        "tiingo", 7, PriceBasis: HistoricalPriceBasis.FullyAdjusted);

    [Fact]
    public void WholeVolume_KeepsItsSerializedFieldsAndRetainedHash()
    {
        var json = JsonSerializer.Serialize(Whole, MarketDataJsonContext.HighPerformanceOptions);

        json.Should().NotContainEquivalentOf("exactVolume").And.NotContainEquivalentOf("quantity");
        Whole.MeasurementIdentitySuffix().Should().BeEmpty();
        BackfillBatchRevision.HashRow(Event(Whole)).Should().Be(Sha256Digest.ComputeUtf8(
            "daily|2024-06-07|100|101|99|100|1234|True|price-basis:v1:FullyAdjusted"),
            "receipts retained before the field existed must still validate");
    }

    [Fact]
    public void ExactVolume_SurvivesTheStoredEventAndEntersEveryIdentity()
    {
        var exact = Whole with { ExactVolume = 1_234.567890123456789m };
        var other = Whole with { ExactVolume = 1_234.567890123456788m };

        var line = JsonSerializer.Serialize(Event(exact), MarketDataJsonContext.Default.MarketEvent);
        var read = (HistoricalBar)JsonSerializer.Deserialize(line, MarketDataJsonContext.Default.MarketEvent)!.Payload;

        read.Should().Be(exact);
        read.Volume.Should().Be(1_234, "readers of the whole-share field see what they always saw");
        read.Quantity.Should().Be(1_234.567890123456789m);
        read.Notional.Should().Be(100m * 1_234.567890123456789m);
        var bars = new[] { Whole, exact, other };
        bars.Select(bar => BackfillBatchRevision.HashRow(Event(bar))).Should().OnlyHaveUniqueItems();
        bars.Select(bar => DeclarativeConnectorEvidence.ComputeBarsDigest([bar])).Should().OnlyHaveUniqueItems();
        BackfillBatchRevision.HashRow(Event(Whole with { ExactVolume = 1_234.50m })).Should().Be(
            BackfillBatchRevision.HashRow(Event(Whole with { ExactVolume = 1_234.5m })), "a trailing zero is not new evidence");
    }

    [Fact]
    public void EventStoredWithoutTheField_ReadsAsHavingNoExactVolume()
    {
        var line = JsonSerializer.Serialize(Event(Whole), MarketDataJsonContext.Default.MarketEvent);

        var read = (HistoricalBar)JsonSerializer.Deserialize(line, MarketDataJsonContext.Default.MarketEvent)!.Payload;

        read.ExactVolume.Should().BeNull();
        read.Quantity.Should().Be(1_234m);
    }

    [Fact]
    public void NegativeExactVolume_IsRejected()
    {
        var create = () => Whole with { ExactVolume = -0.5m };

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToHistoricalBar_TakesTheExactVolumeOfTheChosenSet(bool hasAdjustedVolume)
    {
        var bar = new AdjustedHistoricalBar("NVDA", Whole.SessionDate, 1000m, 1010m, 990m, 1000m, 100,
            AdjustedOpen: 100m, AdjustedHigh: 101m, AdjustedLow: 99m, AdjustedClose: 100m,
            AdjustedVolume: hasAdjustedVolume ? 1_004 : null,
            PriceBasis: HistoricalPriceBasis.Raw, AdjustedPriceBasis: HistoricalPriceBasis.FullyAdjusted)
        {
            ExactVolume = 100.45m,
            ExactAdjustedVolume = hasAdjustedVolume ? 1_004.5m : null
        };

        bar.ToHistoricalBar(preferAdjusted: false).Quantity.Should().Be(100.45m);
        bar.ToHistoricalBar().Quantity.Should().Be(hasAdjustedVolume ? 1_004.5m : 100.45m);
    }

    private static MarketEvent Event(HistoricalBar bar)
        => MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source, bar.SequenceNumber);
}
