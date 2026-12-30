using System.Globalization;
using DuckDB.NET.Data;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Sinks;
using Meridian.Tests.Infrastructure;
using Parquet;

namespace Meridian.Tests.Storage;

public sealed class ParquetBarPrecisionTests : TempDirectoryAsyncTestBase
{
    [Fact]
    public async Task EnvelopeOnly_OverflowingDerivedAmounts_KeepInputsAndOrder()
    {
        var day = new DateOnly(2026, 11, 20);
        var price = new HistoricalBar("SPY", day, decimal.MaxValue, decimal.MaxValue, decimal.MaxValue, decimal.MaxValue, 1, "fixture", 1);
        var product = new HistoricalBar("SPY", day, 1e20m, 1e20m, 1e20m, 1e20m, 1_000_000_000, "fixture", 2) { ExactVolume = 1_000_000_000.5m };
        var change = new HistoricalBar("SPY", day, 1e-28m, 100m, 1e-28m, 100m, 1, "fixture", 3);
        var bars = new[] { price, product, change };
        await using (var sink = CreateSink())
        {
            foreach (var bar in bars)
                await sink.AppendAsync(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source));
            await sink.FlushAsync();
        }

        var path = Directory.GetFiles(TestDataRoot, "*_historicalbar_v3_*.parquet", SearchOption.AllDirectories).Single();
        await using var database = new DuckDBConnection("Data Source=:memory:");
        await database.OpenAsync();
        await using var command = database.CreateCommand();
        command.CommandText = $"select PayloadJson from read_parquet('{path}')";
        await using var reader = await command.ExecuteReaderAsync();
        foreach (var expected in bars)
        {
            (await reader.ReadAsync()).Should().BeTrue();
            var evt = StoredMarketEventJson.Deserialize(reader.GetString(0));
            var actual = evt!.Payload.Should().BeOfType<HistoricalBar>().Which;
            actual.SessionDate.Should().Be(expected.SessionDate);
            actual.SequenceNumber.Should().Be(expected.SequenceNumber);
            actual.Close.Should().Be(expected.Close);
            actual.Quantity.Should().Be(expected.Quantity);
        }
        (await reader.ReadAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task SameSession_MixedScales_RoundTripAcrossTypedAndEnvelopeFiles()
    {
        var day = new DateOnly(2026, 11, 20);
        var bars = new[]
        {
            Bar(1, 1e-18m), Bar(2, 1e-19m), Bar(3, 1e-28m),
            Bar(4, 12.340000000000000000000m), Bar(5, 7922816251426433759.3543950335m),
            Bar(6, 31m, 0.1234567890123456789m), Bar(7, 87m, 1e20m)
        };
        await using (var sink = CreateSink())
        {
            foreach (var bar in bars)
                await sink.AppendAsync(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source));
            await sink.FlushAsync();
        }

        var typed = Directory.GetFiles(TestDataRoot, "*_historicalbar_v2_*.parquet", SearchOption.AllDirectories).Single();
        var bytes = await File.ReadAllBytesAsync(typed);
        var late = Bar(8, 12.3456789012345678901m);
        await using (var sink = CreateSink())
            await sink.AppendAsync(MarketEvent.HistoricalBar(late.ToTimestampUtc(), late.Symbol, late, late.Source));
        (await File.ReadAllBytesAsync(typed)).Should().Equal(bytes);
        Directory.GetFiles(TestDataRoot, "*_historicalbar_v3_*.parquet", SearchOption.AllDirectories).Should().ContainSingle();

        await using var database = new DuckDBConnection("Data Source=:memory:");
        await database.OpenAsync();
        await using var command = database.CreateCommand();
        command.CommandText = $"""
            select SequenceNumber, cast(Volume as varchar), PayloadJson
            from read_parquet('{TestDataRoot}/**/*historicalbar*.parquet', union_by_name = true)
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var columns = new Dictionary<long, decimal>();
        var envelopes = new Dictionary<long, HistoricalBar>();
        while (await reader.ReadAsync())
        {
            if (reader.IsDBNull(2))
                columns.Add(reader.GetInt64(0), decimal.Parse(reader.GetString(1), CultureInfo.InvariantCulture));
            else
            {
                var evt = StoredMarketEventJson.Deserialize(reader.GetString(2));
                var bar = evt!.Payload.Should().BeOfType<HistoricalBar>().Which;
                envelopes.Add(bar.SequenceNumber, bar);
            }
        }

        columns.Should().BeEquivalentTo(new Dictionary<long, decimal>
        {
            [1] = 1e-18m,
            [4] = 12.34m,
            [5] = 7922816251426433759.3543950335m
        });
        envelopes.Should().BeEquivalentTo(new[] { bars[1], bars[2], bars[5], bars[6], late }.ToDictionary(b => b.SequenceNumber));

        HistoricalBar Bar(long id, decimal quantity, decimal price = 1m) =>
            new("SPY", day, price, price, price, price, (long)quantity, "fixture", id)
            {
                ExactVolume = quantity == decimal.Truncate(quantity) ? null : quantity
            };
    }

    private ParquetStorageSink CreateSink() => new(
        new StorageOptions { RootPath = TestDataRoot },
        new ParquetStorageOptions { CompressionMethod = CompressionMethod.None, FlushInterval = TimeSpan.FromHours(1) });
}
