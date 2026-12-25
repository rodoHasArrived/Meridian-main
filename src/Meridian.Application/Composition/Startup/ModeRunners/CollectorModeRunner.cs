using System.Collections.Concurrent;
using Meridian.Application.Backfill;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Startup;
using Meridian.Application.Composition.Startup.StartupModels;
using Meridian.Core.Config;
using Meridian.Contracts.Coordination;
using Meridian.Application.Monitoring;
using Meridian.Application.Pipeline;
using Meridian.Platform.Results;
using Meridian.Application.Services;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Monitoring;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Domain.Collectors;
using Meridian.Domain.Models;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Failover;
using Meridian.Infrastructure.Contracts;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Serilog;

namespace Meridian.Application.Composition.Startup.ModeRunners;

/// <summary>
/// Runs the headless streaming data collector.
/// Handles provider creation (with optional failover), symbol subscriptions, hot-reload, and simulate-feed.
/// Does not start a UI server — desktop mode uses <see cref="DesktopModeRunner"/> which wraps this runner.
/// </summary>
public sealed class CollectorModeRunner
{
    private readonly ILogger _log;

    public CollectorModeRunner(ILogger log) => _log = log;

    /// <summary>
    /// Executes the streaming collector loop.
    /// Creates and configures the host, connects to the data provider, applies symbol subscriptions,
    /// and runs until the process is cancelled or the provider disconnects.
    /// </summary>
    /// <param name="ctx">Resolved startup context.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Exit code: 0 on clean shutdown, non-zero on error.</returns>
    public async Task<int> RunAsync(StartupContext ctx, CancellationToken ct = default)
    {
        var statusPath = Path.Combine(ctx.Config.DataRoot, "_status", "status.json");
        await using var statusWriter = new StatusWriter(
            statusPath,
            () => ctx.ConfigurationService.LoadAndPrepareConfig(ctx.ConfigPath));

        ConfigWatcher? watcher = null;
        AutoResubscribePolicy? depthResubscribePolicy = null;
        Action<DepthIntegrityEvent>? depthIntegrityHandler = null;

        await using var hostStartup = await HostStartupFactory
            .CreateAsync(ctx.Deployment, ctx.ConfigPath, ct)
            .ConfigureAwait(false);
        var storageOpt = hostStartup.StorageOptions;
        var pipeline = hostStartup.Pipeline;

        // In desktop mode the API host has its own, idle pipeline. Health, readiness and /metrics
        // must describe this one while it runs.
        using var livePipeline = LivePipelineRegistry.Process.Publish(new LivePipelineSource(
            pipeline.GetStatistics,
            hostStartup.GetRequiredService<ProviderLatencyService>().GetSummary));

        await pipeline.RecoverAsync(ct);
        _log.Information("WAL enabled for pipeline durability");

        var policy = hostStartup.GetRequiredService<JsonlStoragePolicy>();
        _log.Information("Storage path: {RootPath}", storageOpt.RootPath);
        _log.Information("Naming convention: {NamingConvention}", storageOpt.NamingConvention);
        _log.Information("Date partitioning: {DatePartition}", storageOpt.DatePartition);
        _log.Information("Compression: {CompressionEnabled}", storageOpt.Compress ? "enabled" : "disabled");
        _log.Debug("Example path: {ExamplePath}", policy.GetPathPreview());

        var quoteCollector = hostStartup.GetRequiredService<QuoteCollector>();
        var tradeCollector = hostStartup.GetRequiredService<TradeDataCollector>();
        var depthCollector = hostStartup.GetRequiredService<MarketDepthCollector>();

        if (!string.IsNullOrWhiteSpace(ctx.CliArgs.Replay))
        {
            _log.Information("Replaying events from {ReplayPath}...", ctx.CliArgs.Replay);
            var replayer = new JsonlReplayer(ctx.CliArgs.Replay);
            await foreach (var evt in replayer.ReadEventsAsync(ct))
            {
                await pipeline.PublishAsync(evt);
            }

            await pipeline.FlushAsync();
            await statusWriter.WriteOnceAsync();
            return 0;
        }

        // Read provider credentials asynchronously before the registry is first resolved, so
        // its construction does not wait on credential storage.
        await hostStartup.InitializeProvidersAsync(ct).ConfigureAwait(false);
        var providerRegistry = hostStartup.GetRequiredService<ProviderRegistry>();
        var failoverCfg = ctx.Config.DataSources;
        var failoverRules = failoverCfg?.FailoverRules ?? Array.Empty<FailoverRuleConfig>();
        var useFailover = failoverCfg?.EnableFailover == true && failoverRules.Length > 0;

        ConnectionHealthMonitor? healthMonitor = null;
        StreamingFailoverService? failoverService = null;
        ProviderConfigReconciler? providerReconciler = null;
        FailoverAwareMarketDataClient? failoverClient = null;
        IMarketDataClient dataClient;
        var providerMap = new Dictionary<string, IMarketDataClient>(StringComparer.OrdinalIgnoreCase);
        var startupFailures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gapSources = new List<IReconnectionGapSource>();

        if (useFailover)
        {
            _log.Information("Streaming failover enabled with {RuleCount} rules", failoverRules.Length);

            healthMonitor = new ConnectionHealthMonitor();
            try
            {
                failoverService = new StreamingFailoverService(healthMonitor);
                var rule = failoverRules[0];
                var allProviderIds = new[] { rule.PrimaryProviderId }
                    .Concat(rule.BackupProviderIds)
                    .Distinct(StringComparer.OrdinalIgnoreCase);

                var sources = failoverCfg!.Sources ?? Array.Empty<DataSourceConfig>();
                foreach (var providerId in allProviderIds)
                {
                    ct.ThrowIfCancellationRequested();
                    var source = sources.FirstOrDefault(
                        s => string.Equals(s.Id, providerId, StringComparison.OrdinalIgnoreCase));
                    var providerKind = source?.Provider ?? ctx.Config.DataSource;
                    try
                    {
                        var client = await providerRegistry.CreateStreamingClientAsync(providerKind, ct).ConfigureAwait(false);
                        providerMap[providerId] = client;
                        if (client is IReconnectionGapSource clientGapSource)
                            gapSources.Add(clientGapSource);
                        failoverService.RegisterProvider(providerId);
                        if (source is { Enabled: false })
                        {
                            // The client exists so the source can be re-enabled live, but it is
                            // excluded from failover selection while disabled.
                            failoverService.SetProviderEnabled(providerId, enabled: false);
                        }
                        _log.Information(
                            "Created streaming client for failover provider {ProviderId} ({Kind})",
                            providerId,
                            providerKind);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        startupFailures.Add(providerId);
                        _log.Warning(
                            ex,
                            "Failed to create streaming client for provider {ProviderId}; skipping",
                            providerId);
                    }
                }

                if (providerMap.Count == 0)
                {
                    _log.Error("No streaming providers could be created for failover; falling back to single provider");
                    dataClient = await providerRegistry.CreateStreamingClientAsync(ctx.Config.DataSource, ct).ConfigureAwait(false);
                }
                else
                {
                    var initialProvider = SelectInitialProvider(rule, providerMap, failoverService);

                    failoverClient = new FailoverAwareMarketDataClient(
                        providerMap,
                        failoverService,
                        rule.Id,
                        initialProvider,
                        integrityPublisher: hostStartup.GetService<Meridian.Domain.Events.IMarketEventPublisher>());
                    dataClient = failoverClient;
                    failoverService.Start(
                        failoverCfg,
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            [rule.Id] = initialProvider
                        });
                    providerReconciler = new ProviderConfigReconciler(
                        failoverService,
                        providerMap.Keys,
                        ctx.Config,
                        _log);
                }
            }
            catch
            {
                if (failoverClient is not null)
                {
                    await DisposeClientAsync(failoverClient).ConfigureAwait(false);
                }
                else
                {
                    foreach (var client in new HashSet<IMarketDataClient>(
                                 providerMap.Values,
                                 ReferenceEqualityComparer.Instance))
                        await DisposeClientAsync(client).ConfigureAwait(false);
                }

                failoverService?.Dispose();
                healthMonitor.Dispose();
                throw;
            }
        }
        else
        {
            dataClient = await providerRegistry.CreateStreamingClientAsync(ctx.Config.DataSource, ct).ConfigureAwait(false);
        }

        using var failoverResources = new FailoverResourceLease(failoverService, healthMonitor);
        // Failover feeds its own monitor; publish it so the API host can serve connection health.
        // Declared after the lease so it is withdrawn before the monitor is disposed.
        using var failoverHealthPublication = healthMonitor is null
            ? null
            : ConnectionHealthRegistry.Process.Publish(healthMonitor);
        // Declared after the resource lease so it is released first: endpoints stop seeing the
        // coordinator and saves stop applying live before the coordinator is disposed.
        await using var liveRuntime = PublishLiveRuntime(hostStartup, ctx.ConfigPath, ctx.Config,
            failoverService, providerReconciler, ct);
        await using var dataClientDisposable = dataClient;
        if (failoverClient is null)
        {
            var providerId = ProviderIdentity.NormalizeId(ctx.Config.DataSource.ToString());
            providerMap[providerId] = dataClient;
            startupFailures.Remove(providerId);
        }
        using var activation = new StreamingProviderActivation(ctx.ConfigPath, providerMap, startupFailures,
            failoverClient, failoverService);
        // Without failover nothing monitors the single connection; this lease starts a monitor fed
        // from the client's transport diagnostics once it connects. Declared after the client so
        // it stops (and unsubscribes) before the client is disposed.
        using var singleProviderHealth = new SingleProviderHealthLease();

        // The failover wrapper is not itself a gap source; its inner clients were captured
        // above. In single-provider (or failover-fallback) mode the client is captured here.
        if (dataClient is IReconnectionGapSource dataClientGapSource)
            gapSources.Add(dataClientGapSource);

        // Arm reconnection gap recovery: when a streaming provider reconnects after a
        // disconnection, backfill the missed window for the currently subscribed symbols.
        GapBackfillService? gapBackfill = null;
        string[] gapBackfillSymbols = Array.Empty<string>();
        var autoGapRemediation = hostStartup.GetService<AutoGapRemediationService>();
        if (autoGapRemediation is not null && gapSources.Count > 0)
        {
            gapBackfill = new GapBackfillService(
                backfillExecutor: (_, _) => throw new InvalidOperationException("Direct gap backfill execution is not used in collector mode."),
                subscribedSymbols: () => gapBackfillSymbols,
                minimumGap: autoGapRemediation.MinimumGapDuration,
                guardedRemediation: autoGapRemediation,
                integrityPublisher: hostStartup.GetService<Meridian.Domain.Events.IMarketEventPublisher>());
            foreach (var gapSource in gapSources)
                gapBackfill.Subscribe(gapSource);

            _log.Information(
                "Reconnection gap backfill armed for {SourceCount} streaming source(s)",
                gapSources.Count);
        }

        try
        {
            var leaseManager = hostStartup.GetService<ILeaseManager>();
            if (leaseManager is not null)
            {
                var coordinationSnapshot = await leaseManager.GetSnapshotAsync(ct);
                _log.Information(
                    "Coordination initialized: enabled={Enabled}, mode={Mode}, instance={InstanceId}, root={RootPath}",
                    coordinationSnapshot.Enabled,
                    coordinationSnapshot.Mode,
                    coordinationSnapshot.InstanceId,
                    coordinationSnapshot.RootPath);
            }

            using var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            await dataClient.ConnectAsync(connectTimeoutCts.Token);
            activation.MarkConnected();
            if (failoverClient is null)
                singleProviderHealth.Start(dataClient, ctx.Config.DataSource.ToString(), _log);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.Information("Shutdown requested while connecting to the data provider");
            return 0;
        }
        catch (OperationCanceledException)
        {
            activation.MarkConnectionFailed();
            _log.Error(
                "Connection to {DataSource} timed out after 30 seconds. " +
                "Check network connectivity, firewall rules, and provider credentials. " +
                "Use --dry-run to validate configuration without connecting.",
                ctx.Config.DataSource);
            return ErrorCode.ConnectionTimeout.ToExitCode();
        }
        catch (Exception ex)
        {
            activation.MarkConnectionFailed();
            var errorCode = ErrorCodeExtensions.FromException(ex);
            if (errorCode == ErrorCode.Unknown)
                errorCode = ErrorCode.ConnectionFailed;

            _log.Error(
                ex,
                "Failed to connect to {DataSource} data provider (ErrorCode={ErrorCode}, ExitCode={ExitCode}). " +
                "Check credentials and connectivity.",
                ctx.Config.DataSource,
                errorCode,
                errorCode.ToExitCode());

            return errorCode.ToExitCode();
        }

        try
        {
            var subscriptionManager = hostStartup.CreateSubscriptionOrchestrator(dataClient, ctx.Config.DataSource.ToString());
            var runtimeCfg = SharedStartupHelpers.EnsureDefaultSymbols(ctx.Config);
            await subscriptionManager.ApplyAsync(runtimeCfg, ct);
            var symbols = runtimeCfg.Symbols ?? Array.Empty<SymbolConfig>();

            // A depth integrity failure leaves the symbol's book stale until it is reset and the
            // provider replays it. The policy re-requests depth (rate-limited and circuit-broken);
            // the simulated feed exercises a stale book on purpose and resets it itself.
            if (!ctx.CliArgs.SimulateFeed)
            {
                var resubscribePolicy = new AutoResubscribePolicy(subscriptionManager);
                // A stale book reports every rejected update; run at most one recovery per symbol.
                var recovering = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                depthResubscribePolicy = resubscribePolicy;
                depthIntegrityHandler = evt =>
                {
                    if (recovering.TryAdd(evt.Symbol, 0))
                        _ = RecoverDepthAsync(resubscribePolicy, evt, recovering, ct);
                };
                depthCollector.IntegrityDetected += depthIntegrityHandler;
            }
            gapBackfillSymbols = symbols.Select(static s => s.Symbol).ToArray();

            if (ctx.Deployment.HotReloadEnabled)
            {
                watcher = ctx.ConfigurationService.StartHotReload(ctx.ConfigPath, newCfg =>
                {
                    var nextCfg = SharedStartupHelpers.EnsureDefaultSymbols(newCfg);
                    _ = subscriptionManager.ApplyAsync(nextCfg, ct).ContinueWith(task =>
                    {
                        if (task.IsCanceled)
                        {
                            return;
                        }

                        if (task.IsFaulted)
                        {
                            _log.Error(task.Exception?.GetBaseException(), "Failed to apply hot-reloaded configuration");
                            return;
                        }

                        gapBackfillSymbols = nextCfg.Symbols?.Select(static s => s.Symbol).ToArray()
                            ?? Array.Empty<string>();
                        _ = statusWriter.WriteOnceAsync();
                        _log.Information("Applied hot-reloaded configuration: {Count} symbols", nextCfg.Symbols?.Length ?? 0);
                    }, TaskScheduler.Default);

                    // Tolerance edits saved by a UI in another process reach this collector through the file.
                    var qualityMonitor = hostStartup.GetService<DataQualityMonitoringService>();
                    if (qualityMonitor is not null)
                    {
                        try
                        {
                            // UpdatePolicy validates; an out-of-bounds file edit keeps the current tolerances.
                            qualityMonitor.CrossProvider.UpdatePolicy(CrossProviderTolerancePolicy.FromConfig(nextCfg));
                        }
                        catch (ArgumentException ex)
                        {
                            _log.Warning(ex, "Ignored hot-reloaded cross-provider tolerances outside supported bounds");
                        }
                    }

                    liveRuntime.Configuration.SignalReload();
                }, ex => _log.Error(ex, "Configuration watcher error"));

                liveRuntime.Configuration.SignalReload();
                _log.Information("Watching {ConfigPath} for subscription and provider changes", ctx.ConfigPath);
            }

            if (ctx.CliArgs.SimulateFeed)
            {
                var now = DateTimeOffset.UtcNow;
                var sym = symbols[0].Symbol;

                // The simulated feed self-identifies as SAMPLE — never as a real vendor.
                depthCollector.OnDepth(new MarketDepthUpdate(now, sym, 0, DepthOperation.Insert, OrderBookSide.Bid, 500.24m, 300m, "MM1", Source: MarketDataSources.Sample));
                depthCollector.OnDepth(new MarketDepthUpdate(now, sym, 0, DepthOperation.Insert, OrderBookSide.Ask, 500.26m, 250m, "MM2", Source: MarketDataSources.Sample));
                depthCollector.OnDepth(new MarketDepthUpdate(now, sym, 0, DepthOperation.Update, OrderBookSide.Bid, 500.24m, 350m, "MM1", Source: MarketDataSources.Sample));
                depthCollector.OnDepth(new MarketDepthUpdate(now, sym, 3, DepthOperation.Update, OrderBookSide.Ask, 500.30m, 100m, "MMX", Source: MarketDataSources.Sample));
                depthCollector.ResetSymbolStream(sym);
                depthCollector.OnDepth(new MarketDepthUpdate(now, sym, 0, DepthOperation.Insert, OrderBookSide.Bid, 500.20m, 100m, "MM3", Source: MarketDataSources.Sample));
                depthCollector.OnDepth(new MarketDepthUpdate(now, sym, 0, DepthOperation.Insert, OrderBookSide.Ask, 500.22m, 90m, "MM4", Source: MarketDataSources.Sample));

                tradeCollector.OnTrade(new MarketTradeUpdate(now, sym, 500.21m, 100, AggressorSide.Buy, SequenceNumber: 1, StreamId: "SIM", Venue: "TEST", Source: MarketDataSources.Sample));

                await Task.Delay(200, ct);
            }

            await statusWriter.WriteOnceAsync();
            _log.Information("Collector ready at {StoragePath}; waiting for shutdown", storageOpt.RootPath);

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.Information("Shutdown requested; disconnecting from data provider...");
        }
        finally
        {
            if (depthIntegrityHandler is not null)
                depthCollector.IntegrityDetected -= depthIntegrityHandler;

            if (depthResubscribePolicy is not null)
                await depthResubscribePolicy.DisposeAsync().ConfigureAwait(false);

            if (gapBackfill is not null)
            {
                foreach (var gapSource in gapSources)
                    gapBackfill.Unsubscribe(gapSource);
            }

            if (watcher is not null)
            {
                await watcher.DisposeAsync().ConfigureAwait(false);
                _log.Information("Configuration watcher stopped");
            }

            try
            {
                using var disconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await dataClient.DisconnectAsync(disconnectCts.Token);
                _log.Information("Data provider disconnect completed");
            }
            catch (OperationCanceledException)
            {
                _log.Warning("Data provider disconnect did not complete within the shutdown timeout");
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Data provider disconnect raised an error during shutdown");
            }

            var pipelineMetrics = pipeline.EventMetrics;
            _log.Information(
                "Shutdown complete. Metrics: published={Published}, integrity={Integrity}, dropped={Dropped}",
                pipelineMetrics.Published,
                pipelineMetrics.Integrity,
                pipelineMetrics.Dropped);
        }

        return 0;
    }

    /// <summary>
    /// Runs depth recovery off the provider callback thread. Failures are already counted by the
    /// policy's breakers; this only keeps an unobserved task from surfacing them.
    /// </summary>
    private async Task RecoverDepthAsync(
        AutoResubscribePolicy policy,
        DepthIntegrityEvent evt,
        ConcurrentDictionary<string, byte> recovering,
        CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            await policy.OnDepthIntegrityEventAsync(evt, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown.
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Depth recovery for {Symbol} failed", evt.Symbol);
        }
        finally
        {
            recovering.TryRemove(evt.Symbol, out _);
        }
    }

    /// <summary>
    /// Picks the rule's primary when it has a client and is enabled, otherwise the first enabled
    /// provider with a client. If every provider is disabled the primary (or first) is kept so the
    /// collector still streams, and a warning is logged.
    /// </summary>
    internal static string SelectInitialProvider(
        FailoverRuleConfig rule,
        IReadOnlyDictionary<string, IMarketDataClient> providerMap,
        StreamingFailoverService failoverService)
    {
        var ordered = new[] { rule.PrimaryProviderId }
            .Concat(rule.BackupProviderIds ?? [])
            .Where(providerMap.ContainsKey)
            .ToArray();
        var enabled = ordered.FirstOrDefault(failoverService.IsProviderEnabled);
        if (enabled is not null)
            return enabled;

        var fallback = ordered.FirstOrDefault() ?? providerMap.Keys.First();
        Log.ForContext<CollectorModeRunner>().Warning(
            "Every streaming provider for failover rule {RuleId} is disabled; starting on {ProviderId} until one is enabled",
            rule.Id,
            fallback);
        return fallback;
    }

    private LiveRuntimeRegistration PublishLiveRuntime(
        HostStartup hostStartup,
        string configPath,
        AppConfig startup,
        StreamingFailoverService? failoverService,
        ProviderConfigReconciler? reconciler,
        CancellationToken lifetime)
    {
        var store = new ConfigStore(configPath);
        if (failoverService is null || reconciler is null)
        {
            var singleSource = new CollectorConfigurationRuntime(store, new SingleSourceProviderConfigApplier(), startup, _log, lifetime);
            return new LiveRuntimeRegistration(null, null, singleSource, null);
        }

        var registry = hostStartup.GetService<StreamingFailoverRegistry>() ?? StreamingFailoverRegistry.Process;
        registry.Service = failoverService;
        if (!ReferenceEquals(registry, StreamingFailoverRegistry.Process))
            StreamingFailoverRegistry.Process.Service = failoverService;

        var configuration = new CollectorConfigurationRuntime(store, reconciler, startup, _log, lifetime);
        _log.Information("Provider and failover settings saved to {ConfigPath} now apply to the running collector", configPath);
        return new LiveRuntimeRegistration(registry, failoverService, configuration, reconciler);
    }

    private sealed class LiveRuntimeRegistration(
        StreamingFailoverRegistry? registry,
        StreamingFailoverService? service,
        CollectorConfigurationRuntime configuration,
        ProviderConfigReconciler? reconciler) : IAsyncDisposable
    {
        public CollectorConfigurationRuntime Configuration { get; } = configuration;

        public async ValueTask DisposeAsync()
        {
            await Configuration.DisposeAsync().ConfigureAwait(false);
            if (registry is not null && ReferenceEquals(registry.Service, service))
                registry.Service = null;
            if (ReferenceEquals(StreamingFailoverRegistry.Process.Service, service) && service is not null)
                StreamingFailoverRegistry.Process.Service = null;
            reconciler?.Dispose();
        }
    }

    private async ValueTask DisposeClientAsync(IMarketDataClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Streaming provider client raised an error during failed failover construction cleanup");
        }
    }

    /// <summary>
    /// Owns the monitor, diagnostics feed and registry publication for a collector streaming from
    /// one provider without failover.
    /// </summary>
    private sealed class SingleProviderHealthLease : IDisposable
    {
        private ConnectionHealthMonitor? _monitor;
        private ConnectionDiagnosticsHealthFeed? _feed;
        private IDisposable? _publication;

        public void Start(IMarketDataClient client, string providerName, ILogger log)
        {
            var connectionId = ProviderIdentity.NormalizeId(providerName);
            var monitor = new ConnectionHealthMonitor();
            var feed = ConnectionDiagnosticsHealthFeed.TryStart(client, monitor, connectionId, providerName);
            if (feed is null)
            {
                monitor.Dispose();
                log.Information(
                    "Connection health is not tracked for {Provider}: its client does not report connection lifecycle diagnostics",
                    providerName);
                return;
            }

            _monitor = monitor;
            _feed = feed;
            _publication = ConnectionHealthRegistry.Process.Publish(monitor);
        }

        public void Dispose()
        {
            _publication?.Dispose();
            _feed?.Dispose();
            _monitor?.Dispose();
        }
    }

    private sealed class FailoverResourceLease : IDisposable
    {
        private readonly StreamingFailoverService? _failoverService;
        private readonly ConnectionHealthMonitor? _healthMonitor;

        public FailoverResourceLease(
            StreamingFailoverService? failoverService,
            ConnectionHealthMonitor? healthMonitor)
        {
            _failoverService = failoverService;
            _healthMonitor = healthMonitor;
        }

        public void Dispose()
        {
            _failoverService?.Dispose();
            _healthMonitor?.Dispose();
        }
    }
}
