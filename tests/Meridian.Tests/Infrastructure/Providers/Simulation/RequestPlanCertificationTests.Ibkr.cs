using System.Text.Json;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Xunit;
#if IBAPI_SMOKE
using IBApi;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
#endif

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

public sealed partial class RequestPlanCertificationTests
{
    private static async Task Ibkr(Assessment plan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var today = new DateOnly(2024, 1, 4);
        var fixture = CertificationReportStore.Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Symbol,
            Day,
            today,
            measurement = "ADJUSTED_LAST",
            end = "",
            duration = "3 D",
            size = "1 day",
            security = "STK",
            venue = "SMART",
            currency = "USD",
            close = 101m,
            quantity = 0.375m
        }));
        var window = IBHistoricalWindow.Daily(Day, Day, today);
        var end = new DateTimeOffset(2024, 1, 4, 18, 0, 0, TimeSpan.Zero);
        var start = end.AddHours(-42);
        var pages = IBHistoricalWindow.Intraday(start, end, "1 min", end).Take(3).ToArray();
        plan.Check(Progress, pages.Length == 2 && pages[0].End == end && pages[0].Start == pages[1].End &&
            pages[1].Start == start && pages.All(p => p.End > p.Start && p.Duration == "1 D"), "42-hour-cursor");
        plan.Check(Window, window.Start == window.End && window.Duration == "3 D" &&
            window.EndDateTime.Length == 0 && DateOnly.FromDateTime(window.Start.UtcDateTime) == Day, "present-anchor-clipping");
        plan.Unverified(Credential, "gateway-entitlement-unknown");
        plan.Unverified(Identity, "request-id-no-independent-contract-echo");
#if IBAPI_SMOKE
        var clock = new FakeTimeProvider(end);
        var publisher = new TestMarketEventPublisher();
        using var manager = new EnhancedIBConnectionManager(new IBCallbackRouter(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher, null)), enableHeartbeat: false) { HistoricalAdmission = new(clock) };
        await manager.ConnectAsync(ct);
        using var provider = new IBHistoricalDataProvider(manager) { Clock = clock };
        var requests = new List<EClientSocket.HistoryRequest>();
        var reserved = false;
        manager.SmokeSocket.OnHistoryRequest = r =>
        {
            requests.Add(r);
            reserved = provider.GetRateLimitInfo().RequestsMade == 1;
            foreach (var date in new[] { "20240102", "20240103" })
                manager.historicalData(r.Id, new Bar { Time = date, Open = 100, High = 102, Low = 99, Close = 101, Volume = 0.375m });
            manager.historicalDataEnd(r.Id, "", "");
        };
        var cancelled = await RefusesCancelled(token => provider.GetDailyBarsAsync(Symbol, Day, Day, token));
        cancelled &= requests.Count == 0;
        var row = Assert.Single(await provider.GetDailyBarsAsync(Symbol, Day, Day, ct));
        var wire = Assert.Single(requests);
        plan.Check(Endpoint, wire.Measurement == "ADJUSTED_LAST" && !wire.Streaming, "historical-adjusted-last");
        plan.Check(Instrument, wire.Contract is { Symbol: Symbol, SecType: "STK", Exchange: "SMART", Currency: "USD" }, "smart-usd-equity");
        plan.Check(Parameters, wire is { End: "", Duration: "3 D", Size: "1 day", RegularHours: 1, Format: 2 } &&
            row.SessionDate == Day, "empty-end-regular-hours");
        plan.Check(Budget, reserved, "socket-budget-before-callback");
        plan.Check(Basis, row.PriceBasis == HistoricalPriceBasis.FullyAdjusted && row.TradedQuantity == 0.375m &&
            row.Close == 101m, "fully-adjusted-fractional");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var interrupted = false;
        manager.SmokeSocket.OnHistoryRequest = r =>
        {
            manager.historicalData(r.Id, new Bar { Time = "20240102", Open = 100, High = 102, Low = 99, Close = 101, Volume = 1 });
            stop.Cancel();
        };
        try { await provider.GetDailyBarsAsync(Symbol, Day, Day, stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            interrupted = true;
        }
        plan.Check(Cancellation, cancelled && interrupted, "cancel-before-and-during-socket");
        await plan.VerifyBarRetention([row], ct);
        plan.Observe(fixture, new { wire.Measurement, wire.End, wire.Duration, wire.Size, row.SessionDate, row.PriceBasis, row.TradedQuantity, row.Close, reserved, pages });
#else
        await Task.CompletedTask;
        foreach (var name in new[] { Endpoint, Instrument, Parameters, Budget, Cancellation, Basis, Durable })
            plan.Unverified(name, "requires-ibapi-smoke", CertificationOutcome.Unsupported);
        plan.Observe(fixture, new { window, pages });
#endif
    }
}
