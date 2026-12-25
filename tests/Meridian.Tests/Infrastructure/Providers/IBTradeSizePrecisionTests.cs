using System.Globalization;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Storage;
using Meridian.Storage.Columnar;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Tests.TestHelpers;
using Parquet;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// TWS reports trade sizes as decimals (fractional shares, crypto). They must reach the stored files
/// exactly; rounding used to turn half a share into nothing.
/// </summary>
public sealed class IBTradeSizePrecisionTests : IDisposable
{
    private const long Epoch = 1_798_122_600; // 2026-12-24T14:30:00Z
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ib_trade_size_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("0.5")]
    [InlineData("2.5")]
    [InlineData("0.00000001")]
    [InlineData("1234567.12345678")]
    public void FractionalSize_IsKeptExactly(string text)
    {
        var size = decimal.Parse(text, CultureInfo.InvariantCulture);

        foreach (var trade in PublishBoth(size, text))
        {
            trade.ExactSize.Should().Be(size);
            trade.Quantity.Should().Be(size);
        }
    }

    [Theory]
    [InlineData("100")]
    [InlineData("100.0000000")]
    public void WholeSize_KeepsItsPlainForm(string text)
    {
        foreach (var trade in PublishBoth(decimal.Parse(text, CultureInfo.InvariantCulture), text))
        {
            trade.Size.Should().Be(100);
            trade.ExactSize.Should().BeNull("whole trades must keep their stored form and dedup identity");
        }
    }

    [Fact]
    public void RTVolume_IsReadTheSameWayInEveryCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var trade = PublishBoth(2.5m, "2.5")[1];
            trade.Price.Should().Be(190.25m);
            trade.Quantity.Should().Be(2.5m);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void UnsetSize_IsNotATrade()
        => PublishBoth(decimal.MaxValue, "1.7976931348623157E308").Should().BeEmpty();

    [Fact]
    public async Task FractionalSizes_SurviveJsonlAndParquetExactly()
    {
        var events = Publish(router =>
        {
            router.OnTickByTickAllLast(11, 1, Epoch, 190.25, 0.5m, "NASDAQ", string.Empty);
            router.OnTickByTickAllLast(11, 1, Epoch + 1, 190.25, 100m, "NASDAQ", string.Empty);
            router.OnTickString(12, IBTickTypes.RTVolume, $"190.25;0.00012345;{(Epoch + 2) * 1000};1000;190.2;true");
        });
        var options = new StorageOptions { RootPath = _root };
        await using (var jsonl = new JsonlStorageSink(options, new JsonlStoragePolicy(options)))
        await using (var parquet = new ParquetStorageSink(options))
        {
            foreach (var evt in events)
            {
                await jsonl.AppendAsync(evt);
                await parquet.AppendAsync(evt);
            }

            await jsonl.FlushAsync();
            await parquet.FlushAsync();
        }

        decimal[] expected = [0.5m, 100m, 0.00012345m];
        var replayed = new List<decimal>();
        await foreach (var evt in new JsonlReplayer(_root).ReadEventsAsync())
        {
            if (evt.Payload is Trade trade)
                replayed.Add(trade.Quantity);
        }

        replayed.Should().BeEquivalentTo(expected);
        (await ReadParquetQuantitiesAsync()).Should().BeEquivalentTo(expected);
    }

    private async Task<List<decimal>> ReadParquetQuantitiesAsync()
    {
        var quantities = new List<decimal>();
        foreach (var path in Directory.GetFiles(_root, "*trade*.parquet", SearchOption.AllDirectories))
        {
            await using var stream = File.OpenRead(path);
            await using var reader = await ParquetReader.CreateAsync(stream);
            using var group = reader.OpenRowGroupReader(0);
            var fields = reader.Schema.GetDataFields();
            if (fields.FirstOrDefault(field => field.Name == "PayloadJson") is { } envelope)
            {
                foreach (var json in (string[])(await group.ReadColumnAsync(envelope)).Data)
                {
                    var evt = System.Text.Json.JsonSerializer.Deserialize(
                        json, Meridian.Core.Serialization.MarketDataJsonContext.Default.MarketEvent)!;
                    quantities.Add(((Trade)evt.Payload!).Quantity);
                }
            }
            else
            {
                quantities.AddRange(((long[])(await group.ReadColumnAsync(fields.Single(field => field.Name == "Size"))).Data)
                    .Select(size => (decimal)size));
            }
        }

        return quantities;
    }

    private static List<Trade> PublishBoth(decimal size, string text)
        => Publish(router =>
        {
            router.OnTickByTickAllLast(11, 1, Epoch, 190.25, size, "NASDAQ", string.Empty);
            router.OnTickString(12, IBTickTypes.RTVolume, $"190.25;{text};{Epoch * 1000};1000;190.2;true");
        }).Select(evt => (Trade)evt.Payload!).ToList();

    private static List<MarketEvent> Publish(Action<IBCallbackRouter> callbacks)
    {
        var publisher = new TestMarketEventPublisher();
        var router = new IBCallbackRouter(
            new MarketDepthCollector(publisher, requireExplicitSubscription: false),
            new TradeDataCollector(publisher, null),
            new QuoteCollector(publisher));
        router.RegisterTradeTicker(11, "AAPL");
        router.RegisterQuoteTicker(12, "AAPL");
        callbacks(router);
        return publisher.PublishedEvents.Where(evt => evt.Type == MarketEventType.Trade).ToList();
    }
}
