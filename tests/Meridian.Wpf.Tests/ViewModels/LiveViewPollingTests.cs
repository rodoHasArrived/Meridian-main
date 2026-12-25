using System.Net;
using System.Net.Http;
using Meridian.Ui.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// The order book and live data views used to cancel the previous request on every timer tick, so a
/// server slower than the tick never delivered. The scheduling rule itself is covered on every
/// platform by SingleFlightRefreshTests; these tests cover how the two view models use it.
/// </summary>
public sealed class LiveViewPollingTests
{
    [Fact]
    public void OrderBook_TicksDuringASlowRequest_DoNotCancelIt()
    {
        WpfTestThread.Run(async () =>
        {
            var server = new GatedServer("SPY");
            using var viewModel = CreateOrderBook(server);
            viewModel.SelectedSymbol = "SPY";
            await viewModel.ActivateAsync();
            _ = viewModel.RefreshOrderBookAsync();
            await server.GateReached.WaitAsync(Limit);

            for (var tick = 0; tick < 5; tick++)
                await viewModel.RefreshOrderBookAsync();

            server.RequestCount.Should().Be(1);
            server.GatedRequestWasCancelled.Should().BeFalse();
            server.Release();
            await WaitUntilAsync(() => viewModel.Bids.Count == 1);
            viewModel.Bids[0].RawPrice.Should().Be(100m);
        });
    }

    [Fact]
    public void OrderBook_AnswerForThePreviousSymbol_NeverReplacesTheNewSymbolsLadder()
    {
        WpfTestThread.Run(async () =>
        {
            var server = new GatedServer("SPY");
            using var viewModel = CreateOrderBook(server);
            viewModel.SelectedSymbol = "SPY";
            await viewModel.ActivateAsync();
            var stale = viewModel.RefreshOrderBookAsync();
            await server.GateReached.WaitAsync(Limit);

            viewModel.SelectedSymbol = "MSFT";
            _ = viewModel.RefreshOrderBookAsync();
            await WaitUntilAsync(() => viewModel.Bids.Count == 1);
            server.Release();
            await stale.WaitAsync(Limit);
            await Task.Delay(50);

            viewModel.Bids.Should().ContainSingle().Which.RawPrice.Should().Be(200m);
        });
    }

    [Fact]
    public void LiveData_TicksDuringASlowRequest_DoNotCancelIt()
    {
        WpfTestThread.Run(async () =>
        {
            var server = new GatedServer("SPY");
            using var viewModel = CreateLiveData(server);
            viewModel.SelectSymbol("SPY");
            await viewModel.ActivateAsync();
            _ = viewModel.RefreshLiveDataAsync();
            await server.GateReached.WaitAsync(Limit);

            for (var tick = 0; tick < 5; tick++)
                await viewModel.RefreshLiveDataAsync();

            server.RequestCount.Should().Be(1);
            server.GatedRequestWasCancelled.Should().BeFalse();
            server.Release();
            await WaitUntilAsync(() => viewModel.LiveEvents.Count == 1);
            viewModel.LiveEvents[0].RawPrice.Should().Be(100m);
        });
    }

    [Fact]
    public void LiveData_AnswerForThePreviousSymbol_NeverJoinsTheNewSymbolsFeed()
    {
        WpfTestThread.Run(async () =>
        {
            var server = new GatedServer("SPY");
            using var viewModel = CreateLiveData(server);
            viewModel.SelectSymbol("SPY");
            await viewModel.ActivateAsync();
            var stale = viewModel.RefreshLiveDataAsync();
            await server.GateReached.WaitAsync(Limit);

            viewModel.SelectSymbol("MSFT");
            _ = viewModel.RefreshLiveDataAsync();
            await WaitUntilAsync(() => viewModel.LiveEvents.Count == 1);
            server.Release();
            await stale.WaitAsync(Limit);
            await Task.Delay(50);

            viewModel.LiveEvents.Should().ContainSingle().Which.RawPrice.Should().Be(200m);
        });
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static OrderBookViewModel CreateOrderBook(GatedServer server)
        => new(
            WpfServices.StatusService.Instance,
            WpfServices.ConnectionService.Instance,
            WpfServices.LoggingService.Instance,
            new HttpClient(server));

    private static LiveDataViewerViewModel CreateLiveData(GatedServer server)
        => new(
            WpfServices.StatusService.Instance,
            WpfServices.ConnectionService.Instance,
            WpfServices.LoggingService.Instance,
            WpfServices.NotificationService.Instance,
            SymbolManagementService.Instance,
            WpfServices.TearOffPanelService.Instance,
            WpfServices.ConfigService.Instance,
            new HttpClient(server));

    /// <summary>
    /// Holds every request for one symbol until released, and answers it even after cancellation,
    /// like a response already on the wire. Other symbols are answered at once.
    /// </summary>
    private sealed class GatedServer(string gatedSymbol) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requestCount;
        private CancellationToken _gatedToken;

        public Task GateReached => _reached.Task;

        public int RequestCount => Volatile.Read(ref _requestCount);

        public bool GatedRequestWasCancelled => _gatedToken.IsCancellationRequested;

        public void Release() => _release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            var gated = request.RequestUri!.ToString().Contains(gatedSymbol, StringComparison.Ordinal);
            if (gated)
            {
                _gatedToken = cancellationToken;
                _reached.TrySetResult();
                await _release.Task;
            }

            var price = gated ? 100 : 200;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""
                    {
                      "bids": [{ "price": {{price}}, "size": 10 }],
                      "asks": [{ "price": {{price + 1}}, "size": 10 }],
                      "trades": [{ "symbol": "X", "price": {{price}}, "size": 1, "timestamp": "2026-03-02T14:30:00Z", "sequenceNumber": 1, "aggressor": "Buy" }],
                      "quote": null
                    }
                    """)
            };
        }
    }
}
