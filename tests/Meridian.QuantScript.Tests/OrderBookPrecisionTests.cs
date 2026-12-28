using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.QuantScript.Runtime;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.QuantScript.Tests;

public sealed class OrderBookPrecisionTests
{
    [Fact]
    public async Task JsonlToWorker_PreservesFractionalAndLargeLevelsInOrder()
    {
        var root = Directory.CreateTempSubdirectory("meridian-depth-");
        try
        {
            var time = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
            var snapshot = new LOBSnapshot(time, "XYZ",
                [new OrderBookLevel(OrderBookSide.Bid, 0, 100m, 0.000000000001m),
                 new OrderBookLevel(OrderBookSide.Bid, 1, 99m, 7m)],
                [new OrderBookLevel(OrderBookSide.Ask, 0, 101m, 9223372036854775808.25m)]);
            var row = JsonSerializer.Serialize(MarketEvent.L2Snapshot(time, "XYZ", snapshot, "synthetic"),
                MarketDataJsonContext.HighPerformanceOptions);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "XYZ.jsonl"), row + "\n");
            var context = new QuantDataContext(new JsonlMarketDataStore(root.FullName), NullLogger<QuantDataContext>.Instance);
            var book = await context.OrderBookAsync("XYZ", time);
            book.Should().NotBeNull();

            await using var stream = new MemoryStream();
            var payload = QuantScriptWorkerProtocol.SerializeToElement(WorkerOrderBook.From(book)!);
            await QuantScriptWorkerProtocol.WriteAsync(stream, QuantScriptWorkerProtocol.DataResponse,
                "depth", new WorkerDataResponse(true, payload, null), 4096, CancellationToken.None);
            stream.Position = 0;
            var envelope = await QuantScriptWorkerProtocol.ReadAsync(stream, 4096, CancellationToken.None);
            var response = QuantScriptWorkerProtocol.ReadPayload<WorkerDataResponse>(envelope);
            var result = QuantScriptWorkerProtocol.Deserialize<WorkerOrderBook>(response.Value)!.ToOrderBook();

            result.Timestamp.Should().Be(time);
            result.Bids.Should().Equal((100m, 0.000000000001m), (99m, 7m));
            result.Asks.Should().ContainSingle().Which.Should().Be((101m, 9223372036854775808.25m));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
