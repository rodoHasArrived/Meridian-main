using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Columnar;
using Meridian.Storage.Export;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Storage;
using Parquet.Schema;
using Parquet;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class AlpacaHistoricalTickPersistenceTests : IDisposable
{
    private static readonly DateTimeOffset Time = new(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 12, 7);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-ticks-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static MarketEvent Print(string? feed = "iex", string? id = "7", string venue = "V", string? tape = "A",
        decimal price = 25m, long size = 10, byte remainder = 0, long row = 1, DateTimeOffset? at = null,
        string? arrival = null, string condition = "@")
    {
        var trade = new HistoricalTrade("PREF", at ?? Time, venue, price, size, id ?? $"local-{row}", [condition], tape,
            "alpaca", row, id is null ? HistoricalTradeIdSource.RetrievalLocal : HistoricalTradeIdSource.ProviderNative)
        {
            Origin = feed is null ? null : new(feed, Day, id, tape),
            ArrivalId = arrival,
            NanosecondRemainder = remainder
        };
        return new(trade.Timestamp, "PREF", MarketEventType.HistoricalTrade, trade, row, "alpaca");
    }

    private static MarketEvent Quote(string? feed = "iex", byte remainder = 0, DateTimeOffset? at = null,
        bool empty = false, string askVenue = "N", string bidVenue = "V", string[]? conditions = null,
        QuoteSizeUnit unit = QuoteSizeUnit.Shares)
    {
        var quote = new HistoricalQuote("PREF", at ?? Time, askVenue, empty ? 0 : 26, empty ? 0 : 1,
            bidVenue, empty ? 0 : 24, empty ? 0 : 2, conditions, "A", "alpaca", 1)
        { Feed = feed, NanosecondRemainder = remainder, SizeUnit = unit };
        return new(quote.Timestamp, "PREF", MarketEventType.HistoricalQuote, quote, 1, "alpaca");
    }

    [Fact]
    public async Task ContentIdentity_SeparatesLegacyFeedsAndPreservesEveryChangedObservation()
    {
        await using var ledger = new PersistentDedupLedger(_root);
        var observations = new[]
        {
            Print(), Print(venue: "N"), Print(price: 25.01m), Print(size: 20), Print(condition: "F"),
            Print(tape: "B"), Print(remainder: 1), Print(id: "8"), Print("sip"),
            Print(null), Print(null, at: Time.AddSeconds(1)),
            Print(id: null, arrival: "a"), Print(id: null, arrival: "b"),
            Quote(), Quote("sip"), Quote(empty: true), Quote(askVenue: "B"), Quote(bidVenue: "B"),
            Quote(null), Quote(null, at: Time.AddSeconds(1)), Quote(unit: QuoteSizeUnit.RoundLots),
            Quote(conditions: []), Quote(conditions: ["AB"]), Quote(conditions: ["A", "B"]), Quote(remainder: 1)
        };
        observations.Select(ledger.GetIdentity).Should().NotContainNulls().And.OnlyHaveUniqueItems();
        ledger.GetIdentity(Print(row: 3, price: 25.000m, at: Time.ToOffset(TimeSpan.FromHours(-5))))
            .Should().Be(ledger.GetIdentity(Print()));
        foreach (var item in observations)
        {
            var json = JsonSerializer.Serialize(item, MarketDataJsonContext.Default.MarketEvent);
            var copy = JsonSerializer.Deserialize(json, MarketDataJsonContext.Default.MarketEvent)!;
            ledger.GetIdentity(copy).Should().Be(ledger.GetIdentity(item));
        }
    }

    [Fact]
    public async Task PolygonNativeTrade_KeepsThePreviouslyPersistedIdentity()
    {
        var trade = new HistoricalTrade("PREF", Time, "FINRA_TRF", 25, 1, "7", Source: "POLYGON",
            SequenceNumber: 42, ExactSize: 0.75m)
        {
            Origin = new("stocks:rest", Day, "7", "A", new(4, "stocks", "FINRA", null, null, "TRF", null), 12,
                SipNanoseconds: 1796653800000000037)
        };
        var item = new MarketEvent(Time, "PREF", MarketEventType.HistoricalTrade, trade, 42, "POLYGON");
        var existing = Sha256Digest.ComputeUtf8("tick:v1|stocks:rest|20261207|4|12|1:7|1796653800000000037|42|25|1|0.75");
        await using var ledger = new PersistentDedupLedger(_root);
        ledger.GetIdentity(item).Should().EndWith(existing);
        trade.SourceNanosecondRemainder.Should().Be(37);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replay_QuoteWithdrawalsAndTradesFollowSourceNanosecondsAcrossMergePasses(bool compressed)
    {
        var events = Enumerable.Range(1, 18).Reverse().Select(i => i % 2 == 1
            ? Print(id: null, arrival: $"saved-{i}", remainder: (byte)i, row: 19 - i)
            : Quote(remainder: (byte)i, empty: i == 18)).ToArray();
        var options = await WriteAsync(compressed, events);
        var replay = new JsonlReplayer(options.RootPath, sortRunRecordLimit: 1, maxMergeReaders: 2);
        var restored = new List<MarketEvent>();
        await foreach (var item in replay.ReadEventsAsync())
            restored.Add(item);
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        restored.Select(ledger.GetIdentity).Should().Equal(events.Reverse().Select(ledger.GetIdentity));
        restored.Should().OnlyContain(item => item.Timestamp == Time);
        restored[^1].Payload.Should().BeOfType<HistoricalQuote>().Which.Spread.Should().BeNull();
        restored[0].Payload.Should().BeOfType<HistoricalTrade>().Which.ArrivalId.Should().Be("saved-1");
    }

    [Fact]
    public async Task Parquet_EnvelopePreservesTradeUpdateFacilityAndQuoteWithdrawal()
    {
        var observations = new[]
        {
            Updated(Print("sip", venue: "D", remainder: 31), "canceled", " "),
            Quote("sip", remainder: 32, empty: true, conditions: ["Y"])
        };
        await using (var sink = new ParquetStorageSink(new StorageOptions { RootPath = _root }))
            foreach (var item in observations)
                await sink.AppendAsync(item);

        var restored = new List<MarketEvent>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.parquet", SearchOption.AllDirectories))
        {
            await using var stream = File.OpenRead(file);
            await using var reader = await ParquetReader.CreateAsync(stream);
            using var group = reader.OpenRowGroupReader(0);
            var field = reader.Schema.GetDataFields().Single(f => f.Name == "PayloadJson");
            var column = await group.ReadColumnAsync((DataField)field);
            restored.AddRange(((string[])column.Data).Select(row =>
                JsonSerializer.Deserialize(row, MarketDataJsonContext.Default.MarketEvent)!));
        }
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        restored.Select(ledger.GetIdentity).Should().BeEquivalentTo(observations.Select(ledger.GetIdentity));
        var print = restored.Select(e => e.Payload).OfType<HistoricalTrade>().Single();
        print.IsInvalidated.Should().BeTrue();
        print.Origin!.ReportingFacilityCode.Should().Be(" ");
        restored.Select(e => e.Payload).OfType<HistoricalQuote>().Single().Spread.Should().BeNull();
    }

    [Fact]
    public async Task Lean_CollapsesNativeOverlapRetainingSourceNanoseconds()
    {
        var result = await ExportAsync(Print(remainder: 7), Print(row: 123, remainder: 7));
        result.Success.Should().BeTrue(result.Error);
        result.TotalRecords.Should().Be(1);
        using var zip = ZipFile.OpenRead(result.Files.Single().Path);
        using var reader = new StreamReader(zip.Entries.Single().Open());
        (await reader.ReadToEndAsync()).TrimEnd().Should().Be("2026-12-07T14:30:00.000000007Z,25,10");
    }

    [Theory]
    [InlineData("price")]
    [InlineData("clock")]
    [InlineData("feed")]
    [InlineData("unknown-feed")]
    [InlineData("missing-id")]
    [InlineData("missing-venue")]
    [InlineData("missing-tape")]
    public async Task Lean_ConflictsAndOverlapsWithoutSufficientEvidenceDoNotPublish(string ambiguity)
    {
        var other = ambiguity switch
        {
            "price" => Print(price: 25.01m),
            "clock" => Print(remainder: 1),
            "feed" => Print("sip"),
            "unknown-feed" => Print(null),
            "missing-id" => Print(id: null, arrival: "saved"),
            "missing-venue" => Print(venue: ""),
            "missing-tape" => Print(tape: null),
            _ => throw new ArgumentOutOfRangeException(nameof(ambiguity))
        };
        var result = await ExportAsync(other, Print());
        result.Success.Should().BeFalse();
        Directory.EnumerateFiles(_root, "*.zip", SearchOption.AllDirectories).Should().BeEmpty();
    }

    private async Task<StorageOptions> WriteAsync(bool compressed, params MarketEvent[] events)
    {
        var options = new StorageOptions { RootPath = Path.Combine(_root, "raw"), Compress = compressed };
        await using var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options));
        foreach (var item in events)
            await sink.AppendAsync(item);
        await sink.FlushAsync();
        return options;
    }

    private async Task<ExportResult> ExportAsync(params MarketEvent[] events)
    {
        var options = await WriteAsync(false, events);
        return await ExportAsync(options, Time.UtcDateTime.Date, Time.UtcDateTime.Date);
    }

    private Task<ExportResult> ExportAsync(StorageOptions options, DateTime from, DateTime to)
    {
        var profile = ExportProfile.QuantConnectLean;
        return new AnalysisExportService(options).ExportAsync(new ExportRequest
        {
            CustomProfile = profile,
            ProfileId = profile.Id,
            Symbols = ["PREF"],
            EventTypes = ["HistoricalTrade"],
            OutputDirectory = Path.Combine(_root, "lean"),
            StartDate = from,
            EndDate = to,
            ValidateBeforeExport = true
        });
    }

    private static MarketEvent Updated(MarketEvent item, string? update = null, string? facility = null)
    {
        var trade = (HistoricalTrade)item.Payload;
        var origin = trade.Origin! with { ReportingFacilityCode = facility };
        return item with { Payload = trade with { ProviderUpdate = update, Origin = origin } };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TradeUpdates_RawEvidenceSurvivesAndFinancialReadersRestateOnce(bool reverse)
    {
        var sale = Print("sip", size: 1000, remainder: 7) with { ReceivedAtUtc = Time.AddSeconds(1) };
        var wrong = Updated(sale, "incorrect") with { ReceivedAtUtc = Time.AddSeconds(10) };
        var fixedSale = Updated(Print("sip", id: "8", price: 24.75m, size: 800, remainder: 7), "corrected")
            with
        { ReceivedAtUtc = Time.AddSeconds(10) };
        var cancel = Updated(fixedSale, "canceled") with { ReceivedAtUtc = Time.AddSeconds(20) };
        var events = new[] { sale, wrong, fixedSale, wrong, fixedSale, cancel, cancel };
        if (reverse)
            Array.Reverse(events);
        var options = await WriteAsync(reverse, events);

        async Task<List<HistoricalTrade>> Replay(bool effective, int? seconds = null)
        {
            var reader = new JsonlReplayer(options.RootPath, sortRunRecordLimit: 1, maxMergeReaders: 2)
            {
                EffectiveObservations = effective,
                KnownBy = seconds.HasValue ? Time.AddSeconds(seconds.Value) : null
            };
            var result = new List<HistoricalTrade>();
            await foreach (var item in reader.ReadEventsAsync())
                result.Add((HistoricalTrade)item.Payload);
            return result;
        }

        (await Replay(false)).Should().HaveCount(7);
        var original = (await Replay(true, 5)).Should().ContainSingle().Which;
        original.NotionalValue.Should().Be(25000);
        var amended = (await Replay(true, 15)).Should().ContainSingle().Which;
        amended.Quantity.Should().Be(800);
        amended.NotionalValue.Should().Be(19800);
        (await Replay(true)).Should().BeEmpty();
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        events.Select(ledger.GetIdentity).Distinct().Should().HaveCount(4);
    }

    [Fact]
    public async Task CausalReplay_HoldsTheUpdateUntilItsActualReceiptAndKeepsItsSourceInstant()
    {
        var sale = Print() with { ReceivedAtUtc = Time.AddSeconds(1) };
        var quote = Quote(at: Time.AddSeconds(3)) with { ReceivedAtUtc = Time.AddSeconds(5) };
        var cancel = Updated(sale, "canceled") with { ReceivedAtUtc = Time.AddSeconds(20) };
        var options = await WriteAsync(false, cancel, sale, quote);
        var reader = new JsonlReplayer(options.RootPath, sortRunRecordLimit: 1, maxMergeReaders: 2) { OrderByReceipt = true };
        var events = new List<MarketEvent>();
        await foreach (var item in reader.ReadEventsAsync())
            events.Add(item);
        events.Select(e => e.Timestamp).Should().Equal(sale.ReceivedAtUtc, quote.ReceivedAtUtc, cancel.ReceivedAtUtc);
        events[1].Payload.Should().BeOfType<HistoricalQuote>().Which.Timestamp.Should().Be(Time.AddSeconds(3));
        var update = events[2].Payload.Should().BeOfType<HistoricalTrade>().Which;
        update.Timestamp.Should().Be(Time);
        update.IsInvalidated.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lean_CorrectionAcrossOverlapsHonorsFacilityAndFullClock(bool flat)
    {
        var sale = Updated(Print("sip", venue: "D", remainder: 99), facility: "Q");
        var canceled = Updated(sale, "canceled", "Q");
        var otherFacility = Updated(sale, facility: " ");
        var earlier = Updated(Print("sip", id: "9", venue: "D", price: 24.75m, size: 8, remainder: 1),
            "corrected", "N");
        var events = new[] { sale, otherFacility, canceled, earlier, earlier };
        var options = flat ? await WriteFlatAsync(events) : await WriteAsync(false, events);
        var result = await ExportAsync(options, Time.Date, Time.Date);
        result.Success.Should().BeTrue(result.Error);
        result.TotalRecords.Should().Be(2);
        using var zip = ZipFile.OpenRead(result.Files.Single().Path);
        using var reader = new StreamReader(zip.Entries.Single().Open());
        (await reader.ReadLineAsync()).Should().Be("2026-12-07T14:30:00.000000001Z,24.75,8");
        (await reader.ReadLineAsync()).Should().Be("2026-12-07T14:30:00.000000099Z,25,10");
        (await reader.ReadLineAsync()).Should().BeNull();
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        events.Select(ledger.GetIdentity).Distinct().Should().HaveCount(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Utp_WithoutFacilityCanReuseAnIdAcrossExecutionClocks(bool reverse)
    {
        var sale = Print("sip", venue: "D", tape: "C", remainder: 9);
        var later = Print("sip", venue: "D", tape: "C", remainder: 42, price: 24.75m, size: 8);
        var third = Print("sip", venue: "D", tape: "C", at: Time.AddSeconds(1));
        var input = new[] { sale, later, third, later, sale };
        if (reverse)
            Array.Reverse(input);
        var options = await WriteAsync(reverse, input);
        var rows = new List<HistoricalTrade>();
        await foreach (var item in new JsonlReplayer(options.RootPath, sortRunRecordLimit: 1, maxMergeReaders: 2)
        { EffectiveObservations = true }.ReadEventsAsync())
            rows.Add((HistoricalTrade)item.Payload);
        rows.Should().HaveCount(3);
        rows.Select(t => t.NanosecondRemainder).Should().Equal((byte)9, (byte)42, (byte)0);
        rows.Should().OnlyContain(t => t.TradeId == "7" && t.Origin!.ReportingFacilityCode == null);
        rows.Sum(t => t.NotionalValue).Should().Be(698m);
        var result = await ExportAsync(options, Time.Date, Time.Date);
        result.Success.Should().BeTrue(result.Error);
        result.TotalRecords.Should().Be(3);
    }

    [Fact]
    public void Utp_UnscopedClocksCannotOverrideKnownFacilitiesOrMaskConflicts()
    {
        var first = Print("sip", venue: "D", tape: "C");
        var later = Print("sip", venue: "D", tape: "C", at: Time.AddSeconds(1));
        static void Reject(params MarketEvent[] input)
        {
            var index = new HistoricalTradeIndex();
            Action project = () =>
            {
                foreach (var row in input)
                    index.Add(row.Source, (HistoricalTrade)row.Payload, out _);
                index.Verify();
            };
            project.Should().Throw<InvalidDataException>();
        }
        Reject(first, Print("sip", venue: "D", tape: "C", price: 24));
        Reject(first, Updated(first, facility: " "));
        Reject(Updated(first, facility: "Q"), Updated(later, facility: "Q"));
        Reject(first, Updated(later, "canceled"));
        foreach (var status in new[] { "corrected", "incorrect", "canceled" })
        {
            var unlinked = Print("sip", id: null, venue: "D", tape: "C", at: Time.AddSeconds(1), arrival: "unlinked");
            Reject(first, Updated(unlinked, status));
            Reject(first, Updated(unlinked, status, "Q"));
        }
        Reject(Print("sip", tape: "C"), Print("sip", tape: "C", at: Time.AddSeconds(1)));
        Reject(Print("sip", venue: "D"), Print("sip", venue: "D", at: Time.AddSeconds(1)));
    }

    [Fact]
    public async Task Lean_FlatTypedRowsCannotBypassFeedChecks()
    {
        var options = await WriteFlatAsync(Print("iex"), Print("sip"));
        var result = await ExportAsync(options, Time.Date, Time.Date);
        result.Success.Should().BeFalse();
        Directory.EnumerateFiles(_root, "*.zip", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task Lean_TwoUtcFilesCannotHideConflictingExecutionsInOneProviderSession()
    {
        var midnight = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        var options = await WriteAsync(false, Print(at: midnight), Print(at: midnight.AddTicks(-1)));
        var result = await ExportAsync(options, Time.Date, midnight.Date);
        result.Success.Should().BeFalse();
        Directory.EnumerateFiles(_root, "*.zip", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingScope_CannotCollapseIndependentArrivalsOrIncompleteTrfIdentities(bool reverse)
    {
        static HistoricalTrade Trade(MarketEvent item) => (HistoricalTrade)item.Payload;

        void Reject(HistoricalTrade left, HistoricalTrade right)
        {
            var index = new HistoricalTradeIndex();
            index.Add(left.Source, reverse ? right : left, out _).Should().BeTrue();
            index.Add(right.Source, reverse ? left : right, out _).Should().BeTrue();
            Action verify = () => index.Verify();
            verify.Should().Throw<InvalidDataException>();
        }
        Reject(Trade(Print(venue: "")), Trade(Print(venue: "")));
        Reject(Trade(Print(tape: null, arrival: "first")), Trade(Print(tape: null, arrival: "second")));
        Reject(Trade(Print("sip", venue: "D")), Trade(Updated(Print("sip", venue: "D"), facility: "Q")));
        var polygon = new HistoricalTrade("PREF", Time, "FINRA_TRF", 25, 1, "7", Source: "POLYGON")
        { Origin = new("stocks:rest", Day, "7", "A", new(4, "stocks", "FINRA", null, null, "TRF", null)) };
        Reject(polygon, polygon with { Origin = polygon.Origin! with { ReportingFacilityId = 12 } });
    }

    [Fact]
    public void MissingIds_MayBeDisambiguatedByVenueOrArrivalButNeverByRowNumber()
    {
        var index = new HistoricalTradeIndex();
        var unknown = (HistoricalTrade)Print(id: null, arrival: "saved").Payload;
        index.Add("alpaca", unknown, out var first).Should().BeTrue();
        index.Add("alpaca", unknown, out var copy).Should().BeFalse();
        copy.Should().Be(first);
        index.Add("alpaca", (HistoricalTrade)Print(id: null, venue: "N", arrival: "new").Payload, out _).Should().BeTrue();
        index.Add("alpaca", (HistoricalTrade)Print(id: null, remainder: 1, arrival: "later").Payload, out _).Should().BeTrue();
        index.Verify();
    }

    private async Task<StorageOptions> WriteFlatAsync(params MarketEvent[] events)
    {
        var options = new StorageOptions { RootPath = Path.Combine(_root, "raw"), Compress = false };
        var file = new JsonlStoragePolicy(options).GetPath(events[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllLinesAsync(file, events.Select(item =>
            JsonSerializer.Serialize((HistoricalTrade)item.Payload, MarketDataJsonContext.HighPerformanceOptions)));
        return options;
    }
}
