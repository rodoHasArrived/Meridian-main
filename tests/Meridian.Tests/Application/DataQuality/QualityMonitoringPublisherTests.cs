using FluentAssertions;
using Meridian.Application.DataQuality;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Domain.Events;
using Xunit;

namespace Meridian.Tests.Application.DataQuality;

public sealed class QualityMonitoringPublisherTests
{
    [Fact]
    public async Task TryPublish_TradeEvent_FeedsQualityMonitoringService()
    {
        await using var quality = new DataQualityMonitoringService();
        var inner = new RecordingPublisher();
        await using var sut = new QualityMonitoringPublisher(inner, quality);

        sut.TryPublish(CreateTradeEvent("SPY", sequence: 1)).Should().BeTrue();

        await WaitUntilAsync(() => sut.TradesObserved == 1);
        inner.Events.Should().ContainSingle(evt => evt.Type == MarketEventType.Trade);
        quality.GetSymbolHealth("SPY").Should().NotBeNull();
        quality.GetRealTimeMetrics().ActiveSymbols.Should().Be(1);
    }

    [Fact]
    public async Task TryPublish_QuoteEvent_FeedsQualityMonitoringService()
    {
        await using var quality = new DataQualityMonitoringService();
        var inner = new RecordingPublisher();
        await using var sut = new QualityMonitoringPublisher(inner, quality);

        sut.TryPublish(CreateQuoteEvent("MSFT", sequence: 7)).Should().BeTrue();

        await WaitUntilAsync(() => sut.QuotesObserved == 1);
        inner.Events.Should().ContainSingle(evt => evt.Type == MarketEventType.BboQuote);
        quality.GetSymbolHealth("MSFT").Should().NotBeNull();
    }

    [Fact]
    public async Task TryPublish_NonHotPathEvent_IsForwardedButNotObserved()
    {
        await using var quality = new DataQualityMonitoringService();
        var inner = new RecordingPublisher();
        await using var sut = new QualityMonitoringPublisher(inner, quality);

        sut.TryPublish(MarketEvent.Heartbeat(DateTimeOffset.UtcNow, "TEST")).Should().BeTrue();
        sut.TryPublish(CreateTradeEvent("SPY", sequence: 1)).Should().BeTrue();

        // The trade published after the heartbeat has been observed, so the heartbeat
        // has already passed through the sampling filter without being recorded.
        await WaitUntilAsync(() => sut.TradesObserved == 1);
        sut.QuotesObserved.Should().Be(0);
        inner.Events.Should().HaveCount(2);
        quality.GetSymbolHealth("SYSTEM").Should().BeNull();
    }

    [Fact]
    public async Task TryPublish_WhenPipelineRejectsEvent_PreservesResultAndStillObservesFeed()
    {
        await using var quality = new DataQualityMonitoringService();
        var inner = new RecordingPublisher { Result = false };
        using var freshness = new DataFreshnessSlaMonitor(new SlaConfig { SkipOutsideMarketHours = false });
        await using var sut = new QualityMonitoringPublisher(inner, quality, freshness: freshness);

        sut.TryPublish(CreateTradeEvent("SPY", sequence: 1)).Should().BeFalse();
        freshness.GetSymbolStatus("SPY")!.State.Should().Be(SlaState.Healthy,
            "freshness must record receipt synchronously even when storage rejects the event");

        // Feed quality describes what the provider delivered, not what storage accepted.
        await WaitUntilAsync(() => sut.TradesObserved == 1);
        quality.GetSymbolHealth("SPY").Should().NotBeNull();
    }

    [Fact]
    public async Task TryPublish_TradeWithExchangeTimestamp_RecordsLatencySample()
    {
        await using var quality = new DataQualityMonitoringService();
        var inner = new RecordingPublisher();
        await using var sut = new QualityMonitoringPublisher(inner, quality);

        var evt = CreateTradeEvent("SPY", sequence: 1)
            .StampReceiveTime(exchangeTs: DateTimeOffset.UtcNow.AddMilliseconds(-50));
        sut.TryPublish(evt).Should().BeTrue();

        await WaitUntilAsync(() => sut.TradesObserved == 1);
        quality.LatencyHistogram.GetStatistics().TotalSamples.Should().Be(1);
    }

    [Fact]
    public async Task Observe_FeedsProviderLatency_FromOneInSixteenTimedSamples()
    {
        // The latency tracker locks and keeps a rolling window, so the quality consumer records
        // only a sample of timed events into it; untimed events never reach it.
        await using var quality = new DataQualityMonitoringService();
        using var latency = new Meridian.DataIntegration.Monitoring.ProviderLatencyService();
        var inner = new RecordingPublisher();
        await using var sut = new QualityMonitoringPublisher(inner, quality, latency: latency);

        for (var i = 1; i <= 32; i++)
        {
            sut.TryPublish(CreateTradeEvent("SPY", sequence: i)
                .StampReceiveTime(exchangeTs: DateTimeOffset.UtcNow.AddMilliseconds(-40))).Should().BeTrue();
        }

        for (var i = 33; i <= 40; i++)
            sut.TryPublish(CreateTradeEvent("SPY", sequence: i)).Should().BeTrue();

        await WaitUntilAsync(() => sut.TradesObserved == 40);
        var summary = latency.GetSummary();
        summary.TotalSamples.Should().Be(2, "32 timed trades at a stride of 16, and untimed trades are skipped");
        summary.Providers.Should().ContainSingle();
    }

    [Fact]
    public async Task Observe_WithoutALatencyService_StillObservesEveryTrade()
    {
        await using var quality = new DataQualityMonitoringService();
        var inner = new RecordingPublisher();
        await using var sut = new QualityMonitoringPublisher(inner, quality);

        for (var i = 1; i <= 20; i++)
            sut.TryPublish(CreateTradeEvent("SPY", sequence: i).StampReceiveTime(exchangeTs: DateTimeOffset.UtcNow)).Should().BeTrue();

        await WaitUntilAsync(() => sut.TradesObserved == 20);
    }

    [Fact]
    public async Task DisposeAsync_DrainsPendingSamplesBeforeCompleting()
    {
        await using var quality = new DataQualityMonitoringService();
        var inner = new RecordingPublisher();
        var sut = new QualityMonitoringPublisher(inner, quality);

        for (var i = 1; i <= 100; i++)
        {
            sut.TryPublish(CreateTradeEvent("SPY", sequence: i));
        }

        await sut.DisposeAsync();

        sut.TradesObserved.Should().Be(100);
        sut.SamplesDropped.Should().Be(0);
    }

    [Fact]
    public async Task FullSampleBuffer_CountsEveryDiscardedSample()
    {
        await using var quality = new DataQualityMonitoringService();
        var sut = new QualityMonitoringPublisher(new RecordingPublisher(), quality, sampleCapacity: 1);

        for (var i = 1; i <= 5_000; i++)
            sut.TryPublish(CreateTradeEvent("SPY", sequence: i));
        await sut.DisposeAsync();

        sut.SamplesDropped.Should().BePositive();
        (sut.TradesObserved + sut.SamplesDropped).Should().Be(5_000);
    }

    private static MarketEvent CreateTradeEvent(string symbol, long sequence)
    {
        var now = DateTimeOffset.UtcNow;
        var trade = new Trade(
            Timestamp: now,
            Symbol: symbol,
            Price: 100.50m,
            Size: 100L,
            Aggressor: AggressorSide.Buy,
            SequenceNumber: sequence);

        return MarketEvent.Trade(now, symbol, trade, "TEST", sequence);
    }

    private static MarketEvent CreateQuoteEvent(string symbol, long sequence)
    {
        var now = DateTimeOffset.UtcNow;
        var quote = new BboQuotePayload(
            Timestamp: now,
            Symbol: symbol,
            BidPrice: 100.00m,
            BidSize: 200L,
            AskPrice: 100.05m,
            AskSize: 300L,
            MidPrice: 100.025m,
            Spread: 0.05m,
            SequenceNumber: sequence);

        return MarketEvent.BboQuote(now, symbol, quote, "TEST", sequence);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue("the background quality consumer should observe the sample within {0}ms", timeoutMs);
    }

    private sealed class RecordingPublisher : IMarketEventPublisher
    {
        private readonly List<MarketEvent> _events = new();

        public bool Result { get; set; } = true;

        public IReadOnlyList<MarketEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return _events.ToList();
                }
            }
        }

        public bool TryPublish(in MarketEvent evt)
        {
            lock (_events)
            {
                _events.Add(evt);
            }

            return Result;
        }
    }
}
