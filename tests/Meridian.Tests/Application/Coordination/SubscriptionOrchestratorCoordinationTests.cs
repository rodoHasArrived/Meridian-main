using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Contracts.Coordination;
using Meridian.Contracts.Domain.Enums;
using Meridian.Application.Subscriptions;
using Meridian.Contracts.Configuration;
using Meridian.Domain.Collectors;
using Meridian.DataIntegration.Monitoring;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Failover;
using Meridian.Infrastructure.Contracts;
using Meridian.Platform.Coordination;
using Meridian.Storage.Coordination;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Application.Coordination;

public sealed class SubscriptionOrchestratorCoordinationTests
{
    [Fact]
    public async Task ApplyAsync_NormalizesDuplicateSymbolsAndRetainsFirstDeclarationAcrossReloads()
    {
        var publisher = new TestMarketEventPublisher();
        var client = new TrackingMarketDataClient();
        var orchestrator = new SubscriptionOrchestrator(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher), client, "tracking");
        var config = new AppConfig(Symbols:
        [
            new SymbolConfig(" AAPL ", SubscribeTrades: true, SubscribeDepth: false),
            new SymbolConfig("aapl", SubscribeTrades: false, SubscribeDepth: true),
            new SymbolConfig("MSFT", SubscribeDepth: false),
            new SymbolConfig(" ")
        ]);

        await orchestrator.ApplyAsync(config);
        client.TradeSubscriptions.Should().Equal("AAPL", "MSFT");
        client.DepthSubscriptions.Should().BeEmpty("the first AAPL declaration determines its settings");
        client.SubscriptionAttempts.Should().Be(2);

        await orchestrator.ApplyAsync(config);
        client.SubscriptionAttempts.Should().Be(2, "unchanged duplicate configuration must reload without resubscribing");

        await orchestrator.ApplyAsync(config with
        {
            Symbols = [new SymbolConfig("aapl ", SubscribeDepth: false), new SymbolConfig(" AAPL")]
        });
        client.TradeSubscriptions.Should().ContainSingle().Which.Should().Be("AAPL");
        client.SubscriptionAttempts.Should().Be(2);

        await orchestrator.ApplyAsync(config with { Symbols = [] });
        orchestrator.ActiveSubscriptionCount.Should().Be(0);
    }

    [Fact]
    public async Task ApplyAsync_AllowsOnlyOneInstanceToOwnSharedSymbolSubscriptions()
    {
        var tempDir = CreateTempDir();
        try
        {
            var coordination = CreateConfig(tempDir);
            var publisher = new TestMarketEventPublisher();
            var config = new AppConfig(
                DataRoot: tempDir,
                Symbols:
                [
                    new SymbolConfig("SPY", SubscribeTrades: true, SubscribeDepth: true, DepthLevels: 5)
                ],
                Coordination: coordination);

            await using var leaseManager1 = new LeaseManager(
                coordination with { InstanceId = "instance-a" },
                new SharedStorageCoordinationStore(coordination with { InstanceId = "instance-a" }, tempDir));
            await using var leaseManager2 = new LeaseManager(
                coordination with { InstanceId = "instance-b" },
                new SharedStorageCoordinationStore(coordination with { InstanceId = "instance-b" }, tempDir));

            var owner1 = new SubscriptionOwnershipService(leaseManager1);
            var owner2 = new SubscriptionOwnershipService(leaseManager2);

            var client1 = new TrackingMarketDataClient();
            var client2 = new TrackingMarketDataClient();

            var orchestrator1 = new SubscriptionOrchestrator(
                new MarketDepthCollector(publisher),
                new TradeDataCollector(publisher),
                client1,
                "polygon",
                owner1);
            var orchestrator2 = new SubscriptionOrchestrator(
                new MarketDepthCollector(publisher),
                new TradeDataCollector(publisher),
                client2,
                "polygon",
                owner2);

            await Task.WhenAll(
                orchestrator1.ApplyAsync(config),
                orchestrator2.ApplyAsync(config));

            (client1.DepthSubscriptions.Count + client2.DepthSubscriptions.Count).Should().Be(1);
            (client1.TradeSubscriptions.Count + client2.TradeSubscriptions.Count).Should().Be(1);

            var activeClient = client1.TradeSubscriptions.Count == 1 ? client1 : client2;
            var passiveClient = ReferenceEquals(activeClient, client1) ? client2 : client1;
            var activeOrchestrator = ReferenceEquals(activeClient, client1) ? orchestrator1 : orchestrator2;
            var passiveOrchestrator = ReferenceEquals(activeClient, client1) ? orchestrator2 : orchestrator1;

            activeOrchestrator.ActiveSubscriptionCount.Should().Be(2);
            passiveOrchestrator.ActiveSubscriptionCount.Should().Be(0);

            await activeOrchestrator.ApplyAsync(config with { Symbols = [] });
            await passiveOrchestrator.ApplyAsync(config);

            passiveClient.TradeSubscriptions.Should().ContainSingle().Which.Should().Be("SPY");
            passiveClient.DepthSubscriptions.Should().ContainSingle().Which.Should().Be("SPY");
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task ConcurrentPairedRequests_CannotSplitAnInitiallyFreeSymbolBetweenInstances()
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir);
            LeaseManager Manager(string id)
            {
                var settings = config with { InstanceId = id };
                return new LeaseManager(settings, new SharedStorageCoordinationStore(settings, tempDir));
            }
            await using var first = Manager("first");
            await using var second = Manager("second");
            var paused = new PauseAfterFirstProduct(new SubscriptionOwnershipService(first));
            var publisher = new TestMarketEventPublisher();
            SubscriptionOrchestrator Host(ISubscriptionOwnershipService ownership) => new(
                new MarketDepthCollector(publisher), new TradeDataCollector(publisher),
                new TrackingMarketDataClient(), "polygon", ownership);
            var a = Host(paused);
            var b = Host(new SubscriptionOwnershipService(second));
            var pair = new AppConfig(Symbols: [new SymbolConfig("SPY")]);
            var applying = a.ApplyAsync(pair);
            try
            {
                await paused.FirstProduct.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await b.ApplyAsync(pair).WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                paused.Resume.TrySetResult();
                await applying;
            }

            a.ActiveSubscriptionCount.Should().Be(2);
            b.ActiveSubscriptionCount.Should().Be(0);
            // A later request can still take a single free channel when the other is held.
            await a.ApplyAsync(new AppConfig(Symbols: [new SymbolConfig("SPY", SubscribeTrades: false)]));
            await b.ApplyAsync(pair);
            a.DepthSubscriptions.Keys.Should().BeEquivalentTo("SPY");
            b.TradeSubscriptions.Keys.Should().BeEquivalentTo("SPY");
            b.DepthSubscriptions.Should().BeEmpty();
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    private sealed class PauseAfterFirstProduct(ISubscriptionOwnershipService inner) : ISubscriptionOwnershipService
    {
        public TaskCompletionSource FirstProduct { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LeaseAcquireResult> TryAcquireAsync(string providerId, string kind, string symbol, CancellationToken ct = default)
        {
            var result = await inner.TryAcquireAsync(providerId, kind, symbol, ct);
            if (result.Acquired && kind is "depth" or "trades" && FirstProduct.TrySetResult())
                await Resume.Task.WaitAsync(ct);
            return result;
        }

        public Task<bool> ReleaseAsync(string providerId, string kind, string symbol, CancellationToken ct = default)
            => inner.ReleaseAsync(providerId, kind, symbol, ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialPair_CancellationOrRefusalReleasesBothTheProductAndThePair(bool cancel)
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir) with { InstanceId = "a" };
            var other = config with { InstanceId = "b" };
            await using var first = new LeaseManager(config, new SharedStorageCoordinationStore(config, tempDir));
            await using var second = new LeaseManager(other, new SharedStorageCoordinationStore(other, tempDir));
            var publisher = new TestMarketEventPublisher();
            var depth = new MarketDepthCollector(publisher);
            var refused = new TrackingMarketDataClient { CancelDepth = cancel, SubscriptionResultOverride = -1 };
            var a = new SubscriptionOrchestrator(depth, new TradeDataCollector(publisher), refused, "polygon",
                new SubscriptionOwnershipService(first));
            var b = new SubscriptionOrchestrator(new MarketDepthCollector(publisher), new TradeDataCollector(publisher),
                new TrackingMarketDataClient(), "polygon", new SubscriptionOwnershipService(second));
            var pair = new AppConfig(Symbols: [new SymbolConfig("SPY")]);
            if (cancel)
                await FluentActions.Awaiting(() => a.ApplyAsync(pair)).Should().ThrowAsync<OperationCanceledException>();
            else
                await a.ApplyAsync(pair);
            a.ActiveSubscriptionCount.Should().Be(0);
            await b.ApplyAsync(pair);
            b.ActiveSubscriptionCount.Should().Be(2);
            depth.IsSubscribed("SPY").Should().BeFalse();
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task CancelledUnsubscribe_KeepsRequestAndLeaseUntilRetrySucceeds(bool book, bool remove, bool option)
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir) with { InstanceId = "a" };
            var other = config with { InstanceId = "b" };
            await using var first = new LeaseManager(config, new SharedStorageCoordinationStore(config, tempDir));
            await using var second = new LeaseManager(other, new SharedStorageCoordinationStore(other, tempDir));
            var publisher = new TestMarketEventPublisher();
            var depth = new MarketDepthCollector(publisher);
            var client = new TrackingMarketDataClient { CancelRemoval = true };
            var a = new SubscriptionOrchestrator(depth, new TradeDataCollector(publisher), client, "polygon",
                new SubscriptionOwnershipService(first));
            var b = new SubscriptionOrchestrator(new MarketDepthCollector(publisher), new TradeDataCollector(publisher),
                new TrackingMarketDataClient(), "polygon", new SubscriptionOwnershipService(second));
            var symbol = new SymbolConfig("SPY", SubscribeDepth: book, SubscribeTrades: !book, SecurityType: option ? "OPT" : "STK");
            var enabled = new AppConfig(Symbols: [symbol]);
            var disabled = enabled with { Symbols = remove ? [] : [symbol with { SubscribeDepth = false, SubscribeTrades = false }] };
            await a.ApplyAsync(enabled);
            await FluentActions.Awaiting(() => a.ApplyAsync(disabled)).Should().ThrowAsync<OperationCanceledException>();
            a.ActiveSubscriptionCount.Should().Be(1);
            depth.IsSubscribed("SPY").Should().Be(book);
            await b.ApplyAsync(enabled);
            b.ActiveSubscriptionCount.Should().Be(0);
            client.CancelRemoval = false;
            await a.ApplyAsync(disabled);
            a.ActiveSubscriptionCount.Should().Be(0);
            client.DepthSubscriptions.Concat(client.TradeSubscriptions).Should().BeEmpty();
            depth.IsSubscribed("SPY").Should().BeFalse();
            await b.ApplyAsync(enabled);
            b.ActiveSubscriptionCount.Should().Be(1);
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task FailoverWrapper_KeepsFinalHandleUntilUpstreamRemovalSucceeds(bool book, bool cancel)
    {
        using var health = new ConnectionHealthMonitor();
        using var failover = new StreamingFailoverService(health);
        failover.RegisterProvider("primary");
        var upstream = new TrackingMarketDataClient { CancelRemoval = cancel, FailRemoval = !cancel };
        var providers = new Dictionary<string, IMarketDataClient> { ["primary"] = upstream };
        await using var client = new FailoverAwareMarketDataClient(providers, failover, "test-rule", "primary");
        var symbol = new SymbolConfig("SPY", SubscribeDepth: book, SubscribeTrades: !book);
        int Subscribe() => book ? client.SubscribeMarketDepth(symbol) : client.SubscribeTrades(symbol);
        var handle = Subscribe();
        handle.Should().BePositive();
        Subscribe().Should().Be(handle);
        void Remove()
        {
            if (book)
                client.UnsubscribeMarketDepth(handle);
            else
                client.UnsubscribeTrades(handle);
        }

        Remove();
        Action last = Remove;
        if (cancel)
            last.Should().Throw<OperationCanceledException>();
        else
            last.Should().Throw<IOException>();
        upstream.DepthSubscriptions.Concat(upstream.TradeSubscriptions).Should().Equal("SPY");
        upstream.CancelRemoval = upstream.FailRemoval = false;
        Remove();
        upstream.DepthSubscriptions.Concat(upstream.TradeSubscriptions).Should().BeEmpty();
        Subscribe().Should().NotBe(handle);
    }

    [Fact]
    public async Task FailoverWrapper_PropagatesCancelledSubscribeWithoutCreatingAHandle()
    {
        using var health = new ConnectionHealthMonitor();
        using var failover = new StreamingFailoverService(health);
        failover.RegisterProvider("primary");
        var upstream = new TrackingMarketDataClient { CancelDepth = true };
        var providers = new Dictionary<string, IMarketDataClient> { ["primary"] = upstream };
        await using var client = new FailoverAwareMarketDataClient(providers, failover, "test-rule", "primary");
        var symbol = new SymbolConfig("SPY");
        FluentActions.Invoking(() => client.SubscribeMarketDepth(symbol)).Should().Throw<OperationCanceledException>();
        upstream.DepthSubscriptions.Should().BeEmpty();
        upstream.CancelDepth = false;
        var id = client.SubscribeMarketDepth(symbol);
        id.Should().BePositive();
        client.UnsubscribeMarketDepth(id);
        upstream.DepthSubscriptions.Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyAsync_RetriesDepthRecoveryWhenTheReplacementWasCancelled()
    {
        var publisher = new TestMarketEventPublisher();
        var book = new MarketDepthCollector(publisher);
        var client = new TrackingMarketDataClient();
        var orchestrator = new SubscriptionOrchestrator(book, new TradeDataCollector(publisher), client, "tracking");
        var config = new AppConfig(Symbols: [new SymbolConfig("SPY", SubscribeTrades: false)]);
        await orchestrator.ApplyAsync(config);
        var old = orchestrator.DepthSubscriptions["SPY"];
        client.CancelDepth = true;
        await FluentActions.Awaiting(() => orchestrator.ResubscribeDepthAsync("SPY"))
            .Should().ThrowAsync<OperationCanceledException>();
        client.DepthSubscriptions.Should().BeEmpty();
        orchestrator.ActiveSubscriptionCount.Should().Be(0);
        client.CancelDepth = false;
        await orchestrator.ApplyAsync(config);
        orchestrator.ActiveSubscriptionCount.Should().Be(1);
        orchestrator.DepthSubscriptions["SPY"].Should().BePositive().And.NotBe(old);
        client.DepthSubscriptions.Should().Equal("SPY");
        book.IsSubscribed("SPY").Should().BeTrue();
    }

    [Fact]
    public async Task ApplyAsync_WhenUnsubscribeCancels_PropagatesOperationCanceledException()
    {
        var publisher = new TestMarketEventPublisher();
        var client = new CancellingUnsubscribeMarketDataClient();
        var orchestrator = new SubscriptionOrchestrator(
            new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher),
            client,
            "polygon");

        var config = new AppConfig(
            DataRoot: CreateTempDir(),
            Symbols:
            [
                new SymbolConfig("SPY", SubscribeTrades: false, SubscribeDepth: true, DepthLevels: 5)
            ]);

        try
        {
            await orchestrator.ApplyAsync(config);

            Func<Task> act = () => orchestrator.ApplyAsync(config with { Symbols = [] });
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            DeleteTempDir(config.DataRoot);
        }
    }

    [Fact]
    public async Task ApplyAsync_UpdatesFreshnessScopeAndIgnoresLateUnsubscribedEvents()
    {
        var clock = new SubscriptionClock(new DateTimeOffset(2026, 10, 12, 14, 0, 0, TimeSpan.Zero));
        using var monitor = new DataFreshnessSlaMonitor(new SlaConfig
        {
            DefaultFreshnessThresholdSeconds = 10,
            CheckIntervalSeconds = 3600,
            SkipOutsideMarketHours = false
        }, clock);
        var publisher = new TestMarketEventPublisher();
        var client = new TrackingMarketDataClient();
        var orchestrator = new SubscriptionOrchestrator(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher), client, "tracking", freshness: monitor);
        var config = new AppConfig(Symbols:
        [
            new SymbolConfig("SPY", SubscribeDepth: false),
            new SymbolConfig("QQQ", SubscribeTrades: false)
        ]);
        await orchestrator.ApplyAsync(config);
        monitor.RecordEvent("SPY");
        clock.Advance(TimeSpan.FromSeconds(21));
        monitor.CurrentViolations.Should().Be(2);

        await orchestrator.ApplyAsync(config with
        {
            Symbols = [new SymbolConfig("SPY", SubscribeTrades: false, SubscribeDepth: false), new SymbolConfig("MSFT")]
        });
        monitor.RecordEvent("SPY");
        monitor.RecordEvent("QQQ");
        monitor.GetSnapshot().SymbolStatuses.Should().ContainSingle(s => s.Symbol == "MSFT" && s.State == SlaState.NoData);
        monitor.CurrentViolations.Should().Be(0);
        clock.Advance(TimeSpan.FromSeconds(21));
        monitor.CurrentViolations.Should().Be(1);

        await orchestrator.ApplyAsync(config with { Symbols = [] });
        monitor.RecordEvent("MSFT");
        monitor.GetSnapshot().TotalSymbols.Should().Be(0);
        monitor.CurrentViolations.Should().Be(0);

        await orchestrator.ApplyAsync(config);
        monitor.GetSnapshot().NoDataSymbols.Should().Be(2, "re-enabled subscriptions receive a fresh startup grace");
    }

    [Fact]
    public async Task ApplyAsync_PassesConfiguredLiquidityProfileToFreshnessThreshold()
    {
        var clock = new SubscriptionClock(new DateTimeOffset(2026, 10, 12, 14, 0, 0, TimeSpan.Zero));
        using var monitor = new DataFreshnessSlaMonitor(new SlaConfig
        {
            DefaultFreshnessThresholdSeconds = 10,
            CheckIntervalSeconds = 3600,
            SkipOutsideMarketHours = false
        }, clock);
        var publisher = new TestMarketEventPublisher();
        var orchestrator = new SubscriptionOrchestrator(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher), new TrackingMarketDataClient(), "tracking", freshness: monitor);

        await orchestrator.ApplyAsync(new AppConfig(Symbols:
        [
            new SymbolConfig("SPY", SubscribeDepth: false),
            new SymbolConfig("ZRT-PD", SubscribeDepth: false, LiquidityProfile: LiquidityProfile.Minimal)
        ]));
        monitor.RecordEvent("SPY");
        monitor.RecordEvent("ZRT-PD");

        monitor.GetSymbolStatus("ZRT-PD")!.ThresholdSeconds.Should().Be(3600);
        monitor.GetSymbolStatus("SPY")!.ThresholdSeconds.Should().Be(10);
    }

    [Theory]
    [InlineData("trades", -1)]
    [InlineData("trades", 0)]
    [InlineData("depth", -1)]
    [InlineData("depth", 0)]
    [InlineData("options", -1)]
    [InlineData("options", 0)]
    public async Task ApplyAsync_NonpositiveSubscriptionId_RemainsMonitoredAndRetryable(string kind, int failedId)
    {
        var clock = new SubscriptionClock(new DateTimeOffset(2026, 10, 12, 14, 0, 0, TimeSpan.Zero));
        using var monitor = new DataFreshnessSlaMonitor(new SlaConfig
        {
            DefaultFreshnessThresholdSeconds = 10,
            CheckIntervalSeconds = 3600,
            SkipOutsideMarketHours = false
        }, clock);
        var publisher = new TestMarketEventPublisher();
        var client = new TrackingMarketDataClient { SubscriptionResultOverride = failedId };
        var orchestrator = new SubscriptionOrchestrator(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher), client, "tracking", freshness: monitor);
        var config = new AppConfig(Symbols:
        [
            new SymbolConfig("SPY", SubscribeTrades: kind != "depth", SubscribeDepth: kind == "depth",
                SecurityType: kind == "options" ? "OPT" : "STK")
        ]);

        await orchestrator.ApplyAsync(config);
        monitor.GetSymbolStatus("SPY")!.State.Should().Be(SlaState.NoData);
        orchestrator.ActiveSubscriptionCount.Should().Be(0, "failed IDs must not prevent later retries");
        client.SubscriptionAttempts.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(21));
        monitor.CurrentViolations.Should().Be(1, "a configured feed must not vanish when its provider declines the subscription");

        // Another decline must retry, preserving the original missing-event age.
        await orchestrator.ApplyAsync(config);
        client.SubscriptionAttempts.Should().Be(2);
        monitor.CurrentViolations.Should().Be(1);
        client.SubscriptionResultOverride = null;
        await orchestrator.ApplyAsync(config);
        client.SubscriptionAttempts.Should().Be(3);
        orchestrator.ActiveSubscriptionCount.Should().Be(1);
        monitor.CurrentViolations.Should().Be(1, "a subscription ID alone is not evidence of event delivery");
        monitor.RecordEvent("SPY");
        monitor.CurrentViolations.Should().Be(0);

        await orchestrator.ApplyAsync(config with { Symbols = [] });
        monitor.RecordEvent("SPY");
        monitor.GetSnapshot().TotalSymbols.Should().Be(0);
    }

    private sealed class SubscriptionClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }

    private static CoordinationConfig CreateConfig(string dataRoot)
        => new(
            Enabled: true,
            Mode: CoordinationMode.SharedStorage,
            LeaseTtlSeconds: 30,
            RenewIntervalSeconds: 10,
            TakeoverDelaySeconds: 5,
            RootPath: Path.Combine(dataRoot, "_coordination"));

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"meridian_subcoord_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDir(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, true);
    }

    private sealed class TrackingMarketDataClient : IMarketDataClient
    {
        private int _nextId = 1000;
        private readonly Dictionary<int, string> _tradeSubscriptionIds = new();
        private readonly Dictionary<int, string> _depthSubscriptionIds = new();

        public int? SubscriptionResultOverride { get; set; }
        public bool CancelDepth { get; set; }
        public bool CancelRemoval { get; set; }
        public bool FailRemoval { get; set; }
        public int SubscriptionAttempts { get; private set; }
        public bool IsEnabled => true;
        public bool IsConnected { get; private set; }
        public string ProviderId => "tracking";
        public string ProviderDisplayName => "Tracking Client";
        public string ProviderDescription => "Test tracking client";
        public int ProviderPriority => 0;
        public ProviderCapabilities ProviderCapabilities => ProviderCapabilities.Streaming(trades: true, depth: true);

        public IReadOnlyList<string> TradeSubscriptions => _tradeSubscriptionIds.Values.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        public IReadOnlyList<string> DepthSubscriptions => _depthSubscriptionIds.Values.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        public Task ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken ct = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public int SubscribeMarketDepth(SymbolConfig cfg)
        {
            if (CancelDepth)
                throw new OperationCanceledException();
            SubscriptionAttempts++;
            if (SubscriptionResultOverride is { } result)
                return result;
            var id = Interlocked.Increment(ref _nextId);
            _depthSubscriptionIds[id] = cfg.Symbol;
            return id;
        }

        public void UnsubscribeMarketDepth(int subscriptionId)
        {
            if (CancelRemoval)
                throw new OperationCanceledException();
            if (FailRemoval)
                throw new IOException();
            _depthSubscriptionIds.Remove(subscriptionId);
        }

        public int SubscribeTrades(SymbolConfig cfg)
        {
            SubscriptionAttempts++;
            if (SubscriptionResultOverride is { } result)
                return result;
            var id = Interlocked.Increment(ref _nextId);
            _tradeSubscriptionIds[id] = cfg.Symbol;
            return id;
        }

        public void UnsubscribeTrades(int subscriptionId)
        {
            if (CancelRemoval)
                throw new OperationCanceledException();
            if (FailRemoval)
                throw new IOException();
            _tradeSubscriptionIds.Remove(subscriptionId);
        }

        public ValueTask DisposeAsync()
        {
            _tradeSubscriptionIds.Clear();
            _depthSubscriptionIds.Clear();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CancellingUnsubscribeMarketDataClient : IMarketDataClient
    {
        private int _nextId = 2000;

        public bool IsEnabled => true;
        public bool IsConnected { get; private set; }
        public string ProviderId => "cancelling";
        public string ProviderDisplayName => "Cancelling Client";
        public string ProviderDescription => "Throws during unsubscribe for cancellation propagation tests";
        public int ProviderPriority => 0;
        public ProviderCapabilities ProviderCapabilities => ProviderCapabilities.Streaming(trades: true, depth: true);

        public Task ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken ct = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public int SubscribeMarketDepth(SymbolConfig cfg) => Interlocked.Increment(ref _nextId);

        public void UnsubscribeMarketDepth(int subscriptionId) => throw new OperationCanceledException("cancelled");

        public int SubscribeTrades(SymbolConfig cfg) => Interlocked.Increment(ref _nextId);

        public void UnsubscribeTrades(int subscriptionId)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
