using Meridian.Contracts.Api;
using Meridian.Wpf.Contracts;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class TickerStripViewModelTests
{
    [Fact]
    public void PollAllSymbolsAsync_ReadsEverySymbolInOneRequest()
    {
        WpfTestThread.Run(async () =>
        {
            var remoteClient = new FakeRemoteWorkstationClient
            {
                Quotes = CreateSnapshot(
                    CreateQuote("MSFT", bid: 185.02m, ask: 185.04m, sessionLast: 185.01m),
                    CreateQuote("SPY", bid: 502.10m, ask: 502.15m, sessionLast: 502.12m))
            };
            using var viewModel = CreateViewModel(remoteClient, "SPY", "MSFT");

            await viewModel.PollAllSymbolsAsync();

            remoteClient.GetInvocationCount.Should().Be(1);
            remoteClient.LastGetEndpoint.Should().Be("/api/data/quotes-snapshot?symbols=SPY%2CMSFT");
            viewModel.Items.Select(item => (item.Symbol, item.BidText, item.AskText, item.LastText))
                .Should()
                .Equal(
                    ("SPY", "502.10", "502.15", "502.12"),
                    ("MSFT", "185.02", "185.04", "185.01"));
        });
    }

    [Fact]
    public void PollAllSymbolsAsync_UsesMidPriceFallbackWhenNoSessionTradeIsAvailable()
    {
        WpfTestThread.Run(async () =>
        {
            var remoteClient = new FakeRemoteWorkstationClient
            {
                Quotes = CreateSnapshot(CreateQuote("MSFT", bid: 185.02m, ask: 185.04m, sessionLast: null))
            };
            using var viewModel = CreateViewModel(remoteClient, "MSFT");

            await viewModel.PollAllSymbolsAsync();

            viewModel.Items.Should().ContainSingle().Which.LastText.Should().Be("185.03");
        });
    }

    [Fact]
    public void PollAllSymbolsAsync_WhenLastPriceFalls_ShowsADowntick()
    {
        WpfTestThread.Run(async () =>
        {
            var remoteClient = new FakeRemoteWorkstationClient
            {
                Quotes = CreateSnapshot(CreateQuote("SPY", bid: 99m, ask: 101m, sessionLast: 99.5m))
            };
            using var viewModel = CreateViewModel(remoteClient, "SPY");
            viewModel.UpdateSymbol("SPY", 99m, 101m, 100m, uptick: true);
            var uptickColor = viewModel.Items[0].PriceColor;

            await viewModel.PollAllSymbolsAsync();

            viewModel.Items[0].LastText.Should().Be("99.50");
            viewModel.Items[0].PriceColor.Should().NotBeSameAs(uptickColor);
        });
    }

    [Fact]
    public void PollAllSymbolsAsync_WhenRemoteReturnsNonSuccess_DoesNotMutateTickerItems()
    {
        WpfTestThread.Run(async () =>
        {
            var remoteClient = new FakeRemoteWorkstationClient { IsSuccess = false };
            using var viewModel = CreateViewModel(remoteClient, "SPY");

            await viewModel.PollAllSymbolsAsync();

            remoteClient.GetInvocationCount.Should().Be(1);
            viewModel.Items.Should().ContainSingle().Which.LastText.Should().Be("--");
        });
    }

    [Fact]
    public void PollAllSymbolsAsync_WhenServerHasNoQuoteForASymbolYet_LeavesThatSymbolAlone()
    {
        WpfTestThread.Run(async () =>
        {
            var remoteClient = new FakeRemoteWorkstationClient
            {
                Quotes = CreateSnapshot(CreateQuote("SPY", bid: 99m, ask: 101m, sessionLast: 100m))
            };
            using var viewModel = CreateViewModel(remoteClient, "NEW", "SPY");

            await viewModel.PollAllSymbolsAsync();

            viewModel.Items.Select(item => item.LastText).Should().Equal("--", "100.00");
        });
    }

    [Fact]
    public void PollAllSymbolsAsync_WhenASymbolLeavesTheStripDuringTheRead_DoesNotBringItBack()
    {
        WpfTestThread.Run(async () =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remoteClient = new FakeRemoteWorkstationClient
            {
                ResponseGate = gate,
                Quotes = CreateSnapshot(CreateQuote("SPY", bid: 99m, ask: 101m, sessionLast: 100m))
            };
            using var viewModel = CreateViewModel(remoteClient, "SPY");

            var poll = viewModel.PollAllSymbolsAsync();
            viewModel.Items.Clear();
            gate.SetResult();
            await poll;

            viewModel.Items.Should().BeEmpty();
        });
    }

    [Fact]
    public void PollSymbolsAsync_ForwardsCancellationToRemoteWorkstationClient()
    {
        WpfTestThread.Run(async () =>
        {
            var remoteClient = new FakeRemoteWorkstationClient();
            using var viewModel = CreateViewModel(remoteClient, "SPY");
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var act = () => viewModel.PollSymbolsAsync(["SPY"], cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            remoteClient.LastCancellationWasRequested.Should().BeTrue();
        });
    }

    [Fact]
    public void PollAllSymbolsAsync_WithNoSymbols_MakesNoRequest()
    {
        WpfTestThread.Run(async () =>
        {
            var remoteClient = new FakeRemoteWorkstationClient();
            using var viewModel = CreateViewModel(remoteClient);

            await viewModel.PollAllSymbolsAsync();

            remoteClient.GetInvocationCount.Should().Be(0, "an empty filter would ask for every symbol");
        });
    }

    /// <summary>
    /// Builds the payload shape <c>GET /api/data/quotes-snapshot</c> returns.
    /// </summary>
    private static QuotesSnapshotResponse CreateSnapshot(params QuotesSnapshotItem[] quotes)
        => new(new DateTimeOffset(2026, 1, 5, 15, 30, 0, TimeSpan.Zero), quotes.Length, quotes);

    private static QuotesSnapshotItem CreateQuote(string symbol, decimal bid, decimal ask, decimal? sessionLast)
    {
        var timestamp = new DateTimeOffset(2026, 1, 5, 15, 30, 0, TimeSpan.Zero);
        var session = sessionLast is { } last
            ? new SessionStatsDto(
                SessionDate: "2026-01-05",
                Open: last,
                High: last,
                Low: last,
                Last: last,
                Volume: 100,
                Vwap: last,
                TradeCount: 1,
                Change: 0m,
                ChangePercent: 0m,
                FirstTradeAt: timestamp,
                LastTradeAt: timestamp)
            : null;

        return new QuotesSnapshotItem(
            Symbol: symbol,
            Timestamp: timestamp,
            BidPrice: bid,
            BidSize: 100,
            AskPrice: ask,
            AskSize: 100,
            MidPrice: (bid + ask) / 2m,
            Spread: ask - bid,
            LastPrice: sessionLast,
            LastSize: null,
            LastTradeTimestamp: null,
            SequenceNumber: 1,
            StreamId: null,
            Venue: null,
            Session: session);
    }

    private static TickerStripViewModel CreateViewModel(
        IRemoteWorkstationClient remoteClient,
        params string[] symbols)
    {
        var viewModel = new TickerStripViewModel(
            WpfServices.MessagingService.Instance,
            Meridian.Ui.Services.SymbolManagementService.Instance,
            WpfServices.ConfigService.Instance,
            remoteClient);
        foreach (var symbol in symbols)
        {
            viewModel.Items.Add(new TickerItemViewModel { Symbol = symbol });
        }

        return viewModel;
    }

    [Fact]
    public void PollAllSymbolsAsync_DoesNotOverlapAndReleasesGuardAfterCompletion()
    {
        WpfTestThread.Run(async () =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remoteClient = new FakeRemoteWorkstationClient
            {
                ResponseGate = gate,
                Quotes = CreateSnapshot(CreateQuote("SPY", bid: 99m, ask: 101m, sessionLast: 100m))
            };
            using var viewModel = CreateViewModel(remoteClient, "SPY");

            var firstPoll = viewModel.PollAllSymbolsAsync();
            firstPoll.IsCompleted.Should().BeFalse();
            await viewModel.PollAllSymbolsAsync();
            remoteClient.GetInvocationCount.Should().Be(1, "a timer tick must not overlap the pending read");

            gate.SetResult();
            await firstPoll;
            await viewModel.PollAllSymbolsAsync();
            remoteClient.GetInvocationCount.Should().Be(2, "completed polling must release its guard");
        });
    }

    private sealed class FakeRemoteWorkstationClient : IRemoteWorkstationClient
    {
        public string BaseUrl { get; private set; } = "http://remote.test";
        public bool IsSuccess { get; init; } = true;
        public QuotesSnapshotResponse? Quotes { get; init; }
        public string? LastGetEndpoint { get; private set; }
        public bool LastCancellationWasRequested { get; private set; }
        public TaskCompletionSource? ResponseGate { get; init; }
        public int GetInvocationCount { get; private set; }

        public void Configure(string serviceUrl, int timeoutSeconds = 30, int backfillTimeoutMinutes = 60)
            => BaseUrl = serviceUrl;

        public Task<bool> CheckHealthEndpointAsync(CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<ServiceHealthResult> CheckHealthAsync(CancellationToken ct = default)
            => Task.FromResult(ServiceHealthResult.Healthy(isConnected: true, latencyMs: 1));

        public Task<StatusResponse?> GetStatusAsync(CancellationToken ct = default)
            => Task.FromResult<StatusResponse?>(null);

        public Task<ApiResponse<StatusResponse>> GetStatusWithResponseAsync(CancellationToken ct = default)
            => Task.FromResult(ApiResponse<StatusResponse>.Fail("Not configured"));

        public Task<T?> GetAsync<T>(string endpoint, CancellationToken ct = default)
            where T : class
            => Task.FromResult<T?>(null);

        public async Task<ApiResponse<T>> GetWithResponseAsync<T>(string endpoint, CancellationToken ct = default)
            where T : class
        {
            LastGetEndpoint = endpoint;
            GetInvocationCount++;
            LastCancellationWasRequested = ct.IsCancellationRequested;
            ct.ThrowIfCancellationRequested();
            if (ResponseGate is not null)
                await ResponseGate.Task.WaitAsync(ct);

            if (!IsSuccess || Quotes is not T typedQuotes)
            {
                return ApiResponse<T>.Fail("Remote unavailable", statusCode: 503);
            }

            return ApiResponse<T>.Ok(typedQuotes);
        }

        public Task<T?> PostAsync<T>(string endpoint, object? body = null, CancellationToken ct = default)
            where T : class
            => Task.FromResult<T?>(null);

        public Task<ApiResponse<T>> PostWithResponseAsync<T>(
            string endpoint,
            object? body = null,
            CancellationToken ct = default) where T : class
            => Task.FromResult(ApiResponse<T>.Fail("Not configured"));

        public Task<ApiResponse<T>> DeleteWithResponseAsync<T>(string endpoint, CancellationToken ct = default)
            where T : class
            => Task.FromResult(ApiResponse<T>.Fail("Not configured"));

        public void Dispose()
        {
        }
    }
}
