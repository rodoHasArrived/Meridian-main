using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Execution.Models;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>
/// Pins what the trading and portfolio workstation reads report for the same book. Expected
/// values are worked by hand from the fixture, not taken from either endpoint, so a shared
/// valuation cannot pass by agreeing with itself.
/// </summary>
public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task TradingAndPortfolio_LongShortAndUnmarkedPositions_ReportHandWorkedRowsAndExposure()
    {
        var publisher = new Meridian.Tests.TestHelpers.TestMarketEventPublisher();
        var quotes = new QuoteCollector(publisher);
        // AAPL mid = (199.90 + 200.10) / 2 = 200.00. TSLA mid = (249.00 + 251.00) / 2 = 250.00.
        quotes.OnQuote(Quote("AAPL", 199.90m, 200.10m));
        quotes.OnQuote(Quote("TSLA", 249.00m, 251.00m));

        // AAPL long 100 @ 150, marked 200:  P&L (200-150)*100 = +5,000;  value 100*200 = 20,000.
        // TSLA short 40 @ 300, marked 250:  P&L (250-300)*-40 = +2,000;  value -40*250 = -10,000.
        // NVDA long 10 @ 500, no mark: row keeps the position's own P&L (-123.45) and shows no
        //   mark or exposure; the book totals value it at cost, 10*500 = 5,000.
        // Gross = 20,000 + 10,000 + 5,000 = 35,000.  Net = 20,000 - 10,000 + 5,000 = 15,000.
        var state = new LiveMarkTestPortfolioState(
            new ExecutionPosition("AAPL", 100, 150m, 0m, 0m),
            new ExecutionPosition("TSLA", -40, 300m, 0m, 0m),
            new ExecutionPosition("NVDA", 10, 500m, -123.45m, 0m));

        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
            services.AddSingleton<IPortfolioState>(state);
            services.AddSingleton(quotes);
        }, currentUserPermissions: UserPermission.ViewTrades);
        var client = app.GetTestClient();

        foreach (var route in new[] { "/api/workstation/trading", "/api/workstation/portfolio" })
        {
            using var payload = await ReadJsonAsync(client, route);
            var rows = payload.RootElement.GetProperty("positions").EnumerateArray()
                .ToDictionary(static row => row.GetProperty("symbol").GetString()!);
            rows.Should().HaveCount(3, route);

            AssertRow(rows["AAPL"], "Long", "100", "150.00", "200.00", "5,000 · Currency unavailable", "20,000 · Currency unavailable", "150", "200.00", "5000.00", "20000.00");
            AssertRow(rows["TSLA"], "Short", "40", "300.00", "250.00", "2,000 · Currency unavailable", "10,000 · Currency unavailable", "300", "250.00", "2000.00", "10000.00");
            AssertRow(rows["NVDA"], "Long", "10", "500.00", "—", "-123.45 · Currency unavailable", "—", "500", null, "-123.45", null);

            var risk = payload.RootElement.GetProperty("risk");
            risk.GetProperty("grossExposure").GetString().Should().Be("35,000 · Currency unavailable", route);
            risk.GetProperty("netExposure").GetString().Should().Be("15,000 · Currency unavailable", route);
            risk.GetProperty("maxDrawdown").GetString().Should().Be("—", route);
            risk.GetProperty("buyingPowerUsed").GetString().Should().Be("—", route);
            risk.GetProperty("state").GetString().Should().Be("Healthy", route);
        }
    }

    [Theory]
    // At 250,000, losses of 5,000 and 12,500 are exactly 2% and 5%. Both thresholds are strict.
    [InlineData("10000", 250000, "Healthy", "Book P&L is at least −2% of portfolio value.")]
    [InlineData("-5000", 250000, "Healthy", "Book P&L is at least −2% of portfolio value.")]
    [InlineData("-5000.01", 250000, "Observe", "Book P&L is below −2% of portfolio value.")]
    [InlineData("-12500", 250000, "Observe", "Book P&L is below −2% of portfolio value.")]
    [InlineData("-12500.01", 250000, "Constrained", "Book P&L is below −5% of portfolio value.")]
    [InlineData("-5000", 0, "Unavailable", "Portfolio risk information is unavailable.")]
    [InlineData("-5000", -1, "Unavailable", "Portfolio risk information is unavailable.")]
    public async Task TradingAndPortfolio_DescribeBookLossWithoutInferringDrawdownOrBuyingPowerUsage(
        string unrealisedPnl, int value, string expectedState, string expectedSummary)
    {
        var state = new LiveMarkTestPortfolioState(new ExecutionPosition(
            "AAPL", 100, 150m, decimal.Parse(unrealisedPnl, System.Globalization.CultureInfo.InvariantCulture), 0m))
        {
            PortfolioValue = value
        };
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
            services.AddSingleton<IPortfolioState>(state);
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();

        foreach (var route in new[] { "/api/workstation/trading", "/api/workstation/portfolio" })
        {
            using var payload = await ReadJsonAsync(client, route);
            var risk = payload.RootElement.GetProperty("risk");
            risk.GetProperty("state").GetString().Should().Be(expectedState, route);
            risk.GetProperty("summary").GetString().Should().Be(
                expectedSummary + " Risk exposure includes unmarked positions at cost.", route);
            risk.GetProperty("maxDrawdown").GetString().Should().Be("—", route);
            risk.GetProperty("buyingPowerUsed").GetString().Should().Be("—", route);
        }
    }

    private static MarketQuoteUpdate Quote(string symbol, decimal bid, decimal ask) => new(
        Timestamp: DateTimeOffset.UtcNow, Symbol: symbol, BidPrice: bid, BidSize: 100,
        AskPrice: ask, AskSize: 100, StreamId: "TEST", Venue: "TEST", Source: "TEST");

    private static void AssertRow(
        System.Text.Json.JsonElement row,
        string side,
        string quantity,
        string averagePrice,
        string markPrice,
        string unrealizedPnl,
        string exposure,
        string averagePriceExact,
        string? markPriceExact,
        string unrealizedPnlExact,
        string? exposureExact)
    {
        row.GetProperty("positionKey").GetString().Should().Be(row.GetProperty("symbol").GetString());
        row.GetProperty("side").GetString().Should().Be(side);
        row.GetProperty("quantity").GetString().Should().Be(quantity);
        row.GetProperty("averagePrice").GetString().Should().Be(averagePrice);
        row.GetProperty("markPrice").GetString().Should().Be(markPrice);
        row.GetProperty("dayPnl").GetString().Should().Be("—");
        row.GetProperty("unrealizedPnl").GetString().Should().Be(unrealizedPnl);
        row.GetProperty("exposure").GetString().Should().Be(exposure);
        row.GetProperty("averagePriceExact").GetString().Should().Be(averagePriceExact);
        ExactOrNull(row, "markPriceExact").Should().Be(markPriceExact);
        row.GetProperty("unrealizedPnlExact").GetString().Should().Be(unrealizedPnlExact);
        ExactOrNull(row, "exposureExact").Should().Be(exposureExact);
    }

    private static string? ExactOrNull(System.Text.Json.JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;
}
