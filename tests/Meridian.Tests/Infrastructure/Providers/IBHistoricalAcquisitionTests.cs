#if IBAPI_SMOKE
using System.Globalization;
using IBApi;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Tests.TestHelpers;
using Meridian.Platform.Scheduling;
using Meridian.ProviderSdk;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class IBHistoricalAcquisitionTests : IDisposable
{
    private readonly EnhancedIBConnectionManager _manager;
    private readonly IBHistoricalDataProvider _provider;
    private readonly List<EClientSocket.HistoryRequest> _requests = [];
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));
    private static readonly DateTimeOffset End = new(2024, 3, 1, 18, 0, 0, TimeSpan.Zero);
    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = End;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly TestClock _clock = new();
    private static readonly DateOnly Today = DateOnly.FromDateTime(End.UtcDateTime);
    private static readonly DateOnly Monday = Today.AddDays(-7 - ((int)Today.DayOfWeek + 6) % 7);

    public IBHistoricalAcquisitionTests()
    {
        var publisher = new TestMarketEventPublisher();
        _manager = new(new IBCallbackRouter(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher, null)), enableHeartbeat: false);
        _provider = new(_manager) { Clock = _clock };
    }

    private async Task ConnectAsync(Func<int, Bar[]> respond, Action<int>? after = null)
    {
        await _manager.ConnectAsync(_timeout.Token);
        _manager.SmokeSocket.OnHistoryRequest = request =>
        {
            _requests.Add(request);
            foreach (var bar in respond(_requests.Count))
                _manager.historicalData(request.Id, bar);
            _manager.historicalDataEnd(request.Id, "", "");
            after?.Invoke(_requests.Count);
        };
    }

    private static Bar Row(string time, double close = 50) => new()
    {
        Time = time, Open = 49, High = 52, Low = 48, Close = close, Volume = 100, WAP = 49.75m, Count = 8
    };

    private static Bar Daily(DateOnly date, double close = 50)
        => Row(date.ToString("yyyyMMdd", CultureInfo.InvariantCulture), close);

    private static Bar Hour(int offset, double close = 50)
        => Row(End.AddHours(offset).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), close);

    [Fact]
    public async Task FractionalAdjustedVolumeSurvivesDailyProjectionAndReplay()
    {
        var row = Daily(Monday);
        row.Volume = 0.125m;
        await ConnectAsync(_ => [row]);
        var adjusted = Assert.Single(await _provider.GetAdjustedDailyBarsAsync("ABC", Monday, Monday, _timeout.Token));
        Assert.Equal(0L, adjusted.Volume);
        Assert.Equal(0.125m, adjusted.ExactVolume);
        Assert.Equal(0.125m, adjusted.ExactAdjustedVolume);
        var daily = adjusted.ToHistoricalBar();
        var json = System.Text.Json.JsonSerializer.Serialize(daily);
        var restored = System.Text.Json.JsonSerializer.Deserialize<HistoricalBar>(json)!;
        Assert.Equal(0.125m, restored.Quantity);
        Assert.Equal(6.25m, restored.Notional);
    }

    [Fact]
    public async Task IntradayTradeNotionalUsesReportedQuantity()
    {
        var rows = new[] { Hour(-3), Hour(-2), Hour(-1) };
        rows[0].Volume = 0.5m;
        rows[1].Volume = 1.25m;
        rows[2].Volume = 2.75m;
        for (var i = 0; i < rows.Length; i++)
        {
            var price = 100 + 10 * i;
            rows[i].Open = rows[i].High = rows[i].Low = rows[i].Close = price;
            rows[i].WAP = price;
        }
        await ConnectAsync(_ => rows);
        var bars = await FetchAsync(4);
        Assert.Equal(new long[] { 0, 1, 2 }, bars.Select(b => b.Volume));
        var volume = bars.Sum(b => b.Quantity);
        var notional = bars.Sum(b => b.VWAP * b.Quantity);
        Assert.Equal(4.5m, volume);
        Assert.Equal(517.5m, notional);
        Assert.Equal(115m, notional / volume);
    }

    [Fact]
    public async Task BoundaryConflictIncludesFractionalPart()
    {
        await ConnectAsync(i =>
        {
            var row = Hour(-24);
            row.Volume = i == 1 ? 1.25m : 1.75m;
            return [row, Hour(i == 1 ? -1 : -30)];
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => FetchAsync());
        Assert.Contains("Conflicting", error.Message);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("9223372036854775808")]
    public async Task InvalidTradeVolumeFailsAcquisition(string input)
    {
        var row = Hour(-1);
        row.Volume = decimal.Parse(input, CultureInfo.InvariantCulture);
        await ConnectAsync(_ => [row]);
        await Assert.ThrowsAsync<InvalidDataException>(() => FetchAsync(4));
    }

    [Fact]
    public async Task SingleDayClipsPresentAnchoredResponseAndRetainsAdjustedPrice()
    {
        await ConnectAsync(_ => [Daily(Monday.AddDays(1)), Daily(Monday), Daily(Monday), Daily(Monday.AddDays(-3))]);
        var bar = Assert.Single(await _provider.GetDailyBarsAsync("abc", Monday, Monday, _timeout.Token));
        var request = Assert.Single(_requests);
        Assert.Equal("STK", request.Contract.SecType);
        Assert.Equal("ABC", request.Contract.Symbol);
        Assert.Equal("", request.End);
        Assert.Equal("ADJUSTED_LAST", request.Measurement);
        Assert.Equal("1 day", request.Size);
        Assert.Equal(1, request.RegularHours);
        Assert.False(request.Streaming);
        Assert.Equal(Monday, bar.SessionDate);
        Assert.Equal(HistoricalPriceBasis.FullyAdjusted, bar.PriceBasis);
        Assert.Null(bar.ExactVolume);
        Assert.Equal(5000m, bar.Close * bar.Quantity);
    }

    [Fact]
    public async Task CurrentSessionIsProvisionalOnTheAdjustedRoute()
    {
        await ConnectAsync(_ => [Daily(Today)]);
        var acquisition = await HistoricalAcquisitionEvidence.AcquireAsync(_provider, "ABC", Today, Today, _timeout.Token);
        Assert.True(Assert.Single(acquisition.Bars).AggregateWindow!.IsPartial);
        Assert.Equal(HistoricalAcquisitionCompleteness.Partial, acquisition.Attestation.Completeness);
        Assert.Equal(HistoricalAcquisitionGap.OpenDailyWindow, Assert.Single(acquisition.Attestation.Gaps).Code);
        Assert.True(HistoricalAcquisitionEvidence.ServesDailySeries(_provider, "ibkr", null, HistoricalPriceBasis.FullyAdjusted));
        Assert.False(HistoricalAcquisitionEvidence.ServesDailySeries(_provider, "ibkr", null, HistoricalPriceBasis.Raw));
        Assert.Contains(((IHistoricalDataProvider)_provider).CoverageFeed, HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(_provider));
    }

    [Fact]
    public async Task AttestationSeparatesDuplicatesFromPresentAnchoredOverfetch()
    {
        await ConnectAsync(_ => [Daily(Monday), Daily(Monday), Daily(Monday.AddDays(1))]);
        var acquisition = await _provider.AcquireDailyBarsAsync("ABC", Monday, Monday, _timeout.Token);
        var evidence = acquisition.Attestation;
        Assert.Equal(HistoricalAcquisitionCompleteness.Complete, evidence.Completeness);
        Assert.Equal(2, evidence.RowsReceived);
        Assert.Equal(1, evidence.RowsAdmitted);
        Assert.Equal(1, evidence.DuplicateRowsCollapsed);
        Assert.Equal(HistoricalEvidenceRetention.NotRetained, evidence.Evidence);
    }

    [Fact]
    public async Task AdjustedReturnDoesNotReapplySplitOrDividend()
    {
        // A 2:1 split followed by a $1 dividend turns a $100 prior close
        // into a $49 adjusted reference. A $50 close earns 1/49.
        await ConnectAsync(_ => [Daily(Monday.AddDays(1)), Daily(Monday, 49)]);
        var bars = await _provider.GetAdjustedDailyBarsAsync("ABC", Monday, Monday.AddDays(1), _timeout.Token);
        Assert.Equal(2, bars.Count);
        Assert.All(bars, b => Assert.Equal(HistoricalPriceBasis.FullyAdjusted, b.AdjustedPriceBasis));
        Assert.Equal(1m / 49m, (bars[1].Close - bars[0].Close) / bars[0].Close);
    }

    [Fact]
    public async Task WeekendAbsenceIsAllowed()
    {
        await ConnectAsync(_ => []);
        var result = await _provider.AcquireDailyBarsAsync("ABC", Monday.AddDays(-2), Monday.AddDays(-1), _timeout.Token);
        Assert.Empty(result.Bars);
        Assert.Equal(HistoricalAcquisitionCompleteness.Empty, result.Attestation.Completeness);
    }

    [Fact]
    public async Task OmittedStartUsesFullSupportedLookback()
    {
        await ConnectAsync(_ => [Daily(Monday)]);
        Assert.Single(await _provider.GetDailyBarsAsync("ABC", null, Monday, _timeout.Token));
        Assert.Equal("1 Y", Assert.Single(_requests).Duration);
    }

    [Fact]
    public async Task MidnightRolloverCannotAttestStalePlan()
    {
        await ConnectAsync(_ => [Daily(Monday)], _ => _clock.Now = End.AddDays(1));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _provider.AcquireDailyBarsAsync("ABC", Monday, Monday, _timeout.Token));
    }

    [Fact]
    public async Task CalendarConfirmsHolidayAbsence()
    {
        await ConnectAsync(_ => []);
        using var provider = new IBHistoricalDataProvider(_manager) { Calendar = new TradingCalendar(), Clock = _clock };
        var holiday = new DateOnly(Today.Year, 1, 1);
        Assert.Empty(await provider.GetDailyBarsAsync("ABC", holiday, holiday, _timeout.Token));
    }

    [Fact]
    public async Task CalendarRejectsOmittedSessionInsideNonemptyResponse()
    {
        await ConnectAsync(_ => [Daily(Monday), Daily(Monday.AddDays(4))]);
        using var provider = new IBHistoricalDataProvider(_manager) { Calendar = new TradingCalendar(), Clock = _clock };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.GetDailyBarsAsync("ABC", Monday, Monday.AddDays(4), _timeout.Token));
    }

    [Fact]
    public async Task CancellationAfterAdjustedResponsePreventsProjection()
    {
        await ConnectAsync(_ => [Daily(Monday)], _ => _timeout.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _provider.GetDailyBarsAsync("ABC", Monday, Monday, _timeout.Token));
    }

    [Fact]
    public async Task EmptyWeekdayIsUnverified()
    {
        await ConnectAsync(_ => []);
        await Assert.ThrowsAsync<InvalidDataException>(() => _provider.GetDailyBarsAsync("ABC", Monday, Monday, _timeout.Token));
    }

    [Theory]
    [InlineData(51)]
    [InlineData(53)]
    public async Task ConflictingOrInvalidDailyPricesFail(int close)
    {
        await ConnectAsync(_ => [Daily(Monday), Daily(Monday, close)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _provider.GetDailyBarsAsync("ABC", Monday, Monday, _timeout.Token));
    }

    private Task<IReadOnlyList<IntradayBar>> FetchAsync(int hours = 42)
        => _provider.GetIntradayBarsAsync("ABC", End.AddHours(-hours), End, "1 min", _timeout.Token);

    [Fact]
    public async Task AdjacentPagesReconcileOnlyTheirSharedBoundary()
    {
        await ConnectAsync(i => i == 1 ? [Hour(-1), Hour(-24), Hour(-30, 51)] : [Hour(-24), Hour(-30), Hour(-43)]);
        var bars = await FetchAsync();
        Assert.Equal(2, _requests.Count);
        Assert.All(_requests, r =>
        {
            Assert.Equal("TRADES", r.Measurement);
            Assert.Equal(0, r.RegularHours);
            Assert.Equal(2, r.Format);
            Assert.Equal("1 D", r.Duration);
        });
        Assert.Equal("20240229-18:00:00", _requests[1].End);
        Assert.Equal(new[] { -30, -24, -1 }, bars.Select(b => (int)(b.Timestamp - End).TotalHours));
        Assert.All(bars, b => Assert.Equal(HistoricalPriceBasis.SplitAdjusted, b.PriceBasis));
        Assert.Equal(14925m, bars.Sum(b => b.VWAP * b.Volume));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("repeat")]
    [InlineData("conflict")]
    public async Task UnverifiedIntermediatePageNeverPublishesPartialBars(string mode)
    {
        await ConnectAsync(i => i == 1 ? [Hour(-1), Hour(-24)] : mode switch
        {
            "repeat" => [Hour(-1), Hour(-24)],
            "conflict" => [Hour(-24, 51), Hour(-30)],
            _ => []
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => FetchAsync(72));
        Assert.Equal(2, _requests.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationAtDispatchOrResponseBoundaryNeverReturnsBars(int cancelAt)
    {
        await ConnectAsync(i => [Hour(i == 1 ? -1 : -30)], i =>
        {
            if (i == cancelAt)
                _timeout.Cancel();
        });
        if (cancelAt == 0)
            _timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FetchAsync());
        Assert.Equal(cancelAt, _requests.Count);
    }

    [Fact]
    public async Task NoDataErrorIsNotRetriedAsPacing()
    {
        await ConnectAsync(_ => []);
        _manager.SmokeSocket.OnHistoryRequest = r => _manager.error(r.Id, 0, 162, "HMDS query returned no data", "");
        await Assert.ThrowsAsync<IBApiException>(() => FetchAsync());
    }

    public void Dispose()
    {
        _provider.Dispose();
        _manager.Dispose();
        _timeout.Dispose();
    }
}
#endif
