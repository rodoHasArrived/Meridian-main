using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.DataIntegration.Historical;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Storage;
using Meridian.Storage.Replay;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveTradeWire_KeepsFinraSubMarketsAndSourceClocksDistinct(bool facilityReported)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        string[] frames = facilityReported
            ? [WithFacility(UtpSale, " "), WithFacility(UtpSale, "Q")]
            : [UtpSale, UtpSale.Replace("6781Z", "6782Z")];
        await client.FrameAsync(frames);
        await using var services = new ServiceCollection().AddSingleton(_trades).AddSingleton(_quotes)
            .AddSingleton(new MarketDepthCollector(_publisher)).BuildServiceProvider();
        var snapshot = LiveDataEndpoints.TryBuildQuotesSnapshotResponse(services, "PREF", "PREF");
        var rows = snapshot!.Detail!.Trades.Trades;
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(row => row.Venue == "D" && row.Origin!.TradeId == "7");
        rows.Select(row => row.Timestamp).Distinct().Should().ContainSingle();
        var wire = JsonSerializer.SerializeToElement(rows, JsonSerializerOptions.Web);
        var origins = wire.EnumerateArray().Select(row => row.GetProperty("origin")).ToArray();
        if (facilityReported)
            origins.Select(row => row.GetProperty("reportingFacilityCode").GetString()).Should().BeEquivalentTo(new[] { " ", "Q" });
        else
        {
            origins.Any(row => row.TryGetProperty("reportingFacilityCode", out _)).Should().BeFalse();
            origins.Select(row => row.GetProperty("nanosecondRemainder").GetInt32()).Should().BeEquivalentTo(new[] { 81, 82 });
        }
        foreach (var row in wire.EnumerateArray())
            row.GetProperty("isOffExchange").GetBoolean().Should().BeTrue();
        var unknown = rows[0] with { StreamId = "other", Origin = rows[0].Origin! with { ReportingFacilityCode = null } };
        JsonSerializer.SerializeToElement(unknown, JsonSerializerOptions.Web)
            .TryGetProperty("isOffExchange", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveQuoteWire_SeparatesMissingSequenceEvidenceFromTrueAndFalse(bool? providerSequence)
    {
        var quote = new QuoteDataResponse("PREF", Time, 24, 1, 25, 1, 24.5m, 1, 7, "ALPACA", null,
            IsProviderSequence: providerSequence);
        var wire = JsonSerializer.SerializeToElement(quote, JsonSerializerOptions.Web);
        wire.TryGetProperty("isProviderSequence", out var flag).Should().Be(providerSequence.HasValue);
        if (providerSequence.HasValue)
            flag.GetBoolean().Should().Be(providerSequence.Value);
        wire.Deserialize<QuoteDataResponse>(JsonSerializerOptions.Web)!.IsProviderSequence.Should().Be(providerSequence);
    }

    [Fact]
    public void MarketDataWire_PreservesOptionalArrivalIdentityAndExactCoverage()
    {
        var trade = new TradeDataResponse("SYN/USD", Time, 2m, 0.125m, "Unknown", 0, "POLYGON", null,
            ExactSize: 0.125m, ArrivalId: "arrival-1");
        var point = new HistoricalBarPoint(Time, 2m, 2m, 2m, 2m, 0.125m, 2m, 1, ExactSizeTradeCount: 1);
        var print = JsonSerializer.SerializeToElement(trade, JsonSerializerOptions.Web);
        var bar = JsonSerializer.SerializeToElement(point, JsonSerializerOptions.Web);
        print.GetProperty("arrivalId").GetString().Should().Be("arrival-1");
        bar.GetProperty("exactSizeTradeCount").GetInt32().Should().Be(1);
        print.Deserialize<TradeDataResponse>(JsonSerializerOptions.Web).Should().Be(trade);
        bar.Deserialize<HistoricalBarPoint>(JsonSerializerOptions.Web).Should().Be(point);
        JsonSerializer.SerializeToElement(trade with { ArrivalId = null }, JsonSerializerOptions.Web)
            .TryGetProperty("arrivalId", out _).Should().BeFalse();
        var legacy = JsonSerializer.Deserialize<HistoricalBarPoint>(
            """{"start":"2026-12-07T14:30:00Z","open":25,"high":25,"low":25,"close":25,"volume":100,"vwap":25,"tradeCount":1}""",
            JsonSerializerOptions.Web)!;
        legacy.Volume.Should().Be(100m);
        legacy.ExactSizeTradeCount.Should().Be(0);
        JsonSerializer.SerializeToElement(legacy, JsonSerializerOptions.Web)
            .GetProperty("exactSizeTradeCount").GetInt32().Should().Be(0);
    }

    [Theory]
    [InlineData(true, "2026-12-08T00:59:59Z", true)]
    [InlineData(true, "2026-12-08T01:00:00Z", false)]
    [InlineData(false, "2026-12-08T01:59:59Z", true)]
    [InlineData(false, "2026-12-08T02:00:00Z", false)]
    public async Task FirstQuoteOfTradingDate_KeepsLastSaleButRetiresEarlierSession(
        bool alpaca, string at, bool sameSession)
    {
        await using var services = new ServiceCollection().AddSingleton(_trades)
            .AddSingleton(_quotes).AddSingleton(_stats).BuildServiceProvider();
        if (alpaca)
        {
            await using var client = new AlpacaMarketDataClient(_trades, _quotes,
                new AlpacaOptions("fixture", "fixture", "sip", SubscribeQuotes: true));
            await ReplayAssetFrameAsync(client, $$"""
                [{{Original}},{"T":"q","S":"PREF","bp":24,"bs":1,"ap":25,"as":1,"t":"{{at}}"}]
                """);
        }
        else
        {
            await using var client = Polygon();
            client.SubscribeTrades(new SymbolConfig("PREF"));
            client.SubscribeMarketDepth(new SymbolConfig("PREF"));
            var ms = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
            client.ProcessTestMessage($$"""
                [{"ev":"T","sym":"PREF","p":25,"s":1000,"x":1,"i":"123","t":{{Time.ToUnixTimeMilliseconds()}},"q":1},
                 {"ev":"Q","sym":"PREF","bp":24,"bs":1,"ap":25,"as":1,"t":{{ms}},"q":2}]
                """);
        }
        var quote = LiveDataEndpoints.TryBuildQuotesSnapshotResponse(services, "PREF")!.Quotes.Single();
        quote.IsProviderSequence.Should().Be(!alpaca);
        JsonSerializer.SerializeToElement(quote, JsonSerializerOptions.Web)
            .GetProperty("isProviderSequence").GetBoolean().Should().Be(!alpaca);
        quote.LastPrice.Should().Be(25);
        quote.LastTradeTimestamp.Should().BeBefore(quote.Timestamp);
        (quote.Session?.Volume).Should().Be(sameSession ? 1000m : null);
        _stats.TryGet("PREF")!.Volume.Should().Be(1000);
    }

    [Theory]
    [InlineData(1010, 10)]
    [InlineData(1000, 11)]
    [InlineData(1010, 11)]
    public async Task UpdatedMinute_KeepsNewVolumeOrTradeCountWhenEveryPriceIsUnchanged(int volume, int count)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        client.SubscribeTrades(new("PREF"));
        static string Bar(string kind, int size, int trades) => JsonSerializer.Serialize(new
        {
            T = kind,
            S = "PREF",
            t = Time,
            o = 25,
            h = 26,
            l = 24,
            c = 25,
            vw = 25,
            v = size,
            n = trades
        });
        var first = Bar("b", 1000, 10);
        var change = Bar("u", volume, count);
        await client.FrameAsync(first, change, first, change);
        var events = _publisher.PublishedEvents.Where(AggregateRevision.IsStreaming)
            .Select((e, i) => e with { ReceivedAtUtc = Time.AddSeconds(61 + i), ReceivedAtMonotonic = i + 1 }).ToArray();
        events.Should().HaveCount(4);
        events.Select(e => AggregateRevision.From(e).WindowId).Distinct().Should().ContainSingle();
        events.Select(e => AggregateRevision.From(e).RevisionId).Distinct().Should().HaveCount(2);
        await WriteAsync(new StorageOptions { RootPath = _root, Compress = true }, events);
        async Task<AggregateBarPayload> Effective(DateTimeOffset? knownBy)
        {
            var replay = new JsonlReplayer(_root) { EffectiveObservations = true, KnownBy = knownBy };
            return (await ReadAsync(replay)).Should().ContainSingle().Which.Payload.As<AggregateBarPayload>();
        }

        var before = await Effective(events[0].ReceivedAtUtc);
        before.Volume.Should().Be(1000);
        before.TradeCount.Should().Be(10);
        var after = await Effective(null);
        after.Volume.Should().Be(volume);
        after.TradeCount.Should().Be(count);
        after.Vwap.Should().Be(before.Vwap);
    }

    [Fact]
    public async Task RetainedChart_UsesAllEffectiveTradesAndKeepsTheProviderMinuteSeparate()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        client.SubscribeTrades(new("PREF"));
        // Alpaca condition I contributes volume and count but does not set minute prices or VWAP.
        await client.FrameAsync(
            """{"T":"t","S":"PREF","i":122,"x":"N","z":"A","p":26,"s":10,"c":["@","I"],"t":"2026-12-07T14:30:00Z"}""",
            Original,
            """{"T":"b","S":"PREF","o":25,"h":25,"l":25,"c":25,"v":1010,"n":2,"vw":25,"t":"2026-12-07T14:30:00Z"}""");
        var rows = _publisher.PublishedEvents
            .Where(e => e.Payload is Trade or AggregateBarPayload).ToArray();
        await WriteAsync(new StorageOptions { RootPath = _root }, rows);

        var retained = await ReadAsync(new JsonlReplayer(_root));
        var published = retained.Select(e => e.Payload).OfType<AggregateBarPayload>().Single();
        published.Open.Should().Be(25);
        published.Vwap.Should().Be(25);
        retained.Select(e => e.Payload).OfType<Trade>().Single(t => t.Quantity == 10).RawConditions.Should().Contain("I");
        var chart = await new HistoricalDataQueryService(_root).GetBarsAsync(new("PREF", 1));
        var observed = chart.Bars.Should().ContainSingle().Which;
        observed.Open.Should().Be(26);
        observed.Close.Should().Be(25);
        observed.Volume.Should().Be(1010);
        observed.TradeCount.Should().Be(2);
        observed.Vwap.Should().Be(25260m / 1010m);
        published.Volume.Should().Be(1010);
        published.TradeCount.Should().Be(2);
    }

    [Fact]
    public async Task QuoteOnlyHandoff_CannotLabelADelayedPrintOrSessionAsIex()
    {
        await using var delayed = new AlpacaMarketDataClient(_trades, _quotes,
            new AlpacaOptions("fixture", "fixture", "delayed_sip", SubscribeQuotes: true));
        await using var iex = new AlpacaMarketDataClient(_trades, _quotes,
            new AlpacaOptions("fixture", "fixture", "iex", SubscribeQuotes: true));
        await using var services = new ServiceCollection().AddSingleton(_trades)
            .AddSingleton(_quotes).AddSingleton(_stats).BuildServiceProvider();
        const string quote = """{"T":"q","S":"PREF","bp":24.90,"bs":1,"ap":25,"as":1,"t":"2026-12-07T14:30:00Z"}""";
        await ReplayAssetFrameAsync(delayed, $"[{quote},{Original}]");
        var first = LiveDataEndpoints.TryBuildQuotesSnapshotResponse(services, "PREF")!.Quotes.Single();
        first.SequenceNumber.Should().BePositive();
        first.IsProviderSequence.Should().BeFalse();
        first.LastPrice.Should().Be(25);
        first.Session!.Volume.Should().Be(1000);

        await ReplayAssetFrameAsync(iex, "[" + quote.Replace("14:30", "14:45", StringComparison.Ordinal) + "]");
        var changed = LiveDataEndpoints.TryBuildQuotesSnapshotResponse(services, "PREF")!.Quotes.Single();
        changed.Origin!.Feed.Should().Be("iex");
        changed.LastPrice.Should().BeNull();
        changed.LastSize.Should().BeNull();
        changed.LastTradeTimestamp.Should().BeNull();
        changed.Session.Should().BeNull();
        _trades.GetRecentTrades("PREF").Single().Origin!.Feed.Should().Be("delayed_sip");

        await ReplayAssetFrameAsync(iex, "[" + Original.Replace("14:30", "14:45", StringComparison.Ordinal) + "]");
        var matched = LiveDataEndpoints.TryBuildQuotesSnapshotResponse(services, "PREF")!.Quotes.Single();
        matched.LastPrice.Should().Be(25);
        matched.LastSize.Should().Be(1000);
        matched.Session!.Volume.Should().Be(1000);
    }

    [Theory]
    [InlineData(FileNamingConvention.BySymbol)]
    [InlineData(FileNamingConvention.Flat)]
    public async Task RetainedChart_RevisitsClosedTradesWhenChangesCrossTheUtcBoundary(FileNamingConvention layout)
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(
            Original.Replace("14:30:00", "23:59:59", StringComparison.Ordinal),
            Correction.Replace("2026-12-07T14:30:04", "2026-12-08T00:00:01", StringComparison.Ordinal),
            Cancel.Replace("2026-12-07T14:30:05", "2026-12-08T00:00:02", StringComparison.Ordinal));
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        events.Should().HaveCount(3);
        var options = new StorageOptions { RootPath = _root, NamingConvention = layout };
        var day = new DateOnly(2026, 12, 7);
        var query = new HistoricalBarsQuery("PREF", 1, day, day, DataType: "Trade");
        var chart = new HistoricalDataQueryService(_root);

        await WriteAsync(options, events[0], events[0]);
        var before = await chart.GetBarsAsync(query);
        before.Success.Should().BeTrue();
        before.Bars.Should().ContainSingle().Which.Volume.Should().Be(1000);

        await WriteAsync(options, events[1], events[1]);
        var after = await chart.GetBarsAsync(query);
        after.Success.Should().BeTrue();
        var bar = after.Bars.Should().ContainSingle().Which;
        bar.TradeCount.Should().Be(1);
        bar.Volume.Should().Be(800);
        bar.Close.Should().Be(24.75m);
        (bar.Volume * bar.Vwap).Should().Be(19800m);

        await WriteAsync(options, events[2], events[2]);
        var cancelled = await chart.GetBarsAsync(query);
        cancelled.Success.Should().BeTrue();
        cancelled.Bars.Should().BeEmpty();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(6);
    }

    [Fact]
    public async Task RetainedChart_ReplaysCorrectionsAfterRestartAcrossAClosedRange()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction, Cancel,
            Original.Replace("2026-12-07", "2026-12-08", StringComparison.Ordinal)
                .Replace("\"i\":123", "\"i\":128", StringComparison.Ordinal));
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        events.Should().HaveCount(4);
        var options = new StorageOptions { RootPath = _root, NamingConvention = FileNamingConvention.BySymbol };
        var first = new DateOnly(2026, 12, 7);
        var query = new HistoricalBarsQuery("PREF", 1, first, first.AddDays(1), DataType: "Trade");
        async Task<decimal[]> Reopen()
        {
            var chart = await new HistoricalDataQueryService(_root).GetBarsAsync(query);
            chart.Success.Should().BeTrue();
            return chart.Bars.Select(b => b.Volume).ToArray();
        }

        await WriteAsync(options, events[0], events[3]);
        (await Reopen()).Should().Equal(1000m, 1000m);
        await WriteAsync(options, events[1]);
        (await Reopen()).Should().Equal(800m, 1000m);
        await WriteAsync(options, events[2]);
        (await Reopen()).Should().Equal(1000m);
        Directory.GetFiles(_root, "*.chart").Should().BeEmpty();
        Directory.GetFiles(_root, "*.minutes", SearchOption.AllDirectories).Should().BeEmpty();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(4);
    }

    private static MarketEvent LaterPrint(MarketEvent original, int days, decimal price)
    {
        var trade = (Trade)original.Payload;
        var time = trade.Timestamp.AddDays(days);
        var origin = trade.Origin!;
        var later = new Trade(time, trade.Symbol, price, trade.Size, trade.Aggressor, trade.SequenceNumber,
            trade.StreamId, trade.Venue, trade.RawConditions)
        {
            Origin = origin with { TradingDate = origin.TradingDate.AddDays(days) }
        };
        return MarketEvent.Trade(time, trade.Symbol, later, MarketDataSources.Alpaca);
    }

    [Theory]
    [InlineData(false, false, 25, 1000, 1)]
    [InlineData(true, false, 24.75, 800, 2)]
    [InlineData(true, true, 27, 1000, 3)]
    public async Task RetainedChart_StopsAfterTheRequestedEffectiveBarsAreComplete(
        bool correct, bool cancel, decimal close, int volume, int processed)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction, Cancel);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var options = new StorageOptions { RootPath = _root, NamingConvention = FileNamingConvention.Flat };
        var original = events[0];
        await WriteAsync(options, original, LaterPrint(original, 9, 25), LaterPrint(original, 9, 26));
        await File.WriteAllTextAsync(Path.Combine(_root, "PREF_TradeAmendment_2026-12-16.jsonl"), "");
        if (correct)
            await WriteAsync(options, events[1] with { Timestamp = events[1].Timestamp.AddDays(1) });
        if (cancel)
            await WriteAsync(options, events[2] with { Timestamp = events[2].Timestamp.AddDays(1) }, LaterPrint(original, 4, 27));

        var chart = new HistoricalDataQueryService(_root);
        var query = new HistoricalBarsQuery("PREF", 1, MaxBars: 1, DataType: "Trade");
        var first = await chart.GetBarsAsync(query);
        first.Success.Should().BeTrue();
        first.FilesProcessed.Should().Be(processed);
        first.TotalFiles.Should().Be(processed + 2);
        var bar = first.Bars.Should().ContainSingle().Which;
        bar.Close.Should().Be(close);
        bar.Volume.Should().Be(volume);
        bar.TradeCount.Should().Be(1);

        // The same native ID carries two prices nine days later. A request
        // that needs this partition must still report the conflict.
        var larger = await chart.GetBarsAsync(query with { MaxBars = 2 });
        larger.TotalFiles.Should().Be(first.TotalFiles);
        larger.Success.Should().BeFalse();
        larger.Bars.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1440)]
    public async Task RetainedChart_ClosesTheLastBucketAtMidnightAfterAllowingTheNextPartition(int interval)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original.Replace("14:30:00", "23:59:59", StringComparison.Ordinal));
        var first = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        await WriteAsync(new StorageOptions { RootPath = _root }, first,
            LaterPrint(first, 2, 25), LaterPrint(first, 2, 26));
        var chart = await new HistoricalDataQueryService(_root).GetBarsAsync(new("PREF", interval, MaxBars: 1));
        chart.Success.Should().BeTrue();
        chart.Bars.Should().ContainSingle().Which.Close.Should().Be(25);
        chart.FilesProcessed.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedChart_ResumesWhenACancellationAppearsAfterDiscovery(bool mixed)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction, Cancel);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var options = new StorageOptions { RootPath = _root, NamingConvention = FileNamingConvention.Flat };
        var next = LaterPrint(events[0], 1, 27);
        // The envelope for the next session's first execution lands one day
        // after that execution. A later legacy minute cannot close this page.
        await WriteAsync(options, events[0], next with { Timestamp = next.Timestamp.AddDays(1) });
        if (mixed)
        {
            var later = Time.AddDays(1).AddHours(1);
            var legacy = new Trade(later, "PREF", 28, 75, AggressorSide.Unknown, 19);
            await WriteAsync(options, MarketEvent.Trade(later, "PREF", legacy, MarketDataSources.Alpaca));
        }
        var incoming = Path.Combine(_root, "incoming");
        await WriteAsync(options with { RootPath = incoming }, events[1], events[2]);
        var changes = Directory.GetFiles(incoming, "*.jsonl").Single();
        var moved = 0;
        var chart = new HistoricalDataQueryService(_root, null, file =>
        {
            if (Interlocked.Exchange(ref moved, 1) == 0)
                File.Move(changes, Path.Combine(_root, Path.GetFileName(changes)));
            return File.OpenRead(file);
        });
        var page = await chart.GetBarsAsync(new("PREF", 1, MaxBars: 1));
        moved.Should().Be(1);
        page.Success.Should().BeTrue();
        page.Bars.Should().ContainSingle().Which.Close.Should().Be(27);
        page.FilesProcessed.Should().Be(mixed ? 4 : 3);
    }

    [Theory]
    [InlineData("Origin")]
    [InlineData("O\\u0072IgIN")]
    public async Task RetainedChart_CaseInsensitiveOriginStillRequiresAmendmentReplay(string origin)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var options = new StorageOptions { RootPath = _root, NamingConvention = FileNamingConvention.BySymbol };
        await WriteAsync(options, events);
        var path = Directory.GetFiles(Path.Combine(_root, "PREF", "Trade"), "*.jsonl", SearchOption.AllDirectories).Single();
        var json = await File.ReadAllTextAsync(path);
        json.Should().Contain("\"origin\":");
        await File.WriteAllTextAsync(path, json.Replace("\"origin\":", $"\"{origin}\":", StringComparison.Ordinal));
        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new("PREF", 1, DataType: "Trade"));
        result.Success.Should().BeTrue();
        result.Bars.Should().ContainSingle().Which.Volume.Should().Be(800);
        result.FilesProcessed.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedChart_AccountsForFlatAmendmentPartitionsOnce(bool corrupt)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original);
        await WriteAsync(new StorageOptions { RootPath = _root, NamingConvention = FileNamingConvention.Flat },
            _publisher.PublishedEvents.Single(e => e.Payload is Trade));
        var file = "PREF_TradeAmendment_2026-12-07.jsonl";
        await File.WriteAllTextAsync(Path.Combine(_root, file), corrupt ? "[\n" : "");
        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new("PREF", 1));
        result.TotalFiles.Should().Be(2);
        result.Success.Should().Be(!corrupt);
        if (corrupt)
        {
            result.Bars.Should().BeEmpty();
            result.FileFailures.Should().ContainSingle().Which.SourceFile.Should().Be("(trade projection)");
        }
        else
        {
            result.FilesProcessed.Should().Be(2);
            result.Bars.Should().ContainSingle().Which.Volume.Should().Be(1000);
        }
    }

    [Fact]
    public async Task QuoteSnapshot_IdentifiesAProviderSequenceOnBothTheRowAndTheSelectedBook()
    {
        await using var client = AssetClient("stocks");
        client.SubscribeMarketDepth(new("PREF"));
        await using var services = new ServiceCollection().AddSingleton(_trades).AddSingleton(_quotes)
            .AddSingleton(new MarketDepthCollector(_publisher)).BuildServiceProvider();
        client.ProcessTestMessage("""
            [{"ev":"Q","sym":"PREF","bx":1,"bp":24.8,"bs":300,"t":1796653800002,"q":11}]
            """);

        var snapshot = LiveDataEndpoints.TryBuildQuotesSnapshotResponse(services, "PREF", "PREF")!;
        var row = snapshot.Quotes.Should().ContainSingle().Which;
        row.IsProviderSequence.Should().BeTrue();
        row.SequenceNumber.Should().Be(11);
        row.HasAsk.Should().BeFalse();
        snapshot.Detail!.Quote.Quote!.IsProviderSequence.Should().BeTrue();
        snapshot.Detail.Quote.Quote.SequenceNumber.Should().Be(row.SequenceNumber);
    }

    [Fact]
    public async Task RetainedChart_WithConflictingChanges_CannotPublishTheUncorrectedVolume()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var correction = (TradeAmendment)events[1].Payload;
        await WriteAsync(new StorageOptions { RootPath = _root },
            events[0], events[1], events[1] with { Payload = correction with { CorrectedSize = 900 } });

        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("PREF", 1));
        result.Success.Should().BeFalse();
        result.Bars.Should().BeEmpty();
        result.FileFailures.Should().ContainSingle();
    }

    [Fact]
    public async Task RetainedChart_DoesNotSumOverlappingVenueAndConsolidatedFeeds()
    {
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var print = new Trade(at, "PREF", 25, 1000, AggressorSide.Unknown, 123, "ALPACA", "V")
        {
            Origin = new("sip", new DateOnly(2026, 12, 7), "123", "A")
        };
        var venue = print with { Origin = print.Origin with { Feed = "iex" } };
        await WriteAsync(new StorageOptions { RootPath = _root },
            MarketEvent.Trade(at, "PREF", print, MarketDataSources.Alpaca),
            MarketEvent.Trade(at, "PREF", venue, MarketDataSources.Alpaca));

        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("PREF", 1));
        result.Success.Should().BeFalse();
        result.Bars.Should().BeEmpty();
        result.FileFailures.Should().ContainSingle();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(2);
    }

    [Fact]
    public async Task RetainedChart_ProviderHandoffDistinguishesSeparateIntervalsFromOverlappingCoverage()
    {
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var date = new DateOnly(2026, 12, 7);
        var venue = new Trade(at, "PREF", 25, 1000, AggressorSide.Unknown, 71, "ALPACA", "V")
        {
            Origin = new("iex", date, "71", "A")
        };
        var next = at.AddMinutes(1);
        var consolidated = new Trade(next, "PREF", 25.1m, 1500, AggressorSide.Unknown, 93, "POLYGON", "IEX")
        {
            Origin = new("stocks:live", date, "9003", "1")
        };
        await WriteAsync(new StorageOptions { RootPath = _root },
            MarketEvent.Trade(at, "PREF", venue, MarketDataSources.Alpaca),
            MarketEvent.Trade(next, "PREF", consolidated, MarketDataSources.Polygon));

        var chart = new HistoricalDataQueryService(_root);
        var separate = await chart.GetBarsAsync(new HistoricalBarsQuery("PREF", 1));
        separate.Success.Should().BeTrue();
        separate.Bars.Select(bar => bar.Volume).Should().Equal(1000m, 1500m);
        separate.Bars.Select(bar => bar.Source).Should().Equal(MarketDataSources.Alpaca, MarketDataSources.Polygon);

        var combined = await chart.GetBarsAsync(new HistoricalBarsQuery("PREF", 5));
        combined.Success.Should().BeFalse();
        combined.Bars.Should().BeEmpty();
        combined.FileFailures.Should().ContainSingle();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(2);
    }

    [Fact]
    public async Task RetainedChart_AdjacentMixedFileContributesOnlyLateNativeExecutions()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 23, 59, 59, TimeSpan.Zero);
        var native = new Trade(at, "PREF", 25m, 1000, AggressorSide.Unknown, 71, "ALPACA", "V")
        {
            Origin = new("iex", day, "71", "A")
        };
        var legacy = new Trade(at, "PREF", 26m, 50, AggressorSide.Unknown, 72, "ALPACA", "V");
        await WriteAsync(new StorageOptions { RootPath = _root },
            MarketEvent.Trade(at.AddSeconds(2), "PREF", legacy, MarketDataSources.Alpaca),
            MarketEvent.Trade(at.AddSeconds(3), "PREF", native, MarketDataSources.Alpaca));
        var chart = new HistoricalDataQueryService(_root);
        var result = await chart.GetBarsAsync(new("PREF", 1, day, day));
        result.Success.Should().BeTrue();
        result.Bars.Should().ContainSingle().Which.Volume.Should().Be(1000);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(2);
    }

    [Fact]
    public async Task RetainedChart_DatesALateEnvelopeByItsExecutionAndKeepsTheRawReceipt()
    {
        var day = new DateOnly(2026, 12, 7);
        var execution = new DateTimeOffset(2026, 12, 7, 23, 59, 59, TimeSpan.Zero);
        var receipt = execution.AddSeconds(2);
        var trade = new Trade(execution, "PREF", 25m, 1000, AggressorSide.Unknown, 71, "ALPACA", "V")
        {
            Origin = new("iex", day, "71", "A")
        };
        await WriteAsync(new StorageOptions { RootPath = _root },
            MarketEvent.Trade(receipt, "PREF", trade, MarketDataSources.Alpaca));
        var chart = new HistoricalDataQueryService(_root);
        var query = new HistoricalBarsQuery("PREF", 1, day, day);
        var first = await chart.GetBarsAsync(query);
        first.Success.Should().BeTrue();
        first.Bars.Should().ContainSingle().Which.Volume.Should().Be(1000m);
        var second = await chart.GetBarsAsync(query with { From = day.AddDays(1), To = day.AddDays(1) });
        second.Success.Should().BeTrue();
        second.Bars.Should().BeEmpty();
        (await ReadAsync(new JsonlReplayer(_root))).Single().Timestamp.Should().Be(receipt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedChart_EqualAlpacaExecutionTimesKeepOriginalReceiptOrder(bool sameWallClock)
    {
        var date = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        MarketEvent Print(string venue, long id, decimal price, int order)
        {
            var trade = new Trade(at, "PREF", price, 1000, AggressorSide.Unknown, id, "ALPACA", venue)
            {
                Origin = new("sip", date, id.ToString(System.Globalization.CultureInfo.InvariantCulture), "A")
            };
            return MarketEvent.Trade(at, "PREF", trade, MarketDataSources.Alpaca) with
            {
                ReceivedAtUtc = at.AddMilliseconds(sameWallClock ? 1 : order),
                ReceivedAtMonotonic = sameWallClock ? order : 4 - order
            };
        }

        var change = new TradeAmendment(at.AddSeconds(1), "PREF", "sip", date, "N", "A",
            "123", 25, 1000, null, "correction", "127", 24.75m, 800);
        await WriteAsync(new StorageOptions { RootPath = _root },
            Print("V", 2, 26, 2), Print("N", 123, 25, 3), Print("N", 123, 25, 1),
            new MarketEvent(change.Timestamp, "PREF", MarketEventType.TradeAmendment, change,
                Source: MarketDataSources.Alpaca, ReceivedAtUtc: at.AddSeconds(2)));
        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("PREF", 5));
        result.Success.Should().BeTrue();
        var bar = result.Bars.Should().ContainSingle().Which;
        bar.Open.Should().Be(24.75m);
        bar.Close.Should().Be(26m);
        bar.Volume.Should().Be(1800m);
        bar.TradeCount.Should().Be(2);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(4);
    }

    [Fact]
    public async Task RetainedChart_UsesPolygonTickerSequenceBeforeReceiptOrFileOrder()
    {
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        MarketEvent Print(string id, decimal price, long sequence)
        {
            var trade = new Trade(at, "PREF", price, 1, AggressorSide.Unknown, sequence, id, "XASE")
            {
                Origin = new("stocks:live", new DateOnly(2026, 12, 7), id, "A")
            };
            return MarketEvent.Trade(at, "PREF", trade, MarketDataSources.Polygon) with
            {
                ReceivedAtUtc = at.AddMilliseconds(100 - sequence)
            };
        }
        await WriteAsync(new StorageOptions { RootPath = _root },
            Print("1", 25.10m, 93), Print("2", 25m, 71));
        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("PREF", 1));
        result.Success.Should().BeTrue();
        var bar = result.Bars.Should().ContainSingle().Which;
        bar.Open.Should().Be(25m);
        bar.Close.Should().Be(25.10m);
        (await ReadAsync(new JsonlReplayer(_root))).Select(row => ((Trade)row.Payload).SequenceNumber).Should().Equal(93L, 71L);
    }

    [Fact]
    public async Task RetainedChart_ExecutionTimeControlsOverlapEvenIfAnEnvelopeWasStampedLater()
    {
        var at = new DateTimeOffset(2026, 12, 7, 23, 58, 30, TimeSpan.Zero);
        var venue = new Trade(at, "PREF", 25, 1000, AggressorSide.Unknown, 71, "ALPACA", "V")
        {
            Origin = new("iex", new DateOnly(2026, 12, 7), "71", "A")
        };
        var next = new Trade(at.AddMinutes(1), "PREF", 25.1m, 1500, AggressorSide.Unknown, 72, "ALPACA", "V")
        {
            Origin = venue.Origin with { TradeId = "72" }
        };
        var consolidated = new Trade(at, "PREF", 25, 1000, AggressorSide.Unknown, 93, "POLYGON", "IEX")
        {
            Origin = new("stocks:live", new DateOnly(2026, 12, 7), "9003", "1")
        };
        await WriteAsync(new StorageOptions { RootPath = _root },
            MarketEvent.Trade(at, "PREF", venue, MarketDataSources.Alpaca),
            MarketEvent.Trade(next.Timestamp, "PREF", next, MarketDataSources.Alpaca),
            MarketEvent.Trade(at.AddMinutes(2), "PREF", consolidated, MarketDataSources.Polygon));
        var day = new DateOnly(2026, 12, 7);
        var chart = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("PREF", 1, day, day));
        chart.Success.Should().BeFalse();
        chart.Bars.Should().BeEmpty();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(3);
    }

    [Fact]
    public async Task RetainedChart_AnonymousOptionPrintsDeduplicateOnlyTheSameRetainedArrival()
    {
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        const string symbol = "ABCDEF261218C00025000";
        var trade = new Trade(at, symbol, 1.25m, 4, AggressorSide.Unknown, 0, "ALPACA:Options:opra", "N")
        {
            Origin = new("opra", new DateOnly(2026, 12, 7), null, null),
            ArrivalId = "first"
        };
        var original = MarketEvent.Trade(at, symbol, trade, MarketDataSources.Alpaca);
        var second = original with { Payload = trade with { ArrivalId = "second" } };
        await WriteAsync(new StorageOptions { RootPath = _root }, original, second, original);
        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery(symbol, 1));
        result.Success.Should().BeTrue();
        var bar = result.Bars.Should().ContainSingle().Which;
        bar.TradeCount.Should().Be(2);
        bar.Volume.Should().Be(8);
        (await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true })).Should().HaveCount(2);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(3);
    }

    [Fact]
    public async Task RetainedChart_OptionSequenceOnlyRedeliveryIsOnePrintPerSequence()
    {
        const string symbol = "ABCDEF261218C00025000";
        await using var client = AssetClient("options");
        client.SubscribeTrades(new(symbol));
        client.ProcessTestMessage("""
            [{"ev":"T","sym":"O:ABCDEF261218C00025000","x":8,"s":2,"p":1.25,"q":456,"t":1796653800010},
             {"ev":"T","sym":"O:ABCDEF261218C00025000","x":8,"s":2,"p":1.25,"q":457,"t":1796653800010}]
            """);
        var prints = _publisher.PublishedEvents.Where(row => row.Payload is Trade).ToArray();
        prints.Should().HaveCount(2);
        var trade = (Trade)prints[0].Payload;
        var index = new NativeTradeIndex();
        index.Add(MarketDataSources.Polygon, trade).Should().BeTrue();
        index.Add(MarketDataSources.Polygon, trade).Should().BeFalse();
        var origin = trade.Origin!;
        index.Add(MarketDataSources.Polygon, trade with { Origin = origin with { TradeId = "456" } }).Should().BeTrue();
        index.Add(MarketDataSources.Polygon, trade with { ArrivalId = "456" }).Should().BeTrue();
        index.Add(MarketDataSources.Polygon, trade with { Origin = origin with { Feed = "options:delayed" } }).Should().BeTrue();
        index.Add(MarketDataSources.Polygon, trade with { Origin = origin with { Exchange = origin.Exchange! with { Id = 9 } } }).Should().BeTrue();
        index.Add(MarketDataSources.Polygon, trade with { Origin = origin with { TradingDate = origin.TradingDate.AddDays(1) } }).Should().BeTrue();
        await WriteAsync(new StorageOptions { RootPath = _root }, prints[0], prints[1], prints[0]);
        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery(symbol, 1));
        result.Success.Should().BeTrue();
        var bar = result.Bars.Should().ContainSingle().Which;
        bar.TradeCount.Should().Be(2);
        bar.Volume.Should().Be(4);
        (await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true })).Should().HaveCount(2);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(3);
    }

    [Fact]
    public async Task RetainedChart_MixedLegacyAndNativePartitionsCannotReassertTheSameVolume()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original);
        var item = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var legacy = item with { Payload = ((Trade)item.Payload) with { Origin = null } };
        await WriteAsync(new StorageOptions { RootPath = _root, FilePrefix = "legacy" }, legacy);
        var chart = new HistoricalDataQueryService(_root);
        var query = new HistoricalBarsQuery("PREF", 1);
        (await chart.GetBarsAsync(query)).Bars.Should().ContainSingle().Which.Volume.Should().Be(1000m);
        await WriteAsync(new StorageOptions { RootPath = _root }, item);
        var result = await chart.GetBarsAsync(query);
        result.Success.Should().BeFalse();
        result.Bars.Should().BeEmpty();
    }

    [Fact]
    public async Task RetainedChart_DeduplicatesMetadataChangesWithoutAlteringTheEvidence()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original);
        var item = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var print = (Trade)item.Payload;
        var duplicate = item with
        {
            ReceivedAtUtc = item.ReceivedAtUtc.AddSeconds(1),
            Payload = print with { ExactSize = print.Quantity }
        };
        await WriteAsync(new StorageOptions { RootPath = _root }, item, duplicate);
        var chart = await new HistoricalDataQueryService(_root).GetBarsAsync(new("PREF", 1));
        chart.Success.Should().BeTrue();
        chart.Bars.Should().ContainSingle().Which.Volume.Should().Be(1000);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(25, 800, 0)]
    [InlineData(24, 1000, 0)]
    [InlineData(25, 1000, 1)]
    public async Task RetainedChart_ConflictingOriginalExecutionsAreNotRetransmissions(
        int price, int quantity, int seconds)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original);
        var item = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var print = (Trade)item.Payload;
        var other = new Trade(print.Timestamp.AddSeconds(seconds), print.Symbol, price, quantity, print.Aggressor,
            print.SequenceNumber, print.StreamId, print.Venue)
        { Origin = print.Origin, ExactSize = quantity };
        await WriteAsync(new StorageOptions { RootPath = _root }, item, item with { Payload = other });
        var chart = await new HistoricalDataQueryService(_root).GetBarsAsync(new("PREF", 1));
        chart.Success.Should().BeFalse();
        chart.Bars.Should().BeEmpty();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("separate")]
    [InlineData("same")]
    [InlineData("second-feed")]
    public async Task RetainedChart_AnotherCopyCannotRestoreACancelledTrade(string layout)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction, Cancel);
        var rows = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var item = rows.Single(e => e.Payload is Trade);
        var trade = (Trade)item.Payload;
        TradeOrigin? origin = layout == "second-feed" ? trade.Origin! with { Feed = "iex", TradeId = "456" } : null;
        var options = new StorageOptions { RootPath = _root };
        await WriteAsync(options, rows);
        var chart = new HistoricalDataQueryService(_root);
        var query = new HistoricalBarsQuery("PREF", 1);
        var retired = await chart.GetBarsAsync(query);
        retired.Success.Should().BeTrue();
        retired.Bars.Should().BeEmpty();
        var copyOptions = layout == "separate" ? new StorageOptions { RootPath = _root, FilePrefix = "legacy" } : options;
        await WriteAsync(copyOptions, item with { Payload = trade with { Origin = origin } });
        var conflict = await chart.GetBarsAsync(query);
        conflict.Success.Should().BeFalse();
        conflict.Bars.Should().BeEmpty();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(4);
    }

    [Fact]
    public async Task RetainedChart_UsesTheSameCanonicalSymbolAsStorageAndRawQueries()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original);
        var item = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        await WriteAsync(new StorageOptions { RootPath = _root }, item with { CanonicalSymbol = "PREF.A" });
        var chart = new HistoricalDataQueryService(_root);
        var result = await chart.GetBarsAsync(new HistoricalBarsQuery("PREF.A", 1));
        result.Success.Should().BeTrue();
        result.Bars.Should().ContainSingle().Which.Volume.Should().Be(1000m);
        var raw = await chart.QueryAsync(new HistoricalDataQuery("PREF.A"));
        raw.Records.Should().ContainSingle().Which.Symbol.Should().Be("PREF.A");
        (await ReadAsync(new JsonlReplayer(_root))).Should().ContainSingle().Which.Symbol.Should().Be("PREF");
    }

    [Theory]
    [InlineData("1e-42")]
    [InlineData("0.12345678901234567890123456789")]
    [InlineData("1,\"ExactSize\":2")]
    [InlineData("1,\"exactSize\":null")]
    public async Task RetainedChart_AlsoValidatesQuantitiesAfterTheFirstNativePrint(string invalid)
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original);
        var item = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var trade = (Trade)item.Payload;
        await WriteAsync(new StorageOptions { RootPath = _root }, item,
            item with { Payload = trade with { ExactSize = 1000m } });
        var path = Directory.GetFiles(_root, "*.jsonl", SearchOption.AllDirectories).Single();
        var lines = await File.ReadAllLinesAsync(path);
        lines[1].Should().Contain("\"exactSize\":1000");
        lines[1] = lines[1].Replace("\"exactSize\":1000", $"\"exactSize\":{invalid}", StringComparison.Ordinal);
        await File.WriteAllLinesAsync(path, lines);
        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("PREF", 1));
        result.Success.Should().BeFalse();
        result.Bars.Should().BeEmpty();
        result.FileFailures.Should().ContainSingle();
    }
}
