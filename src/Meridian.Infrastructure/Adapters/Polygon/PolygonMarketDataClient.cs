using System.Globalization;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using Meridian.Core.Exceptions;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Core.Monitoring;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Resilience;
using Meridian.Infrastructure.Shared;
using PolygonOptions = Meridian.Core.Config.PolygonOptions;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Polygon.io market data adapter implementing the IMarketDataClient abstraction.
/// Supports full WebSocket streaming for trades, quotes, and aggregates.
///
/// Extends <see cref="WebSocketProviderBase"/>, which centralises connection lifecycle,
/// resilience (retry + circuit breaker), heartbeat monitoring, and automatic reconnection.
/// ~280 LOC of WebSocket boilerplate removed compared to the previous direct implementation.
///
/// Stock and option channels use T, Q, A and AM. Crypto uses XT, XQ, XAS
/// and XA. Forex publishes quotes and quote-derived bars on C, CAS and CA.
///
/// Example stock feed:
/// Polygon WebSocket Protocol:
/// - Endpoint: wss://socket.polygon.io/{feed} (stocks, options, forex, crypto)
/// - Auth: Send {"action":"auth","params":"{apiKey}"} after connect
/// - Subscribe: {"action":"subscribe","params":"T.AAPL,Q.AAPL"}
/// - Message types: T=trade, Q=quote, A=aggregate, AM=minute aggregate
/// </summary>
[DataSource("polygon", "Polygon.io", Infrastructure.DataSources.DataSourceType.Realtime, DataSourceCategory.Aggregator,
    Priority = 15, Description = "WebSocket streaming from Polygon.io for trades, quotes, and aggregates")]
[ImplementsAdr("ADR-001", "Polygon.io streaming data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[RequiresCredential("POLYGON_API_KEY",
    EnvironmentVariables = new[] { "POLYGON_API_KEY", "POLYGON__APIKEY" },
    DisplayName = "API Key",
    Description = "Polygon.io streaming API key")]
public sealed partial class PolygonMarketDataClient : WebSocketProviderBase, ISubscriptionReadiness
{
    private PolygonExchangeDirectory _directory = PolygonExchangeDirectory.Offline;
    private DateTimeOffset _refreshAfter;
    private string FeedIdentity => $"{Feed}:{(UseDelayed ? "delayed" : "live")}";

    private readonly IMarketEventPublisher _publisher;
    private readonly TradeDataCollector _tradeCollector;
    private readonly StreamTradeWindow _recentTrades = new();
    private Func<bool>? _canPublish;

    void ISubscriptionReadiness.BindPublicationGate(Func<bool> canPublish) =>
        _canPublish = canPublish ?? throw new ArgumentNullException(nameof(canPublish));

    private readonly QuoteCollector _quoteCollector;
    private readonly PolygonOptions _options;
    private readonly PolygonStreamChannels _channels;
    private bool SupportedRoute => PolygonEndpoints.Supports(Feed, UseDelayed);
    private bool TradesEnabled => _options.SubscribeTrades && _channels.Trade != null;
    private bool AnySubscription => TradesEnabled || _options.SubscribeQuotes || _options.SubscribeAggregates;
    private bool BarsOnQuotes => Feed == PolygonFeeds.Forex && _options.SubscribeAggregates;
    private readonly ProviderValidationProfile _validationProfile;

    /// <summary>
    /// Creates a new Polygon market data client.
    /// </summary>
    /// <param name="publisher">Event publisher for heartbeats and status.</param>
    /// <param name="tradeCollector">Collector for trade data.</param>
    /// <param name="quoteCollector">Collector for quote data.</param>
    /// <param name="options">Polygon configuration options. A valid API key is required to connect.</param>
    /// <exception cref="ArgumentNullException">If publisher, tradeCollector, or quoteCollector is null.</exception>
    public PolygonMarketDataClient(
        IMarketEventPublisher publisher,
        TradeDataCollector tradeCollector,
        QuoteCollector quoteCollector,
        PolygonOptions? options = null,
        ProviderValidationProfile? validationProfile = null,
        int maxReconnectAttempts = ProviderConnectionSupervisor.UnlimitedReconnectAttempts)
        : base(
            providerName: "Polygon",
            config: WebSocketConnectionConfig.Default with { MaxReconnectAttempts = maxReconnectAttempts, UseProtocolKeepAlive = true, RequireTextMessages = true },
            subscriptionStartId: ProviderSubscriptionRanges.PolygonStart)
    {
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _tradeCollector = tradeCollector ?? throw new ArgumentNullException(nameof(tradeCollector));
        _quoteCollector = quoteCollector ?? throw new ArgumentNullException(nameof(quoteCollector));
        _options = options ?? new PolygonOptions();
        Feed = _options.Feed?.Trim().ToLowerInvariant() ?? string.Empty;
        _channels = new(Feed);
        ConnectionDiagnosticsChanged += state =>
        {
            if (!state.IsConnected && !Connected)
                _acknowledgments.Reject();
        };
        _validationProfile = validationProfile ?? ProviderValidationProfile.Default;
        _validationProfile.Validate();
        Log.Information("Applying provider validation profile {Provider} {@ValidationProfile}", "polygon", _validationProfile);

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            ValidateApiKeyFormat(_options.ApiKey);
        }

        Log.Information(
            "Polygon client initialized (CredentialsConfigured: {CredentialsConfigured}, Feed: {Feed}, Trades: {Trades}, Quotes: {Quotes}, Aggregates: {Aggregates})",
            HasValidCredentials,
            _options.Feed,
            _options.SubscribeTrades,
            _options.SubscribeQuotes,
            _options.SubscribeAggregates);
    }

    /// <summary>
    /// Minimum length for a valid Polygon API key.
    /// Polygon API keys are typically 32 characters, but we accept 20+ for flexibility.
    /// </summary>
    private const int MinApiKeyLength = PolygonApiKeyLimits.MinLength;

    /// <summary>
    /// Gets whether the client has a valid API key configured.
    /// </summary>
    public bool HasValidCredentials =>
        !string.IsNullOrWhiteSpace(_options.ApiKey) && _options.ApiKey.Length >= MinApiKeyLength;

    /// <inheritdoc/>
    public override bool IsEnabled => HasValidCredentials && SupportedRoute && AnySubscription;

    /// <summary>
    /// Gets the initialized connection state. Channel access requires a separate acknowledgment.
    /// </summary>
    public bool IsConnected => base.GetConnectionDiagnosticsSnapshot().IsConnected;

    /// <summary>
    /// Gets the configured feed type (stocks, options, forex, crypto).
    /// </summary>
    public string Feed { get; }

    /// <summary>
    /// Gets whether using delayed (15-minute) data.
    /// </summary>
    public bool UseDelayed => _options.UseDelayed;


    /// <inheritdoc/>
    public override string ProviderId => "polygon";

    /// <inheritdoc/>
    public override string ProviderDisplayName => "Polygon.io Streaming";

    /// <inheritdoc/>
    public override string ProviderDescription => "Real-time trades, quotes, and aggregates via Polygon.io WebSocket API";

    /// <inheritdoc/>
    public override int ProviderPriority => 15;

    /// <inheritdoc/>
    public override ProviderCapabilities ProviderCapabilities => SupportedRoute && AnySubscription
        ? StreamCapabilityProfiles.Describe(new ProviderCapabilities
        {
            MaxRequestsPerWindow = PolygonRateLimits.MaxRequestsPerWindowFree,
            RateLimitWindow = PolygonRateLimits.Window,
            MinRequestDelay = TimeSpan.FromMilliseconds(12000)
        }, _channels.Asset, FeedIdentity, UseDelayed,
            consolidated: Feed is PolygonFeeds.Stocks or PolygonFeeds.Options,
            trades: TradesEnabled, quotes: _options.SubscribeQuotes, bars: _options.SubscribeAggregates, coverage: Coverage)
        : ProviderCapabilities.None;

    private string Coverage => Feed switch
    {
        PolygonFeeds.Forex => "Quotes and quote-derived bars only. No trade sizes or execution volume.",
        PolygonFeeds.Crypto => "Venue quotes and trades in base-asset units.",
        PolygonFeeds.Options => "US options. Sizes are contract counts.",
        _ => "US equities. Top of book only."
    };

    /// <inheritdoc/>
    public ProviderCredentialField[] ProviderCredentialFields => new[]
    {
        new ProviderCredentialField("ApiKey", "POLYGON__APIKEY", "Polygon API Key", true)
    };

    /// <inheritdoc/>
    public string[] ProviderNotes => new[]
    {
        "Polygon provides comprehensive market data.",
        "Free tier has limited rate limits; paid plans offer more.",
        "Supports stocks, options, forex, and crypto."
    };

    /// <inheritdoc/>
    public string[] ProviderWarnings => new[]
    {
        "Access depends on the asset, endpoint and requested channels. Forex is quote-based. Delayed routes support stocks and options."
    };



    /// <inheritdoc/>
    protected override Uri BuildWebSocketUri()
    {
        var endpoint = PolygonEndpoints.WssUri(Feed, UseDelayed);

        Log.Information("Polygon WebSocket endpoint: {Endpoint} (Delayed: {UseDelayed})", endpoint, _options.UseDelayed);
        return endpoint;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Polygon requires a two-step handshake before the receive loop starts:
    /// 1. Read the initial "connected" status message from the server.
    /// 2. Send the API key and read the "auth_success" response.
    /// Both reads use <see cref="WebSocketProviderBase.ReadOneMessageAsync"/> which reads
    /// directly from the socket before <see cref="WebSocketConnectionManager.StartReceiveLoop"/>
    /// takes ownership.
    /// </remarks>
    protected override async Task AuthenticateAsync(CancellationToken ct)
    {
        RequireHandshakeStatus(await ReadHandshakeMessageAsync(ct).ConfigureAwait(false), "connected");
        var authMessage = JsonSerializer.Serialize(new { action = "auth", @params = _options.ApiKey });
        await SendAsync(authMessage, ct).ConfigureAwait(false);
        RequireHandshakeStatus(await ReadHandshakeMessageAsync(ct).ConfigureAwait(false), "auth_success");

        // Do not spend the authentication window or REST quota on an optional
        // reference request before this socket has accepted the credential.
        await RefreshExchangeDirectoryAsync(ct).ConfigureAwait(false);
        _acknowledgments.Begin();
        Log.Information("Polygon authentication successful");
    }

    internal void RequireHandshakeStatus(string? response, string expected)
    {
        if (!string.IsNullOrWhiteSpace(response))
        {
            try
            {
                using var doc = JsonDocument.Parse(response, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var messages = doc.RootElement.EnumerateArray();
                    if (RecordNegativeStatus(doc.RootElement))
                    {
                        if (messages.Any(IsCredentialRejection))
                            throw new AuthenticationException("Polygon refused authentication or feed access.");
                        throw new ConnectionException("Polygon declined the connection.", provider: "Polygon");
                    }
                    if (messages.All(element =>
                        element.ValueKind == JsonValueKind.Object &&
                        element.TryGetProperty("ev", out var type) && type.ValueKind == JsonValueKind.String &&
                        type.ValueEquals("status") &&
                        element.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
                        status.ValueEquals(expected)))
                        return;
                }
            }
            catch (JsonException)
            {
                // Provider responses can echo credentials. Only report the missing protocol step.
            }
        }
        throw new ConnectionException($"Polygon did not confirm {expected}.", provider: "Polygon");
    }

    private async Task RefreshExchangeDirectoryAsync(CancellationToken ct)
    {
        if (Feed == PolygonFeeds.Stocks && _refreshAfter <= DateTimeOffset.UtcNow)
        {
            // Reference acquisition uses the existing bounded REST transport. A missing entitlement
            // must not stop real-time acquisition, nor attribute unknown IDs to an execution venue.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var provider = new PolygonHistoricalDataProvider(_options.ApiKey);
                _directory = await provider.LoadExchangesAsync(timeout.Token).ConfigureAwait(false);
                _refreshAfter = DateTimeOffset.UtcNow.AddDays(1);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                _refreshAfter = DateTimeOffset.UtcNow.AddMinutes(15);
                Log.Warning("Polygon exchange directory unavailable ({Reason}), retaining previous reference", error.GetType().Name);
            }
        }
    }

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    // A server that accepts the socket and then stays silent would otherwise hold the reconnect
    // on one attempt for as long as the socket stays open.
    private async Task<string?> ReadHandshakeMessageAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeTimeout);
        try
        {
            return await ReadOneMessageAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Polygon did not answer the WebSocket handshake in time.");
        }
    }

    /// <inheritdoc/>
    protected override Task HandleMessageAsync(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return Task.CompletedTask;
        RecordActivity();
        return ProcessMessage(message) is { } refusal
            ? ReportConnectionFailureAsync(refusal)
            : Task.CompletedTask;
    }

    /// <inheritdoc/>
    protected override async Task ResubscribeAsync(CancellationToken ct)
    {
        var tradeSyms = Subscriptions.GetSymbolsByKind("trades");
        var quoteSyms = Subscriptions.GetSymbolsByKind("quotes");
        var aggregateSyms = SubscribedAggregateSymbols;

        if (tradeSyms.Length > 0)
        {
            var channels = string.Join(",", tradeSyms.Select(s => _channels.Channel(_channels.Trade!, s)));
            _acknowledgments.Request(channels);
            await SendAsync(
                JsonSerializer.Serialize(new { action = "subscribe", @params = channels }), ct)
                .ConfigureAwait(false);
            Log.Information("Re-subscribed to {Count} trade channels", tradeSyms.Length);
        }

        if (quoteSyms.Length > 0)
        {
            var channels = string.Join(",", quoteSyms.Select(s => _channels.Channel(_channels.Quote, s)));
            _acknowledgments.Request(channels);
            await SendAsync(
                JsonSerializer.Serialize(new { action = "subscribe", @params = channels }), ct)
                .ConfigureAwait(false);
            Log.Information("Re-subscribed to {Count} quote channels", quoteSyms.Length);
        }

        if (aggregateSyms.Count > 0)
        {
            var channels = string.Join(",", aggregateSyms.SelectMany(_channels.Aggregates));
            _acknowledgments.Request(channels);
            await SendAsync(
                JsonSerializer.Serialize(new { action = "subscribe", @params = channels }), ct)
                .ConfigureAwait(false);
            Log.Information("Re-subscribed to {Count} aggregate channels", aggregateSyms.Count);
        }
        // No receive loop exists yet. Complete the initial subscription transaction
        // here so rejected reconnects cannot briefly advertise a healthy stream.
        await ConfirmInitialSubscriptionsAsync(ReadOneMessageAsync, ct).ConfigureAwait(false);
    }



    /// <inheritdoc/>
    /// <remarks>
    /// Fails fast when Polygon credentials are missing so production code never falls back
    /// to synthetic data generation. Test-only stub behavior lives in the test project.
    /// </remarks>
    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        EnsureCredentialsConfigured();
        _ = PolygonEndpoints.WssUri(Feed, UseDelayed);
        if (!AnySubscription)
            throw new ConfigurationException("No supported channels are enabled for this Polygon feed.", configPath: "Polygon:Feed");

        await base.ConnectAsync(ct).ConfigureAwait(false);
        _publisher.TryPublish(MarketEvent.Heartbeat(DateTimeOffset.UtcNow, source: MarketDataSources.Polygon));
    }



    /// <inheritdoc/>
    public override int SubscribeMarketDepth(SymbolConfig cfg)
    {
        if (cfg is null)
            throw new ArgumentNullException(nameof(cfg));

        // Polygon provides quotes (BBO), not full L2 depth
        if (!_options.SubscribeQuotes)
        {
            Log.Debug("Quote subscription disabled in Polygon options, skipping depth for {Symbol}", cfg.Symbol);
            return -1;
        }

        var symbol = _channels.SubscriptionSymbol(cfg);
        if (!SupportedRoute || symbol is null)
            return -1;
        var isNewSymbol = !Subscriptions.HasSubscription(symbol, "quotes");
        var id = Subscriptions.Subscribe(symbol, "quotes");
        if (id == -1)
            return -1;

        Log.Debug("Subscribed to Polygon quotes for {Symbol} (SubId: {SubId}, Connected: {Connected})",
            symbol, id, Connected);

        if (Connected && isNewSymbol)
        {
            SendSubscribeAsync(string.Join(",", _channels.Quotes(symbol,
                BarsOnQuotes && !Subscriptions.HasSubscription(symbol, "aggregates"))))
                .ObserveException(Log, $"Polygon subscribe quotes for {symbol}");
        }

        return id;
    }

    /// <inheritdoc/>
    public override void UnsubscribeMarketDepth(int subscriptionId)
    {
        var subscription = Subscriptions.Unsubscribe(subscriptionId);
        if (subscription == null)
            return;

        if (!Subscriptions.HasSubscription(subscription.Symbol, "quotes"))
        {
            Log.Debug("Unsubscribed from Polygon quotes for {Symbol}", subscription.Symbol);
            if (Connected)
            {
                SendUnsubscribeAsync(string.Join(",", _channels.Quotes(subscription.Symbol,
                    BarsOnQuotes && !WantsAggregates(subscription.Symbol))))
                    .ObserveException(Log, $"Polygon unsubscribe quotes for {subscription.Symbol}");
            }
        }
    }

    /// <inheritdoc/>
    public override int SubscribeTrades(SymbolConfig cfg)
    {
        if (cfg is null)
            throw new ArgumentNullException(nameof(cfg));

        if (!TradesEnabled)
        {
            Log.Debug("Trade subscription disabled in Polygon options, skipping trades for {Symbol}", cfg.Symbol);
            return -1;
        }

        var symbol = _channels.SubscriptionSymbol(cfg);
        if (!SupportedRoute || symbol is null)
            return -1;
        var isNewSymbol = !Subscriptions.HasSubscription(symbol, "trades");
        var id = Subscriptions.Subscribe(symbol, "trades");
        if (id == -1)
            return -1;

        Log.Debug("Subscribed to Polygon trades for {Symbol} (SubId: {SubId}, Connected: {Connected})",
            symbol, id, Connected);

        if (Connected && isNewSymbol)
        {
            var channels = string.Join(",", _channels.Trades(symbol,
                _options.SubscribeAggregates && !Subscriptions.HasSubscription(symbol, "aggregates")));
            SendSubscribeAsync(channels)
                .ObserveException(Log, $"Polygon subscribe trades for {symbol}");
        }

        return id;
    }

    /// <inheritdoc/>
    public override void UnsubscribeTrades(int subscriptionId)
    {
        var subscription = Subscriptions.Unsubscribe(subscriptionId);
        if (subscription == null)
            return;

        if (!Subscriptions.HasSubscription(subscription.Symbol, "trades"))
        {
            Log.Debug("Unsubscribed from Polygon trades for {Symbol}", subscription.Symbol);
            if (Connected)
            {
                var channels = string.Join(",", _channels.Trades(subscription.Symbol,
                    _options.SubscribeAggregates && !WantsAggregates(subscription.Symbol)));
                SendUnsubscribeAsync(channels)
                    .ObserveException(Log, $"Polygon unsubscribe trades for {subscription.Symbol}");
            }
        }
    }

    /// <summary>
    /// Subscribes to aggregate bars (second and minute) for the specified symbol.
    /// </summary>
    /// <param name="cfg">Symbol configuration.</param>
    /// <returns>Subscription ID, or -1 if not supported/not subscribed.</returns>
    public int SubscribeAggregates(SymbolConfig cfg)
    {
        if (cfg is null)
            throw new ArgumentNullException(nameof(cfg));

        if (!_options.SubscribeAggregates)
        {
            Log.Debug("Aggregate subscription disabled in Polygon options, skipping aggregates for {Symbol}", cfg.Symbol);
            return -1;
        }

        var symbol = _channels.SubscriptionSymbol(cfg);
        if (!SupportedRoute || symbol is null)
            return -1;
        var isNewSymbol = !WantsAggregates(symbol);
        var id = Subscriptions.Subscribe(symbol, "aggregates");
        if (id == -1)
            return -1;

        Log.Debug("Subscribed to Polygon aggregates for {Symbol} (SubId: {SubId}, Connected: {Connected})",
            symbol, id, Connected);

        if (Connected && isNewSymbol)
        {
            SendSubscribeAsync(string.Join(",", _channels.Aggregates(symbol)))
                .ObserveException(Log, $"Polygon subscribe aggregates for {symbol}");
        }

        return id;
    }

    /// <summary>
    /// Unsubscribes from aggregate bars for the specified subscription.
    /// </summary>
    public void UnsubscribeAggregates(int subscriptionId)
    {
        var subscription = Subscriptions.Unsubscribe(subscriptionId);
        if (subscription == null)
            return;

        if (!WantsAggregates(subscription.Symbol))
        {
            Log.Debug("Unsubscribed from Polygon aggregates for {Symbol}", subscription.Symbol);
            if (Connected)
            {
                SendUnsubscribeAsync(string.Join(",", _channels.Aggregates(subscription.Symbol)))
                    .ObserveException(Log, $"Polygon unsubscribe aggregates for {subscription.Symbol}");
            }
        }
    }

    /// <summary>Gets the current subscription count.</summary>
    public int SubscriptionCount => Subscriptions.Count;

    /// <summary>Gets the list of currently subscribed trade symbols.</summary>
    public IReadOnlyList<string> SubscribedTradeSymbols => Subscriptions.GetSymbolsByKind("trades");

    /// <summary>Gets the list of currently subscribed quote symbols.</summary>
    public IReadOnlyList<string> SubscribedQuoteSymbols => Subscriptions.GetSymbolsByKind("quotes");

    /// <summary>Gets the list of currently subscribed aggregate symbols.</summary>
    public IReadOnlyList<string> SubscribedAggregateSymbols => Subscriptions.GetSymbolsByKind("aggregates")
        .Concat(_options.SubscribeAggregates ? SubscribedTradeSymbols : [])
        .Concat(BarsOnQuotes ? SubscribedQuoteSymbols : [])
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();



    /// <summary>
    /// Ensures a usable Polygon API key is configured before attempting a live connection.
    /// </summary>
    /// <exception cref="ConfigurationException">Thrown when the API key is missing or too short.</exception>
    private void EnsureCredentialsConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new ConfigurationException(
                "Polygon API key is required for live market data. Set Polygon:ApiKey or POLYGON__APIKEY before connecting.",
                configPath: "Polygon:ApiKey",
                fieldName: "ApiKey");
        }

        if (_options.ApiKey.Length < MinApiKeyLength)
        {
            throw new ConfigurationException(
                $"Polygon API key must be at least {MinApiKeyLength} characters long.",
                configPath: "Polygon:ApiKey",
                fieldName: "ApiKey");
        }
    }

    /// <summary>
    /// Validates the API key format.
    /// </summary>
    private void ValidateApiKeyFormat(string apiKey)
    {
        if (apiKey.Length < 10)
        {
            Log.Warning("Polygon API key appears too short ({Length} chars). Expected ~32 characters.", apiKey.Length);
        }

        if (apiKey.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("Polygon API key contains whitespace characters", nameof(apiKey));
        }

        Log.Debug("Polygon API key format validated (length: {Length})", apiKey.Length);
    }



    private Task SendSubscribeAsync(string channel) => ChangeSubscriptionAsync(channel, subscribe: true);
    private Task SendUnsubscribeAsync(string channel) => ChangeSubscriptionAsync(channel, subscribe: false);

    private async Task ChangeSubscriptionAsync(string channel, bool subscribe)
    {
        // Before authentication, the replay snapshot owns the desired subscriptions.
        if (!_acknowledgments.TryChange(channel, subscribe, out var generation, out var operation))
            return;
        try
        {
            using var timeout = new CancellationTokenSource(HandshakeTimeout);
            var action = subscribe ? "subscribe" : "unsubscribe";
            await SendAsync(JsonSerializer.Serialize(new { action, @params = channel }), timeout.Token)
                .ConfigureAwait(false);
            await _acknowledgments.WaitForChangeAsync(channel, generation, operation, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // An old operation must not invalidate a replacement connection.
            if (_acknowledgments.Reject(generation))
                await ReportConnectionFailureAsync(ex is OperationCanceledException
                    ? new TimeoutException("Polygon did not confirm the subscription change in time.")
                    : ex).ConfigureAwait(false);
        }
    }



    /// <summary>
    /// Processes an incoming WebSocket message (string form, called by the base receive loop).
    /// </summary>
    private Exception? ProcessMessage(string message)
    {
        Exception? refusal = null;
        try
        {
            using var doc = StreamControlFields.ParseFrame(message, out var inspectNames);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                Log.Warning("Unexpected Polygon message format (not array), length: {Length}", message.Length);
                RecordParseFailure();
                return null;
            }

            // A negative status takes precedence over any successes in the same frame.
            if (inspectNames && StreamControlFields.Ambiguous(doc.RootElement, "ev"u8))
            {
                RecordParseFailure();
                refusal = new JsonException("Ambiguous Polygon control message.");
            }
            else if (RecordNegativeStatus(doc.RootElement))
                refusal = LastControlRejection is StreamControlRejection.NotAuthorized or StreamControlRejection.AuthenticationFailed
                    ? new AuthenticationException("Polygon denied the WebSocket subscription.")
                    : new ConnectionException("Polygon rejected a WebSocket control operation.", provider: "Polygon");
            else
            {
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("ev", out var kind) &&
                        kind.ValueKind == JsonValueKind.String && kind.ValueEquals("status") && !ProcessStatus(element))
                    {
                        refusal = new ConnectionException("Polygon withdrew a required channel.", provider: "Polygon");
                        break;
                    }
                }
            }
            if (refusal is not null)
                _acknowledgments.Reject();
            var admitted = refusal is null && !_acknowledgments.Invalidated && _canPublish?.Invoke() != false;
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (admitted && inspectNames && StreamControlFields.HasDuplicateNames(elem))
                {
                    _tradeCollector.RejectObservation(MarketDataSources.Polygon, "ambiguous", null);
                    RecordParseFailure();
                    continue;
                }
                if (elem.ValueKind != JsonValueKind.Object || !elem.TryGetProperty("ev", out var evProp) || evProp.ValueKind != JsonValueKind.String)
                    continue;

                var eventType = evProp.GetString()!;
                if (eventType != _channels.Trade && eventType != _channels.Quote &&
                    eventType != _channels.Second && eventType != _channels.Minute)
                    continue;
                var symbol = _channels.EventSymbol(eventType, elem);
                if (symbol is null)
                {
                    _tradeCollector.RejectObservation(MarketDataSources.Polygon, "symbol", null);
                    RecordParseFailure();
                    continue;
                }
                if (!admitted || _canPublish?.Invoke() == false ||
                    !_acknowledgments.CanPublish(_channels.Channel(eventType, symbol)))
                {
                    _tradeCollector.RecordUncommitted(MarketDataSources.Polygon, symbol, elem.GetRawText());
                    continue;
                }
                if (eventType == _channels.Trade)
                    ProcessTrade(elem, symbol);
                else if (eventType == _channels.Quote)
                    ProcessQuote(elem, symbol);
                else
                    ProcessAggregate(elem, symbol, eventType == _channels.Minute
                        ? Domain.Models.AggregateTimeframe.Minute : Domain.Models.AggregateTimeframe.Second);
            }
        }
        catch (JsonException ex)
        {
            RecordParseFailure();
            Log.Warning(ex, "Failed to parse Polygon message, length: {Length}", message.Length);
        }
        return refusal;
    }

    /// <summary>
    /// Processes a trade message from Polygon.
    /// Trade format: { "ev":"T", "sym":"AAPL", "p":150.25, "s":100, "t":1234567890000, "c":[12,37], "i":"trade_id", "x":4, "z":1 }
    /// </summary>
    private void ProcessTrade(JsonElement elem, string symbol)
    {
        try
        {
            if (!Subscriptions.HasSubscription(symbol, "trades"))
                return;

            var price = elem.TryGetProperty("p", out var priceProp) ? priceProp.GetDecimal() : 0m;
            var crypto = Feed == PolygonFeeds.Crypto;
            var stocks = Feed == PolygonFeeds.Stocks;
            decimal? exact = crypto ? StreamingQuantity.Read(elem.GetProperty("s"), positive: true)
                : stocks ? PolygonObservations.Exact(elem, "ds") : null;
            var size = crypto ? (long)exact!.Value : elem.GetProperty("s").GetInt64();
            if (!TryReadSourceTimestamp(elem, "t", symbol, out var tradeTimestamp))
                return;
            var tradeId = elem.TryGetProperty("i", out var idProp)
                ? crypto && idProp.ValueKind == JsonValueKind.Number
                    ? idProp.GetUInt64().ToString(CultureInfo.InvariantCulture) : idProp.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(tradeId))
                tradeId = null;
            var exchange = _directory.Resolve(PolygonObservations.Code(elem, "x"), Feed);
            var trf = stocks ? PolygonObservations.Code(elem, "trfi") : null;
            var session = Feed switch
            {
                PolygonFeeds.Stocks => UsEquityTradeDate.Resolve(tradeTimestamp),
                PolygonFeeds.Crypto => DateOnly.FromDateTime(tradeTimestamp.UtcDateTime),
                _ => UsEquityTradeDate.CalendarDate(tradeTimestamp)
            };

            var aggressor = AggressorSide.Unknown;
            var skipInference = false;
            string[]? rawConditions = null;
            if (elem.TryGetProperty("c", out var conditions))
            {
                var codes = conditions.EnumerateArray().Select(c => c.GetInt32()).ToArray();
                // XT defines direction. CTA/UTP sale conditions instead describe
                // settlement (29 = R), trade type or reporting sequence (30 = L, 33 = Z).
                if (crypto)
                {
                    var sell = codes.Contains(1);
                    var buy = codes.Contains(2);
                    if (sell != buy)
                        aggressor = sell ? AggressorSide.Sell : AggressorSide.Buy;
                    skipInference = sell && buy;
                }
                else if (stocks)
                    skipInference = codes.Any(code => code is 13 or 29 or 30 or 31 or 32 or 33);
                rawConditions = codes.Select(c => c.ToString(CultureInfo.InvariantCulture)).ToArray();
            }

            // Preserve Polygon's own per-message sequence ("q") when supplied; never
            // fabricate one client-side. A sequence of 0 tells the collector this
            // stream is unsequenced, so continuity checks are skipped instead of
            // running against fiction.
            var seq = elem.TryGetProperty("q", out var seqProp) && seqProp.TryGetInt64(out var providerSeq) && providerSeq > 0
                ? providerSeq
                : 0L;
            var venue = trf.HasValue ? "FINRA_TRF" : PolygonExchangeDirectory.Label(exchange);
            var origin = new TradeOrigin(FeedIdentity, session, tradeId,
                stocks ? PolygonObservations.Code(elem, "z")?.ToString(CultureInfo.InvariantCulture) : null,
                exchange, trf, PolygonObservations.Time(elem, "pt"), stocks ? PolygonObservations.Time(elem, "trft") : null)
            {
                ProviderReceivedTime = crypto ? PolygonObservations.Time(elem, "r") : null
            };
            if (stocks && PolygonObservations.PriceReport(symbol, tradeTimestamp, venue, origin, seq,
                rawConditions, price, size, exact, historical: false) is { } report)
            {
                _tradeCollector.PublishPriceReport(MarketDataSources.Polygon, report);
                return;
            }
            if (price <= 0 || size < 0 || (exact ?? size) <= 0)
            {
                Log.Debug("Skipping Polygon trade for {Symbol} with invalid price or size", symbol);
                return;
            }
            var trade = new MarketTradeUpdate(
                Timestamp: tradeTimestamp,
                Symbol: symbol,
                Price: price,
                Size: size,
                Aggressor: aggressor,
                SequenceNumber: seq,
                StreamId: tradeId ?? "POLYGON",
                Venue: venue,
                RawConditions: rawConditions,
                Source: MarketDataSources.Polygon,
                // Polygon's "q" is unique and increasing per ticker but not dense, so a
                // jump between consecutive values is normal interleaving, not data loss. Its
                // sequence domain is per ticker across trade IDs and venues, so continuity uses
                // the symbol-owned POLYGON stream while the published StreamId still retains i.
                SequenceIsContiguous: false,
                SequenceStreamId: stocks ? MarketDataSources.Polygon : $"POLYGON:{FeedIdentity}",
                SequenceSessionDate: session)
            {
                ExactSize = exact,
                SkipQuoteInference = skipInference,
                ArrivalId = !stocks && tradeId is null && seq == 0 ? Guid.NewGuid().ToString("N") : null,
                Origin = origin
            };

            var issues = ProviderDataQualityValidator.ValidateTrade(ProviderId, trade, profile: _validationProfile);
            if (HasBlockingIssues(issues))
            {
                LogDataQualityRejection("trade", symbol, issues);
                return;
            }

            if (crypto)
                _recentTrades.Publish(_tradeCollector, trade);
            else
                _tradeCollector.OnTrade(trade);
        }
        catch (Exception ex)
        {
            RecordParseFailure();
            _tradeCollector.RejectObservation(MarketDataSources.Polygon, "trade", symbol);
            Log.Warning("Rejected Polygon trade ({Reason})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Processes a quote message from Polygon.
    /// Quote format: { "ev":"Q", "sym":"AAPL", "bp":150.20, "bs":100, "ap":150.25, "as":200, "t":1234567890000, "bx":11, "ax":12 }
    /// </summary>
    private void ProcessQuote(JsonElement elem, string symbol)
    {
        try
        {
            if (!Subscriptions.HasSubscription(symbol, "quotes"))
                return;

            var crypto = Feed == PolygonFeeds.Crypto;
            var forex = Feed == PolygonFeeds.Forex;
            var (bidPrice, bidSize, exactBid) = ReadSide(elem, forex ? "b" : "bp", "bs");
            var (askPrice, askSize, exactAsk) = ReadSide(elem, forex ? "a" : "ap", "as");
            if (!TryReadSourceTimestamp(elem, "t", symbol, out var quoteTimestamp))
                return;
            var venue = crypto || forex ? SingleVenue(elem, forex) : null;
            var bid = _directory.Resolve(venue ?? PolygonObservations.Code(elem, "bx"), Feed);
            var ask = _directory.Resolve(venue ?? PolygonObservations.Code(elem, "ax"), Feed);
            var unit = Feed switch
            {
                PolygonFeeds.Crypto => QuoteSizeUnit.BaseAsset,
                PolygonFeeds.Options => QuoteSizeUnit.Contracts,
                PolygonFeeds.Forex => QuoteSizeUnit.Unknown,
                _ => UsEquityTradeDate.CalendarDate(quoteTimestamp) < new DateOnly(2025, 11, 3)
                    ? QuoteSizeUnit.RoundLots : QuoteSizeUnit.Shares
            };

            // Preserve Polygon's own quote sequence ("q") when supplied; null keeps the
            // collector's local-counter fallback honest about its origin.
            long? quoteSeq = elem.TryGetProperty("q", out var quoteSeqProp) && quoteSeqProp.TryGetInt64(out var providerQuoteSeq) && providerQuoteSeq > 0
                ? providerQuoteSeq
                : null;
            var quote = new MarketQuoteUpdate(
                Timestamp: quoteTimestamp,
                Symbol: symbol,
                BidPrice: bidPrice,
                BidSize: bidSize,
                AskPrice: askPrice,
                AskSize: askSize,
                SequenceNumber: quoteSeq,
                StreamId: "POLYGON",
                Venue: bid is not null && bid == ask ? PolygonExchangeDirectory.Label(bid) : null,
                Source: MarketDataSources.Polygon)
            {
                Origin = new(FeedIdentity, unit, bid, ask, PolygonObservations.Time(elem, "pt"),
                    PolygonObservations.Code(elem, "c"), PolygonObservations.Codes(elem, "i"), PolygonObservations.Code(elem, "z"))
                {
                    ProviderReceivedTime = crypto ? PolygonObservations.Time(elem, "r") : null,
                    ExactBidSize = exactBid,
                    ExactAskSize = exactAsk,
                    SizesUnavailable = forex
                }
            };

            var issues = ProviderDataQualityValidator.ValidateQuote(ProviderId, quote, profile: _validationProfile);
            if (HasBlockingIssues(issues))
            {
                LogDataQualityRejection("quote", symbol, issues);
                return;
            }

            _quoteCollector.OnQuote(quote);
        }
        catch (Exception ex)
        {
            RecordParseFailure();
            _tradeCollector.RejectObservation(MarketDataSources.Polygon, "quote", symbol);
            Log.Warning("Rejected Polygon quote ({Reason})", ex.GetType().Name);
        }
    }

    private (decimal Price, long Size, decimal? Exact) ReadSide(JsonElement row, string priceField, string sizeField)
    {
        if (Feed == PolygonFeeds.Forex)
            return (row.GetProperty(priceField).GetDecimal(), 0, null);

        // Omitting a complete side withdraws it. A partial pair cannot erase a good book.
        var hasPrice = row.TryGetProperty(priceField, out var priceElement);
        if (hasPrice != row.TryGetProperty(sizeField, out var sizeElement))
            throw new JsonException("Incomplete Polygon quote side.");
        if (!hasPrice)
            return (0, 0, null);
        var price = priceElement.GetDecimal();
        decimal? exact = Feed == PolygonFeeds.Crypto ? StreamingQuantity.Read(sizeElement) : null;
        var size = exact.HasValue ? (long)exact.Value : sizeElement.GetInt64();
        if (price == 0 && (exact ?? size) != 0)
            throw new JsonException("Unpriced Polygon quote size.");
        return (price, size, exact);
    }

    private static int? SingleVenue(JsonElement row, bool forex)
    {
        // The FX schema specifies an integer but the published example quotes it.
        if (forex && row.TryGetProperty("x", out var id) && id.ValueKind == JsonValueKind.String &&
            int.TryParse(id.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var venue))
            return venue;
        return PolygonObservations.Code(row, "x");
    }

    /// <summary>
    /// Processes an aggregate bar message from Polygon.
    /// Aggregate format: { "ev":"A/AM", "sym":"AAPL", "o":150.25, "h":150.50, "l":150.00, "c":150.40, "v":1000, "vw":150.30, "s":1234567890000, "e":1234567891000, "n":50 }
    /// </summary>
    private void ProcessAggregate(JsonElement elem, string symbol, Domain.Models.AggregateTimeframe timeframe)
    {
        try
        {
            if (!WantsAggregates(symbol))
                return;

            var open = elem.TryGetProperty("o", out var oProp) ? oProp.GetDecimal() : 0m;
            var high = elem.TryGetProperty("h", out var hProp) ? hProp.GetDecimal() : 0m;
            var low = elem.TryGetProperty("l", out var lProp) ? lProp.GetDecimal() : 0m;
            var close = elem.TryGetProperty("c", out var cProp) ? cProp.GetDecimal() : 0m;
            var crypto = Feed == PolygonFeeds.Crypto;
            var forex = Feed == PolygonFeeds.Forex;
            var stocks = Feed == PolygonFeeds.Stocks;
            var rawVolume = elem.GetProperty("v");
            decimal? exact = crypto ? StreamingQuantity.Read(rawVolume)
                : stocks ? PolygonObservations.Exact(elem, "dv") : null;
            // FX bars summarize the BBO. Preserve v as raw activity, outside traded volume.
            long? quoteActivity = forex ? rawVolume.GetInt64() : null;
            var volume = forex ? 0L : crypto ? (long)exact!.Value : rawVolume.GetInt64();

            if (open <= 0 || high <= 0 || low <= 0 || close <= 0)
            {
                Log.Debug("Skipping aggregate for {Symbol} with invalid OHLC data", symbol);
                return;
            }

            if (low > high || low > open || low > close || high < open || high < close)
            {
                Log.Warning("Skipping aggregate for {Symbol} with inconsistent OHLC: O={Open} H={High} L={Low} C={Close}",
                    symbol, open, high, low, close);
                return;
            }

            var hasVwap = elem.TryGetProperty("vw", out var vwProp) && !forex;
            var vwap = hasVwap ? vwProp.GetDecimal() : 0m;
            if (!TryReadSourceTimestamp(elem, "s", symbol, out var startTime))
                return;
            var interval = timeframe == Domain.Models.AggregateTimeframe.Minute ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(1);
            var deriveEnd = forex && !elem.TryGetProperty("e", out _);
            var endTime = startTime + interval;
            if (!deriveEnd && !TryReadSourceTimestamp(elem, "e", symbol, out endTime))
                return;
            var hasCount = elem.TryGetProperty("n", out var nProp) && !forex;
            var tradeCount = hasCount ? nProp.GetInt32() : 0;
            if (startTime.UtcTicks % interval.Ticks != 0 || endTime - startTime != interval)
                throw new JsonException("Misaligned aggregate window.");

            // Polygon aggregate messages carry no provider sequence; do not fabricate one.
            // A changed publication for the same window carries a different content revision.
            var aggregateBar = new AggregateBar(
                Symbol: symbol,
                StartTime: startTime,
                EndTime: endTime,
                Open: open,
                High: high,
                Low: low,
                Close: close,
                Volume: volume,
                Vwap: vwap,
                TradeCount: tradeCount,
                Timeframe: timeframe,
                Source: MarketDataSources.Polygon,
                SequenceNumber: 0)
            {
                VwapUnavailable = !hasVwap,
                TradeCountUnavailable = !hasCount,
                ExactVolume = exact,
                QuoteActivity = quoteActivity,
                EndTimeDerived = deriveEnd,
                ExactAccumulatedVolume = stocks ? PolygonObservations.Exact(elem, "dav") : null,
                AccumulatedVolume = !forex && elem.TryGetProperty("av", out var accumulated) ? accumulated.GetInt64() : null,
                Feed = FeedIdentity
            };
            if (quoteActivity < 0 || aggregateBar.AccumulatedVolume < 0 || vwap < 0 || tradeCount < 0 || endTime <= startTime)
                throw new JsonException("Invalid aggregate window or quantity.");

            var issues = ProviderDataQualityValidator.ValidateAggregate(ProviderId, aggregateBar, profile: _validationProfile);
            if (HasBlockingIssues(issues))
            {
                LogDataQualityRejection("aggregate", symbol, issues);
                return;
            }

            if (!_publisher.TryPublish(MarketEvent.AggregateBar(endTime, symbol, aggregateBar, MarketDataSources.Polygon)
                .StampReceiveTime(exchangeTs: endTime)))
            {
                _tradeCollector.RecordUnpublishedBar(aggregateBar);
                return;
            }

            Log.Debug(
                "Processed {Timeframe} aggregate for {Symbol}: O={Open} H={High} L={Low} C={Close} V={Volume}",
                timeframe, symbol, open, high, low, close, volume);
        }
        catch (Exception ex)
        {
            _tradeCollector.RejectObservation(MarketDataSources.Polygon, "aggregate", symbol);
            RecordParseFailure();
            Log.Warning("Rejected Polygon aggregate ({Reason})", ex.GetType().Name);
        }
    }

    private bool TryReadSourceTimestamp(JsonElement elem, string fieldName, string symbol, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (!elem.TryGetProperty(fieldName, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out var milliseconds) || milliseconds <= 0)
        {
            RecordParseFailure();
            Log.Warning("Rejected Polygon event for {Symbol}: source timestamp field {Field} must be a positive Unix millisecond integer",
                symbol, fieldName);
            return false;
        }

        try
        {
            timestamp = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            RecordParseFailure();
            Log.Warning("Rejected Polygon event for {Symbol}: source timestamp field {Field} is outside the supported range",
                symbol, fieldName);
            return false;
        }
    }

    private static bool HasBlockingIssues(IReadOnlyList<ProviderDataQualityIssue> issues)
        => issues.Any(issue => issue.Severity == ProviderDataQualitySeverity.Error);

    private void LogDataQualityRejection(string messageType, string symbol, IReadOnlyList<ProviderDataQualityIssue> issues)
        => Log.Warning("Rejected Polygon {MessageType} for {Symbol} due to provider data quality issues: {Issues}",
            messageType, symbol, string.Join("; ", issues.Select(issue => $"{issue.FieldPath}: {issue.Message}")));

    private static bool IsNegativeStatus(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty("ev", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("status") &&
        (!element.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
         status.GetString() is "error" or "auth_failed" or "not_authorized" or "max_connections");

    internal static bool IsCredentialRejection(JsonElement element) =>
        IsNegativeStatus(element) &&
        element.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
        status.GetString() is "auth_failed" or "not_authorized";

    /// <summary>
    /// Injects a raw WebSocket message for unit testing without a live connection.
    /// </summary>
    internal void ProcessTestMessage(string message) => ProcessMessage(message);

    internal ChannelAcknowledgments SubscriptionAcknowledgments => _acknowledgments;

}
