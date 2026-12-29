using System.Threading.Channels;
using Meridian.Application.Monitoring;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Domain.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Application.DataQuality;

/// <summary>
/// <see cref="IMarketEventPublisher"/> decorator that feeds live <see cref="MarketEventType.Trade"/>
/// and <see cref="MarketEventType.BboQuote"/> ingress into the
/// <see cref="DataQualityMonitoringService"/> (completeness, gap analysis, sequence tracking,
/// anomaly detection, latency histograms, and cross-provider comparison).
/// </summary>
/// <remarks>
/// <para>
/// The publish result of the inner publisher is always returned unchanged, so pipeline
/// backpressure semantics are unaffected. Quality observation happens on a dedicated background
/// consumer fed by a bounded drop-on-full channel: a slow quality monitor can never stall or
/// block the market data hot path. Samples are recorded even when the pipeline sheds the event
/// under backpressure, because feed-quality metrics describe what the provider delivered, not
/// what storage accepted.
/// </para>
/// </remarks>
public sealed class QualityMonitoringPublisher : IMarketEventPublisher, IAsyncDisposable
{
    private const int DefaultSampleCapacity = 8_192;
    private const long DropLogInterval = 10_000;

    private readonly IMarketEventPublisher _inner;
    private readonly DataQualityMonitoringService _quality;
    private readonly DataFreshnessSlaMonitor? _freshness;
    private readonly Meridian.DataIntegration.Monitoring.ProviderLatencyService? _latency;
    private readonly LatencyBlockSampler _latencySampler = new(LatencySampleStride);

    // One in LatencySampleStride observed samples feeds provider latency. The tracker locks and
    // keeps a rolling sample window, so recording every sample would slow the quality consumer
    // and make it drop data-quality samples under load; a sixteenth is ample for percentiles.
    private const int LatencySampleStride = 16;
    private readonly ILogger<QualityMonitoringPublisher> _logger;
    private readonly Channel<MarketEvent> _samples;
    private readonly Task _consumer;
    private readonly CancellationTokenSource _cts = new();

    private long _tradesObserved;
    private long _quotesObserved;
    private long _samplesDropped;
    private int _disposed;

    public QualityMonitoringPublisher(
        IMarketEventPublisher inner,
        DataQualityMonitoringService quality,
        ILogger<QualityMonitoringPublisher>? logger = null,
        int sampleCapacity = DefaultSampleCapacity,
        DataFreshnessSlaMonitor? freshness = null,
        Meridian.DataIntegration.Monitoring.ProviderLatencyService? latency = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _quality = quality ?? throw new ArgumentNullException(nameof(quality));
        _freshness = freshness;
        _latency = latency;
        _logger = logger ?? NullLogger<QualityMonitoringPublisher>.Instance;

        if (sampleCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(sampleCapacity), sampleCapacity, "Sample capacity must be at least 1.");

        _samples = Channel.CreateBounded<MarketEvent>(new BoundedChannelOptions(sampleCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // In the drop modes a full channel reports success to the writer; only this callback sees the loss.
            FullMode = BoundedChannelFullMode.DropWrite
        }, _ => RecordDroppedSample());

        _consumer = Task.Run(() => ConsumeAsync(_cts.Token));
    }

    /// <summary>Gets the number of trade events recorded into the quality monitors.</summary>
    public long TradesObserved => Interlocked.Read(ref _tradesObserved);

    /// <summary>Gets the number of quote events recorded into the quality monitors.</summary>
    public long QuotesObserved => Interlocked.Read(ref _quotesObserved);

    /// <summary>Gets the number of quality samples dropped because the sample buffer was full.</summary>
    public long SamplesDropped => Interlocked.Read(ref _samplesDropped);

    /// <inheritdoc/>
    public bool TryPublish(in MarketEvent evt)
    {
        var accepted = _inner.TryPublish(in evt);

        // Track receipt on ingress, independently of the lossy quality-sampling queue and
        // storage acceptance. A backlog must not make a stalled feed appear to be active.
        // Heartbeats, integrity messages and historical backfill are not fresh market data.
        if (Volatile.Read(ref _disposed) == 0 && evt.Type is
            MarketEventType.Trade or MarketEventType.BboQuote or MarketEventType.L2Snapshot or
            MarketEventType.Quote or MarketEventType.Depth or MarketEventType.AggregateBar or
            MarketEventType.OptionQuote or MarketEventType.OptionTrade or
            MarketEventType.OrderAdd or MarketEventType.OrderModify or MarketEventType.OrderCancel or
            MarketEventType.OrderExecute or MarketEventType.OrderReplace)
        {
            _freshness?.RecordEvent(evt.EffectiveSymbol);
        }

        if (evt.Type is MarketEventType.Trade or MarketEventType.BboQuote
            && Volatile.Read(ref _disposed) == 0)
        {
            _samples.Writer.TryWrite(evt);
        }

        return accepted;
    }

    private void RecordDroppedSample()
    {
        var dropped = Interlocked.Increment(ref _samplesDropped);
        Meridian.Application.Monitoring.ProviderReceiveMetrics.CountDroppedSample();
        if (dropped == 1 || dropped % DropLogInterval == 0)
        {
            _logger.LogWarning(
                "Quality-monitoring sample buffer is full; {DroppedCount} samples dropped so far. " +
                "Dashboards remain live but under-count during the overload window.",
                dropped);
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var evt in _samples.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    Observe(evt);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Failed to record {EventType} quality sample for {Symbol}",
                        evt.Type, evt.EffectiveSymbol);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal requested a hard stop before the channel drained.
        }
    }

    private void Observe(MarketEvent evt)
    {
        switch (evt.Payload)
        {
            case Trade trade:
                _quality.ProcessTrade(
                    evt.EffectiveSymbol,
                    evt.Timestamp,
                    trade.Price,
                    trade.Quantity,
                    // Native Alpaca IDs and sparse Polygon sequences do not promise dense increments.
                    evt.Sequence > 0 && trade.Origin is null ? evt.Sequence : null,
                    evt.Source,
                    evt.EstimatedLatencyMs);
                // Feeds mdc_trades_by_symbol_total, mdc_last_trade_price and mdc_trade_size
                // (the trades dashboard); recorded here on the sample consumer, not the publish path.
                Meridian.Application.Monitoring.PrometheusMetrics.RecordTrade(
                    evt.EffectiveSymbol, trade.Venue, trade.Price, trade.Quantity);
                Interlocked.Increment(ref _tradesObserved);
                break;

            case BboQuotePayload quote:
                _quality.ProcessQuote(
                    evt.EffectiveSymbol,
                    evt.Timestamp,
                    quote.BidPrice,
                    quote.AskPrice,
                    quote.BidSize,
                    quote.AskSize,
                    evt.Source,
                    evt.EstimatedLatencyMs);
                Interlocked.Increment(ref _quotesObserved);
                break;

            default:
                return;
        }

        // Runs on the single sample consumer, never on the publish path.
        if (evt.EstimatedLatencyMs is { } latencyMs && _latencySampler.ShouldSample())
        {
            Meridian.Application.Monitoring.ProviderReceiveMetrics.ObserveLag(evt.Source, latencyMs);
            _latency?.RecordLatency(evt.Source, latencyMs, evt.EffectiveSymbol);
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _samples.Writer.TryComplete();

        var drainTimeout = Task.Delay(TimeSpan.FromSeconds(5));
        if (await Task.WhenAny(_consumer, drainTimeout).ConfigureAwait(false) == drainTimeout)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await _consumer.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Observe consumer faults here so they surface in logs instead of dying as
            // unobserved task exceptions; disposal itself must not throw.
            _logger.LogError(ex, "Quality-monitoring consumer terminated with an unhandled error during disposal");
        }

        _cts.Dispose();
    }
}
