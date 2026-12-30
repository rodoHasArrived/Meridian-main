#if IBAPI_SMOKE
using System.Globalization;
using IBApi;
using Meridian.Contracts.Configuration;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class IBHistoricalPacingTests : IDisposable
{
    private static readonly DateTimeOffset End = new(2024, 3, 1, 18, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(End);
    private readonly EnhancedIBConnectionManager _manager;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));

    public IBHistoricalPacingTests()
    {
        var publisher = new TestMarketEventPublisher();
        _manager = new(new IBCallbackRouter(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher, null)), enableHeartbeat: false)
        {
            HistoricalAdmission = new(_clock)
        };
    }

    [Fact]
    public async Task ProvidersAndDirectCallsShareIdentityAndDisconnectCancelsQueuedCalls()
    {
        await _manager.ConnectAsync(_timeout.Token);
        using var first = new IBHistoricalDataProvider(_manager) { Clock = _clock };
        using var second = new IBHistoricalDataProvider(_manager) { Clock = _clock };
        var sent = new List<EClientSocket.HistoryRequest>();
        _manager.SmokeSocket.OnHistoryRequest = r =>
        {
            sent.Add(r);
            _manager.historicalData(r.Id, new Bar
            {
                Time = End.AddSeconds(-5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                Open = 49, High = 52, Low = 48, Close = 50, Volume = 100
            });
            _manager.historicalDataEnd(r.Id, "", "");
        };
        var start = End.AddMinutes(-10);
        await first.GetIntradayBarsAsync("abc", start, End, "5 secs", _timeout.Token);
        var wire = Assert.Single(sent);
        var retry = second.GetIntradayBarsAsync("ABC", start, End, "5 secs", _timeout.Token);
        var direct = _manager.RequestHistoricalDataAsync(
            new SymbolConfig("ABC", SecurityType: "STK", Exchange: "SMART", Currency: "USD"),
            wire.End, wire.Duration, wire.Size, wire.Measurement, false, _timeout.Token);
        Assert.False(retry.IsCompleted);
        Assert.False(direct.IsCompleted);
        await second.GetIntradayBarsAsync("XYZ", start, End, "5 secs", _timeout.Token);
        Assert.Equal(2, first.GetRateLimitInfo().RequestsMade);
        await _manager.DisconnectAsync(_timeout.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => direct.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, sent.Count);
        Assert.Equal(2, second.GetRateLimitInfo().RequestsMade);
    }

    [Fact]
    public async Task ConnectionWideRateErrorPausesBarRequestsWithoutARequestId()
    {
        await _manager.ConnectAsync(_timeout.Token);
        _manager.SmokeSocket.OnHistoryRequest = r => _manager.historicalDataEnd(r.Id, "", "");
        _manager.error(-1, 0, 100, "Max rate of messages per second exceeded", "");
        var read = _manager.RequestHistoricalDataAsync(new SymbolConfig("XYZ"), "", "1 D",
            "1 day", "ADJUSTED_LAST", true, _timeout.Token);
        Assert.False(read.IsCompleted);
        Assert.Equal(0, _manager.HistoricalAdmission.Snapshot().RequestsMade);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await read.WaitAsync(_timeout.Token);
        Assert.Equal(1, _manager.HistoricalAdmission.Snapshot().RequestsMade);
    }

    [Fact]
    public async Task PacingRejectionBlocksOtherCallersAndRetryIsMeteredAgain()
    {
        await _manager.ConnectAsync(_timeout.Token);
        using var provider = new IBHistoricalDataProvider(_manager) { Clock = _clock };
        var attempts = 0;
        var started = 0;
        using var scope = new HistoricalBackfillRequestScope(_ => 0, (_, _) => Task.CompletedTask,
            _ => started++, _ => { }, (_, _, _) => { }, true);
        _manager.SmokeSocket.OnHistoryRequest = r =>
        {
            if (++attempts == 1)
            {
                _manager.error(r.Id, 0, 162, "Historical data query pacing violation", "");
                return;
            }
            _manager.historicalData(r.Id, new Bar
            {
                Time = "20240301", Open = 49, High = 52, Low = 48, Close = 50, Volume = 100
            });
            _manager.historicalDataEnd(r.Id, "", "");
        };
        var day = new DateOnly(2024, 3, 1);
        var result = provider.GetDailyBarsAsync("ABC", day, day, _timeout.Token);
        Assert.Equal(TimeSpan.FromSeconds(30), provider.GetRateLimitInfo().RetryAfter);
        using var cancel = new CancellationTokenSource();
        var other = _manager.RequestHistoricalDataAsync(new SymbolConfig("XYZ"), "", "1 D",
            "1 day", "ADJUSTED_LAST", true, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(1, attempts);
        Assert.Equal(1, started);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(await result.WaitAsync(_timeout.Token));
        Assert.Equal(2, attempts);
        Assert.Equal(2, started);
        Assert.Equal(2, provider.GetRateLimitInfo().RequestsMade);
        Assert.False(provider.GetRateLimitInfo().IsLimited);
    }

    public void Dispose()
    {
        _manager.Dispose();
        _timeout.Dispose();
    }
}
#endif
