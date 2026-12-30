#if IBAPI
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using IBApi;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Core.Performance;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Resilience;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Serilog;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

public sealed partial class EnhancedIBConnectionManager : EWrapper, IDisposable
{
    private static readonly ILogger _log = LoggingSetup.ForContext<EnhancedIBConnectionManager>();
    private readonly IBCallbackRouter _router;

    private readonly EReaderSignal _signal;
    private readonly EClientSocket _clientSocket;
#if !IBAPI_VENDOR
    internal EClientSocket SmokeSocket => _clientSocket;
#endif
    private EReader? _reader;

    private CancellationTokenSource? _cts;
    private Task? _readerLoop;
    private readonly ProviderConnectionSupervisor _connectionSupervisor;

    private int _nextDepthTickerId = 10_000;
    private readonly ConcurrentDictionary<int, string> _depthTickerMap = new();
    private readonly ConcurrentDictionary<int, bool> _depthTickerSmartDepthMap = new();
    private readonly ConcurrentDictionary<int, DepthSubscription> _depthSubscriptions = new();

    private int _nextTradeTickerId = 20_000;
    private readonly ConcurrentDictionary<int, string> _tradeTickerMap = new();
    private readonly ConcurrentDictionary<int, TradeSubscription> _tradeSubscriptions = new();

    private int _nextQuoteTickerId = 30_000;
    private readonly ConcurrentDictionary<int, string> _quoteTickerMap = new();
    private readonly ConcurrentDictionary<int, QuoteSubscription> _quoteSubscriptions = new();
    // Scanner subscriptions ride the vendor connection like the streams above:
    // scannerDataEnd is a refresh delimiter rather than completion, so a live scanner must
    // survive an automatic reconnect. The originating request is retained by correlation id
    // and re-issued during subscription replay; cancellation, rejection, and a failed
    // submission retire it.
    private readonly ConcurrentDictionary<int, IBScannerRequest> _scannerSubscriptions = new();

    internal IBHistoricalAdmission HistoricalAdmission { get; init; } = new(TimeProvider.System);

    private int _nextHistoricalReqId = 40_000;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<List<IBApi.Bar>>> _historicalDataRequests = new();
    private readonly ConcurrentDictionary<int, List<IBApi.Bar>> _historicalDataBuffers = new();
    private int _nextBrokerRequestId = 50_000;
    private readonly ConcurrentDictionary<int, int> _marketRuleRequests = new();
    private readonly ConcurrentQueue<int> _depthExchangeRequests = new();
    // Depth-exchange ids still owed a directory callback. The callback carries no request id,
    // so a dead id left at the head of the FIFO would claim the next successful callback and
    // leave the live request unanswered forever — yet ConcurrentQueue cannot remove an interior
    // element. Liveness therefore lives here: an id joins before its FIFO enqueue and leaves
    // when its submission throws, its request is cancelled, or its callback is delivered, and
    // the dequeue skips any queued id no longer present. Entries are only ever removed, never
    // re-added, so a cancellation for an id that never reached the FIFO cannot leave anything
    // behind — request ids are process-monotonic and never reused.
    private readonly ConcurrentDictionary<int, bool> _liveDepthExchangeSubmissions = new();

    // Ids submitted through the IIBDataServiceTransport surface. IB's error() callback is one
    // funnel for every id domain on this client -- order ids included -- so RequestRejected must
    // forward only ids this transport actually issued for the data services, or a numeric
    // collision with an unrelated domain would reject a live data request.
    private readonly ConcurrentDictionary<int, byte> _dataServiceRequestIds = new();

    private void TrackDataServiceRequest(int requestId) => _dataServiceRequestIds[requestId] = 0;

    // Performance monitoring
    private readonly ConnectionWarmUp _warmUp;
    private HeartbeatMonitor? _heartbeatMonitor;

    // Connection state
    private volatile bool _disposed;
    private long _lastMessageTimestamp;
    private long _connectionEstablishedTimestamp;
    private long _totalMessagesReceived;
    private DateTimeOffset? _lastMessageReceivedAt;

    // Latency tracking
    private long _currentTimeRequestTimestamp;
    private double _lastRoundTripLatencyUs;

    public EnhancedIBConnectionManager(
        IBCallbackRouter router,
        string host = "127.0.0.1",
        int port = 7497,
        int clientId = 1,
        bool enableAutoReconnect = true,
        bool enableHeartbeat = true,
        int maxReconnectAttempts = ProviderConnectionSupervisor.UnlimitedReconnectAttempts)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _signal = new EReaderMonitorSignal();
        _clientSocket = new EClientSocket(this, _signal);

        Host = host;
        Port = port;
        ClientId = clientId;
        EnableAutoReconnect = enableAutoReconnect;
        EnableHeartbeat = enableHeartbeat;

        // Initialize performance utilities
        _warmUp = new ConnectionWarmUp(
            warmUpInterval: TimeSpan.FromMinutes(5),
            warmUpIterations: 5);

        _connectionSupervisor = new ProviderConnectionSupervisor(
            providerName: "Interactive Brokers",
            // TWS and Gateway restart daily and can stay down for hours, so the default has no limit.
            maxReconnectAttempts: maxReconnectAttempts,
            retryBaseDelay: TimeSpan.FromSeconds(1),
            maxRetryDelay: TimeSpan.FromMinutes(2),
            logger: _log,
            attemptsBeforeFailed: 10);
        _connectionSupervisor.StateChanged += OnConnectionSupervisorStateChanged;
    }

    public string Host { get; }
    public int Port { get; }
    public int ClientId { get; }
    public bool EnableAutoReconnect { get; set; }
    public bool EnableHeartbeat { get; set; }

    public bool IsConnected => _connectionSupervisor.IsConnected && IsTransportConnected;
    private bool IsTransportConnected => _clientSocket.IsConnected();
    public bool IsReconnecting => _connectionSupervisor.IsReconnecting;
    public long TotalMessagesReceived => Interlocked.Read(ref _totalMessagesReceived);
    public long ReconnectAttempts => _connectionSupervisor.GetSnapshot().ReconnectAttempts;
    public double LastRoundTripLatencyUs => _lastRoundTripLatencyUs;
    public WarmUpStatistics? LastWarmUpStats => _warmUp.LastWarmUpStats;

    public TimeSpan ConnectionUptime
    {
        get
        {
            var ts = Interlocked.Read(ref _connectionEstablishedTimestamp);
            if (ts == 0 || !IsConnected) return TimeSpan.Zero;
            return TimeSpan.FromTicks((long)((Stopwatch.GetTimestamp() - ts) *
                (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency)));
        }
    }

    /// <summary>
    /// Event raised when connection is lost.
    /// </summary>
    public event EventHandler? ConnectionLost;

    /// <summary>
    /// Event raised when connection is restored after reconnection.
    /// </summary>
    public event EventHandler? ConnectionRestored;

    /// <summary>
    /// Event raised when IB reports the accounts managed by the current login.
    /// </summary>
    public event EventHandler<IReadOnlyList<string>>? ManagedAccountsReceived;

    /// <summary>
    /// Raised when the shared connection lifecycle snapshot changes.
    /// </summary>
    public event Action<WebSocketConnectionDiagnostics>? ConnectionDiagnosticsChanged;

    /// <summary>
    /// Raised whenever a live streaming request is sent to TWS/Gateway.
    /// </summary>
    public event EventHandler? StreamingRequestSent;

    /// <summary>
    /// Event raised on latency measurement from heartbeat/time request.
    /// </summary>
    public event EventHandler<double>? LatencyMeasured;
    public event EventHandler<int>? NextValidIdReceived;
    public event EventHandler<IBOrderStatusUpdate>? OrderStatusReceived;
    public event EventHandler<IBOpenOrderUpdate>? OpenOrderReceived;
    public event EventHandler? OpenOrdersCompleted;
    public event EventHandler<IBExecutionUpdate>? ExecutionDetailsReceived;
    public event EventHandler<IBPositionUpdate>? PositionReceived;
    public event EventHandler? PositionsCompleted;
    public event EventHandler<IBAccountSummaryUpdate>? AccountSummaryReceived;
    public event EventHandler<int>? AccountSummaryCompleted;
    public event EventHandler<(int RequestId, ProviderContractDetails Details)>? ContractDetailsReceived;
    public event EventHandler<(int RequestId, ProviderOptionChainDefinition Definition)>? OptionChainDefinitionReceived;
    public event EventHandler<(int RequestId, ProviderNewsHeadline Headline)>? HistoricalNewsReceived;
    public event EventHandler<(int RequestId, ProviderNewsArticlePayload Article)>? NewsArticleReceived;
    public event EventHandler<(int RequestId, ProviderFundamentalReport Report)>? FundamentalReportReceived;
    public event EventHandler<(int RequestId, ProviderTickByTickObservation Observation)>? TickByTickReceived;
    public event EventHandler<(int RequestId, IReadOnlyList<ProviderDepthExchangeDescription> Exchanges)>? DepthExchangesReceived;
    public event EventHandler<(int RequestId, ProviderDividendEarnings Payload)>? DividendEarningsReceived;
    public event EventHandler<(int RequestId, ProviderOptionContract Contract)>? OptionContractReceived;
    public event EventHandler<(int RequestId, ProviderScannerResult Result)>? ScannerResultReceived;
    public event EventHandler<int>? ScannerBatchCompleted;
    public event EventHandler<(int RequestId, ProviderRealTimeBar Bar)>? RealTimeBarReceived;
    public event EventHandler<(int RequestId, ProviderHistoricalTick Tick, bool Completed)>? HistoricalTickReceived;
    public event EventHandler<(int RequestId, ProviderAccountPnl Pnl)>? PnlReceived;
    public event EventHandler<(int RequestId, IReadOnlyList<ProviderMarketRuleIncrement> Increments)>? MarketRuleReceived;
    public event EventHandler<int>? RequestCompleted;
    public event EventHandler<(int RequestId, string Code, string Message)>? RequestRejected;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (IsConnected) return;
        if (_disposed) throw new ObjectDisposedException(nameof(EnhancedIBConnectionManager));

        await _connectionSupervisor.ConnectAsync(
            CompleteConnectionTransactionAsync,
            ct).ConfigureAwait(false);
    }

    private async Task CompleteConnectionTransactionAsync(CancellationToken ct)
    {
        await CleanupTransportAsync(CancellationToken.None).ConfigureAwait(false);
        await ConnectTransportAsync(ct).ConfigureAwait(false);
        await ReplaySubscriptionsAsync(ct).ConfigureAwait(false);
    }

    private async Task ConnectTransportAsync(CancellationToken ct)
    {
        _clientSocket.eConnect(Host, Port, ClientId);

        // Wait briefly for connection establishment
        await Task.Delay(100, ct).ConfigureAwait(false);

        if (!IsTransportConnected)
        {
            throw new InvalidOperationException($"Failed to connect to IB Gateway at {Host}:{Port}");
        }

        _reader = new EReader(_clientSocket, _signal);
        _reader.Start();

        // Start reader loop with high priority
        var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(
            _connectionSupervisor.ConnectionLifetimeToken);
        _cts = connectionCts;
        _readerLoop = Task.Factory.StartNew(
            () => ReaderLoop(connectionCts.Token),
            connectionCts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        Interlocked.Exchange(ref _connectionEstablishedTimestamp, Stopwatch.GetTimestamp());

        // Validate the server version reported by TWS/Gateway before proceeding.
        IBApiVersionValidator.ValidateServerVersion(
            _clientSocket.ServerVersion,
            IBApiVersionValidator.MinSupportedClientVersion);

        // Start heartbeat monitor if enabled
        if (EnableHeartbeat)
        {
            StartHeartbeatMonitor();
        }
    }

    /// <summary>
    /// Performs connection warm-up by sending lightweight requests to prime the connection.
    /// Call this before market open to minimize initial latency variance.
    /// </summary>
    public async Task<WarmUpStatistics> WarmUpConnectionAsync(CancellationToken ct = default)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Connection must be established before warm-up");

        return await _warmUp.ExecuteWarmUpAsync(async token =>
        {
            // Request current time as a lightweight operation to warm up the connection
            await RequestCurrentTimeAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Requests the current server time and measures round-trip latency.
    /// </summary>
    public Task RequestCurrentTimeAsync(CancellationToken ct = default)
    {
        if (!IsConnected) return Task.CompletedTask;

        Interlocked.Exchange(ref _currentTimeRequestTimestamp, Stopwatch.GetTimestamp());
        _clientSocket.reqCurrentTime();
        return Task.CompletedTask;
    }

    private void StartHeartbeatMonitor()
    {
        _heartbeatMonitor?.Dispose();
        _heartbeatMonitor = new HeartbeatMonitor(
            heartbeatFunc: async ct =>
            {
                if (!IsConnected) return false;
                await RequestCurrentTimeAsync(ct).ConfigureAwait(false);
                return true;
            },
            interval: TimeSpan.FromSeconds(30),
            timeout: TimeSpan.FromSeconds(10));

        _heartbeatMonitor.ConnectionUnhealthy += OnHeartbeatUnhealthy;
        _heartbeatMonitor.Start();
    }

    private void OnHeartbeatUnhealthy(object? sender, EventArgs e)
    {
        NotifyConnectionLost(new TimeoutException("Interactive Brokers heartbeat became unhealthy."));
    }

    public Task DisconnectAsync(CancellationToken ct = default)
        => _connectionSupervisor.DisconnectAsync(CleanupTransportAsync, ct);

    /// <summary>
    /// Returns a safe lifecycle snapshot for the provider diagnostics endpoints.
    /// Interactive Brokers uses a TCP socket, so the WebSocket state is intentionally None.
    /// </summary>
    public WebSocketConnectionDiagnostics GetConnectionDiagnosticsSnapshot()
    {
        var supervisor = _connectionSupervisor.GetSnapshot();
        var now = DateTimeOffset.UtcNow;
        var lastActivity = _lastMessageReceivedAt ?? supervisor.LastConnectedAt;

        return new WebSocketConnectionDiagnostics(
            ProviderName: "Interactive Brokers",
            LifecycleState: supervisor.LifecycleState,
            WebSocketState: System.Net.WebSockets.WebSocketState.None,
            IsConnected: IsConnected,
            IsReconnecting: supervisor.IsReconnecting,
            ReconnectAttempts: supervisor.ReconnectAttempts,
            LastConnectedAt: supervisor.LastConnectedAt,
            LastDisconnectedAt: supervisor.LastDisconnectedAt,
            LastHeartbeatReceivedAt: _lastMessageReceivedAt,
            LastMessageReceivedAt: _lastMessageReceivedAt,
            LastReconnectAttemptAt: supervisor.LastReconnectAttemptAt,
            LastError: supervisor.LastError,
            LastFailureKind: supervisor.LastFailureKind,
            ConnectionAge: supervisor.ConnectionAge,
            IdleDuration: lastActivity.HasValue ? now - lastActivity.Value : null,
            ActiveSubscriptions: _depthSubscriptions.Count + _tradeSubscriptions.Count + _quoteSubscriptions.Count);
    }

    private async Task CleanupTransportAsync(CancellationToken ct)
    {
        var heartbeatMonitor = _heartbeatMonitor;
        var connectionCts = _cts;
        var readerLoop = _readerLoop;

        _heartbeatMonitor = null;
        _cts = null;
        _readerLoop = null;
        _reader = null;

        heartbeatMonitor?.Dispose();

        try
        {
            connectionCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (IsTransportConnected)
            _clientSocket.eDisconnect();

        if (readerLoop is not null && readerLoop.Id != Task.CurrentId)
        {
            try
            {
                await readerLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                _log.Debug(ex, "Interactive Brokers reader-loop cleanup failed");
            }
        }

        connectionCts?.Dispose();
        Interlocked.Exchange(ref _connectionEstablishedTimestamp, 0);
        ct.ThrowIfCancellationRequested();
    }

    private void OnConnectionSupervisorStateChanged(ProviderConnectionSupervisorSnapshot _)
        => ConnectionDiagnosticsChanged?.Invoke(GetConnectionDiagnosticsSnapshot());

    public void Dispose()
    {
        if (_disposed) return;

        try
        {
            DisconnectAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _connectionSupervisor.StateChanged -= OnConnectionSupervisorStateChanged;
            _connectionSupervisor.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _cts?.Dispose();
            _cts = null;
            _disposed = true;
        }
    }

    private void ReaderLoop(CancellationToken ct)
    {
        // Set thread priority for reduced latency
        ThreadingUtilities.SetHighPriority();

        while (!ct.IsCancellationRequested && IsConnected)
        {
            try
            {
                _signal.waitForSignal();
                if (ct.IsCancellationRequested) break;

                _reader?.processMsgs();
                Interlocked.Exchange(ref _lastMessageTimestamp, Stopwatch.GetTimestamp());
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException)
            {
                NotifyConnectionLost(ex);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                NotifyConnectionLost(ex);
                break;
            }
        }
    }

    private void NotifyConnectionLost(Exception? error = null)
    {
        if (_disposed || !_connectionSupervisor.MarkConnectionLost(error))
            return;

        // The subscriptions are retained for replay, but nothing routes while the link is down,
        // and each depth book is cleared rather than left frozen at its last levels where readers
        // would take it for a live book. Replay re-registers the tickers and rebuilds the books.
        _router.UnregisterAllStreamingTickers();
        foreach (var subscription in _depthSubscriptions.Values)
            _router.ResetDepthBook(subscription.Symbol);

        ConnectionLost?.Invoke(this, EventArgs.Empty);

        if (EnableAutoReconnect)
            _ = TriggerReconnectAsync();
    }

    private async Task TriggerReconnectAsync(CancellationToken ct = default)
    {
        try
        {
            var reconnected = await _connectionSupervisor.ReconnectAsync(
                CompleteConnectionTransactionAsync,
                ct).ConfigureAwait(false);

            // Lost again already: the reconnect of that loss reports the restoration.
            if (reconnected && _connectionSupervisor.IsConnected)
            {
                ConnectionRestored?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            // Explicit shutdown cancelled the supervised reconnect.
        }
        catch (Exception ex)
        {
            _connectionSupervisor.RecordFailure(ex);
            _log.Error(ex, "Interactive Brokers supervised reconnect failed");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordMessageReceived()
    {
        Interlocked.Increment(ref _totalMessagesReceived);
        Interlocked.Exchange(ref _lastMessageTimestamp, Stopwatch.GetTimestamp());
        _lastMessageReceivedAt = DateTimeOffset.UtcNow;
    }

    // -----------------------
    // Depth subscriptions
    // -----------------------
    public int SubscribeMarketDepth(string symbol, Contract contract, int depthLevels = 10, bool smartDepth = true)
    {
        if (string.IsNullOrWhiteSpace(symbol)) throw new ArgumentException("symbol required", nameof(symbol));
        if (contract is null) throw new ArgumentNullException(nameof(contract));

        var id = Interlocked.Increment(ref _nextDepthTickerId);
        _depthTickerMap[id] = symbol;
        _depthSubscriptions[id] = new DepthSubscription(symbol, contract, depthLevels, smartDepth);

        // Router needs this mapping for callbacks
        _router.RegisterDepthTicker(id, symbol);
        _depthTickerSmartDepthMap[id] = smartDepth;

        SendDepthSubscription(id, contract, depthLevels, smartDepth);
        return id;
    }

    /// <summary>
    /// Subscribe to L2 depth using a SymbolConfig (contract built via ContractFactory).
    /// </summary>
    public int SubscribeMarketDepth(SymbolConfig cfg, bool smartDepth = true)
    {
        if (cfg is null) throw new ArgumentNullException(nameof(cfg));
        var contract = ContractFactory.Create(cfg);
        var levels = cfg.DepthLevels <= 0 ? 10 : cfg.DepthLevels;
        return SubscribeMarketDepth(cfg.Symbol, contract, levels, smartDepth);
    }

    public void UnsubscribeMarketDepth(int tickerId)
    {
        var smartDepth = _depthTickerSmartDepthMap.TryRemove(tickerId, out var storedSmartDepth) && storedSmartDepth;
        _clientSocket.cancelMktDepth(tickerId, smartDepth);
        _router.UnregisterDepthTicker(tickerId);
        _depthTickerMap.TryRemove(tickerId, out _);
        _depthSubscriptions.TryRemove(tickerId, out _);
        StreamingRequestSent?.Invoke(this, EventArgs.Empty);
    }


    // -----------------------
    // Trade (tick-by-tick) subscriptions
    // -----------------------
    public int SubscribeTrades(SymbolConfig cfg)
    {
        if (cfg is null) throw new ArgumentNullException(nameof(cfg));
        var contract = ContractFactory.Create(cfg);

        var id = Interlocked.Increment(ref _nextTradeTickerId);
        _tradeTickerMap[id] = cfg.Symbol;
        _tradeSubscriptions[id] = new TradeSubscription(cfg.Symbol, contract);
        _router.RegisterTradeTicker(id, cfg.Symbol);

        // tickType can be "AllLast" (prints + special conditions) or "Last".
        SendTradeSubscription(id, contract);
        return id;
    }

    public void UnsubscribeTrades(int tickerId)
    {
        _clientSocket.cancelTickByTickData(tickerId);
        _router.UnregisterTradeTicker(tickerId);
        _tradeTickerMap.TryRemove(tickerId, out _);
        _tradeSubscriptions.TryRemove(tickerId, out _);
        StreamingRequestSent?.Invoke(this, EventArgs.Empty);
    }

    // -----------------------
    // Level 1 quote subscriptions (reqMktData)
    // -----------------------

    /// <summary>
    /// Subscribe to Level 1 streaming market data for a symbol using reqMktData.
    /// Uses free Cboe One + IEX data for US equities.
    /// </summary>
    /// <param name="cfg">Symbol configuration.</param>
    /// <param name="genericTickList">Comma-separated generic tick types (e.g., "233,236" for RT Volume + Shortable).</param>
    /// <param name="snapshot">True for one-time snapshot (uses monthly quota).</param>
    /// <param name="regulatorySnapshot">True for regulatory snapshot ($0.01/request).</param>
    /// <returns>The subscription request ID.</returns>
    public int SubscribeQuotes(SymbolConfig cfg, string? genericTickList = null, bool snapshot = false, bool regulatorySnapshot = false)
    {
        if (cfg is null) throw new ArgumentNullException(nameof(cfg));
        var contract = ContractFactory.Create(cfg);
        var ticks = genericTickList ?? IBGenericTickTypes.DefaultEquityGenericTicks;

        var id = Interlocked.Increment(ref _nextQuoteTickerId);
        _quoteTickerMap[id] = cfg.Symbol;
        _quoteSubscriptions[id] = new QuoteSubscription(
            cfg.Symbol,
            contract,
            ticks,
            snapshot,
            regulatorySnapshot);
        _router.RegisterQuoteTicker(id, cfg.Symbol);

        SendQuoteSubscription(id, contract, ticks, snapshot, regulatorySnapshot);
        return id;
    }

    /// <summary>
    /// Unsubscribe from Level 1 market data.
    /// </summary>
    public void UnsubscribeQuotes(int tickerId)
    {
        _clientSocket.cancelMktData(tickerId);
        _router.UnregisterQuoteTicker(tickerId);
        _quoteTickerMap.TryRemove(tickerId, out _);
        _quoteSubscriptions.TryRemove(tickerId, out _);
        StreamingRequestSent?.Invoke(this, EventArgs.Empty);
    }

    private Task ReplaySubscriptionsAsync(CancellationToken ct)
    {
        // Start from no registrations so the router routes exactly the subscriptions re-sent
        // below; a ticker with no retained subscription must not route after a (re)connect.
        _router.UnregisterAllStreamingTickers();

        foreach (var (tickerId, subscription) in _depthSubscriptions.OrderBy(pair => pair.Key))
        {
            ct.ThrowIfCancellationRequested();
            _router.RegisterDepthTicker(tickerId, subscription.Symbol);
            // TWS replays the full book from position 0; levels kept from before the drop would
            // otherwise be duplicated alongside the replayed ones.
            _router.ResetDepthBook(subscription.Symbol);
            SendDepthSubscription(
                tickerId,
                subscription.Contract,
                subscription.DepthLevels,
                subscription.SmartDepth);
        }

        foreach (var (tickerId, subscription) in _tradeSubscriptions.OrderBy(pair => pair.Key))
        {
            ct.ThrowIfCancellationRequested();
            _router.RegisterTradeTicker(tickerId, subscription.Symbol);
            SendTradeSubscription(tickerId, subscription.Contract);
        }

        foreach (var (tickerId, subscription) in _quoteSubscriptions.OrderBy(pair => pair.Key))
        {
            ct.ThrowIfCancellationRequested();
            _router.RegisterQuoteTicker(tickerId, subscription.Symbol);
            SendQuoteSubscription(
                tickerId,
                subscription.Contract,
                subscription.GenericTickList,
                subscription.Snapshot,
                subscription.RegulatorySnapshot);
        }

        foreach (var (requestId, request) in _scannerSubscriptions.OrderBy(pair => pair.Key))
        {
            ct.ThrowIfCancellationRequested();
            // Re-issued under the same correlation id: the retained read model continues the
            // same stream, and the next scanner batch replaces the accumulated rows at the
            // refresh delimiter.
            _clientSocket.reqScannerSubscription(requestId, CreateScannerSubscription(request), [], []);
        }

        return Task.CompletedTask;
    }

    private void SendDepthSubscription(int tickerId, Contract contract, int depthLevels, bool smartDepth)
    {
#if IBAPI_VENDOR
        _clientSocket.reqMarketDepth(tickerId, contract, depthLevels, smartDepth, null);
#else
        _clientSocket.reqMktDepth(tickerId, contract, depthLevels, smartDepth, null);
#endif
        StreamingRequestSent?.Invoke(this, EventArgs.Empty);
    }

    private void SendTradeSubscription(int tickerId, Contract contract)
    {
        _clientSocket.reqTickByTickData(tickerId, contract, "AllLast", 0, ignoreSize: false);
        StreamingRequestSent?.Invoke(this, EventArgs.Empty);
    }

    private void SendQuoteSubscription(
        int tickerId,
        Contract contract,
        string genericTickList,
        bool snapshot,
        bool regulatorySnapshot)
    {
        _clientSocket.reqMktData(
            tickerId,
            contract,
            genericTickList,
            snapshot,
            regulatorySnapshot,
            null);
        StreamingRequestSent?.Invoke(this, EventArgs.Empty);
    }

    // -----------------------
    // Historical data requests
    // -----------------------

    /// <summary>
    /// Request historical bars for a symbol.
    /// Requires active Level 1 streaming subscription for US equities.
    /// </summary>
    /// <param name="cfg">Symbol configuration.</param>
    /// <param name="endDateTime">End date/time (empty string = now).</param>
    /// <param name="durationStr">Duration (e.g., "1 D", "1 W", "1 M").</param>
    /// <param name="barSizeSetting">Bar size (e.g., "1 min", "1 hour", "1 day").</param>
    /// <param name="whatToShow">Data type (TRADES, MIDPOINT, BID, ASK, etc.).</param>
    /// <param name="useRTH">True = Regular Trading Hours only.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of historical bars.</returns>
    public Task<List<IBApi.Bar>> RequestHistoricalDataAsync(
        SymbolConfig cfg,
        string endDateTime,
        string durationStr,
        string barSizeSetting,
        string whatToShow,
        bool useRTH = true,
        CancellationToken ct = default)
        => RequestHistoricalBarsAsync(cfg, endDateTime, durationStr, barSizeSetting, whatToShow,
            useRTH, 0, null, ct);

    internal async Task<List<IBApi.Bar>> RequestHistoricalBarsAsync(SymbolConfig cfg, string endDateTime,
        string durationStr, string barSizeSetting, string whatToShow, bool useRTH, int headroomPercent,
        HistoricalBackfillRequestScope? observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ct.ThrowIfCancellationRequested();
        var connection = _cts;
        if (connection is null || !IsConnected)
            throw new InvalidOperationException("Not connected to IB Gateway/TWS");

        CancellationToken connectionToken;
        try
        {
            connectionToken = connection.Token;
        }
        catch (ObjectDisposedException ex)
        {
            throw new OperationCanceledException("IBKR disconnected during historical admission.", ex);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, connectionToken);
        var contract = ContractFactory.Create(cfg);
        var request = HistoricalRequestKey(contract, endDateTime, durationStr, barSizeSetting, whatToShow, useRTH);
        return await HistoricalAdmission.RunAsync(request, headroomPercent,
            observation is null ? null : delay => observation.Throttled("ibkr", "quota-admission", delay),
            () => SendHistoricalBarsAsync(contract, endDateTime, durationStr, barSizeSetting, whatToShow,
                useRTH, observation, lifetime.Token), lifetime.Token).ConfigureAwait(false);
    }

    private static IBHistoricalRequest HistoricalRequestKey(Contract contract, string end, string duration,
        string size, string measurement, bool regularHours)
    {
        // Key the resolved wire contract, including preferreds and derivative terms.
        var identity = contract.ConId > 0
            ? FormattableString.Invariant($"id:{contract.ConId}")
            : FormattableString.Invariant($"{contract.SecType}|{contract.Currency}|{contract.Symbol}|{contract.LocalSymbol}|{contract.PrimaryExch}|{contract.TradingClass}|{contract.LastTradeDateOrContractMonth}|{contract.Strike:R}|{contract.Right}|{contract.Multiplier}");
        var normalizedSize = size.Trim().ToLowerInvariant();
        return new IBHistoricalRequest(identity.ToUpperInvariant(), contract.Exchange.Trim().ToUpperInvariant(),
            measurement.Trim().ToUpperInvariant(), normalizedSize == "1 sec" ? IBBarSizes.Secs1 : normalizedSize, end.Trim(),
            duration.Trim().ToUpperInvariant(), regularHours);
    }

    private async Task<List<IBApi.Bar>> SendHistoricalBarsAsync(Contract contract, string endDateTime,
        string durationStr, string barSizeSetting, string whatToShow, bool useRTH,
        HistoricalBackfillRequestScope? observation, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextHistoricalReqId);

        var tcs = new TaskCompletionSource<List<IBApi.Bar>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _historicalDataRequests[id] = tcs;
        _historicalDataBuffers[id] = new List<IBApi.Bar>();

        try
        {
            ct.ThrowIfCancellationRequested();
            observation?.RequestStarted("ibkr");
            ct.ThrowIfCancellationRequested();
            _clientSocket.reqHistoricalData(
                id,
                contract,
                endDateTime,
                durationStr,
                barSizeSetting,
                whatToShow,
                useRTH ? 1 : 0,
                // formatDate 2 = epoch seconds for intraday bars (daily bars stay "yyyyMMdd").
                // Format 1 returns intraday times in the TWS login time zone, which the parser
                // cannot know and used to read as UTC.
                2,
                false, // keepUpToDate
                null); // chartOptions

            // Register after dispatch so cancellation cannot reach the socket
            // before its request. Register invokes immediately if already cancelled.
            await using var registration = ct.Register(() =>
            {
                if (_historicalDataRequests.TryRemove(id, out var t))
                {
                    _historicalDataBuffers.TryRemove(id, out _);
                    t.TrySetCanceled(ct);
                    _clientSocket.cancelHistoricalData(id);
                }
            });

            var response = await tcs.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return response;
        }
        catch
        {
            _historicalDataRequests.TryRemove(id, out _);
            _historicalDataBuffers.TryRemove(id, out _);
            throw;
        }
    }

    public void RequestNextValidId()
    {
        if (!IsConnected) throw new InvalidOperationException("Not connected to IB Gateway/TWS");
        _clientSocket.reqIds(-1);
    }

    public Task PlaceOrderAsync(int orderId, OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsConnected) throw new InvalidOperationException("Not connected to IB Gateway/TWS");
        ct.ThrowIfCancellationRequested();

        var contract = BuildBrokerageContract(request);
        var order = BuildBrokerageOrder(orderId, request);
        _clientSocket.placeOrder(orderId, contract, order);
        return Task.CompletedTask;
    }

    public Task CancelOrderAsync(int orderId, CancellationToken ct = default)
    {
        if (!IsConnected) throw new InvalidOperationException("Not connected to IB Gateway/TWS");
        ct.ThrowIfCancellationRequested();

        _clientSocket.cancelOrder(orderId, new IBApi.OrderCancel());
        return Task.CompletedTask;
    }

    public int ReserveAccountSummaryRequestId()
    {
        if (!IsConnected) throw new InvalidOperationException("Not connected to IB Gateway/TWS");

        return Interlocked.Increment(ref _nextBrokerRequestId);
    }

    public void RequestAccountSummary(int requestId)
    {
        if (!IsConnected) throw new InvalidOperationException("Not connected to IB Gateway/TWS");
        if (requestId <= 0) throw new ArgumentOutOfRangeException(nameof(requestId));

        _clientSocket.reqAccountSummary(
            requestId,
            "All",
            "NetLiquidation,TotalCashValue,SettledCash,BuyingPower,InitMarginReq,MaintMarginReq,ExcessLiquidity,SMA,Currency");
    }

    public void CancelAccountSummary(int requestId)
    {
        if (IsConnected)
            _clientSocket.cancelAccountSummary(requestId);
    }

    public void RequestPositions()
    {
        if (!IsConnected) throw new InvalidOperationException("Not connected to IB Gateway/TWS");
        _clientSocket.reqPositions();
    }

    public void CancelPositions()
    {
        if (IsConnected)
            _clientSocket.cancelPositions();
    }

    public void RequestOpenOrders()
    {
        if (!IsConnected) throw new InvalidOperationException("Not connected to IB Gateway/TWS");
        _clientSocket.reqOpenOrders();
    }


    /// <summary>
    /// Request historical bars with default settings for daily OHLCV data.
    /// </summary>
    public Task<List<IBApi.Bar>> RequestDailyBarsAsync(
        SymbolConfig cfg,
        int daysBack = 30,
        bool useRTH = true,
        CancellationToken ct = default)
    {
        // The dash form is interpreted by IB as UTC, so the end time must be the UTC clock.
        var endDateTime = DateTime.UtcNow.ToString("yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture);
        return RequestHistoricalDataAsync(
            cfg,
            endDateTime,
            $"{daysBack} D",
            IBBarSizes.Day1,
            IBWhatToShow.Trades,
            useRTH,
            ct);
    }

    // -----------------------
    // IB entitlement-sensitive data services
    private void ThrowIfNotConnected()
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected to IB Gateway/TWS");
    }

    // -----------------------
    public void RequestScanner(int requestId, IBScannerRequest request)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _scannerSubscriptions[requestId] = request;
            _clientSocket.reqScannerSubscription(requestId, CreateScannerSubscription(request), [], []);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing — nor be re-issued as a live subscription on reconnect.
            _scannerSubscriptions.TryRemove(requestId, out _);
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    private static ScannerSubscription CreateScannerSubscription(IBScannerRequest request) => new()
    {
        Instrument = request.Instrument,
        LocationCode = request.LocationCode,
        ScanCode = request.ScanCode,
        NumberOfRows = request.NumberOfRows,
        AbovePrice = request.AbovePrice,
        AboveVolume = request.AboveVolume
    };

    public void RequestContractDetails(int requestId, SymbolConfig contract)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _clientSocket.reqContractDetails(requestId, ContractFactory.Create(contract));
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestOptionChain(int requestId, SymbolConfig underlying)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            if (underlying.ConId is not int conId || conId <= 0)
                throw new ArgumentException("IB option-chain requests require the resolved underlying ConId.", nameof(underlying));
            _clientSocket.reqSecDefOptParams(requestId, underlying.Symbol, string.Empty, ContractFactory.ResolveSecType(underlying), conId);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestHistoricalNews(int requestId, int conId, string providerCodes, DateTimeOffset start, DateTimeOffset end, int maximumResults)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _clientSocket.reqHistoricalNews(requestId, conId, providerCodes,
                start.UtcDateTime.ToString("yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture),
                end.UtcDateTime.ToString("yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture), maximumResults, []);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestNewsArticle(int requestId, string providerCode, string articleId)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _clientSocket.reqNewsArticle(requestId, providerCode, articleId, []);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestFundamentals(int requestId, SymbolConfig contract, string reportType)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _clientSocket.reqFundamentalData(requestId, ContractFactory.Create(contract), reportType, []);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestDividendEarnings(int requestId, SymbolConfig contract)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _clientSocket.reqMktData(requestId, ContractFactory.Create(contract), "456,258", false, false, []);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestTickByTick(int requestId, SymbolConfig contract, string tickType, int numberOfTicks, bool ignoreSize)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _clientSocket.reqTickByTickData(requestId, ContractFactory.Create(contract), tickType, numberOfTicks, ignoreSize);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestPnl(int requestId, string account, string? modelCode)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _clientSocket.reqPnL(requestId, account, modelCode ?? string.Empty);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestMarketRule(int requestId, int marketRuleId)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            _marketRuleRequests[marketRuleId] = requestId;
            _clientSocket.reqMarketRule(marketRuleId);
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing — and the vendor-id correlation must go with it, or a
            // later unrelated error on this marketRuleId would be translated to the dead
            // request.
            _marketRuleRequests.TryRemove(marketRuleId, out _);
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    public void RequestDepthExchanges(int requestId)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
            // Liveness must exist before the id is visible in the FIFO, or a concurrent
            // directory callback could dequeue the id and judge it dead.
            _liveDepthExchangeSubmissions[requestId] = true;
            _depthExchangeRequests.Enqueue(requestId);
            _clientSocket.reqMktDepthExchanges();
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing — and its liveness dies with it, so a queued slot (when
            // the failure followed the enqueue) is skipped instead of claiming the next
            // successful directory callback while the live request behind it waits forever.
            // A failure before the liveness entry was added (disconnected) makes the removal
            // a no-op, leaving nothing behind across an outage's retries.
            _liveDepthExchangeSubmissions.TryRemove(requestId, out _);
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    /// <summary>
    /// Dequeues the next depth-exchange correlation id that is still live, discarding queued
    /// ids whose vendor submission failed or whose request was cancelled. Both directory
    /// callbacks (the smoke-build shape and the official SDK's <c>mktDepthExchanges</c>) route
    /// through this so a dead submission can never consume a live request's response.
    /// </summary>
    private bool TryDequeueLiveDepthExchangeRequest(out int requestId)
    {
        while (_depthExchangeRequests.TryDequeue(out requestId))
        {
            if (_liveDepthExchangeSubmissions.TryRemove(requestId, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Starts a correlated, five-second real-time bar stream.</summary>
    public void RequestRealTimeBars(int requestId, IBRealTimeBarRequest request)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
#if IBAPI_VENDOR
            _clientSocket.reqRealTimeBars(requestId, ContractFactory.Create(request.Contract), 5, request.WhatToShow, request.UseRegularTradingHours, []);
#else
            throw new NotSupportedException("Real-time bars require the official Interactive Brokers vendor SDK.");
#endif
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    /// <summary>Requests a bounded historical-tick page with explicit time bounds.</summary>
    public void RequestHistoricalTicks(int requestId, IBHistoricalTickRequest request)
    {
        TrackDataServiceRequest(requestId);
        try
        {
            ThrowIfNotConnected();
#if IBAPI_VENDOR
            _clientSocket.reqHistoricalTicks(requestId, ContractFactory.Create(request.Contract),
                request.Start?.UtcDateTime.ToString("yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty,
                request.End?.UtcDateTime.ToString("yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty,
                request.NumberOfTicks, request.WhatToShow, request.UseRegularTradingHours ? 1 : 0, false, []);
#else
            throw new NotSupportedException("Historical ticks require the official Interactive Brokers vendor SDK.");
#endif
        }
        catch
        {
            // The submission never reached the vendor, so the id must not stay eligible
            // for rejection routing.
            _dataServiceRequestIds.TryRemove(requestId, out _);
            throw;
        }
    }

    /// <summary>Cancels the associated vendor stream when its request lifetime ends.</summary>
    public void CancelDataRequest(int requestId, string capability)
    {
        if (capability == "depth-exchanges")
        {
            // No vendor cancel exists for the depth-exchange directory, so a cancelled or
            // timed-out request's id would stay live at the head of the correlation FIFO and
            // swallow the next successful callback — the terminal guard discards the result
            // and the newer request never completes. Removing the liveness entry makes the
            // dequeue skip the slot; a cancellation that arrives before the id ever entered
            // the FIFO, or after its callback was delivered, is a no-op instead of a
            // permanently retained tombstone.
            _liveDepthExchangeSubmissions.TryRemove(requestId, out _);
        }

        if (capability == "scanner")
        {
            // A cancelled scanner must not be re-issued by the reconnect replay, connected
            // or not — the disconnected early return below still ends its retention.
            _scannerSubscriptions.TryRemove(requestId, out _);
        }

        if (!IsConnected)
        {
            _dataServiceRequestIds.TryRemove(requestId, out _);
            return;
        }

        switch (capability)
        {
            case "scanner":
#if IBAPI_VENDOR
                _clientSocket.cancelScannerSubscription(requestId);
#endif
                break;
            case "tick-by-tick": _clientSocket.cancelTickByTickData(requestId); break;
            case "pnl":
#if IBAPI_VENDOR
                _clientSocket.cancelPnL(requestId);
#endif
                break;
            case "real-time-bars":
#if IBAPI_VENDOR
                _clientSocket.cancelRealTimeBars(requestId);
#endif
                break;
            case "dividend-earnings":
                // RequestDividendEarnings opens a live reqMktData subscription (generic ticks
                // 456,258); without this cancel TWS keeps streaming into a released id,
                // consuming a market-data line indefinitely.
                _clientSocket.cancelMktData(requestId);
                break;
            case "historical-ticks":
                break; // IB historical ticks are bounded and complete from their terminal callback.
        }

        // Ownership is released only after the vendor accepted the cancellation. A cancel that
        // throws leaves the id routable, so the request-scoped error that follows can still
        // reach RequestRejected and drive the read model terminal instead of stranding it live.
        _dataServiceRequestIds.TryRemove(requestId, out _);
    }

    // -----------------------
    // EWrapper depth callbacks
    // -----------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void updateMktDepth(int tickerId, int position, int operation, int side, double price, decimal size)
    {
        RecordMessageReceived();
        _router.UpdateMktDepth(tickerId, position, operation, side, price, (double)size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void updateMktDepthL2(int tickerId, int position, string marketMaker, int operation, int side, double price, decimal size, bool isSmartDepth)
    {
        RecordMessageReceived();
        _router.UpdateMktDepthL2(tickerId, position, marketMaker, operation, side, price, (double)size, isSmartDepth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void tickByTickAllLast(int reqId, int tickType, long time, double price, decimal size, TickAttribLast tickAttribLast, string exchange, string specialConditions)
    {
        RecordMessageReceived();
        _router.OnTickByTickAllLast(reqId, tickType, time, price, size, exchange, specialConditions);
        TickByTickReceived?.Invoke(this, (reqId, new ProviderTickByTickObservation(
            DateTimeOffset.FromUnixTimeSeconds(time), tickType == 1 ? "last" : "all-last",
            (decimal)price, size, Exchange: exchange, SpecialConditions: specialConditions)));
    }

    // -----------------------
    // EWrapper error handling
    // -----------------------

    /// <summary>
    /// Event raised when an IB API error occurs.
    /// </summary>
    public event EventHandler<IBApiError>? ErrorOccurred;

    /// <summary>
    /// Event raised when a pacing violation is detected.
    /// </summary>
    public event EventHandler<int>? PacingViolation;

    public void error(Exception e)
    {
        if (IsPacingViolation(-1, e.Message))
        {
            HistoricalAdmission.NotifyViolation();
            PacingViolation?.Invoke(this, -1);
        }
        ErrorOccurred?.Invoke(this, new IBApiError(-1, -1, e.Message, null));
    }

    public void error(string str)
    {
        if (IsPacingViolation(-1, str))
        {
            HistoricalAdmission.NotifyViolation();
            PacingViolation?.Invoke(this, -1);
        }
        ErrorOccurred?.Invoke(this, new IBApiError(-1, -1, str, null));
    }

    public void error(int id, long errorTime, int errorCode, string errorMsg, string advancedOrderRejectJson)
    {
        // The vendor client also reports a refused connect here. That is not a message from TWS, and
        // counting it would make a dead feed look fresh on every reconnect attempt.
        if (IsTransportConnected)
            RecordMessageReceived();

        var pacing = IsPacingViolation(errorCode, errorMsg);
        if (pacing && (id < 0 || errorCode == IBApiLimits.ErrorMaxMessageRateExceeded || _historicalDataRequests.ContainsKey(id)))
            HistoricalAdmission.NotifyViolation();

        // Handle historical data errors - complete the request with error
        if (_historicalDataRequests.TryRemove(id, out var tcs))
        {
            _historicalDataBuffers.TryRemove(id, out _);

            // For pacing violations, throw specific exception
            if (pacing)
            {
                tcs.TrySetException(new IBPacingViolationException(errorCode, errorMsg));
            }
            else if (errorCode == IBApiLimits.ErrorMarketDataNotSubscribed ||
                     errorCode == IBApiLimits.ErrorDelayedDataNotSubscribed)
            {
                tcs.TrySetException(new IBMarketDataNotSubscribedException(errorCode, errorMsg));
            }
            else if (errorCode == IBApiLimits.ErrorNoSecurityDefinition)
            {
                tcs.TrySetException(new IBSecurityNotFoundException(errorCode, errorMsg));
            }
            else
            {
                tcs.TrySetException(new IBApiException(errorCode, errorMsg));
            }
        }

        if (pacing)
            PacingViolation?.Invoke(this, id);
        ErrorOccurred?.Invoke(this, new IBApiError(id, errorCode, errorMsg, advancedOrderRejectJson));
        // Forward a rejection only for ids the data-service transport issued: error() also carries
        // order and other non-data-service ids, and a colliding id must not reject an unrelated
        // data request. IB additionally routes request-scoped notices that do NOT terminate the
        // request through error() — the 2100-2199 system-message band and 10167 (displaying
        // delayed market data). Those must not become rejections: the read model freezes on its
        // first terminal status, so rejecting a delayed-data notice would silence the delayed
        // stream that follows instead of letting it route.
        //
        // Market rules are the exception on correlation: reqMarketRule sends the vendor only its
        // marketRuleId, so a failure comes back under that id, not the data-service request id —
        // translate it through the in-flight map, which this failure consumes just as the payload
        // would. While such a request is in flight, an unrelated error on the same small vendor id
        // would mis-route here; the alternative leaves every market-rule failure stuck in
        // Requested, which is the worse trade.
        if (id > 0 && !IsNonTerminalNotice(errorCode))
        {
            if (_marketRuleRequests.TryRemove(id, out var marketRuleRequestId))
            {
                _dataServiceRequestIds.TryRemove(marketRuleRequestId, out _);
                RequestRejected?.Invoke(this, (marketRuleRequestId, errorCode.ToString(CultureInfo.InvariantCulture), errorMsg));
            }
            else if (_dataServiceRequestIds.TryRemove(id, out _))
            {
                // A forwarded rejection makes the downstream read model terminal, so the id's
                // rejection-routing ownership ends with it — leaving it tracked would grow the
                // map by one entry per rejected request and let a recycled id reject a request
                // that already finished. A rejected scanner's retention ends with it too, or
                // the reconnect replay would re-issue a subscription the vendor refused.
                _scannerSubscriptions.TryRemove(id, out _);
                // A rejected depth-exchange submission leaves its slot in the shared correlation
                // FIFO, and no vendor cancel exists for the directory, so the slot would claim the
                // next successful callback for a request that is already terminal: the payload is
                // discarded downstream and the live request behind it never completes. The
                // cancellation and submission-failure paths already end liveness for exactly this
                // reason; a rejection is the third way a submission dies.
                _liveDepthExchangeSubmissions.TryRemove(id, out _);
                RequestRejected?.Invoke(this, (id, errorCode.ToString(CultureInfo.InvariantCulture), errorMsg));
            }
        }
    }

    /// <summary>
    /// True for request-scoped IB notices that leave the request live: the 2100-2199
    /// system-message band, 10090 (part of the requested data is unsubscribed but
    /// subscription-independent ticks keep streaming on the same id), and 10167, which
    /// announces the delayed-market-data fallback whose ticks follow on the same id. Terminal
    /// outcomes are frozen downstream, so treating one of these as a rejection would
    /// permanently end a request the vendor is still serving.
    /// </summary>
    private static bool IsNonTerminalNotice(int errorCode)
        => errorCode is (>= 2100 and <= 2199) or 10090 or 10167;

    public void connectionClosed()
    {
        NotifyConnectionLost(new IOException("Interactive Brokers connection closed."));
    }

    private static bool IsPacingViolation(int errorCode, string message)
        => errorCode == IBApiLimits.ErrorMaxMessageRateExceeded
            || message.Contains("pacing", StringComparison.OrdinalIgnoreCase)
            || message.Contains("max rate", StringComparison.OrdinalIgnoreCase)
            || message.Contains("maximum rate", StringComparison.OrdinalIgnoreCase);

    // -----------------------
    // EWrapper Level 1 tick callbacks
    // -----------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void tickPrice(int tickerId, int field, double price, TickAttrib attribs)
    {
        RecordMessageReceived();
        _router.OnTickPrice(tickerId, field, price, attribs.CanAutoExecute, attribs.PastLimit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void tickSize(int tickerId, int field, decimal size)
    {
        RecordMessageReceived();
        _router.OnTickSize(tickerId, field, (long)size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void tickString(int tickerId, int field, string value)
    {
        RecordMessageReceived();
        _router.OnTickString(tickerId, field, value);
        if (field is 47 or 59 && TryParseDividendEarnings(value, out var payload))
            DividendEarningsReceived?.Invoke(this, (tickerId, payload));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void tickGeneric(int tickerId, int field, double value)
    {
        RecordMessageReceived();
        _router.OnTickGeneric(tickerId, field, value);
    }

    public void tickEFP(int tickerId, int tickType, double basisPoints, string formattedBasisPoints, double impliedFuture, int holdDays, string futureLastTradeDate, double dividendImpact, double dividendsToLastTradeDate) { }

    public void tickSnapshotEnd(int tickerId)
    {
        RecordMessageReceived();
        _router.OnTickSnapshotEnd(tickerId);
    }
    public void nextValidId(int orderId)
    {
        RecordMessageReceived();
        NextValidIdReceived?.Invoke(this, orderId);
    }
    public void managedAccounts(string accountsList)
    {
        RecordMessageReceived();
        ManagedAccountsReceived?.Invoke(this, (accountsList ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
    public void currentTime(long time)
    {
        RecordMessageReceived();

        // Measure round-trip latency from the time request
        var requestTs = Interlocked.Read(ref _currentTimeRequestTimestamp);
        if (requestTs > 0)
        {
            var latencyUs = HighResolutionTimestamp.GetElapsedMicroseconds(requestTs);
            _lastRoundTripLatencyUs = latencyUs;
            LatencyMeasured?.Invoke(this, latencyUs);
        }
    }
    public void accountSummary(int reqId, string account, string tag, string value, string currency)
    {
        RecordMessageReceived();
        AccountSummaryReceived?.Invoke(this, new IBAccountSummaryUpdate(
            reqId,
            account,
            tag,
            value,
            currency,
            DateTimeOffset.UtcNow));
    }
    public void accountSummaryEnd(int reqId)
    {
        RecordMessageReceived();
        AccountSummaryCompleted?.Invoke(this, reqId);
    }
    public void accountUpdateMulti(int reqId, string account, string modelCode, string key, string value, string currency) { }
    public void accountUpdateMultiEnd(int reqId) { }
    public void tickOptionComputation(int tickerId, int field, int tickAttrib, double impliedVolatility, double delta, double optPrice, double pvDividend, double gamma, double vega, double theta, double undPrice)
    {
        RecordMessageReceived();
        try
        {
            _router.OnTickOptionComputation(tickerId, field, impliedVolatility, delta, optPrice, pvDividend, gamma, vega, theta, undPrice);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Dropping malformed option computation tick for tickerId {TickerId}.", tickerId);
        }
    }

    public event EventHandler<IBMarketDataTypeUpdate>? MarketDataTypeReceived;

    public void marketDataType(int reqId, int marketDataType)
    {
        RecordMessageReceived();
        // Ordinary quote tickers are allocated independently of data-service request ids, so a
        // Level 1 stream's id can eventually collide with a tracked request. The availability
        // report is forwarded only for ids this manager submitted on the data service's behalf
        // — transport-owned domain evidence the id alone cannot provide — so a colliding
        // foreign stream cannot overwrite an unrelated request's lineage and durable
        // provenance.
        if (_dataServiceRequestIds.ContainsKey(reqId))
            MarketDataTypeReceived?.Invoke(this, new IBMarketDataTypeUpdate(reqId, marketDataType));
    }
    public void contractDetails(int reqId, ContractDetails contractDetails)
    {
        RecordMessageReceived();
        var contract = contractDetails.Contract;
        var expiration = ParseIbDate(contract.LastTradeDateOrContractMonth);
        var details = new ProviderContractDetails(
            contract.ConId.ToString(CultureInfo.InvariantCulture), contract.Symbol ?? string.Empty, contract.LocalSymbol,
            contract.SecType, contract.Exchange, contract.PrimaryExch, contract.Currency, contract.TradingClass,
            contract.Multiplier, expiration, contract.Strike > 0 ? (decimal)contract.Strike : null, contract.Right,
            contractDetails.MarketRuleIds, contractDetails.MinTick > 0 ? (decimal)contractDetails.MinTick : null,
            contractDetails.LongName, contractDetails.Industry, contractDetails.Category, contractDetails.Subcategory,
            contractDetails.TimeZoneId, contractDetails.TradingHours, contractDetails.LiquidHours);
        ContractDetailsReceived?.Invoke(this, (reqId, details));

        if (expiration is not null && contract.Strike > 0 && !string.IsNullOrWhiteSpace(contract.Right))
            OptionContractReceived?.Invoke(this, (reqId, new ProviderOptionContract(contract.Symbol ?? string.Empty, string.Empty,
                expiration.Value, (decimal)contract.Strike, contract.Right, contract.Exchange ?? string.Empty,
                contract.TradingClass, contract.Multiplier, contract.ConId.ToString(CultureInfo.InvariantCulture),
                ProviderDataProvenance.Unattributed(DateTimeOffset.UtcNow))));
    }

    public void contractDetailsEnd(int reqId)
    {
        RecordMessageReceived();
        _dataServiceRequestIds.TryRemove(reqId, out _);
        RequestCompleted?.Invoke(this, reqId);
    }

    public void securityDefinitionOptionParameter(int reqId, string exchange, int underlyingConId, string tradingClass,
        string multiplier, HashSet<string> expirations, HashSet<double> strikes)
    {
        RecordMessageReceived();
        var dates = expirations.Select(ParseIbDate).Where(static value => value is not null).Select(static value => value!.Value).Order().ToArray();
        var normalizedStrikes = strikes.Where(static value => value >= 0).Select(static value => (decimal)value).Order().ToArray();
        OptionChainDefinitionReceived?.Invoke(this, (reqId, new ProviderOptionChainDefinition(exchange,
            underlyingConId.ToString(CultureInfo.InvariantCulture), tradingClass, multiplier, dates, normalizedStrikes)));
    }

    public void securityDefinitionOptionParameterEnd(int reqId)
    {
        RecordMessageReceived();
        _dataServiceRequestIds.TryRemove(reqId, out _);
        RequestCompleted?.Invoke(this, reqId);
    }

    public void scannerData(int reqId, int rank, ContractDetails contractDetails, string distance, string benchmark, string projection, string legs)
    {
        RecordMessageReceived();
        var contract = contractDetails.Contract;
        ScannerResultReceived?.Invoke(this, (reqId, new ProviderScannerResult(rank, contract.Symbol ?? string.Empty,
            contract.Exchange, contract.ConId > 0 ? contract.ConId.ToString(CultureInfo.InvariantCulture) : null,
            distance, benchmark, projection, legs, ProviderDataProvenance.Unattributed(DateTimeOffset.UtcNow))));
    }

    public void scannerDataEnd(int reqId)
    {
        // Delimits one result batch of a live scanner subscription: the vendor keeps publishing
        // refreshed rows until cancelScannerSubscription. Completing here would mark the read
        // model terminal and drop every refreshed batch, and releasing the ownership id would
        // stop routing subscription-scoped errors — cancellation is the scanner's only terminal
        // transition. The delimiter itself is forwarded so the next refresh cycle's rows replace
        // the accumulated batch instead of extending it forever.
        RecordMessageReceived();
        ScannerBatchCompleted?.Invoke(this, reqId);
    }

    public void symbolSamples(int reqId, ContractDescription[] contractDescriptions) { }

    public void reqMktDepthExchanges(DepthMktDataDescription[] depthMktDataDescriptions)
    {
        RecordMessageReceived();
        if (!TryDequeueLiveDepthExchangeRequest(out var requestId)) return;
        _dataServiceRequestIds.TryRemove(requestId, out _);
        // IB reports AggGroup = -1 for an exchange that does not participate in SMART depth
        // aggregation, so only a positive group id marks an aggregator — testing against zero
        // would publish every ordinary exchange as an aggregator in the capability directory.
        var values = depthMktDataDescriptions.Select(value => new ProviderDepthExchangeDescription(
            value.Exchange, value.SecType, value.ListingExch, value.ServiceDataType, value.AggGroup > 0)).ToArray();
        DepthExchangesReceived?.Invoke(this, (requestId, values));
    }

    public void tickReqParams(int tickerId, double minTick, string bboExchange, int snapshotPermissions) { }
    public void newsProviders(NewsProvider[] newsProviders) { }

    public void newsArticle(int requestId, int articleType, string articleText)
    {
        RecordMessageReceived();
        _dataServiceRequestIds.TryRemove(requestId, out _);
        NewsArticleReceived?.Invoke(this, (requestId, new ProviderNewsArticlePayload(articleType, articleText)));
    }

    public void historicalNews(int requestId, string time, string providerCode, string articleId, string headline)
    {
        RecordMessageReceived();
        var timestamp = DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : DateTimeOffset.UtcNow;
        HistoricalNewsReceived?.Invoke(this, (requestId, new ProviderNewsHeadline(timestamp, providerCode, articleId, headline)));
    }

    public void historicalNewsEnd(int requestId, bool hasMore)
    {
        RecordMessageReceived();
        _dataServiceRequestIds.TryRemove(requestId, out _);
        RequestCompleted?.Invoke(this, requestId);
    }

    public void fundamentalData(int reqId, string data)
    {
        RecordMessageReceived();
        _dataServiceRequestIds.TryRemove(reqId, out _);
        FundamentalReportReceived?.Invoke(this, (reqId, new ProviderFundamentalReport(data)));
    }

    public void tickByTickBidAsk(int reqId, long time, double bidPrice, double askPrice, decimal bidSize, decimal askSize, TickAttribBidAsk tickAttribBidAsk)
    {
        RecordMessageReceived();
        TickByTickReceived?.Invoke(this, (reqId, new ProviderTickByTickObservation(DateTimeOffset.FromUnixTimeSeconds(time), "bid-ask",
            Bid: (decimal)bidPrice, Ask: (decimal)askPrice, BidSize: bidSize, AskSize: askSize)));
    }

    public void tickByTickMidPoint(int reqId, long time, double midPoint)
    {
        RecordMessageReceived();
        TickByTickReceived?.Invoke(this, (reqId, new ProviderTickByTickObservation(DateTimeOffset.FromUnixTimeSeconds(time), "midpoint", Price: (decimal)midPoint)));
    }

    public void marketRule(int marketRuleId, PriceIncrement[] priceIncrements)
    {
        RecordMessageReceived();
        if (_marketRuleRequests.TryRemove(marketRuleId, out var requestId))
        {
            _dataServiceRequestIds.TryRemove(requestId, out _);
            MarketRuleReceived?.Invoke(this, (requestId, priceIncrements.Select(value =>
                new ProviderMarketRuleIncrement(
                    (decimal)value.LowEdge,
                    (decimal)value.Increment,
                    ProviderDataProvenance.Unattributed(DateTimeOffset.UtcNow))).ToArray()));
        }
    }

    public void pnl(int reqId, string account, string modelCode, double dailyPnL, double unrealizedPnL, double realizedPnL)
    {
        RecordMessageReceived();
        PnlReceived?.Invoke(this, (reqId, new ProviderAccountPnl(account, string.IsNullOrWhiteSpace(modelCode) ? null : modelCode,
            (decimal)dailyPnL, (decimal)unrealizedPnL, (decimal)realizedPnL, null, null,
            ProviderDataProvenance.Unattributed(DateTimeOffset.UtcNow))));
    }

    public void headTimestamp(int reqId, string headTimestamp) { }

    private static DateOnly? ParseIbDate(string? value)
        => DateOnly.TryParseExact(value, ["yyyyMMdd", "yyyyMM"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static bool TryParseDividendEarnings(string value, out ProviderDividendEarnings payload)
    {
        // IB's dividend generic tick is trailing-12-month, forward-12-month, next date, next amount.
        // Fundamental-ratio payloads may append EPS and P/E as semicolon-delimited key/value pairs.
        var fields = value.Split(',', StringSplitOptions.TrimEntries);
        decimal? DecimalAt(int index) => index < fields.Length && decimal.TryParse(fields[index], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        var nextDate = fields.Length > 2 ? ParseIbDate(fields[2].Replace("-", string.Empty, StringComparison.Ordinal)) : null;
        var eps = TryGetFundamentalRatio(value, "EPS");
        var pe = TryGetFundamentalRatio(value, "PE");
        payload = new ProviderDividendEarnings(DecimalAt(0), DecimalAt(1), nextDate, DecimalAt(3), eps, pe);
        return payload.TrailingTwelveMonthDividend is not null || payload.ForwardTwelveMonthDividend is not null
            || payload.NextDividendDate is not null || payload.NextDividendAmount is not null || eps is not null || pe is not null;
    }

    private static decimal? TryGetFundamentalRatio(string value, string name)
    {
        foreach (var part in value.Split(';', StringSplitOptions.TrimEntries))
        {
            var pair = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length == 2 && pair[0].Equals(name, StringComparison.OrdinalIgnoreCase)
                && decimal.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return null;
    }

    // -----------------------
    // EWrapper Historical Data callbacks
    // -----------------------
    public void historicalData(int reqId, Bar bar)
    {
        RecordMessageReceived();
        if (_historicalDataBuffers.TryGetValue(reqId, out var buffer))
        {
            buffer.Add(bar);
        }
    }

    // The IB API has a typo in the method name (histoicalData vs historicalData).
    // Some versions use one or the other.
    public void histoicalData(int reqId, Bar bar)
    {
        historicalData(reqId, bar);
    }

    public void historicalDataEnd(int reqId, string start, string end)
    {
        RecordMessageReceived();
        if (_historicalDataRequests.TryRemove(reqId, out var tcs))
        {
            if (_historicalDataBuffers.TryRemove(reqId, out var buffer))
            {
                tcs.TrySetResult(buffer);
            }
            else
            {
                tcs.TrySetResult(new List<Bar>());
            }
        }
    }

    public void historicalDataUpdate(int reqId, Bar bar)
    {
        RecordMessageReceived();
        // For keepUpToDate=True subscriptions - route to callback if needed
    }

    public void orderStatus(int orderId, string status, decimal filled, decimal remaining, double avgFillPrice, long permId, int parentId, double lastFillPrice, int clientId, string whyHeld, double mktCapPrice)
    {
        RecordMessageReceived();
        OrderStatusReceived?.Invoke(this, new IBOrderStatusUpdate(
            orderId,
            status,
            filled,
            remaining,
            avgFillPrice,
            lastFillPrice,
            permId,
            clientId,
            whyHeld,
            null,
            DateTimeOffset.UtcNow));
    }

    public void openOrder(int orderId, Contract contract, Order order, IBApi.OrderState orderState)
    {
        RecordMessageReceived();

        var metadata = BuildContractMetadata(contract);
        OpenOrderReceived?.Invoke(this, new IBOpenOrderUpdate(
            orderId,
            contract.Symbol ?? contract.LocalSymbol ?? order.OrderRef ?? orderId.ToString(CultureInfo.InvariantCulture),
            contract.SecType,
            order.Action ?? "BUY",
            order.OrderType ?? "MKT",
            order.TotalQuantity,
            0m,
            order.LmtPrice > 0 ? order.LmtPrice : null,
            order.AuxPrice > 0 ? order.AuxPrice : null,
            orderState.Status ?? "Submitted",
            string.IsNullOrWhiteSpace(order.OrderRef) ? null : order.OrderRef,
            string.IsNullOrWhiteSpace(order.Account) ? null : order.Account,
            orderState.CommissionAndFees > 0 ? orderState.CommissionAndFees : null,
            string.IsNullOrWhiteSpace(orderState.RejectReason) ? null : orderState.RejectReason,
            metadata,
            DateTimeOffset.UtcNow));
    }

    public void openOrderEnd()
    {
        RecordMessageReceived();
        OpenOrdersCompleted?.Invoke(this, EventArgs.Empty);
    }

    public void execDetails(int reqId, Contract contract, IBApi.Execution execution)
    {
        RecordMessageReceived();

        // IB's execution-time formats are not ones DateTimeOffset.TryParse accepts, so a generic
        // parse always fell back to receipt time. Receipt time remains the fallback only for a
        // zone-less local time, which cannot be placed on the timeline.
        var executedAt = IBCanonicalPayloadMapper.TryParseExecutionTime(execution.Time, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;

        ExecutionDetailsReceived?.Invoke(this, new IBExecutionUpdate(
            execution.OrderId,
            contract.Symbol ?? contract.LocalSymbol ?? execution.OrderRef ?? execution.OrderId.ToString(CultureInfo.InvariantCulture),
            execution.Side ?? "BOT",
            execution.Shares,
            execution.Price,
            execution.CumQty,
            execution.AvgPrice,
            execution.ExecId ?? string.Empty,
            execution.AcctNumber,
            execution.Exchange,
            execution.PermId,
            BuildContractMetadata(contract),
            executedAt));
    }

    public void execDetailsEnd(int reqId) { }

    public void position(string account, Contract contract, decimal pos, double avgCost)
    {
        RecordMessageReceived();
        PositionReceived?.Invoke(this, new IBPositionUpdate(
            account,
            contract.Symbol ?? contract.LocalSymbol ?? string.Empty,
            contract.SecType,
            pos,
            avgCost,
            contract.Currency,
            contract.Exchange,
            BuildContractMetadata(contract),
            DateTimeOffset.UtcNow));
    }

    public void positionEnd()
    {
        RecordMessageReceived();
        PositionsCompleted?.Invoke(this, EventArgs.Empty);
    }

    private static Contract BuildBrokerageContract(OrderRequest request)
    {
        var metadata = request.Metadata;
        var securityType = GetMetadata(metadata, "sec_type")
            ?? GetMetadata(metadata, "security_type")
            ?? "STK";

        var contract = new Contract
        {
            Symbol = request.Symbol,
            SecType = securityType,
            Exchange = GetMetadata(metadata, "exchange") ?? GetDefaultExchange(securityType),
            Currency = GetMetadata(metadata, "currency") ?? "USD",
        };

        if (int.TryParse(GetMetadata(metadata, "con_id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var conId))
            contract.ConId = conId;

        contract.PrimaryExch = GetMetadata(metadata, "primary_exchange");
        contract.TradingClass = GetMetadata(metadata, "trading_class");
        contract.LocalSymbol = GetMetadata(metadata, "local_symbol");
        contract.LastTradeDateOrContractMonth = GetMetadata(metadata, "last_trade_date_or_contract_month");

        if (decimal.TryParse(GetMetadata(metadata, "strike"), NumberStyles.Float, CultureInfo.InvariantCulture, out var strike))
            contract.Strike = (double)strike;

        var right = GetMetadata(metadata, "right");
        if (!string.IsNullOrWhiteSpace(right))
            contract.Right = right.Equals("call", StringComparison.OrdinalIgnoreCase) ? "C"
                : right.Equals("put", StringComparison.OrdinalIgnoreCase) ? "P"
                : right;

        var multiplier = GetMetadata(metadata, "multiplier");
        if (!string.IsNullOrWhiteSpace(multiplier))
            contract.Multiplier = multiplier;

        return contract;
    }

    private static Order BuildBrokerageOrder(int orderId, OrderRequest request)
    {
        var order = new Order
        {
            OrderId = orderId,
            Action = request.Side == Meridian.Execution.Sdk.OrderSide.Buy ? "BUY" : "SELL",
            TotalQuantity = request.Quantity,
            OrderType = request.Type switch
            {
                OrderType.Market => "MKT",
                OrderType.Limit => "LMT",
                OrderType.StopMarket => "STP",
                OrderType.StopLimit => "STP LMT",
                OrderType.MarketOnOpen or OrderType.MarketOnClose or OrderType.LimitOnOpen or OrderType.LimitOnClose
                    => throw new NotSupportedException(
                        $"Interactive Brokers order mapping does not preserve the {request.Type} session timing qualifier."),
                _ => throw new NotSupportedException($"Interactive Brokers order mapping does not support {request.Type}.")
            },
            Tif = request.TimeInForce switch
            {
                TimeInForce.Day => "DAY",
                TimeInForce.GoodTilCancelled => "GTC",
                TimeInForce.ImmediateOrCancel => "IOC",
                TimeInForce.FillOrKill => "FOK",
                _ => "DAY"
            },
            Transmit = true,
            OrderRef = request.ClientOrderId ?? request.StrategyId ?? string.Empty,
            OutsideRth = request.SessionIntent is { } sessionIntent
                ? sessionIntent == OrderSessionIntent.ExtendedHours
                : ParseBooleanMetadata(request.Metadata, "outside_rth")
        };

        if (request.LimitPrice is decimal limitPrice)
            order.LmtPrice = (double)limitPrice;

        if (request.StopPrice is decimal stopPrice)
            order.AuxPrice = (double)stopPrice;

        var account = GetMetadata(request.Metadata, "account");
        if (!string.IsNullOrWhiteSpace(account))
            order.Account = account;

        return order;
    }

    private static IReadOnlyDictionary<string, string> BuildContractMetadata(Contract contract)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (contract.ConId > 0)
            metadata["con_id"] = contract.ConId.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(contract.Currency))
            metadata["currency"] = contract.Currency;
        if (!string.IsNullOrWhiteSpace(contract.Exchange))
            metadata["exchange"] = contract.Exchange;
        if (!string.IsNullOrWhiteSpace(contract.LocalSymbol))
            metadata["local_symbol"] = contract.LocalSymbol;
        if (!string.IsNullOrWhiteSpace(contract.PrimaryExch))
            metadata["primary_exchange"] = contract.PrimaryExch;
        if (!string.IsNullOrWhiteSpace(contract.TradingClass))
            metadata["trading_class"] = contract.TradingClass;
        if (!string.IsNullOrWhiteSpace(contract.LastTradeDateOrContractMonth))
            metadata["last_trade_date_or_contract_month"] = contract.LastTradeDateOrContractMonth;
        if (!string.IsNullOrWhiteSpace(contract.SecType))
            metadata["sec_type"] = contract.SecType;
        if (contract.Strike > 0)
            metadata["strike"] = contract.Strike.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(contract.Right))
            metadata["right"] = contract.Right;
        if (!string.IsNullOrWhiteSpace(contract.Multiplier))
            metadata["multiplier"] = contract.Multiplier;

        return metadata;
    }

    private static string? GetMetadata(IReadOnlyDictionary<string, string>? metadata, string key)
        => metadata is not null && metadata.TryGetValue(key, out var value) ? value : null;

    private static bool ParseBooleanMetadata(IReadOnlyDictionary<string, string>? metadata, string key)
        => bool.TryParse(GetMetadata(metadata, key), out var value) && value;

    private static string GetDefaultExchange(string securityType)
        => securityType.ToUpperInvariant() switch
        {
            "CASH" => "IDEALPRO",
            "FUT" => "GLOBEX",
            "GOVT" => "SMART",
            "BOND" => "SMART",
            _ => "SMART"
        };

    private sealed record DepthSubscription(
        string Symbol,
        Contract Contract,
        int DepthLevels,
        bool SmartDepth);

    private sealed record TradeSubscription(string Symbol, Contract Contract);

    private sealed record QuoteSubscription(
        string Symbol,
        Contract Contract,
        string GenericTickList,
        bool Snapshot,
        bool RegulatorySnapshot);

    // The full EWrapper interface is extensive. Add methods as you need them for trades/ticks/orders.
}
#endif
