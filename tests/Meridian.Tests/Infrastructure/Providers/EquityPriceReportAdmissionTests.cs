using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed class EquityPriceReportAdmissionTests
{
    private readonly TestMarketEventPublisher _publisher = new();
    private readonly QuoteCollector _quotes;
    private readonly SessionStatsCollector _stats = new();
    private readonly TradeDataCollector _trades;

    public EquityPriceReportAdmissionTests()
    {
        _quotes = new(_publisher);
        _trades = new(_publisher, _quotes, _stats);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidRowsAreIsolatedWhileUnknownNamedMessagesRemainForwardCompatible(bool polygon)
    {
        if (polygon)
        {
            await using var client = Polygon(ProviderValidationProfile.Default);
            client.SubscribeTrades(new("PREF"));
            client.ProcessTestMessage("""
                [{"ev":"T","sym":"PREF","x":12,"z":3,"q":10,"i":"first","p":25,"s":50,"c":[17],"t":1796653800000},
                 null,{"sym":"PREF"},{"ev":null},{"ev":123},{"ev":""},{"ev":" "},{"ev":"T "},
                 {"ev":"T\u0000"},{"ev":"\uDEAD"},{"ev":"T","sym":"\uDEAD"},{"ev":"future-channel"},
                 {"\uDEAD":"bad"},{"ev":"T","\uDEAD":"bad"},{"ev":"\uDEAD","ev":"Q"},
                 {"ev":"T","sym":"PREF","x":12,"z":3,"q":15,"i":"last","p":25,"s":100,"c":[17],"t":1796653800010}]
                """);
            client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(13);
        }
        else
        {
            await using var client = new AlpacaClient(_trades, _quotes, ProviderValidationProfile.Default);
            client.SubscribeTrades(new("PREF"));
            await client.RawAsync("""
                [{"T":"t","S":"PREF","i":1,"x":"Q","z":"C","p":25,"s":50,"c":["O"],"t":"2026-12-07T14:30:00Z"},
                 null,{"S":"PREF"},{"T":null},{"T":123},{"T":""},{"T":" "},{"T":"t "},
                 {"T":"t\u0000"},{"T":"\uDEAD"},{"T":"t","S":"\uDEAD"},{"T":"future-channel"},
                 {"\uDEAD":"bad"},{"T":"t","\uDEAD":"bad"},{"T":"\uDEAD","T":"q"},
                 {"T":"t","S":"PREF","i":2,"x":"Q","z":"C","p":25,"s":100,"c":["O"],"t":"2026-12-07T14:30:00.010Z"}]
                """);
            client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(13);
        }
        var rows = _publisher.PublishedEvents.Select(e => e.Payload).ToList();
        rows.OfType<IntegrityEvent>().Should().HaveCount(13).And.OnlyContain(i => i.ErrorCode == 1011);
        rows.OfType<Trade>().Select(t => t.Quantity).Should().Equal(50m, 100m);
        _stats.TryGet("PREF")!.Volume.Should().Be(150m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BadEventName_CannotMaskTheSubsequentProviderDenial(bool polygon)
    {
        if (polygon)
        {
            await using var client = Polygon(ProviderValidationProfile.Default);
            client.SubscribeTrades(new("PREF"));
            client.ProcessTestMessage("""
                [{"ev":"\uDEAD"},{"\uDEAD":"bad"},{"ev":"status","status":"success","message":"subscribed to: T.PREF"},
                 {"ev":"status","status":"not_authorized"},
                 {"ev":"T","sym":"PREF","x":12,"z":3,"q":15,"i":"last","p":25,"s":100,"c":[17],"t":1796653800010}]
                """);
            client.LastControlRejection.Should().Be(StreamControlRejection.NotAuthorized);
        }
        else
        {
            await using var client = new AlpacaClient(_trades, _quotes, ProviderValidationProfile.Default);
            client.SubscribeTrades(new("PREF"));
            await client.RawAsync("""
                [{"T":"\uDEAD"},{"\uDEAD":"bad"},{"T":"subscription","trades":["PREF"]},{"T":"error","code":409},
                 {"T":"t","S":"PREF","i":2,"x":"Q","z":"C","p":25,"s":100,"c":["O"],"t":"2026-12-07T14:30:00.010Z"}]
                """);
            client.LastControlRejection.Should().Be(StreamControlRejection.InsufficientSubscription);
        }

        _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"ev":"status","status":"\uDEAD"}""")]
    [InlineData("""{"ev":"status","status":"success","message":"\uDEAD"}""")]
    [InlineData("""{"ev":"status","\uDEAD":"bad","status":"success","message":"subscribed to: T.PREF"}""")]
    public async Task UnreadableControlMessage_InvalidatesPolygonSubscriptionEvidence(string control)
    {
        await using var client = Polygon(ProviderValidationProfile.Default);
        client.SubscribeTrades(new("PREF"));
        var channels = client.SubscriptionAcknowledgments;
        channels.Begin();
        channels.Request("T.PREF");
        channels.Confirm("T.PREF");
        channels.CanPublish("T.PREF").Should().BeTrue();
        client.ProcessTestMessage($$"""
            [{{control}},{"ev":"T","sym":"PREF","x":12,"z":3,"q":15,"i":"sale","p":25,"s":100,"t":1796653800010}]
            """);
        channels.Invalidated.Should().BeTrue();
        channels.CanPublish("T.PREF").Should().BeFalse();
        _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, 600, 300, 0)]
    [InlineData(true, 120, 10, 0)]
    [InlineData(true, -1800, 300, 60000)]
    [InlineData(false, 120, 10, 0)]
    [InlineData(false, -1800, 300, 60000)]
    public async Task RejectedReport_CannotAdvanceTheTickerOrSuppressTheNextExecution(
        bool polygon, int offsetSeconds, int futureSkew, int latencyMs)
    {
        var profile = new ProviderValidationProfile(FutureSkewSeconds: futureSkew, MaxLatencyMs: latencyMs);
        var now = DateTimeOffset.UtcNow;
        var notice = now.AddSeconds(offsetSeconds);
        if (polygon)
        {
            await using var client = Polygon(profile);
            client.SubscribeTrades(new("PREF"));
            client.ProcessTestMessage(JsonSerializer.Serialize(new object[]
            {
                new { ev = "T", sym = "PREF", x = 12, z = 3, q = 9000, i = "notice", p = 25, s = 0, c = new[] { 16 }, t = notice.ToUnixTimeMilliseconds() },
                new { ev = "T", sym = "PREF", x = 12, z = 3, q = 15, i = "sale", p = 25, s = 100, c = new[] { 17 }, t = now.ToUnixTimeMilliseconds() }
            }));
            var snapshot = client.GetConnectionDiagnosticsSnapshot();
            snapshot.DataQualityRejections.Should().Be(1);
            snapshot.ParseFailures.Should().Be(0);
        }
        else
        {
            await using var client = new AlpacaClient(_trades, _quotes, profile);
            client.SubscribeTrades(new("PREF"));
            await client.ReceiveAsync(notice, now);
            var snapshot = client.GetConnectionDiagnosticsSnapshot();
            snapshot.DataQualityRejections.Should().Be(1);
            snapshot.ParseFailures.Should().Be(0);
        }

        var rows = _publisher.PublishedEvents.Select(e => e.Payload).ToList();
        rows.OfType<EquityPriceReport>().Should().BeEmpty();
        var gap = rows.OfType<IntegrityEvent>().Should().ContainSingle().Which;
        gap.ErrorCode.Should().Be(1011);
        gap.Symbol.Should().Be("PREF");
        gap.Description.Should().Contain("price report").And.Contain("Coverage uncertain");
        rows.OfType<Trade>().Should().ContainSingle().Which.Quantity.Should().Be(100m);
        _stats.TryGet("PREF")!.Volume.Should().Be(100m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleWarningAlone_PreservesTheOfficialPriceWithoutExecutingIt(bool polygon)
    {
        var profile = new ProviderValidationProfile(StaleThresholdSeconds: 10);
        var at = DateTimeOffset.Parse("2026-12-07T14:30:00Z", System.Globalization.CultureInfo.InvariantCulture);
        if (polygon)
        {
            await using var client = Polygon(profile);
            client.SubscribeTrades(new("PREF"));
            client.ProcessTestMessage("""
                [{"ev":"T","sym":"PREF","x":12,"z":3,"q":1,"i":"notice","p":25,"s":100,"c":[16],"t":1796653800000},
                 {"ev":"T","sym":"PREF","x":12,"z":3,"q":2,"i":"sale","p":25,"s":100,"c":[17],"t":1796653800010}]
                """);
            client.GetConnectionDiagnosticsSnapshot().DataQualityRejections.Should().Be(0);
        }
        else
        {
            await using var client = new AlpacaClient(_trades, _quotes, profile);
            client.SubscribeTrades(new("PREF"));
            await client.ReceiveAsync(at, at.AddMilliseconds(10));
            client.GetConnectionDiagnosticsSnapshot().DataQualityRejections.Should().Be(0);
        }

        _publisher.PublishedEvents.Select(e => e.Payload).OfType<EquityPriceReport>()
            .Should().ContainSingle().Which.Timestamp.Should().Be(at);
        _stats.TryGet("PREF")!.Volume.Should().Be(100m);
    }

    [Fact]
    public async Task PartialDay_UsesTheStartClockWithoutApplyingTickLatencyOrCheckingTheUnfinishedEnd()
    {
        var profile = new ProviderValidationProfile(FutureSkewSeconds: 10, MaxLatencyMs: 60000);
        await using var client = new AlpacaClient(_trades, _quotes, profile);
        client.SubscribeTrades(new("PREF"));
        var now = DateTimeOffset.UtcNow;
        static object Daily(DateTimeOffset at) =>
            new { T = "d", S = "PREF", o = 25, h = 26, l = 24, c = 25, v = 100, vw = 25, n = 1, t = at.UtcDateTime };
        await client.FrameAsync(Daily(now.AddMinutes(2)), Daily(now.AddHours(-2)));

        var rows = _publisher.PublishedEvents.Select(e => e.Payload).ToList();
        rows.OfType<AggregateBarPayload>().Should().ContainSingle().Which.StartTime.Should().Be(now.AddHours(-2));
        rows.OfType<IntegrityEvent>().Should().ContainSingle().Which.ErrorCode.Should().Be(1011);
        client.GetConnectionDiagnosticsSnapshot().DataQualityRejections.Should().Be(1);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(0);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("correct")]
    [InlineData("report")]
    public async Task FutureAmendment_CannotRemoveAnExecutionOrBlockASubsequentValidCorrection(string kind)
    {
        var profile = new ProviderValidationProfile(FutureSkewSeconds: 10, MaxLatencyMs: 60000);
        await using var client = new AlpacaClient(_trades, _quotes, profile);
        client.SubscribeTrades(new("PREF"));
        var now = DateTimeOffset.UtcNow.UtcDateTime;
        var trade = new { T = "t", S = "PREF", i = 123, x = "N", z = "A", p = 25, s = 1000, c = new[] { "@" }, t = now };
        await client.FrameAsync(trade, Amendment(kind, now.AddMinutes(2)));

        _stats.TryGet("PREF")!.Volume.Should().Be(1000m);
        _trades.GetRecentTrades("PREF").Sum(t => t.Price * t.Quantity).Should().Be(25000m);
        var rows = _publisher.PublishedEvents.Select(e => e.Payload).ToList();
        rows.OfType<TradeAmendment>().Should().BeEmpty();
        rows.OfType<IntegrityEvent>().Should().ContainSingle().Which.ErrorCode.Should().Be(1011);
        client.GetConnectionDiagnosticsSnapshot().DataQualityRejections.Should().Be(1);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(0);

        await client.FrameAsync(Amendment("correct", now));
        _stats.TryGet("PREF")!.Volume.Should().Be(800m);
        _trades.GetRecentTrades("PREF").Sum(t => t.Price * t.Quantity).Should().Be(19800m);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("correct")]
    [InlineData("report")]
    public async Task DelayedAmendment_StillRetainsEvidenceOutsideTheExecutionLatencyLimit(string kind)
    {
        var profile = new ProviderValidationProfile(FutureSkewSeconds: 10, MaxLatencyMs: 60000);
        await using var client = new AlpacaClient(_trades, _quotes, profile);
        client.SubscribeTrades(new("PREF"));
        await client.FrameAsync(Amendment(kind, DateTimeOffset.UtcNow.AddMinutes(-30).UtcDateTime));

        _publisher.PublishedEvents.Select(e => e.Payload).OfType<TradeAmendment>().Should().ContainSingle();
        client.GetConnectionDiagnosticsSnapshot().DataQualityRejections.Should().Be(0);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(0);
    }

    private static object Amendment(string kind, DateTime at) =>
        kind == "cancel"
            ? new { T = "x", S = "PREF", x = "N", z = "A", i = 123, p = 25, s = 1000, a = "C", t = at }
            : new
            {
                T = "c",
                S = "PREF",
                x = "N",
                z = "A",
                oi = 123,
                op = 25,
                os = 1000,
                oc = new[] { "@" },
                ci = 127,
                cp = 24.75m,
                cs = 800,
                cc = new[] { kind == "report" ? "M" : "@" },
                t = at
            };

    [Fact]
    public async Task Polygon_InvalidPricesAndExecutionsEachLeaveEvidenceAndTheNextValidRowSurvives()
    {
        await using var client = Polygon(ProviderValidationProfile.Default);
        client.SubscribeTrades(new("PREF"));
        client.ProcessTestMessage("""
            [{"ev":"AM","sym":"PREF","s":1796653800000,"e":1796653860000,"o":25,"h":25,"l":24,"v":10},
             {"ev":"AM","sym":"PREF","s":1796653800000,"e":1796653860000,"o":25,"h":25,"l":24,"c":0,"v":10},
             {"ev":"AM","sym":"PREF","s":1796653800000,"e":1796653860000,"o":25,"h":24,"l":24,"c":25,"v":10},
             {"ev":"T","sym":"PREF","x":12,"z":3,"q":5,"i":"bad","p":25,"s":0,"c":[0],"t":1796653800000},
             {"ev":"T","sym":"PREF","x":12,"z":3,"q":5,"i":"sale","p":25,"s":100,"c":[0],"t":1796653800000},
             {"ev":"AM","sym":"PREF","s":1796653800000,"e":1796653860000,"o":25,"h":25,"l":25,"c":25,"v":100}]
            """);

        var snapshot = client.GetConnectionDiagnosticsSnapshot();
        snapshot.ParseFailures.Should().Be(4);
        snapshot.DataQualityRejections.Should().Be(0);
        var rows = _publisher.PublishedEvents.Select(e => e.Payload).ToList();
        rows.OfType<IntegrityEvent>().Should().HaveCount(4).And.OnlyContain(i => i.ErrorCode == 1011);
        rows.OfType<Trade>().Should().ContainSingle().Which.Quantity.Should().Be(100m);
        rows.OfType<AggregateBarPayload>().Should().ContainSingle().Which.Volume.Should().Be(100);
    }

    [Fact]
    public async Task QualityChecks_CountEachBadQuoteOnceAndKeepAValidWithdrawal()
    {
        await using var client = Polygon(ProviderValidationProfile.Default);
        JsonSerializer.Serialize(client.GetConnectionDiagnosticsSnapshot()).Should().NotContain("DataQualityRejections");
        client.SubscribeMarketDepth(new("PREF"));
        client.ProcessTestMessage("""
            [{"ev":"Q","sym":"PREF","t":1796653800000,"bp":-1,"bs":-1,"ap":-1,"as":-1},
             {"ev":"Q","sym":"PREF","t":1796653800001,"bp":25,"bs":20,"ap":24,"as":10},
             {"ev":"Q","sym":"PREF","t":1796653800002,"bp":24,"bs":20,"ap":25,"as":10},
             {"ev":"Q","sym":"PREF","t":1796653800003}]
            """);
        var snapshot = client.GetConnectionDiagnosticsSnapshot();
        snapshot.DataQualityRejections.Should().Be(2);
        snapshot.ParseFailures.Should().Be(0);
        _publisher.PublishedEvents.Select(e => e.Payload).OfType<BboQuotePayload>().Should().HaveCount(2);
        _quotes.TryGet("PREF", out var last).Should().BeTrue();
        last!.HasBid.Should().BeFalse();
        last.HasAsk.Should().BeFalse();

        long? pushed = null;
        client.ConnectionDiagnosticsChanged += change => pushed = change.DataQualityRejections;
        await client.DisconnectAsync();
        pushed.Should().Be(2);
        JsonSerializer.Serialize(client.GetConnectionDiagnosticsSnapshot()).Should().Contain("\"DataQualityRejections\":2");
    }

    private PolygonMarketDataClient Polygon(ProviderValidationProfile profile) =>
        new(_publisher, _trades, _quotes, new PolygonOptions(SubscribeQuotes: true, SubscribeAggregates: true),
            validationProfile: profile, maxReconnectAttempts: 0);

    private sealed class AlpacaClient(TradeDataCollector trades, QuoteCollector quotes, ProviderValidationProfile profile)
        : AlpacaMarketDataClient(trades, quotes,
            new AlpacaOptions { KeyId = "fixture", SecretKey = "fixture", Feed = "sip", SubscribeBars = true }, profile, maxReconnectAttempts: 0)
    {
        public Task RawAsync(string message) => HandleMessageAsync(message);
        public Task FrameAsync(params object[] rows) => RawAsync(JsonSerializer.Serialize(rows));

        public Task ReceiveAsync(DateTimeOffset notice, DateTimeOffset sale) =>
            HandleMessageAsync(JsonSerializer.Serialize(new object[]
            {
                new { T = "t", S = "PREF", i = 1, x = "Q", z = "C", p = 25, s = 0, c = new[] { "Q" }, t = notice.UtcDateTime },
                new { T = "t", S = "PREF", i = 2, x = "Q", z = "C", p = 25, s = 100, c = new[] { "O" }, t = sale.UtcDateTime }
            }));
    }
}
