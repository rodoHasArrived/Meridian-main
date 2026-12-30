#:property PublishAot=false
#:project ../../src/Meridian.Infrastructure/Meridian.Infrastructure.csproj
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;

// One bounded, opt-in market-data session. No host startup, brokerage, persistence,
// custom URLs, credential arguments, reconnects or fallback to a different feed.
// The adapter's initial socket-opening retry policy is bounded by the handshake deadline.
if (args is not ["--read-only", var provider, var feed, "trades" or "quotes" or "bars" or "all"] ||
    !(provider == "alpaca" && AlpacaOptions.IsEquityMarketFeed(feed) ||
      provider == "polygon" && feed is "live" or "delayed"))
{
    Console.Error.WriteLine("Usage: --read-only <alpaca|polygon> <feed> <trades|quotes|bars|all>");
    return 2;
}

var alpaca = provider == "alpaca";
var key = Environment.GetEnvironmentVariable(alpaca ? "ALPACA_KEY_ID" : "POLYGON_API_KEY");
var secret = alpaca ? Environment.GetEnvironmentVariable("ALPACA_SECRET_KEY") : null;
if (string.IsNullOrWhiteSpace(key) || alpaca && string.IsNullOrWhiteSpace(secret))
{
    Console.Error.WriteLine("Missing market-data credentials. No connection attempted.");
    return 2;
}

var channels = args[3];
var bars = channels is "bars" or "all";
var quotes = channels is "quotes" or "all";
// Alpaca attaches the three bar channels to its trade subscription.
var trades = channels is "trades" or "all" || alpaca && bars;
var expected = new HashSet<string>();
if (trades)
    expected.Add("trades");
if (quotes)
    expected.Add("quotes");
if (bars)
    expected.Add("minutes");
if (bars && !alpaca)
    expected.Add("seconds");
var started = DateTimeOffset.UtcNow;
var identity = alpaca ? feed : $"stocks:{feed}";
var delay = feed is "delayed_sip" or "delayed" ? TimeSpan.FromMinutes(15) : TimeSpan.Zero;
var evidence = new Evidence(alpaca ? MarketDataSources.Alpaca : MarketDataSources.Polygon,
    identity, expected, started, delay);
var quoteCollector = new QuoteCollector(evidence);
var tradeCollector = new TradeDataCollector(evidence, quoteCollector);
var stage = "configuration";
WebSocketProviderBase? stream = null;
try
{
    await using IMarketDataClient client = alpaca
        ? new AlpacaMarketDataClient(tradeCollector, quoteCollector,
            new AlpacaOptions(key, secret!, feed, SubscribeQuotes: quotes) { SubscribeBars = bars }, maxReconnectAttempts: 0)
        : new PolygonMarketDataClient(evidence, tradeCollector, quoteCollector,
            new PolygonOptions(key, UseDelayed: feed == "delayed", SubscribeTrades: trades, SubscribeQuotes: quotes,
                SubscribeAggregates: bars), maxReconnectAttempts: 0);
    stream = (WebSocketProviderBase)client;
    var readiness = (ISubscriptionReadiness)client;
    var required = new List<int>();
    if (trades)
        required.Add(client.SubscribeTrades(new("SPY")));
    else if (bars)
        required.Add(((PolygonMarketDataClient)client).SubscribeAggregates(new("SPY")));
    if (quotes)
        required.Add(client.SubscribeMarketDepth(new("SPY")));
    if (required.Count == 0 || required.Any(id => id <= 0))
        throw new InvalidOperationException();

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(110));
    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
    handshake.CancelAfter(TimeSpan.FromSeconds(25));
    stage = "connect";
    await client.ConnectAsync(handshake.Token);
    stage = "acknowledgment";
    var proof = await readiness.WaitForSubscriptionsAsync(required, handshake.Token);
    bool Covers(SubscriptionReadiness result) => result.Feed == identity && result.Covers(required);
    if (!Covers(proof))
        throw new InvalidOperationException();
    stage = "delivery";
    var delivered = await evidence.ObserveAsync(TimeSpan.FromSeconds(bars ? 75 : 15), deadline.Token);
    stage = "recheck";
    proof = await readiness.WaitForSubscriptionsAsync(required, deadline.Token);
    var snapshot = client.GetConnectionDiagnosticsSnapshot();
    var acknowledged = Covers(proof) && snapshot.IsConnected;
    var receipt = evidence.Receipt();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        provider,
        feed,
        channels,
        started,
        finished = DateTimeOffset.UtcNow,
        snapshot.IsConnected,
        proof.Authenticated,
        acknowledged,
        delivered,
        rejection = stream.LastControlRejection.ToString(),
        expected,
        delay,
        receipt,
        snapshot.ParseFailures,
        snapshot.DataQualityRejections,
        snapshot.OversizedMessages
    }));
    if (!acknowledged || snapshot.ParseFailures != 0 || snapshot.DataQualityRejections != 0 ||
        snapshot.OversizedMessages != 0 || receipt.Mismatches != 0)
        return 1;
    // Quiet intervals and old snapshots are inconclusive for current delivery.
    return delivered && expected.SetEquals(receipt.ObservedWithinWindow) ? 0 : 3;
}
catch (Exception error)
{
    // Never echo a provider response, exception message, credential or price.
    Console.Error.WriteLine(JsonSerializer.Serialize(new
    {
        provider,
        feed,
        channels,
        started,
        finished = DateTimeOffset.UtcNow,
        stage,
        failure = error.GetType().Name,
        rejection = stream?.LastControlRejection.ToString(),
        accessConfirmed = false
    }));
    return 1;
}

sealed class Evidence(string source, string feed, HashSet<string> expected,
    DateTimeOffset started, TimeSpan delay) : IMarketEventPublisher
{
    private readonly Dictionary<string, DateTimeOffset> _latest = [];
    private readonly HashSet<string> _observed = [];
    private int _mismatches;
    private readonly TaskCompletionSource<Task> _delivery = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<bool> ObserveAsync(TimeSpan window, CancellationToken ct)
    {
        // The first usable observation can precede a rejected row in the same message.
        // Finish that message before sampling the connection and its rejection counts.
        if (await Task.WhenAny(_delivery.Task, Task.Delay(window, ct)) != _delivery.Task)
            return false;
        var dispatched = await _delivery.Task;
        await dispatched.WaitAsync(ct);
        return true;
    }

    public bool TryPublish(in MarketEvent evt)
    {
        var (channel, reported) = evt.Payload switch
        {
            Trade t => ("trades", t.Origin?.Feed),
            BboQuotePayload q => ("quotes", q.Origin?.Feed),
            AggregateBarPayload { Timeframe: AggregateTimeframe.Minute } b => ("minutes", b.Feed),
            AggregateBarPayload { Timeframe: AggregateTimeframe.Second } b => ("seconds", b.Feed),
            _ => (null, null)
        };
        if (channel == null)
            return true;
        lock (_latest)
        {
            if (evt.Symbol != "SPY" || evt.Source != source || reported != feed || !expected.Contains(channel))
                _mismatches++;
            else
            {
                var timestamp = evt.Timestamp.ToUniversalTime();
                if (timestamp > _latest.GetValueOrDefault(channel))
                    _latest[channel] = timestamp;
                // A bar is published at its window end. Require an observation
                // in this run's source-time interval after allowing for the selected delay.
                if (timestamp >= started - delay && timestamp <= DateTimeOffset.UtcNow - delay)
                    _observed.Add(channel);
            }
            if (!_delivery.Task.IsCompleted && expected.SetEquals(_observed))
                _delivery.TrySetResult(ReceiveTimeScope.CurrentMessageCompletion);
        }
        return true;
    }

    public Result Receipt()
    {
        lock (_latest)
            return new(new(_latest), [.. _observed], _mismatches);
    }

    public sealed record Result(Dictionary<string, DateTimeOffset> LatestUtc, string[] ObservedWithinWindow, int Mismatches);
}
