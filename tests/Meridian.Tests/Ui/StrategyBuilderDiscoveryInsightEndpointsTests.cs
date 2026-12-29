using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Backtesting.Tests;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meridian.Tests.Ui;

/// <summary>
/// What a researcher learns about a screen's shortlist before relying on it: whether the shortlist
/// depends on which provider's bars were read, and how each candidate relates to what is already
/// held. Every expectation is worked out from the synthetic closes and positions the test writes.
/// </summary>
public sealed class StrategyBuilderDiscoveryInsightEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder/discovery";
    private const string Alpha = "alpha-feed";
    private const string Beta = "beta-feed";

    private static readonly Guid GrowthFund = Guid.Parse("6f1d3c8e-1a2b-4c5d-9e0f-112233445566");
    private static readonly Guid OtherFund = Guid.Parse("0a0b0c0d-1111-2222-3333-444455556666");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"discovery-insight-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2016, 1, 4), 70);

    public StrategyBuilderDiscoveryInsightEndpointsTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    private static double Rise(int i) => 20d + 0.1 * i;

    private static double Fall(int i) => 30d - 0.1 * i;

    private StrategyBuilderDiscoveryRequest TrendScreen(params string[] symbols) =>
        new(
            Symbols: symbols,
            AsOf: _sessions[^1],
            Criteria:
            [
                new(StrategyBuilderDiscoveryMetric.TotalReturn, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Window: 20),
                new(StrategyBuilderDiscoveryMetric.AnnualizedVolatility, StrategyBuilderDiscoveryComparison.AtMost, 0.5, Window: 20)
            ],
            Ranking: [new(StrategyBuilderDiscoveryMetric.TotalReturn, Window: 20)]);

    // ------------------------------------------------------------------ //
    //  Cross-provider shortlist stability                                  //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task SourceStability_ShowsWhichCandidatesDependOnTheProvider_WithTheValuesFromEach()
    {
        // DUAL rises in alpha-feed's bars and falls in beta-feed's; BOTH rises identically in both;
        // SOLO is stored by alpha-feed only.
        await WriteAsync("DUAL", Rise, Alpha, "a");
        await WriteAsync("DUAL", Fall, Beta, "b");
        await WriteAsync("BOTH", Rise, Alpha, "a");
        await WriteAsync("BOTH", Rise, Beta, "b");
        await WriteAsync("SOLO", Rise, Alpha, "a");
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("DUAL", "BOTH", "SOLO"));

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/source-stability",
            new StrategyBuilderDiscoveryStabilityRequest(TrendScreen("DUAL", "BOTH", "SOLO") with { BarSource = Alpha }), Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryStabilityResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK, result?.Error);
        result!.Complete.Should().BeTrue();
        result.Sources.Should().Equal(Alpha, Beta);
        result.Warnings.Should().Contain(w => w.Contains("set aside"), "the screen's own source choice is not what is being checked");

        var dual = result.Rows!.Single(row => row.Symbol == "DUAL");
        dual.Stability.Should().Be(StrategyBuilderDiscoveryStability.DependsOnSource);
        dual.Standings.Should().BeEquivalentTo(new[]
        {
            new { Source = Alpha, Covered = true, Shortlisted = true },
            new { Source = Beta, Covered = true, Shortlisted = false }
        }, options => options.WithStrictOrdering());

        // 20-bar returns from the closes written above: alpha 24.9 → 26.9, beta 25.1 → 23.1.
        var alphaReturn = (Rise(69) / Rise(49) - 1d).ToString("0.######", CultureInfo.InvariantCulture);
        var betaReturn = (Fall(69) / Fall(49) - 1d).ToString("0.######", CultureInfo.InvariantCulture);
        dual.Differences.Should().HaveCount(2);
        dual.Differences[0].Should()
            .Be($"TotalReturn over 20 bars at least 0: {Alpha} met ({alphaReturn}); {Beta} not met ({betaReturn}).");
        dual.Differences[1].Should()
            .StartWith("AnnualizedVolatility over 20 bars at most 0.5")
            .And.EndWith("(same outcome, different values).", "a provider discrepancy is shown even where it does not change the outcome");
        result.Rows![0].Symbol.Should().Be("DUAL", "source-dependent candidates are listed first");

        var both = result.Rows!.Single(row => row.Symbol == "BOTH");
        both.Stability.Should().Be(StrategyBuilderDiscoveryStability.ShortlistedUnderEverySource);
        both.Differences.Should().BeEmpty();

        var solo = result.Rows!.Single(row => row.Symbol == "SOLO");
        solo.Stability.Should().Be(StrategyBuilderDiscoveryStability.OneSourceOnly, "one source cannot cross-check itself");
        solo.Standings.Single(s => s.Source == Beta).Covered.Should().BeFalse();

        result.StableShortlist.Should().Equal(both.IdentityKey);
        result.Warnings.Should().Contain(w => w.Contains("does not choose between them"));
    }

    [Fact]
    public async Task SourceStability_RefusesWhenThereIsOnlyOneSourceToRead()
    {
        await WriteAsync("BOTH", Rise, Alpha, "a");
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("BOTH"));

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/source-stability",
            new StrategyBuilderDiscoveryStabilityRequest(TrendScreen("BOTH")), Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryStabilityResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result!.Rows.Should().BeNull();
        result.Error.Should().Contain("one source (alpha-feed)");
    }

    [Fact]
    public async Task SourceStability_WhenCancelled_ReturnsNoResultAtAll()
    {
        await WriteAsync("DUAL", Rise, Alpha, "a");
        await WriteAsync("DUAL", Fall, Beta, "b");
        var service = new StrategyBuilderDiscoveryService(_dataRoot, new StrategyBuilderReferenceService(UsdMaster("DUAL")));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var check = () => StrategyBuilderDiscoverySourceStability.CheckAsync(
            service, new StrategyBuilderDiscoveryStabilityRequest(TrendScreen("DUAL")), cancelled.Token);

        await check.Should().ThrowAsync<OperationCanceledException>("a cancelled check must not pass for a complete one");
    }

    // ------------------------------------------------------------------ //
    //  Portfolio-aware discovery                                           //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task PortfolioContext_JoinsHoldingsBySecurity_FlagsTheIssuerLimit_AndActsOnNothing()
    {
        // RISE and SIB share an issuer. TWIN's ticker passed to another security in 2020, so the
        // TWIN held today is not the TWIN screened in 2016. OTHER sits in a fund the caller cannot see.
        var master = new FakeSecurityMaster();
        var rise = master.Add("RISE", issuer: "Shared Issuer");
        master.Add("SIB", issuer: "Shared Issuer");
        master.Add("FLAT", issuer: "Flat Co");
        var screenedTwin = master.Add("TWIN", issuer: "Old Twin Co");
        var heldTwin = master.Reassign("TWIN", new DateOnly(2020, 1, 1), issuer: "New Twin Co");
        master.Add("OTHER", issuer: "Shared Issuer");
        var book = new[]
        {
            Position("RISE", (GrowthFund, 100m, 30m)),   // 3,000 gross
            Position("SIB", (GrowthFund, 50m, 40m)),     // 2,000 gross
            Position("TWIN", (GrowthFund, 10m, 100m)),   // 1,000 gross
            Position("OTHER", (OtherFund, 1_000m, 1m))   // hidden: another fund
        };
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies | UserPermission.ViewTrades, master, book);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/portfolio-context",
            new StrategyBuilderDiscoveryPortfolioRequest(["RISE", "FLAT", "TWIN"], _sessions[^1], MaxIssuerShare: 0.5, FlagHeldPositions: true), Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryPortfolioResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK, result?.Error);
        result!.GrossExposure.Should().Be(6_000m, "only the caller's fund is read: 3,000 + 2,000 + 1,000");
        result.HoldingsRead.Should().Be(3);
        result.ExposureCurrency.Should().Be("USD");
        result.Limitations.Should().Contain(l => l.Contains("nothing is ordered, staged, reserved or changed"));

        var riseRow = result.Rows!.Single(row => row.Symbol == "RISE");
        riseRow.IdentityKey.Should().Be(rise.ToString("N"));
        riseRow.Match.Should().Be(StrategyBuilderDiscoveryHoldingMatch.SameSecurity);
        riseRow.HeldNetQuantity.Should().Be(100m);
        riseRow.HeldShareOfGross.Should().BeApproximately(0.5, 1e-12);
        riseRow.IssuerGrossExposure.Should().Be(5_000m);
        riseRow.IssuerShareOfGross.Should().BeApproximately(5_000d / 6_000d, 1e-12);
        riseRow.IssuerHoldings.Should().Equal("RISE", "SIB");
        riseRow.Flags.Should().HaveCount(2)
            .And.Contain("Already held: net 100.")
            .And.Contain(f => f.Contains("Issuer Shared Issuer is already 83.33% of gross exposure, at or above the 50% limit"));

        var flat = result.Rows!.Single(row => row.Symbol == "FLAT");
        flat.Match.Should().Be(StrategyBuilderDiscoveryHoldingMatch.NotHeld);
        flat.IssuerShareOfGross.Should().Be(0d);
        flat.Flags.Should().BeEmpty();

        var twin = result.Rows!.Single(row => row.Symbol == "TWIN");
        twin.IdentityKey.Should().Be(screenedTwin.ToString("N")).And.NotBe(heldTwin.ToString("N"));
        twin.Match.Should().Be(StrategyBuilderDiscoveryHoldingMatch.NotHeld, "the TWIN held today is a different security from the TWIN screened");
        twin.HeldGrossExposure.Should().Be(0m);
        twin.Notes.Should().Contain(n => n.Contains("names a different security"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("JPY")]
    public async Task PortfolioContext_LeavesIncomparableCostBasesUnassessed(string? otherCurrency)
    {
        var first = Position("USD1", (GrowthFund, 1m, 1000m));
        var second = Position("USD2", (GrowthFund, 1m, 100000m));
        second = second with { Contributions = [second.Contributions.Single() with { CostBasisCurrency = otherCurrency }] };
        // Both instruments trade in USD; that cannot supply the currency of an account's cost basis.
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies | UserPermission.ViewTrades,
            UsdMaster("USD1", "USD2"), [first, second]);
        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/portfolio-context",
            new StrategyBuilderDiscoveryPortfolioRequest(["USD2"], MaxIssuerShare: 0.5), Json);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryPortfolioResponse>(Json);
        result!.GrossExposure.Should().BeNull();
        result.ExposureCurrency.Should().BeNull();
        var row = result.Rows!.Single();
        row.Match.Should().Be(StrategyBuilderDiscoveryHoldingMatch.SameSecurity);
        row.HeldNetQuantity.Should().Be(1m);
        row.HeldShareOfGross.Should().BeNull();
        row.IssuerGrossExposure.Should().BeNull();
        row.IssuerShareOfGross.Should().BeNull();
        row.Flags.Should().ContainSingle().Which.Should().Contain("issuer limit cannot be confirmed");
    }

    [Fact]
    public async Task PortfolioContext_RequiresTradeReadPermission()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("RISE"), [Position("RISE", (GrowthFund, 1m, 1m))]);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/portfolio-context",
            new StrategyBuilderDiscoveryPortfolioRequest(["RISE"]), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "holdings are trade data");
    }

    // ------------------------------------------------------------------ //
    //  Helpers                                                             //
    // ------------------------------------------------------------------ //

    private static FakeSecurityMaster UsdMaster(params string[] tickers)
    {
        var master = new FakeSecurityMaster();
        foreach (var ticker in tickers)
            master.Add(ticker, issuer: $"{ticker} Holdings");
        return master;
    }

    private static AggregatedPosition Position(string symbol, params (Guid Account, decimal Quantity, decimal Cost)[] contributions)
    {
        var parts = contributions
            .Select(c => new RunPositionContribution("run-1", c.Account.ToString(), c.Quantity, c.Cost, 0m) { CostBasisCurrency = "USD" })
            .ToArray();
        var net = parts.Sum(p => p.Quantity);
        return new AggregatedPosition(symbol, net, parts.Where(p => p.Quantity > 0).Sum(p => p.Quantity),
            parts.Where(p => p.Quantity < 0).Sum(p => -p.Quantity), parts[0].CostBasis, 0m, parts);
    }

    private async Task WriteAsync(string symbol, Func<int, double> close, string source, string file)
    {
        var lines = new List<string>();
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = Math.Round((decimal)close(i), 4);
            var bar = new HistoricalBar(symbol, _sessions[i], price, price, price, price, 5_000, source, i + 1, PriceBasis: HistoricalPriceBasis.Raw);
            lines.Add(JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions));
        }

        var directory = Path.Combine(_dataRoot, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.AppendAllLinesAsync(Path.Combine(directory, $"{file}_{source}.jsonl"), lines);
    }

    private async Task<WebApplication> CreateAppAsync(
        UserPermission permissions, FakeSecurityMaster securityMaster, IReadOnlyList<AggregatedPosition>? book = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryService(_dataRoot, new StrategyBuilderReferenceService(securityMaster)));
        if (book is not null)
        {
            builder.Services.AddSingleton<IAggregatePortfolioService>(new FixedBook(book));
            builder.Services.AddSingleton<IScopedAuthorizationService>(new SingleFundAuthorization(GrowthFund));
        }

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "research-analyst";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "discovery-test-company";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "discovery-test-tenant";
            await next();
        });
        app.MapWorkstationEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private static List<DateOnly> Weekdays(DateOnly start, int count)
    {
        var days = new List<DateOnly>(count);
        for (var date = start; days.Count < count; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                days.Add(date);
        }

        return days;
    }

    private sealed class FixedBook(IReadOnlyList<AggregatedPosition> positions) : IAggregatePortfolioService
    {
        public IReadOnlyList<AggregatedPosition> GetAggregatedPositions(IReadOnlyList<string>? runIds = null) => positions;

        [Obsolete("Not used by discovery.")]
        public CrossStrategyExposureReport GetCrossStrategyExposure() => throw new NotSupportedException();

        [Obsolete("Not used by discovery.")]
        public NetSymbolPosition GetNetPositionForSymbol(string symbol) => throw new NotSupportedException();
    }

    private sealed class SingleFundAuthorization(Guid allowedAccountId) : IScopedAuthorizationService
    {
        public Task<ScopedAuthorizationDecisionDto> AuthorizeAsync(
            string actor,
            UserPermission requiredPermission,
            AccessScopeKindDto scopeKind,
            Guid? scopeId,
            UserPermission globalPermissions,
            CancellationToken ct = default)
        {
            var allowed = requiredPermission == UserPermission.ViewTrades
                && scopeKind == AccessScopeKindDto.Account
                && scopeId == allowedAccountId;
            return Task.FromResult(new ScopedAuthorizationDecisionDto(
                allowed, actor, requiredPermission, scopeKind, scopeId, allowed ? "Test grant." : "Test denial."));
        }
    }
}
