using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Resilience;
using Meridian.Infrastructure.Shared;
using AlpacaOptions = Meridian.Core.Config.AlpacaOptions;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>
/// Alpaca equities market-data stream adapter (WebSocket) that implements the IMarketDataClient abstraction.
/// Extends <see cref="WebSocketProviderBase"/>, which centralises connection lifecycle,
/// resilience (retry + circuit breaker), heartbeat monitoring, and automatic reconnection.
/// ~80 LOC of WebSocket boilerplate removed compared to the previous direct implementation.
///
/// Current support:
/// - Trades: YES (streams "t" messages and forwards to TradeDataCollector)
/// - Depth (L2): NO (Alpaca stock stream provides quotes/BBO, not full L2 updates; method returns -1)
///
/// Notes:
/// - Alpaca typically limits to 1 active stream connection per user per endpoint.
/// - Authentication and subscription changes wait for provider acknowledgments before
///   confirming subscription state and publishing connection readiness.
/// </summary>
[DataSource("alpaca", "Alpaca Markets", Infrastructure.DataSources.DataSourceType.Realtime, DataSourceCategory.Broker,
    Priority = 10, Description = "WebSocket streaming from Alpaca Markets")]
[ImplementsAdr("ADR-001", "Alpaca streaming data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("ALPACA_KEY_ID",
    EnvironmentVariables = new[] { "ALPACA_KEY_ID", "APCA_API_KEY_ID", "ALPACA__KEYID" },
    DisplayName = "API Key ID",
    Description = "Alpaca API key ID from https://app.alpaca.markets/brokerage/papers")]
[RequiresCredential("ALPACA_SECRET_KEY",
    EnvironmentVariables = new[] { "ALPACA_SECRET_KEY", "APCA_API_SECRET_KEY", "ALPACA__SECRETKEY" },
    DisplayName = "API Secret Key",
    Description = "Alpaca API secret key from https://app.alpaca.markets/brokerage/papers")]
public partial class AlpacaMarketDataClient : WebSocketProviderBase, IAlpacaAssetStream, ISubscriptionReadiness
{
    private readonly TradeDataCollector _tradeCollector;
    private Func<bool>? _canPublish;

    void ISubscriptionReadiness.BindPublicationGate(Func<bool> canPublish) =>
        _canPublish = canPublish ?? throw new ArgumentNullException(nameof(canPublish));

    private readonly QuoteCollector _quoteCollector;
    protected readonly AlpacaOptions Options;
    private readonly ProviderValidationProfile _validationProfile;
    private readonly object _subscriptionSync = new();
    private readonly SemaphoreSlim _subscriptionGate = new(1, 1);
    private Dictionary<string, HashSet<string>> _sentSubscriptions = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _subscriptionsInitialized;
    private long _subscriptionVersion;
    private long _connectionGeneration;
    private readonly object _controlSync = new();
    private PendingSubscription? _pendingSubscription;
    private HashSet<string> _acknowledgedTradeLifecycle = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Deadline for Alpaca to acknowledge a subscription control command.
    /// </summary>
    internal TimeSpan ControlAcknowledgmentTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Deadline for Alpaca to acknowledge WebSocket authentication. It is separate from
    /// <see cref="ControlAcknowledgmentTimeout"/> so a short subscription deadline does not also
    /// bound the authentication round trip.
    /// </summary>
    internal TimeSpan AuthenticationAcknowledgmentTimeout { get; init; } = TimeSpan.FromSeconds(10);

    private sealed class PendingSubscription(Dictionary<string, HashSet<string>> expected,
        HashSet<string> requiredChannels, CancellationTokenSource cancellation)
    {
        internal Dictionary<string, HashSet<string>> Expected { get; } = expected;
        internal HashSet<string> RequiredChannels { get; } = requiredChannels;
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Invalidated { get; set; }
        internal HashSet<string> TradeLifecycleSymbols { get; } =
            new(expected.GetValueOrDefault("trades") ?? [], StringComparer.OrdinalIgnoreCase);
    }

    // Content-based trade deduplication: sliding window keyed on (symbol, price, size, timestamp).
    // Alpaca's WebSocket is known to re-deliver identical trade messages during reconnections and
    // under high load. Using a bounded HashSet avoids double-counting duplicates without the
    // overhead of the sequence-based PersistentDedupLedger (which won't catch trades that arrive
    // with the same content but different assigned sequence numbers).
    private readonly HashSet<(string symbol, long tradeId, string? venue, string? tape, decimal price, decimal size, DateTimeOffset ts)> _recentTrades = new();
    private readonly Queue<(string symbol, long tradeId, string? venue, string? tape, decimal price, decimal size, DateTimeOffset ts)> _recentTradeOrder = new();
    private const int MaxDedupWindowSize = 2048;

    public AlpacaMarketDataClient(TradeDataCollector tradeCollector, QuoteCollector quoteCollector, AlpacaOptions opt, ProviderValidationProfile? validationProfile = null,
        int maxReconnectAttempts = ProviderConnectionSupervisor.UnlimitedReconnectAttempts)
        : this(tradeCollector, quoteCollector, opt,
            WebSocketConnectionConfig.Default with { MaxReconnectAttempts = maxReconnectAttempts }, validationProfile)
    { }

    protected AlpacaMarketDataClient(TradeDataCollector tradeCollector, QuoteCollector quoteCollector,
        AlpacaOptions opt, WebSocketConnectionConfig connectionConfig, ProviderValidationProfile? validationProfile = null)
        : base(
            providerName: "Alpaca",
            config: connectionConfig with { UseProtocolKeepAlive = true, RequireTextMessages = connectionConfig.BinaryCodec is null },
            subscriptionStartId: ProviderSubscriptionRanges.AlpacaStart)
    {
        _tradeCollector = tradeCollector ?? throw new ArgumentNullException(nameof(tradeCollector));
        _quoteCollector = quoteCollector ?? throw new ArgumentNullException(nameof(quoteCollector));
        Options = opt ?? throw new ArgumentNullException(nameof(opt));
        _validationProfile = validationProfile ?? ProviderValidationProfile.Default;
        _validationProfile.Validate();
        Log.Information("Applying provider validation profile {Provider} {@ValidationProfile}", "alpaca", _validationProfile);
        if (string.IsNullOrWhiteSpace(Options.KeyId) || string.IsNullOrWhiteSpace(Options.SecretKey))
            throw new ArgumentException("Alpaca KeyId/SecretKey required.");
        ConnectionDiagnosticsChanged += OnConnectionDiagnosticsChanged;
    }

    /// <inheritdoc/>
    public override bool IsEnabled => true;

    /// <summary>The asset class served by this independent WebSocket adapter.</summary>
    public virtual MarketDataAssetClass AssetClass => MarketDataAssetClass.Equities;

    /// <summary>Instrument types this stream is permitted to publish.</summary>
    public virtual IReadOnlyList<Meridian.Contracts.Domain.Enums.InstrumentType> SupportedInstrumentTypes => [Meridian.Contracts.Domain.Enums.InstrumentType.Equity];

    /// <summary>Whether this feed accepts subscription requests. Only the server can confirm access.</summary>
    public virtual bool IsSubscriptionAvailable => AlpacaOptions.IsEquityMarketFeed(Options.EquitiesFeed);

    /// <inheritdoc/>
    public override string ProviderId => "alpaca";

    /// <inheritdoc/>
    public override string ProviderDisplayName => "Alpaca Markets Streaming";

    /// <inheritdoc/>
    public override string ProviderDescription => "Real-time trades and quotes via Alpaca WebSocket API";

    /// <inheritdoc/>
    public override int ProviderPriority => 10;

    /// <inheritdoc/>
    public override ProviderCapabilities ProviderCapabilities { get; } = ProviderCapabilities.Streaming(
        trades: true,
        quotes: true,
        depth: false) with
    {
        SupportedMarkets = new[] { "US" },
        MaxRequestsPerWindow = 200,
        RateLimitWindow = TimeSpan.FromMinutes(1),
        MinRequestDelay = TimeSpan.FromMilliseconds(300)
    };

    /// <summary>
    /// Returns diagnostics for every distinct Alpaca asset-class stream. Equities is backed by
    /// this live adapter; options, crypto, and news remain separately visible rather than being
    /// incorrectly reported as covered by the equities socket.
    /// </summary>
    public override WebSocketConnectionDiagnostics GetConnectionDiagnosticsSnapshot()
    {
        var snapshot = base.GetConnectionDiagnosticsSnapshot();
        var active = 0;
        if (snapshot.IsConnected)
        {
            var requests = Subscriptions.GetAllSubscriptions();
            lock (_controlSync)
                if (_subscriptionsInitialized && !_controlRefused)
                    active = requests.Count(IsAcknowledged);
        }
        return snapshot with
        {
            Streams = AlpacaStreamProfiles.Create(Options, snapshot, AssetClass),
            ActiveSubscriptions = active
        };
    }

    // Caller holds _controlSync. A local ID alone cannot prove coverage.
    private bool IsAcknowledged(Subscription request) =>
        _sentSubscriptions.TryGetValue(request.Kind, out var symbols) && symbols.Contains(request.Symbol) &&
        (ProviderId != "alpaca" || request.Kind != "trades" || _acknowledgedTradeLifecycle.Contains(request.Symbol));

    /// <inheritdoc/>
    public ProviderCredentialField[] ProviderCredentialFields => new[]
    {
        new ProviderCredentialField("KeyId", "ALPACA__KEYID", "API Key ID", true),
        new ProviderCredentialField("SecretKey", "ALPACA__SECRETKEY", "API Secret Key", true)
    };

    /// <inheritdoc/>
    public string[] ProviderNotes => new[]
    {
        "Alpaca requires API credentials (free account available).",
        "Rate limit: 200 requests/minute.",
        "IEX feed is free; SIP feed requires subscription."
    };

    /// <inheritdoc/>
    protected override Uri BuildWebSocketUri()
    {
        var uri = EquityEndpoint;
        Log.Information("Connecting to Alpaca {AssetClass} WebSocket at {Uri} (Sandbox: {UseSandbox})", AssetClass, uri, Options.UseSandbox);
        return uri;
    }

    /// <inheritdoc/>
    protected override void ConfigureWebSocket(ClientWebSocket webSocket)
    {
        lock (_controlSync)
        {
            _subscriptionsInitialized = false;
            _connectionGeneration++;
            _controlRefused = false;
        }
        base.ConfigureWebSocket(webSocket);
    }

    /// <inheritdoc/>
    protected override async Task AuthenticateAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AuthenticationAcknowledgmentTimeout);
        try
        {
            await SendAsync(BuildAuthenticationMessage(Options), timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var message = await ReadOneMessageAsync(timeout.Token).ConfigureAwait(false);
                if (message is null)
                    throw new WebSocketException("Alpaca closed the WebSocket before acknowledging authentication.");

                using var document = JsonDocument.Parse(message, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (FindControlError(document.RootElement) is { } refusal)
                    throw refusal;
                JsonElement[] elements = document.RootElement.ValueKind == JsonValueKind.Array
                    ? document.RootElement.EnumerateArray().ToArray()
                    : [document.RootElement];
                var authenticated = false;
                foreach (var element in elements)
                {
                    if (element.ValueKind != JsonValueKind.Object ||
                        !element.TryGetProperty("T", out var type))
                        continue;

                    if (type.GetString() == "success" &&
                        element.TryGetProperty("msg", out var status) &&
                        status.GetString() == "authenticated")
                        authenticated = true;
                }

                if (authenticated)
                {
                    await HandleMessageAsync(message).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (JsonException)
        {
            throw new JsonException("Invalid Alpaca authentication response.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException("Alpaca did not acknowledge WebSocket authentication before the control timeout.");
        }
    }

    /// <inheritdoc/>
    protected override Task HandleMessageAsync(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return Task.CompletedTask;

        RecordActivity();

        // Alpaca sends arrays of objects: [{"T":"success",...}, {"T":"t",...}]
        try
        {
            using var doc = JsonDocument.Parse(message);
            var admitted = _canPublish?.Invoke() != false;
            if (StreamControlFields.Ambiguous(doc.RootElement, "T"u8))
            {
                RejectAmbiguousControl();
                admitted = false;
            }
            else
                admitted &= HandleControlMessages(doc.RootElement);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in doc.RootElement.EnumerateArray())
                    AdmitElement(element, admitted);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                AdmitElement(doc.RootElement, admitted);
            }
        }
        catch (JsonException ex)
        {
            lock (_controlSync)
                _pendingSubscription?.Completion.TrySetException(ex);
            RecordParseFailure();
            // A malformed frame can end inside a credential. Never log its raw contents.
            Log.Warning(ex, "Failed to parse Alpaca WebSocket message ({Length} characters)", message.Length);
        }
        catch (Exception ex)
        {
            RecordParseFailure();
            Log.Error(ex, "Unexpected error processing Alpaca WebSocket message");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    protected override async Task ResubscribeAsync(CancellationToken ct)
    {
        await _subscriptionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A new transport has no upstream subscriptions, even when the previous one did.
            _subscriptionsInitialized = false;
            lock (_controlSync)
            {
                _sentSubscriptions.Clear();
                _acknowledgedTradeLifecycle.Clear();
            }
            var initialReplay = true;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Dictionary<string, HashSet<string>> desired;
                string payload;
                long version;
                lock (_subscriptionSync)
                {
                    desired = GetDesiredSubscriptions();
                    version = _subscriptionVersion;
                    payload = BuildSubscriptionPayload();
                }
                if (initialReplay)
                {
                    if (desired.Count > 0)
                        await SendSubscriptionControlAsync(payload, desired, readDirectly: true, ct).ConfigureAwait(false);
                    initialReplay = false;
                }
                else
                {
                    await ApplySubscriptionChangesAsync(desired, readDirectly: true, ct).ConfigureAwait(false);
                }

                lock (_subscriptionSync)
                {
                    ct.ThrowIfCancellationRequested();
                    if (version != _subscriptionVersion)
                        continue;
                    _subscriptionsInitialized = true;
                    return;
                }
            }
        }
        finally
        {
            _subscriptionGate.Release();
        }
    }

    /// <inheritdoc/>
    public override int SubscribeTrades(SymbolConfig cfg) => Subscribe(cfg, "trades");

    /// <inheritdoc/>
    public override void UnsubscribeTrades(int subscriptionId) => Unsubscribe(subscriptionId);

    /// <inheritdoc/>
    public override int SubscribeMarketDepth(SymbolConfig cfg)
        => Options.SubscribeQuotes ? Subscribe(cfg, "quotes") : -1;

    /// <inheritdoc/>
    public override void UnsubscribeMarketDepth(int subscriptionId) => Unsubscribe(subscriptionId);

    protected virtual string BuildSubscriptionPayload() => BuildSubscriptionChange("subscribe", GetDesiredSubscriptions());

    protected int Subscribe(SymbolConfig cfg, string kind)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (!IsSubscriptionAvailable || !SupportsSubscription(cfg, kind))
            return -1;
        int id;
        lock (_subscriptionSync)
        {
            id = Subscriptions.Subscribe(cfg.Symbol, kind);
            if (id != -1)
                _subscriptionVersion++;
        }
        if (id != -1)
            ReconcileSubscriptionsAsync(CancellationToken.None).ObserveException(Log, $"Alpaca subscribe {kind} for {cfg.Symbol}");
        return id;
    }

    protected void Unsubscribe(int subscriptionId)
    {
        Subscription? removed;
        lock (_subscriptionSync)
        {
            removed = Subscriptions.Unsubscribe(subscriptionId);
            if (removed is not null)
                _subscriptionVersion++;
        }
        if (removed is not null)
            ReconcileSubscriptionsAsync(CancellationToken.None).ObserveException(Log, "Alpaca unsubscribe");
    }

    internal Dictionary<string, HashSet<string>> GetDesiredSubscriptions()
    {
        lock (_subscriptionSync)
        {
            var desired = Subscriptions.GetAllSubscriptions()
                .Where(subscription => subscription.Kind != "quotes" || Options.SubscribeQuotes)
                .GroupBy(subscription => subscription.Kind, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key,
                    group => group.Select(subscription => subscription.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);
            if (Options.SubscribeBars && ProviderId == "alpaca" && desired.TryGetValue("trades", out var symbols))
            {
                desired["bars"] = symbols;
                desired["updatedBars"] = symbols;
                desired["dailyBars"] = symbols;
            }
            return desired;
        }
    }

    public async Task<SubscriptionReadiness> WaitForSubscriptionsAsync(IReadOnlyCollection<int> required, CancellationToken ct)
    {
        // Live updates and initial replay share the same gate and acknowledgment validator.
        var generation = Volatile.Read(ref _connectionGeneration);
        await _subscriptionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_subscriptionsInitialized || _controlRefused || !GetConnectionDiagnosticsSnapshot().IsConnected)
                throw new InvalidOperationException("Alpaca transport is not ready.");
            await ApplySubscriptionChangesAsync(GetDesiredSubscriptions(), readDirectly: false, ct).ConfigureAwait(false);
            var requests = Subscriptions.GetAllSubscriptions();
            lock (_controlSync)
            {
                var active = generation == _connectionGeneration && _subscriptionsInitialized && !_controlRefused &&
                    base.GetConnectionDiagnosticsSnapshot().IsConnected;
                var confirmed = active ? requests.Where(IsAcknowledged).Select(s => s.Id).ToHashSet() : [];
                return new(active, active, AlpacaStreamProfiles.FeedFor(Options, AssetClass), requests.Select(s => s.Id).ToHashSet(), confirmed,
                    active && required.Count > 0 && required.All(confirmed.Contains));
            }
        }
        finally
        {
            _subscriptionGate.Release();
        }
    }

    private async Task ReconcileSubscriptionsAsync(CancellationToken ct)
    {
        await _subscriptionGate.WaitAsync(ct).ConfigureAwait(false);
        var generation = Volatile.Read(ref _connectionGeneration);
        try
        {
            if (!GetConnectionDiagnosticsSnapshot().IsConnected || !_subscriptionsInitialized)
                return;

            await ApplySubscriptionChangesAsync(GetDesiredSubscriptions(), readDirectly: false, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Task report;
            lock (_controlSync)
            {
                if (generation != _connectionGeneration || !_subscriptionsInitialized ||
                    !GetConnectionDiagnosticsSnapshot().IsConnected)
                    throw new OperationCanceledException("The failed Alpaca control operation belongs to an ended transport.", error);
                _subscriptionsInitialized = false;
                report = ReportConnectionFailureAsync(error);
            }
            await report.ConfigureAwait(false);
            throw;
        }
        finally
        {
            _subscriptionGate.Release();
        }
    }

    private async Task ApplySubscriptionChangesAsync(Dictionary<string, HashSet<string>> desired, bool readDirectly, CancellationToken ct)
    {
        var removed = Difference(_sentSubscriptions, desired);
        if (removed.Count > 0)
        {
            await SendSubscriptionControlAsync(BuildSubscriptionChange("unsubscribe", removed),
                Difference(_sentSubscriptions, removed), readDirectly, ct).ConfigureAwait(false);
        }

        var added = Difference(desired, _sentSubscriptions);
        if (added.Count > 0)
        {
            await SendSubscriptionControlAsync(BuildSubscriptionChange("subscribe", added), desired,
                readDirectly, ct).ConfigureAwait(false);
        }
    }

    private async Task SendSubscriptionControlAsync(string payload, Dictionary<string, HashSet<string>> expected,
        bool readDirectly, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new PendingSubscription(expected,
            expected.Keys.Concat(_sentSubscriptions.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase), timeout);
        timeout.CancelAfter(ControlAcknowledgmentTimeout);
        lock (_controlSync)
        {
            if (!readDirectly && (!_subscriptionsInitialized || !GetConnectionDiagnosticsSnapshot().IsConnected))
                throw new OperationCanceledException("The Alpaca subscription transport ended before sending its control command.");
            _pendingSubscription = pending;
        }

        try
        {
            // Install the waiter before sending: a fast server can reply before SendAsync completes.
            await SendAsync(payload, timeout.Token).ConfigureAwait(false);
            if (readDirectly)
            {
                // Initial/reconnect replay precedes the receive loop. Live updates must never
                // read here, since the shared receive loop is the sole reader after readiness.
                while (!pending.Completion.Task.IsCompleted)
                {
                    var message = await ReadOneMessageAsync(timeout.Token).ConfigureAwait(false);
                    if (message is null)
                        throw new WebSocketException("Alpaca closed before acknowledging its subscription state.");
                    await HandleMessageAsync(message).ConfigureAwait(false);
                }
            }

            await pending.Completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (_controlSync)
            {
                if (pending.Invalidated)
                    throw new OperationCanceledException("The Alpaca subscription transport ended.");
                _sentSubscriptions = expected;
                _acknowledgedTradeLifecycle = pending.TradeLifecycleSymbols;
            }
        }
        catch (Exception error)
        {
            lock (_controlSync)
            {
                // A provider error may have faulted the waiter just before another task
                // ended this transport. It must not invalidate a replacement connection.
                if (pending.Invalidated)
                    throw new OperationCanceledException("The Alpaca subscription transport ended.", error);
                if (error is OperationCanceledException && !ct.IsCancellationRequested && timeout.IsCancellationRequested)
                    throw new TimeoutException("Alpaca did not acknowledge its subscription state before the control timeout.", error);
            }
            throw;
        }
        finally
        {
            lock (_controlSync)
                if (ReferenceEquals(_pendingSubscription, pending))
                    _pendingSubscription = null;
        }
    }

    private void OnConnectionDiagnosticsChanged(WebSocketConnectionDiagnostics snapshot)
    {
        if (snapshot.IsConnected)
        {
            // A mutation can queue after the final replay snapshot but before readiness.
            ReconcileSubscriptionsAsync(CancellationToken.None).ObserveException(Log, "Alpaca ready-state subscription reconciliation");
            return;
        }
        _subscriptionsInitialized = false;
        lock (_controlSync)
        {
            if (_pendingSubscription is not { } pending)
                return;
            pending.Invalidated = true;
            pending.Cancellation.Cancel();
            pending.Completion.TrySetCanceled(new CancellationToken(canceled: true));
        }
    }

    private bool HandleControlMessages(JsonElement root)
    {
        lock (_controlSync)
        {
            // An error in the same provider batch takes precedence over an acknowledgment,
            // regardless of element order. News adapters share this control dispatch too.
            var error = FindControlError(root);
            if (error is not null)
            {
                RefuseControl(error);
                return false;
            }

            var pending = _pendingSubscription;
            if (pending is null && !_subscriptionsInitialized)
                return !_controlRefused;

            var acknowledged = false;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in root.EnumerateArray())
                    if (!ValidateSubscriptionAcknowledgment(element, pending, ref acknowledged))
                        return false;
            }
            else if (!ValidateSubscriptionAcknowledgment(root, pending, ref acknowledged))
                return false;

            if (acknowledged)
                pending?.Completion.TrySetResult();
            return !_controlRefused;
        }
    }

    private Exception? FindControlError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            JsonElement? rejection = null;
            foreach (var element in root.EnumerateArray())
                if (IsMessageType(element, "error") &&
                    (rejection == null || ControlPriority(element) > ControlPriority(rejection.Value)))
                    rejection = element;
            return rejection.HasValue ? CreateControlError(rejection.Value) : null;
        }
        return IsMessageType(root, "error") ? CreateControlError(root) : null;
    }

    private bool ValidateSubscriptionAcknowledgment(JsonElement element, PendingSubscription? pending,
        ref bool acknowledged)
    {
        if (!IsMessageType(element, "subscription"))
            return true;
        var expected = pending?.Expected ?? _sentSubscriptions;
        var required = pending?.RequiredChannels ?? expected.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!SubscriptionMatches(element, expected, required))
        {
            var error = new InvalidOperationException("Alpaca acknowledged a different subscription state than requested.");
            RefuseControl(error);
            return false;
        }
        // Ordinary transports can accept legacy acknowledgments with omitted or
        // partial derived channels. Only an explicit intersection on this transport
        // proves that a handoff covers the entire lifecycle for a trade symbol.
        var coverage = pending?.TradeLifecycleSymbols ??
            new HashSet<string>(expected.GetValueOrDefault("trades") ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var channel in new[] { "corrections", "cancelErrors" })
        {
            if (element.TryGetProperty(channel, out var list))
                coverage.IntersectWith(list.EnumerateArray().Select(item => item.GetString()!));
            else
                coverage.Clear();
        }
        if (pending is null)
            _acknowledgedTradeLifecycle = coverage;
        acknowledged = true;
        return true;
    }

    private static bool IsMessageType(JsonElement element, string expected)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty("T", out var type) &&
            type.ValueKind == JsonValueKind.String && type.ValueEquals(expected);

    private static bool SubscriptionMatches(JsonElement element, Dictionary<string, HashSet<string>> expected,
        HashSet<string> requiredChannels)
    {
        var actual = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name == "T")
                continue;
            if (!present.Add(property.Name))
                return false;
            if (property.Value.ValueKind != JsonValueKind.Array)
                return false;
            var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var symbol in property.Value.EnumerateArray())
            {
                if (symbol.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(symbol.GetString()))
                    return false;
                symbols.Add(symbol.GetString()!);
            }
            // Alpaca automatically derives these channels from trade subscriptions.
            // Their presence cannot grant coverage beyond the requested trade symbols;
            // only an explicitly requested trade wildcard permits wildcard/expanded sets.
            if (property.NameEquals("corrections") || property.NameEquals("cancelErrors"))
            {
                if (symbols.Count > 0 && (!expected.TryGetValue("trades", out var trades) ||
                    (!trades.Contains("*") && !symbols.IsSubsetOf(trades))))
                    return false;
                continue;
            }
            if (symbols.Count > 0 && !actual.TryAdd(property.Name, symbols))
                return false;
        }
        return requiredChannels.IsSubsetOf(present) && actual.Count == expected.Count && expected.All(pair =>
            actual.TryGetValue(pair.Key, out var symbols) && pair.Value.SetEquals(symbols));
    }

    private Exception CreateControlError(JsonElement element)
    {
        var code = ControlCode(element);
        LastControlRejection = ClassifyRejection(code);
        // Use only the numeric code in diagnostics; provider messages can echo request contents.
        var message = $"Alpaca rejected a WebSocket control operation (code {code}).";
        return code switch
        {
            401 or 402 or 409 => new AuthenticationException(message),
            404 => new TimeoutException(message),
            406 => new HttpRequestException(message, null, HttpStatusCode.TooManyRequests),
            >= 500 => new HttpRequestException(message, null, HttpStatusCode.InternalServerError),
            400 or 403 or 405 or 410 or 412 or 413 => new ConfigurationException(message),
            _ => new WebSocketException(message)
        };
    }

    private static Dictionary<string, HashSet<string>> Difference(
        Dictionary<string, HashSet<string>> source, Dictionary<string, HashSet<string>> other)
        => source.Select(pair => new KeyValuePair<string, HashSet<string>>(pair.Key,
                pair.Value.Where(symbol => !other.TryGetValue(pair.Key, out var symbols) || !symbols.Contains(symbol))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)))
            .Where(pair => pair.Value.Count > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static string BuildSubscriptionChange(string action, Dictionary<string, HashSet<string>> changes)
        => BuildJsonMessage(writer =>
        {
            writer.WriteString("action", action);
            foreach (var (kind, symbols) in changes)
            {
                writer.WritePropertyName(kind);
                writer.WriteStartArray();
                foreach (var symbol in symbols)
                    writer.WriteStringValue(symbol);
                writer.WriteEndArray();
            }
        });

    protected static bool IsConfiguredFeed(string? feed) => !string.IsNullOrWhiteSpace(feed) && !string.Equals(feed, "none", StringComparison.OrdinalIgnoreCase) && !string.Equals(feed, "disabled", StringComparison.OrdinalIgnoreCase);

    internal static string BuildAuthenticationMessage(AlpacaOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return BuildJsonMessage(writer =>
        {
            writer.WriteString("action", "auth");
            writer.WriteString("key", options.KeyId);
            writer.WriteString("secret", options.SecretKey);
        });
    }

    internal static string BuildSubscriptionMessage(
        bool subscribeQuotes,
        IReadOnlyList<string> trades,
        IReadOnlyList<string> quotes)
    {
        ArgumentNullException.ThrowIfNull(trades);
        ArgumentNullException.ThrowIfNull(quotes);

        return BuildJsonMessage(writer =>
        {
            writer.WriteString("action", "subscribe");

            if (trades.Count > 0)
            {
                writer.WritePropertyName("trades");
                writer.WriteStartArray();
                foreach (var trade in trades)
                    writer.WriteStringValue(trade);
                writer.WriteEndArray();
            }

            if (subscribeQuotes && quotes.Count > 0)
            {
                writer.WritePropertyName("quotes");
                writer.WriteStartArray();
                foreach (var quote in quotes)
                    writer.WriteStringValue(quote);
                writer.WriteEndArray();
            }
        });
    }

    internal static string BuildNewsSubscriptionMessage(IReadOnlyList<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        return BuildJsonMessage(writer =>
        {
            writer.WriteString("action", "subscribe");
            if (symbols.Count > 0)
            { writer.WritePropertyName("news"); writer.WriteStartArray(); foreach (var symbol in symbols) writer.WriteStringValue(symbol); writer.WriteEndArray(); }
        });
    }

    private static string BuildJsonMessage(Action<Utf8JsonWriter> writePayload)
    {
        ArgumentNullException.ThrowIfNull(writePayload);

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writePayload(writer);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }



    protected virtual void HandleMessage(JsonElement el)
    {
        // Trades: "T":"t" (per Alpaca docs)
        if (!el.TryGetProperty("T", out var tProp))
            return;
        var t = tProp.GetString();
        if (ProviderId == "alpaca" && t is "c" or "x")
        {
            HandleAmendment(el, t);
            return;
        }
        if (ProviderId == "alpaca" && t is "b" or "u" or "d")
        {
            if (Options.SubscribeBars)
                HandleBar(el, t);
            return;
        }

        if (t == "t")
        {
            var sym = el.TryGetProperty("S", out var sProp) ? sProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(sym))
                return;

            var price = el.TryGetProperty("p", out var pProp) ? pProp.GetDecimal() : 0m;
            var exactSize = CryptoQuantity(el, "s");
            var size = exactSize.HasValue ? (long)exactSize.Value : el.GetProperty("s").GetInt64();
            var venue = el.TryGetProperty("x", out var xProp) ? xProp.GetString() : null;
            var tradeId = el.TryGetProperty("i", out var iProp) ? iProp.GetInt64() : 0;

            // Reject events with unparseable timestamps rather than recording the wrong time.
            // Substituting UtcNow silently corrupts time-series integrity.
            if (!TryReadSourceTime(el, out var dto))
            {
                RecordParseFailure();
                Log.Warning("Alpaca trade message for {Symbol} has an invalid source time", sym);
                return;
            }

            var update = new MarketTradeUpdate(
                Timestamp: dto,
                Symbol: sym!,
                Price: price,
                Size: size,
                Aggressor: TakerSide(el),
                SequenceNumber: AssetClass == MarketDataAssetClass.Equities && tradeId > 0 ? tradeId : 0L,
                StreamId: AssetStreamId,
                Venue: venue ?? (AssetClass == MarketDataAssetClass.Equities ? "ALPACA" : null),
                Source: MarketDataSources.Alpaca,
                // Preserve i for existing consumers. The lifecycle collector uses it as
                // an exchange-scoped identity, never as a dense ordering guarantee.
                SequenceIsContiguous: false,
                RawConditions: TradeConditions(el)
            )
            {
                Origin = TradeProvenance(el, dto, tradeId),
                ArrivalId = AssetClass == MarketDataAssetClass.Options && tradeId <= 0 ? Guid.NewGuid().ToString("N") : null,
                ExactSize = exactSize
            };

            var issues = ProviderDataQualityValidator.ValidateTrade(ProviderId, update, profile: _validationProfile);
            if (HasBlockingIssues(issues))
            {
                LogDataQualityRejection("trade", sym!, issues);
                return;
            }

            // OPRA can publish multiple identical prints without identifiers. Keep each arrival,
            // with a stable local identity for replay. A fresh delivery cannot prove duplication.
            if (update.ArrivalId is not null)
            {
                _tradeCollector.TryOnTrade(update);
                return;
            }

            // Content-based deduplication: Alpaca's WebSocket is known to re-deliver identical
            // trade messages during reconnections. Deduplicate on (symbol, trade id, venue, price,
            // size, exchange timestamp) using a bounded sliding window so we don't double-count
            // phantom trades. A re-delivered message repeats every field, while the trade id and
            // venue keep distinct prints at the same price, size, and timestamp from collapsing.
            var dedupKey = (sym!, tradeId, venue, update.Origin?.Tape, price, exactSize ?? size, dto);
            lock (_recentTrades)
            {
                if (_recentTrades.Contains(dedupKey))
                {
                    Log.Debug("Alpaca duplicate trade suppressed: {Symbol} @ {Price} x {Size} at {Timestamp}",
                        sym, price, size, dto);
                    return;
                }
                if (!_tradeCollector.TryOnTrade(update))
                    return;
                _recentTrades.Add(dedupKey);
                _recentTradeOrder.Enqueue(dedupKey);
                // Evict oldest entries when the window is full to bound memory usage.
                while (_recentTradeOrder.Count > MaxDedupWindowSize)
                    _recentTrades.Remove(_recentTradeOrder.Dequeue());
            }
        }

        // Handle Alpaca quotes ("T":"q") - BBO updates
        // Alpaca quote fields: S=symbol, bp=bidPrice, bs=bidSize, ap=askPrice, as=askSize, t=timestamp
        if (t == "q")
        {
            var sym = el.TryGetProperty("S", out var sProp) ? sProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(sym))
                return;

            var bidPrice = el.TryGetProperty("bp", out var bpProp) ? bpProp.GetDecimal() : 0m;
            var exactBid = CryptoQuantity(el, "bs");
            var bidSize = exactBid.HasValue ? (long)exactBid.Value : el.GetProperty("bs").GetInt64();
            var askPrice = el.TryGetProperty("ap", out var apProp) ? apProp.GetDecimal() : 0m;
            var exactAsk = CryptoQuantity(el, "as");
            var askSize = exactAsk.HasValue ? (long)exactAsk.Value : el.GetProperty("as").GetInt64();
            // Reject events with unparseable timestamps rather than recording the wrong time.
            if (!TryReadSourceTime(el, out var dto))
            {
                RecordParseFailure();
                Log.Warning("Alpaca quote message for {Symbol} has an invalid source time", sym);
                return;
            }

            var quoteUpdate = new MarketQuoteUpdate(
                Timestamp: dto,
                Symbol: sym!,
                BidPrice: bidPrice,
                BidSize: bidSize,
                AskPrice: askPrice,
                AskSize: askSize,
                SequenceNumber: null,
                StreamId: AssetStreamId,
                Venue: AssetClass == MarketDataAssetClass.Equities ? "ALPACA" : null,
                Source: MarketDataSources.Alpaca
            )
            {
                Origin = QuoteProvenance(el, exactBid, exactAsk)
            };

            var issues = ProviderDataQualityValidator.ValidateQuote(ProviderId, quoteUpdate, profile: _validationProfile);
            if (HasBlockingIssues(issues))
            {
                LogDataQualityRejection("quote", sym!, issues);
                return;
            }

            _quoteCollector.OnQuote(quoteUpdate);
        }
    }

    private static bool HasBlockingIssues(IReadOnlyList<ProviderDataQualityIssue> issues)
        => issues.Any(issue => issue.Severity == ProviderDataQualitySeverity.Error);

    private void LogDataQualityRejection(
        string messageType,
        string symbol,
        IReadOnlyList<ProviderDataQualityIssue> issues)
    {
        Log.Warning(
            "Rejected Alpaca {MessageType} for {Symbol} due to provider data quality issues: {Issues}",
            messageType,
            symbol,
            string.Join("; ", issues.Select(issue => $"{issue.FieldPath}: {issue.Message}")));
    }

}
