using System.IO.Compression;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Integrity;
using Meridian.Core.Config;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.QuantScript.Api;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging.Abstractions;
using Meridian.Storage.Backfill;
using Meridian.Storage.Export;
using Meridian.Storage.Packaging;
using Meridian.Storage;
using Meridian.TestSupport;
using Meridian.Tests.Storage;
using Meridian.Tests.TestHelpers;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    [Theory]
    [InlineData("2026-12-06T21:00:00-05:00", "extended-hours", true, 7)]
    [InlineData("2026-12-07T00:00:00-05:00", "extended-hours", true, 7)]
    [InlineData("2026-12-07T01:30:00-05:00", "extended-hours", true, 7)]
    [InlineData("2026-12-07T19:30:00-05:00", "extended-hours", null, 7)]
    [InlineData("2026-12-07T20:30:00-05:00", "closed", false, null)]
    [InlineData("2026-12-07T21:30:00-05:00", "extended-hours", true, 8)]
    public async Task MarketStatus_PreservesOvernightFlagAndUsesProviderClock(string serverTime, string market,
        bool? overnight, int? day)
    {
        var fields = new Dictionary<string, object> { ["market"] = market, ["serverTime"] = serverTime };
        if (overnight.HasValue)
            fields["overnight"] = overnight.Value;
        var body = JsonSerializer.Serialize(fields);
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.RequestUri!.AbsolutePath.Should().Be("/v1/marketstatus/now");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        var status = await provider.GetEquityMarketStatusAsync();
        status.Market.Should().Be(market);
        status.Overnight.Should().Be(overnight);
        status.EarlyHours.Should().BeNull();
        status.TradingDate.Should().Be(day.HasValue ? new DateOnly(2026, 12, day.Value) : null);
        status.ResponseDigest.Should().Be("sha256:" + Sha256Digest.ComputeUtf8(body));
    }

    [Theory]
    [InlineData("""{"market":"closed","overnight":true}""")]
    [InlineData("""{"market":"extended-hours","overnight":true,"serverTime":"2026-12-07T04:00:00-05:00"}""")]
    [InlineData("""{"market":"extended-hours","serverTime":"2026-12-07T21:30:00.123"}""")]
    [InlineData("""{"market":"extended-hours","overnight":false,"overnight":true}""")]
    public async Task MarketStatus_RejectsContradictionsAndAmbiguousClocks(string body)
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        var fetch = () => provider.GetEquityMarketStatusAsync();
        await fetch.Should().ThrowAsync<Meridian.Core.Exceptions.DataProviderException>();
    }

    [Theory]
    [InlineData(0, MinuteAgreement.NoEligibleActivity)]
    [InlineData(1, MinuteAgreement.CoverageUnknown)]
    [InlineData(2, MinuteAgreement.Agreed)]
    public async Task Reconcile_RequiresEveryPageRowToBeAccountedFor(int count, MinuteAgreement expected)
    {
        var options = new StorageOptions { RootPath = _root };
        var t = (count == 1 ? Time.AddDays(1) : Time).ToUnixTimeMilliseconds();
        if (count == 2)
            await WriteAsync(options, Bars().Take(1).ToArray());
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                status = "OK",
                ticker = "PREF",
                adjusted = false,
                queryCount = count,
                resultsCount = count,
                results = Enumerable.Repeat(new { t, o = 25, h = 25.10m, l = 24.75m, c = 25, v = 1000 }, count)
            }))
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        using var service = new HistoricalBackfillService([provider]);
        var receipt = await service.ReconcilePolygonMinutesAsync(options, "PREF", Time, Time.AddMinutes(1));
        var report = await StreamingMinuteReconciliation.ReadAsync(options, receipt.Digest);
        report.Acquisition.RowsReceived.Should().Be(count);
        report.Acquisition.DuplicateRowsCollapsed.Should().Be(count == 2 ? 1 : 0);
        report.Minutes.Single().Outcome.Should().Be(expected);
    }

    [Theory]
    [InlineData(25.10, 1500, "OK", MinuteAgreement.Revised)]
    [InlineData(25, 1000, "OK", MinuteAgreement.HistoricalMatchesEarlierRevision)]
    [InlineData(25.05, 1200, "OK", MinuteAgreement.Discrepant)]
    [InlineData(25.10, 1500, "DELAYED", MinuteAgreement.CoverageUnknown)]
    public async Task Reconcile_RetainsRevisionAttributionAndDoesNotInventAGap(
        decimal close, int volume, string status, MinuteAgreement expected)
    {
        var options = new StorageOptions { RootPath = _root };
        await WriteAsync(options, Bars());
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.RequestUri!.Query.Should().Contain("adjusted=false");
            var body = JsonSerializer.Serialize(new
            {
                status,
                ticker = "PREF",
                adjusted = false,
                queryCount = 2,
                resultsCount = 2,
                results = new[]
                {
                    new { t = Time.ToUnixTimeMilliseconds(), o = 25m, h = 25.10m, l = 24.75m, c = close, v = volume },
                    new { t = Time.AddMinutes(1).ToUnixTimeMilliseconds(), o = 25m, h = 25.10m, l = 24.75m, c = 25m, v = 500 }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        using var service = new HistoricalBackfillService([provider]);
        var receipt = await service.ReconcilePolygonMinutesAsync(options, "PREF", Time, Time.AddMinutes(3));
        var report = await StreamingMinuteReconciliation.ReadAsync(options, receipt.Digest);
        report.Minutes.Should().HaveCount(3);
        var first = report.Minutes[0];
        first.Outcome.Should().Be(expected);
        first.Publications.Should().HaveCount(3);
        if (expected == MinuteAgreement.Revised)
            first.MatchingRevision.Should().Be(first.CurrentRevision);
        if (expected == MinuteAgreement.HistoricalMatchesEarlierRevision)
            first.MatchingRevision.Should().NotBeNull().And.NotBe(first.CurrentRevision);

        var complete = status == "OK";
        report.Minutes[1].Outcome.Should().Be(complete ? MinuteAgreement.MissingStreamingObservation : MinuteAgreement.CoverageUnknown);
        report.Minutes[2].Outcome.Should().Be(complete ? MinuteAgreement.NoEligibleActivity : MinuteAgreement.CoverageUnknown);
        report.Comparison.Status.Should().NotBe("Agreed");
        report.Acquisition.AggregatePages!.Single().Adjusted.Should().BeFalse();
        var path = Path.Combine(_root, "_status", "streaming-reconciliation", receipt.Digest + ".json");
        await File.AppendAllTextAsync(path, " ");
        var read = () => StreamingMinuteReconciliation.ReadAsync(options, receipt.Digest);
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task StandalonePostgresLoader_DescribesTheV2ArtifactIndependentOfSourceCount(int partitions)
    {
        var storage = new StorageOptions { RootPath = Path.Combine(_root, "inputs"), Compress = false };
        if (partitions > 0)
        {
            var original = Bars()[0];
            await WriteAsync(storage, Enumerable.Range(0, partitions)
                .Select(i => original with { Timestamp = original.Timestamp.AddDays(i) }).ToArray());
        }
        var directory = Path.Combine(_root, "loader");
        var path = await new AnalysisExportService(storage).GenerateStandaloneLoaderAsync(directory, "postgresql");
        (await File.ReadAllTextAsync(path)).Should().Contain("observations.csv").And.NotContain(".jsonl");
        (await File.ReadAllTextAsync(Path.Combine(directory, "create_tables.sql")))
            .Should().Contain("meridian_observation_measurements_v2");
        File.Exists(Path.Combine(directory, "observations.csv")).Should().BeFalse();
    }

    [Theory]
    [InlineData(DatePartition.None)]
    [InlineData(DatePartition.Monthly)]
    [InlineData(DatePartition.Hourly)]
    [InlineData(DatePartition.Daily)]
    public async Task ObservationExports_UseActualUtcDayForSelectionAndLeanBuckets(DatePartition partition)
    {
        var options = new StorageOptions
        {
            RootPath = Path.Combine(_root, "raw"),
            DatePartition = partition,
            Compress = false
        };
        MarketEvent Print(DateTimeOffset at, decimal price, long id) =>
            MarketEvent.Trade(at, "PREF", new Trade(at, "PREF", price, 1, AggressorSide.Unknown, id, "POLYGON", "XASE")
            { ExactSize = 1.250001m }, "POLYGON");
        // Two starts within one physical partition can lie on different UTC days.
        await WriteAsync(options, Print(Time.AddDays(1), 27.16m, 2), Print(Time, 25.82m, 1));
        var service = new AnalysisExportService(options);
        async Task<ExportResult> Export(ExportProfile profile, int extraDay)
        {
            var result = await service.ExportAsync(new ExportRequest
            {
                CustomProfile = profile,
                ProfileId = profile.Id,
                Symbols = ["PREF"],
                EventTypes = ["Trade"],
                OutputDirectory = Path.Combine(_root, $"{profile.Id}-{extraDay}"),
                StartDate = Time.UtcDateTime.Date,
                EndDate = Time.AddDays(extraDay).UtcDateTime.Date,
                ValidateBeforeExport = true
            });
            result.Success.Should().BeTrue(result.Error);
            result.TotalRecords.Should().Be(1 + extraDay);
            return result;
        }
        var sql = await Export(ExportProfile.PostgreSql, 0);
        (await File.ReadAllTextAsync(sql.Files.Single().Path)).Should().Contain("25.82").And.NotContain("27.16");
        var lean = await Export(ExportProfile.QuantConnectLean, 0);
        Path.GetFileName(lean.Files.Single().Path).Should().Be("20261207_trade.zip");
        var both = await Export(ExportProfile.QuantConnectLean, 1);
        both.Files.Should().HaveCount(2);
        foreach (var file in both.Files)
        {
            using var zip = ZipFile.OpenRead(file.Path);
            var entry = zip.Entries.Single();
            using var reader = new StreamReader(entry.Open());
            var line = (await reader.ReadToEndAsync()).TrimEnd();
            line.Should().EndWith(entry.Name == "20261207_trade.csv" ? ",25.82,1.250001" : ",27.16,1.250001");
        }
    }

    [Theory]
    [InlineData(DatePartition.None)]
    [InlineData(DatePartition.Monthly)]
    public async Task Lean_UnsortedSessionsDoNotEvictEarlierNativeIdentities(DatePartition partition)
    {
        var options = new StorageOptions { RootPath = Path.Combine(_root, "raw"), DatePartition = partition, Compress = false };
        MarketEvent Print(DateTimeOffset at) => MarketEvent.Trade(at, "PREF",
            new Trade(at, "PREF", 25m, 1, AggressorSide.Unknown, 123, "ALPACA", "N")
            { Origin = new("sip", DateOnly.FromDateTime(at.UtcDateTime), "123", "A") }, "ALPACA");
        var original = Print(Time);
        await WriteAsync(options, original, Print(Time.AddDays(2)), original with { ReceivedAtUtc = Time.AddDays(3) });
        var profile = ExportProfile.QuantConnectLean;
        var result = await new AnalysisExportService(options).ExportAsync(new ExportRequest
        {
            ProfileId = profile.Id,
            Symbols = ["PREF"],
            EventTypes = ["Trade"],
            OutputDirectory = Path.Combine(_root, "lean"),
            StartDate = Time.UtcDateTime.Date,
            EndDate = Time.AddDays(2).UtcDateTime.Date,
            ValidateBeforeExport = true
        });
        result.Success.Should().BeTrue(result.Error);
        result.Files.Select(f => Path.GetFileName(f.Path)).Should().Equal("20261207_trade.zip", "20261209_trade.zip");
        result.Files.Should().OnlyContain(f => f.RecordCount == 1);
        result.TotalRecords.Should().Be(2);
    }

    private async Task<ExportResult> ExportPostgresAsync(ExportFormat format)
    {
        var options = new StorageOptions { RootPath = _root };
        var bars = Bars();
        var legacy = (AggregateBarPayload)bars[0].Payload;
        await WriteAsync(options, bars[0], bars[1] with
        {
            Payload = legacy with { Volume = 4, ExactVolume = 4.500001m, ExactAccumulatedVolume = 12345.123456m }
        });
        var profile = ExportProfile.PostgreSql;
        profile.Format = format;
        var exported = await new AnalysisExportService(options).ExportAsync(new ExportRequest
        {
            CustomProfile = profile,
            ProfileId = "postgresql",
            Symbols = ["PREF"],
            EventTypes = ["AggregateBar"],
            OutputDirectory = Path.Combine(_root, "export"),
            StartDate = Time.UtcDateTime.Date,
            EndDate = Time.AddDays(1).UtcDateTime.Date,
            ValidateBeforeExport = false
        });
        exported.Success.Should().BeTrue(exported.Error);
        exported.TotalRecords.Should().Be(2);
        return exported;
    }

    [Fact]
    public async Task PostgreSqlProfile_PreservesLegacyAndExactEnvelopes_AndCreatesMatchedLoader()
    {
        var result = await ExportPostgresAsync(ExportFormat.Csv);
        var lines = await File.ReadAllLinesAsync(result.Files.Single().Path);
        lines[0].Should().Be("line_sha256,event_json");
        lines[1].Should().NotContain("exactVolume");
        lines[2].Should().Contain("4.500001").And.Contain("12345.123456");
        var script = await File.ReadAllTextAsync(result.LoaderScriptPath!);
        script.Should().Contain("observations.csv").And.Contain("ON_ERROR_STOP").And.Contain("ON CONFLICT DO NOTHING");
        File.Exists(Path.Combine(_root, "export", "create_tables.sql")).Should().BeTrue();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PostgreSql_EvidenceRowsAreIdempotent_NumericQuantitiesAndReplayStayExact()
    {
        var result = await ExportPostgresAsync(ExportFormat.Sql);
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_LEDGER_CONNECTION_STRING");
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var schema = server.CreateSchemaName("observations");
        var ddl = await File.ReadAllTextAsync(Path.Combine(_root, "export", "create_tables.sql"));
        var inserts = await File.ReadAllTextAsync(result.Files.Single().Path);
        await using var load = new NpgsqlCommand($"CREATE SCHEMA {schema}; SET LOCAL search_path TO {schema};\n{ddl}\n{inserts}\n{inserts}", connection);
        await load.ExecuteNonQueryAsync();
        await using var query = new NpgsqlCommand("""
            SELECT quantity, exact_quantity, exact_accumulated_volume, event_json
            FROM meridian_observation_measurements_v2 JOIN meridian_observation_v2 USING (line_sha256)
            ORDER BY quantity
            """, connection);
        await using var rows = await query.ExecuteReaderAsync();
        (await rows.ReadAsync()).Should().BeTrue();
        rows.GetDecimal(0).Should().Be(4.500001m);
        rows.GetDecimal(1).Should().Be(4.500001m);
        rows.GetDecimal(2).Should().Be(12345.123456m);
        var item = JsonSerializer.Deserialize(rows.GetString(3), MarketDataJsonContext.Default.MarketEvent);
        item!.Payload.As<AggregateBarPayload>().Quantity.Should().Be(4.500001m);
        (await rows.ReadAsync()).Should().BeTrue();
        rows.GetDecimal(0).Should().Be(1000m);
        rows.IsDBNull(1).Should().BeTrue();
        (await rows.ReadAsync()).Should().BeFalse();
        await rows.CloseAsync();
        // Flat legacy timestamps have always been interpreted as UTC at export.
        // A PostgreSQL client in Eastern time must see the same instants.
        await using var times = new NpgsqlCommand("""
            SET LOCAL TIME ZONE 'America/New_York';
            INSERT INTO meridian_observation_v2
            SELECT encode(sha256(convert_to(line, 'UTF8')), 'hex'), line FROM (VALUES
                ('{"timestamp":"2026-12-07T23:59:00","symbol":"UTC"}'),
                ('{"Timestamp":"2026-12-07T18:59:00-05:00","symbol":"OFFSET"}')
            ) AS samples(line);
            SELECT count(*) FROM meridian_observation_measurements_v2
                WHERE symbol IN ('UTC','OFFSET') AND event_time = '2026-12-07T23:59:00Z'::timestamptz;
            """, connection);
        (await times.ExecuteScalarAsync()).Should().Be(2L);
        await using var tamper = new NpgsqlCommand("""
            INSERT INTO meridian_observation_v2 SELECT line_sha256, '{}' FROM meridian_observation_v2
            LIMIT 1 ON CONFLICT DO NOTHING
            """, connection);
        var attempt = async () => await tamper.ExecuteNonQueryAsync();
        (await attempt.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task ExecutionTap_AmendsMarksWithoutGeneratingFillsAndRejectsWithdrawnQuoteReplay()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction, Cancel);
        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        var trigger = new CountingTrigger();
        var tap = new LiveTradingMarketEventTap(cache, new Meridian.Execution.Live.LiveMarketEventHub(), () => [trigger]);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        tap.TryPublish(events[0]);
        cache.GetReferencePrice("PREF").Should().Be(25);
        tap.TryPublish(events[1]);
        cache.GetReferencePrice("PREF").Should().Be(24.75m);
        cache.GetSnapshot("PREF").TradeEvidence!.Single().EventReference.Should().StartWith("amendment:");
        tap.TryPublish(events[2]);
        cache.GetLastTrade("PREF").Should().BeNull();
        cache.GetSnapshot("PREF").TradeEvidence.Should().BeNullOrEmpty();
        trigger.Count.Should().Be(1);
        var early = new LiveTradingMarketEventTap(cache, new Meridian.Execution.Live.LiveMarketEventHub(), () => [trigger]);
        foreach (var item in events.Reverse())
            early.TryPublish(item);
        cache.GetReferencePrice("PREF").Should().BeNull();
        trigger.Count.Should().Be(1);

        var quote = BboQuotePayload.FromUpdate(Time, "PREF", 24, 1, 26, 1, 1) with
        { Origin = new("stocks", QuoteSizeUnit.Shares, null, null, null, null, null, null) };
        var empty = BboQuotePayload.FromUpdate(Time.AddSeconds(1), "PREF", 0, 0, 0, 0, 2) with { Origin = quote.Origin };
        foreach (var item in new[] { quote, empty, quote })
            tap.TryPublish(MarketEvent.BboQuote(item.Timestamp, "PREF", item, "POLYGON"));
        var delayed = quote with { Origin = quote.Origin! with { Feed = "delayed_sip" } };
        tap.TryPublish(MarketEvent.BboQuote(delayed.Timestamp, "PREF", delayed, "ALPACA"));
        tap.TryPublish(MarketEvent.BboQuote(empty.Timestamp, "PREF", delayed with { Timestamp = empty.Timestamp }, "ALPACA"));
        cache.GetReferencePrice("PREF").Should().BeNull();
        trigger.Count.Should().Be(3);

        var fresh = delayed with { Timestamp = empty.Timestamp.AddSeconds(1) };
        tap.TryPublish(MarketEvent.BboQuote(fresh.Timestamp, "PREF", fresh, "ALPACA"));
        tap.TryPublish(MarketEvent.BboQuote(empty.Timestamp, "PREF", empty, "POLYGON"));
        cache.GetReferencePrice("PREF").Should().Be(25);
        trigger.Count.Should().Be(4);
    }

    [Fact]
    public async Task ExecutionTap_HandsStrategiesTheProviderAndSequenceOfTheObservation()
    {
        var hub = new Meridian.Execution.Live.LiveMarketEventHub();
        var tap = new LiveTradingMarketEventTap(new Meridian.Execution.Adapters.LiveMarketDataCache(), hub);
        await using var received = hub.SubscribeAsync(["PREF"]).GetAsyncEnumerator();
        var next = received.MoveNextAsync();

        tap.TryPublish(MarketEvent.Trade(Time, "PREF", new Trade(Time, "PREF", 25m, 100, AggressorSide.Buy, 41), source: "POLYGON"));

        (await next.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        received.Current.Source.Should().Be("POLYGON");
        received.Current.Sequence.Should().Be(41);
    }

    private sealed class AdmissionSwitch : IMarketEventPublisher
    {
        public bool Admitted { get; set; } = true;
        public bool TryPublish(in MarketEvent evt) => Admitted;
    }

    [Fact]
    public void DeniedWithdrawal_RetiresBothExecutableSidesUntilAdmittedRetry()
    {
        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        var trigger = new CountingTrigger();
        var tap = new LiveTradingMarketEventTap(cache, new Meridian.Execution.Live.LiveMarketEventHub(), () => [trigger]);
        var queue = new AdmissionSwitch();
        var publisher = new LiveTradingEngineHostServiceCollectionExtensions.AdmittedMarketEventPublisher(queue, tap, null);
        MarketEvent Quote(long sequence, decimal bid, decimal ask)
        {
            var value = BboQuotePayload.FromUpdate(Time, "PREF", bid, bid > 0 ? 300 : 0, ask, ask > 0 ? 100 : 0, sequence) with
            {
                Origin = new("stocks", QuoteSizeUnit.Shares, null, null, null, null, null, null),
                IsProviderSequence = true
            };
            return MarketEvent.BboQuote(Time, "PREF", value, "POLYGON");
        }

        var bbo = Quote(10, 24.8m, 25.2m);
        publisher.TryPublish(bbo).Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().Be(25);
        queue.Admitted = false;
        publisher.TryPublish(Quote(9, 0, 0)).Should().BeFalse();
        cache.GetReferencePrice("PREF").Should().Be(25, "an older denial cannot withdraw a later admitted quote");

        var withdrawal = Quote(11, 24.9m, 0);
        publisher.TryPublish(withdrawal).Should().BeFalse();
        cache.GetLastQuote("PREF").Should().BeNull();
        cache.GetSnapshot("PREF").QuoteEvidence.Should().BeNullOrEmpty();
        cache.GetReferencePrice("PREF").Should().BeNull();
        queue.Admitted = true;
        publisher.TryPublish(bbo).Should().BeTrue();
        cache.GetLastQuote("PREF").Should().BeNull();
        trigger.Count.Should().Be(1);
        publisher.TryPublish(withdrawal).Should().BeTrue();
        cache.GetLastQuote("PREF")!.HasAsk.Should().BeFalse();
        cache.GetLastQuote("PREF")!.BidPrice.Should().Be(24.9m);
        trigger.Count.Should().Be(2);
        publisher.TryPublish(Quote(12, 24.9m, 25.2m)).Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().Be(25.05m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedAmendment_CannotLeaveOrCreateAnExecutablePrintAndMayBeRetried(bool early)
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction, Cancel);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        var trigger = new CountingTrigger();
        var tap = new LiveTradingMarketEventTap(cache, new Meridian.Execution.Live.LiveMarketEventHub(), () => [trigger]);
        var queue = new AdmissionSwitch();
        var publisher = new LiveTradingEngineHostServiceCollectionExtensions.AdmittedMarketEventPublisher(queue, tap, null);
        if (!early)
        {
            publisher.TryPublish(events[0]);
            cache.GetReferencePrice("PREF").Should().Be(25);
        }
        queue.Admitted = false;
        publisher.TryPublish(events[1]).Should().BeFalse();
        queue.Admitted = true;
        if (early)
            publisher.TryPublish(events[0]);
        cache.GetReferencePrice("PREF").Should().BeNull();
        cache.GetSnapshot("PREF").TradeEvidence.Should().BeNullOrEmpty();
        publisher.TryPublish(events[1]).Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().Be(24.75m);
        queue.Admitted = false;
        publisher.TryPublish(events[2]).Should().BeFalse();
        cache.GetReferencePrice("PREF").Should().BeNull();
        queue.Admitted = true;
        publisher.TryPublish(events[2]).Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().BeNull();
        trigger.Count.Should().Be(early ? 0 : 1);
    }

    private sealed class CountingTrigger : Meridian.Execution.Interfaces.IPaperFillEvaluationTrigger
    {
        public int Count { get; private set; }
        public void EvaluateSymbol(string symbol) => Count++;
    }

    [Fact]
    public async Task InvalidPostgresReexport_PreservesExistingArtifacts()
    {
        var result = await ExportPostgresAsync(ExportFormat.Csv);
        var destination = result.Files.Single().Path;
        var original = await File.ReadAllBytesAsync(destination);
        var directory = Path.GetDirectoryName(destination)!;
        var ddl = Path.Combine(directory, "create_tables.sql");
        await File.AppendAllTextAsync(ddl, "\n-- prior export\n");
        var input = Directory.EnumerateFiles(_root, "*.jsonl", SearchOption.AllDirectories).Single();
        await File.AppendAllTextAsync(input, "{ invalid }\n");
        var exported = await new AnalysisExportService(new StorageOptions { RootPath = _root }).ExportAsync(new ExportRequest
        {
            ProfileId = "postgresql",
            Symbols = ["PREF"],
            EventTypes = ["AggregateBar"],
            OutputDirectory = directory,
            OverwriteExisting = true,
            StartDate = Time.UtcDateTime.Date,
            EndDate = Time.AddDays(1).UtcDateTime.Date,
            ValidateBeforeExport = false
        });
        exported.Success.Should().BeFalse();
        (await File.ReadAllBytesAsync(destination)).Should().Equal(original);
        (await File.ReadAllTextAsync(ddl)).Should().EndWith("-- prior export\n");
        Directory.GetFiles(directory, "*.tmp").Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, 25, MinuteAgreement.Agreed)]
    [InlineData("4.500001", 25, MinuteAgreement.Incomparable)]
    [InlineData("4.500001", 25.25, MinuteAgreement.Discrepant)]
    public async Task Reconciliation_ComparesOnlyObservedFields_AndCannotHideAMismatchedClose(
        string? exact, decimal historicalClose, MinuteAgreement expected)
    {
        var client = Polygon();
        client.SubscribeAggregates(new SymbolConfig("PREF"));
        var quantity = exact is null ? "" : $",\"dv\":\"{exact}\"";
        client.ProcessTestMessage($$"""
            [{"ev":"A","sym":"PREF","o":25,"h":26,"l":24,"c":25,"v":1,"s":1796653800000,"e":1796653801000},
             {"ev":"AM","sym":"PREF","o":25,"h":26,"l":24,"c":25,"v":4,"s":1796653800000,"e":1796653860000{{quantity}}}]
            """);
        var bars = _publisher.PublishedEvents.Where(AggregateRevision.IsStreaming).ToArray();
        bars.Should().HaveCount(2);
        var streaming = (AggregateBarPayload)bars[1].Payload;
        streaming.VwapUnavailable.Should().BeTrue();
        streaming.TradeCountUnavailable.Should().BeTrue();
        var options = new StorageOptions { RootPath = _root };
        await WriteAsync(options, bars);
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                status = "OK",
                ticker = "PREF",
                adjusted = false,
                queryCount = 1,
                resultsCount = 1,
                results = new[] { new { t = Time.ToUnixTimeMilliseconds(), o = 25, h = 26, l = 24, c = historicalClose, v = 4, n = 6, vw = 25 } }
            }))
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        using var service = new HistoricalBackfillService([provider]);
        var receipt = await service.ReconcilePolygonMinutesAsync(options, "PREF", Time, Time.AddMinutes(1));
        var minute = receipt.Report.Minutes.Single();
        minute.Outcome.Should().Be(expected);
        minute.ExactVolumeUnverified.Should().Be(exact is not null);
        minute.TradeCountCompared.Should().BeFalse();
        minute.VwapCompared.Should().BeFalse();
        minute.Publications.Should().ContainSingle();
        client.ProcessTestMessage("""[{"ev":"AM","sym":"PREF","o":25,"h":26,"l":24,"c":25,"v":4,"s":1796653800000,"e":1796653801000}]""");
        _publisher.PublishedEvents.Last().Payload.Should().BeOfType<IntegrityEvent>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lean_UsesEffectiveQuantitiesWhilePortablePackageRetainsRawHistory(bool cancel)
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction);
        if (cancel)
            await client.FrameAsync(Cancel);
        var polygon = Polygon();
        polygon.SubscribeTrades(new SymbolConfig("PREF"));
        polygon.ProcessTestMessage("""[{"ev":"T","sym":"PREF","p":25,"s":1,"ds":"0.500001","t":1796653805078,"i":"3","x":1,"q":1}]""");
        var records = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var source = Path.Combine(_root, "raw");
        var options = new StorageOptions { RootPath = source, Compress = false };
        await WriteAsync(options, records);
        var profile = ExportProfile.QuantConnectLean;
        var exported = await new AnalysisExportService(options).ExportAsync(new ExportRequest
        {
            CustomProfile = profile,
            ProfileId = profile.Id,
            Symbols = ["PREF"],
            EventTypes = ["Trade"],
            OutputDirectory = Path.Combine(_root, "lean"),
            StartDate = Time.UtcDateTime.Date,
            EndDate = Time.AddDays(1).UtcDateTime.Date,
            ValidateBeforeExport = false
        });
        exported.Success.Should().BeTrue(exported.Error);
        exported.TotalRecords.Should().Be(cancel ? 1 : 2);
        using var zip = ZipFile.OpenRead(exported.Files.Single().Path);
        using var reader = new StreamReader(zip.Entries.Single().Open());
        var rows = (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        rows.Should().ContainSingle(line => line.EndsWith(",25,0.500001", StringComparison.Ordinal));
        rows.Any(line => line.EndsWith(",24.75,800", StringComparison.Ordinal)).Should().Be(!cancel);
        rows.Should().NotContain(line => line.EndsWith(",25,1000", StringComparison.Ordinal));

        var package = await new PortableDataPackager(source).CreatePackageAsync(new PackageOptions
        {
            Name = "observations",
            OutputDirectory = _root,
            GenerateImportScripts = true,
            ImportScriptTargets = Enum.GetValues<ImportScriptTarget>(),
            IncludeLoaderScripts = true
        });
        package.Success.Should().BeTrue(package.Error);
        using var raw = ZipFile.OpenRead(package.PackagePath!);
        foreach (var file in Directory.EnumerateFiles(source, "*.jsonl", SearchOption.AllDirectories))
        {
            var path = "data/2026-12-07/" + Path.GetRelativePath(source, file).Replace('\\', '/');
            var entry = raw.GetEntry(path);
            entry.Should().NotBeNull();
            await using var content = entry!.Open();
            await using var copy = new MemoryStream();
            await content.CopyToAsync(copy);
            copy.ToArray().Should().Equal(await File.ReadAllBytesAsync(file));
        }
        var scripts = raw.Entries.Where(e => e.FullName.StartsWith("scripts/", StringComparison.Ordinal)).ToArray();
        scripts.Should().Contain(e => e.Name == "import_spark.py");
        foreach (var script in scripts)
        {
            await using var stream = script.Open();
            var prefix = new byte[3];
            await stream.ReadExactlyAsync(prefix);
            prefix.Should().NotEqual(new byte[] { 0xef, 0xbb, 0xbf }, "interpreters require BOM-free entrypoints");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuantScript_RestatesOnlyTheRequestedUtcDay_AndPreservesFractionalEvidence(bool cancelled)
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original.Replace("14:30:00", "23:59:59", StringComparison.Ordinal),
            Correction.Replace("2026-12-07T14:30:04", "2026-12-08T00:00:01", StringComparison.Ordinal));
        if (cancelled)
            await client.FrameAsync(Cancel.Replace("2026-12-07T14:30:05", "2026-12-08T00:00:02", StringComparison.Ordinal));
        var polygon = Polygon();
        polygon.SubscribeTrades(new SymbolConfig("PREF"));
        polygon.ProcessTestMessage("""[{"ev":"T","sym":"PREF","p":25,"s":1,"ds":"0.500001","t":1796653805078,"i":"3","x":1,"q":1}]""");
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        await WriteAsync(new StorageOptions { RootPath = _root }, [.. events, .. events]);
        var context = new QuantDataContext(new JsonlMarketDataStore(_root), NullLogger<QuantDataContext>.Instance);
        var date = new DateOnly(2026, 12, 7);
        var trades = await context.TradesAsync("PREF", date);
        trades.Should().HaveCount(cancelled ? 1 : 2);
        trades[0].Size.Should().Be(0.500001m);
        trades[0].ExactSize.Should().Be(0.500001m);
        if (!cancelled)
        {
            trades[1].Size.Should().Be(800m);
            trades[1].Price.Should().Be(24.75m);
            trades[1].ExactSize.Should().BeNull();
        }
        (await context.TradesAsync("PREF", date.AddDays(1))).Should().BeEmpty();
    }
}
