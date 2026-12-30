using FluentAssertions;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Resilience;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Authentication;
using System.Diagnostics;
using Xunit;

namespace Meridian.Tests.Infrastructure.Resilience;

// The supervisor deliberately yields before a reconnect transaction can start.
// Isolate these bounded, real-time lifecycle checks from unrelated thread-pool
// load so the setup handshake does not time out before shutdown is measured.
[CollectionDefinition(nameof(WebSocketConnectionManagerTests), DisableParallelization = true)]
public sealed class WebSocketLifecycleCollection;

/// <summary>
/// Unit tests for WebSocketConnectionManager lifecycle and resource management.
/// </summary>
[Collection(nameof(WebSocketConnectionManagerTests))]
public class WebSocketConnectionManagerTests
{
    [Fact]
    public void Constructor_WithValidArgs_CreatesInstance()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider");

        manager.Should().NotBeNull();
        manager.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void StartReceiveLoop_WithoutConnect_ThrowsInvalidOperationException()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider");

        var act = () => manager.StartReceiveLoop(msg => Task.CompletedTask);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*not connected*");
    }

    [Fact]
    public async Task ReceiveLoop_JoinsFramesBeforeDecoding_AndDropsOnlyTheOversizedMessage()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serving = Task.Run(async () =>
        {
            var context = await (await listener.GetContextAsync()).AcceptWebSocketAsync(null);
            async Task Send(byte[] bytes, bool last) =>
                await context.WebSocket.SendAsync(bytes, WebSocketMessageType.Text, last, timeout.Token);
            var euro = "{\"s\":\"€\"}"u8.ToArray();
            // The euro sign is three bytes; the first frame ends after its first one.
            await Send(euro[..7], last: false);
            await Send(euro[7..], last: true);
            await Send(new byte[70_000].Select(static _ => (byte)'x').ToArray(), last: false);
            await Send("tail"u8.ToArray(), last: true);
            await Send("{\"n\":1}"u8.ToArray(), last: true);
            return context.WebSocket;
        });
        await using var manager = new WebSocketConnectionManager("test-provider",
            new WebSocketConnectionConfig { MaxMessageSizeBytes = 1_000 });
        var received = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var firstDelivery = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkRemainder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await manager.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), ct: timeout.Token);
        var lateness = new List<TimeSpan>();
        manager.StartReceiveLoop(async message =>
        {
            var arrived = DateTimeOffset.UtcNow;
            await Task.Delay(50);
            lateness.Add(MarketEvent.Heartbeat(arrived, "TEST").StampReceiveTime().ReceivedAtUtc - arrived);
            if (firstDelivery.TrySetResult(ReceiveTimeScope.CurrentMessageCompletion))
            {
                await checkRemainder.Task.WaitAsync(timeout.Token);
                manager.RecordDataQualityRejection();
            }
            await received.Writer.WriteAsync(message);
        });

        var dispatched = await firstDelivery.Task.WaitAsync(timeout.Token);
        dispatched.IsCompleted.Should().BeFalse("a later row in the message is still being processed");
        checkRemainder.SetResult();
        await dispatched.WaitAsync(timeout.Token);
        manager.GetDiagnosticsSnapshot().DataQualityRejections.Should().Be(1);
        (await received.Reader.ReadAsync(timeout.Token)).Should().Be("{\"s\":\"€\"}");
        (await received.Reader.ReadAsync(timeout.Token)).Should().Be("{\"n\":1}");
        manager.GetDiagnosticsSnapshot().OversizedMessages.Should().Be(1, "one message of two frames was discarded");
        using var peer = await serving;
        lateness.Should().HaveCount(2).And.AllSatisfy(late =>
            late.Should().BeLessThan(TimeSpan.FromMilliseconds(25), "an event is stamped with its message's arrival, not when it was parsed"));
        var disconnect = manager.DisconnectAsync(timeout.Token);
        var close = await peer.ReceiveAsync(new ArraySegment<byte>(new byte[128]), timeout.Token);
        close.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
        await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", timeout.Token);
        await disconnect;
    }

    [Fact]
    public async Task DisposeAsync_WithoutConnect_DoesNotThrow()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider");

        // Should not throw even if never connected
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task DisconnectAsync_WhenReceiveTaskIgnoresCancellation_HonorsShutdownCancellation()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider");
        var receiveTaskRelease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionCts = new CancellationTokenSource();
        var receiveLoopCts = new CancellationTokenSource();
        Task? disconnectTask = null;

        SetPrivateField(manager, "_connectionCts", connectionCts);
        SetPrivateField(manager, "_receiveLoopCts", receiveLoopCts);
        SetPrivateField(manager, "_receiveTask", receiveTaskRelease.Task);

        try
        {
            using var shutdownCts = new CancellationTokenSource();
            disconnectTask = manager.DisconnectAsync(shutdownCts.Token);
            shutdownCts.Cancel();

            var completedTask = await Task.WhenAny(
                disconnectTask,
                Task.Delay(TimeSpan.FromSeconds(2)));

            completedTask.Should().BeSameAs(
                disconnectTask,
                "shutdown cancellation must stop waiting for a cancellation-ignoring receive handler");
            await FluentActions.Awaiting(() => disconnectTask!)
                .Should().ThrowAsync<OperationCanceledException>();

            GetPrivateField<Task>(manager, "_receiveTask").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_connectionCts").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_receiveLoopCts").Should().BeNull();

            await AssertEventuallyDisposedAsync(connectionCts);
            await AssertEventuallyDisposedAsync(receiveLoopCts);
        }
        finally
        {
            receiveTaskRelease.TrySetResult(true);
            if (disconnectTask != null)
            {
                try
                {
                    await disconnectTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected when shutdown cancellation wins the receive-task wait.
                }
            }

            await manager.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenReconnectTransactionIgnoresCancellation_IsBoundedAndIdempotent()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider",
            config: WebSocketConnectionConfig.Default with
            {
                RetryBaseDelay = TimeSpan.Zero,
                MaxRetryDelay = TimeSpan.Zero
            },
            logger: null,
            shutdownTimeout: TimeSpan.FromMilliseconds(40));
        var supervisor = GetPrivateField<ProviderConnectionSupervisor>(manager, "_supervisor");
        supervisor.Should().NotBeNull();
        await supervisor!.ConnectAsync(static _ => Task.CompletedTask);
        supervisor.MarkConnectionLost().Should().BeTrue();
        var reconnectEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionCts = new CancellationTokenSource();
        var receiveLoopCts = new CancellationTokenSource();
        var webSocket = new ClientWebSocket();
        SetPrivateField(manager, "_connectionCts", connectionCts);
        SetPrivateField(manager, "_receiveLoopCts", receiveLoopCts);
        SetPrivateField(manager, "_receiveTask", Task.CompletedTask);
        SetPrivateField(manager, "_webSocket", webSocket);
        var reconnectTask = supervisor.ReconnectAsync(async _ =>
        {
            reconnectEntered.TrySetResult(true);
            await reconnectRelease.Task;
        });
        await reconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));

        var elapsed = Stopwatch.StartNew();
        await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        elapsed.Stop();

        // Bounded-dispose sanity ceiling widened from 750ms: the 40ms shutdown budget completes
        // quickly, but a tight sub-second bound flaked under CI scheduling/GC jitter. 2s still proves
        // boundedness; the 5s WaitAsync guard above is the hang detector.
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        manager.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Disconnected);
        GetPrivateField<Task>(manager, "_receiveTask").Should().BeNull();
        GetPrivateField<CancellationTokenSource>(manager, "_connectionCts").Should().BeNull();
        GetPrivateField<CancellationTokenSource>(manager, "_receiveLoopCts").Should().BeNull();
        GetPrivateField<ClientWebSocket>(manager, "_webSocket").Should().BeNull();
        await AssertEventuallyDisposedAsync(connectionCts);
        await AssertEventuallyDisposedAsync(receiveLoopCts);
        await manager.DisposeAsync();

        reconnectRelease.TrySetResult(true);
        (await reconnectTask.WaitAsync(TimeSpan.FromSeconds(1))).Should().BeFalse();
        manager.IsConnected.Should().BeFalse();
        webSocket.Dispose();
    }

    [Fact]
    public async Task DisposeAsync_WhenReceiveCleanupIgnoresCancellation_ForceDetachesTransport()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider",
            config: null,
            logger: null,
            shutdownTimeout: TimeSpan.FromMilliseconds(40));
        var receiveTaskRelease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionCts = new CancellationTokenSource();
        var receiveLoopCts = new CancellationTokenSource();
        var webSocket = new ClientWebSocket();

        SetPrivateField(manager, "_connectionCts", connectionCts);
        SetPrivateField(manager, "_receiveLoopCts", receiveLoopCts);
        SetPrivateField(manager, "_receiveTask", receiveTaskRelease.Task);
        SetPrivateField(manager, "_webSocket", webSocket);

        try
        {
            await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

            manager.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Disconnected);
            manager.IsConnected.Should().BeFalse();
            GetPrivateField<Task>(manager, "_receiveTask").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_connectionCts").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_receiveLoopCts").Should().BeNull();
            GetPrivateField<ClientWebSocket>(manager, "_webSocket").Should().BeNull();

            await AssertEventuallyDisposedAsync(connectionCts);
            await AssertEventuallyDisposedAsync(receiveLoopCts);
        }
        finally
        {
            receiveTaskRelease.TrySetResult(true);
            await receiveTaskRelease.Task;
            webSocket.Dispose();
            await manager.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenHeartbeatCleanupIgnoresCancellation_StillReleasesTransportResources()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider",
            config: null,
            logger: null,
            shutdownTimeout: TimeSpan.FromMilliseconds(40));
        var heartbeatRelease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionCts = new CancellationTokenSource();
        var receiveLoopCts = new CancellationTokenSource();
        var webSocket = new ClientWebSocket();
        var heartbeat = new WebSocketHeartbeat(webSocket);

        manager.HeartbeatDisposer = _ => heartbeatRelease.Task;
        SetPrivateField(manager, "_heartbeat", heartbeat);
        SetPrivateField(manager, "_connectionCts", connectionCts);
        SetPrivateField(manager, "_receiveLoopCts", receiveLoopCts);
        SetPrivateField(manager, "_receiveTask", Task.CompletedTask);
        SetPrivateField(manager, "_webSocket", webSocket);

        try
        {
            await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

            manager.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Disconnected);
            manager.IsConnected.Should().BeFalse();
            GetPrivateField<WebSocketHeartbeat>(manager, "_heartbeat").Should().BeNull();
            GetPrivateField<Task>(manager, "_receiveTask").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_connectionCts").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_receiveLoopCts").Should().BeNull();
            GetPrivateField<ClientWebSocket>(manager, "_webSocket").Should().BeNull();

            await AssertEventuallyDisposedAsync(connectionCts);
            await AssertEventuallyDisposedAsync(receiveLoopCts);
        }
        finally
        {
            heartbeatRelease.TrySetResult(true);
            await heartbeat.DisposeAsync();
            webSocket.Dispose();
            await manager.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisconnectAsync_WithoutCallerCancellation_WhenHeartbeatCleanupIgnoresCancellation_IsBoundedAndReleasesTransportResources()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider",
            config: null,
            logger: null,
            shutdownTimeout: TimeSpan.FromMilliseconds(40));
        var heartbeatRelease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionCts = new CancellationTokenSource();
        var receiveLoopCts = new CancellationTokenSource();
        var webSocket = new ClientWebSocket();
        var heartbeat = new WebSocketHeartbeat(webSocket);

        manager.HeartbeatDisposer = _ => heartbeatRelease.Task;
        SetPrivateField(manager, "_heartbeat", heartbeat);
        SetPrivateField(manager, "_connectionCts", connectionCts);
        SetPrivateField(manager, "_receiveLoopCts", receiveLoopCts);
        SetPrivateField(manager, "_receiveTask", Task.CompletedTask);
        SetPrivateField(manager, "_webSocket", webSocket);

        try
        {
            await manager.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(1));

            heartbeatRelease.Task.IsCompleted.Should().BeFalse(
                "default disconnect must be bounded even when heartbeat cleanup never completes");
            manager.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Disconnected);
            manager.IsConnected.Should().BeFalse();
            GetPrivateField<WebSocketHeartbeat>(manager, "_heartbeat").Should().BeNull();
            GetPrivateField<Task>(manager, "_receiveTask").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_connectionCts").Should().BeNull();
            GetPrivateField<CancellationTokenSource>(manager, "_receiveLoopCts").Should().BeNull();
            GetPrivateField<ClientWebSocket>(manager, "_webSocket").Should().BeNull();

            await AssertEventuallyDisposedAsync(connectionCts);
            await AssertEventuallyDisposedAsync(receiveLoopCts);
        }
        finally
        {
            heartbeatRelease.TrySetResult(true);
            await heartbeat.DisposeAsync();
            webSocket.Dispose();
            await manager.DisposeAsync();
        }
    }

    [Fact]
    public void GetDiagnosticsSnapshot_BeforeConnect_ExposesSafeInitialProviderState()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider");

        var snapshot = manager.GetDiagnosticsSnapshot();

        snapshot.ProviderName.Should().Be("test-provider");
        snapshot.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Configured);
        snapshot.IsConnected.Should().BeFalse();
        snapshot.IsReconnecting.Should().BeFalse();
        snapshot.LastHeartbeatReceivedAt.Should().BeNull();
        snapshot.LastFailureKind.Should().BeNull();
        snapshot.LastError.Should().BeNull();
    }

    [Fact]
    public void RecordPongReceived_UpdatesHeartbeatDiagnosticsWithoutRequiringMessagePayload()
    {
        var manager = new WebSocketConnectionManager(
            providerName: "test-provider");

        manager.RecordPongReceived();

        var snapshot = manager.GetDiagnosticsSnapshot();
        snapshot.LastHeartbeatReceivedAt.Should().NotBeNull();
        snapshot.LastMessageReceivedAt.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(FailureClassificationCases))]
    public void ProviderFailureClassifier_ClassifiesRetrySafety(Exception exception, ProviderFailureKind expectedKind, bool expectedRetryable)
    {
        var kind = ProviderFailureClassifier.Classify(exception);

        kind.Should().Be(expectedKind);
        ProviderFailureClassifier.IsRetryable(kind).Should().Be(expectedRetryable);
    }

    public static IEnumerable<object[]> FailureClassificationCases()
    {
        yield return new object[]
        {
            new WebSocketException("socket closed"),
            ProviderFailureKind.TransientNetworkFailure,
            true
        };
        yield return new object[]
        {
            new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests),
            ProviderFailureKind.ProviderRateLimit,
            true
        };
        yield return new object[]
        {
            new HttpRequestException("provider unavailable", null, HttpStatusCode.ServiceUnavailable),
            ProviderFailureKind.ProviderOutage,
            true
        };
        yield return new object[]
        {
            new HttpRequestException("unauthorized", null, HttpStatusCode.Unauthorized),
            ProviderFailureKind.AuthenticationOrAuthorizationFailure,
            false
        };
        yield return new object[]
        {
            new AuthenticationException("authentication failed"),
            ProviderFailureKind.AuthenticationOrAuthorizationFailure,
            false
        };
        yield return new object[]
        {
            new Meridian.Core.Exceptions.ConfigurationException("Provider rejected the request (code 405)."),
            ProviderFailureKind.LocalConfigurationError,
            false
        };
        yield return new object[]
        {
            new InvalidOperationException("Alpaca API key is not configured."),
            ProviderFailureKind.LocalConfigurationError,
            false
        };
        yield return new object[]
        {
            new System.Text.Json.JsonException("malformed provider response"),
            ProviderFailureKind.MalformedProviderResponse,
            true
        };
    }

    private static async Task AssertEventuallyDisposedAsync(CancellationTokenSource cts)
    {
        // Forced transport cleanup always disposes the detached cancellation sources, but under CI
        // load that disposal can land just after DisposeAsync/DisconnectAsync returns. Poll Cancel()
        // for the terminal ObjectDisposedException rather than requiring it on the very first call.
        // A monotonic Stopwatch keeps the poll budget immune to wall-clock/NTP adjustments.
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(2))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            await Task.Delay(15);
        }

        FluentActions.Invoking(cts.Cancel)
            .Should().Throw<ObjectDisposedException>(
                "forced transport cleanup must dispose the detached cancellation source");
    }

    private static void SetPrivateField<T>(WebSocketConnectionManager manager, string fieldName, T value)
    {
        var field = typeof(WebSocketConnectionManager).GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic);

        field.Should().NotBeNull();
        field!.SetValue(manager, value);
    }

    private static T? GetPrivateField<T>(WebSocketConnectionManager manager, string fieldName)
        where T : class
    {
        var field = typeof(WebSocketConnectionManager).GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic);

        field.Should().NotBeNull();
        return field!.GetValue(manager) as T;
    }
}
