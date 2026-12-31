using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.ProviderSdk;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Meridian.Testing;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed class AlpacaMinuteReconciliationTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddMinutes(1);
    private const string First = """{"T":"b","S":"PREF","o":25,"h":26,"l":24,"c":25,"v":1000,"vw":25,"n":10,"t":"2024-01-02T14:30:00Z"}""";
    private const string Revised = """{"T":"u","S":"PREF","o":25,"h":26,"l":24,"c":25.10,"v":1500,"vw":25.05,"n":12,"t":"2024-01-02T14:30:00Z"}""";
    private const string Row = """{"o":25,"h":26,"l":24,"c":25.10,"v":1500,"vw":25.05,"n":12,"t":"2024-01-02T14:30:00Z"}""";

    private sealed class StreamClient(TradeDataCollector trades, QuoteCollector quotes, string feed)
        : AlpacaMarketDataClient(trades, quotes,
            new AlpacaOptions { KeyId = "fixture", SecretKey = "fixture", Feed = feed, SubscribeBars = true })
    {
        public Task FrameAsync(params string[] messages) => HandleMessageAsync($"[{string.Join(',', messages)}]");
    }

    private static Task RetainAsync(StorageOptions options, string feed, params string[] publications) =>
        RetainAfterTransformAsync(options, feed, static item => item, publications);

    private static async Task RetainAfterTransformAsync(StorageOptions options, string feed,
        Func<MarketEvent, MarketEvent> transform, params string[] publications)
    {
        var publisher = new TestMarketEventPublisher();
        var quotes = new QuoteCollector(publisher);
        var trades = new TradeDataCollector(publisher, quotes, new SessionStatsCollector());
        var client = new StreamClient(trades, quotes, feed);
        client.SubscribeTrades(new SymbolConfig("PREF"));
        await client.FrameAsync(publications);
        var bars = publisher.PublishedEvents.Where(AggregateRevision.IsStreaming).ToArray();
        bars.Should().HaveCount(publications.Length);
        await using var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options));
        foreach (var bar in bars)
            await sink.AppendAsync(transform(bar));
        await sink.FlushAsync();
    }

    private static HttpResponseMessage Page(string rows, string? token = null, string symbol = "PREF") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"symbol":"{{symbol}}","bars":[{{rows}}],"next_page_token":{{JsonSerializer.Serialize(token)}}}""")
        };

    [Theory]
    [InlineData("iex", "iex", false, MinuteAgreement.Revised)]
    [InlineData("sip", "sip", false, MinuteAgreement.Revised)]
    [InlineData("delayed_sip", "sip", true, MinuteAgreement.Revised)]
    [InlineData("sip", "iex", false, MinuteAgreement.MissingStreamingObservation)]
    [InlineData("iex", "sip", false, MinuteAgreement.MissingStreamingObservation)]
    [InlineData("sip", "sip", true, MinuteAgreement.MissingStreamingObservation)]
    [InlineData("delayed_sip", "sip", false, MinuteAgreement.MissingStreamingObservation)]
    public async Task Reacquisition_IsRawAndFeedSpecificAndRetainsThePageWalk(
        string live, string historical, bool delayed, MinuteAgreement expected)
    {
        using var data = TestArtifactDirectory.Create(nameof(Reacquisition_IsRawAndFeedSpecificAndRetainsThePageWalk));
        var storage = new StorageOptions { RootPath = data.RootPath };
        await RetainAsync(storage, live, First, Revised);
        var requests = new List<Uri>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            var url = request.RequestUri!;
            url.GetLeftPart(UriPartial.Path).Should().Be("https://data.alpaca.markets/v2/stocks/PREF/bars");
            url.Query.Should().Contain("timeframe=1Min").And.Contain("adjustment=raw").And.Contain("feed=" + historical);
            Uri.UnescapeDataString(url.Query).Should().Contain("start=2024-01-02T14:30:00Z").And.Contain("end=2024-01-02T14:30:59Z");
            requests.Add(url);
            requests.Should().HaveCountLessThan(3);
            return Page(Row, requests.Count == 1 ? "next+/=" : null);
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", historical, "all", httpClient: http);
        using var service = new HistoricalBackfillService([provider]);
        var receipt = await service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End, delayed);
        var report = await StreamingMinuteReconciliation.ReadAsync(storage, receipt.Digest);
        requests.Should().HaveCount(2);
        requests[0].Query.Should().NotContain("page_token");
        requests[1].Query.Should().Contain("page_token=next%2B%2F%3D");
        report.Feed.Should().Be(delayed ? "delayed_sip" : historical);
        report.Acquisition.SourceId.Should().Be("alpaca");
        report.Acquisition.RowsReceived.Should().Be(2);
        report.Acquisition.RowsAdmitted.Should().Be(1);
        report.Acquisition.DuplicateRowsCollapsed.Should().Be(1);
        var pages = report.Acquisition.AggregatePages!;
        pages.Select(p => p.MinuteRequest!.FinalPage).Should().Equal(false, true);
        pages.Select(p => p.MinuteRequest!.Page).Should().Equal(1, 2);
        foreach (var page in pages)
        {
            page.NativeTicker.Should().Be("PREF");
            page.ResponseDigest.Should().StartWith("sha256:");
            page.Adjusted.Should().BeNull();
            page.MinuteRequest!.Feed.Should().Be(historical);
            page.MinuteRequest.FromUtc.Should().Be(Start);
            page.MinuteRequest.ToExclusiveUtc.Should().Be(End);
            page.MinuteRequest.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
            page.MinuteRequest.ReceivedAtUtc.Should().BeOnOrAfter(page.MinuteRequest.SentAtUtc);
        }
        var minute = report.Minutes.Single();
        minute.Outcome.Should().Be(expected);
        minute.Historical!.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        minute.Historical.AggregateWindow!.Feed.Should().Be(historical);
        if (expected == MinuteAgreement.Revised)
        {
            minute.Publications.Should().HaveCount(2);
            minute.CurrentRevision.Should().Be(minute.MatchingRevision).And.NotBeNull();
            minute.TradeCountCompared.Should().BeTrue();
            minute.VwapCompared.Should().BeTrue();
            minute.Historical.Close.Should().Be(25.10m);
            minute.Historical.Volume.Should().Be(1500);
        }
        else
            minute.Publications.Should().BeEmpty();
    }

    [Fact]
    public async Task LateHistoricalMinute_ChangesRecoveryAdviceAndRetainsTheOriginalCoverageDecision()
    {
        using var data = TestArtifactDirectory.Create(nameof(LateHistoricalMinute_ChangesRecoveryAdviceAndRetainsTheOriginalCoverageDecision));
        var storage = new StorageOptions { RootPath = data.RootPath };
        var pages = new Queue<string>(["", Row]);
        using var handler = new StubHttpMessageHandler(_ => Page(pages.Dequeue()));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        using var service = new HistoricalBackfillService([provider]);
        var original = await service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End);
        var later = await service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End);
        later.Digest.Should().NotBe(original.Digest);
        var filled = (await StreamingMinuteReconciliation.ReadAsync(storage, later.Digest)).Minutes.Single();
        filled.Outcome.Should().Be(MinuteAgreement.MissingStreamingObservation);
        filled.Historical!.Volume.Should().Be(1_500);
        filled.RecoveryReason.Should().Be("review-capture-and-backfill-minute");
        var empty = (await StreamingMinuteReconciliation.ReadAsync(storage, original.Digest)).Minutes.Single();
        empty.Outcome.Should().Be(MinuteAgreement.CoverageUnknown);
        empty.RecoveryReason.Should().Be("reacquire-history");
    }

    [Theory]
    [InlineData("same", MinuteAgreement.Agreed)]
    [InlineData("earlier", MinuteAgreement.HistoricalMatchesEarlierRevision)]
    [InlineData("count", MinuteAgreement.Discrepant)]
    [InlineData("vwap", MinuteAgreement.Discrepant)]
    [InlineData("volume", MinuteAgreement.Discrepant)]
    [InlineData("zero-volume", MinuteAgreement.Discrepant)]
    [InlineData("high", MinuteAgreement.Discrepant)]
    [InlineData("no-stream", MinuteAgreement.MissingStreamingObservation)]
    [InlineData("no-history", MinuteAgreement.MissingHistoricalObservation)]
    [InlineData("empty", MinuteAgreement.CoverageUnknown)]
    public async Task Outcomes_RequireMatchingFinancialContentAndEvidence(string variant, MinuteAgreement expected)
    {
        using var data = TestArtifactDirectory.Create(nameof(Outcomes_RequireMatchingFinancialContentAndEvidence));
        var storage = new StorageOptions { RootPath = data.RootPath };
        if (variant == "same")
            await RetainAsync(storage, "iex", Revised);
        else if (variant is not ("no-stream" or "empty"))
            await RetainAsync(storage, "iex", First, Revised);
        var rows = variant switch
        {
            "earlier" => """{"t":"2024-01-02T14:30:00Z","o":25,"h":26,"l":24,"c":25,"v":1000,"n":10,"vw":25}""",
            "count" => Row.Replace("\"n\":12", "\"n\":13", StringComparison.Ordinal),
            "vwap" => Row.Replace("25.05", "25.051", StringComparison.Ordinal),
            "volume" => Row.Replace("1500", "1501", StringComparison.Ordinal),
            "zero-volume" => Row.Replace("1500", "0", StringComparison.Ordinal),
            "high" => Row.Replace("26", "27", StringComparison.Ordinal),
            "no-history" or "empty" => "",
            _ => Row
        };
        using var handler = new StubHttpMessageHandler(_ => Page(rows));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        using var service = new HistoricalBackfillService([provider]);
        var result = await service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End);
        var minute = result.Report.Minutes.Single();
        minute.Outcome.Should().Be(expected);
        if (variant == "zero-volume")
            minute.Historical!.Volume.Should().Be(0);
        if (variant == "earlier")
        {
            minute.CurrentRevision.Should().NotBe(minute.MatchingRevision);
            minute.MatchingRevision.Should().Be(minute.Publications.First().RevisionId);
        }
    }

    [Theory]
    [InlineData("ticker", AlpacaHistoricalRejection.InstrumentMismatch)]
    [InlineData("missing-count", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("missing-vwap", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("missing-volume", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("null-volume", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("non-integer", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("negative-volume", AlpacaHistoricalRejection.InvalidObservation)]
    [InlineData("conflict", AlpacaHistoricalRejection.ConflictingObservation)]
    [InlineData("second", AlpacaHistoricalRejection.OutsideRequestedWindow)]
    [InlineData("end", AlpacaHistoricalRejection.OutsideRequestedWindow)]
    [InlineData("missing-token", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("missing-page", AlpacaHistoricalRejection.IncompletePagination)]
    [InlineData("404", AlpacaHistoricalRejection.PartialResponse)]
    [InlineData("206", AlpacaHistoricalRejection.PartialResponse)]
    public async Task UnverifiableHistory_CannotBecomeAComparison(string fault, AlpacaHistoricalRejection expected)
    {
        var calls = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            calls.Should().BeLessThanOrEqualTo(2);
            return fault switch
            {
                "ticker" => Page(Row, symbol: "OTHER"),
                "missing-count" => Page(Row.Replace(",\"n\":12", "", StringComparison.Ordinal)),
                "missing-vwap" => Page(Row.Replace(",\"vw\":25.05", "", StringComparison.Ordinal)),
                "missing-volume" => Page(Row.Replace(",\"v\":1500", "", StringComparison.Ordinal)),
                "null-volume" => Page(Row.Replace("1500", "null", StringComparison.Ordinal)),
                "non-integer" => Page(Row.Replace("1500", "1500.5", StringComparison.Ordinal)),
                "negative-volume" => Page(Row.Replace("1500", "-1", StringComparison.Ordinal)),
                "conflict" when calls == 2 => Page(Row.Replace("1500", "1501", StringComparison.Ordinal)),
                "missing-page" when calls == 2 => new HttpResponseMessage(HttpStatusCode.NotFound),
                "missing-page" or "conflict" => Page(Row, "continue"),
                "second" => Page(Row.Replace("30:00Z", "30:01Z", StringComparison.Ordinal)),
                "end" => Page(Row.Replace("30:00Z", "31:00Z", StringComparison.Ordinal)),
                "missing-token" => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"symbol":"PREF","bars":[]}""") },
                "404" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "206" => new HttpResponseMessage(HttpStatusCode.PartialContent),
                _ => throw new ArgumentOutOfRangeException(nameof(fault))
            };
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        var failure = await Assert.ThrowsAsync<AlpacaHistoricalAdmissionException>(() =>
            provider.AcquireRawMinutesAsync("PREF", Start, End));
        failure.Rejection.Should().Be(expected);
        calls.Should().Be(fault is "missing-page" or "conflict" ? 2 : 1);
    }

    [Fact]
    public async Task PaginationCycle_IsBoundedAndDoesNotRevealTheCursor()
    {
        var calls = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            (++calls).Should().BeLessThanOrEqualTo(2);
            return Page(Row, "opaque-marker");
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.AcquireRawMinutesAsync("PREF", Start, End));
        error.Message.Should().Contain("pagination").And.NotContain("opaque-marker");
        calls.Should().Be(2);
    }

    [Theory]
    [InlineData("boats", false)]
    [InlineData("overnight", false)]
    [InlineData("otc", false)]
    [InlineData("delayed_sip", true)]
    [InlineData("iex", true)]
    public async Task UnsupportedFeed_DoesNotRequestAnotherPopulation(string feed, bool delayed)
    {
        using var data = TestArtifactDirectory.Create(nameof(UnsupportedFeed_DoesNotRequestAnotherPopulation));
        var storage = new StorageOptions { RootPath = data.RootPath };
        var calls = 0;
        using var handler = new StubHttpMessageHandler(_ => { calls++; return Page(Row); });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", feed, httpClient: http);
        using var service = new HistoricalBackfillService([provider]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End, delayed));
        calls.Should().Be(0);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task InvalidOrUnclosedWindows_StopBeforeAccessAndUseTheAlpacaEveningBoundary()
    {
        var calls = 0;
        using var data = TestArtifactDirectory.Create(nameof(InvalidOrUnclosedWindows_StopBeforeAccessAndUseTheAlpacaEveningBoundary));
        var storage = new StorageOptions { RootPath = data.RootPath };
        using var handler = new StubHttpMessageHandler(_ => { calls++; return Page(""); });
        using var http = new HttpClient(handler);
        var rising = new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero);
        var clock = new Clock(rising.AddMinutes(10));
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", "sip", "raw", 5, 200, http, null, clock);
        using var service = new HistoricalBackfillService([provider]) { ObservationClock = clock };
        await Assert.ThrowsAsync<ArgumentException>(() => provider.AcquireRawMinutesAsync("PREF", rising.AddMinutes(-1), rising.AddMinutes(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.AcquireRawMinutesAsync("PREF", rising, rising.AddMinutes(11)));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.AcquireRawMinutesAsync("PREF", rising.AddSeconds(1), rising.AddMinutes(1)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ReconcileAlpacaMinutesAsync(storage, "PREF", rising, rising.AddMinutes(1), delayedSip: true));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.AcquireRawMinutesAsync("PREF", rising, rising.AddMinutes(1), cancelled.Token));
        calls.Should().Be(0);
        var (_, evidence) = await provider.AcquireRawMinutesAsync("PREF", rising, rising.AddMinutes(1));
        calls.Should().Be(1);
        evidence.AggregatePages!.Single().From.Should().Be(new DateOnly(2026, 12, 8));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("delayed")]
    [InlineData("wrong-feed")]
    [InlineData("wrong-time")]
    [InlineData("too-late")]
    [InlineData("wrong-symbol")]
    [InlineData("wrong-basis")]
    [InlineData("wrong-source")]
    [InlineData("new-close")]
    [InlineData("new-volume")]
    [InlineData("new-count")]
    [InlineData("new-vwap")]
    [InlineData("invented-precision")]
    [InlineData("added-adjustments")]
    public async Task HistoricalPopulationMismatch_IsRejectedBeforeIssuingAReceipt(string variant)
    {
        using var data = TestArtifactDirectory.Create(nameof(HistoricalPopulationMismatch_IsRejectedBeforeIssuingAReceipt));
        var storage = new StorageOptions { RootPath = data.RootPath };
        using var handler = new StubHttpMessageHandler(_ => Page(Row));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        var (bars, evidence) = await provider.AcquireRawMinutesAsync("PREF", Start, End);
        var original = bars.Single();
        var period = original.AggregateWindow!;
        var altered = variant switch
        {
            "partial" => original with { AggregateWindow = period with { IsPartial = true } },
            "delayed" => original with { AggregateWindow = period with { Delayed = true } },
            "wrong-feed" => original with { AggregateWindow = period with { Feed = "sip" } },
            "wrong-time" => original with { AggregateWindow = period with { StartUtc = Start.AddSeconds(1) } },
            "too-late" => original with { AggregateWindow = period with { StartUtc = End } },
            "wrong-symbol" => original with { Symbol = "OTHER" },
            "wrong-basis" => original with { PriceBasis = HistoricalPriceBasis.FullyAdjusted },
            "wrong-source" => original with { Source = "polygon" },
            "new-close" => original with { Close = 25.15m },
            "new-volume" => original with { Volume = 1501 },
            "new-count" => original with { AggregateWindow = period with { TradeCount = 99 } },
            "new-vwap" => original with { AggregateWindow = period with { Vwap = 25.01m } },
            "invented-precision" => original with { ExactVolume = 1500.5m },
            "added-adjustments" => original with { AdjustedClose = 12.55m },
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StreamingMinuteReconciliation.CompareAlpacaAndRetainAsync(storage, "PREF", Start, End, "iex", [altered], evidence));
        Directory.Exists(Path.Combine(data.RootPath, "_status", "streaming-reconciliation")).Should().BeFalse();
    }

    [Theory]
    [InlineData("wrong-symbol")]
    [InlineData("different-native-ticker")]
    [InlineData("wrong-provider")]
    [InlineData("quote-activity")]
    public async Task PublicationMustRepresentTheSameStockTrades(string fault)
    {
        using var data = TestArtifactDirectory.Create(nameof(PublicationMustRepresentTheSameStockTrades));
        var storage = new StorageOptions { RootPath = data.RootPath };
        await RetainAfterTransformAsync(storage, "iex", item =>
        {
            var payload = (AggregateBarPayload)item.Payload;
            if (fault == "different-native-ticker")
                return item with
                {
                    Symbol = "OTHER",
                    CanonicalSymbol = "PREF",
                    CanonicalizationVersion = 1,
                    Payload = payload with { Symbol = "OTHER" }
                };
            var changed = fault switch
            {
                "wrong-symbol" => payload with { Symbol = "OTHER" },
                "wrong-provider" => payload with { Source = "Polygon" },
                "quote-activity" => payload with { QuoteActivity = 1500 },
                _ => throw new ArgumentOutOfRangeException(nameof(fault))
            };
            return item with { Payload = changed };
        }, Revised);
        using var handler = new StubHttpMessageHandler(_ => Page(Row));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        using var service = new HistoricalBackfillService([provider]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End));
        Directory.Exists(Path.Combine(data.RootPath, "_status", "streaming-reconciliation")).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameTicker_CannotMergeRevisionsOfDifferentSecurities(bool different)
    {
        using var data = TestArtifactDirectory.Create(nameof(SameTicker_CannotMergeRevisionsOfDifferentSecurities));
        var storage = new StorageOptions { RootPath = data.RootPath };
        var first = Guid.Parse("f9468ff4-9510-43d6-9b61-0c0c3a45fe4a");
        var other = Guid.Parse("667a66f1-8b3b-47a6-b574-c91b2944b486");
        await RetainAfterTransformAsync(storage, "iex", item => item with
        {
            CanonicalSymbol = "PREF",
            CanonicalizationVersion = 1,
            SecurityId = different && ((AggregateBarPayload)item.Payload).Volume == 1500 ? other : first
        }, First, Revised);
        using var handler = new StubHttpMessageHandler(_ => Page(Row));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        using var service = new HistoricalBackfillService([provider]);
        if (different)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End));
            Directory.Exists(Path.Combine(data.RootPath, "_status", "streaming-reconciliation")).Should().BeFalse();
        }
        else
        {
            var result = await service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End);
            var minute = result.Report.Minutes.Single();
            minute.Outcome.Should().Be(MinuteAgreement.Revised);
            minute.Publications.Should().HaveCount(2);
        }
    }

    [Theory]
    [InlineData(-1, MinuteAgreement.CoverageUnknown)]
    [InlineData(0, MinuteAgreement.Agreed)]
    [InlineData(59, MinuteAgreement.Agreed)]
    [InlineData(60, MinuteAgreement.CoverageUnknown)]
    [InlineData(61, MinuteAgreement.CoverageUnknown)]
    public async Task PublicationMustBeClosedAndPrecedeHistory(int secondsAfterClose, MinuteAgreement expected)
    {
        using var data = TestArtifactDirectory.Create(nameof(PublicationMustBeClosedAndPrecedeHistory));
        var storage = new StorageOptions { RootPath = data.RootPath };
        await RetainAfterTransformAsync(storage, "iex", item =>
            item with { ReceivedAtUtc = End.AddSeconds(secondsAfterClose) }, Revised);
        var clock = new Clock(End.AddMinutes(1));
        using var handler = new StubHttpMessageHandler(_ => Page(Row));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", "iex", "raw", 5, 200, http, null, clock);
        using var service = new HistoricalBackfillService([provider]) { ObservationClock = clock };
        var receipt = await service.ReconcileAlpacaMinutesAsync(storage, "PREF", Start, End);
        receipt.Report.Minutes.Single().Outcome.Should().Be(expected);
    }

    [Theory]
    [InlineData("no-request")]
    [InlineData("no-digest")]
    [InlineData("different-feed")]
    [InlineData("incomplete")]
    [InlineData("future")]
    [InlineData("different-window")]
    [InlineData("wrong-page")]
    [InlineData("adjusted")]
    [InlineData("history-first")]
    public async Task RequestProof_MustBelongToThisFeedRangeAndObservationOrder(string fault)
    {
        using var data = TestArtifactDirectory.Create(nameof(RequestProof_MustBelongToThisFeedRangeAndObservationOrder));
        var storage = new StorageOptions { RootPath = data.RootPath };
        await RetainAsync(storage, "iex", Revised);
        using var handler = new StubHttpMessageHandler(_ => Page(Row));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", httpClient: http);
        var (bars, evidence) = await provider.AcquireRawMinutesAsync("PREF", Start, End);
        var page = evidence.AggregatePages!.Single();
        var request = page.MinuteRequest!;
        var modified = fault switch
        {
            "no-request" => null,
            "no-digest" => request,
            "different-feed" => request with { Feed = "sip" },
            "incomplete" => request with { FinalPage = false },
            "future" => request with { ReceivedAtUtc = DateTimeOffset.MaxValue },
            "different-window" => request with { ToExclusiveUtc = End.AddMinutes(1) },
            "wrong-page" => request with { Page = 2 },
            "adjusted" => request with { PriceBasis = HistoricalPriceBasis.SplitAdjusted },
            "history-first" => request with { SentAtUtc = End, ReceivedAtUtc = End.AddMinutes(1) },
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var receipt = await StreamingMinuteReconciliation.CompareAlpacaAndRetainAsync(storage,
            "PREF", Start, End, "iex", bars, evidence with
            {
                AdmittedMinuteDigest = fault == "no-digest" ? null : evidence.AdmittedMinuteDigest,
                AggregatePages = [page with { MinuteRequest = modified }]
            });
        receipt.Report.Minutes.Single().Outcome.Should().Be(MinuteAgreement.CoverageUnknown);
    }
}
