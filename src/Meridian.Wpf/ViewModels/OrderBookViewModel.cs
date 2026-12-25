using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Contracts;
using Meridian.Wpf.Models;
using Palette = Meridian.Ui.Services.Services.ColorPalette;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for the Order Book page.
/// Holds all state, HTTP polling, symbol loading, and connection-status tracking so that
/// the code-behind is thinned to lifecycle wiring only.
/// </summary>
public sealed class OrderBookViewModel : BindableBase, IPageActivationLifetime, IDisposable
{
    private static readonly SolidColorBrush BidBrush = ToBrush(Palette.ChartPositive);
    private static readonly SolidColorBrush AskBrush = ToBrush(Palette.ChartNegative);
    private static readonly SolidColorBrush ReconnectingBrush = ToBrush(Palette.Warning);
    private static readonly SolidColorBrush DisconnectedBrush = ToBrush(Palette.Inactive);

    private static Color ToWpfColor(Palette.ArgbColor color)
        => Color.FromArgb(color.A, color.R, color.G, color.B);

    private static SolidColorBrush ToBrush(Palette.ArgbColor color)
    {
        SolidColorBrush brush = new(ToWpfColor(color));
        brush.Freeze();
        return brush;
    }

    // A hung depth request must not freeze the ladder: give up and let the next tick retry.
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _httpClient;
    private readonly SingleFlightRefresh _refresh = new(RefreshTimeout);
    private readonly WpfServices.StatusService _statusService;
    private readonly WpfServices.ConnectionService _connectionService;
    private readonly WpfServices.LoggingService _loggingService;

    private readonly DispatcherTimer _refreshTimer;
    private CancellationTokenSource? _activationCts;
    private readonly string _baseUrl;
    private bool _isActive;
    private bool _isDisposed;

    // ── Heatmap ───────────────────────────────────────────────────────────────────

    /// <summary>Depth heatmap ViewModel — receives the same snapshot data as the ladder.</summary>
    public OrderBookHeatmapViewModel Heatmap { get; } = new();

    // ── Collections ───────────────────────────────────────────────────────────────

    public ObservableCollection<OrderBookDisplayLevel> Bids { get; } = new();
    public ObservableCollection<OrderBookDisplayLevel> Asks { get; } = new();
    public ObservableCollection<RecentTradeModel> RecentTrades { get; } = new();
    public ObservableCollection<string> AvailableSymbols { get; } = new();
    public IReadOnlyList<int> DepthLevelOptions { get; } = [5, 10, 20, 50];

    // ── Connection status ─────────────────────────────────────────────────────────

    private string _connectionStatusText = "Disconnected";
    public string ConnectionStatusText
    {
        get => _connectionStatusText;
        private set => SetProperty(ref _connectionStatusText, value);
    }

    private SolidColorBrush _connectionIndicatorFill = DisconnectedBrush;
    public SolidColorBrush ConnectionIndicatorFill
    {
        get => _connectionIndicatorFill;
        private set => SetProperty(ref _connectionIndicatorFill, value);
    }

    // ── Order-flow posture ───────────────────────────────────────────────────────

    private string _orderFlowPostureTitle = "Select a symbol";
    public string OrderFlowPostureTitle { get => _orderFlowPostureTitle; private set => SetProperty(ref _orderFlowPostureTitle, value); }

    private string _orderFlowPostureDetail = "Choose a symbol to load the depth ladder, spread posture, and recent trade tape.";
    public string OrderFlowPostureDetail { get => _orderFlowPostureDetail; private set => SetProperty(ref _orderFlowPostureDetail, value); }

    private string _orderFlowPostureScopeText = "No symbol selected";
    public string OrderFlowPostureScopeText { get => _orderFlowPostureScopeText; private set => SetProperty(ref _orderFlowPostureScopeText, value); }

    private string _orderFlowPostureActionText = "Choose symbol";
    public string OrderFlowPostureActionText { get => _orderFlowPostureActionText; private set => SetProperty(ref _orderFlowPostureActionText, value); }

    // ── Visibility flags ──────────────────────────────────────────────────────────

    private bool _noDataVisible = true;
    public bool NoDataVisible { get => _noDataVisible; private set => SetProperty(ref _noDataVisible, value); }

    private bool _noTradesVisible = true;
    public bool NoTradesVisible { get => _noTradesVisible; private set => SetProperty(ref _noTradesVisible, value); }

    // ── Statistics ────────────────────────────────────────────────────────────────

    private string _bestBidText = "--";
    public string BestBidText { get => _bestBidText; private set => SetProperty(ref _bestBidText, value); }

    private string _bestAskText = "--";
    public string BestAskText { get => _bestAskText; private set => SetProperty(ref _bestAskText, value); }

    private string _midPriceText = "--";
    public string MidPriceText { get => _midPriceText; private set => SetProperty(ref _midPriceText, value); }

    private string _spreadText = "--";
    public string SpreadText { get => _spreadText; private set => SetProperty(ref _spreadText, value); }

    private string _spreadPercentText = string.Empty;
    public string SpreadPercentText { get => _spreadPercentText; private set => SetProperty(ref _spreadPercentText, value); }

    private string _bidVolumeText = "--";
    public string BidVolumeText { get => _bidVolumeText; private set => SetProperty(ref _bidVolumeText, value); }

    private string _askVolumeText = "--";
    public string AskVolumeText { get => _askVolumeText; private set => SetProperty(ref _askVolumeText, value); }

    private string _imbalanceText = "--";
    public string ImbalanceText { get => _imbalanceText; private set => SetProperty(ref _imbalanceText, value); }

    private string _cumulativeDeltaText = "--";
    /// <summary>Net directional pressure from the recent trade tape (buy volume − sell volume).</summary>
    public string CumulativeDeltaText { get => _cumulativeDeltaText; private set => SetProperty(ref _cumulativeDeltaText, value); }

    private bool _cumulativeDeltaPositive = true;
    /// <summary>True when cumulative delta is non-negative, used for green/red color binding.</summary>
    public bool CumulativeDeltaPositive { get => _cumulativeDeltaPositive; private set => SetProperty(ref _cumulativeDeltaPositive, value); }

    // ── Imbalance bar column widths ───────────────────────────────────────────────

    private GridLength _bidBarWidth = new(0.5, GridUnitType.Star);
    public GridLength BidBarWidth { get => _bidBarWidth; private set => SetProperty(ref _bidBarWidth, value); }

    private GridLength _askBarWidth = new(0.5, GridUnitType.Star);
    public GridLength AskBarWidth { get => _askBarWidth; private set => SetProperty(ref _askBarWidth, value); }

    // ── Symbol/level selection ───────────────────────────────────────────────────

    private string _selectedSymbol = string.Empty;
    private int _depthLevels = 10;
    private decimal? _spreadValue;
    private decimal? _imbalancePercent;
    private bool _depthServiceUnavailable;

    public string SelectedSymbol
    {
        get => _selectedSymbol;
        set => SetSymbol(value);
    }

    public int SelectedDepthLevels
    {
        get => _depthLevels;
        set => SetDepthLevels(value);
    }

    // ─────────────────────────────────────────────────────────────────────────────

    public OrderBookViewModel(
        WpfServices.StatusService statusService,
        WpfServices.ConnectionService connectionService,
        WpfServices.LoggingService loggingService)
        : this(statusService, connectionService, loggingService, new HttpClient())
    {
    }

    internal OrderBookViewModel(
        WpfServices.StatusService statusService,
        WpfServices.ConnectionService connectionService,
        WpfServices.LoggingService loggingService,
        HttpClient httpClient)
    {
        _httpClient = httpClient;
        _statusService = statusService;
        _connectionService = connectionService;
        _loggingService = loggingService;
        _baseUrl = statusService.BaseUrl;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _refreshTimer.Tick += async (_, _) => await RefreshOrderBookAsync();
    }

    public bool IsActive => _isActive;

    public CancellationToken ActivationToken => _activationCts?.Token ?? CancellationToken.None;

    /// <summary>Subscribes to events, loads symbols, and starts the refresh timer.</summary>
    public Task StartAsync(CancellationToken ct = default) => ActivateAsync(ct);

    public async Task ActivateAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_isActive)
        {
            return;
        }

        _isActive = true;
        _activationCts?.Dispose();
        _activationCts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : new CancellationTokenSource();

        _connectionService.StateChanged += OnConnectionStateChanged;
        UpdateConnectionStatus();
        await LoadSymbolsAsync(ActivationToken);

        if (_isActive)
        {
            _refreshTimer.Start();
        }
    }

    /// <summary>Stops the timer and unsubscribes from events.</summary>
    public void Stop() => Deactivate();

    public void CancelActivation()
    {
        _refresh.Cancel();
        CancelAndDispose(Interlocked.Exchange(ref _activationCts, null));
    }

    public void Deactivate()
    {
        if (!_isActive)
        {
            return;
        }

        _isActive = false;
        _connectionService.StateChanged -= OnConnectionStateChanged;
        _refreshTimer.Stop();
        CancelActivation();
    }

    public void SetSymbol(string? symbol)
    {
        var normalized = symbol?.Trim() ?? string.Empty;
        if (!SetProperty(ref _selectedSymbol, normalized, nameof(SelectedSymbol)))
        {
            return;
        }

        // Drop the previous symbol's request so its answer cannot land in the new ladder.
        _refresh.Cancel();
        Bids.Clear();
        Asks.Clear();
        RecentTrades.Clear();
        NoDataVisible = true;
        NoTradesVisible = true;
        _spreadValue = null;
        _imbalancePercent = null;
        _depthServiceUnavailable = false;
        UpdateOrderFlowPosture();
    }

    public void SetDepthLevels(int levels)
    {
        var normalized = Math.Max(1, levels);
        if (SetProperty(ref _depthLevels, normalized, nameof(SelectedDepthLevels)))
        {
            UpdateOrderFlowPosture();
        }
    }

    // ── Internal logic ────────────────────────────────────────────────────────────

    private void OnConnectionStateChanged(object? sender, ConnectionStateChangedEventArgs e) =>
        UpdateConnectionStatus();

    private void UpdateConnectionStatus()
    {
        var state = _connectionService.State;

        ConnectionStatusText = state switch
        {
            ConnectionState.Connected => "Connected",
            ConnectionState.Reconnecting => "Reconnecting...",
            _ => "Disconnected"
        };

        ConnectionIndicatorFill = state switch
        {
            ConnectionState.Connected => BidBrush,
            ConnectionState.Reconnecting => ReconnectingBrush,
            _ => DisconnectedBrush
        };

        UpdateOrderFlowPosture();
    }

    private async Task LoadSymbolsAsync(CancellationToken ct = default)
    {
        try
        {
            var status = await _statusService.GetStatusAsync(ct);
            if (status != null)
            {
                // Static default watchlist: the status endpoint does not expose a symbol
                // universe today, so this list only seeds the selector when the API is up.
                AvailableSymbols.Clear();
                foreach (var sym in new[] { "SPY", "AAPL", "MSFT", "GOOGL", "AMZN", "QQQ", "IWM", "DIA" })
                    AvailableSymbols.Add(sym);
            }

            // Auto-select the first symbol so the page shows data on load without a manual pick.
            if (AvailableSymbols.Count > 0 && string.IsNullOrEmpty(SelectedSymbol))
            {
                SelectedSymbol = AvailableSymbols[0];
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled — ignore
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to load symbols", ex);
        }
    }

    /// <summary>
    /// Timer tick: refreshes the ladder and tape unless the previous refresh is still running.
    /// Only a symbol change, deactivation or the time limit cancels a refresh in flight.
    /// </summary>
    internal async Task RefreshOrderBookAsync()
    {
        if (!_isActive)
            return;

        var symbol = _selectedSymbol;
        if (string.IsNullOrEmpty(symbol))
            return;

        var depthAnswered = false;
        var outcome = await _refresh.TryRunAsync(
            async ct =>
            {
                var fetchTape = await RefreshDepthAsync(symbol, ct);
                depthAnswered = true;
                if (fetchTape)
                {
                    await RefreshRecentTradesAsync(symbol, ct);
                }
            },
            ActivationToken);

        // The ladder on screen is no longer known to be current, so do not leave it there.
        if (outcome == RefreshOutcome.TimedOut && !depthAnswered && _isActive && symbol == _selectedSymbol)
        {
            _loggingService.LogDebug(
                "Order book depth request timed out; clearing ladder instead of showing stale depth.",
                ("symbol", symbol));
            ClearBookForUnavailableDepthService();
        }
    }

    /// <returns>Whether the depth service answered, so the trade tape is worth requesting.</returns>
    private async Task<bool> RefreshDepthAsync(string symbol, CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.GetAsync(
                $"{_baseUrl}{WpfServices.LiveDataApiPayloads.OrderBookRoute(symbol, _depthLevels)}",
                ct);
            ct.ThrowIfCancellationRequested();

            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(ct);
                ct.ThrowIfCancellationRequested();
                var data = JsonSerializer.Deserialize<JsonElement>(json);
                _depthServiceUnavailable = false;
                ProcessOrderBookData(data);
                NoDataVisible = false;
            }
            else
            {
                _loggingService.LogDebug(
                    "Order book depth request failed; clearing ladder instead of fabricating depth.",
                    ("symbol", symbol),
                    ("statusCode", ((int)response.StatusCode).ToString()));
                ClearBookForUnavailableDepthService();
            }

            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException || ct.IsCancellationRequested)
        {
            // Superseded, stopped or timed out: this answer must not touch the view.
            throw new OperationCanceledException(ex.Message, ex, ct);
        }
        catch (HttpRequestException ex)
        {
            _loggingService.LogDebug(
                "Order book depth request failed; clearing ladder instead of fabricating depth.",
                ("symbol", symbol),
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
            ClearBookForUnavailableDepthService();
            return false;
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to refresh order book", ex);
            return false;
        }
    }

    private void ProcessOrderBookData(JsonElement data)
    {
        decimal maxSize = 0;

        var newBids = new List<OrderBookDisplayLevel>();
        if (data.TryGetProperty("bids", out var bids) && bids.ValueKind == JsonValueKind.Array)
        {
            decimal runningTotal = 0;
            foreach (var bid in bids.EnumerateArray().Take(_depthLevels))
            {
                var price = bid.TryGetProperty("price", out var p) ? p.GetDecimal() : 0;
                // Order book level sizes are decimal on the wire (OrderBookLevelDto.Size).
                var size = WpfServices.LiveDataApiPayloads.ReadSize(bid, "size");
                runningTotal += size;
                newBids.Add(new OrderBookDisplayLevel
                {
                    RawPrice = price,
                    Price = price.ToString("F2"),
                    RawSize = size,
                    Size = FormatSize(size),
                    RawTotal = runningTotal,
                    Total = FormatSize((int)runningTotal)
                });
                if (size > maxSize)
                    maxSize = size;
            }
        }

        var newAsks = new List<OrderBookDisplayLevel>();
        if (data.TryGetProperty("asks", out var asks) && asks.ValueKind == JsonValueKind.Array)
        {
            decimal runningTotal = 0;
            foreach (var ask in asks.EnumerateArray().Take(_depthLevels))
            {
                var price = ask.TryGetProperty("price", out var p) ? p.GetDecimal() : 0;
                var size = WpfServices.LiveDataApiPayloads.ReadSize(ask, "size");
                runningTotal += size;
                newAsks.Add(new OrderBookDisplayLevel
                {
                    RawPrice = price,
                    Price = price.ToString("F2"),
                    RawSize = size,
                    Size = FormatSize(size),
                    RawTotal = runningTotal,
                    Total = FormatSize((int)runningTotal)
                });
                if (size > maxSize)
                    maxSize = size;
            }
        }

        var maxWidth = 200.0;
        ApplyHighlighting(newBids);
        ApplyHighlighting(newAsks);
        foreach (var level in newBids.Concat(newAsks))
            level.DepthWidth = maxSize > 0 ? (double)level.RawSize / (double)maxSize * maxWidth : 0;

        Bids.Clear();
        foreach (var bid in newBids)
            Bids.Add(bid);

        Asks.Clear();
        foreach (var ask in newAsks.OrderByDescending(a => a.RawPrice))
            Asks.Add(ask);

        UpdateStatistics(newBids, newAsks);
    }

    /// <summary>
    /// Clears the ladder, tape, and statistics when the depth service fails so the page shows
    /// the honest empty state. This screen must never synthesize book or trade rows.
    /// </summary>
    private void ClearBookForUnavailableDepthService()
    {
        _depthServiceUnavailable = true;
        Bids.Clear();
        Asks.Clear();
        RecentTrades.Clear();
        NoDataVisible = true;
        NoTradesVisible = true;
        UpdateStatistics([], []);
    }

    private void UpdateStatistics(List<OrderBookDisplayLevel> bids, List<OrderBookDisplayLevel> asks)
    {
        if (bids.Count == 0 || asks.Count == 0)
        {
            _spreadValue = null;
            _imbalancePercent = null;
            BestBidText = "--";
            BestAskText = "--";
            MidPriceText = "--";
            SpreadText = "--";
            SpreadPercentText = string.Empty;
            BidVolumeText = "--";
            AskVolumeText = "--";
            ImbalanceText = "--";
            CumulativeDeltaText = "--";
            Heatmap.UpdateFromSnapshot(bids, asks); // clears heatmap when data is absent
            UpdateOrderFlowPosture();
            return;
        }

        var bestBid = bids.Max(b => b.RawPrice);
        var bestAsk = asks.Min(a => a.RawPrice);
        var spread = bestAsk - bestBid;
        var mid = (bestBid + bestAsk) / 2;
        var spreadPercent = mid > 0 ? spread / mid * 100 : 0;
        var bidVolume = bids.Sum(b => (decimal)b.RawSize);
        var askVolume = asks.Sum(a => (decimal)a.RawSize);
        var totalVolume = bidVolume + askVolume;
        var imbalance = totalVolume > 0 ? (bidVolume - askVolume) / totalVolume * 100 : 0;
        _spreadValue = spread;
        _imbalancePercent = imbalance;

        BestBidText = bestBid.ToString("F2");
        BestAskText = bestAsk.ToString("F2");
        MidPriceText = mid.ToString("F2");
        SpreadText = spread.ToString("F2");
        SpreadPercentText = $"({spreadPercent:F3}%)";
        BidVolumeText = FormatSize((int)bidVolume);
        AskVolumeText = FormatSize((int)askVolume);
        ImbalanceText = $"{imbalance:+0.0;-0.0;0.0}%";

        var bidRatio = totalVolume > 0 ? (double)bidVolume / (double)totalVolume : 0.5;
        BidBarWidth = new GridLength(bidRatio, GridUnitType.Star);
        AskBarWidth = new GridLength(1 - bidRatio, GridUnitType.Star);

        // Push the same snapshot to the depth heatmap.
        // bids are sorted descending (best bid first); asks ascending (best ask first).
        Heatmap.UpdateFromSnapshot(bids, asks);
        UpdateOrderFlowPosture();
    }

    private void UpdateOrderFlowPosture()
    {
        var state = BuildOrderFlowPosture(
            _selectedSymbol,
            _depthLevels,
            ConnectionStatusText,
            Bids.Count,
            Asks.Count,
            RecentTrades.Count,
            _spreadValue,
            _imbalancePercent,
            CumulativeDeltaText,
            _depthServiceUnavailable);

        OrderFlowPostureTitle = state.Title;
        OrderFlowPostureDetail = state.Detail;
        OrderFlowPostureScopeText = state.ScopeText;
        OrderFlowPostureActionText = state.ActionText;
    }

    internal static OrderBookPosture BuildOrderFlowPosture(
        string? selectedSymbol,
        int depthLevels,
        string? connectionStatus,
        int bidCount,
        int askCount,
        int recentTradeCount,
        decimal? spread,
        decimal? imbalancePercent,
        string? cumulativeDeltaText,
        bool depthServiceUnavailable = false)
    {
        var symbol = selectedSymbol?.Trim() ?? string.Empty;
        var normalizedLevels = Math.Max(1, depthLevels);
        var normalizedBidCount = Math.Max(0, bidCount);
        var normalizedAskCount = Math.Max(0, askCount);
        var normalizedTradeCount = Math.Max(0, recentTradeCount);
        var connection = string.IsNullOrWhiteSpace(connectionStatus) ? "Disconnected" : connectionStatus.Trim();

        if (string.IsNullOrWhiteSpace(symbol))
        {
            return new OrderBookPosture(
                "Select a symbol",
                "Choose a symbol to load the depth ladder, spread posture, and recent trade tape.",
                $"No symbol - {normalizedLevels} levels",
                "Choose symbol");
        }

        var scope = $"{symbol} - {normalizedLevels} levels - {normalizedBidCount} bid / {normalizedAskCount} ask rows";
        if (normalizedBidCount == 0 || normalizedAskCount == 0)
        {
            if (depthServiceUnavailable)
            {
                return new OrderBookPosture(
                    "Depth service unavailable",
                    $"The order book service is not returning depth for {symbol}. The ladder and trade tape stay empty until real data arrives.",
                    scope,
                    "Check depth service");
            }

            var connected = string.Equals(connection, "Connected", StringComparison.OrdinalIgnoreCase);
            return new OrderBookPosture(
                "Waiting for full depth",
                connected
                    ? $"No complete bid/ask snapshot is visible for {symbol}. Verify the depth feed or wait for the next refresh."
                    : $"{connection} - no complete bid/ask snapshot is visible for {symbol}.",
                scope,
                connected ? "Verify depth feed" : "Check connection");
        }

        if (normalizedTradeCount == 0)
        {
            return new OrderBookPosture(
                "Depth live, tape pending",
                $"{normalizedBidCount + normalizedAskCount} ladder rows are visible for {symbol}, but the recent trade tape is empty. Confirm trade permissions before using cumulative delta.",
                scope,
                "Verify trade tape");
        }

        var spreadText = spread.HasValue ? spread.Value.ToString("F2") : "--";
        var deltaText = string.IsNullOrWhiteSpace(cumulativeDeltaText) ? "--" : cumulativeDeltaText.Trim();
        var imbalance = imbalancePercent.GetValueOrDefault();
        var absoluteImbalance = Math.Abs(imbalance);

        if (absoluteImbalance >= 20)
        {
            var side = imbalance > 0 ? "Bid-side" : "Ask-side";
            return new OrderBookPosture(
                $"{side} pressure building",
                $"{side} depth is leading by {absoluteImbalance:F1}% with a spread of {spreadText} and {deltaText} cumulative delta.",
                scope,
                "Monitor liquidity wall");
        }

        return new OrderBookPosture(
            "Order flow ready",
            $"Depth, spread, and trade tape are live for {symbol}; spread is {spreadText} and imbalance is {imbalance:+0.0;-0.0;0.0}%.",
            scope,
            "Monitor heatmap and tape");
    }

    /// <summary>
    /// Sets <see cref="OrderBookDisplayLevel.IsHighlighted"/> on any level whose size is at
    /// least twice the average — these are potential liquidity walls.
    /// </summary>
    private static void ApplyHighlighting(List<OrderBookDisplayLevel> levels)
    {
        if (levels.Count == 0)
            return;
        double avg = levels.Average(l => (double)l.RawSize);
        double threshold = avg * 2.0;
        foreach (var level in levels)
            level.IsHighlighted = level.RawSize >= threshold;
    }

    private async Task RefreshRecentTradesAsync(string symbol, CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.GetAsync(
                $"{_baseUrl}{WpfServices.LiveDataApiPayloads.TradesRoute(symbol, 15)}",
                ct);
            ct.ThrowIfCancellationRequested();

            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(ct);
                ct.ThrowIfCancellationRequested();
                var data = JsonSerializer.Deserialize<JsonElement>(json);

                // GET /api/data/trades/{symbol} returns a TradesResponse envelope; the tape rows
                // are its "trades" array and direction is the "aggressor" field.
                if (data.ValueKind == JsonValueKind.Object)
                {
                    RecentTrades.Clear();
                    long buyVolume = 0;
                    long sellVolume = 0;

                    foreach (var trade in WpfServices.LiveDataApiPayloads.EnumerateTrades(data))
                    {
                        var price = trade.TryGetProperty("price", out var p) ? p.GetDecimal() : 0;
                        var size = WpfServices.LiveDataApiPayloads.ReadSize(trade, "size");
                        var timestamp = trade.TryGetProperty("timestamp", out var ts) ? ts.GetDateTime() : DateTime.UtcNow;
                        var isBuy = WpfServices.LiveDataApiPayloads.IsBuyAggressor(trade);

                        if (isBuy)
                            buyVolume += size;
                        else
                            sellVolume += size;

                        RecentTrades.Add(new RecentTradeModel
                        {
                            Time = timestamp.ToString("HH:mm:ss"),
                            Price = price.ToString("F2"),
                            Size = FormatSize(size),
                            PriceColor = isBuy ? BidBrush : AskBrush
                        });
                    }

                    NoTradesVisible = RecentTrades.Count == 0;

                    // Compute cumulative delta from the visible tape window.
                    var netDelta = buyVolume - sellVolume;
                    CumulativeDeltaPositive = netDelta >= 0;
                    CumulativeDeltaText = netDelta >= 0
                        ? $"+{FormatSize((int)netDelta)}"
                        : $"-{FormatSize((int)Math.Abs(netDelta))}";
                }
            }
        }
        catch (Exception ex)
        {
            // Ignore trade fetch errors — non-critical
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Order book trade fetch failed; non-critical.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message));
        }
        finally
        {
            UpdateOrderFlowPosture();
        }
    }

    private static string FormatSize(int size)
    {
        if (size >= 1000000)
            return $"{size / 1000000.0:F1}M";
        if (size >= 1000)
            return $"{size / 1000.0:F1}K";
        return size.ToString("N0");
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        Deactivate();
        _httpClient.Dispose();
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The token source was already disposed; nothing to cancel.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Ignored cancel on already-disposed token source.",
                ("view", nameof(OrderBookViewModel)));
        }

        cts.Dispose();
    }
}

public sealed record OrderBookPosture(
    string Title,
    string Detail,
    string ScopeText,
    string ActionText);
