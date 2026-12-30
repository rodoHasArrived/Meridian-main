using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.FixedIncome;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Infrastructure.Adapters.TwelveData;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

public sealed partial class RequestPlanCertificationTests
{
    private static void HistoryTransport(Assessment plan, ProviderSimulation sim, Dispatch wire, string endpoint)
    {
        plan.Check(Endpoint, sim.Complete, endpoint);
        plan.Check(Parameters, sim.Complete && wire.Exact, "exact-query-no-extra-fields");
        plan.Authorization(sim.Complete && wire.Exact);
        plan.Check(Budget, wire.Reserved && wire.Sent == sim.Scenario.Steps.Count, "units-visible-before-send");
    }

    private static async Task Alpha(Assessment plan, CancellationToken ct)
    {
        const string body = """
            {"Meta Data":{"2. Symbol":"ZZSYN1","4. Output Size":"Full size"},"Time Series (Daily)":{
            "2024-01-03":{"1. open":"50","2. high":"52","3. low":"49","4. close":"50","5. adjusted close":"25","6. volume":"10","7. dividend amount":"0","8. split coefficient":"1"},
            "2024-01-02":{"1. open":"100","2. high":"102","3. low":"98","4. close":"100","5. adjusted close":"50","6. volume":"7","7. dividend amount":"0","8. split coefficient":"1"}}}
            """;
        var step = new SimulationStep("GET", "/query", 200, body, Query: new Dictionary<string, string>
        {
            ["function"] = "TIME_SERIES_DAILY_ADJUSTED",
            ["symbol"] = Symbol,
            ["outputsize"] = "full",
            ["apikey"] = Key
        }, AdvanceClockTicks: TimeSpan.FromSeconds(15).Ticks);
        using var sim = new ProviderSimulation(new("alpha-adjusted-request", 1, "www.alphavantage.co",
            [step, step with { Body = body.Replace(Symbol, "ZZOTHER", StringComparison.Ordinal) }, step]));
        var wire = new Dispatch(sim);
        using var client = new HttpClient(wire);
        using var registry = new RateLimiterRegistry(timeProvider: sim.Clock);
        using var provider = new AlphaVantageHistoricalDataProvider(Key, client, rateLimiterRegistry: registry);
        wire.Usage = () => provider.GetRateLimitInfo().RequestsMade;
        var cancelled = await RefusesCancelled(token => provider.GetDailyBarsAsync(Symbol, Day, Day, token));
        cancelled &= wire.Sent == 0;
        var rows = await provider.GetDailyBarsAsync(Symbol, Day, Day, ct);
        var bar = Assert.Single(rows);
        var rejected = false;
        try
        { await provider.GetDailyBarsAsync(Symbol, Day, Day, ct); }
        catch (DataProviderException) { rejected = true; }

        cancelled &= await Interrupted(wire, token => provider.GetDailyBarsAsync(Symbol, Day, Day, token), ct);
        plan.Check(Cancellation, cancelled, "cancel-before-dispatch-and-after-response");
        HistoryTransport(plan, sim, wire, "daily-adjusted-full");
        Assert.Equal(Symbol, bar.Symbol);
        plan.Unverified(Instrument, "ticker-only-no-independent-class");
        plan.Check(Window, bar.SessionDate == Day, "full-history-clipped-to-single-date");
        plan.Check(Progress, sim.Complete && wire.Sent == 3, "one-call-per-full-history");
        plan.Check(Basis, bar.PriceBasis == HistoricalPriceBasis.FullyAdjusted && bar.Close == 50m &&
            bar.TradedQuantity == 7m, "adjusted-price-reported-volume");
        plan.Check(Identity, rejected && sim.Complete, "reject-other-symbol");
        await plan.VerifyBarRetention(rows, ct);
        plan.Observe(sim.ScenarioDigest, new { bar.Symbol, bar.SessionDate, bar.PriceBasis, bar.Close, bar.TradedQuantity, rejected, wire.Sent });
    }

    private static async Task Twelve(Assessment plan, CancellationToken ct)
    {
        static SimulationStep Page(string from, string through, string observed) =>
            new("GET", "/time_series", 200, """
                {"status":"ok","meta":{"symbol":"ZZSYN1","interval":"1day","currency":"USD","exchange":"NASDAQ","type":"Common Stock"},
                 "values":[{"datetime":"DATE","open":"100","high":"102","low":"98","close":"101","volume":"0.375"}]}
                """.Replace("DATE", observed, StringComparison.Ordinal), Query: new Dictionary<string, string>
            {
                ["symbol"] = "ZZSYN1:NASDAQ",
                ["interval"] = "1day",
                ["start_date"] = from,
                ["end_date"] = through + " 23:59:59",
                ["outputsize"] = "5000",
                ["format"] = "JSON",
                ["adjust"] = "splits",
                ["apikey"] = Key
            }, AdvanceClockTicks: TimeSpan.FromSeconds(9).Ticks);

        // Independent calendar bounds: 5000 dates, then the shared boundary and one new date.
        var first = Page("2010-04-28", "2024-01-04", "2010-04-28");
        var last = Page("2024-01-04", "2024-01-05", "2024-01-05");
        using var sim = new ProviderSimulation(new("twelve-qualified-request", 1, "api.twelvedata.com",
            [first, last, first, last with { Body = last.Body.Replace("NASDAQ", "NYSE", StringComparison.Ordinal) }, first]));
        var wire = new Dispatch(sim);
        using var client = new HttpClient(wire);
        using var registry = new RateLimiterRegistry(timeProvider: sim.Clock);
        using var provider = new TwelveDataHistoricalDataProvider(Key, client, rateLimiterRegistry: registry);
        wire.Usage = () => provider.GetRateLimitInfo().RequestsMade;
        var start = new DateOnly(2010, 4, 28);
        var end = new DateOnly(2024, 1, 5);
        Task<IReadOnlyList<HistoricalBar>> Fetch(CancellationToken token) =>
            provider.GetDailyBarsAsync("ZZSYN1:NASDAQ", start, end, token);
        var cancelled = await RefusesCancelled(Fetch) && wire.Sent == 0;
        var rows = await Fetch(ct);
        var rejected = false;
        try
        { await Fetch(ct); }
        catch (DataProviderException) { rejected = true; }

        cancelled &= await Interrupted(wire, Fetch, ct);
        HistoryTransport(plan, sim, wire, "time-series-daily-splits");
        plan.Check(Instrument, rows.Count == 2 && rows.All(b => b.Symbol == "ZZSYN1:NASDAQ"), "qualified-stock");
        plan.Check(Window, sim.Complete && rows.Select(b => b.SessionDate).SequenceEqual([start, end]), "5000-plus-one-date");
        plan.Check(Progress, wire.Sent == 5 && sim.Complete, "contiguous-bounded-pages");
        plan.Check(Basis, rows.Count == 2 && rows.All(b => b.PriceBasis == HistoricalPriceBasis.SplitAdjusted &&
            b.TradedQuantity == 0.375m && b.Close == 101m), "split-adjusted-fractional-quantity");
        plan.Check(Cancellation, cancelled && rejected && sim.Complete, "interrupted-and-wrong-final-page-refused");
        plan.Check(Identity, rejected && sim.Complete, "reject-wrong-venue");
        await plan.VerifyBarRetention(rows, ct);
        plan.Observe(sim.ScenarioDigest, new { rows = rows.Select(b => new { b.SessionDate, b.PriceBasis, b.TradedQuantity, b.Close }), rejected, wire.Sent });
    }

    private static async Task Fred(Assessment plan, CancellationToken ct)
    {
        const string day = "2024-01-02";
        const string asOf = "2024-01-03";
        var body = FredFixedIncomeFixture.Page(asOf, day, day, FredFixedIncomeFixture.Row(day, "5.25", asOf));
        var metadata = new SimulationStep("GET", "/fred/series", 200, FredFixedIncomeFixture.Metadata(asOf),
            Query: new Dictionary<string, string>
            {
                ["series_id"] = "SOFR",
                ["api_key"] = Key,
                ["file_type"] = "json",
                ["realtime_start"] = asOf,
                ["realtime_end"] = asOf
            });
        var step = new SimulationStep("GET", "/fred/series/observations", 200, body, Query: new Dictionary<string, string>
        {
            ["series_id"] = "SOFR",
            ["api_key"] = Key,
            ["file_type"] = "json",
            ["sort_order"] = "asc",
            ["observation_start"] = "2024-01-02",
            ["observation_end"] = "2024-01-02",
            ["realtime_start"] = "2024-01-03",
            ["realtime_end"] = "2024-01-03",
            ["units"] = "lin",
            ["output_type"] = "1",
            ["offset"] = "0",
            ["limit"] = "100000"
        });
        using var sim = new ProviderSimulation(new("fred-vintage-request", 1, "api.stlouisfed.org",
            [metadata, step, metadata, step with { Body = body.Replace("\"count\":1", "\"count\":2", StringComparison.Ordinal) },
             metadata, step with { Body = FredFixedIncomeFixture.Page(asOf, day, day,
                 FredFixedIncomeFixture.Row(day, "5.25", "2024-01-04")) }, metadata]));
        var wire = new Dispatch(sim);
        using var client = new HttpClient(wire);
        using var provider = new FredHistoricalDataProvider(Key, client);
        wire.Usage = () => provider.GetRateLimitInfo().RequestsMade;
        var series = new FredEconomicSeriesDefinition("SOFR", "SOFR", BondMarketObservationKind.Fixing,
            BondMarketValueUnit.Percent, "synthetic-fred", "USD");
        Task<FredEconomicObservationsResult> Fetch(CancellationToken token) =>
            provider.GetEconomicObservationsAsync(series, Day, Day, Day.AddDays(1), token);
        var cancelled = await RefusesCancelled(Fetch) && wire.Sent == 0;
        var result = await Fetch(ct);
        var row = Assert.Single(result.Observations);
        var truncated = await Record.ExceptionAsync(() => Fetch(ct)) is InvalidDataException;
        var future = await Record.ExceptionAsync(() => Fetch(ct)) is InvalidDataException;

        cancelled &= await Interrupted(wire, Fetch, ct);
        HistoryTransport(plan, sim, wire, "vintage-bound-economic-series");
        plan.Check(Instrument, row.SeriesKey == "SOFR" && row.Kind == BondMarketObservationKind.Fixing, "sofr-fixing");
        plan.Check(Window, sim.Complete && row.EconomicDate == Day && row.SourceVintageDate == Day.AddDays(1) && future,
            "economic-date-and-vintage");
        plan.Check(Basis, row.Unit == BondMarketValueUnit.Percent && row.Value == 5.25m, "native-percent-no-volume");
        plan.Check(Progress, truncated && sim.Complete, "truncated-population-refused");
        plan.Check(Cancellation, cancelled && truncated, "interrupted-and-truncated-refused");
        // The observations endpoint does not independently echo a series identifier.
        plan.Unverified(Durable, "raw-response-digest-no-retention-proof");
        plan.Unverified(Identity, "request-bound-series-no-independent-echo");
        plan.Observe(sim.ScenarioDigest, new { row.EconomicDate, row.SourceVintageDate, row.Value, row.Unit, result.ResponseSha256, truncated, future, wire.Sent });
    }
}
