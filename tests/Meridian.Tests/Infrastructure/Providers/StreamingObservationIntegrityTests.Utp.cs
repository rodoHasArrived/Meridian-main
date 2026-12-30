using System.IO.Compression;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Domain.Events;
using Meridian.QuantScript.Api;
using Meridian.Storage;
using Meridian.Storage.Export;
using Meridian.Storage.Replay;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    // FINRA reports from several UTP sub-markets can share D, tape C and a local ID.
    private const string UtpSale = """{"T":"t","S":"PREF","i":7,"x":"D","z":"C","p":25,"s":100,"c":["@","T"],"t":"2026-12-07T02:00:00.123456781Z"}""";
    private const string UtpLater = """{"T":"t","S":"PREF","i":7,"x":"D","z":"C","p":24.75,"s":80,"c":["@","T","I"],"t":"2026-12-07T02:00:00.654321009Z"}""";
    private const string UtpChange = """{"T":"c","S":"PREF","x":"D","z":"C","oi":7,"op":25,"os":100,"oc":["@","T"],"ci":9,"cp":24.75,"cs":80,"cc":["@","T","I"],"t":"2026-12-07T02:01:00Z"}""";
    private const string UtpCancel = """{"T":"x","S":"PREF","x":"D","z":"C","i":7,"p":25,"s":100,"a":"C","t":"2026-12-07T02:02:00Z"}""";

    private static string WithFacility(string row, string facility) =>
        row.Insert(1, $"\"f\":\"{facility}\",");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RestatedDay_AnExecutionReceivedAfterMidnightAppearsOnlyInItsOwnDay(bool compressed, bool redelivered)
    {
        var before = DateTimeOffset.Parse("2026-12-07T23:59:59.990Z", System.Globalization.CultureInfo.InvariantCulture);
        var after = before.AddMilliseconds(20);
        var date = DateOnly.FromDateTime(before.UtcDateTime);
        var origin = new TradeOrigin("sip", date, "70", "C") { NanosecondRemainder = 81, ReportingFacilityCode = "Q" };
        var print = new Trade(before, "PREF", 25, 100, AggressorSide.Unknown, 70, Venue: "D") { Origin = origin };
        var first = MarketEvent.Trade(after, "PREF", print, MarketDataSources.Alpaca) with { ReceivedAtUtc = after };
        var copy = first with { Timestamp = before, ReceivedAtUtc = after.AddSeconds(1) };
        var next = new Trade(after, "PREF", 26, 40, AggressorSide.Unknown, 71, Venue: "D")
        { Origin = origin with { TradeId = "71", NanosecondRemainder = 82 } };
        var nextItem = MarketEvent.Trade(after, "PREF", next, MarketDataSources.Alpaca) with { ReceivedAtUtc = after };
        var change = new TradeAmendment(after.AddSeconds(2), "PREF", "sip", date, "D", "C", "70",
            25m, 100, ["@"], "correction", "72", 24.75m, 80, ["@"])
        { ReportingFacilityCode = "Q" };
        var notice = new MarketEvent(change.Timestamp, "PREF", MarketEventType.TradeAmendment,
            change, Source: MarketDataSources.Alpaca, ReceivedAtUtc: change.Timestamp);
        var options = new StorageOptions { RootPath = Path.Combine(_root, "archive"), Compress = compressed };
        await WriteAsync(options, redelivered ? [nextItem, first, copy, notice] : [nextItem, first, notice]);

        var raw = await ReadAsync(new JsonlReplayer(options.RootPath));
        raw.Where(e => e.Timestamp == after && e.Payload is Trade t && t.Timestamp == before).Should().ContainSingle();
        var effective = await ReadAsync(new JsonlReplayer(options.RootPath, 1, 2) { EffectiveObservations = true });
        effective.Select(e => e.Timestamp).Should().Equal(before, after);
        var early = await ReadAsync(new JsonlReplayer(options.RootPath)
        { EffectiveObservations = true, KnownBy = before });
        early.Should().BeEmpty();
        var initial = await ReadAsync(new JsonlReplayer(options.RootPath)
        { EffectiveObservations = true, KnownBy = after });
        initial.Select(e => ((Trade)e.Payload).Quantity).Should().Equal(100m, 40m);

        var context = new QuantDataContext(new JsonlMarketDataStore(options.RootPath), NullLogger<QuantDataContext>.Instance);
        (await context.TradesAsync("PREF", date)).Single().Size.Should().Be(80m);
        (await context.TradesAsync("PREF", date.AddDays(1))).Single().Size.Should().Be(40m);

        var service = new AnalysisExportService(options);
        var request = new ExportRequest
        {
            ProfileId = ExportProfile.QuantConnectLean.Id,
            Symbols = ["PREF"],
            EventTypes = ["Trade"],
            OutputDirectory = Path.Combine(_root, "one"),
            StartDate = before.UtcDateTime.Date,
            EndDate = before.UtcDateTime.Date,
            ValidateBeforeExport = true,
            ValidationRules = new ExportValidationRulesRequest { RequireData = true }
        };
        var preview = await service.PreviewAsync(request);
        preview.Error.Should().BeNull();
        preview.TotalRecords.Should().Be(redelivered ? 2 : 1);
        preview.EventTypes.Should().Equal("Trade");
        preview.DateRange!.Start.Should().Be(before.UtcDateTime.Date);
        preview.DateRange.End.Should().Be(before.UtcDateTime.Date);
        var single = await service.ExportAsync(request);
        single.Success.Should().BeTrue(single.Error);
        single.TotalRecords.Should().Be(1);
        Path.GetFileName(single.Files.Single().Path).Should().Be("20261207_trade.zip");

        request.OutputDirectory = Path.Combine(_root, "pair");
        request.EndDate = after.UtcDateTime.Date;
        var pair = await service.ExportAsync(request);
        pair.Success.Should().BeTrue(pair.Error);
        pair.TotalRecords.Should().Be(2);
        pair.Files.Should().HaveCount(2);
        foreach (var file in pair.Files)
        {
            using var zip = ZipFile.OpenRead(file.Path);
            using var reader = new StreamReader(zip.Entries.Single().Open());
            var firstDay = Path.GetFileName(file.Path) == "20261207_trade.zip";
            (await reader.ReadLineAsync()).Should().Be(firstDay
                ? "2026-12-07T23:59:59.990000081Z,24.75,80"
                : "2026-12-08T00:00:00.010000082Z,26,40");
            (await reader.ReadLineAsync()).Should().BeNull();
        }
    }

    [Theory]
    [InlineData("ABC", false)]
    [InlineData("CBA", false)]
    [InlineData("BCA", false)]
    [InlineData("ABC", true)]
    [InlineData("CBA", true)]
    public async Task RestatedDay_CompletesTheFirstReceiptsClockWithoutMovingItBehindATiedTrade(string order, bool utp)
    {
        MarketEvent Copy(char key)
        {
            var id = key == 'B' ? "b" : "a";
            var origin = new TradeOrigin(utp ? "sip" : "iex", new DateOnly(2026, 12, 7), id, "C")
            { NanosecondRemainder = key == 'A' ? null : (byte)81 };
            var print = new Trade(Time, "PREF", key == 'B' ? 26 : 25, 100, AggressorSide.Unknown, 1, Venue: utp ? "D" : "V")
            { Origin = origin };
            return MarketEvent.Trade(Time, "PREF", print, MarketDataSources.Alpaca) with
            { ReceivedAtUtc = Time, ReceivedAtMonotonic = key - 'A' + 1 };
        }
        var day = new RestatedTradeDay<Trade>(new TradeLifecycle(), t => t);
        var inputs = order.Select(Copy).ToArray();
        foreach (var evt in inputs)
            day.Add(evt);
        var rows = day.InExecutionOrder(default).ToArray();
        rows.Select(t => t.Price).Should().Equal(25m, 26m);
        rows.Select(t => t.Origin!.NanosecondRemainder).Should().Equal((byte?)81, (byte?)81);
        await WriteAsync(new StorageOptions { RootPath = _root, Compress = utp }, inputs);
        var tape = await ReadAsync(new JsonlReplayer(_root, 1, 2) { EffectiveObservations = true });
        tape.Select(e => ((Trade)e.Payload).Price).Should().Equal(25m, 26m);
        tape.Select(e => e.ReceivedAtMonotonic).Should().Equal(1L, 2L);
        var causal = await ReadAsync(new JsonlReplayer(_root, 1, 2) { OrderByReceipt = true });
        causal.Select(e => ((Trade)e.Payload).Price).Should().Equal(25m, 26m);
        ((Trade)causal.First().Payload).Origin!.NanosecondRemainder.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestatedDay_PrefersThePreciseExchangeCopyAndKeepsTrueTiesStable(bool legacyFirst)
    {
        MarketEvent Row(string id, byte? ns, string venue = "V")
        {
            var origin = new TradeOrigin(venue == "D" ? "sip" : "iex", new DateOnly(2026, 12, 7), id, "C")
            { NanosecondRemainder = ns };
            var trade = new Trade(Time, "PREF", 25, 100, AggressorSide.Unknown, 7, Venue: venue) { Origin = origin };
            return MarketEvent.Trade(Time, "PREF", trade, MarketDataSources.Alpaca) with
            { ReceivedAtUtc = Time, ReceivedAtMonotonic = 1 };
        }
        var day = new RestatedTradeDay<Trade>(new TradeLifecycle(), t => t);
        day.Add(Row("a", legacyFirst ? null : (byte)82));
        day.Add(Row("b", 81, "D"));
        day.Add(Row("c", 81));
        day.Add(Row("a", legacyFirst ? (byte)82 : null));
        var ordered = day.InExecutionOrder(default).ToArray();
        ordered.Select(t => t.Origin!.TradeId).Should().Equal("b", "c", "a");
        ordered.Select(t => t.Origin!.NanosecondRemainder).Should().Equal((byte?)81, (byte?)81, (byte?)82);
        Action reuse = () => day.Add(Row("a", 83));
        reuse.Should().Throw<InvalidOperationException>();
        var seen = new NativeTradeIndex(verifyDuplicateContent: true);
        foreach (var ns in new byte?[] { null, 82, null })
            seen.Add(MarketDataSources.Alpaca, (Trade)Row("a", ns).Payload);
        Action conflict = () => seen.Add(MarketDataSources.Alpaca, (Trade)Row("a", 83).Payload);
        conflict.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Utp_LegacyKeyStaysStableUntilTheProviderCanDistinguishMoreThanOnePrint()
    {
        var origin = new TradeOrigin("sip", new DateOnly(2026, 12, 7), "7", "C");
        var trade = new Trade(Time, "PREF", 25, 100, AggressorSide.Unknown, 7, Venue: "D") { Origin = origin };
        var old = Sha256Digest.ComputeUtf8(FormattableString.Invariant($"v3|sip|20261207|1:7|C|||D|{Time.UtcTicks}|7|25|100|"));
        trade.NativeIdentity().Should().Be(old);
        (trade with { Origin = origin with { NanosecondRemainder = 0 } }).NativeIdentity().Should().Be(old);
        var precise = trade with { Origin = origin with { NanosecondRemainder = 81 } };
        var adf = trade with { Origin = origin with { ReportingFacilityCode = " " } };
        var trf = trade with { Origin = origin with { ReportingFacilityCode = "Q" } };
        new[] { old, precise.NativeIdentity(), adf.NativeIdentity(), trf.NativeIdentity() }.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Utp_SourceClockDisambiguatesPrintsAcrossReconnectAndDisk(bool reverse)
    {
        var next = UtpSale.Replace("6781Z", "6782Z");
        var input = new[] { UtpSale, next, UtpLater };
        if (reverse)
            Array.Reverse(input);
        await using (var socket = new AlpacaFrameClient(_trades, _quotes))
            await socket.FrameAsync(input);
        await using (var reconnect = new AlpacaFrameClient(_trades, _quotes))
            await reconnect.FrameAsync(input.Reverse().ToArray());
        _publisher.PublishedEvents.Should().NotContain(e => e.Type == MarketEventType.Integrity);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade).ToArray();
        events.Should().HaveCount(3);
        _stats.TryGet("PREF")!.Volume.Should().Be(280m);
        _stats.TryGet("PREF")!.Vwap.Should().Be(6980m / 280m);
        _stats.TryGet("PREF")!.SessionDate.Should().Be(new DateOnly(2026, 12, 7));
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        events.Select(ledger.GetIdentity).Distinct().Should().HaveCount(3);
        var path = Path.Combine(_root, "trades");
        await WriteAsync(new StorageOptions { RootPath = path, Compress = reverse }, [.. events, .. events]);
        var restored = await ReadAsync(new JsonlReplayer(path, sortRunRecordLimit: 1, maxMergeReaders: 2)
        { EffectiveObservations = true });
        var rows = restored.Select(e => e.Payload).OfType<Trade>().ToArray();
        rows.Select(t => t.Origin!.NanosecondRemainder).Should().Equal((byte?)81, (byte?)82, (byte?)9);
        rows.Should().OnlyContain(t => t.Origin!.TradeId == "7" && t.Origin.ReportingFacilityCode == null);
        rows.Sum(t => t.Quantity * t.Price).Should().Be(6980m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Utp_FinancialSeriesCannotPresentWithheldAmbiguousVolumeAsComplete(bool amended)
    {
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        await socket.FrameAsync(UtpSale, UtpLater, UtpSale.Replace("\"i\":7", "\"i\":8"));
        if (amended)
            await socket.FrameAsync(UtpCancel);
        var rows = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var options = new StorageOptions { RootPath = Path.Combine(_root, "raw"), Compress = amended };
        await WriteAsync(options, [.. rows, .. rows]);
        var context = new QuantDataContext(new JsonlMarketDataStore(options.RootPath), NullLogger<QuantDataContext>.Instance);
        var day = DateOnly.FromDateTime(Time.UtcDateTime);
        var export = await new AnalysisExportService(options).ExportAsync(new ExportRequest
        {
            ProfileId = ExportProfile.QuantConnectLean.Id,
            Symbols = ["PREF"],
            EventTypes = ["Trade"],
            OutputDirectory = Path.Combine(_root, "lean"),
            StartDate = Time.UtcDateTime.Date,
            EndDate = Time.UtcDateTime.Date,
            ValidateBeforeExport = true
        });
        if (amended)
        {
            Func<Task> open = () => context.TradesAsync("PREF", day);
            await open.Should().ThrowAsync<InvalidDataException>().WithMessage("*FINRA*");
            export.Success.Should().BeFalse();
            Directory.EnumerateFiles(_root, "*.zip", SearchOption.AllDirectories).Should().BeEmpty();
        }
        else
        {
            export.Success.Should().BeTrue(export.Error);
            export.TotalRecords.Should().Be(3);
            var prints = await context.TradesAsync("PREF", day);
            prints.Sum(t => t.Size).Should().Be(280m);
            prints.Sum(t => t.Size * t.Price).Should().Be(6980m);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Utp_UnqualifiedAmendmentCannotSelectAPrintByItsPriceOrSize(bool early, bool correction)
    {
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        var change = correction ? UtpChange : UtpCancel;
        var other = UtpSale.Replace("\"i\":7", "\"i\":8");
        if (early)
            await socket.FrameAsync(change);
        await socket.FrameAsync(UtpSale, UtpLater, other, change, change);
        var items = _publisher.PublishedEvents;
        items.Should().ContainSingle(e => e.Type == MarketEventType.Integrity);
        items.Should().ContainSingle(e => e.Type == MarketEventType.TradeAmendment);
        _stats.TryGet("PREF")!.Volume.Should().Be(100m);
        var evidence = items.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var lifecycle = new TradeLifecycle();
        var amendment = evidence.Select(e => e.Payload).OfType<TradeAmendment>().Single();
        var prints = evidence.Select(e => e.Payload).OfType<Trade>().ToArray();
        prints.Should().HaveCount(3);
        lifecycle.Add(MarketDataSources.Alpaca, amendment);
        lifecycle.Resolve(MarketDataSources.Alpaca, amendment, prints).Status.Should().Be(TradeDisposition.Unresolved);
        foreach (var print in prints.Where(t => t.Origin!.TradeId == "7"))
            lifecycle.Resolve(MarketDataSources.Alpaca, print).Status.Should().Be(TradeDisposition.Unresolved);

        await WriteAsync(new StorageOptions { RootPath = _root }, evidence);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(4);
        var active = await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true });
        active.Should().ContainSingle().Which.Payload.Should().BeOfType<Trade>().Which.Origin!.TradeId.Should().Be("8");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Utp_AmendmentWithSubMarketOnlyChangesThatFacility(bool early)
    {
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        var adf = WithFacility(UtpSale, " ");
        var trf = WithFacility(UtpSale, "Q");
        var change = WithFacility(UtpChange, "Q");
        var cancel = WithFacility(UtpCancel, " ");
        if (early)
            await socket.FrameAsync(change, cancel);
        await socket.FrameAsync(adf, trf, change, cancel, trf, adf, change, cancel);
        var items = _publisher.PublishedEvents;
        items.Should().NotContain(e => e.Type == MarketEventType.Integrity);
        var evidence = items.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        evidence.Should().HaveCount(4);
        _stats.TryGet("PREF")!.Volume.Should().Be(80m);
        _stats.TryGet("PREF")!.Vwap.Should().Be(24.75m);
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        evidence.Select(ledger.GetIdentity).Distinct().Should().HaveCount(4);
        var path = Path.Combine(_root, "trades");
        await WriteAsync(new StorageOptions { RootPath = path }, evidence);
        var active = await ReadAsync(new JsonlReplayer(path) { EffectiveObservations = true });
        var corrected = active.Should().ContainSingle().Which.Payload.Should().BeOfType<Trade>().Which;
        corrected.Origin!.TradeId.Should().Be("9");
        corrected.Origin.ReportingFacilityCode.Should().Be("Q");
        (corrected.Price * corrected.Quantity).Should().Be(1980m);

        // A later unqualified message cannot identify the child at facility Q.
        var unknown = UtpCancel.Replace("\"i\":7", "\"i\":9").Replace("\"p\":25", "\"p\":24.75").Replace("\"s\":100", "\"s\":80");
        await socket.FrameAsync(unknown);
        _stats.TryGet("PREF").Should().BeNull();
        _publisher.PublishedEvents.Should().ContainSingle(e => e.Type == MarketEventType.Integrity);
    }

    [Fact]
    public async Task Utp_InvalidFacilityAndOverlappingScopeCannotDuplicateVolume()
    {
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        await socket.FrameAsync(WithFacility(UtpSale, "AB"), WithFacility(UtpCancel, ""), UtpSale, WithFacility(UtpSale, "Q"), UtpLater);
        _publisher.PublishedEvents.Count(e => e.Type == MarketEventType.Integrity).Should().Be(3);
        _publisher.PublishedEvents.Should().NotContain(e => e.Type == MarketEventType.TradeAmendment);
        _stats.TryGet("PREF")!.Volume.Should().Be(180m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Utp_PartialFacilityEvidenceAtDistinctInstantsSurvivesInBothOrders(bool reverse)
    {
        var reports = new[] { WithFacility(UtpSale, "Q"), UtpSale.Replace("6781Z", "6782Z") };
        if (reverse)
            Array.Reverse(reports);
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        await socket.FrameAsync(reports);
        _publisher.PublishedEvents.Should().NotContain(e => e.Type == MarketEventType.Integrity);
        _stats.TryGet("PREF")!.Volume.Should().Be(200m);
        var evidence = _publisher.PublishedEvents.Where(e => e.Payload is Trade).ToArray();
        await WriteAsync(new StorageOptions { RootPath = _root }, [.. evidence, .. evidence]);
        foreach (var causal in new[] { false, true })
        {
            var active = await ReadAsync(new JsonlReplayer(_root, 1, 2)
            { EffectiveObservations = !causal, OrderByReceipt = causal });
            active.Should().HaveCount(2);
            active.Select(e => ((Trade)e.Payload).Quantity).Sum().Should().Be(200m);
        }
    }

    [Fact]
    public async Task Utp_SameFacilityAndIdWithTwoExecutionClocksIsAConflict()
    {
        var sale = WithFacility(UtpSale, "Q");
        var conflict = sale.Replace("6781Z", "6782Z");
        await using (var first = new AlpacaFrameClient(_trades, _quotes))
            await first.FrameAsync(sale, conflict, conflict);
        _publisher.PublishedEvents.Should().ContainSingle(e => e.Type == MarketEventType.Integrity);
        await using (var reconnect = new AlpacaFrameClient(_trades, _quotes))
            await reconnect.FrameAsync(conflict);
        _publisher.PublishedEvents.Count(e => e.Type == MarketEventType.Integrity).Should().Be(2);
        _stats.TryGet("PREF")!.Volume.Should().Be(100m);
        var recorded = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var original = (Trade)recorded.Payload;
        var changed = original with { Origin = original.Origin! with { NanosecondRemainder = 82 } };
        await WriteAsync(new StorageOptions { RootPath = _root }, [recorded, recorded with { Payload = changed }]);
        foreach (var causal in new[] { true, false })
        {
            Func<Task> read = () => ReadAsync(new JsonlReplayer(_root, 1, 2)
            { EffectiveObservations = !causal, OrderByReceipt = causal });
            await read.Should().ThrowAsync<InvalidDataException>();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Utp_QualifiedAmendmentOnAnUnqualifiedPrintWarnsOnceInEitherOrder(bool early)
    {
        var cancel = WithFacility(UtpCancel, "Q");
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        if (early)
            await socket.FrameAsync(cancel);
        await socket.FrameAsync(UtpSale, UtpLater, cancel, cancel, UtpSale);
        _publisher.PublishedEvents.Should().ContainSingle(e => e.Type == MarketEventType.Integrity);
        _publisher.PublishedEvents.Should().ContainSingle(e => e.Type == MarketEventType.TradeAmendment);
        _stats.TryGet("PREF").Should().BeNull();
    }

    [Theory]
    [InlineData("LQP", 82, true)]
    [InlineData("LPQ", 82, true)]
    [InlineData("QLP", 82, true)]
    [InlineData("QPL", 82, true)]
    [InlineData("PQL", 82, true)]
    [InlineData("PLQ", 82, true)]
    [InlineData("LQ", 82, false)]
    [InlineData("QL", 82, false)]
    [InlineData("LQP", 81, false)]
    [InlineData("PQL", 81, false)]
    public async Task Utp_RestatedDayCertifiesDistinctClocksOnlyAfterAllFilesAreKnown(
        string order, int qualifiedClock, bool distinct)
    {
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        await socket.FrameAsync(UtpSale);
        var item = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var trade = (Trade)item.Payload;
        var origin = trade.Origin!;
        // L is the old copy of P. Q has the same ID but is facility-qualified.
        var legacy = item with { Payload = trade with { Origin = origin with { NanosecondRemainder = null } } };
        var qualified = item with
        {
            Payload = new Trade(trade.Timestamp, trade.Symbol, 26m, trade.Size, trade.Aggressor,
                trade.SequenceNumber, trade.StreamId, trade.Venue, trade.RawConditions)
            {
                Origin = origin with { ReportingFacilityCode = "Q", NanosecondRemainder = (byte)qualifiedClock }
            }
        };
        var options = new StorageOptions { RootPath = Path.Combine(_root, "raw"), Compress = order[0] == 'Q' };
        var rows = order.Select(key => key switch { 'L' => legacy, 'Q' => qualified, _ => item }).ToArray();
        await WriteAsync(options, rows);
        var day = DateOnly.FromDateTime(item.Timestamp.UtcDateTime);
        var context = new QuantDataContext(new JsonlMarketDataStore(options.RootPath), NullLogger<QuantDataContext>.Instance);
        var export = await new AnalysisExportService(options).ExportAsync(new ExportRequest
        {
            ProfileId = ExportProfile.QuantConnectLean.Id,
            Symbols = ["PREF"],
            EventTypes = ["Trade"],
            OutputDirectory = Path.Combine(_root, "lean"),
            StartDate = item.Timestamp.UtcDateTime.Date,
            EndDate = item.Timestamp.UtcDateTime.Date,
            ValidateBeforeExport = true
        });
        if (!distinct)
        {
            Func<Task> read = () => context.TradesAsync("PREF", day);
            await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*UTP*");
            export.Success.Should().BeFalse();
            Directory.EnumerateFiles(_root, "*.zip", SearchOption.AllDirectories).Should().BeEmpty();
            return;
        }
        var prints = await context.TradesAsync("PREF", day);
        prints.Should().HaveCount(2);
        prints.Sum(t => t.Size).Should().Be(200m);
        prints.Sum(t => t.Price * t.Size).Should().Be(5100m);
        prints.Select(t => t.Price).Should().Equal(25m, 26m);
        prints.Select(t => t.NanosecondRemainder).Should().Equal((byte?)81, (byte?)82);
        export.Success.Should().BeTrue(export.Error);
        export.TotalRecords.Should().Be(2);
        using var zip = ZipFile.OpenRead(export.Files.Single().Path);
        using var reader = new StreamReader(zip.Entries.Single().Open());
        (await reader.ReadLineAsync()).Should().Be("2026-12-07T02:00:00.123456781Z,25,100");
        (await reader.ReadLineAsync()).Should().Be("2026-12-07T02:00:00.123456782Z,26,100");
        (await reader.ReadLineAsync()).Should().BeNull();
        var active = await ReadAsync(new JsonlReplayer(options.RootPath, 1, 2) { EffectiveObservations = true });
        active.Select(e => ((Trade)e.Payload).Origin!.NanosecondRemainder).Should().Equal((byte?)81, (byte?)82);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Utp_LegacyClockCompletesOnlyWithEvidenceKnownAtTheCutoff(bool legacyFirst)
    {
        await using var socket = new AlpacaFrameClient(_trades, _quotes);
        await socket.FrameAsync(UtpSale);
        var row = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var trade = (Trade)row.Payload;
        var old = row with { Payload = trade with { Origin = trade.Origin! with { NanosecondRemainder = null } } };
        var first = (legacyFirst ? old : row) with { ReceivedAtUtc = trade.Timestamp.AddSeconds(1) };
        var second = (legacyFirst ? row : old) with { ReceivedAtUtc = trade.Timestamp.AddSeconds(2) };
        await WriteAsync(new StorageOptions { RootPath = _root, Compress = legacyFirst }, [second, first, second, first]);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(4);
        var restated = await ReadAsync(new JsonlReplayer(_root, 1, 2) { EffectiveObservations = true });
        ((Trade)restated.Single().Payload).Origin!.NanosecondRemainder.Should().Be(81);
        var causal = await ReadAsync(new JsonlReplayer(_root, 1, 2) { OrderByReceipt = true });
        var cutoff = await ReadAsync(new JsonlReplayer(_root, 1, 2)
        { EffectiveObservations = true, KnownBy = first.ReceivedAtUtc });
        foreach (var view in new[] { causal, cutoff })
        {
            var known = view.Should().ContainSingle().Which;
            known.ReceivedAtUtc.Should().Be(first.ReceivedAtUtc);
            ((Trade)known.Payload).Origin!.NanosecondRemainder.Should().Be(legacyFirst ? null : (byte)81);
        }
    }
}
