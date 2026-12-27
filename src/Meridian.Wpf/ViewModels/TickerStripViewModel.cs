using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;
using Meridian.Wpf.Contracts;
using WpfServices = Meridian.Wpf.Services;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Represents a single ticker item in the always-on-top ticker strip.
/// Tracks bid/ask/last price display and a brief flash on new trades.
/// </summary>
public sealed class TickerItemViewModel : BindableBase
{
    private static readonly SolidColorBrush UptickBrush = BrushRegistry.DarkSurfacePositive;
    private static readonly SolidColorBrush DowntickBrush = BrushRegistry.DarkSurfaceNegative;
    private static readonly SolidColorBrush NeutralBrush = BrushRegistry.LightText;

    private readonly DispatcherTimer _flashTimer;

    private string _symbol = string.Empty;
    private string _bidText = "--";
    private string _askText = "--";
    private string _lastText = "--";
    private SolidColorBrush _priceColor = NeutralBrush;
    private bool _isFlashing;

    public TickerItemViewModel()
    {
        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _flashTimer.Tick += (_, _) =>
        {
            IsFlashing = false;
            _flashTimer.Stop();
        };
    }

    public string Symbol { get => _symbol; set => SetProperty(ref _symbol, value); }
    public string BidText { get => _bidText; set => SetProperty(ref _bidText, value); }
    public string AskText { get => _askText; set => SetProperty(ref _askText, value); }
    public string LastText { get => _lastText; set => SetProperty(ref _lastText, value); }
    public SolidColorBrush PriceColor { get => _priceColor; set => SetProperty(ref _priceColor, value); }

    /// <summary>Briefly true on each new trade tick; auto-resets after 500 ms.</summary>
    public bool IsFlashing { get => _isFlashing; set => SetProperty(ref _isFlashing, value); }

    /// <summary>Updates displayed prices and triggers a 500 ms flash.</summary>
    public void Update(decimal bid, decimal ask, decimal last, bool uptick)
    {
        BidText = bid > 0 ? bid.ToString("F2") : "--";
        AskText = ask > 0 ? ask.ToString("F2") : "--";
        LastText = last > 0 ? last.ToString("F2") : "--";
        PriceColor = last > 0 ? (uptick ? UptickBrush : DowntickBrush) : NeutralBrush;

        if (last > 0)
        {
            IsFlashing = true;
            _flashTimer.Stop();
            _flashTimer.Start();
        }
    }
}

/// <summary>
/// ViewModel for the always-on-top ticker strip window.
/// Polls the remote workstation API for live bid/ask/last data for each watchlist symbol.
/// </summary>
public sealed class TickerStripViewModel : BindableBase, IDisposable
{
    private readonly DispatcherTimer _pollTimer;
    private readonly System.Collections.Generic.Dictionary<string, decimal> _lastPrices = new();
    private CancellationTokenSource? _cts;
    private IDisposable? _watchlistSubscription;
    private readonly WpfServices.MessagingService _messagingService;
    private readonly SymbolManagementService _symbolManagementService;
    private readonly WpfServices.ConfigService _configService;
    private readonly IRemoteWorkstationClient _remoteClient;

    private bool _isVisible;
    private int _pollInProgress;

    public ObservableCollection<TickerItemViewModel> Items { get; } = new();

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public TickerStripViewModel(
        WpfServices.MessagingService messagingService,
        SymbolManagementService symbolManagementService,
        WpfServices.ConfigService configService,
        IRemoteWorkstationClient remoteClient)
    {
        _messagingService = messagingService;
        _symbolManagementService = symbolManagementService;
        _configService = configService;
        _remoteClient = remoteClient ?? throw new ArgumentNullException(nameof(remoteClient));

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _pollTimer.Tick += OnPollTick;

        // Reload symbol list whenever the watchlist changes
        _watchlistSubscription = _messagingService.Subscribe(
            WpfServices.MessageTypes.WatchlistUpdated,
            _ => System.Windows.Application.Current?.Dispatcher.InvokeAsync(async () => await LoadSymbolsAsync()));
    }

    /// <summary>Starts polling. Call once after the strip window is shown.</summary>
    public void Start()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _ = LoadSymbolsAsync();
        _pollTimer.Start();
    }

    /// <summary>Stops polling. Call when the strip window is hidden or closed.</summary>
    public void Stop()
    {
        _pollTimer.Stop();
        _cts?.Cancel();
    }

    /// <summary>
    /// Applies a price update to the matching ticker item (or creates one if new).
    /// Must be called on the UI thread.
    /// </summary>
    public void UpdateSymbol(string symbol, decimal bid, decimal ask, decimal last, bool uptick)
    {
        var item = Items.FirstOrDefault(i => i.Symbol == symbol);
        if (item is null)
        {
            item = new TickerItemViewModel { Symbol = symbol };
            Items.Add(item);
        }

        item.Update(bid, ask, last, uptick);
        _lastPrices[symbol] = last;
    }

    private async Task LoadSymbolsAsync()
    {
        try
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();

            // Use the same symbol-loading strategy as LiveDataViewerViewModel
            var symbolService = _symbolManagementService;
            var result = await symbolService.GetAllSymbolsAsync(_cts.Token);

            System.Collections.Generic.IEnumerable<string> symbols;
            if (result.Success && result.Symbols.Count > 0)
            {
                symbols = result.Symbols.Select(s => s.Symbol);
            }
            else
            {
                var configSymbols = await _configService.GetConfiguredSymbolsAsync(_cts.Token);
                symbols = configSymbols.Select(s => s.Symbol);
            }

            var symbolList = symbols.Take(30).ToList(); // cap at 30 symbols for strip width

            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                // Add new symbols, preserve existing items so data is not lost
                foreach (var sym in symbolList.Where(s => Items.All(i => i.Symbol != s)))
                {
                    Items.Add(new TickerItemViewModel { Symbol = sym });
                }

                // Remove symbols that are no longer in the list
                for (var i = Items.Count - 1; i >= 0; i--)
                {
                    if (!symbolList.Contains(Items[i].Symbol))
                        Items.RemoveAt(i);
                }
            });
        }
        catch (OperationCanceledException) { /* Cancellation is expected */ }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TickerStripViewModel] Failed to refresh symbols: {ex.Message}");
        }
    }

    private async void OnPollTick(object? sender, EventArgs args)
    {
        try
        {
            await PollAllSymbolsAsync();
        }
        catch (OperationCanceledException)
        {
            // Stop/navigation can cancel an in-flight timer callback.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TickerStripViewModel] Quote refresh failed: {ex.Message}");
        }
    }

    internal async Task PollAllSymbolsAsync()
    {
        if (Interlocked.Exchange(ref _pollInProgress, 1) != 0)
            return;
        try
        {
            var ct = _cts?.Token ?? CancellationToken.None;
            var symbols = System.Windows.Application.Current?.Dispatcher.Invoke(() => Items.Select(i => i.Symbol).ToList())
                          ?? [];
            if (symbols.Count > 0)
            {
                await PollSymbolsAsync(symbols, ct);
            }
        }
        finally
        {
            Volatile.Write(ref _pollInProgress, 0);
        }
    }

    /// <summary>
    /// Reads every displayed symbol in one request and applies the quotes in one dispatcher call.
    /// A symbol without a quote keeps its current display.
    /// </summary>
    internal async Task PollSymbolsAsync(IReadOnlyCollection<string> symbols, CancellationToken ct)
    {
        try
        {
            var endpoint = UiApiRoutes.WithQuery(
                UiApiRoutes.DataQuotesSnapshot,
                $"symbols={Uri.EscapeDataString(string.Join(',', symbols))}");
            var response = await _remoteClient.GetWithResponseAsync<QuotesSnapshotResponse>(endpoint, ct)
                .ConfigureAwait(false);

            // The snapshot leaves out a symbol until the collector has a BBO for it.
            if (!response.Success || response.Data?.Quotes is not { Count: > 0 } quotes)
            {
                return;
            }

            if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
            {
                await dispatcher.InvokeAsync(() => ApplyQuotes(quotes), DispatcherPriority.Normal, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TickerStripViewModel] Remote quote polling failed: {ex.Message}");
        }
    }

    private void ApplyQuotes(IReadOnlyList<QuotesSnapshotItem> quotes)
    {
        var bySymbol = new Dictionary<string, QuotesSnapshotItem>(quotes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var quote in quotes)
        {
            bySymbol[quote.Symbol] = quote;
        }

        // Only symbols still on the strip: one removed during the read must not come back.
        foreach (var item in Items)
        {
            if (!bySymbol.TryGetValue(item.Symbol.Trim(), out var quote))
            {
                continue;
            }

            // Last trade price comes from the session statistics; fall back to the quote
            // midpoint when no trade has been observed for the symbol yet.
            var last = quote.Session is { Last: not 0m } session
                ? session.Last
                : quote.MidPrice ?? 0m;
            var previous = _lastPrices.GetValueOrDefault(item.Symbol);

            UpdateSymbol(item.Symbol, quote.BidPrice, quote.AskPrice, last, uptick: last >= previous);
        }
    }

    public void Dispose()
    {
        Stop();
        _pollTimer.Tick -= OnPollTick;
        _watchlistSubscription?.Dispose();
        _cts?.Dispose();
    }
}
