// SYNTHETIC DATA ONLY. Credentials, symbols, timestamps and economic values are invented fixtures.
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Resilience;
using Xunit;
using NSubstitute;
using DomainMarketEvent = Meridian.Domain.Events.MarketEvent;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>SYNTHETIC DATA ONLY. WireMock socket -> actual Alpaca auth, subscription, parsing,
/// recovery and collectors. Source times and trade amounts are independently specified below.
/// Wire contract: docs.alpaca.markets/us/docs/streaming-market-data and real-time-stock-pricing-data.</summary>
[Trait("Category", "Unit")]
public sealed class ProviderStreamingCertificationTests
{
    private const string Symbol = "ZZSYN1";
    private const string Key = "synthetic-stream-key";
    private const string Secret = "synthetic-stream-secret";
    private const string Authentication = """{"action":"auth","key":"synthetic-stream-key","secret":"synthetic-stream-secret"}""";
    private const string Subscribe = """{"action":"subscribe","trades":["ZZSYN1"]}""";
    private const string Authenticated = """[{"T":"success","msg":"authenticated"}]""";
    private const string Acknowledged = """[{"T":"subscription","trades":["ZZSYN1"],"quotes":[],"corrections":["ZZSYN1"],"cancelErrors":["ZZSYN1"]}]""";
    private const string FirstTrade = """{"T":"t","S":"ZZSYN1","i":101,"x":"V","p":100.25,"s":4,"t":"2026-03-02T14:30:00.1234567Z","c":["@"],"z":"C"}""";
    private const string NextTrade = """{"T":"t","S":"ZZSYN1","i":205,"x":"V","p":100.50,"s":6,"t":"2026-03-02T14:30:01Z","c":["@"],"z":"C"}""";
    private static readonly DateTimeOffset SourceTime = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero).AddTicks(1_234_567);

    private sealed record ObservedTrade(DateTimeOffset Timestamp, string Symbol, decimal Price, long Size,
        long Id, string? Venue, string Source);
    private sealed record StreamResult(bool Ready, bool TranscriptComplete, int Connections, int Replays,
        string Outcome, ObservedTrade[] Trades);

    private static ObservedTrade[] ExpectedTrades() =>
    [
        new(SourceTime, Symbol, 100.25m, 4, 101, "V", "ALPACA"),
        new(new(2026, 3, 2, 14, 30, 1, TimeSpan.Zero), Symbol, 100.50m, 6, 205, "V", "ALPACA")
    ];

    private static StreamConnectionScript Connection(string trades, bool disconnect = false)
        => new([new(Authentication, [Authenticated]), new(Subscribe, [Acknowledged, trades])], disconnect);
    private static ProviderStreamScenario Scenario(string id, params StreamConnectionScript[] connections)
        => new(id, 1, "/v2/iex", connections);

    [Fact]
    public async Task AlpacaStream_DuplicateTrades_PreservesSourceTimeAndSingleEconomicEvent()
    {
        await using var sim = new ProviderStreamSimulation(Scenario("alpaca-stream-duplicate-timestamps",
            Connection($"[{FirstTrade},{FirstTrade},{NextTrade}]")));
        var publisher = new CapturedEvents();
        await using var client = new ObservedAlpacaClient(publisher, sim.Uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        client.SubscribeTrades(new(Symbol));

        await client.ConnectAsync(timeout.Token).WaitAsync(timeout.Token);
        await client.WaitForTradeMessagesAsync(3, timeout.Token);
        await sim.WaitForExchangeAsync(0, 1, timeout.Token);

        Certify("alpaca-stream-duplicate-timestamps", sim,
            new(true, true, 1, 1, "admitted", ExpectedTrades()), Result(client, sim, publisher, "admitted"));
        publisher.Events.Should().NotContain(x => x.Type == MarketEventType.Integrity,
            "Alpaca trade IDs are non-contiguous identities; 101 to 205 is not a missing-message proof");
        await client.DisconnectAsync(timeout.Token).WaitAsync(timeout.Token);
        client.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task AlpacaStream_Disconnect_ReauthenticatesAndResubscribesWithoutDuplicateTrade()
    {
        await using var sim = new ProviderStreamSimulation(Scenario("alpaca-stream-reconnect",
            Connection($"[{FirstTrade}]", disconnect: true), Connection($"[{FirstTrade},{NextTrade}]")));
        var publisher = new CapturedEvents();
        await using var client = new ObservedAlpacaClient(publisher, sim.Uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var gap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ConcurrentQueue<ProviderConnectionLifecycleState>();
        client.ReconnectionGapDetected += _ => gap.TrySetResult();
        client.ConnectionDiagnosticsChanged += snapshot => states.Enqueue(snapshot.LifecycleState);
        client.SubscribeTrades(new(Symbol));
        await client.ConnectAsync(timeout.Token).WaitAsync(timeout.Token);
        await client.WaitForTradeMessagesAsync(1, timeout.Token);
        await sim.WaitForExchangeAsync(0, 1, timeout.Token);

        await sim.DisconnectAsync(0, timeout.Token);
        await sim.WaitForExchangeAsync(1, 1, timeout.Token);
        await client.WaitForTradeMessagesAsync(3, timeout.Token);
        await gap.Task.WaitAsync(timeout.Token);
        await WaitForReadinessAsync(client, timeout.Token);

        states.Should().Contain(ProviderConnectionLifecycleState.Reconnecting);
        Certify("alpaca-stream-reconnect", sim,
            new(true, true, 2, 2, "recovered-with-gap", ExpectedTrades()), Result(client, sim, publisher, "recovered-with-gap"));
        await client.DisconnectAsync(timeout.Token).WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task AlpacaStream_EntitlementRejection_NeverPublishesReadiness()
    {
        await using var sim = new ProviderStreamSimulation(Scenario("alpaca-stream-entitlement",
            new StreamConnectionScript([new(Authentication, ["""[{"T":"error","code":409,"msg":"insufficient subscription"}]"""])])));
        var publisher = new CapturedEvents();
        await using var client = new ObservedAlpacaClient(publisher, sim.Uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var readiness = new ConcurrentQueue<bool>();
        client.ConnectionDiagnosticsChanged += snapshot => readiness.Enqueue(snapshot.IsConnected);
        client.SubscribeTrades(new(Symbol));

        await FluentActions.Awaiting(() => client.ConnectAsync(timeout.Token).WaitAsync(timeout.Token))
            .Should().ThrowAsync<AuthenticationException>();
        await sim.WaitForExchangeAsync(0, 0, timeout.Token);

        readiness.Should().NotContain(true);
        client.GetConnectionDiagnosticsSnapshot().LastFailureKind.Should().Be(ProviderFailureKind.AuthenticationOrAuthorizationFailure);
        Certify("alpaca-stream-entitlement", sim,
            new(false, true, 1, 0, "entitlement-rejected", []), Result(client, sim, publisher, "entitlement-rejected"));
    }

    [Fact]
    public async Task AlpacaStream_MismatchedAcknowledgment_NeverPublishesReadiness()
    {
        await using var sim = new ProviderStreamSimulation(Scenario("alpaca-stream-ack",
            new StreamConnectionScript([new(Authentication, [Authenticated]), new(Subscribe,
                ["""[{"T":"subscription","trades":["ZZWRONG"]}]"""])])));
        var publisher = new CapturedEvents();
        await using var client = new ObservedAlpacaClient(publisher, sim.Uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var readiness = new ConcurrentQueue<bool>();
        client.ConnectionDiagnosticsChanged += snapshot => readiness.Enqueue(snapshot.IsConnected);
        client.SubscribeTrades(new(Symbol));

        await FluentActions.Awaiting(() => client.ConnectAsync(timeout.Token).WaitAsync(timeout.Token))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*different subscription state*");
        await sim.WaitForExchangeAsync(0, 1, timeout.Token);

        readiness.Should().NotContain(true);
        Certify("alpaca-stream-ack", sim,
            new(false, true, 1, 1, "acknowledgment-rejected", []), Result(client, sim, publisher, "acknowledgment-rejected"));
    }

    [Fact]
    public async Task AlpacaStream_InterruptedAuthentication_RemainsIncomplete()
    {
        await using var sim = new ProviderStreamSimulation(Scenario("alpaca-stream-cancellation",
            new StreamConnectionScript([new(Authentication, []), new(Subscribe, [Acknowledged])])));
        var publisher = new CapturedEvents();
        await using var client = new ObservedAlpacaClient(publisher, sim.Uri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var readiness = new ConcurrentQueue<bool>();
        client.ConnectionDiagnosticsChanged += snapshot => readiness.Enqueue(snapshot.IsConnected);
        client.SubscribeTrades(new(Symbol));
        var connecting = client.ConnectAsync(caller.Token);
        await sim.WaitForExchangeAsync(0, 0, timeout.Token);

        caller.Cancel();
        await FluentActions.Awaiting(() => connecting.WaitAsync(timeout.Token)).Should().ThrowAsync<OperationCanceledException>();

        readiness.Should().NotContain(true);
        Certify("alpaca-stream-cancellation", sim,
            new(false, false, 1, 0, "caller-cancelled", []), Result(client, sim, publisher, "caller-cancelled"));
    }

    [Fact]
    public async Task StreamContract_WrongAuthentication_IsRefusedAndCannotComplete()
    {
        await using var sim = new ProviderStreamSimulation(Scenario("stream-defective-consumer", Connection($"[{FirstTrade}]")));
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(sim.Uri, timeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("""{"action":"subscribe","trades":["ZZSYN1"]}"""),
            WebSocketMessageType.Text, true, timeout.Token);

        (await sim.WaitForFailureAsync(timeout.Token)).Should().Be("stream-exchange-rejected");
        sim.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task StreamContract_Disposal_CancelsPendingExchangeWait()
    {
        var sim = new ProviderStreamSimulation(Scenario("stream-disposal", Connection($"[{FirstTrade}]")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = sim.WaitForExchangeAsync(0, 0, timeout.Token);
        await sim.DisposeAsync();
        await FluentActions.Awaiting(() => pending).Should().ThrowAsync<OperationCanceledException>();
        await sim.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamContract_Disposal_ObservesCloseHandshakeBeforeReleasingHost(bool serverInitiates)
    {
        await using var sim = new ProviderStreamSimulation(Scenario("stream-close-handshake",
            new StreamConnectionScript([new(Authentication, [Authenticated])])));
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(sim.Uri, timeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes(Authentication), WebSocketMessageType.Text, true, timeout.Token);
        await sim.WaitForExchangeAsync(0, 0, timeout.Token);
        var buffer = new byte[1024];
        var authentication = await socket.ReceiveAsync(buffer, timeout.Token);
        authentication.MessageType.Should().Be(WebSocketMessageType.Text);
        Encoding.UTF8.GetString(buffer, 0, authentication.Count).Should().Be(Authenticated);
        sim.Complete.Should().BeTrue();

        if (serverInitiates)
        {
            var stopping = sim.DisposeAsync().AsTask();
            var close = await socket.ReceiveAsync(buffer, timeout.Token);
            close.MessageType.Should().Be(WebSocketMessageType.Close);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "synthetic-peer-closed", timeout.Token);
            await stopping.WaitAsync(timeout.Token);
        }
        else
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "synthetic-peer-closed", timeout.Token);
            await sim.DisposeAsync();
        }

        sim.FailureCode.Should().BeNull();
        sim.Complete.Should().BeTrue("shutdown must neither erase nor invent transcript evidence");
    }

    [Fact]
    public void StreamContract_AbortFallback_ContainsOnlyAlreadyReleasedContextRace()
    {
        var socket = Substitute.For<WebSocket>();
        socket.State.Returns(WebSocketState.Open);
        socket.When(x => x.Abort()).Do(_ => throw new ObjectDisposedException("Collection"));
        FluentActions.Invoking(() => ProviderStreamSimulation.AbortActiveSocket(socket)).Should().NotThrow();
        socket.Received(1).Abort();

        var unexpected = Substitute.For<WebSocket>();
        unexpected.State.Returns(WebSocketState.Open);
        unexpected.When(x => x.Abort()).Do(_ => throw new InvalidOperationException("synthetic-cleanup-defect"));
        FluentActions.Invoking(() => ProviderStreamSimulation.AbortActiveSocket(unexpected))
            .Should().Throw<InvalidOperationException>().WithMessage("synthetic-cleanup-defect");
    }

    private static StreamResult Result(ObservedAlpacaClient client, ProviderStreamSimulation sim,
        CapturedEvents publisher, string outcome)
        => new(client.GetConnectionDiagnosticsSnapshot().IsConnected, sim.Complete, sim.ConnectionCount,
            client.ReplayAttempts, outcome, publisher.Events.Where(x => x.Type == MarketEventType.Trade).Select(evt =>
            {
                var trade = (Trade)evt.Payload;
                return new ObservedTrade(trade.Timestamp, trade.Symbol, trade.Price, trade.Size,
                    trade.SequenceNumber, trade.Venue, evt.Source);
            }).ToArray());

    private static void Certify(string name, ProviderStreamSimulation sim, StreamResult expected, StreamResult actual)
    {
        var expectedBytes = JsonSerializer.SerializeToUtf8Bytes(expected);
        var actualBytes = JsonSerializer.SerializeToUtf8Bytes(actual);
        OfflineProviderCertification.CheckIndependent(name, sim.ScenarioDigest,
            sim.FailureCode is null && expectedBytes.AsSpan().SequenceEqual(actualBytes),
            CertificationReportStore.Digest(expectedBytes), CertificationReportStore.Digest(actualBytes))
            .Outcome.Should().Be(CertificationOutcome.Passed);
    }

    private static async Task WaitForReadinessAsync(ObservedAlpacaClient client, CancellationToken ct)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDiagnostics(WebSocketConnectionDiagnostics snapshot)
        { if (snapshot.IsConnected) ready.TrySetResult(); }
        client.ConnectionDiagnosticsChanged += OnDiagnostics;
        try
        {
            if (!client.GetConnectionDiagnosticsSnapshot().IsConnected)
                await ready.Task.WaitAsync(ct);
        }
        finally { client.ConnectionDiagnosticsChanged -= OnDiagnostics; }
    }

    private sealed class CapturedEvents : IMarketEventPublisher
    {
        private readonly ConcurrentQueue<DomainMarketEvent> _events = new();
        public IReadOnlyList<DomainMarketEvent> Events => _events.ToArray();
        public bool TryPublish(in DomainMarketEvent evt) { _events.Enqueue(evt); return true; }
    }

    private sealed class ObservedAlpacaClient(CapturedEvents publisher, Uri uri)
        : AlpacaMarketDataClient(new TradeDataCollector(publisher), new QuoteCollector(publisher),
            new AlpacaOptions(KeyId: Key, SecretKey: Secret, SubscribeQuotes: false),
            WebSocketConnectionConfig.Default with
            {
                MaxRetries = 1,
                MaxReconnectAttempts = 1,
                RetryBaseDelay = TimeSpan.Zero,
                MaxRetryDelay = TimeSpan.Zero,
                OperationTimeout = TimeSpan.FromSeconds(5)
            })
    {
        private readonly TaskCompletionSource[] _tradeMessages = Enumerable.Range(0, 32)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        private int _received;
        private int _replays;
        public int ReplayAttempts => Volatile.Read(ref _replays);
        protected override Uri BuildWebSocketUri() => uri.IsLoopback && uri.Scheme == "ws"
            ? uri : throw new InvalidOperationException("Synthetic streaming client requires its loopback transport.");
        protected override async Task ResubscribeAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _replays);
            await base.ResubscribeAsync(ct);
        }
        protected override void HandleMessage(JsonElement element)
        {
            base.HandleMessage(element);
            if (element.TryGetProperty("T", out var type) && type.ValueEquals("t"))
            {
                var index = Interlocked.Increment(ref _received) - 1;
                if (index < _tradeMessages.Length)
                    _tradeMessages[index].TrySetResult();
            }
        }
        public Task WaitForTradeMessagesAsync(int count, CancellationToken ct) => _tradeMessages[count - 1].Task.WaitAsync(ct);
    }
}
