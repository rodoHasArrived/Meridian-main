using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Backtesting.Tests;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// Discovery to research: before a frozen population is backtested, a researcher checks whether
/// each member's stored history supports the window, and can leave out members whose history does
/// not. Every expectation is worked out from the synthetic sessions the test writes.
/// </summary>
public sealed class StrategyBuilderPopulationReadinessEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder/discovery";
    private const string Source = "synthetic-feed";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"readiness-{Guid.NewGuid():N}");

    /// <summary>120 weekday sessions from 4 January 2016. The population is selected as of session 40.</summary>
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2016, 1, 4), 120);

    public StrategyBuilderPopulationReadinessEndpointsTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    private DateOnly SelectedAsOf => _sessions[40];

    /// <summary>
    /// FULL has every session. GAPPY misses sessions 60 to 69. STOPS has nothing after session 89.
    /// XYZ has every session, but its ticker passes to another security at session 100.
    /// All rise steadily, so each is shortlisted by a screen as of session 40.
    /// </summary>
    private async Task<(FakeSecurityMaster Master, Guid Xyz)> WriteUniverseAsync()
    {
        await WriteAsync("FULL", _ => true);
        await WriteAsync("GAPPY", i => i is < 60 or > 69);
        await WriteAsync("STOPS", i => i <= 89);
        await WriteAsync("XYZ", _ => true);
        var master = new FakeSecurityMaster();
        foreach (var ticker in new[] { "FULL", "GAPPY", "STOPS" })
            master.Add(ticker, issuer: $"{ticker} Holdings");
        var xyz = master.Add("XYZ", issuer: "Original Co");
        master.Reassign("XYZ", _sessions[100], issuer: "Successor Co");
        return (master, xyz);
    }

    private StrategyBuilderDiscoveryRequest RisingScreen(params string[] symbols) =>
        new(
            Symbols: symbols,
            AsOf: SelectedAsOf,
            Criteria: [new(StrategyBuilderDiscoveryMetric.TotalReturn, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Window: 20)]);

    // ------------------------------------------------------------------ //
    //  Readiness                                                           //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task Readiness_JudgesEachMemberAgainstTheWindow_WithTheReasonsBehindIt()
    {
        var (master, xyz) = await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var population = await FreezeAsync(client, RisingScreen("FULL", "GAPPY", "STOPS", "XYZ"));
        population.Members.Select(m => m.Symbol).Should().BeEquivalentTo("FULL", "GAPPY", "STOPS", "XYZ");

        // The window opens the session after selection, so it is out of sample.
        var from = _sessions[41];
        var to = _sessions[119];
        var result = await ReadinessAsync(client, population.PopulationId, new(from, to, WarmupBars: 30));

        result.ContentHash.Should().Be(population.ContentHash);
        result.Complete.Should().BeTrue();
        result.Warnings.Should().NotContain(w => w.Contains("selected as of"));
        // Sessions 41..119 inclusive are 79 dates; FULL trades all of them.
        result.ReferenceSessions.Should().Be(79);

        var full = Member(result, "FULL");
        full.Verdict.Should().Be(StrategyBuilderReadinessVerdict.Ready);
        full.Findings.Should().BeEmpty();
        full.BarsInWindow.Should().Be(79);
        full.WarmupBarsAvailable.Should().Be(41, "sessions 0..40 precede the window");
        full.SessionCoverage.Should().Be(1d);
        full.FirstBar.Should().Be(from);
        full.LastBar.Should().Be(to);

        // GAPPY misses 10 of the 79 sessions, and nothing is stored between sessions 59 and 70.
        var gappy = Member(result, "GAPPY");
        gappy.Verdict.Should().Be(StrategyBuilderReadinessVerdict.Limited);
        gappy.BarsInWindow.Should().Be(69);
        gappy.SessionCoverage.Should().BeApproximately(69d / 79d, 1e-12);
        gappy.LongestGapDays.Should().Be(_sessions[70].DayNumber - _sessions[59].DayNumber);
        gappy.Findings.Select(f => f.Code).Should().BeEquivalentTo("LongGap", "LowSessionCoverage");
        gappy.Findings.Single(f => f.Code == "LongGap").Detail.Should().Contain($"{_sessions[59]:yyyy-MM-dd}").And.Contain($"{_sessions[70]:yyyy-MM-dd}");

        // STOPS' last bar is session 89, 42 calendar days before the window ends.
        var stops = Member(result, "STOPS");
        stops.Verdict.Should().Be(StrategyBuilderReadinessVerdict.NotReady);
        stops.LastBar.Should().Be(_sessions[89]);
        stops.Findings.Should().ContainSingle(f => f.Effect == StrategyBuilderReadinessEffect.Blocks)
            .Which.Should().BeEquivalentTo(new { Code = "EndsEarly" });
        stops.Findings[0].Detail.Should().Contain($"{to.DayNumber - _sessions[89].DayNumber} days before it ends");

        // XYZ's bars are complete, but at the window's end the ticker names another security.
        var renamed = Member(result, "XYZ");
        renamed.SecurityId.Should().Be(xyz);
        renamed.Verdict.Should().Be(StrategyBuilderReadinessVerdict.NotReady);
        renamed.Findings.Should().ContainSingle().Which.Code.Should().Be("IdentityChanged");
        renamed.BarsInWindow.Should().Be(79, "the bars exist; it is the instrument they describe that changed");

        result.Should().BeEquivalentTo(new { Ready = 1, Limited = 1, NotReady = 2 });
        result.Limitations.Should().Contain(l => l.Contains("not an investment recommendation"));

        // Asking for more warm-up than is stored makes even FULL not ready, with the count behind it.
        var longer = await ReadinessAsync(client, population.PopulationId, new(from, to, WarmupBars: 50));
        Member(longer, "FULL").Findings.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Code = "InsufficientWarmup",
            Effect = StrategyBuilderReadinessEffect.Blocks
        });
        Member(longer, "FULL").Findings[0].Detail.Should().StartWith("41 bars are stored before");

        // A window that starts inside the selection period is flagged as re-testing it.
        var overlapping = await ReadinessAsync(client, population.PopulationId, new(_sessions[20], to));
        overlapping.Warnings.Should().Contain(w => w.Contains($"selected as of") && w.Contains($"{SelectedAsOf:yyyy-MM-dd}"));
    }

    [Fact]
    public async Task Readiness_OnlyValidatesTheWindowAndRequestedWarmupSessions()
    {
        await WriteAsync("CHANGE", i => i <= 40, basis: HistoricalPriceBasis.FullyAdjusted);
        await WriteAsync("CHANGE", i => i > 40);
        var master = new FakeSecurityMaster();
        master.Add("CHANGE");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var population = await FreezeAsync(client, RisingScreen("CHANGE") with { PriceBasis = StrategyBuilderDiscoveryPriceBasis.Adjusted });

        var cold = await ReadinessAsync(client, population.PopulationId, new(_sessions[41], _sessions[119]));
        var member = cold.Members.Single();
        member.Verdict.Should().Be(StrategyBuilderReadinessVerdict.Ready);
        member.PriceBases.Should().Equal(HistoricalPriceBasis.Raw);
        member.WarmupBarsAvailable.Should().Be(0);

        var ready = await ReadinessAsync(client, population.PopulationId, new(_sessions[46], _sessions[119], WarmupBars: 5));
        ready.Members.Single().Verdict.Should().Be(StrategyBuilderReadinessVerdict.Ready);
        ready.Members.Single().WarmupBarsAvailable.Should().Be(5);
        var mixed = await ReadinessAsync(client, population.PopulationId, new(_sessions[46], _sessions[119], WarmupBars: 6));
        mixed.Members.Single().Findings.Should().Contain(f => f.Code == "PriceBasisMismatch");
    }

    [Fact]
    public async Task GatedBacktest_ExcludesOnlyTheAliasWithInsufficientHistory()
    {
        await WriteAsync("FULL", _ => true);
        await WriteAsync("STOPS", i => i < 70);
        var master = new FakeSecurityMaster();
        master.Add("FULL");
        master.AddTickerAlias("FULL", "STOPS");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var population = await FreezeAsync(client, RisingScreen("FULL", "STOPS"));
        population.Members.Select(m => m.IdentityKey).Distinct().Should().ContainSingle();
        var backtest = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip("FULL"), _sessions[41], _sessions[119], InitialCash: 25_000m);
        var gated = await ScanAsync(client, $"{Base}/populations/{population.PopulationId}/scan",
            new StrategyBuilderPopulationScanRequest(backtest, StrategyBuilderObjective.TotalReturn, ExcludeNotReady: true));
        gated.Scan.Rows!.Select(row => row.Label).Should().Equal("FULL");
        gated.Excluded.Select(e => e.Symbol).Should().Equal("STOPS");
    }

    [Fact]
    public async Task Readiness_RejectsMixedReplayBasesEvenWhenTheLatestSessionRevisionIsRaw()
    {
        await WriteAsync("REV", i => i == 60, basis: HistoricalPriceBasis.FullyAdjusted);
        await WriteAsync("REV", _ => true, sequenceOffset: 1000);
        var master = new FakeSecurityMaster();
        master.Add("REV", issuer: "Revised Co");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var population = await FreezeAsync(client, RisingScreen("REV"));

        var result = await ReadinessAsync(client, population.PopulationId, new(_sessions[41], _sessions[119], WarmupBars: 10));

        result.Members.Single().Verdict.Should().Be(StrategyBuilderReadinessVerdict.NotReady);
        result.Members.Single().Findings.Should().Contain(f => f.Code == "PriceBasisMismatch");
        result.Limitations.Should().Contain(text => text.Contains("cold indicators"));
    }

    [Fact]
    public async Task Readiness_NeverReadsAdjustedBarsInPlaceOfTheAsTradedBarsABacktestReplays()
    {
        await WriteAsync("ADJ", _ => true, basis: HistoricalPriceBasis.FullyAdjusted);
        var master = new FakeSecurityMaster();
        master.Add("ADJ", issuer: "Adjusted Co");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();

        // Selected on adjusted prices, which is right for comparing returns...
        var population = await FreezeAsync(client, RisingScreen("ADJ") with { PriceBasis = StrategyBuilderDiscoveryPriceBasis.Adjusted });

        // ...but the backtest replays as-traded bars, and none are stored.
        var asTraded = await ReadinessAsync(client, population.PopulationId, new(_sessions[41], _sessions[119]));
        var member = asTraded.Members.Should().ContainSingle().Which;
        member.Verdict.Should().Be(StrategyBuilderReadinessVerdict.NotReady);
        member.Findings.Should().ContainSingle().Which.Code.Should().Be("PriceBasisMismatch");
        member.BarsInWindow.Should().Be(0, "adjusted bars are not counted towards an as-traded requirement");
        member.PriceBases.Should().Equal(HistoricalPriceBasis.FullyAdjusted);

        var adjusted = await ReadinessAsync(client, population.PopulationId,
            new(_sessions[41], _sessions[119], PriceBasis: StrategyBuilderDiscoveryPriceBasis.Adjusted));
        adjusted.Members!.Single().Verdict.Should().Be(StrategyBuilderReadinessVerdict.Ready);
    }

    [Fact]
    public async Task Readiness_DoesNotPickBetweenSources_UntilTheResearcherNamesOne()
    {
        await WriteAsync("DUAL", _ => true);
        await WriteAsync("DUAL", _ => true, source: "second-feed");
        var master = new FakeSecurityMaster();
        master.Add("DUAL", issuer: "Dual Co");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var population = await FreezeAsync(client, RisingScreen("DUAL") with { BarSource = Source });

        var unnamed = await ReadinessAsync(client, population.PopulationId, new(_sessions[41], _sessions[119]));
        unnamed.Members!.Single().Findings.Should().ContainSingle().Which.Code.Should().Be("SourceNotChosen");

        var named = await ReadinessAsync(client, population.PopulationId, new(_sessions[41], _sessions[119], BarSource: "second-feed"));
        named.Members!.Single().Should().BeEquivalentTo(new { Verdict = StrategyBuilderReadinessVerdict.Ready, Sources = new[] { "second-feed" } });

        var missing = await ReadinessAsync(client, population.PopulationId, new(_sessions[41], _sessions[119], BarSource: "absent-feed"));
        missing.Members!.Single().Findings.Should().ContainSingle().Which.Code.Should().Be("SourceMissing");
    }

    [Fact]
    public async Task Readiness_RefusesWindowsItCannotJudge_AndStaysInTheTenant_ButIsAReadForViewers()
    {
        var (master, _) = await WriteUniverseAsync();
        await using var manager = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var population = await FreezeAsync(manager.GetTestClient(), RisingScreen("FULL"));

        await using var viewer = await CreateAppAsync(UserPermission.ViewStrategies, master);
        var client = viewer.GetTestClient();
        var route = $"{Base}/populations/{population.PopulationId}/readiness";

        (await client.PostAsJsonAsync(route, new StrategyBuilderPopulationReadinessRequest(_sessions[41], _sessions[119]), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK, "checking readiness reads; it changes nothing");

        var backwards = await client.PostAsJsonAsync(route, new StrategyBuilderPopulationReadinessRequest(_sessions[119], _sessions[41]), Json);
        backwards.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await backwards.Content.ReadFromJsonAsync<StrategyBuilderPopulationReadinessResponse>(Json))!.Members.Should().BeNull();

        var future = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30);
        var ahead = await client.PostAsJsonAsync(route, new StrategyBuilderPopulationReadinessRequest(_sessions[41], future), Json);
        ahead.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ahead.Content.ReadFromJsonAsync<StrategyBuilderPopulationReadinessResponse>(Json))!.Error.Should().Contain("does not exist yet");

        await using var other = await CreateAppAsync(UserPermission.ManageStrategies, master, tenant: "other-tenant");
        (await other.GetTestClient().PostAsJsonAsync(route, new StrategyBuilderPopulationReadinessRequest(_sessions[41], _sessions[119]), Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Readiness_WhenCancelled_ReturnsNoResultAtAll()
    {
        var (master, _) = await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var population = await FreezeAsync(app.GetTestClient(), RisingScreen("FULL", "GAPPY"));
        var discovery = app.Services.GetRequiredService<StrategyBuilderDiscoveryService>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var check = () => StrategyBuilderPopulationReadiness.CheckAsync(discovery, population,
            new(_sessions[41], _sessions[119]), _sessions[^1], cancelled.Token);

        await check.Should().ThrowAsync<OperationCanceledException>("a cancelled check must not pass for a complete one");
    }

    // ------------------------------------------------------------------ //
    //  Readiness-gated backtest                                            //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task Journey_FreezeCheckAndBacktestOnlyReadyMembers_LeavesTheOthersOutWithReasons()
    {
        var (master, _) = await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var population = await FreezeAsync(client, RisingScreen("FULL", "GAPPY", "STOPS", "XYZ"));
        var route = $"{Base}/populations/{population.PopulationId}/scan";
        var backtest = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip("FULL"), _sessions[41], _sessions[119], InitialCash: 25_000m);

        // Without the check, STOPS is backtested over a window its history does not reach.
        var ungated = await ScanAsync(client, route, new StrategyBuilderPopulationScanRequest(backtest, StrategyBuilderObjective.TotalReturn));
        ungated.Scan.Rows!.Select(row => row.Label).Should().Contain("STOPS");

        // With it, STOPS (history ends early) and XYZ (ticker reassigned) are left out with the
        // reasons, GAPPY runs but is named as limited, and the population itself is unchanged.
        var gated = await ScanAsync(client, route, new StrategyBuilderPopulationScanRequest(backtest, StrategyBuilderObjective.TotalReturn, ExcludeNotReady: true));
        gated.ContentHash.Should().Be(population.ContentHash);
        gated.Scan.Rows!.Select(row => row.Label).Should().BeEquivalentTo("FULL", "GAPPY");
        gated.Excluded.Select(e => e.Symbol).Should().BeEquivalentTo("STOPS", "XYZ");
        gated.Excluded.Single(e => e.Symbol == "STOPS").Reason.Should().StartWith($"Not ready for {_sessions[41]:yyyy-MM-dd} to {_sessions[119]:yyyy-MM-dd}").And.Contain("before it ends");
        gated.Excluded.Single(e => e.Symbol == "XYZ").Reason.Should().Contain("names a different security");
        gated.Scan.Warnings.Should().Contain(w => w.StartsWith("Run although their history is limited") && w.Contains("GAPPY (LongGap, LowSessionCoverage)"));

        var reread = await client.GetFromJsonAsync<StrategyBuilderResearchPopulation>($"{Base}/populations/{population.PopulationId}", Json);
        reread!.ContentHash.Should().Be(population.ContentHash);
        reread.Members.Should().HaveCount(4);
    }

    [Fact]
    public async Task GatedBacktest_WhenNoMemberIsReady_RunsNothing_AndSaysWhy()
    {
        var (master, _) = await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var population = await FreezeAsync(client, RisingScreen("FULL", "STOPS"));
        var backtest = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip("FULL"), _sessions[41], _sessions[119], InitialCash: 25_000m);

        using var response = await client.PostAsJsonAsync($"{Base}/populations/{population.PopulationId}/scan",
            new StrategyBuilderPopulationScanRequest(backtest, ExcludeNotReady: true, WarmupBars: 60), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("FULL").And.Contain("41 bars are stored before").And.Contain("STOPS");

        using var twoSources = await client.PostAsJsonAsync($"{Base}/populations/{population.PopulationId}/scan",
            new StrategyBuilderPopulationScanRequest(backtest with { BarSources = [Source, "second-feed"] }, ExcludeNotReady: true), Json);
        twoSources.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ------------------------------------------------------------------ //
    //  Helpers                                                             //
    // ------------------------------------------------------------------ //

    private static StrategyBuilderPopulationMemberReadiness Member(StrategyBuilderPopulationReadinessResponse result, string symbol) =>
        result.Members!.Single(member => member.Symbol == symbol);

    private static async Task<StrategyBuilderResearchPopulation> FreezeAsync(HttpClient client, StrategyBuilderDiscoveryRequest screen)
    {
        using var response = await client.PostAsJsonAsync($"{Base}/populations", new StrategyBuilderPopulationCreateRequest("Readiness", screen), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderResearchPopulation>(Json))!;
    }

    private static async Task<StrategyBuilderPopulationReadinessResponse> ReadinessAsync(
        HttpClient client, string populationId, StrategyBuilderPopulationReadinessRequest request)
    {
        using var response = await client.PostAsJsonAsync($"{Base}/populations/{populationId}/readiness", request, Json);
        var body = await response.Content.ReadFromJsonAsync<StrategyBuilderPopulationReadinessResponse>(Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body?.Error);
        return body!;
    }

    private static async Task<StrategyBuilderPopulationScanResponse> ScanAsync(HttpClient client, string route, StrategyBuilderPopulationScanRequest request)
    {
        using var response = await client.PostAsJsonAsync(route, request, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderPopulationScanResponse>(Json))!;
    }

    /// <summary>Stores rising daily bars on the sessions <paramref name="include"/> keeps, as providers and imports do.</summary>
    private async Task WriteAsync(string symbol, Func<int, bool> include, string source = Source, HistoricalPriceBasis basis = HistoricalPriceBasis.Raw, int sequenceOffset = 0)
    {
        var lines = new List<string>();
        for (var i = 0; i < _sessions.Count; i++)
        {
            if (!include(i))
                continue;
            var price = Math.Round(20m + 0.1m * i, 4);
            var bar = new HistoricalBar(symbol, _sessions[i], price, price, price, price, 5_000, source, i + 1 + sequenceOffset, PriceBasis: basis);
            lines.Add(JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions));
        }

        var directory = Path.Combine(_dataRoot, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.AppendAllLinesAsync(Path.Combine(directory, $"bars_{source}.jsonl"), lines);
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, FakeSecurityMaster securityMaster, string tenant = "readiness-test-tenant")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var references = new StrategyBuilderReferenceService(securityMaster);
        var backtests = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(
                NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(_dataRoot, new StorageOptions()),
                (ISecurityTradingParametersQueryService)securityMaster,
                securityIdentityQueryService: securityMaster,
                assetEventSource: new SecurityMasterBacktestAssetEventSource(securityMaster, securityMaster, securityMaster)),
            _dataRoot, references, new StrategyBuilderDividendStore(_dataRoot),
            new FileFredEconomicDatasetStore(_dataRoot), () => (tenant, "readiness-test-company"));
        builder.Services.AddSingleton(backtests);
        builder.Services.AddSingleton(new StrategyBuilderScanService(backtests, _dataRoot));
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryService(_dataRoot, references));
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryStore(_dataRoot));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "research-analyst";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "readiness-test-company";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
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
}
