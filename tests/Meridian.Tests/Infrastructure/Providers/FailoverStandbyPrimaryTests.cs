using System.Net.WebSockets;
using FluentAssertions;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Meridian.DataIntegration.Monitoring;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Failover;
using Meridian.Infrastructure.Resilience;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Failover with a primary that reconnects through the real supervisor: the backup takes over at the
/// same failed attempt as before, and the primary keeps retrying and becomes active again.
/// </summary>
[Trait("Category", "Unit")]
public sealed class FailoverStandbyPrimaryTests
{
    private const string RuleId = "outage-rule";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task PrimaryOutage_FailsOverAtTheOldAttempt_ThenThePrimaryReturns()
    {
        await using var harness = new Harness();
        var sut = harness.Client;
        await sut.ConnectAsync();
        sut.SubscribeTrades(new SymbolConfig("AAPL")).Should().BePositive();
        harness.Primary.Subscriptions.Should().ContainSingle();

        harness.Primary.LoseConnection();
        harness.Primary.AllowAttempts(9);
        await WaitUntilAsync(() => harness.Primary.Attempts == 10);
        sut.ActiveProviderId.Should().Be("primary", "nine failed attempts do not fail over");
        harness.Service.GetRuleSnapshots().Single().FailoverCount.Should().Be(0);

        harness.Primary.AllowAttempts(1);
        await WaitUntilAsync(() => sut.ActiveProviderId == "backup" && sut.GetConnectionDiagnosticsSnapshot().IsConnected);
        harness.Backup.Subscriptions.Should().ContainSingle();
        await WaitUntilAsync(() => harness.Primary.Subscriptions.Count == 0);
        harness.Primary.DisconnectCalls.Should().Be(0, "a disconnect would end the primary's retries");

        harness.Primary.AllowAttempts(5);
        await WaitUntilAsync(() => harness.Primary.Attempts == 16);
        harness.Service.ObserveReturnedPrimaries();
        harness.Service.RecordSuccess("backup");
        sut.ActiveProviderId.Should().Be("backup", "the primary is still down");

        harness.Primary.Reachable = true;
        harness.Primary.AllowAttempts(1);
        await WaitUntilAsync(() => harness.Primary.GetConnectionDiagnosticsSnapshot().IsConnected);
        harness.Service.ObserveReturnedPrimaries();
        harness.Service.RecordSuccess("backup");
        sut.ActiveProviderId.Should().Be("backup", "the recovery threshold is two evaluations");

        harness.Service.ObserveReturnedPrimaries();
        harness.Service.RecordSuccess("backup");
        await WaitUntilAsync(() => sut.ActiveProviderId == "primary" && harness.Backup.DisconnectCalls == 1);
        harness.Primary.Subscriptions.Should().ContainSingle("the subscription moved back with the feed");
        harness.Service.GetRuleSnapshots().Single().IsInFailoverState.Should().BeFalse();
    }

    [Fact]
    public async Task ManualReturnToADownPrimary_IsRejected_AndItKeepsRetrying()
    {
        await using var harness = new Harness();
        await FailOverAsync(harness);

        (await harness.Service.ForceFailoverAsync(RuleId, "primary").WaitAsync(TestTimeout)).Should().BeFalse();

        harness.Client.ActiveProviderId.Should().Be("backup");
        harness.Primary.GetConnectionDiagnosticsSnapshot().IsReconnecting.Should().BeTrue();
        harness.Primary.DisconnectCalls.Should().Be(0);
    }

    [Fact]
    public async Task ExcludingThePrimary_StopsItsRetries()
    {
        await using var harness = new Harness();
        await FailOverAsync(harness);

        harness.Service.SetProviderEnabled("primary", enabled: false);

        await WaitUntilAsync(() => harness.Primary.GetConnectionDiagnosticsSnapshot() is
        { LifecycleState: ProviderConnectionLifecycleState.Disconnected, IsReconnecting: false });
        harness.Client.ActiveProviderId.Should().Be("backup");
    }

    [Fact]
    public async Task DisconnectingTheClient_AlsoStopsTheStandbyPrimary()
    {
        await using var harness = new Harness();
        await FailOverAsync(harness);

        await harness.Client.DisconnectAsync().WaitAsync(TestTimeout);

        harness.Primary.GetConnectionDiagnosticsSnapshot().IsReconnecting.Should().BeFalse();
        harness.Backup.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task AfterAnOutageOfBothProviders_TheNextPrimaryOutageStillFailsOver()
    {
        await using var harness = new Harness();
        await SharedOutageAsync(harness);

        harness.Backup.Reachable = true;
        harness.Primary.Reachable = true;
        harness.Primary.AllowAttempts(1);
        await WaitUntilAsync(() => harness.Client.GetConnectionDiagnosticsSnapshot().IsConnected);
        harness.Client.ActiveProviderId.Should().Be("primary");

        // The refusal's retry wait has not passed; the restored connection alone has to clear it.
        harness.Primary.LoseConnection();
        harness.Primary.AllowAttempts(10);

        await WaitUntilAsync(() => harness.Client.ActiveProviderId == "backup");
    }

    [Fact]
    public async Task BackupThatReturnsBeforeThePrimary_TakesOver_OnceItsRetryWaitIsOver()
    {
        await using var harness = new Harness();
        await SharedOutageAsync(harness);
        harness.Backup.Reachable = true;

        EvaluateHealth(harness);
        harness.Backup.ConnectCalls.Should().Be(1, "a refused provider is not tried again at once");
        harness.Client.ActiveProviderId.Should().Be("primary");

        harness.Service.CandidateRetryDelay = TimeSpan.Zero;
        EvaluateHealth(harness);

        await WaitUntilAsync(() => harness.Client.ActiveProviderId == "backup");
    }

    [Fact]
    public async Task PrimaryThatRecoveredFromASharedOutage_IsNotFailedOverForIt()
    {
        await using var harness = new Harness();
        await SharedOutageAsync(harness);
        harness.Backup.Reachable = true;
        harness.Primary.Reachable = true;
        harness.Primary.AllowAttempts(1);
        await WaitUntilAsync(() => harness.Client.GetConnectionDiagnosticsSnapshot().IsConnected);

        harness.Service.CandidateRetryDelay = TimeSpan.Zero;
        EvaluateHealth(harness);

        harness.Backup.ConnectCalls.Should().Be(1);
        harness.Client.ActiveProviderId.Should().Be("primary");
    }

    [Fact]
    public async Task ReconnectionGaps_CoverOnlyTheTimeWithoutAProvider()
    {
        await using var harness = new Harness();
        var gaps = new System.Collections.Concurrent.ConcurrentQueue<ReconnectionGap>();
        harness.Client.ReconnectionGapDetected += gaps.Enqueue;
        await FailOverAsync(harness);
        await WaitUntilAsync(() => !gaps.IsEmpty);

        gaps.TryDequeue(out var outage).Should().BeTrue();
        outage.ProviderName.Should().Be("primary");
        outage.DisconnectedAt.Should().Be(harness.Primary.GetConnectionDiagnosticsSnapshot().LastDisconnectedAt);
        gaps.Should().BeEmpty();

        harness.Primary.RaiseGap();
        gaps.Should().BeEmpty("the backup supplied the data while the primary was away");

        harness.Backup.RaiseGap();
        gaps.Should().ContainSingle().Which.ProviderName.Should().Be("backup");
    }

    private static async Task SharedOutageAsync(Harness harness)
    {
        await harness.Client.ConnectAsync();
        harness.Backup.Reachable = false;
        harness.Primary.LoseConnection();
        harness.Primary.AllowAttempts(10);
        await WaitUntilAsync(() => harness.Service.GetProviderHealthSnapshots()
            .All(static health => health.ConsecutiveFailures >= 3));
        harness.Client.ActiveProviderId.Should().Be("primary");
        harness.Backup.ConnectCalls.Should().Be(1);
    }

    // What the evaluation timer does; a latency of zero adds no evidence of its own.
    private static void EvaluateHealth(Harness harness) => harness.Service.RecordLatency("backup", 0);

    private static async Task FailOverAsync(Harness harness)
    {
        await harness.Client.ConnectAsync();
        harness.Primary.LoseConnection();
        harness.Primary.AllowAttempts(10);
        await WaitUntilAsync(() => harness.Client.ActiveProviderId == "backup" &&
            harness.Client.GetConnectionDiagnosticsSnapshot().IsConnected);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ConnectionHealthMonitor _monitor = new();

        public Harness()
        {
            Service = new StreamingFailoverService(_monitor);
            Service.RegisterProvider("primary");
            Service.RegisterProvider("backup");
            Service.Start(new DataSourcesConfig(
                EnableFailover: true,
                HealthCheckIntervalSeconds: 3600,
                FailoverRules: [new FailoverRuleConfig(RuleId, "primary", ["backup"], FailoverThreshold: 3, RecoveryThreshold: 2)]));
            Client = new FailoverAwareMarketDataClient(
                new Dictionary<string, IMarketDataClient> { ["primary"] = Primary, ["backup"] = Backup },
                Service,
                RuleId,
                "primary");
        }

        public StreamingFailoverService Service { get; }
        public SupervisedClient Primary { get; } = new("primary");
        public SupervisedClient Backup { get; } = new("backup");
        public FailoverAwareMarketDataClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            Service.Dispose();
            _monitor.Dispose();
        }
    }

    /// <summary>A client on the real supervisor whose retry delays end only when the test allows it.</summary>
    private sealed class SupervisedClient : IMarketDataClient, ISubscriptionReadiness, IReconnectionGapSource
    {
        private readonly string _id;
        private readonly SemaphoreSlim _attempts = new(0);
        private readonly ProviderConnectionSupervisor _supervisor;
        private int _nextId;

        public SupervisedClient(string id)
        {
            _id = id;
            _supervisor = new ProviderConnectionSupervisor(
                id,
                ProviderConnectionSupervisor.UnlimitedReconnectAttempts,
                TimeSpan.Zero,
                TimeSpan.Zero,
                (_, ct) => _attempts.WaitAsync(ct));
            _supervisor.StateChanged += _ => ConnectionDiagnosticsChanged?.Invoke(GetConnectionDiagnosticsSnapshot());
        }

        public volatile bool Reachable = true;
        public int DisconnectCalls;
        public int ConnectCalls;
        public int Attempts => _supervisor.GetSnapshot().ReconnectAttempts;
        public System.Collections.Concurrent.ConcurrentDictionary<int, string> Subscriptions { get; } = new();

        public void LoseConnection()
        {
            Reachable = false;
            _supervisor.MarkConnectionLost(new WebSocketException("socket closed")).Should().BeTrue();
            _ = _supervisor.ReconnectAsync(Transact);
        }

        public void AllowAttempts(int count) => _attempts.Release(count);

        private Task Transact(CancellationToken ct)
            => Reachable ? Task.CompletedTask : throw new WebSocketException("provider unreachable");

        public void RaiseGap() => ReconnectionGapDetected?.Invoke(
            new ReconnectionGap(_id, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, ReconnectAttempts: 1));

        public event Action<ReconnectionGap>? ReconnectionGapDetected;
        public event Action<WebSocketConnectionDiagnostics>? ConnectionDiagnosticsChanged;

        public WebSocketConnectionDiagnostics GetConnectionDiagnosticsSnapshot()
        {
            var state = _supervisor.GetSnapshot();
            return new WebSocketConnectionDiagnostics(_id, state.LifecycleState, WebSocketState.None, state.IsConnected,
                state.IsReconnecting, state.ReconnectAttempts, state.LastConnectedAt, state.LastDisconnectedAt, null, null,
                state.LastReconnectAttemptAt, state.LastError, state.LastFailureKind, state.ConnectionAge, null);
        }

        public bool IsEnabled => true;
        public string ProviderId => _id;
        public string ProviderDisplayName => _id;
        public string ProviderDescription => _id;
        public int ProviderPriority => 1;
        public ProviderCapabilities ProviderCapabilities => ProviderCapabilities.Streaming();

        public Task ConnectAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref ConnectCalls);
            return _supervisor.ConnectAsync(Transact, ct);
        }

        public Task DisconnectAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref DisconnectCalls);
            return _supervisor.DisconnectAsync(static _ => Task.CompletedTask, ct);
        }

        public int SubscribeTrades(SymbolConfig cfg)
        {
            var id = Interlocked.Increment(ref _nextId);
            Subscriptions[id] = cfg.Symbol;
            return id;
        }

        public void UnsubscribeTrades(int subscriptionId) => Subscriptions.TryRemove(subscriptionId, out _);
        public int SubscribeMarketDepth(SymbolConfig cfg) => SubscribeTrades(cfg);
        public void UnsubscribeMarketDepth(int subscriptionId) => UnsubscribeTrades(subscriptionId);
        public void BindPublicationGate(Func<bool> canPublish) { }

        public Task<SubscriptionReadiness> WaitForSubscriptionsAsync(IReadOnlyCollection<int> required, CancellationToken ct)
        {
            var ids = Subscriptions.Keys.ToHashSet();
            return Task.FromResult(new SubscriptionReadiness(true, true, _id, ids, ids, true));
        }

        public ValueTask DisposeAsync() => _supervisor.DisposeAsync();
    }
}
