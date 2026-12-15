using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Adapters.Core;
using Serilog;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

public sealed partial class CrossProviderSimulationTests
{
    [Theory]
    [InlineData(100, 0)]
    [InlineData(105, 1)]
    public async Task WireMock_ComparableObservations_PreservePrimaryAndExposeConflict(decimal polygonClose, int expectedConflicts)
    {
        var date = new DateOnly(2026, 3, 2);
        const string symbol = "ZZSYN1";
        const string alpacaBody = """
            {"symbol":"ZZSYN1","bars":[{"t":"2026-03-02T05:00:00Z","o":100,"h":110,"l":90,"c":100,"v":100}],"next_page_token":null}
            """;
        var polygonBody = JsonSerializer.Serialize(new
        {
            ticker = symbol,
            queryCount = 1,
            resultsCount = 1,
            adjusted = true,
            status = "OK",
            request_id = "synthetic-comparison",
            results = new[] { new { t = new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                o = 100m, h = 110m, l = 90m, c = polygonClose, v = 100m, n = 1 } }
        });
        var clock = new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero);
        using var alpaca = new ProviderSimulation(new("comparable-alpaca-" + polygonClose, 1, "data.alpaca.markets", [
            new("GET", "/v2/stocks/ZZSYN1/bars", 200, alpacaBody, "adjustment", "split")], ClockUtc: clock));
        using var polygon = new ProviderSimulation(new("comparable-polygon-" + polygonClose, 1, "api.polygon.io", [
            new("GET", "/v2/aggs/ticker/ZZSYN1/range/1/day/2026-03-02/2026-03-02", 200, polygonBody, "adjusted", "true")], ClockUtc: clock));
        using var alpacaClient = alpaca.CreateClient();
        using var polygonClient = polygon.CreateClient();
        using var primary = new AlpacaHistoricalDataProvider("synthetic-key", "synthetic-secret", adjustment: "split", httpClient: alpacaClient);
        using var secondary = new PolygonHistoricalDataProvider("synthetic-key", polygonClient);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var bars = await primary.GetDailyBarsAsync(symbol, date, date, deadline.Token);
        bars.Should().ContainSingle().Which.PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
        var validator = new CrossProviderValidator([primary, secondary],
            (requested, _, _) => Task.FromResult(requested), Log.Logger,
            () => new CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 0.1, BackfillBarsToCompare: null));
        var conflicts = (await validator.ValidateAsync(bars, symbol, date, date, primary.Name, deadline.Token)).Discrepancies;
        conflicts.Should().Be(expectedConflicts);
        bars.Single().Close.Should().Be(100m);
        bars.Single().Source.Should().Be(primary.Name);
        OfflineProviderCertification.CheckGroup(alpaca.ScenarioId, [alpaca, polygon], true).Outcome.Should().Be(CertificationOutcome.Passed);
    }
}
