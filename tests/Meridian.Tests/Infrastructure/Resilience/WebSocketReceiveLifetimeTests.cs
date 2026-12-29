using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Infrastructure.Resilience;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Meridian.Tests.Infrastructure.Resilience;

public sealed class WebSocketReceiveLifetimeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InterruptedDisconnect_DetachesPendingInitialization_AndAllowsFreshConnect(
        bool reconnect, bool callerCancels)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var peer = await Loopback.StartAsync(ct);
        var config = new WebSocketConnectionConfig
        {
            UseProtocolKeepAlive = true,
            RetryBaseDelay = TimeSpan.FromMilliseconds(10)
        };
        await using var manager = new WebSocketConnectionManager("test", config, logger: null,
            shutdownTimeout: TimeSpan.FromMilliseconds(callerCancels ? 10000 : 500));
        if (reconnect)
        {
            await manager.ConnectAsync(peer.Endpoint, ct: ct);
            await peer.NextAsync(ct);
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task InitializeAsync(CancellationToken _)
        {
            manager.StartReceiveLoop(_ => Task.CompletedTask);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        }

        Task pending = reconnect
            ? manager.TryReconnectAsync(peer.Endpoint, configureSocket: null, initializeConnection: InitializeAsync, ct)
            : manager.ConnectAsync(peer.Endpoint, configureSocket: null, initializeConnection: InitializeAsync, ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            var connection = await peer.NextAsync(ct);
            using var caller = new CancellationTokenSource();
            var stopping = manager.DisconnectAsync(caller.Token);
            if (callerCancels)
            {
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => stopping.WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            else
            {
                await stopping.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            manager.State.Should().Be(WebSocketState.None);
            manager.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Disconnected);
            manager.IsReconnecting.Should().BeFalse();
            await connection.Closed.WaitAsync(TimeSpan.FromSeconds(5), ct);
            pending.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        if (reconnect)
            (await ((Task<bool>)pending).WaitAsync(ct)).Should().BeFalse();
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(ct));
        await manager.ConnectAsync(peer.Endpoint, ct: ct);
        manager.IsConnected.Should().BeTrue();
        await manager.DisconnectAsync(ct);
    }

    [Fact]
    public async Task BinaryFrameOnTextOnlyFeed_DuringInitialization_RejectsReadiness()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await using var peer = await Loopback.StartAsync(ct);
        var config = new WebSocketConnectionConfig { RequireTextMessages = true, UseProtocolKeepAlive = true };
        await using var manager = new WebSocketConnectionManager("test", config);
        var connected = false;
        manager.DiagnosticsChanged += snapshot => connected |= snapshot.IsConnected;

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.ConnectAsync(peer.Endpoint,
            configureSocket: null, initializeConnection: async _ =>
            {
                var connection = await peer.NextAsync(ct);
                manager.StartReceiveLoop(_ => Task.CompletedTask);
                var receive = ReceiveTask(manager);
                await connection.SendBinaryAsync("wrong wire format", ct);
                await receive.WaitAsync(ct);
            }, ct));

        connected.Should().BeFalse();
        manager.IsConnected.Should().BeFalse();
        manager.State.Should().Be(WebSocketState.None);
        manager.GetDiagnosticsSnapshot().ParseFailures.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecodeCompletingAfterReconnect_CannotPublishOrFaultReplacement(bool reject)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var peer = await Loopback.StartAsync(ct);
        using var release = new ManualResetEventSlim();
        var decoder = new PausedDecoder(release, reject, ct);
        var config = new WebSocketConnectionConfig { BinaryCodec = decoder, UseProtocolKeepAlive = true };
        await using var manager = new WebSocketConnectionManager("test", config, logger: null,
            shutdownTimeout: TimeSpan.FromMilliseconds(500));
        var messages = new ConcurrentQueue<string>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task OnMessageAsync(string message)
        {
            messages.Enqueue(message);
            if (message == "fresh")
                received.TrySetResult();
            return Task.CompletedTask;
        }

        await manager.ConnectAsync(peer.Endpoint, ct: ct);
        var old = await peer.NextAsync(ct);
        manager.StartReceiveLoop(OnMessageAsync);
        var oldReceive = ReceiveTask(manager);
        try
        {
            await old.SendBinaryAsync("old", ct);
            await decoder.Entered.Task.WaitAsync(ct);
            await manager.DisconnectAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await manager.ConnectAsync(peer.Endpoint, ct: ct);
            manager.StartReceiveLoop(OnMessageAsync);
        }
        finally
        {
            release.Set();
        }

        await oldReceive.WaitAsync(ct);
        messages.Should().BeEmpty();
        var snapshot = manager.GetDiagnosticsSnapshot();
        snapshot.IsConnected.Should().BeTrue();
        snapshot.LastMessageReceivedAt.Should().BeNull();
        snapshot.LastHeartbeatReceivedAt.Should().BeNull();
        snapshot.LastError.Should().BeNull();
        snapshot.ParseFailures.Should().Be(0);
        var replacement = await peer.NextAsync(ct);
        await replacement.SendBinaryAsync("fresh", ct);
        await received.Task.WaitAsync(ct);
        messages.Should().Equal("fresh");
    }

    private static Task ReceiveTask(WebSocketConnectionManager manager)
        => (Task)typeof(WebSocketConnectionManager)
            .GetField("_receiveTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;

    private sealed class PausedDecoder(ManualResetEventSlim release, bool reject, CancellationToken ct)
        : IWebSocketBinaryCodec
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public byte[] Encode(string message) => Encoding.UTF8.GetBytes(message);

        public string Decode(ReadOnlySpan<byte> payload)
        {
            if (payload.SequenceEqual("old"u8))
            {
                Entered.TrySetResult();
                release.Wait(ct);
                if (reject)
                    throw new InvalidDataException("Rejected frame from the old connection.");
            }
            return Encoding.UTF8.GetString(payload);
        }
    }

    private sealed record Connection(WebSocket Socket, Task Closed)
    {
        public Task SendBinaryAsync(string message, CancellationToken ct)
            => Socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(message)), WebSocketMessageType.Binary, true, ct);
    }

    private sealed class Loopback(WebApplication application) : IAsyncDisposable
    {
        private readonly Channel<Connection> _connections = Channel.CreateUnbounded<Connection>();

        public Uri Endpoint => new UriBuilder(application.Urls.Single()) { Scheme = "ws" }.Uri;

        public ValueTask<Connection> NextAsync(CancellationToken ct) => _connections.Reader.ReadAsync(ct);

        public static async Task<Loopback> StartAsync(CancellationToken ct)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var peer = new Loopback(app);
            app.UseWebSockets();
            app.Run(async context =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await peer._connections.Writer.WriteAsync(new Connection(socket, closed.Task), ct);
                try
                {
                    var buffer = new ArraySegment<byte>(new byte[128]);
                    while ((await socket.ReceiveAsync(buffer, ct)).MessageType != WebSocketMessageType.Close)
                    {
                    }
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", ct);
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException)
                {
                    // Forced disconnects and rejected initialization abort the old socket.
                }
                finally
                {
                    closed.TrySetResult();
                }
            });
            await app.StartAsync(ct);
            return peer;
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await application.StopAsync(timeout.Token);
            await application.DisposeAsync();
        }
    }
}
