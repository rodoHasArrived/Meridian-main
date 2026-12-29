using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Authentication;
using FluentAssertions;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.NYSE;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Infrastructure.Resilience;
using Meridian.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// How the real provider clients behave around an outage: a silent server, refused and missing
/// credentials, unreadable records, log volume and the configured reconnect limit.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StreamingFeedOutageTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ConnectionWithoutSubscriptions_IsNotLostWhenTheServerIsSilent()
    {
        await using var server = await FeedServer.StartAsync();
        await using var client = new SilentAlpacaClient(server.WebSocketUri)
        {
            ControlAcknowledgmentTimeout = TimeSpan.FromSeconds(1)
        };
        await client.ConnectAsync().WaitAsync(TestTimeout);

        // The WebSocket transport handles PING/PONG. After ten keepalive intervals
        // there must still be no binary or text application messages.
        await Assert.ThrowsAsync<TimeoutException>(() => server.FirstMessage.WaitAsync(TimeSpan.FromMilliseconds(500)));
        client.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeTrue(
            "a failed-over primary has no subscriptions and hears nothing until it is active again");
        server.Connections.Should().Be(1);

        client.SubscribeTrades(new SymbolConfig("AAPL")).Should().BePositive();
        (await server.FirstMessage.WaitAsync(TestTimeout)).Should().Be(WebSocketMessageType.Text);
        await WaitUntilAsync(() => client.GetConnectionDiagnosticsSnapshot().LifecycleState
            is not ProviderConnectionLifecycleState.Connected);
        client.GetConnectionDiagnosticsSnapshot().ActiveSubscriptions.Should().Be(0);
    }

    [Fact]
    public async Task SilentTransport_MissingProtocolPongDisconnectsEvenWithoutTrades()
    {
        await using var server = await FeedServer.StartAsync();
        server.PauseReads = true;
        await using var client = new SilentAlpacaClient(server.WebSocketUri);
        await client.ConnectAsync().WaitAsync(TestTimeout);
        client.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeTrue();
        await WaitUntilAsync(() => !client.GetConnectionDiagnosticsSnapshot().IsConnected);
        server.Connections.Should().Be(1);
    }

    [Fact]
    public async Task ConnectionClosedWhileItsReconnectIsStillHandled_IsReconnectedAgain()
    {
        await using var server = await FeedServer.StartAsync();
        await using var client = new SilentAlpacaClient(server.WebSocketUri, FastReconnect);
        await client.ConnectAsync().WaitAsync(TestTimeout);
        var handled = 0;
        client.ReconnectionGapDetected += _ =>
        {
            // The server drops the first reconnected socket before its handlers are done.
            if (Interlocked.Increment(ref handled) == 1)
            {
                server.DropConnections();
                SpinWait.SpinUntil(() => client.GetConnectionDiagnosticsSnapshot().LifecycleState
                    is not ProviderConnectionLifecycleState.Connected, TestTimeout).Should().BeTrue();
                Thread.Sleep(100);
            }
        };

        server.DropConnections();

        await WaitUntilAsync(() => server.Connections == 3 && client.GetConnectionDiagnosticsSnapshot().IsConnected);
    }

    [Fact]
    public async Task FailedFirstConnection_CanBeRetriedInTheBackground()
    {
        await using var server = await FeedServer.StartAsync();
        server.AcceptToken = "nobody-yet";
        await using var client = new SilentAlpacaClient(server.WebSocketUri, FastReconnect);
        await FluentActions.Awaiting(() => client.ConnectAsync().WaitAsync(TestTimeout)).Should().ThrowAsync<WebSocketException>();

        ((IFailedConnectRetry)client).TryReconnectAfterFailedConnect().Should().BeTrue();
        await WaitUntilAsync(() => client.GetConnectionDiagnosticsSnapshot().ReconnectAttempts >= 2);
        server.AcceptToken = null;

        await WaitUntilAsync(() => client.GetConnectionDiagnosticsSnapshot().IsConnected);
        ((IFailedConnectRetry)client).TryReconnectAfterFailedConnect().Should().BeFalse("it is connected");
    }

    [Fact]
    public async Task SocketClosedJustBeforeTheConnectionCounts_IsReportedAsLost()
    {
        await using var manager = new WebSocketConnectionManager("test", FastReconnect);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ConnectionLost += () =>
        {
            lost.TrySetResult();
            return Task.CompletedTask;
        };
        var supervisor = (ProviderConnectionSupervisor)ReadField(manager, "_supervisor");

        // The transaction has made its last check of the socket when the close arrives; the receive
        // loop's report then comes too early to count.
        await supervisor.ConnectAsync(_ =>
        {
            var socket = new ClientWebSocket();
            socket.Abort();
            WriteField(manager, "_webSocket", socket);
            supervisor.MarkConnectionLost().Should().BeFalse();
            return Task.CompletedTask;
        });

        await lost.Task.WaitAsync(TestTimeout);
        supervisor.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Degraded);
    }

    [Fact]
    public async Task Nyse_RevokedToken_IsReplacedOnce_AndTheConnectionSucceeds()
    {
        await using var server = await FeedServer.StartAsync();
        server.AcceptToken = "token-2";
        await using var source = CreateNyse(server);

        await source.ConnectAsync().WaitAsync(TestTimeout);

        source.IsConnected.Should().BeTrue();
        server.TokensIssued.Should().Be(2);
    }

    [Fact]
    public async Task Nyse_RefusedFreshToken_IsAnAuthenticationFailure()
    {
        await using var server = await FeedServer.StartAsync();
        server.AcceptToken = "none";
        await using var source = CreateNyse(server);

        await FluentActions.Awaiting(() => source.ConnectAsync().WaitAsync(TestTimeout))
            .Should().ThrowAsync<AuthenticationException>();

        server.TokensIssued.Should().Be(2, "one fresh token is tried before giving up");
        source.GetConnectionDiagnosticsSnapshot().LastFailureKind.Should().Be(
            ProviderFailureKind.AuthenticationOrAuthorizationFailure, "a transient failure would be retried without an end");
    }

    [Fact]
    public async Task Nyse_TokenResponseWithoutAToken_IsRetryable()
    {
        await using var server = await FeedServer.StartAsync();
        server.TokenResponse = "{}";
        await using var source = CreateNyse(server);

        var failure = await Record.ExceptionAsync(() => source.ConnectAsync().WaitAsync(TestTimeout));

        failure.Should().NotBeNull();
        ProviderFailureClassifier.IsRetryable(ProviderFailureClassifier.Classify(failure!)).Should().BeTrue();
    }

    [Theory]
    [InlineData("""[{"T":"t","S":"SPY","i":7,"p":"450.25","s":100,"t":"2024-01-15T14:30:00Z","x":"N"}]""")]
    [InlineData("""[{"T":"t","S":"SPY","p":450.25,"s":100,"t":"2024-01-15T14:30:00Z","x":"N"}]""")]
    [InlineData("""[{"T":"q","S":"SPY","bp":450.24,"bs":2,"ap":450.26,"as":1,"t":"yesterday"}]""")]
    public async Task Alpaca_UnreadableRecordInAValidFrame_CountsAsAParseFailure(string frame)
    {
        await using var client = new SilentAlpacaClient(new Uri("ws://127.0.0.1:1/"));

        await client.ReceiveAsync(frame);

        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
    }

    [Theory]
    [InlineData(false, 11, LogLevel.Debug)]
    [InlineData(false, 16, LogLevel.Warning)]
    [InlineData(true, 11, LogLevel.Debug)]
    [InlineData(true, 16, LogLevel.Error)]
    public async Task Robinhood_LongOutage_ThinsOutItsOwnLogLines(bool unreachable, int attempt, LogLevel expected)
    {
        var logger = new RecordingLogger<RobinhoodMarketDataClient>();
        await using var client = new RobinhoodMarketDataClient(
            new HttpFactory(() => new HttpClient(new OutageHandler(unreachable))),
            new QuoteCollector(new TestMarketEventPublisher()),
            logger,
            "synthetic-token");
        client.SubscribeQuotes(new SymbolConfig("AAPL")).Should().BePositive();
        var supervisor = ReadField(client, "_connectionSupervisor");
        WriteField(supervisor, "_isReconnecting", true);
        WriteField(supervisor, "_reconnectAttempts", attempt);
        logger.Levels.Clear();

        var poll = (Task<bool>)typeof(RobinhoodMarketDataClient)
            .GetMethod("PollOnceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(client, [CancellationToken.None])!;

        (await poll).Should().BeFalse();
        logger.Levels.Should().Equal(expected);
        WriteField(supervisor, "_isReconnecting", false);
    }

    [Theory]
    [InlineData(null, -1)]
    [InlineData(4, 4)]
    [InlineData(0, 0)]
    public async Task ConfiguredReconnectLimit_ReachesEveryStreamingProvider(int? configured, int expected)
    {
        await using var services = CreateFactoryServices(new NYSEOptions());
        var factory = CreateFactory(services, configured);

        ReconnectLimit(factory.CreateAlpacaStreamingClient(), "_connectionManager", "_supervisor").Should().Be(expected);
        ReconnectLimit(factory.CreatePolygonStreamingClient(), "_connectionManager", "_supervisor").Should().Be(expected);
        ReconnectLimit(factory.CreateRobinhoodStreamingClient(), "_connectionSupervisor").Should().Be(expected);
        ReconnectLimit(factory.CreateNyseStreamingClient(), "_source", "_wsManager", "_supervisor").Should().Be(expected);
    }

    [Fact]
    public async Task NyseOwnReconnectLimit_WinsOverTheSharedOne()
    {
        await using var services = CreateFactoryServices(new NYSEOptions { MaxReconnectAttempts = 7 });

        ReconnectLimit(CreateFactory(services, 4).CreateNyseStreamingClient(), "_source", "_wsManager", "_supervisor")
            .Should().Be(7);
    }

    private static NYSEDataSource CreateNyse(FeedServer server) => new(
        new NYSEOptions
        {
            ApiKey = "synthetic-key",
            ApiSecret = "synthetic-secret",
            BaseUrl = server.HttpUri.ToString(),
            WebSocketUrl = server.WebSocketUri.ToString()
        },
        new HttpFactory(static () => new HttpClient()));

    private static ServiceProvider CreateFactoryServices(NYSEOptions nyse)
    {
        var publisher = new TestMarketEventPublisher();
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IHttpClientFactory>(new HttpFactory(static () => new HttpClient()))
            .AddSingleton<IMarketEventPublisher>(publisher)
            .AddSingleton(new TradeDataCollector(publisher))
            .AddSingleton(new QuoteCollector(publisher))
            .AddSingleton(new MarketDepthCollector(publisher, requireExplicitSubscription: false))
            .AddSingleton(nyse)
            .BuildServiceProvider();
    }

    private static ProviderFactory CreateFactory(IServiceProvider services, int? maxReconnectAttempts) => new(
        new AppConfig(
            Alpaca: new AlpacaOptions("synthetic-key", "synthetic-secret"),
            Polygon: new PolygonOptions(ApiKey: "synthetic-polygon-key-000000"),
            DataSources: new DataSourcesConfig { MaxReconnectAttempts = maxReconnectAttempts }),
        new EnvironmentCredentialResolver(),
        services: services);

    private static int ReconnectLimit(object client, params string[] path)
        => (int)ReadField(path.Aggregate(client, ReadField), "_maxReconnectAttempts");

    private static object ReadField(object target, string name) => FindField(target, name).GetValue(target)!;

    private static void WriteField(object target, string name, object value) => FindField(target, name).SetValue(target, value);

    private static FieldInfo FindField(object target, string name)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is { } field)
                return field;
        }

        throw new InvalidOperationException($"{target.GetType().Name} has no field {name}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static WebSocketConnectionConfig FastReconnect => WebSocketConnectionConfig.Default with
    {
        MaxRetries = 1,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10),
        MaxRetryDelay = TimeSpan.FromMilliseconds(20)
    };

    /// <summary>The real client, by default with short heartbeats, on a server that never answers.</summary>
    private sealed class SilentAlpacaClient(Uri uri, WebSocketConnectionConfig? config = null) : AlpacaMarketDataClient(
        new TradeDataCollector(new TestMarketEventPublisher()),
        new QuoteCollector(new TestMarketEventPublisher()),
        new AlpacaOptions("synthetic-key", "synthetic-secret"),
        config ?? WebSocketConnectionConfig.Default with
        {
            MaxReconnectAttempts = 0,
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
            HeartbeatTimeout = TimeSpan.FromSeconds(1)
        })
    {
        public Task ReceiveAsync(string message) => HandleMessageAsync(message);
        protected override Uri BuildWebSocketUri() => uri;
        protected override Task AuthenticateAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class HttpFactory(Func<HttpClient> create) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => create();
    }

    private sealed class OutageHandler(bool unreachable) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => unreachable
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("host unreachable"))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<LogLevel> Levels { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Enqueue(logLevel);
    }

    /// <summary>
    /// An OAuth endpoint that issues token-1, token-2 and so on, and a WebSocket endpoint that sends
    /// nothing. With <see cref="AcceptToken"/> set, a handshake with any other token gets 401.
    /// </summary>
    private sealed class FeedServer(WebApplication application) : IAsyncDisposable
    {
        private int _tokensIssued;
        private int _connections;
        private readonly TaskCompletionSource<WebSocketMessageType> _firstMessage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile WebSocket? _socket;

        /// <summary>Closes the current connection from the server's side.</summary>
        public void DropConnections() => _socket!.Abort();

        public string? AcceptToken { get; set; }
        public string? TokenResponse { get; set; }
        public int TokensIssued => Volatile.Read(ref _tokensIssued);
        public int Connections => Volatile.Read(ref _connections);
        public Task<WebSocketMessageType> FirstMessage => _firstMessage.Task;
        public bool PauseReads { get; set; }
        public Uri HttpUri => new(application.Urls.Single());
        public Uri WebSocketUri => new(application.Urls.Single().Replace("http://", "ws://", StringComparison.Ordinal));

        public static async Task<FeedServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var server = new FeedServer(app);
            app.UseWebSockets();
            app.Run(server.HandleAsync);
            await app.StartAsync();
            return server;
        }

        private async Task HandleAsync(HttpContext context)
        {
            if (context.Request.Path == "/oauth/token")
            {
                var token = $"token-{Interlocked.Increment(ref _tokensIssued)}";
                await context.Response.WriteAsync(
                    TokenResponse ?? $$"""{"access_token":"{{token}}","token_type":"bearer","expires_in":3600}""");
                return;
            }

            if (AcceptToken is not null && context.Request.Headers.Authorization != $"Bearer {AcceptToken}")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            _socket = socket;
            Interlocked.Increment(ref _connections);
            var buffer = new byte[4096];
            try
            {
                // ManagedWebSocket processes PING only while a read is in progress.
                if (PauseReads)
                    await _resume.Task.WaitAsync(context.RequestAborted);
                while (true)
                {
                    var received = await socket.ReceiveAsync(buffer, context.RequestAborted);
                    if (received.MessageType != WebSocketMessageType.Close)
                    {
                        _firstMessage.TrySetResult(received.MessageType);
                        continue;
                    }
                    if (socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", context.RequestAborted);
                    return;
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
            {
                // The client dropped the connection.
            }
        }

        public async ValueTask DisposeAsync()
        {
            _resume.TrySetResult();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await application.StopAsync(shutdown.Token);
            await application.DisposeAsync();
        }
    }
}
