// SYNTHETIC DATA ONLY. This transport never connects to a provider or replays captured traffic.
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Settings;
using WireMock.WebSockets;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

internal sealed record StreamExchange(string ExpectedRequestJson, IReadOnlyList<string> Responses);
internal sealed record StreamConnectionScript(IReadOnlyList<StreamExchange> Exchanges, bool RequiresDisconnect = false);

/// <summary>SYNTHETIC DATA ONLY. Bounded provider messages, without remote URLs, proxying,
/// executable templates or real-time clock assertions. Each connection starts with its own script.</summary>
internal sealed record ProviderStreamScenario(string Id, int Version, string Path,
    IReadOnlyList<StreamConnectionScript> Connections)
{
    public const int MaximumMessageBytes = 16_384;
    [JsonIgnore]
    public string Digest => CertificationReportStore.Digest(JsonSerializer.SerializeToUtf8Bytes(Snapshot()));

    public ProviderStreamScenario Snapshot()
    {
        if (!CertificationReportStore.SafeToken(Id) || Version < 1 || string.IsNullOrEmpty(Path)
            || Path.Length > 256 || !Path.StartsWith('/') || Path.StartsWith("//", StringComparison.Ordinal)
            || Path.IndexOfAny(['*', '?', '\\', '#', '%']) >= 0 || Path.Any(char.IsControl)
            || Path.StartsWith("/__admin", StringComparison.OrdinalIgnoreCase)
            || Connections is null || Connections.Count is < 1 or > 8)
            throw new ArgumentException("Invalid bounded synthetic stream scenario.");
        if (Connections.Take(Connections.Count - 1).Any(connection => connection is null || !connection.RequiresDisconnect))
            throw new ArgumentException("Each reconnect requires an explicit preceding disconnect.");
        var totalBytes = 0;
        foreach (var connection in Connections)
        {
            if (connection?.Exchanges is null || connection.Exchanges.Count is < 1 or > 32)
                throw new ArgumentException("Invalid bounded stream connection.");
            foreach (var exchange in connection.Exchanges)
            {
                if (exchange is null || exchange.Responses is null || exchange.Responses.Count > 32)
                    throw new ArgumentException("Invalid bounded stream exchange.");
                ValidateJson(exchange.ExpectedRequestJson, requireObject: true);
                totalBytes += Encoding.UTF8.GetByteCount(exchange.ExpectedRequestJson);
                foreach (var response in exchange.Responses)
                {
                    ValidateJson(response, requireObject: false);
                    totalBytes += Encoding.UTF8.GetByteCount(response);
                }
                if (totalBytes > 1_000_000)
                    throw new ArgumentException("Synthetic stream scenario exceeds the byte budget.");
            }
        }
        return this with
        {
            Connections = Array.AsReadOnly(Connections.Select(connection => connection with
            {
                Exchanges = Array.AsReadOnly(connection.Exchanges.Select(exchange => exchange with
                {
                    Responses = Array.AsReadOnly(exchange.Responses.ToArray())
                }).ToArray())
            }).ToArray())
        };
    }

    internal static void ValidateJson(string json, bool requireObject)
    {
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaximumMessageBytes)
            throw new ArgumentException("Stream JSON is empty or exceeds the message limit.");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (requireObject && document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected stream requests must be JSON objects.");
        RejectDuplicates(document.RootElement);
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new ArgumentException("Stream JSON contains duplicate properties.");
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                RejectDuplicates(item);
    }
}

/// <summary>WireMock.NET 2.36 native WebSocket transport. A test receives only this instance's
/// loopback URI. Requests must match the exact JSON contract; failures never retain raw messages.
/// Disconnect is explicitly released after a consumer barrier, rather than racing socket timing.</summary>
internal sealed class ProviderStreamSimulation : IDisposable, IAsyncDisposable
{
    private readonly WireMockServer _server;
    private readonly ProviderStreamScenario _scenario;
    private readonly object _sync = new();
    private readonly Dictionary<Guid, ConnectionState> _connections = new();
    private readonly TaskCompletionSource[][] _exchanges;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly TaskCompletionSource<string> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lazy<Task> _disposeTask;
    private string? _failureCode;
    private int _disposed;

    private sealed class ConnectionState(int index, IWebSocketContext context)
    {
        public int Index { get; } = index;
        public IWebSocketContext Context { get; } = context;
        public int NextExchange { get; set; }
        public bool Disconnected { get; set; }
        public bool Sending { get; set; }
    }

    public ProviderStreamSimulation(ProviderStreamScenario scenario)
    {
        _scenario = scenario.Snapshot();
        _lifetimeToken = _lifetime.Token;
        _disposeTask = new(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        _exchanges = _scenario.Connections.Select(connection => connection.Exchanges.Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray()).ToArray();
        _server = WireMockServer.Start(new WireMockServerSettings
        {
            StartAdminInterface = false,
            ReadStaticMappings = false,
            WatchStaticMappings = false,
            AllowCSharpCodeMatcher = false,
            AdditionalServiceRegistration = services => services.Configure<HostOptions>(options =>
                options.ShutdownTimeout = TimeSpan.FromSeconds(5)),
            WebSocketSettings = new() { MaxConnections = 8 }
        });
        try
        {
            if (_server.Urls.Any(url => !new Uri(url).IsLoopback))
                throw new InvalidOperationException("Synthetic stream must bind only to loopback.");
            Uri = new UriBuilder("ws", "127.0.0.1", _server.Ports.Single(), _scenario.Path).Uri;
            _server.Given(Request.Create().WithPath(_scenario.Path).UsingGet().WithWebSocketUpgrade())
                .RespondWith(Response.Create().WithWebSocket(builder => builder
                    .WithMaxMessageSize(ProviderStreamScenario.MaximumMessageBytes)
                    .WithCloseTimeout(TimeSpan.FromSeconds(30))
                    .WithMessageHandler(HandleAsync)));
        }
        catch { _server.Dispose(); _lifetime.Dispose(); throw; }
    }

    public Uri Uri { get; }
    public string ScenarioDigest => _scenario.Digest;
    public int ConnectionCount { get { lock (_sync) return _connections.Count; } }
    public string? FailureCode { get { lock (_sync) return _failureCode; } }
    public bool Complete
    {
        get
        {
            lock (_sync)
                return _failureCode is null && _connections.Count == _scenario.Connections.Count
                    && _connections.Values.All(state => !state.Sending
                        && state.NextExchange == _scenario.Connections[state.Index].Exchanges.Count
                        && (!_scenario.Connections[state.Index].RequiresDisconnect || state.Disconnected));
        }
    }

    public Task WaitForExchangeAsync(int connection, int exchange, CancellationToken ct)
        => _exchanges[connection][exchange].Task.WaitAsync(ct);
    public Task<string> WaitForFailureAsync(CancellationToken ct) => _failure.Task.WaitAsync(ct);

    public async Task DisconnectAsync(int connection, CancellationToken ct)
    {
        ConnectionState state;
        lock (_sync)
        {
            state = _connections.Values.Single(x => x.Index == connection);
            if (!_scenario.Connections[connection].RequiresDisconnect || state.Sending || state.Disconnected
                || state.NextExchange != _scenario.Connections[connection].Exchanges.Count)
                throw new InvalidOperationException("Disconnect is not the next scripted stream action.");
            state.Disconnected = true;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            await state.Context.WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,
                "synthetic-reconnect", linked.Token).ConfigureAwait(false);
        }
        catch { lock (_sync) _failureCode ??= "disconnect-not-delivered"; throw; }
    }

    private async Task HandleAsync(WebSocketMessage message, IWebSocketContext context)
    {
        ConnectionState? state = null;
        var failureCode = "stream-exchange-rejected";
        try
        {
            StreamExchange exchange;
            lock (_sync)
            {
                if (_disposed != 0)
                    return;
                if (!_connections.TryGetValue(context.ConnectionId, out state))
                {
                    if (_connections.Count >= _scenario.Connections.Count
                        || _connections.Values.Any(x => _scenario.Connections[x.Index].RequiresDisconnect && !x.Disconnected))
                    {
                        failureCode = "unexpected-stream-connection";
                        throw new InvalidDataException(failureCode);
                    }
                    state = new(_connections.Count, context);
                    _connections.Add(context.ConnectionId, state);
                }
                if (_failureCode is not null || state.Disconnected || state.Sending
                    || state.NextExchange >= _scenario.Connections[state.Index].Exchanges.Count)
                {
                    failureCode = "unexpected-stream-request";
                    throw new InvalidDataException(failureCode);
                }
                exchange = _scenario.Connections[state.Index].Exchanges[state.NextExchange];
                state.Sending = true;
            }
            // WireMock invokes the callback per received frame. Refuse fragmented or binary
            // control input explicitly; these scripts certify bounded JSON text messages only.
            if (message.MessageType != WebSocketMessageType.Text || !message.EndOfMessage || message.Text is null)
                throw new InvalidDataException("unsupported-stream-frame");
            ProviderStreamScenario.ValidateJson(message.Text, requireObject: true);
            using var expected = JsonDocument.Parse(exchange.ExpectedRequestJson);
            using var actual = JsonDocument.Parse(message.Text);
            if (!JsonElement.DeepEquals(expected.RootElement, actual.RootElement))
                throw new InvalidDataException("stream-request-mismatch");
            foreach (var response in exchange.Responses)
                await context.SendAsync(response, _lifetimeToken).ConfigureAwait(false);
            lock (_sync)
            {
                state.Sending = false;
                _exchanges[state.Index][state.NextExchange++].TrySetResult();
            }
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException
            or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            lock (_sync)
            {
                if (state is not null)
                    state.Sending = false;
                RecordFailure(failureCode);
            }
            await CloseRejectedConnectionAsync(context).ConfigureAwait(false);
        }
    }

    private void RecordFailure(string code)
    {
        _failureCode ??= code;
        _failure.TrySetResult(_failureCode);
    }

    private static async Task CloseRejectedConnectionAsync(IWebSocketContext context)
    {
        try
        {
            // This callback owns the receive operation. Complete its close handshake before
            // WireMock releases the HTTP request; never leave an async-void abort callback.
            await context.CloseAsync(WebSocketCloseStatus.PolicyViolation, "synthetic-script-rejected",
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or WebSocketException)
        {
            // The peer can already have disconnected. Its rejected transcript remains failed.
        }
        catch (TimeoutException)
        {
            // Still inside the owned request callback. No cancellation timer calls Abort later.
            AbortActiveSocket(context.WebSocket);
        }
    }

    internal static void AbortActiveSocket(WebSocket socket)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseSent or WebSocketState.CloseReceived)
                socket.Abort();
        }
        catch (ObjectDisposedException)
        {
            // A registry snapshot can outlive its ASP.NET request. Only this cleanup race is ignored.
        }
    }

    public ValueTask DisposeAsync() => new(_disposeTask.Value);

    private async Task DisposeCoreAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _failure.TrySetCanceled();
        foreach (var completion in _exchanges.SelectMany(x => x))
            completion.TrySetCanceled();
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (_server.GetWebSocketConnections() is { Count: > 0 } active)
            {
                foreach (var connection in active)
                {
                    try
                    {
                        if (connection.WebSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                            await connection.WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,
                                "synthetic-dispose", CancellationToken.None).WaitAsync(shutdown.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is ObjectDisposedException or WebSocketException
                        || (exception is OperationCanceledException { InnerException: ObjectDisposedException }
                            && !shutdown.IsCancellationRequested))
                    {
                        // Already-closed peers leave the registry when WireMock finishes its request.
                        // ManagedWebSocket reports a close frame written to a completed response as a
                        // cancellation wrapping ObjectDisposedException; a real shutdown timeout still fails.
                    }
                }
                await Task.Delay(10, shutdown.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            lock (_sync)
                RecordFailure("stream-shutdown-failed");
            foreach (var connection in _server.GetWebSocketConnections())
                AbortActiveSocket(connection.WebSocket);
            throw;
        }
        finally
        {
            // Dispose starts StopAsync without awaiting it in WireMock 2.36. Stop explicitly
            // observes host shutdown, after all request callbacks have left the registry.
            try
            { _server.Stop(); }
            finally
            {
                _server.Dispose();
                _lifetime.Cancel();
                _lifetime.Dispose();
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
