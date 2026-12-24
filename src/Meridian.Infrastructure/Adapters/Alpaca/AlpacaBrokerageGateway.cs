using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Core.Pipeline;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.Logging;
using AlpacaOptions = Meridian.Core.Config.AlpacaOptions;
using OrderSide = Meridian.Execution.Sdk.OrderSide;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;
using OrderType = Meridian.Execution.Sdk.OrderType;
using TimeInForce = Meridian.Execution.Sdk.TimeInForce;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>
/// Alpaca brokerage gateway for live order execution via the Alpaca Trading API.
/// Uses REST API for order management and a bounded channel for execution report streaming.
/// </summary>
/// <remarks>
/// Alpaca Trading API v2:
/// - Paper trading: paper-api.alpaca.markets
/// - Live trading: api.alpaca.markets
/// - Supports market, limit, stop, stop-limit orders
/// - Supports fractional shares
/// - Supports extended hours trading
/// - Supports US equities and fixed income (US Treasuries, corporate bonds)
/// - Rate limit: 200 req/min
/// </remarks>
[DataSource("alpaca-brokerage", "Alpaca Brokerage", Meridian.Infrastructure.DataSources.DataSourceType.Realtime, DataSourceCategory.Broker,
    Priority = 10, Description = "Alpaca Markets order execution gateway")]
[ImplementsAdr("ADR-001", "Alpaca brokerage provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
[ImplementsAdr("ADR-010", "Uses IHttpClientFactory for HTTP connections")]
public sealed partial class AlpacaBrokerageGateway : IBrokerageGateway, IBrokerageSyncEnvironment, IBrokerageAccountCatalog, IBrokeragePortfolioSync, IBrokerageActivitySync, INotionalOrderSizingGateway, IFaceValueOrderSizingGateway, IExplicitOrderCancellationGateway, IExplicitOrderModificationGateway, IGuardedOrderModificationGateway, IBrokerageConnectionState, IBrokerageAccountIdentity, IBrokerageOrderRecoveryGateway, IBrokerageOrderAmendmentRecoveryGateway
{
    /// <inheritdoc />
    public bool UsesFaceValuePercentageOfPar(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return IsFixedIncomeAssetClass(
            ReadMetadataString(
                request.Metadata,
                out var assetClass,
                "asset_class",
                "assetClass",
                "alpaca:asset_class")
                ? NormalizeAssetClass(assetClass)
                : null);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Alpaca reads the notional metadata keys and sends the dollar amount as the order's
    /// size — see the <c>payload.Notional</c> assignment in <c>BuildOrderPayload</c> — but
    /// not for fixed income: the same builder clears <c>Notional</c> and restores face-value
    /// <c>Qty</c> for treasury and corporate. Reporting support for those would have the
    /// rails measure the metadata dollars while the broker receives the face value.
    /// </remarks>
    public bool RoutesNotionalMetadata(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return !UsesFaceValuePercentageOfPar(request);
    }

    private const string PaperBaseUrl = "https://paper-api.alpaca.markets";
    private const string LiveBaseUrl = "https://api.alpaca.markets";
    private const string BrokerApiSandboxBaseUrl = "https://broker-api.sandbox.alpaca.markets";
    private const string BrokerApiLiveBaseUrl = "https://broker-api.alpaca.markets";
    private const int AccountActivityPageSize = 100;
    private const int OpenOrderPageSize = 500;

    /// <summary>
    /// How far behind the acknowledged watermark the reconnect FILL-activity backfill starts.
    /// Backfilling from exactly the watermark recovers only fills newer than the newest
    /// acknowledged event; a fill the stream skipped beneath an already-acknowledged newer event
    /// was then recovered only through the order-snapshot lane, at snapshot average-price
    /// attribution rather than its exact economics. The overlap re-reads that band. Re-read fills
    /// are harmless: each carries its stable activity id, so the durable inbox admits it once.
    /// </summary>
    internal static readonly TimeSpan FillBackfillOverlap = TimeSpan.FromMinutes(15);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AlpacaOptions _options;
    private readonly AlpacaCredentialSnapshot? _resolvedCredentials;
    private readonly ILogger<AlpacaBrokerageGateway> _logger;
    private readonly AlpacaTradeUpdatesClient? _tradeUpdates;
    private readonly Channel<ExecutionReport> _reportChannel;
    private volatile bool _connected;
    private bool _disposed;
    private readonly object _connectionGenerationGate = new();
    private AlpacaCredentialSnapshot? _generationCredentials;
    private long _connectionGeneration;
    private bool _generationStreamHealthy;
    private long _generationStreamEpoch;
    private AlpacaCredentialSnapshot? _connectedCredentials;
    private string? _connectedAccountId;
    // Alpaca's internal UUID for the same account. Operators never see it, so it is accepted as
    // a second name for the account but never reported as the account's identity.
    private string? _connectedProviderAccountId;

    public AlpacaBrokerageGateway(
        IHttpClientFactory httpClientFactory,
        AlpacaOptions options,
        ILogger<AlpacaBrokerageGateway> logger,
        AlpacaTradeUpdatesClient? tradeUpdates = null,
        AlpacaCredentialSnapshot? credentials = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _resolvedCredentials = credentials;
        _tradeUpdates = tradeUpdates;
        _tradeUpdates?.ConfigureReconciliation(ReconcileExecutionSnapshotsAsync);

        if (!CurrentCredentials.HasCredentials)
        {
            _logger.LogWarning(
                "Alpaca brokerage credentials are missing or incomplete; gateway will remain unavailable until valid credentials are provided.");
        }

        _reportChannel = (EventPipelinePolicy.Default with { FullMode = ResolveReportChannelFullMode(tradeUpdates is not null) })
            .CreateChannel<ExecutionReport>(singleReader: false, singleWriter: false);
    }

    /// <summary>
    /// How the REST report channel behaves when full. Without a trade-updates stream this channel
    /// is the execution-report stream: reports carry fills and terminal order states, so writers
    /// wait for the consumer rather than evict the oldest report. With a trade-updates stream,
    /// <see cref="StreamExecutionReportsAsync"/> reads that stream instead and nothing drains this
    /// channel, so waiting would eventually block every submit, cancel and amend; there it keeps
    /// only the most recent reports.
    /// </summary>
    internal static BoundedChannelFullMode ResolveReportChannelFullMode(bool hasTradeUpdatesStream)
        => hasTradeUpdatesStream ? BoundedChannelFullMode.DropOldest : BoundedChannelFullMode.Wait;

    /// <inheritdoc />
    public string GatewayId => "alpaca";

    /// <inheritdoc />
    public bool IsConnected => _connected;

    public bool IsExecutionStreamHealthy => _tradeUpdates?.IsHealthy ?? true;

    // Durable state is bound to this exact string (the OMS recovery journal refuses any other
    // scope), so it stays on Alpaca's immutable account UUID whenever one is reported. Naming the
    // account by its account number must not lock an existing installation out of its journal.
    public string? ScopeIdentity => _connected && _connectedCredentials is { } connected && connected == CurrentCredentials
        && !string.IsNullOrWhiteSpace(_connectedAccountId)
        && !string.Equals(_connectedAccountId, "unknown", StringComparison.OrdinalIgnoreCase)
            ? $"{connected.Environment}:{_connectedProviderAccountId ?? _connectedAccountId}"
            : null;

    public string? VerifiedDispatchAccountId => ScopeIdentity is null ? null : _connectedProviderAccountId ?? _connectedAccountId;

    public bool IsVerifiedPaperSession => ScopeIdentity is not null && _connectedCredentials is { UseSandbox: true };

    public long ConnectionGeneration
    {
        get
        {
            lock (_connectionGenerationGate)
            {
                var credentials = CurrentCredentials;
                var streamHealthy = IsExecutionStreamHealthy;
                var streamEpoch = _tradeUpdates?.ConnectionGeneration ?? 0L;
                if (_generationCredentials != credentials || _generationStreamHealthy != streamHealthy || _generationStreamEpoch != streamEpoch)
                {
                    _generationCredentials = credentials;
                    _generationStreamHealthy = streamHealthy;
                    _generationStreamEpoch = streamEpoch;
                    Interlocked.Increment(ref _connectionGeneration);
                }
                return Interlocked.Read(ref _connectionGeneration);
            }
        }
    }

    /// <inheritdoc />
    public string BrokerDisplayName => "Alpaca Markets";

    /// <inheritdoc />
    public BrokerageCapabilities BrokerageCapabilities { get; } =
        BrokerageCapabilities.UsEquityAndFixedIncome(
            modification: true,
            partialFills: true,
            shortSelling: true,
            fractional: true,
            extendedHours: true);

    string IBrokerageAccountCatalog.ProviderId => GatewayId;

    string IBrokerageAccountCatalog.ProviderDisplayName => BrokerDisplayName;

    string IBrokeragePortfolioSync.ProviderId => GatewayId;

    string IBrokerageActivitySync.ProviderId => GatewayId;

    private AlpacaCredentialSnapshot CurrentCredentials => _resolvedCredentials ?? AlpacaCredentialEnvironment.Resolve(_options);

    public string SyncEnvironment => CurrentCredentials.Environment;

    private string BaseUrl => CurrentCredentials.UseSandbox ? PaperBaseUrl : LiveBaseUrl;

    internal AlpacaTradeUpdatesClient? TradeUpdatesClient => _tradeUpdates;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connected)
            return;

        if (!CurrentCredentials.HasCredentials)
            throw new InvalidOperationException(
                "Alpaca KeyId and SecretKey are required for brokerage. Configure credentials before calling ConnectAsync.");

        var connectedCredentials = CurrentCredentials;
        var (account, providerAccountId) = await ReadAccountAsync(null, ct).ConfigureAwait(false);
        if (connectedCredentials != CurrentCredentials)
            throw new InvalidOperationException("Alpaca credentials changed during connection establishment.");
        if (_tradeUpdates is not null)
        {
            if (string.IsNullOrWhiteSpace(account.AccountId) ||
                string.Equals(account.AccountId, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "Alpaca did not return a provider account identity required to scope durable execution state.");
            }
            // Durable execution state stays keyed by Alpaca's immutable account UUID when it is
            // reported, so naming the account by its account number does not orphan an inbox.
            _tradeUpdates.ConfigureDurableStateScope(providerAccountId ?? account.AccountId, CurrentCredentials.Environment);
            // The gateway owns this stream until disposal. A browser recovery request must
            // not own its lifetime, or cancelling that request permanently stops later fills.
            ct.ThrowIfCancellationRequested();
            await _tradeUpdates.StartAsync(CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
        }
        _connectedCredentials = connectedCredentials;
        _connectedAccountId = account.AccountId;
        _connectedProviderAccountId = providerAccountId;
        _connected = true;
        Interlocked.Increment(ref _connectionGeneration);
        _logger.LogInformation("Alpaca brokerage connected: account {AccountId}, status {Status}",
            account.AccountId, account.Status);
    }

    /// <inheritdoc />
    public Task DisconnectAsync(CancellationToken ct = default)
    {
        _connected = false;
        Interlocked.Increment(ref _connectionGeneration);
        _logger.LogInformation("Alpaca brokerage disconnected");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureConnected();
        EnsureExecutionStreamHealthy();

        _logger.LogInformation(
            "Alpaca submitting order: {Side} {Quantity} {Symbol} @ {Type}",
            request.Side, request.Quantity, request.Symbol, request.Type);

        var payload = BuildOrderPayload(request);
        ValidateOrderPayload(request, payload);

        var endpoint = ResolveOrderEndpoint(request, payload);
        if (endpoint.RequiresBrokerApi)
        {
            payload.AssetClass = null;
        }

        using var client = endpoint.RequiresBrokerApi
            ? CreateBrokerApiHttpClient()
            : CreateHttpClient();
        using var response = await client.PostAsJsonAsync(
            endpoint.Url, payload, AlpacaBrokerageSerializerContext.Default.AlpacaOrderPayload, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // A proxy failure, timeout, or duplicate-client-id refusal can follow an accepted
            // submission. Preserve the OMS dispatch intent for recovery instead of declaring
            // a terminal rejection that releases its exposure and permits a duplicate retry.
            if ((int)response.StatusCode >= 500 || (int)response.StatusCode is 408 or 409 or 422)
                throw new HttpRequestException("Alpaca submission outcome is uncertain; recover the retained client order identity.",
                    null, response.StatusCode);
            var errorBody = await response.Content.ReadRedactedErrorAsync(ct).ConfigureAwait(false);
            _logger.LogError("Alpaca order rejected: {StatusCode} {Body}", response.StatusCode, errorBody);

            var rejectReport = new ExecutionReport
            {
                OrderId = request.ClientOrderId ?? Guid.NewGuid().ToString("N"),
                ClientOrderId = request.ClientOrderId,
                ReportType = ExecutionReportType.Rejected,
                Symbol = request.Symbol,
                Side = request.Side,
                OrderStatus = OrderStatus.Rejected,
                RejectReason = $"Alpaca API error: {response.StatusCode} — {errorBody}",
                Timestamp = DateTimeOffset.UtcNow,
            };
            await _reportChannel.Writer.WriteAsync(rejectReport, ct).ConfigureAwait(false);
            return rejectReport;
        }

        var order = await response.Content.ReadFromJsonAsync(
            AlpacaBrokerageSerializerContext.Default.AlpacaOrderResponse, ct).ConfigureAwait(false);

        if (order is null || string.IsNullOrWhiteSpace(order.Id) || string.IsNullOrWhiteSpace(order.Status)
            || string.IsNullOrWhiteSpace(order.ClientOrderId)
            || request.ClientOrderId is { Length: > 0 } requestedClientId
                && !string.Equals(order.ClientOrderId, requestedClientId, StringComparison.Ordinal)
            || request.Legs is not { Count: > 0 } && !string.Equals(order.Symbol, request.Symbol, StringComparison.OrdinalIgnoreCase)
            || order.Status is not ("new" or "accepted" or "pending_new" or "partially_filled" or "filled"
                or "pending_cancel" or "canceled" or "expired" or "rejected"))
            throw new InvalidDataException("Alpaca submission acknowledgement is incomplete; recover the retained client order identity.");
        var acknowledgedFilled = ParseRequiredDecimal(order.FilledQty, "filled_qty", order.Id);
        var acknowledgedAverage = ParseNullableDecimal(order.FilledAvgPrice);
        if (acknowledgedFilled < 0m || acknowledgedFilled > 0m && acknowledgedAverage is not > 0m)
            throw new InvalidDataException("Alpaca submission acknowledgement is missing fill economics; recover the retained client order identity.");
        var acknowledgedStatus = MapAlpacaStatus(order.Status);

        var report = new ExecutionReport
        {
            OrderId = order?.Id ?? request.ClientOrderId ?? Guid.NewGuid().ToString("N"),
            ClientOrderId = request.ClientOrderId,
            ReportType = MapReconciliationReportType(acknowledgedStatus),
            Symbol = request.Symbol,
            Side = request.Side,
            OrderStatus = acknowledgedStatus,
            OrderQuantity = request.Quantity,
            FilledQuantity = acknowledgedFilled,
            FillPrice = acknowledgedAverage,
            GatewayOrderId = order?.Id,
            Timestamp = order?.CreatedAt ?? DateTimeOffset.UtcNow,
            // A bracket/OCO submission comes back with server-created child legs carrying their
            // own order ids. Surfacing them on the acknowledgement lets the OMS register them as
            // tracked orders instead of dropping their execution reports as untracked.
            ChildOrders = order?.Legs is { Length: > 0 } childLegs
                ? childLegs.Select(MapBrokerOrder).ToList().AsReadOnly()
                : null,
        };
        await _reportChannel.Writer.WriteAsync(report, ct).ConfigureAwait(false);
        return report;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_tradeUpdates is not null)
        {
            await foreach (var report in _tradeUpdates.Reports.WithCancellation(ct).ConfigureAwait(false))
                yield return await NormalizeReplacementReportAsync(report, ct).ConfigureAwait(false);
            yield break;
        }
        await foreach (var report in _reportChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return await NormalizeReplacementReportAsync(report, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<AccountInfo> GetAccountInfoAsync(CancellationToken ct = default)
        => await GetAccountInfoCoreAsync(null, ct).ConfigureAwait(false);

    private async Task<AccountInfo> GetAccountInfoCoreAsync(List<string>? completenessIssues, CancellationToken ct) =>
        (await ReadAccountAsync(completenessIssues, ct).ConfigureAwait(false)).Account;

    /// <inheritdoc />
    public async Task<IReadOnlyList<BrokerPosition>> GetPositionsAsync(CancellationToken ct = default)
        => await GetPositionsCoreAsync(null, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<BrokerPosition>> GetPositionsCoreAsync(List<string>? completenessIssues, CancellationToken ct)
    {
        using var client = CreateHttpClient();
        using var response = await client.GetAsync($"{BaseUrl}/v2/positions", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var positions = await response.Content.ReadFromJsonAsync(
            AlpacaBrokerageSerializerContext.Default.AlpacaPositionResponseArray, ct).ConfigureAwait(false);

        if (positions is null)
        {
            completenessIssues?.Add("Broker positions response was null; an empty array is required for a flat account.");
            return Array.Empty<BrokerPosition>();
        }

        if (completenessIssues is not null)
        {
            foreach (var position in positions)
            {
                if (string.IsNullOrWhiteSpace(position.Symbol) || string.IsNullOrWhiteSpace(position.AssetClass))
                    completenessIssues.Add("A broker position is missing its symbol or asset class.");
                RequirePortfolioDecimal(position.Qty, "position quantity", completenessIssues);
                RequirePortfolioDecimal(position.AvgEntryPrice, "position entry price", completenessIssues);
                RequirePortfolioDecimal(position.CurrentPrice, "position market price", completenessIssues);
                RequirePortfolioDecimal(position.MarketValue, "position market value", completenessIssues);
                RequireOptionalPortfolioDecimal(position.UnrealizedPl, "position unrealized P&L", completenessIssues);
                RequireOptionalPortfolioDecimal(position.AccruedInterest, "position accrued interest", completenessIssues);
            }
        }

        return positions.Select(p => new BrokerPosition
        {
            Symbol = p.Symbol ?? string.Empty,
            Quantity = ParseDecimal(p.Qty),
            AverageEntryPrice = ParseDecimal(p.AvgEntryPrice),
            MarketPrice = ParseDecimal(p.CurrentPrice),
            MarketValue = ParseDecimal(p.MarketValue),
            UnrealizedPnl = ParseDecimal(p.UnrealizedPl),
            AssetClass = p.AssetClass ?? "equity",
            AccruedInterest = string.IsNullOrEmpty(p.AccruedInterest)
                ? null
                : ParseDecimal(p.AccruedInterest),
            ValuationBasis = BrokeragePositionValuationBasis.ProviderReported,
        }).ToList().AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BrokerOrder>> GetOpenOrdersAsync(CancellationToken ct = default)
    {
        using var client = CreateHttpClient();

        // nested=true so bracket/OCO child legs are returned under their parents regardless of
        // how the flat listing treats held legs; they are flattened below so the kill-switch
        // sweep and reconciliation see every order the broker is actually working. Alpaca's list
        // is bounded (50 by default, 500 maximum), so walk the broker-ID cursor until the final
        // short page; a kill-switch cannot equate "first page" with "open book".
        var flattened = new List<BrokerOrder>();
        var seenOrderIds = new HashSet<string>(StringComparer.Ordinal);
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? beforeOrderId = null;

        while (true)
        {
            var cursorQuery = beforeOrderId is null
                ? string.Empty
                : $"&before_order_id={Uri.EscapeDataString(beforeOrderId)}";
            using var response = await client.GetAsync(
                $"{BaseUrl}/v2/orders?status=open&nested=true&limit={OpenOrderPageSize}&direction=desc{cursorQuery}",
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var page = await response.Content.ReadFromJsonAsync(
                AlpacaBrokerageSerializerContext.Default.AlpacaOrderResponseArray, ct).ConfigureAwait(false)
                ?? [];

            foreach (var order in page)
            {
                AppendOrderWithLegs(order, flattened, seenOrderIds);
            }

            if (page.Length < OpenOrderPageSize)
            {
                break;
            }

            var nextCursor = page[^1].Id;
            if (string.IsNullOrWhiteSpace(nextCursor) || !seenCursors.Add(nextCursor))
            {
                throw new InvalidDataException(
                    "Alpaca returned a full open-order page without a usable advancing broker-order cursor.");
            }

            beforeOrderId = nextCursor;
        }

        return flattened.AsReadOnly();
    }

    private static void AppendOrderWithLegs(
        AlpacaOrderResponse order,
        List<BrokerOrder> orders,
        HashSet<string> seenOrderIds)
    {
        if (order.Id is { Length: > 0 } && !seenOrderIds.Add(order.Id))
        {
            return;
        }

        orders.Add(MapBrokerOrder(order));

        if (order.Legs is not { Length: > 0 } legs)
        {
            return;
        }

        foreach (var leg in legs)
        {
            AppendOrderWithLegs(leg, orders, seenOrderIds);
        }
    }

    private static BrokerOrder MapBrokerOrder(AlpacaOrderResponse o) => new()
    {
        OrderId = o.Id ?? string.Empty,
        ClientOrderId = o.ClientOrderId,
        Symbol = o.Symbol ?? string.Empty,
        Side = o.Side == "sell" ? OrderSide.Sell : OrderSide.Buy,
        Type = ParseOrderType(o.Type),
        Quantity = ParseDecimal(o.Qty),
        FilledQuantity = ParseDecimal(o.FilledQty),
        LimitPrice = string.IsNullOrEmpty(o.LimitPrice) ? null : ParseDecimal(o.LimitPrice),
        StopPrice = string.IsNullOrEmpty(o.StopPrice) ? null : ParseDecimal(o.StopPrice),
        Status = MapAlpacaStatus(o.Status),
        CreatedAt = o.CreatedAt ?? DateTimeOffset.UtcNow,
    };

    /// <inheritdoc />
    public async Task<BrokerHealthStatus> CheckHealthAsync(CancellationToken ct = default)
    {
        try
        {
            if (!_connected)
                return BrokerHealthStatus.Unhealthy("Not connected");
            if (_tradeUpdates is not null && !_tradeUpdates.IsHealthy)
                return BrokerHealthStatus.Unhealthy(_tradeUpdates.UnhealthyReason!);
            var account = await GetAccountInfoAsync(ct).ConfigureAwait(false);
            return string.Equals(account.Status, "active", StringComparison.OrdinalIgnoreCase)
                && account.TradingBlocked == false && !account.AccountBlocked
                ? BrokerHealthStatus.Healthy($"Account {account.AccountId} active")
                : BrokerHealthStatus.Unhealthy($"Account status: {account.Status}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled check has not found the broker unhealthy.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Alpaca health check failed");
            return BrokerHealthStatus.Unhealthy(ex.Message);
        }
    }

    /// <inheritdoc />
    public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since = null,
        CancellationToken ct = default)
        => GetActivitySnapshotCoreAsync(externalAccountId, since, untilExclusive: null, ct);

    /// <inheritdoc />
    public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since,
        DateTimeOffset? untilExclusive,
        CancellationToken ct = default)
        => GetActivitySnapshotCoreAsync(externalAccountId, since, untilExclusive, ct);

    private async Task<BrokerageActivitySnapshotDto> GetActivitySnapshotCoreAsync(
        string externalAccountId,
        DateTimeOffset? since,
        DateTimeOffset? untilExclusive,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        if (since.HasValue && untilExclusive.HasValue && untilExclusive.Value <= since.Value)
        {
            throw new ArgumentOutOfRangeException(
                nameof(untilExclusive),
                untilExclusive,
                "The exclusive activity upper bound must be later than the lower bound.");
        }

        // Freeze the upper bound across every page of a resumable read. An initial
        // unbounded import has no defensible start, even when it returns events.
        var readStartedAt = DateTimeOffset.UtcNow;
        var providerUntil = untilExclusive;
        if (providerUntil is null && since > DateTimeOffset.MinValue && since < readStartedAt)
            providerUntil = readStartedAt;
        var account = await RequireRequestedAccountAsync(externalAccountId, ct).ConfigureAwait(false);
        var providerAfter = providerUntil.HasValue && since is { } inclusiveStart
            ? inclusiveStart == DateTimeOffset.MinValue
                ? null
                : inclusiveStart.ToUniversalTime().AddTicks(-1)
            : since;
        var openOrdersTask = GetOpenOrdersAsync(ct);
        var activitiesTask = GetAccountActivitiesAsync(providerAfter, providerUntil, ct);

        await Task.WhenAll(openOrdersTask, activitiesTask).ConfigureAwait(false);

        var openOrders = await openOrdersTask.ConfigureAwait(false);
        var activityResult = await activitiesTask.ConfigureAwait(false);
        var retrievedAt = DateTimeOffset.UtcNow;
        // Alpaca v2 filters creation time. A cash effective date can be earlier, and
        // late postings can still arrive. Check the original pages for coverage
        // before an exact statement filters out rows. Ordinary sync keeps late rows.
        var coverage = since is { } from && from != DateTimeOffset.MinValue
            && providerUntil is { } until && until <= readStartedAt && until <= retrievedAt
            ? new BrokerageActivityCoverageDto(from.ToUniversalTime(), until.ToUniversalTime()) : null;
        foreach (var activity in activityResult.Activities)
        {
            ct.ThrowIfCancellationRequested();
            var occurredAt = ParseActivityTimestamp(activity);
            if (coverage is not null && (occurredAt < coverage.FromInclusive || occurredAt >= coverage.UntilExclusive
                || activity.CreatedAt is { } created && (created < coverage.FromInclusive || created >= coverage.UntilExclusive)
                || string.IsNullOrWhiteSpace(activity.Id)))
                coverage = null;
        }

        var activities = untilExclusive is { } end
            ? EnforceHalfOpenActivityWindow(activityResult.Activities, since, end)
            : activityResult.Activities;
        static bool IsFill(AlpacaAccountActivityResponse activity) =>
            activity.ActivityType?.Trim().ToUpperInvariant() is "FILL" or "TRADE";

        foreach (var activity in activities)
        {
            // A correction/cancellation cannot be booked as an additional cash movement.
            if (activity.Status is { } status && !string.Equals(status, "executed", StringComparison.OrdinalIgnoreCase)
                && !IsFill(activity))
                throw new InvalidDataException("Alpaca non-trading activity requires status or correction review.");
            ValidateStatementActivityAmounts(activity);
        }

        var fills = activities
            .Where(IsFill)
            .Select(activity => new BrokerageFillSnapshotDto(
                FillId: BuildActivityId(activity),
                OrderId: activity.OrderId,
                Symbol: activity.Symbol ?? string.Empty,
                Side: string.Equals(activity.Side, "sell", StringComparison.OrdinalIgnoreCase) ? OrderSide.Sell : OrderSide.Buy,
                Quantity: ParseDecimal(activity.Qty),
                Price: ParseDecimal(activity.Price ?? activity.PerShareAmount),
                FilledAt: ParseActivityTimestamp(activity),
                Venue: activity.Exchange,
                Commission: ParseNullableDecimal(activity.Commission)))
            .ToArray();

        // A non-cash event such as a stock split can have no cash leg at all. Keep
        // its typed evidence without manufacturing a zero-valued cash observation.
        var cashTransactions = activities
            .Where(static activity => !IsFill(activity) && activity.NetAmount is not null)
            .Select(activity => new BrokerageCashTransactionDto(
                TransactionId: BuildActivityId(activity),
                TransactionType: activity.ActivityType ?? "unknown",
                Amount: ParseDecimal(activity.NetAmount),
                Currency: activity.Currency ?? string.Empty,
                PostedAt: ParseActivityTimestamp(activity),
                Symbol: activity.Symbol,
                Description: activity.Description))
            .ToArray();

        return new BrokerageActivitySnapshotDto(
            ProviderId: GatewayId,
            AccountId: account.AccountId,
            RetrievedAt: retrievedAt,
            Orders: openOrders
                .Select(static order => new BrokerageOrderSnapshotDto(
                    OrderId: order.OrderId,
                    ClientOrderId: order.ClientOrderId,
                    Symbol: order.Symbol,
                    Side: order.Side,
                    Type: order.Type,
                    Status: order.Status,
                    Quantity: order.Quantity,
                    FilledQuantity: order.FilledQuantity,
                    LimitPrice: order.LimitPrice,
                    StopPrice: order.StopPrice,
                    CreatedAt: order.CreatedAt,
                    UpdatedAt: null))
                .ToArray(),
            Fills: fills,
            CashTransactions: cashTransactions,
            Activities: activities.Select(activity => BuildCanonicalActivityEvent(activity, account.Currency)).ToArray(),
            Cursor: new BrokerageActivityCursorDto(
                LastEventId: activities.OrderBy(ParseActivityTimestamp).ThenBy(BuildActivityId, StringComparer.Ordinal).LastOrDefault() is { } latest
                    ? BuildActivityId(latest) : null,
                HighWatermark: activities.Count == 0 ? null : activities.Max(ParseActivityTimestamp),
                PageCount: activityResult.PageCount,
                SourceRecordCount: activityResult.SourceRecordCount,
                IsComplete: true))
        {
            CashTransactionsSupported = true,
            Coverage = coverage
        };
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;
        _disposed = true;
        _connected = false;
        _reportChannel.Writer.TryComplete();
        return _tradeUpdates?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private void EnsureConnected()
    {
        if (!_connected)
            throw new InvalidOperationException("Alpaca brokerage gateway is not connected. Call ConnectAsync first.");
    }

    private void EnsureExecutionStreamHealthy()
    {
        if (_tradeUpdates is not null && !_tradeUpdates.IsHealthy)
            throw new InvalidOperationException($"Alpaca live submission is blocked because the execution stream is unhealthy: {_tradeUpdates.UnhealthyReason}");
    }

    // Reconciliation deliberately reads the broker snapshot after every socket reconnect so orders
    // created outside Meridian and updates missed during the disconnect become immutable reports.
    internal async Task<IReadOnlyList<AlpacaReconciliationReport>> ReconcileExecutionSnapshotsAsync(
        DateTimeOffset? watermark,
        CancellationToken ct)
    {
        using var client = CreateHttpClient();
        using var response = await client.GetAsync(
            $"{BaseUrl}/v2/orders?status=all&limit=500&direction=desc",
            ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var orders = await response.Content.ReadFromJsonAsync(
                AlpacaBrokerageSerializerContext.Default.AlpacaOrderResponseArray,
                ct)
            .ConfigureAwait(false) ?? [];
        var ordersById = orders
            .Where(order => !string.IsNullOrWhiteSpace(order.Id))
            .ToDictionary(order => order.Id!, StringComparer.Ordinal);
        var fillActivities = await GetFillActivitiesAsync(
            watermark is { } acknowledgedWatermark ? acknowledgedWatermark - FillBackfillOverlap : null,
            ct).ConfigureAwait(false);
        foreach (var orderId in fillActivities
                     .Select(activity => activity.OrderId)
                     .Where(orderId => !string.IsNullOrWhiteSpace(orderId))
                     .Distinct(StringComparer.Ordinal))
        {
            if (ordersById.ContainsKey(orderId!))
                continue;

            using var orderResponse = await client.GetAsync(
                $"{BaseUrl}/v2/orders/{Uri.EscapeDataString(orderId!)}",
                ct).ConfigureAwait(false);
            orderResponse.EnsureSuccessStatusCode();
            var order = await orderResponse.Content.ReadFromJsonAsync(
                    AlpacaBrokerageSerializerContext.Default.AlpacaOrderResponse,
                    ct)
                .ConfigureAwait(false)
                ?? throw new InvalidDataException(
                    $"Alpaca reconciliation returned no order for fill activity order '{orderId}'.");
            if (string.IsNullOrWhiteSpace(order.Id))
                throw new InvalidDataException("Alpaca reconciliation returned an order without an id.");
            ordersById[order.Id] = order;
        }

        var reconciled = new List<AlpacaReconciliationReport>(fillActivities.Count + ordersById.Count);
        var ordersWithExactFills = new HashSet<string>(StringComparer.Ordinal);
        foreach (var activity in fillActivities)
        {
            var activityId = activity.Id ?? throw new InvalidDataException(
                "Alpaca FILL activity omitted its stable activity id.");
            var orderId = activity.OrderId ?? throw new InvalidDataException(
                $"Alpaca FILL activity '{activityId}' omitted its order id.");
            ordersById.TryGetValue(orderId, out var order);
            var cumulativeQuantity = ParseRequiredDecimal(activity.CumQty, "cum_qty", activityId);
            var executedQuantity = ParseNullableDecimal(activity.Qty);
            var leavesQuantity = ParseNullableDecimal(activity.LeavesQty);
            var reportType = string.Equals(activity.Type, "fill", StringComparison.OrdinalIgnoreCase) ||
                             leavesQuantity == 0m
                ? ExecutionReportType.Fill
                : ExecutionReportType.PartialFill;
            var status = reportType == ExecutionReportType.Fill
                ? OrderStatus.Filled
                : OrderStatus.PartiallyFilled;
            var fillPrice = ParseNullableDecimal(activity.Price) ?? throw new InvalidDataException(
                $"Alpaca FILL activity '{activityId}' omitted its execution price.");
            var timestamp = activity.TransactionTime ?? throw new InvalidDataException(
                $"Alpaca FILL activity '{activityId}' omitted its transaction time.");
            var symbol = activity.Symbol ?? order?.Symbol;
            if (string.IsNullOrWhiteSpace(symbol))
                throw new InvalidDataException($"Alpaca FILL activity '{activityId}' omitted its symbol.");

            ordersWithExactFills.Add(orderId);
            reconciled.Add(new AlpacaReconciliationReport(
                "rest-fill-activity",
                activityId,
                new ExecutionReport
                {
                    OrderId = orderId,
                    GatewayOrderId = orderId,
                    ClientOrderId = order?.ClientOrderId,
                    // After a restart the gateway no longer remembers its replacement attempts;
                    // the broker's own link keeps a successor's fill bound to the original order.
                    ReplacesOrderId = order?.Replaces,
                    Symbol = symbol,
                    Side = string.Equals(activity.Side ?? order?.Side, "sell", StringComparison.OrdinalIgnoreCase)
                        ? OrderSide.Sell
                        : OrderSide.Buy,
                    OrderQuantity = ParseNullableDecimal(order?.Qty) ??
                        (leavesQuantity is { } leaves ? cumulativeQuantity + leaves : cumulativeQuantity),
                    FilledQuantity = cumulativeQuantity,
                    LastFillQuantity = executedQuantity,
                    BrokerActivityId = activityId,
                    AssetClass = order?.AssetClass,
                    FillPrice = fillPrice,
                    OrderStatus = status,
                    ReportType = reportType,
                    Timestamp = timestamp,
                    Diagnostics = new ExecutionDiagnostics
                    {
                        BrokerStatus = activity.Type,
                        Category = "alpaca-rest-fill-reconciliation",
                        RecommendedAction = "Replayed exact Alpaca FILL activity after execution-stream reconnect."
                    }
                }));
        }

        var skippedPackageParents = 0;
        foreach (var order in ordersById.Values)
        {
            // A multi-leg parent names no instrument, so it has no single-instrument execution
            // report. Emitting one with an empty symbol is refused by the durable inbox, which
            // fails the whole reconciliation and keeps the execution stream unhealthy for every
            // other order. Its legs are separate broker orders and reconcile on their own.
            if (order.IsMultiLegParent)
            {
                skippedPackageParents++;
                continue;
            }

            var status = MapAlpacaStatus(order.Status);
            if (ordersWithExactFills.Contains(order.Id!) &&
                status is OrderStatus.Filled or OrderStatus.PartiallyFilled)
            {
                continue;
            }

            var timestamp = ResolveReconciliationTimestamp(order, status);
            var filledQuantity = ParseDecimal(order.FilledQty);
            var report = new ExecutionReport
            {
                OrderId = order.Id ?? throw new InvalidDataException(
                    "Alpaca reconciliation returned an order without an id."),
                GatewayOrderId = order.Id,
                ClientOrderId = order.ClientOrderId,
                ReplacesOrderId = order.Replaces,
                CandidateGatewayOrderId = order.ReplacedBy,
                HasOrderTerms = order.HasLimitPrice && order.HasStopPrice,
                OrderLimitPrice = ParseNullableDecimal(order.LimitPrice),
                OrderStopPrice = ParseNullableDecimal(order.StopPrice),
                Symbol = order.Symbol ?? string.Empty,
                Side = string.Equals(order.Side, "sell", StringComparison.OrdinalIgnoreCase)
                    ? OrderSide.Sell
                    : OrderSide.Buy,
                OrderQuantity = ParseDecimal(order.Qty),
                FilledQuantity = filledQuantity,
                FillPrice = ParseNullableDecimal(order.FilledAvgPrice),
                OrderStatus = status,
                ReportType = MapReconciliationReportType(status),
                Timestamp = timestamp,
                Diagnostics = new ExecutionDiagnostics
                {
                    BrokerStatus = order.Status,
                    Category = "alpaca-rest-reconciliation",
                    RecommendedAction = "Reconciled after execution-stream reconnect."
                }
            };
            var snapshotIdentity = FormattableString.Invariant(
                $"{order.Id}|{order.Status}|{filledQuantity:G29}|{timestamp:O}");
            reconciled.Add(new AlpacaReconciliationReport(
                "rest-order-snapshot",
                snapshotIdentity,
                report));
        }

        if (skippedPackageParents > 0)
        {
            _logger.LogWarning(
                "Alpaca reconciliation left {PackageParentCount} multi-leg parent order(s) unnormalized; they carry no instrument symbol and only their legs reconcile",
                skippedPackageParents);
        }

        return reconciled;
    }

    private static ExecutionReportType MapReconciliationReportType(OrderStatus status) => status switch
    {
        OrderStatus.Filled => ExecutionReportType.Fill,
        OrderStatus.PartiallyFilled => ExecutionReportType.PartialFill,
        OrderStatus.Cancelled => ExecutionReportType.Cancelled,
        OrderStatus.Expired => ExecutionReportType.Expired,
        OrderStatus.Rejected => ExecutionReportType.Rejected,
        _ => ExecutionReportType.New
    };

    private static DateTimeOffset ResolveReconciliationTimestamp(
        AlpacaOrderResponse order,
        OrderStatus status) => status switch
        {
            OrderStatus.Filled => order.FilledAt ?? order.UpdatedAt ?? order.CreatedAt ?? MissingTimestamp(),
            OrderStatus.Cancelled => order.CanceledAt ?? order.UpdatedAt ?? order.CreatedAt ?? MissingTimestamp(),
            OrderStatus.Expired => order.ExpiredAt ?? order.UpdatedAt ?? order.CreatedAt ?? MissingTimestamp(),
            OrderStatus.Rejected => order.FailedAt ?? order.UpdatedAt ?? order.CreatedAt ?? MissingTimestamp(),
            _ => order.UpdatedAt ?? order.CreatedAt ?? MissingTimestamp()
        };

    private static DateTimeOffset MissingTimestamp() => throw new InvalidDataException(
        "Alpaca reconciliation returned an order without a stable transition timestamp.");

    private static decimal ParseRequiredDecimal(string? value, string field, string activityId) =>
        ParseNullableDecimal(value) ?? throw new InvalidDataException(
            $"Alpaca FILL activity '{activityId}' omitted or malformed '{field}'.");

    private HttpClient CreateHttpClient()
    {
        var credentials = CurrentCredentials;
        if (!credentials.HasCredentials)
        {
            throw new InvalidOperationException(
                "Alpaca KeyId and SecretKey are required for brokerage. Configure credentials before calling Alpaca Trading API.");
        }

        var client = _httpClientFactory.CreateClient("AlpacaBrokerage");
        client.DefaultRequestHeaders.TryAddWithoutValidation("APCA-API-KEY-ID", credentials.KeyId);
        client.DefaultRequestHeaders.TryAddWithoutValidation("APCA-API-SECRET-KEY", credentials.SecretKey);
        return client;
    }

    private HttpClient CreateBrokerApiHttpClient()
    {
        var credentials = CurrentCredentials;
        if (!credentials.HasCredentials)
        {
            throw new InvalidOperationException(
                "Alpaca Broker API KeyId and SecretKey are required for fixed-income brokerage orders.");
        }

        var client = _httpClientFactory.CreateClient("AlpacaBrokerage");
        var token = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{credentials.KeyId}:{credentials.SecretKey}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        return client;
    }

    private async Task<IReadOnlyList<AlpacaAccountActivityResponse>> GetFillActivitiesAsync(
        DateTimeOffset? after,
        CancellationToken ct)
    {
        using var client = CreateHttpClient();
        var basePath = $"{BaseUrl}/v2/account/activities/FILL?direction=asc&page_size={AccountActivityPageSize}";
        if (after.HasValue)
        {
            basePath += $"&after={Uri.EscapeDataString(after.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))}";
        }

        var activities = new List<AlpacaAccountActivityResponse>();
        var observedPageTokens = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var path = pageToken is null
                ? basePath
                : $"{basePath}&page_token={Uri.EscapeDataString(pageToken)}";
            using var response = await client.GetAsync(path, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync(
                    AlpacaBrokerageSerializerContext.Default.AlpacaAccountActivityResponseArray,
                    ct)
                .ConfigureAwait(false) ?? [];
            activities.AddRange(page);
            if (page.Length < AccountActivityPageSize)
                return activities;

            var nextPageToken = page[^1].Id;
            if (string.IsNullOrWhiteSpace(nextPageToken))
            {
                throw new InvalidDataException(
                    "Alpaca FILL activity pagination returned a full page without a terminal activity id.");
            }
            if (!observedPageTokens.Add(nextPageToken))
            {
                throw new InvalidDataException(
                    "Alpaca FILL activity pagination repeated a page token before reaching a short page.");
            }

            pageToken = nextPageToken;
        }
    }

    private async Task<(IReadOnlyList<AlpacaAccountActivityResponse> Activities, int PageCount, int SourceRecordCount)> GetAccountActivitiesAsync(
        DateTimeOffset? after,
        DateTimeOffset? untilExclusive,
        CancellationToken ct)
    {
        using var client = CreateHttpClient();
        var basePath = $"{BaseUrl}/v2/account/activities?direction=desc&page_size={AccountActivityPageSize}";
        if (after.HasValue)
        {
            basePath += $"&after={Uri.EscapeDataString(after.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))}";
        }
        if (untilExclusive.HasValue)
        {
            basePath += $"&until={Uri.EscapeDataString(untilExclusive.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))}";
        }

        var activities = new List<AlpacaAccountActivityResponse>();
        var observedPageTokens = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        var pageCount = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var path = pageToken is null
                ? basePath
                : $"{basePath}&page_token={Uri.EscapeDataString(pageToken)}";
            using var response = await client.GetAsync(path, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
                throw new InvalidDataException("Alpaca returned an incomplete activity page.");

            var page = await response.Content.ReadFromJsonAsync(
                    AlpacaBrokerageSerializerContext.Default.AlpacaAccountActivityResponseArray,
                    ct)
                .ConfigureAwait(false) ?? throw new InvalidDataException("Alpaca activity pagination returned null instead of an activity array.");
            if (page.Length > AccountActivityPageSize || page.Any(static row => row is null))
                throw new InvalidDataException("Alpaca returned an invalid activity page.");
            ct.ThrowIfCancellationRequested();
            pageCount++;
            activities.AddRange(page);
            if (page.Length < AccountActivityPageSize)
            {
                return (activities, pageCount, activities.Count);
            }

            var nextPageToken = page[^1].Id;
            if (string.IsNullOrWhiteSpace(nextPageToken))
            {
                throw new InvalidDataException(
                    "Alpaca activity pagination returned a full page without a terminal activity id.");
            }

            if (!observedPageTokens.Add(nextPageToken))
            {
                throw new InvalidDataException(
                    "Alpaca activity pagination repeated a page token before reaching a short page.");
            }

            pageToken = nextPageToken;
        }
    }

    private static IReadOnlyList<AlpacaAccountActivityResponse> EnforceHalfOpenActivityWindow(
        IReadOnlyList<AlpacaAccountActivityResponse> activities,
        DateTimeOffset? since,
        DateTimeOffset untilExclusive)
    {
        var retained = new List<AlpacaAccountActivityResponse>(activities.Count);
        foreach (var activity in activities)
        {
            var occurredAt = ParseActivityTimestamp(activity);
            if ((!since.HasValue || occurredAt >= since.Value) && occurredAt < untilExclusive)
            {
                retained.Add(activity);
            }
        }

        return retained;
    }

    private static AlpacaOrderPayload BuildOrderPayload(OrderRequest request)
    {
        var payload = new AlpacaOrderPayload
        {
            Symbol = request.Legs is { Count: > 0 } ? null : request.Symbol,
            Qty = request.Quantity.ToString("G", CultureInfo.InvariantCulture),
            Side = request.Side == OrderSide.Buy ? "buy" : "sell",
            Type = MapOrderType(request.Type),
            TimeInForce = MapTimeInForce(request),
            LimitPrice = FormatDecimal(request.LimitPrice),
            StopPrice = FormatDecimal(request.StopPrice),
            ClientOrderId = request.ClientOrderId,
            ExtendedHours = request.SessionIntent is { } sessionIntent
                ? sessionIntent == OrderSessionIntent.ExtendedHours
                : ReadMetadataBool(request.Metadata, "extended_hours", "extendedHours", "alpaca:extended_hours"),
        };

        if (ReadMetadataString(request.Metadata, out var orderClass, "order_class", "orderClass", "alpaca:order_class"))
        {
            payload.OrderClass = NormalizeOrderClass(orderClass);
        }

        if (request.Legs is { Count: > 0 } legs)
        {
            payload.OrderClass = "mleg";
            payload.Legs = legs.Select(MapOrderLeg).ToArray();
        }

        if (ReadMetadataString(request.Metadata, out var assetClass, "asset_class", "assetClass", "alpaca:asset_class"))
        {
            payload.AssetClass = NormalizeAssetClass(assetClass);
        }
        else if (LooksLikeOptionSymbol(request.Symbol))
        {
            payload.AssetClass = AlpacaAssetClassCodes.UsOption;
        }

        var notional = ReadMetadataDecimal(request.Metadata, "notional", "alpaca:notional")
            ?? (ReadMetadataBool(request.Metadata, "notional", "alpaca:notional") == true ? request.Quantity : null);
        if (notional.HasValue)
        {
            payload.Notional = FormatDecimal(notional);
            payload.Qty = null;
        }

        if (request.PositionIntent.HasValue)
        {
            payload.PositionIntent = MapPositionIntent(request.PositionIntent.Value);
        }
        else if (ReadMetadataString(request.Metadata, out var positionIntent, "position_intent", "positionIntent", "alpaca:position_intent"))
        {
            payload.PositionIntent = NormalizePositionIntent(positionIntent);
        }

        var takeProfitLimit = ReadMetadataDecimal(request.Metadata, "take_profit.limit_price", "take_profit_limit_price", "alpaca:take_profit_limit_price");
        if (takeProfitLimit.HasValue)
        {
            payload.TakeProfit = new AlpacaTakeProfitPayload
            {
                LimitPrice = FormatDecimal(takeProfitLimit),
            };
        }

        var stopLossStop = ReadMetadataDecimal(request.Metadata, "stop_loss.stop_price", "stop_loss_stop_price", "alpaca:stop_loss_stop_price");
        var stopLossLimit = ReadMetadataDecimal(request.Metadata, "stop_loss.limit_price", "stop_loss_limit_price", "alpaca:stop_loss_limit_price");
        if (stopLossStop.HasValue || stopLossLimit.HasValue)
        {
            payload.StopLoss = new AlpacaStopLossPayload
            {
                StopPrice = FormatDecimal(stopLossStop),
                LimitPrice = FormatDecimal(stopLossLimit),
            };
        }

        payload.TrailPrice = FormatDecimal(request.TrailPrice)
            ?? FormatDecimal(ReadMetadataDecimal(request.Metadata, "trail_price", "trailPrice", "alpaca:trail_price"));
        payload.TrailPercent = FormatDecimal(request.TrailPercent)
            ?? FormatDecimal(ReadMetadataDecimal(request.Metadata, "trail_percent", "trailPercent", "alpaca:trail_percent"));

        return payload;
    }

    private static void ValidateOrderPayload(OrderRequest request, AlpacaOrderPayload payload)
    {
        if (request.Type is OrderType.TrailingStop)
        {
            var hasTrailPrice = !string.IsNullOrWhiteSpace(payload.TrailPrice);
            var hasTrailPercent = !string.IsNullOrWhiteSpace(payload.TrailPercent);
            if (hasTrailPrice == hasTrailPercent)
            {
                throw new NotSupportedException("Alpaca trailing stop orders require exactly one of TrailPrice or TrailPercent.");
            }

            if (!string.IsNullOrWhiteSpace(payload.OrderClass) && payload.OrderClass != "simple")
            {
                throw new NotSupportedException("Alpaca currently supports trailing stops only as simple orders.");
            }
        }

        if (IsFixedIncomeAssetClass(payload.AssetClass))
        {
            if (request.Type is not (OrderType.Market or OrderType.Limit))
            {
                throw new NotSupportedException("Alpaca fixed-income orders support only market and limit orders.");
            }

            if (payload.TimeInForce != "day")
            {
                throw new NotSupportedException("Alpaca fixed-income orders require day time in force.");
            }

            if (request.Quantity < 1000m || request.Quantity > 1_000_000m || request.Quantity % 1000m != 0m)
            {
                throw new NotSupportedException("Alpaca fixed-income order quantity must be full face-value denominations from 1000 through 1000000.");
            }

            if (!ReadMetadataString(request.Metadata, out _, "broker_account_id", "brokerAccountId", "account_id", "accountId", "alpaca:broker_account_id"))
            {
                throw new NotSupportedException("Alpaca fixed-income orders require Broker API account id metadata: broker_account_id.");
            }

            payload.Notional = null;
            payload.Qty = request.Quantity.ToString("G", CultureInfo.InvariantCulture);
            payload.ExtendedHours = null;
        }

        if (IsOptionsOrder(payload))
        {
            if (payload.OrderClass == "mleg")
            {
                if (request.Type is not (OrderType.Market or OrderType.Limit))
                {
                    throw new NotSupportedException("Alpaca multi-leg options orders support only market and limit orders.");
                }

                if (payload.Legs is null || payload.Legs.Length is < 2 or > 4)
                {
                    throw new NotSupportedException("Alpaca multi-leg options orders require two to four legs.");
                }

                ValidateMlegRatioQuantities(payload.Legs);
            }
            else if (request.Type is not (OrderType.Market or OrderType.Limit or OrderType.StopMarket or OrderType.StopLimit))
            {
                throw new NotSupportedException("Alpaca single-leg options orders support market, limit, stop, and stop-limit orders.");
            }

            if (payload.TimeInForce is not ("day" or "gtc"))
            {
                throw new NotSupportedException("Alpaca options orders require day or gtc time in force.");
            }

            if (payload.ExtendedHours == true)
            {
                throw new NotSupportedException("Alpaca options orders do not support extended-hours execution.");
            }

            if (payload.Notional is not null)
            {
                throw new NotSupportedException("Alpaca options orders do not support notional sizing.");
            }

            if (request.Quantity <= 0m || request.Quantity != decimal.Truncate(request.Quantity))
            {
                throw new NotSupportedException("Alpaca options order quantity must be a positive whole number.");
            }
        }

        if (payload.ExtendedHours == true)
        {
            if (request.Type is not OrderType.Limit)
            {
                throw new NotSupportedException("Alpaca extended-hours orders must be limit orders.");
            }

            if (request.TimeInForce is not (TimeInForce.Day or TimeInForce.GoodTilCancelled))
            {
                throw new NotSupportedException("Alpaca extended-hours orders require Day or GoodTilCancelled time in force.");
            }
        }

        if (string.IsNullOrWhiteSpace(payload.OrderClass) || payload.OrderClass == "simple")
        {
            return;
        }

        if (payload.ExtendedHours == true)
        {
            throw new NotSupportedException("Alpaca advanced order classes do not support extended-hours execution.");
        }

        if (payload.OrderClass is "bracket" or "oco")
        {
            if (payload.TakeProfit?.LimitPrice is null || payload.StopLoss?.StopPrice is null)
            {
                throw new NotSupportedException($"Alpaca {payload.OrderClass} orders require take_profit.limit_price and stop_loss.stop_price.");
            }
        }

        if (payload.OrderClass == "oco" && request.Type is not OrderType.Limit)
        {
            throw new NotSupportedException("Alpaca OCO orders must be submitted as limit orders.");
        }

        if (payload.OrderClass == "oto" && payload.TakeProfit is null && payload.StopLoss is null)
        {
            throw new NotSupportedException("Alpaca OTO orders require a take_profit or stop_loss leg.");
        }
    }

    private static string MapOrderType(OrderType type) => type switch
    {
        OrderType.Market => "market",
        OrderType.Limit => "limit",
        OrderType.StopMarket => "stop",
        OrderType.StopLimit => "stop_limit",
        OrderType.MarketOnOpen or OrderType.MarketOnClose => "market",
        OrderType.LimitOnOpen or OrderType.LimitOnClose => "limit",
        OrderType.TrailingStop => "trailing_stop",
        _ => throw new NotSupportedException($"Alpaca order mapping does not support {type}.")
    };

    private static string MapTimeInForce(OrderRequest request) => request.Type switch
    {
        OrderType.MarketOnOpen or OrderType.LimitOnOpen => "opg",
        OrderType.MarketOnClose or OrderType.LimitOnClose => "cls",
        _ => request.TimeInForce switch
        {
            TimeInForce.Day => "day",
            TimeInForce.GoodTilCancelled => "gtc",
            TimeInForce.ImmediateOrCancel => "ioc",
            TimeInForce.FillOrKill => "fok",
            _ => "day"
        }
    };

    private static string NormalizeOrderClass(string orderClass) => orderClass.Trim().ToLowerInvariant() switch
    {
        "simple" or "bracket" or "oco" or "oto" => orderClass.Trim().ToLowerInvariant(),
        "mleg" => "mleg",
        _ => throw new NotSupportedException($"Alpaca order_class '{orderClass}' is not supported.")
    };

    // Codes and aliases live in ProviderAssetClassCodeCatalog; an unknown spelling passes
    // through trimmed and lower-cased so Alpaca sees (and refuses) what was submitted.
    internal static string NormalizeAssetClass(string assetClass)
        => ProviderAssetClassCodeCatalog.NormalizeInput(ProviderAssetClassCodeProviders.Alpaca, assetClass);

    private static AlpacaOrderLegPayload MapOrderLeg(OrderLeg leg)
    {
        ArgumentNullException.ThrowIfNull(leg);
        if (string.IsNullOrWhiteSpace(leg.Symbol))
            throw new NotSupportedException("Alpaca option legs require a symbol.");

        if (leg.RatioQuantity <= 0m || leg.RatioQuantity != decimal.Truncate(leg.RatioQuantity))
            throw new NotSupportedException("Alpaca option leg ratio quantities must be positive whole numbers.");

        return new AlpacaOrderLegPayload
        {
            Symbol = leg.Symbol,
            RatioQty = FormatDecimal(leg.RatioQuantity),
            Side = leg.Side == OrderSide.Buy ? "buy" : "sell",
            PositionIntent = leg.PositionIntent.HasValue
                ? MapPositionIntent(leg.PositionIntent.Value)
                : null,
        };
    }

    private static string MapPositionIntent(PositionIntent positionIntent) => positionIntent switch
    {
        PositionIntent.BuyToOpen => "buy_to_open",
        PositionIntent.BuyToClose => "buy_to_close",
        PositionIntent.SellToOpen => "sell_to_open",
        PositionIntent.SellToClose => "sell_to_close",
        _ => throw new NotSupportedException($"Unsupported Alpaca position intent {positionIntent}.")
    };

    private static string NormalizePositionIntent(string positionIntent) => positionIntent.Trim().ToLowerInvariant() switch
    {
        "buy_to_open" or "buytoopen" => "buy_to_open",
        "buy_to_close" or "buytoclose" => "buy_to_close",
        "sell_to_open" or "selltoopen" => "sell_to_open",
        "sell_to_close" or "selltoclose" => "sell_to_close",
        _ => throw new NotSupportedException($"Alpaca position_intent '{positionIntent}' is not supported.")
    };

    private static bool LooksLikeOptionSymbol(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return false;

        var trimmed = symbol.Trim();
        return trimmed.Length >= 15 &&
               (trimmed.Contains("C", StringComparison.Ordinal) || trimmed.Contains("P", StringComparison.Ordinal)) &&
               trimmed.Any(char.IsDigit);
    }

    // An ordinal match on the normalized payload code, not on caller input.
    internal static bool IsFixedIncomeAssetClass(string? assetClass) =>
        ProviderAssetClassCodeCatalog.TryResolveExact(ProviderAssetClassCodeProviders.Alpaca, assetClass, out var code)
        && code.HasTrait(ProviderAssetClassCodeTraits.FaceValueFixedIncome);

    private static bool IsOptionsOrder(AlpacaOrderPayload payload) =>
        payload.OrderClass == "mleg" || payload.AssetClass == AlpacaAssetClassCodes.UsOption;

    private OrderEndpoint ResolveOrderEndpoint(OrderRequest request, AlpacaOrderPayload payload)
    {
        if (!IsFixedIncomeAssetClass(payload.AssetClass))
        {
            return new OrderEndpoint($"{BaseUrl}/v2/orders", RequiresBrokerApi: false);
        }

        if (!ReadMetadataString(request.Metadata, out var accountId, "broker_account_id", "brokerAccountId", "account_id", "accountId", "alpaca:broker_account_id"))
        {
            throw new NotSupportedException("Alpaca fixed-income orders require Broker API account id metadata: broker_account_id.");
        }

        var brokerBaseUrl = CurrentCredentials.UseSandbox ? BrokerApiSandboxBaseUrl : BrokerApiLiveBaseUrl;
        return new OrderEndpoint(
            $"{brokerBaseUrl}/v1/trading/accounts/{Uri.EscapeDataString(accountId)}/orders",
            RequiresBrokerApi: true);
    }

    private static void ValidateMlegRatioQuantities(IReadOnlyList<AlpacaOrderLegPayload> legs)
    {
        var values = legs
            .Select(static leg => decimal.TryParse(leg.RatioQty, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0m)
            .ToArray();

        if (values.Any(static value => value <= 0m || value != decimal.Truncate(value)))
            throw new NotSupportedException("Alpaca multi-leg option ratios must be positive whole numbers.");

        var gcd = values.Select(static value => (long)value).Aggregate(GreatestCommonDivisor);
        if (gcd > 1)
            throw new NotSupportedException("Alpaca multi-leg option ratios must be simplified so their greatest common divisor is 1.");
    }

    private static long GreatestCommonDivisor(long left, long right)
    {
        left = Math.Abs(left);
        right = Math.Abs(right);
        while (right != 0)
        {
            var temp = right;
            right = left % right;
            left = temp;
        }

        return left;
    }

    private sealed record OrderEndpoint(string Url, bool RequiresBrokerApi);

    private static string? FormatDecimal(decimal? value) =>
        value?.ToString("G", CultureInfo.InvariantCulture);

    /// <summary>
    /// Maps an Alpaca order status. Every status Alpaca documents has an explicit arm, so the
    /// default arm is reached only by a status Meridian has not modelled. That arm keeps the order
    /// working (PendingNew), which is the safe reading for a kill-switch sweep and for exposure, but
    /// it is logged once per status value instead of being absorbed silently.
    /// <para>
    /// Statuses for orders that are still open at Alpaca but will not trade right now
    /// (<c>done_for_day</c>, <c>stopped</c>, <c>suspended</c>, <c>calculated</c>) map to Accepted:
    /// they remain cancellable working orders, and a cumulative fill on them reads as a partial fill.
    /// <c>replaced</c> stays PendingNew because the modification and recovery flows read the raw
    /// status and resolve the replacement chain themselves; <c>held</c> is a bracket leg waiting on
    /// its parent.
    /// </para>
    /// </summary>
    private static OrderStatus MapAlpacaStatus(string? status) => status switch
    {
        "new" => OrderStatus.Accepted,
        "accepted" => OrderStatus.Accepted,
        "accepted_for_bidding" => OrderStatus.Accepted,
        "pending_new" => OrderStatus.PendingNew,
        "held" => OrderStatus.PendingNew,
        "replaced" => OrderStatus.PendingNew,
        "pending_replace" => OrderStatus.Accepted,
        "partially_filled" => OrderStatus.PartiallyFilled,
        "filled" => OrderStatus.Filled,
        "done_for_day" => OrderStatus.Accepted,
        "stopped" => OrderStatus.Accepted,
        "suspended" => OrderStatus.Accepted,
        "calculated" => OrderStatus.Accepted,
        "pending_cancel" => OrderStatus.PendingCancel,
        "canceled" => OrderStatus.Cancelled,
        "expired" => OrderStatus.Expired,
        "rejected" => OrderStatus.Rejected,
        _ => MapUnrecognisedAlpacaStatus(status)
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> s_unrecognisedAlpacaStatuses =
        new(StringComparer.Ordinal);

    /// <summary>Statuses the mapper has had to treat as working because it does not model them.</summary>
    internal static IReadOnlyCollection<string> UnrecognisedAlpacaStatusesSeen => s_unrecognisedAlpacaStatuses.Keys.ToArray();

    private static OrderStatus MapUnrecognisedAlpacaStatus(string? status)
    {
        var key = status ?? "<null>";
        // Bounded: one entry per distinct value, and Alpaca's status vocabulary is small.
        if (s_unrecognisedAlpacaStatuses.Count < 64 && s_unrecognisedAlpacaStatuses.TryAdd(key, 0))
        {
            Meridian.Core.Logging.LoggingSetup.ForContext("AlpacaOrderStatus").Warning(
                "Alpaca reported order status {AlpacaStatus}, which Meridian does not model; the order is treated as working until a recognised status arrives",
                key);
        }

        return OrderStatus.PendingNew;
    }

    private static OrderType ParseOrderType(string? type) => type switch
    {
        "market" => OrderType.Market,
        "limit" => OrderType.Limit,
        "stop" => OrderType.StopMarket,
        "stop_limit" => OrderType.StopLimit,
        _ => OrderType.Market
    };

    private static decimal ParseDecimal(string? value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var result) ? result : 0m;

    private static decimal? ParseNullableDecimal(string? value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var result) ? result : null;

    private static void ValidateStatementActivityAmounts(AlpacaAccountActivityResponse activity)
    {
        var code = activity.ActivityType?.Trim().ToUpperInvariant() ?? "UNKNOWN";
        var (_, subtype) = MapActivityType(code, activity.Description);
        var isFill = subtype == BrokerageActivitySubtype.TradeFill;
        var requiresCash = subtype is BrokerageActivitySubtype.CashDeposit or BrokerageActivitySubtype.CashWithdrawal
            or BrokerageActivitySubtype.Fee or BrokerageActivitySubtype.CryptoFee
            or BrokerageActivitySubtype.PassThroughCharge or BrokerageActivitySubtype.PassThroughRebate
            or BrokerageActivitySubtype.CreditInterest or BrokerageActivitySubtype.MarginInterest
            or BrokerageActivitySubtype.BorrowFee or BrokerageActivitySubtype.BorrowRebate
            or BrokerageActivitySubtype.CashDividend or BrokerageActivitySubtype.CapitalGainDistribution
            or BrokerageActivitySubtype.ReturnOfCapital or BrokerageActivitySubtype.DividendWithholding
            or BrokerageActivitySubtype.CashTransfer or BrokerageActivitySubtype.AcatsCash
            or BrokerageActivitySubtype.CashJournal or BrokerageActivitySubtype.TaxWithholding;

        Validate(activity.Qty, "qty", isFill);
        Validate(activity.Price ?? activity.PerShareAmount, "price", isFill);
        Validate(activity.NetAmount, "net_amount", requiresCash || subtype == BrokerageActivitySubtype.Other);
        Validate(activity.Commission, "commission", required: false);
        // Validate both supplied fields even when price takes precedence over per_share_amount.
        Validate(activity.PerShareAmount, "per_share_amount", required: false);

        static void Validate(string? value, string field, bool required)
        {
            if ((required || value is not null) && !ParseNullableDecimal(value).HasValue)
                throw new InvalidDataException($"Alpaca statement activity has missing or malformed '{field}' evidence.");
        }
    }

    private static IReadOnlyList<string> BuildAccountRestrictions(AccountInfo account)
    {
        var restrictions = new List<string>();
        if (account.TradingBlocked == true)
            restrictions.Add("Trading blocked");
        if (account.TransfersBlocked)
            restrictions.Add("Transfers blocked");
        if (account.AccountBlocked)
            restrictions.Add("Account blocked");
        if (!string.Equals(account.Status, "active", StringComparison.OrdinalIgnoreCase))
            restrictions.Add($"Account status: {account.Status}");
        return restrictions.AsReadOnly();
    }

    private static string BuildActivityId(AlpacaAccountActivityResponse activity)
    {
        if (!string.IsNullOrWhiteSpace(activity.Id))
            return activity.Id;

        return FormattableString.Invariant(
            $"alpaca:{activity.ActivityType ?? "unknown"}:{ParseActivityTimestamp(activity):O}:{activity.OrderId}:{activity.Symbol}:{activity.NetAmount}:{activity.Qty}:{activity.Price}:{activity.Description}");
    }

    private static BrokerageActivityEventDto BuildCanonicalActivityEvent(
        AlpacaAccountActivityResponse activity,
        string? verifiedAccountCurrency)
    {
        var providerCode = activity.ActivityType?.Trim().ToUpperInvariant() ?? "UNKNOWN";
        var (category, subtype) = MapActivityType(providerCode, activity.Description);
        var option = category == BrokerageActivityCategory.OptionLifecycle
            ? BuildOptionLifecycle(activity.Symbol, subtype)
            : null;
        // Trading API fills omit currency. Only the account already verified for this request
        // can establish their USD denomination; non-fill activity still needs its own currency.
        var usesAccountCurrency = string.IsNullOrWhiteSpace(activity.Currency)
            && category == BrokerageActivityCategory.Trade
            && subtype == BrokerageActivitySubtype.TradeFill
            && string.Equals(verifiedAccountCurrency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase);

        return new BrokerageActivityEventDto(
            EventId: BuildActivityId(activity),
            ProviderCode: providerCode,
            Category: category,
            Subtype: subtype,
            EffectiveAt: ParseActivityTimestamp(activity),
            Currency: usesAccountCurrency ? verifiedAccountCurrency!.Trim().ToUpperInvariant() : activity.Currency ?? string.Empty,
            NetAmount: ParseDecimal(activity.NetAmount),
            Symbol: activity.Symbol,
            Quantity: ParseSignedActivityQuantity(activity),
            Price: ParseNullableDecimal(activity.Price ?? activity.PerShareAmount),
            OrderId: activity.OrderId,
            RelatedEventId: activity.TradeId,
            Description: activity.Description,
            Option: option,
            Metadata: BuildActivityMetadata(activity, providerCode, usesAccountCurrency));
    }

    private static decimal? ParseSignedActivityQuantity(AlpacaAccountActivityResponse activity)
    {
        var quantity = ParseNullableDecimal(activity.Qty);
        if (!quantity.HasValue)
            return null;

        // Corporate-action removals and other non-trade movements report signed quantities
        // without a buy/sell side. Taking their absolute value would turn a merger removal
        // into an allocation and prevent reconciliation against the announced exchange ratio.
        var providerCode = activity.ActivityType?.Trim().ToUpperInvariant() ?? "UNKNOWN";
        var (category, _) = MapActivityType(providerCode, activity.Description);
        if (category != BrokerageActivityCategory.Trade)
            return quantity;

        return string.Equals(activity.Side, "sell", StringComparison.OrdinalIgnoreCase)
            ? -Math.Abs(quantity.Value)
            : Math.Abs(quantity.Value);
    }

    private static IReadOnlyDictionary<string, string> BuildActivityMetadata(
        AlpacaAccountActivityResponse activity,
        string providerCode,
        bool usesAccountCurrency)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["sourceAuthority"] = "ProviderReported",
            ["providerActivityCode"] = providerCode
        };
        metadata["timestampPrecision"] = !activity.TransactionTime.HasValue ? "day" : "instant";
        if (usesAccountCurrency)
            metadata["currencySource"] = "VerifiedAccount";
        if (!string.IsNullOrWhiteSpace(activity.Side))
            metadata["side"] = activity.Side;
        if (!string.IsNullOrWhiteSpace(activity.Commission))
            metadata["commission"] = activity.Commission;
        if (!string.IsNullOrWhiteSpace(activity.Exchange))
            metadata["exchange"] = activity.Exchange;
        return metadata;
    }

    private static (BrokerageActivityCategory Category, BrokerageActivitySubtype Subtype) MapActivityType(
        string providerCode,
        string? description)
    {
        return providerCode switch
        {
            "FILL" or "TRADE" => (BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeFill),
            "COR" or "TRADE_CORRECTION" => (BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeCorrection),
            "BUST" or "TRADE_BUST" => (BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeBust),
            "CSD" => (BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit),
            "CSW" => (BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashWithdrawal),
            "FEE" or "DIVFEE" => (BrokerageActivityCategory.Fee, BrokerageActivitySubtype.Fee),
            "CFEE" => (BrokerageActivityCategory.Fee, BrokerageActivitySubtype.CryptoFee),
            "PTC" => (BrokerageActivityCategory.Fee, BrokerageActivitySubtype.PassThroughCharge),
            "PTR" => (BrokerageActivityCategory.Fee, BrokerageActivitySubtype.PassThroughRebate),
            "INT" => MapInterestActivity(description),
            "DIV" or "DIVFT" => (BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.CashDividend),
            "DIVSTOCK" => (BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.StockDividend),
            "DIVCGL" or "DIVCGS" => (BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.CapitalGainDistribution),
            "DIVROC" => (BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.ReturnOfCapital),
            "DIVNRA" or "DIVTW" or "DIVTXEX" => (BrokerageActivityCategory.Tax, BrokerageActivitySubtype.DividendWithholding),
            "ACATC" => (BrokerageActivityCategory.Transfer, BrokerageActivitySubtype.AcatsCash),
            "ACATS" => (BrokerageActivityCategory.Transfer, BrokerageActivitySubtype.AcatsSecurity),
            "TRANS" => (BrokerageActivityCategory.Transfer, BrokerageActivitySubtype.CashTransfer),
            "JNL" or "JNLC" => (BrokerageActivityCategory.Journal, BrokerageActivitySubtype.CashJournal),
            "JNLS" or "FOPT" => (BrokerageActivityCategory.Journal, BrokerageActivitySubtype.SecurityJournal),
            "OPASN" => (BrokerageActivityCategory.OptionLifecycle, BrokerageActivitySubtype.OptionAssignment),
            "OPXRC" => (BrokerageActivityCategory.OptionLifecycle, BrokerageActivitySubtype.OptionExercise),
            "OPEXP" => (BrokerageActivityCategory.OptionLifecycle, BrokerageActivitySubtype.OptionExpiration),
            "SSP" => (BrokerageActivityCategory.CorporateAction, BrokerageActivitySubtype.StockSplit),
            "SSO" or "SPIN" => (BrokerageActivityCategory.CorporateAction, BrokerageActivitySubtype.Spinoff),
            "MA" => (BrokerageActivityCategory.CorporateAction, BrokerageActivitySubtype.Merger),
            "NC" or "SC" => (BrokerageActivityCategory.CorporateAction, BrokerageActivitySubtype.SymbolChange),
            "REORG" => (BrokerageActivityCategory.CorporateAction, BrokerageActivitySubtype.Reorganization),
            "HTB" or "BORROW_FEE" => (BrokerageActivityCategory.Borrow, BrokerageActivitySubtype.BorrowFee),
            "BORROW_REBATE" => (BrokerageActivityCategory.Borrow, BrokerageActivitySubtype.BorrowRebate),
            "TAX" or "TAX_WITHHOLDING" => (BrokerageActivityCategory.Tax, BrokerageActivitySubtype.TaxWithholding),
            _ => (BrokerageActivityCategory.Other, BrokerageActivitySubtype.Other)
        };
    }

    private static (BrokerageActivityCategory Category, BrokerageActivitySubtype Subtype) MapInterestActivity(
        string? description)
    {
        if (description?.Contains("borrow", StringComparison.OrdinalIgnoreCase) == true ||
            description?.Contains("short", StringComparison.OrdinalIgnoreCase) == true)
        {
            return (BrokerageActivityCategory.Borrow, BrokerageActivitySubtype.BorrowFee);
        }

        if (description?.Contains("margin", StringComparison.OrdinalIgnoreCase) == true)
        {
            return (BrokerageActivityCategory.Interest, BrokerageActivitySubtype.MarginInterest);
        }

        return (BrokerageActivityCategory.Interest, BrokerageActivitySubtype.CreditInterest);
    }

    private static BrokerageOptionLifecycleSnapshotDto BuildOptionLifecycle(
        string? contractId,
        BrokerageActivitySubtype subtype)
    {
        var lifecycleAction = subtype switch
        {
            BrokerageActivitySubtype.OptionAssignment => "Assignment",
            BrokerageActivitySubtype.OptionExercise => "Exercise",
            BrokerageActivitySubtype.OptionExpiration => "Expiration",
            _ => "Other"
        };

        if (string.IsNullOrWhiteSpace(contractId) || contractId.Length <= 15)
        {
            return new BrokerageOptionLifecycleSnapshotDto(
                ContractId: contractId ?? string.Empty,
                UnderlyingSymbol: null,
                OptionType: null,
                StrikePrice: null,
                ExpirationDate: null,
                ContractMultiplier: 100m,
                LifecycleAction: lifecycleAction);
        }

        var suffix = contractId[^15..];
        var underlying = contractId[..^15].Trim();
        var expiration = DateOnly.TryParseExact(
            suffix[..6],
            "yyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsedExpiration)
            ? parsedExpiration
            : (DateOnly?)null;
        var optionType = suffix[6] switch
        {
            'C' => "Call",
            'P' => "Put",
            _ => null
        };
        var strikePrice = decimal.TryParse(
            suffix[7..],
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var parsedStrike)
            ? parsedStrike / 1_000m
            : (decimal?)null;

        return new BrokerageOptionLifecycleSnapshotDto(
            ContractId: contractId,
            UnderlyingSymbol: string.IsNullOrWhiteSpace(underlying) ? null : underlying,
            OptionType: optionType,
            StrikePrice: strikePrice,
            ExpirationDate: expiration,
            ContractMultiplier: 100m,
            LifecycleAction: lifecycleAction);
    }

    private static DateTimeOffset ParseActivityTimestamp(AlpacaAccountActivityResponse activity)
    {
        if (activity.TransactionTime is { } timestamp && timestamp != DateTimeOffset.MinValue)
            return timestamp;
        if (activity.TransactionTime is null && activity.Date is { } date && date != DateOnly.MinValue)
            return new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        throw new InvalidDataException("Alpaca activity has no valid source timestamp or effective date.");
    }

    private static bool ReadMetadataString(
        IReadOnlyDictionary<string, string>? metadata,
        out string value,
        params string[] keys)
    {
        value = string.Empty;
        if (metadata is null)
            return false;

        foreach (var key in keys)
        {
            if (metadata.TryGetValue(key, out var directValue) &&
                !string.IsNullOrWhiteSpace(directValue))
            {
                value = directValue;
                return true;
            }

            foreach (var kvp in metadata)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    value = kvp.Value;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool? ReadMetadataBool(
        IReadOnlyDictionary<string, string>? metadata,
        params string[] keys)
    {
        if (!ReadMetadataString(metadata, out var value, keys))
            return null;

        var normalized = value.Trim().ToLowerInvariant();
        return bool.TryParse(normalized, out var parsed)
            ? parsed
            : normalized is "1" or "yes" or "y";
    }

    private static decimal? ReadMetadataDecimal(
        IReadOnlyDictionary<string, string>? metadata,
        params string[] keys)
    {
        if (!ReadMetadataString(metadata, out var value, keys))
            return null;

        return decimal.TryParse(
            value,
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? parsed
            : null;
    }

    // ── JSON DTOs (ADR-014: source generators) ─────────────────────────

    internal sealed class AlpacaOrderPayload
    {
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }
        [JsonPropertyName("qty")] public string? Qty { get; set; }
        /// <summary>Dollar-amount order size used for fixed income instruments.</summary>
        [JsonPropertyName("notional")] public string? Notional { get; set; }
        [JsonPropertyName("side")] public string? Side { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("time_in_force")] public string? TimeInForce { get; set; }
        [JsonPropertyName("limit_price")] public string? LimitPrice { get; set; }
        [JsonPropertyName("stop_price")] public string? StopPrice { get; set; }
        [JsonPropertyName("client_order_id")] public string? ClientOrderId { get; set; }
        [JsonPropertyName("extended_hours")] public bool? ExtendedHours { get; set; }
        [JsonPropertyName("order_class")] public string? OrderClass { get; set; }
        [JsonPropertyName("legs")] public AlpacaOrderLegPayload[]? Legs { get; set; }
        [JsonPropertyName("take_profit")] public AlpacaTakeProfitPayload? TakeProfit { get; set; }
        [JsonPropertyName("stop_loss")] public AlpacaStopLossPayload? StopLoss { get; set; }
        [JsonPropertyName("trail_price")] public string? TrailPrice { get; set; }
        [JsonPropertyName("trail_percent")] public string? TrailPercent { get; set; }
        [JsonPropertyName("position_intent")] public string? PositionIntent { get; set; }
        /// <summary>Explicit asset class hint used for treasury/bond routing (e.g., "us_treasury").</summary>
        [JsonPropertyName("asset_class")] public string? AssetClass { get; set; }
    }

    internal sealed class AlpacaOrderModifyPayload
    {
        [JsonPropertyName("qty")] public string? Qty { get; set; }
        [JsonPropertyName("limit_price")] public string? LimitPrice { get; set; }
        [JsonPropertyName("stop_price")] public string? StopPrice { get; set; }
        [JsonPropertyName("trail")] public string? Trail { get; set; }
    }

    internal sealed class AlpacaTakeProfitPayload
    {
        [JsonPropertyName("limit_price")] public string? LimitPrice { get; set; }
    }

    internal sealed class AlpacaStopLossPayload
    {
        [JsonPropertyName("stop_price")] public string? StopPrice { get; set; }
        [JsonPropertyName("limit_price")] public string? LimitPrice { get; set; }
    }

    internal sealed class AlpacaOrderLegPayload
    {
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }
        [JsonPropertyName("ratio_qty")] public string? RatioQty { get; set; }
        [JsonPropertyName("side")] public string? Side { get; set; }
        [JsonPropertyName("position_intent")] public string? PositionIntent { get; set; }
    }

    internal sealed class AlpacaOrderResponse
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("client_order_id")] public string? ClientOrderId { get; set; }
        [JsonPropertyName("replaces")] public string? Replaces { get; set; }
        [JsonPropertyName("replaced_by")] public string? ReplacedBy { get; set; }
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }
        [JsonPropertyName("side")] public string? Side { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("qty")] public string? Qty { get; set; }
        [JsonPropertyName("filled_qty")] public string? FilledQty { get; set; }
        [JsonPropertyName("filled_avg_price")] public string? FilledAvgPrice { get; set; }
        private string? _limitPrice;
        private string? _stopPrice;
        [JsonIgnore] public bool HasLimitPrice { get; private set; }
        [JsonIgnore] public bool HasStopPrice { get; private set; }
        [JsonPropertyName("limit_price")]
        public string? LimitPrice
        {
            get => _limitPrice;
            set { _limitPrice = value; HasLimitPrice = true; }
        }
        [JsonPropertyName("stop_price")]
        public string? StopPrice
        {
            get => _stopPrice;
            set { _stopPrice = value; HasStopPrice = true; }
        }
        [JsonPropertyName("trail_price")] public string? TrailPrice { get; set; }
        [JsonPropertyName("trail_percent")] public string? TrailPercent { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
        [JsonPropertyName("updated_at")] public DateTimeOffset? UpdatedAt { get; set; }
        [JsonPropertyName("filled_at")] public DateTimeOffset? FilledAt { get; set; }
        [JsonPropertyName("canceled_at")] public DateTimeOffset? CanceledAt { get; set; }
        [JsonPropertyName("expired_at")] public DateTimeOffset? ExpiredAt { get; set; }
        [JsonPropertyName("failed_at")] public DateTimeOffset? FailedAt { get; set; }

        /// <summary>
        /// Child orders nested under a bracket/OCO/OTO parent — full order objects with their own
        /// ids, returned on submit and on nested order listings. Dropping them is how TP/SL legs
        /// become invisible to the OMS and to the kill-switch sweep.
        /// </summary>
        [JsonPropertyName("legs")] public AlpacaOrderResponse[]? Legs { get; set; }
        [JsonPropertyName("asset_class")] public string? AssetClass { get; set; }
        [JsonPropertyName("order_class")] public string? OrderClass { get; set; }

        /// <summary>
        /// A multi-leg package parent. Alpaca returns it with an empty symbol and side because
        /// only its legs name instruments, so it cannot be read as a single-instrument order.
        /// </summary>
        [JsonIgnore]
        public bool IsMultiLegParent =>
            string.Equals(OrderClass, "mleg", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(Symbol);
    }

    internal sealed class AlpacaAccountResponse
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("account_number")] public string? AccountNumber { get; set; }
        [JsonPropertyName("equity")] public string? Equity { get; set; }
        [JsonPropertyName("last_equity")] public string? LastEquity { get; set; }
        [JsonPropertyName("cash")] public string? Cash { get; set; }
        [JsonPropertyName("buying_power")] public string? BuyingPower { get; set; }
        [JsonPropertyName("multiplier")] public string? Multiplier { get; set; }
        [JsonPropertyName("regt_buying_power")] public string? RegTBuyingPower { get; set; }
        [JsonPropertyName("initial_margin")] public string? InitialMargin { get; set; }
        [JsonPropertyName("maintenance_margin")] public string? MaintenanceMargin { get; set; }
        [JsonPropertyName("last_maintenance_margin")] public string? LastMaintenanceMargin { get; set; }
        [JsonPropertyName("sma")] public string? SpecialMemorandumAccount { get; set; }
        [JsonPropertyName("long_market_value")] public string? LongMarketValue { get; set; }
        [JsonPropertyName("short_market_value")] public string? ShortMarketValue { get; set; }
        [JsonPropertyName("non_marginable_buying_power")] public string? NonMarginableBuyingPower { get; set; }
        [JsonPropertyName("trading_blocked")] public bool? TradingBlocked { get; set; }
        [JsonPropertyName("transfers_blocked")] public bool? TransfersBlocked { get; set; }
        [JsonPropertyName("account_blocked")] public bool? AccountBlocked { get; set; }
        [JsonPropertyName("shorting_enabled")] public bool? ShortingEnabled { get; set; }
        [JsonPropertyName("options_approved_level")] public int? OptionsApprovedLevel { get; set; }
        [JsonPropertyName("options_trading_level")] public int? OptionsTradingLevel { get; set; }
        [JsonPropertyName("currency")] public string? Currency { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
    }

    internal sealed class AlpacaPositionResponse
    {
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }
        [JsonPropertyName("qty")] public string? Qty { get; set; }
        [JsonPropertyName("avg_entry_price")] public string? AvgEntryPrice { get; set; }
        [JsonPropertyName("current_price")] public string? CurrentPrice { get; set; }
        [JsonPropertyName("market_value")] public string? MarketValue { get; set; }
        [JsonPropertyName("unrealized_pl")] public string? UnrealizedPl { get; set; }
        [JsonPropertyName("asset_class")] public string? AssetClass { get; set; }
        /// <summary>Accrued interest for fixed income positions (bonds, treasuries).</summary>
        [JsonPropertyName("accrued_interest")] public string? AccruedInterest { get; set; }
    }

    internal sealed class AlpacaAccountActivityResponse
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("activity_type")] public string? ActivityType { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
        [JsonPropertyName("transaction_time")] public DateTimeOffset? TransactionTime { get; set; }
        [JsonPropertyName("date")] public DateOnly? Date { get; set; }
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }
        [JsonPropertyName("qty")] public string? Qty { get; set; }
        [JsonPropertyName("cum_qty")] public string? CumQty { get; set; }
        [JsonPropertyName("leaves_qty")] public string? LeavesQty { get; set; }
        [JsonPropertyName("price")] public string? Price { get; set; }
        [JsonPropertyName("side")] public string? Side { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("order_id")] public string? OrderId { get; set; }
        [JsonPropertyName("trade_id")] public string? TradeId { get; set; }
        [JsonPropertyName("net_amount")] public string? NetAmount { get; set; }
        [JsonPropertyName("per_share_amount")] public string? PerShareAmount { get; set; }
        [JsonPropertyName("commission")] public string? Commission { get; set; }
        [JsonPropertyName("currency")] public string? Currency { get; set; }
        [JsonPropertyName("exchange")] public string? Exchange { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
    }
}

/// <summary>
/// Source-generated JSON serializer context for Alpaca brokerage DTOs (ADR-014).
/// </summary>
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaOrderPayload))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaOrderModifyPayload))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaTakeProfitPayload))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaStopLossPayload))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaOrderLegPayload))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaOrderLegPayload[]))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaOrderResponse))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaOrderResponse[]))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaAccountResponse))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaPositionResponse[]))]
[JsonSerializable(typeof(AlpacaBrokerageGateway.AlpacaAccountActivityResponse[]))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class AlpacaBrokerageSerializerContext : JsonSerializerContext;
