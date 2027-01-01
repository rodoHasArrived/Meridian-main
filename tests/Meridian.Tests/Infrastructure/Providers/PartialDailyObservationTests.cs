using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Backfill;
using Meridian.Storage.Integrations;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class PartialDailyObservationTests
{
    [Fact]
    public void PolicyCheckpoint_WrappedDateOnlyPoliciesCannotShareDefaultCompositeCoverage()
    {
        using var candles = new Meridian.Infrastructure.Adapters.Finnhub.FinnhubHistoricalDataProvider("sample");
        using var named = new SourcePolicyHistoricalDataProvider("stocks", [candles],
            new() { Market = "US", PinnedSources = ["Finnhub"] });
        using var literal = new SourcePolicyHistoricalDataProvider("stocks", [candles], new() { Market = "US;pinned=Finnhub" });
        using IHistoricalDataProvider first = new CompositeHistoricalDataProvider([named], ownsProviders: false);
        using IHistoricalDataProvider second = new CompositeHistoricalDataProvider([literal], ownsProviders: false);
        var key = HistoricalAcquisitionEvidence.DailyCheckpointFeed(first);
        key.Should().NotBe(first.CoverageFeed).And.NotBe(HistoricalAcquisitionEvidence.DailyCheckpointFeed(second));
        HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(first).Should().Contain(first.CoverageFeed);
    }

    [Fact]
    public void PolicyCheckpoint_PreviousCompositeCanMixFramedRevisionsWithUnframedMarketPins()
    {
        using var sip = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "raw");
        using var candles = new Meridian.Infrastructure.Adapters.Finnhub.FinnhubHistoricalDataProvider("sample");
        using var ordinary = new SourcePolicyHistoricalDataProvider("stocks", [candles],
            new() { Market = "US", PinnedSources = ["Finnhub"] });
        using var reviewed = new SourcePolicyHistoricalDataProvider("instances", [candles],
            new() { PinnedSources = ["source@sha256:" + new string('a', 64)] });
        using var composite = new CompositeHistoricalDataProvider([ordinary, reviewed, sip], ownsProviders: false);
        var prior = string.Concat(composite.Providers.Select(member =>
        {
            var feed = member == ordinary ? "policy:" + ordinary.Policy.Describe()
                : member == reviewed ? reviewed.CoverageFeed : "closed-daily-v1:sip:raw";
            return FormattableString.Invariant($"{member.Name.Length}:{member.Name}{feed.Length}:{feed}");
        }));
        var old = $"closed-daily-v1:{((IHistoricalDataProvider)composite).CoverageFeed}:" +
            Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(prior);
        HistoricalAcquisitionEvidence.DailyCheckpointFeed(composite).Should().NotBe(old);
        HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(composite).Should().Contain(old);
    }

    [Fact]
    public void PolicyCheckpoint_SeparatesFieldsAndPinsEvenWhenDisplayLabelsAgree()
    {
        using var sip = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "raw");
        var pairs = new (HistoricalSourcePolicy Literal, HistoricalSourcePolicy Fields)[]
        {
            (new() { Market = "US;pinned=alpaca" }, new() { Market = "US", PinnedSources = ["alpaca"] }),
            (new() { Market = "US;completeness=complete" }, new() { Market = "US", Completeness = "complete" }),
            (new() { PinnedSources = ["alpaca;completeness=complete"] },
                new() { PinnedSources = ["alpaca"], Completeness = "complete" }),
            (new() { PinnedSources = ["alpaca,polygon"] }, new() { PinnedSources = ["alpaca", "polygon"] })
        };
        foreach (var (literal, fields) in pairs)
        {
            literal.Describe().Should().Be(fields.Describe());
            using var first = new SourcePolicyHistoricalDataProvider("stocks", [sip], literal);
            using var second = new SourcePolicyHistoricalDataProvider("stocks", [sip], fields);
            first.CoverageFeed.Should().NotBe(second.CoverageFeed);
            foreach (var route in new[] { first, second })
            {
                route.CoverageFeed.Should().NotBe("policy:" + literal.Describe());
                HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route)
                    .Should().Contain("policy:" + literal.Describe());
            }
        }
    }

    [Fact]
    public void RevisionPins_KeepBothEarlierSipLabelsAsRefreshEvidenceOnly()
    {
        using var sip = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "raw");
        var policy = new HistoricalSourcePolicy { PinnedSources = ["alpaca", "second@sha256:" + new string('b', 64)] };
        using var route = new SourcePolicyHistoricalDataProvider("stocks", [sip], policy);
        const string firstDigest = "456ead4c6f8960ab7d4bd097ef3ffd4359851d846a263b615ec7021dc1d0a160";
        var original = "policy:" + policy.Describe();
        route.CoverageFeed.Should().StartWith("policy-revision-v1:");
        var earlier = HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route).ToArray();
        var current = HistoricalAcquisitionEvidence.DailyCheckpointFeed(route);
        earlier.Should().BeEquivalentTo(new[]
        {
            original, route.CoverageFeed, $"closed-daily-v1:{original}:{firstDigest}",
            $"closed-daily-v1:{route.CoverageFeed}:{firstDigest}",
            $"closed-daily-v1:{original}:{current.Split(':')[^1]}"
        });
        earlier.Should().NotContain(current);
    }

    // A daily window can remain open beyond the regular close. Dates and times
    // are UTC. Use the vendor's day boundary, including both DST changes.
    [Theory]
    [InlineData("alpaca", "2026-12-08T05:00:00Z", "2026-12-09T05:00:00Z", false)]
    [InlineData("alpaca", "2026-03-08T05:00:00Z", "2026-03-09T04:00:00Z", false)]
    [InlineData("alpaca", "2026-11-01T04:00:00Z", "2026-11-02T05:00:00Z", false)]
    [InlineData("polygon", "2026-07-06T04:00:00Z", "2026-07-07T04:00:00Z", false)]
    [InlineData("polygon", "2026-12-07T02:00:00Z", "2026-12-08T01:00:00Z", false)]
    [InlineData("polygon", "2026-12-07T02:00:00Z", "2026-12-08T01:15:00Z", true)]
    public async Task OnlyARequestAfterTheWindowCanSupplyTheDailyBar(
        string source, string start, string boundary, bool delayed)
    {
        var first = DateTimeOffset.Parse(start, CultureInfo.InvariantCulture);
        var date = DateOnly.FromDateTime(first.UtcDateTime);
        var end = DateTimeOffset.Parse(boundary, CultureInfo.InvariantCulture);
        var clock = new Clock(end.AddTicks(-1));
        var alpaca = source == "alpaca";
        var status = delayed ? "DELAYED" : "OK";
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            // Response headers arrive after the boundary, even for the first request.
            clock.Now = end.AddSeconds(1);
            var bar = new
            {
                t = alpaca ? (object)start : first.ToUnixTimeMilliseconds(),
                o = 25m,
                h = 26m,
                l = 24m,
                c = 25.10m,
                v = 1500,
                vw = 25.01m,
                n = 18
            };
            var json = alpaca
                ? JsonSerializer.Serialize(new { symbol = "AAPL", bars = new[] { bar, bar }, next_page_token = (string?)null })
                : JsonSerializer.Serialize(new { ticker = "AAPL", status, queryCount = 2, resultsCount = 2, adjusted = true, results = new[] { bar, bar } });
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        async Task<HistoricalDailyBarAcquisition> Read()
        {
            using var http = new HttpClient(handler, disposeHandler: false);
            using BaseHistoricalDataProvider provider = alpaca
                ? new AlpacaHistoricalDataProvider("sample", "sample", "iex", "raw", 5, 200, http, null, clock)
                : new PolygonHistoricalDataProvider("sample", http, timeProvider: clock);
            return await HistoricalAcquisitionEvidence.AcquireAsync(provider, "AAPL", date, date);
        }

        var open = await Read();
        var evidence = open.Attestation;
        evidence.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Partial);
        evidence.RowsAdmitted.Should().Be(1);
        evidence.RowsRejected.Should().Be(0);
        evidence.RowsReceived.Should().Be(2);
        evidence.DuplicateRowsCollapsed.Should().Be(1);
        evidence.Gaps.Should().Equal(new HistoricalAcquisitionGap(date, date, "open-daily-window"));
        HistoricalAcquisitionAdmission.Evaluate(HistoricalCompletenessRequirement.RequireComplete,
            HistoricalDataUse.Valuation, evidence, [date]).Admitted.Should().BeFalse();
        HistoricalAcquisitionAdmission.Evaluate(HistoricalCompletenessRequirement.RequireComplete,
            HistoricalDataUse.Valuation, evidence, [date.AddDays(-1)]).Admitted.Should().BeFalse();
        HistoricalSessionCoverage.Of([date], open.Bars).MissingSessions.Should().Equal(date);
        HistoricalAcquisitionAdmission.Evaluate(HistoricalCompletenessRequirement.AllowPartial,
            HistoricalDataUse.Research, evidence, [date]).Admitted.Should().BeTrue();

        clock.Now = end;
        var closed = await Read();
        closed.Attestation.Completeness.Should().Be(alpaca
            ? HistoricalAcquisitionCompleteness.Unattested : HistoricalAcquisitionCompleteness.Complete);
        var provisional = open.Bars.Should().ContainSingle().Which;
        var settled = closed.Bars.Should().ContainSingle().Which;
        settled.Quantity.Should().Be(provisional.Quantity).And.Be(1500m);
        settled.Close.Should().Be(provisional.Close).And.Be(25.10m);
        settled.AggregateWindow!.StartUtc.Should().Be(first);
        settled.AggregateWindow.Delayed.Should().Be(delayed);
        provisional.MeasurementIdentitySuffix().Should().NotBe(settled.MeasurementIdentitySuffix());
        var before = MarketEvent.HistoricalBar(first, "AAPL", provisional, source);
        var after = MarketEvent.HistoricalBar(first, "AAPL", settled, source);
        BackfillBatchRevision.HashRow(before).Should().NotBe(BackfillBatchRevision.HashRow(after));
        HistoricalBarVersions.Select([before]).Should().BeEmpty();
        HistoricalBarVersions.Select([after, before]).Should().Equal(after);
        handler.CallCount.Should().Be(2);
    }

    [Theory]
    [InlineData("sip", "none", "2026-12-30T05:00:00Z", "2026-12-31T05:14:59.9999999Z", true)]
    [InlineData("sip", "none", "2026-12-30T05:00:00Z", "2026-12-31T05:15:00Z", false)]
    [InlineData("sip", "max", "2026-12-30T05:00:00Z", "2026-12-31T05:01:00Z", true)]
    [InlineData("sip", "bounded", "2026-12-30T05:00:00Z", "2026-12-31T05:00:00Z", false)]
    [InlineData("iex", "none", "2026-12-30T05:00:00Z", "2026-12-31T05:00:00Z", false)]
    [InlineData("sip", "none", "2026-03-08T05:00:00Z", "2026-03-09T04:14:59Z", true)]
    [InlineData("sip", "none", "2026-03-08T05:00:00Z", "2026-03-09T04:15:00Z", false)]
    [InlineData("sip", "none", "2026-11-01T04:00:00Z", "2026-11-02T05:14:59Z", true)]
    [InlineData("sip", "none", "2026-11-01T04:00:00Z", "2026-11-02T05:15:00Z", false)]
    public async Task DailyBars_RespectTheFirstPageSipCutoff(
        string feed, string range, string start, string requestedAt, bool partial)
    {
        var first = DateTimeOffset.Parse(start, CultureInfo.InvariantCulture);
        var day = DateOnly.FromDateTime(first.UtcDateTime);
        DateOnly? through = range switch
        {
            "bounded" => day,
            "max" => DateOnly.MaxValue,
            _ => null
        };
        var clock = new Clock(DateTimeOffset.Parse(requestedAt, CultureInfo.InvariantCulture));
        using var handler = new StubHttpMessageHandler(request =>
        {
            var query = request.RequestUri!.Query;
            query.Contains("&end=", StringComparison.Ordinal).Should().Be(range == "bounded");
            var second = query.Contains("page_token=next", StringComparison.Ordinal);
            // The target row only arrives after midnight plus 15 minutes.
            clock.Now = clock.Now.AddMinutes(20);
            var page = new
            {
                symbol = "AAPL",
                bars = new[] { new
                {
                    t = second ? first : UsEquityTradeDate.CalendarStartUtc(day.AddDays(-1)),
                    o = 25, h = 26, l = 24, c = 25.1m, v = 1500, n = 10, vw = 25m
                } },
                next_page_token = second ? null : "next"
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(page)) };
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("sample", "sample", feed, "raw", 5, 200, http, null, clock);
        var result = await provider.AcquireDailyBarsAsync("AAPL", day.AddDays(-1), through);

        handler.CallCount.Should().Be(2);
        result.Bars.Select(bar => bar.AggregateWindow!.IsPartial).Should().Equal(false, partial);
        result.Attestation.Completeness.Should().Be(partial
            ? HistoricalAcquisitionCompleteness.Partial : HistoricalAcquisitionCompleteness.Unattested);
        var publication = MarketEvent.HistoricalBar(first, "AAPL", result.Bars[1], "alpaca");
        HistoricalBarVersions.Select([publication]).Should().HaveCount(partial ? 0 : 1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ContinuationAcrossMidnight_UsesTheFirstPageForHistoryAndAccounting(bool accounting, bool previous)
    {
        var day = new DateOnly(2026, 12, 8);
        var midnight = new DateTimeOffset(2026, 12, 9, 5, 0, 0, TimeSpan.Zero);
        var clock = new Clock(midnight.AddSeconds(-15));
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            var next = request.RequestUri!.Query.Contains("page_token=next", StringComparison.Ordinal);
            if (accounting)
                request.RequestUri.Query.Should().Contain("adjustment=raw");
            clock.Now = midnight.AddMinutes(2);
            var price = next || !previous ? 25 : 24;
            var row = new
            {
                t = price == 25 ? "2026-12-08T05:00:00Z" : "2026-12-07T05:00:00Z",
                o = price,
                h = price,
                l = price,
                c = price,
                v = 100,
                n = 1,
                vw = price
            };
            var body = JsonSerializer.Serialize(new
            {
                symbol = "AAPL",
                bars = new[] { row },
                next_page_token = next || !previous ? null : "next"
            });
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("sample", "sample", "iex", "all", 5, 200, http, null, clock);
        var first = previous ? day.AddDays(-1) : day;
        if (accounting)
        {
            var mark = await provider.GetRawAccountingCloseAsync("AAPL", first, day);
            if (!previous)
                mark.Should().BeNull();
            else
            {
                mark!.SessionDate.Should().Be(first);
                mark.Close.Should().Be(24m);
            }
        }
        else
        {
            var result = await provider.AcquireDailyBarsAsync("AAPL", first, day);
            result.Bars.Select(bar => bar.AggregateWindow!.IsPartial).Should().Equal(false, true);
            result.Attestation.Gaps.Should().Equal(new HistoricalAcquisitionGap(day, day, "open-daily-window"));
        }
        handler.CallCount.Should().Be(previous ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WrapperCheckpoint_MustKeepFeedAndAdjustment(bool policy)
    {
        static string Key(bool policy, string feed, string adjustment)
        {
            using var provider = new AlpacaHistoricalDataProvider("sample", "sample", feed, adjustment);
            using IHistoricalDataProvider route = policy
                ? new SourcePolicyHistoricalDataProvider("stocks", [provider], new HistoricalSourcePolicy { Use = "research" })
                : new CompositeHistoricalDataProvider([provider]);
            return HistoricalAcquisitionEvidence.DailyCheckpointFeed(route);
        }

        var original = Key(policy, "iex", "raw");
        Key(policy, "iex", "raw").Should().Be(original);
        Key(policy, "iex", "all").Should().NotBe(original);
        Key(policy, "sip", "raw").Should().NotBe(original);
    }

    [Fact]
    public void PriorSipCheckpoints_CannotSkipRawHistory()
    {
        using var sip = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "raw");
        HistoricalAcquisitionEvidence.DailyCheckpointFeed(sip).Should().Be("closed-daily-v2:sip:raw");
        HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(sip).Should()
            .Equal("sip:raw", "closed-daily-v1:sip:raw");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlySipRoutes_MustRefreshFirstGenerationCoverage(bool policy)
    {
        using var sip = new AlpacaHistoricalDataProvider("sample", "sample", "sip", "raw");
        using var iex = new AlpacaHistoricalDataProvider("sample", "sample", "iex", "raw");
        IHistoricalDataProvider Route(IHistoricalDataProvider provider) => policy
            ? new SourcePolicyHistoricalDataProvider("stocks", [provider], new HistoricalSourcePolicy { Use = "research" })
            : new CompositeHistoricalDataProvider([provider]);

        using var old = Route(iex);
        using var affected = Route(sip);
        // The original length-prefixed route identities for one Alpaca member on each feed.
        var priorIex = $"closed-daily-v1:{old.CoverageFeed}:562693c38e7b13af298213c99d91590c00bf22d03d77744ca1249da26b1088b3";
        var priorSip = $"closed-daily-v1:{affected.CoverageFeed}:456ead4c6f8960ab7d4bd097ef3ffd4359851d846a263b615ec7021dc1d0a160";
        HistoricalAcquisitionEvidence.DailyCheckpointFeed(old).Should().Be(priorIex);
        HistoricalAcquisitionEvidence.DailyCheckpointFeed(affected).Should().NotBe(priorSip);
        HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(old).Should().Equal(old.CoverageFeed);
        HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(affected).Should().Equal(affected.CoverageFeed, priorSip);
    }

    [Fact]
    public async Task IdenticalDelayedResponse_CanSupportTwoDifferentAcquisitionReceipts()
    {
        var day = new DateOnly(2026, 12, 8);
        var end = new DateTimeOffset(2026, 12, 9, 1, 15, 0, TimeSpan.Zero);
        var clock = new Clock(end.AddSeconds(-1));
        var root = Directory.CreateTempSubdirectory("delayed-daily-");
        try
        {
            var store = new FileDeclarativeConnectorEvidenceStore(root.FullName);
            var json = JsonSerializer.Serialize(new
            {
                ticker = "AAPL",
                status = "DELAYED",
                request_id = "synthetic",
                adjusted = true,
                queryCount = 1,
                resultsCount = 1,
                results = new[] { new { t = UsEquityTradeDate.StartUtc(day).ToUnixTimeMilliseconds(),
                    o = 25, h = 26, l = 24, c = 25.1m, v = 1500, vw = 25.01m, n = 18 } }
            });
            async Task<HistoricalDailyBarAcquisition> Read()
            {
                using var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(json) });
                using var http = new HttpClient(handler);
                using var provider = new PolygonHistoricalDataProvider("synthetic-key", http, evidence: store, timeProvider: clock);
                using var route = new CompositeHistoricalDataProvider([provider], ownsProviders: false);
                return await HistoricalAcquisitionEvidence.AcquireAsync(route, "AAPL", day, day);
            }

            var open = await Read();
            clock.Now = end;
            var closed = await Read();
            open.Attestation.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Partial);
            closed.Attestation.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Complete);
            var receipts = await new FileDeclarativeConnectorEvidenceStore(root.FullName).GetReceiptsAsync("polygon");
            receipts.UnverifiableEntries.Should().Be(0);
            var partial = receipts.Receipts.Single(r => r.Outcome == "partial");
            var complete = receipts.Receipts.Single(r => r.Outcome == "complete");
            partial.ReceiptId.Should().Be(open.Attestation.ReceiptId);
            partial.RowsRejected.Should().Be(0);
            partial.ResponseDigest.Should().Be(complete.ResponseDigest);
            partial.AdmittedBarsDigest.Should().NotBe(complete.AdmittedBarsDigest);
            DeclarativeConnectorEvidence.Verify(partial, open.Bars).Should().Be(DeclarativeReproducibilityStatus.Reproduced);
            DeclarativeConnectorEvidence.Verify(partial, closed.Bars).Should().Be(DeclarativeReproducibilityStatus.Diverged);
            DeclarativeConnectorEvidence.Verify(complete, closed.Bars).Should().Be(DeclarativeReproducibilityStatus.Reproduced);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
