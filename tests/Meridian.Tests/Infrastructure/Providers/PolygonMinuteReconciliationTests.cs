using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.ProviderSdk;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Meridian.Testing;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed class PolygonMinuteReconciliationTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(1796653800000);
    private static readonly DateTimeOffset End = Start.AddMinutes(1);
    private static readonly DateOnly Date = new(2026, 12, 7);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now = _now.AddSeconds(13);
    }

    private static HttpResponseMessage Page(HttpRequestMessage request)
    {
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri!.AbsolutePath.Should().EndWith("/PREF/range/1/minute/2026-12-07/2026-12-07");
        request.RequestUri.Query.Should().Contain("adjusted=false");
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"status":"OK","ticker":"PREF","adjusted":false,"queryCount":1,"resultsCount":1,
                 "results":[{"t":1796653800000,"o":25,"h":26,"l":24,"c":25,"v":1000,"vw":25,"n":10}]}
                """)
        };
    }

    [Theory]
    [InlineData("?cursor=b", true)]
    [InlineData("/v2/aggs/ticker/PREF/range/1/minute/2026-12-07/2026-12-07?adjusted=false&cursor=b", true)]
    [InlineData("/v2/aggs/ticker/PREF/range/1/minute/2026-12-08/2026-12-08?adjusted=false&cursor=b", false)]
    [InlineData("/v2/aggs/ticker/PREF/range/1/minute/2026-12-07/2026-12-08?cursor=b", false)]
    [InlineData("?cursor=b&adjusted=true", false)]
    public async Task ContinuationsMustStayOnTheRequestedRawTradingDate(string next, bool valid)
    {
        using var data = TestArtifactDirectory.Create(nameof(ContinuationsMustStayOnTheRequestedRawTradingDate));
        var storage = new StorageOptions { RootPath = data.RootPath };
        var clock = new Clock(End.AddHours(4));
        var calls = 0;
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            clock.Advance();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    status = "OK",
                    ticker = "PREF",
                    adjusted = false,
                    queryCount = 0,
                    resultsCount = 0,
                    results = Array.Empty<int>(),
                    next_url = ++calls == 1 ? next : null
                }))
            };
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http, timeProvider: clock);
        using var service = new HistoricalBackfillService([provider]) { ObservationClock = clock };
        Task<StreamingReconciliationReceipt> Compare() => service.ReconcilePolygonMinutesAsync(storage, "PREF", Start, End);
        if (!valid)
        {
            await Assert.ThrowsAnyAsync<Meridian.Core.Exceptions.DataProviderException>(Compare);
            calls.Should().Be(1);
            return;
        }
        var report = (await Compare()).Report;
        calls.Should().Be(2);
        report.Minutes.Single().Outcome.Should().Be(MinuteAgreement.NoEligibleActivity);
        report.Acquisition.AggregatePages!.Select(p => p.MinuteRequest!.FinalPage).Should().Equal(false, true);
    }

    [Theory]
    [InlineData("final-limit")]
    [InlineData("wrong-start")]
    [InlineData("no-digest")]
    [InlineData("wrong-population")]
    [InlineData("no-request")]
    public async Task APageWithoutCompleteRawCoverageCannotCertifyAMinute(string fault)
    {
        using var data = TestArtifactDirectory.Create(nameof(APageWithoutCompleteRawCoverageCannotCertifyAMinute));
        var storage = new StorageOptions { RootPath = data.RootPath };
        using var handler = new StubHttpMessageHandler(Page);
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        var (bars, evidence) = await provider.AcquireRawMinutesAsync("PREF", Date);
        var page = evidence.AggregatePages!.Single();
        var modified = fault switch
        {
            "final-limit" => page with { QueryCount = 50_000 },
            "wrong-start" => page with { From = Date.AddDays(-1) },
            "wrong-population" => page with { MinuteRequest = page.MinuteRequest! with { Feed = "iex" } },
            "no-request" => page with { MinuteRequest = null },
            "no-digest" => page,
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var receipt = await StreamingMinuteReconciliation.CompareAndRetainAsync(storage, "PREF", Start, End, false, bars,
            evidence with
            {
                AggregatePages = [modified],
                AdmittedMinuteDigest = fault == "no-digest" ? null : evidence.AdmittedMinuteDigest
            });
        receipt.Report.Minutes.Single().Outcome.Should().Be(MinuteAgreement.CoverageUnknown);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("volume")]
    [InlineData("exact")]
    [InlineData("vwap")]
    [InlineData("count")]
    [InlineData("other-session")]
    [InlineData("adjustments")]
    public async Task AChangedMinuteCannotInheritAnAcquisition(string variant)
    {
        using var data = TestArtifactDirectory.Create(nameof(AChangedMinuteCannotInheritAnAcquisition));
        var storage = new StorageOptions { RootPath = data.RootPath };
        using var handler = new StubHttpMessageHandler(Page);
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        var (bars, evidence) = await provider.AcquireRawMinutesAsync("PREF", Date);
        var original = bars.Single();
        var period = original.AggregateWindow!;
        var altered = variant switch
        {
            "close" => original with { Close = 25.05m },
            "volume" => original with { Volume = 1001 },
            "exact" => original with { ExactVolume = 1000.5m },
            "vwap" => original with { AggregateWindow = period with { Vwap = 25.03m } },
            "count" => original with { AggregateWindow = period with { TradeCount = 11 } },
            "other-session" => original with { AggregateWindow = period with { Session = "overnight" } },
            "adjustments" => original with { AdjustedClose = 25.00m },
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => StreamingMinuteReconciliation.CompareAndRetainAsync(
            storage, "PREF", Start, End, false, [altered], evidence));
        Directory.EnumerateFiles(storage.RootPath, "*.json", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AMinuteWithoutOptionalMeasurementsStillBindsItsWindow(int moveMinutes)
    {
        using var data = TestArtifactDirectory.Create(nameof(AMinuteWithoutOptionalMeasurementsStillBindsItsWindow));
        var storage = new StorageOptions { RootPath = data.RootPath };
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"status":"OK","ticker":"PREF","adjusted":false,"queryCount":1,"resultsCount":1,
                 "results":[{"t":1796653800000,"o":25,"h":26,"l":24,"c":25,"v":1000}]}
                """)
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        var (bars, evidence) = await provider.AcquireRawMinutesAsync("PREF", Date);
        var original = bars.Single();
        var changed = original with
        {
            AggregateWindow = original.AggregateWindow! with { StartUtc = Start.AddMinutes(moveMinutes) }
        };
        Task<StreamingReconciliationReceipt> Compare() => StreamingMinuteReconciliation.CompareAndRetainAsync(
            storage, "PREF", Start, End.AddMinutes(1), false, [changed], evidence);
        if (moveMinutes != 0)
            await Assert.ThrowsAsync<InvalidDataException>(Compare);
        else
            (await Compare()).Report.Minutes.Select(m => m.Outcome).Should().Equal(
                MinuteAgreement.MissingStreamingObservation, MinuteAgreement.NoEligibleActivity);
    }

    [Theory]
    [InlineData(0, MinuteAgreement.CoverageUnknown)]
    [InlineData(59, MinuteAgreement.CoverageUnknown)]
    [InlineData(60, MinuteAgreement.CoverageUnknown)]
    [InlineData(61, MinuteAgreement.Agreed)]
    public async Task ARequestBeforePublicationCannotProveAgreement(int secondsAfterClose, MinuteAgreement expected)
    {
        using var data = TestArtifactDirectory.Create(nameof(ARequestBeforePublicationCannotProveAgreement));
        var storage = new StorageOptions { RootPath = data.RootPath };
        var publisher = new TestMarketEventPublisher();
        var quotes = new QuoteCollector(publisher);
        var trades = new TradeDataCollector(publisher, quotes, new SessionStatsCollector());
        var stream = new PolygonMarketDataClient(publisher, trades, quotes, new PolygonOptions(SubscribeAggregates: true));
        stream.SubscribeAggregates(new SymbolConfig("PREF"));
        stream.ProcessTestMessage("""
            [{"ev":"AM","sym":"PREF","o":25,"h":26,"l":24,"c":25,"v":1000,"vw":25,"s":1796653800000,"e":1796653860000,"n":10}]
            """);
        var publication = publisher.PublishedEvents.Single(AggregateRevision.IsStreaming);
        await using (var sink = new JsonlStorageSink(storage, new JsonlStoragePolicy(storage)))
        {
            await sink.AppendAsync(publication with { ReceivedAtUtc = End.AddMinutes(1) });
            await sink.FlushAsync();
        }

        var at = End.AddSeconds(secondsAfterClose);
        var clock = new Clock(at);
        using var handler = new StubHttpMessageHandler(Page);
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http, timeProvider: clock);
        using var service = new HistoricalBackfillService([provider]) { ObservationClock = clock };
        var receipt = await service.ReconcilePolygonMinutesAsync(storage, "PREF", Start, End);
        var report = await StreamingMinuteReconciliation.ReadAsync(storage, receipt.Digest);
        report.Minutes.Single().Outcome.Should().Be(expected);
        var page = report.Acquisition.AggregatePages!.Single();
        page.MinuteRequest!.SentAtUtc.Should().Be(at);
        page.MinuteRequest.ReceivedAtUtc.Should().Be(at);
        page.MinuteRequest.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        page.From.Should().Be(Date);
        page.To.Should().Be(Date);
    }
}
