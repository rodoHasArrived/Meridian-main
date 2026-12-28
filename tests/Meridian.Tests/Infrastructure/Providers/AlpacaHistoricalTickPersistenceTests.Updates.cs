using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaHistoricalTickPersistenceTests
{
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
