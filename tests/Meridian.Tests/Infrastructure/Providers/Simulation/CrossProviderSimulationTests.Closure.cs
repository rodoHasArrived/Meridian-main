using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Polygon;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed partial class CrossProviderSimulationTests
{
    private static readonly DateOnly First = new(2026, 3, 2);
    private static readonly DateOnly Second = First.AddDays(1);
    private const string Symbol = "ZZSYN-CROSS";
    private const string Secret = "synthetic-cross-provider-key";

    [Theory]
    [InlineData("agreement", null)]
    [InlineData("rounding", null)]
    [InlineData("conflict", "ClosePriceDrift")]
    [InlineData("missing", "ComparisonMissingSession")]
    [InlineData("shared-gap", "SharedMissingSession")]
    [InlineData("price-basis", "PriceBasisMismatch")]
    public async Task SharedFinancialWorld_RealAdapters_PreserveConflictAndCoverage(string variant, string? expectedKind)
    {
        static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var baseline = variant == "shared-gap" ? new[] { First } : new[] { First, Second };
        var comparison = variant is "missing" or "shared-gap" ? new[] { First } : new[] { First, Second };
        var adjustment = variant == "price-basis" ? "raw" : "split";
        var clock = new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero);
        var alpacaBody = JsonSerializer.Serialize(new
        {
            symbol = Symbol,
            bars = baseline.Select(date => new { t = Day(date) + "T05:00:00Z", o = 100m, h = 104m, l = 99m, c = 100m, v = 1000 }),
            next_page_token = (string?)null
        });
        var polygonBody = JsonSerializer.Serialize(new
        {
            ticker = Symbol,
            adjusted = true,
            status = "OK",
            resultsCount = comparison.Length,
            queryCount = comparison.Length,
            results = comparison.Select(date => new
            {
                t = new DateTimeOffset(date.ToDateTime(new TimeOnly(5, 0), DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                o = 100m,
                h = 104m,
                l = 99m,
                c = date == First && variant == "conflict" ? 103m : variant == "rounding" ? 100.01m : 100m,
                v = 1000,
                n = 1
            })
        });
        using var alpacaSimulation = new ProviderSimulation(new("cross-alpaca-" + variant, 1, "data.alpaca.markets",
            [new("GET", $"/v2/stocks/{Symbol}/bars", 200, alpacaBody,
                Query: new Dictionary<string, string>
                {
                    ["start"] = "2026-03-02T05:00:00Z", ["end"] = "2026-03-04T04:59:59.9999999Z",
                    ["feed"] = "iex", ["adjustment"] = adjustment
                },
                Headers: new Dictionary<string, string> { ["APCA-API-KEY-ID"] = Secret, ["APCA-API-SECRET-KEY"] = Secret })], ClockUtc: clock));
        using var polygonSimulation = new ProviderSimulation(new("cross-polygon-" + variant, 1, "api.polygon.io",
            [new("GET", $"/v2/aggs/ticker/{Symbol}/range/1/day/{Day(First)}/{Day(Second)}", 200, polygonBody,
                Query: new Dictionary<string, string> { ["adjusted"] = "true" })], ClockUtc: clock));
        using var alpacaClient = alpacaSimulation.CreateClient();
        using var polygonClient = polygonSimulation.CreateClient();
        using var alpaca = new AlpacaHistoricalDataProvider(Secret, Secret, adjustment: adjustment, httpClient: alpacaClient);
        using var polygon = new PolygonHistoricalDataProvider(Secret, polygonClient);
        var service = new CrossSourceBackfillReconciliationService([alpaca, polygon])
        {
            ResolveSessionCoverageAsync = (_, from, to, _) => Task.FromResult<CrossSourceBackfillSessionCoverage?>(
                new("synthetic-exchange-calendar-v1", from, to, [First, Second]))
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await service.ReconcileDailyAsync(new(Symbol, First, Second, "alpaca", ["polygon"]), deadline.Token);
        result.ProviderErrors.Should().BeEmpty();
        result.HasVerifiedSessionCoverage.Should().BeTrue();
        result.IsClean.Should().Be(expectedKind is null);
        if (expectedKind is null)
            result.Discrepancies.Should().BeEmpty();
        else
        {
            result.Discrepancies.Should().OnlyContain(d => d.Kind == expectedKind);
            result.SymbolsRequiringReview.Should().Equal(Symbol);
            if (variant == "conflict")
                result.Discrepancies.Single().CloseDifferenceRatio.Should().Be(0.03m);
            if (variant is "missing" or "shared-gap")
                result.Discrepancies.Single().ComparisonClose.Should().BeNull();
            if (variant == "price-basis")
                result.Discrepancies.Should().OnlyContain(d => d.CloseDifferenceRatio == null);
        }
        OfflineProviderCertification.CheckGroup("cross-provider-" + variant, [alpacaSimulation, polygonSimulation], true)
            .Outcome.Should().Be(CertificationOutcome.Passed);
    }
}
