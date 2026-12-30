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
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;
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
/// Investment discovery through the strategy builder API: a researcher screens stored instruments
/// on typed criteria as of a date, compares candidates, keeps a screen to rerun, freezes a
/// shortlist as a research population and backtests it. Every expectation is worked out from the
/// synthetic closes written by the test, not read back from the service.
/// </summary>
public sealed class StrategyBuilderDiscoveryEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder";
    private const string Source = "synthetic-feed";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"discovery-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2016, 1, 4), 70);

    public StrategyBuilderDiscoveryEndpointsTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    private static double Rise(int i) => 20d + 0.1 * i;

    /// <summary>
    /// RISE climbs 0.10 a day, FALL loses 0.10 a day, FLAT never moves, SHORT has only the last ten
    /// sessions, and ADJ rises like RISE but its bars are declared adjusted.
    /// </summary>
    private async Task WriteUniverseAsync()
    {
        await WriteAsync("RISE", Rise);
        await WriteAsync("FALL", i => 30d - 0.1 * i);
        await WriteAsync("FLAT", _ => 25d);
        await WriteAsync("SHORT", Rise, first: 60);
        await WriteAsync("ADJ", Rise, basis: HistoricalPriceBasis.FullyAdjusted);
    }

    private static FakeSecurityMaster UsdMaster(params string[] tickers)
    {
        var master = new FakeSecurityMaster();
        foreach (var ticker in tickers)
            master.Add(ticker, issuer: $"{ticker} Holdings");
        return master;
    }

    private StrategyBuilderDiscoveryRequest TrendScreen(
        StrategyBuilderDiscoveryMissingPolicy missing = StrategyBuilderDiscoveryMissingPolicy.Exclude, DateOnly? asOf = null) =>
        new(
            Symbols: ["rise", "FALL", "FLAT", "SHORT", "ADJ"],
            AsOf: asOf ?? _sessions[^1],
            Criteria:
            [
                new(StrategyBuilderDiscoveryMetric.TotalReturn, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Window: 20),
                new(StrategyBuilderDiscoveryMetric.AnnualizedVolatility, StrategyBuilderDiscoveryComparison.AtMost, 0.5, Window: 20)
            ],
            Ranking: [new(StrategyBuilderDiscoveryMetric.TotalReturn, Window: 20)],
            MissingData: missing);

    // ------------------------------------------------------------------ //
    //  Screening                                                           //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task Screen_ReadsCurrencyPairsFromTheArchiveWithoutTreatingTheSymbolAsADirectory()
    {
        const string symbol = "EUR/USD";
        await WriteAsync(symbol, Rise);
        var symbolDirectory = Path.Combine(_dataRoot, "EUR", "USD");
        Directory.Move(Path.Combine(symbolDirectory, "HistoricalBar"), Path.Combine(_dataRoot, "HistoricalBar"));
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster(symbol));

        var result = await ScreenAsync(app.GetTestClient(), TrendScreen() with { Symbols = [symbol] });

        Row(result, symbol).Quality.Bars.Should().Be(_sessions.Count);
    }

    [Fact]
    public async Task Screen_ShortlistsTheIndependentlyExpectedCandidates_AndExplainsTheRanking()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("RISE", "FALL", "FLAT", "SHORT", "ADJ"));

        var result = await ScreenAsync(app.GetTestClient(), TrendScreen());

        // RISE: 20 bars of +0.10 from 24.9 to 26.9. FLAT: no change, so a return of 0 and no volatility.
        // FALL loses money; SHORT has 10 bars; ADJ's bars are not the as-traded prices asked for.
        result.Shortlist.Should().HaveCount(2);
        result.Rows!.Take(2).Select(row => row.Symbol).Should().Equal("RISE", "FLAT");
        var rise = Row(result, "RISE");
        rise.Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.TotalReturn).Value.Should().BeApproximately(Rise(69) / Rise(49) - 1d, 1e-9);
        rise.Rank.Position.Should().Be(1);
        rise.Rank.Score.Should().Be(1d);
        rise.Rank.Contributions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Percentile = 1d, Weight = 1d, Points = 1d });
        Row(result, "FLAT").Rank.Should().BeEquivalentTo(new { Position = 2, Score = 0d });
        Row(result, "FLAT").Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.AnnualizedVolatility).Value.Should().Be(0d);

        Row(result, "FALL").Status.Should().Be(StrategyBuilderDiscoveryStatus.Fails);
        Row(result, "FALL").Criteria[0].Should().BeEquivalentTo(new { Outcome = StrategyBuilderDiscoveryOutcome.NotMet });
        result.Warnings.Should().Contain(w => w.Contains("not an investment recommendation"));
        rise.IdentityKey.Should().Be(rise.SecurityId!.Value.ToString("N"), "candidates are identified by their Security Master id, not their ticker");
    }

    [Fact]
    public async Task Screen_LeavesAMissingMetricUnavailable_AndAppliesTheStatedPolicy()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("RISE", "FALL", "FLAT", "SHORT", "ADJ"));
        var client = app.GetTestClient();

        var excluded = await ScreenAsync(client, TrendScreen());
        var kept = await ScreenAsync(client, TrendScreen(StrategyBuilderDiscoveryMissingPolicy.KeepAsUnverified));

        var shortRow = Row(excluded, "SHORT");
        shortRow.Status.Should().Be(StrategyBuilderDiscoveryStatus.Incomplete);
        shortRow.Shortlisted.Should().BeFalse();
        shortRow.Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.TotalReturn)
            .Should().BeEquivalentTo(new { Value = (double?)null, Unavailable = "Needs 21 stored bars; 10 are stored up to the screen date." });

        var keptShort = Row(kept, "SHORT");
        keptShort.Shortlisted.Should().BeTrue("the policy keeps unevaluable candidates, marked unverified");
        keptShort.Rank.Position.Should().BeNull("a missing return is not ranked as zero");
        keptShort.Rank.Unranked.Should().Contain("no value for TotalReturn over 20 bars");
        // Ranked candidates first; then the unverified ones, unranked, by symbol. ADJ is unverified
        // too: its bars are not of the basis asked for.
        kept.Shortlist.Should().Equal(
            Row(kept, "RISE").IdentityKey, Row(kept, "FLAT").IdentityKey, Row(kept, "ADJ").IdentityKey, keptShort.IdentityKey);
    }

    [Fact]
    public async Task Screen_NeverSubstitutesAnotherPriceBasis()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("RISE", "ADJ"));
        var client = app.GetTestClient();

        var asTraded = await ScreenAsync(client, TrendScreen() with { Symbols = ["RISE", "ADJ"] });
        var adjusted = await ScreenAsync(client, TrendScreen() with { Symbols = ["RISE", "ADJ"], PriceBasis = StrategyBuilderDiscoveryPriceBasis.Adjusted });

        Row(asTraded, "ADJ").Status.Should().Be(StrategyBuilderDiscoveryStatus.Incomplete);
        Row(asTraded, "ADJ").Criteria[0].Reason.Should().Contain("declared FullyAdjusted").And.Contain("does not substitute another basis");
        Row(adjusted, "ADJ").Status.Should().Be(StrategyBuilderDiscoveryStatus.Qualifies);
        Row(adjusted, "RISE").Status.Should().Be(StrategyBuilderDiscoveryStatus.Incomplete, "raw bars are not used where adjusted prices were asked for");

        var levels = await client.PostAsJsonAsync($"{Base}/discovery/screen", TrendScreen() with
        {
            PriceBasis = StrategyBuilderDiscoveryPriceBasis.Adjusted,
            Criteria = [new(StrategyBuilderDiscoveryMetric.LastClose, StrategyBuilderDiscoveryComparison.AtLeast, 1d, Currency: "USD")]
        }, Json);
        levels.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await levels.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryResponse>(Json))!.Error.Should().Contain("Screen it on as-traded prices");
    }

    [Fact]
    public async Task Screen_AsOfAPastDate_ReadsNothingAfterIt()
    {
        await WriteUniverseAsync();
        await WriteAsync("LATE", Rise, first: 50);
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("RISE", "LATE"));

        var result = await ScreenAsync(app.GetTestClient(), TrendScreen(asOf: _sessions[40]) with { Symbols = ["RISE", "LATE"] });

        var rise = Row(result, "RISE");
        rise.Quality.LastBar.Should().Be(_sessions[40]);
        rise.Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.TotalReturn).Value.Should().BeApproximately(Rise(40) / Rise(20) - 1d, 1e-9);
        Row(result, "LATE").Status.Should().Be(StrategyBuilderDiscoveryStatus.NoData);
        Row(result, "LATE").Quality.Findings.Should().ContainSingle().Which.Should().StartWith("No daily bars are stored on or before");
    }

    [Fact]
    public async Task DailyBars_ScreenCannotResolveTwoAlpacaFeedsByFileOrder()
    {
        await WriteAsync("DUAL", Rise, source: "alpaca", feed: "iex");
        await WriteAsync("DUAL", _ => 25d, source: "alpaca", feed: "sip");
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("DUAL"));
        var result = await ScreenAsync(app.GetTestClient(), TrendScreen() with { Symbols = ["DUAL"], BarSource = "alpaca" });
        Row(result, "DUAL").Status.Should().Be(StrategyBuilderDiscoveryStatus.NoData);
        Row(result, "DUAL").Quality.Findings.Single().Should().Contain("feeds");
    }

    [Fact]
    public async Task Screen_DoesNotChooseBetweenConflictingSources_UntilTheUserDoes()
    {
        await WriteAsync("DUAL", Rise);
        await WriteAsync("DUAL", _ => 25d, source: "other-feed", file: "other");
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("DUAL"));
        var client = app.GetTestClient();

        var unchosen = await ScreenAsync(client, TrendScreen() with { Symbols = ["DUAL"] });
        var chosen = await ScreenAsync(client, TrendScreen() with { Symbols = ["DUAL"], BarSource = "other-feed" });

        Row(unchosen, "DUAL").Status.Should().Be(StrategyBuilderDiscoveryStatus.NoData);
        Row(unchosen, "DUAL").Quality.Findings.Single().Should().Contain("Choose one source").And.Contain("does not pick whichever makes the instrument look better");
        Row(chosen, "DUAL").Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.TotalReturn).Value.Should().Be(0d, "other-feed's closes never move");
    }

    [Fact]
    public async Task Screen_FlagsACandidateThatBreaksARestriction_WithoutActingOnIt()
    {
        await WriteAsync("RISE", Rise);
        await WriteAsync("EURO", Rise);
        await WriteAsync("HELD", Rise);
        var master = UsdMaster("RISE", "HELD");
        master.Add("EURO", currency: "EUR", issuer: "Euro Issuer");
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, master);

        var result = await ScreenAsync(app.GetTestClient(), TrendScreen() with
        {
            Symbols = ["RISE", "EURO", "HELD"],
            Restrictions = new(PermittedCurrencies: ["usd"], ExcludedIssuers: ["HELD Holdings"])
        });

        result.Shortlist.Should().Equal(Row(result, "RISE").IdentityKey);
        Row(result, "EURO").Status.Should().Be(StrategyBuilderDiscoveryStatus.Qualifies, "the restriction does not change what the data says");
        Row(result, "EURO").Restrictions.Should().Equal("Trades in EUR; permitted currencies are USD.");
        Row(result, "HELD").Restrictions.Should().Equal("Issuer HELD Holdings is excluded.");
        result.Warnings.Should().Contain(w => w.Contains("Nothing was traded or changed"));
    }

    [Fact]
    public async Task Screen_WhenCancelled_ReturnsNoResultAtAll()
    {
        await WriteUniverseAsync();
        var service = new StrategyBuilderDiscoveryService(_dataRoot, new StrategyBuilderReferenceService(UsdMaster("RISE")));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => service.ScreenAsync(TrendScreen(), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a cancelled screen must not come back looking complete");
    }

    // ------------------------------------------------------------------ //
    //  Saved screens                                                       //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task SavedScreen_SurvivesARestart_AndExplainsWhyARevisedObservationChangedTheShortlist()
    {
        await WriteUniverseAsync();
        var master = UsdMaster("RISE", "FALL", "FLAT", "SHORT", "ADJ");
        var screen = TrendScreen() with
        {
            Criteria = [new(StrategyBuilderDiscoveryMetric.TotalReturn, StrategyBuilderDiscoveryComparison.AtLeast, 0.05, Window: 20)]
        };
        string screenId;
        string riseKey;
        await using (var first = await CreateAppAsync(UserPermission.ManageStrategies, master))
        {
            var save = await first.GetTestClient().PostAsJsonAsync($"{Base}/discovery/saved-screens", new StrategyBuilderDiscoverySaveRequest(" Momentum ", screen), Json);
            save.StatusCode.Should().Be(HttpStatusCode.OK);
            screenId = (await save.Content.ReadFromJsonAsync<StrategyBuilderDiscoverySavedScreen>(Json))!.ScreenId;
            var firstRun = await RunSavedAsync(first.GetTestClient(), screenId, _sessions[^1]);
            firstRun.HadPreviousRun.Should().BeFalse();
            riseKey = Row(firstRun.Result, "RISE").IdentityKey;
            firstRun.Entered.Should().ContainSingle().Which.IdentityKey.Should().Be(riseKey);
        }

        // The feed revises RISE's last session from 26.90 to 25.00: the 20-bar return falls from
        // 26.9 / 24.9 - 1 to 25.0 / 24.9 - 1, below the 5% the screen asks for.
        await WriteAsync("RISE", _ => 25d, first: 69, sequenceBase: 1_000_000, file: "revision");

        await using var restarted = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = restarted.GetTestClient();
        var listed = await client.GetFromJsonAsync<IReadOnlyList<StrategyBuilderDiscoverySavedScreen>>($"{Base}/discovery/saved-screens", Json);
        listed.Should().ContainSingle().Which.Should().BeEquivalentTo(new { ScreenId = screenId, Name = "Momentum" });
        listed![0].Screen.Criteria.Should().BeEquivalentTo(screen.Criteria);
        listed[0].Screen.AsOf.Should().BeNull("each run chooses its own date");

        var rerun = await RunSavedAsync(client, screenId, _sessions[^1]);

        rerun.HadPreviousRun.Should().BeTrue();
        rerun.Left.Should().ContainSingle().Which.Explanation.Should().ContainSingle().Which.Should().Be(
            $"TotalReturn over 20 bars at least 0.05: met at {Rise(69) / Rise(49) - 1d:0.######} → not met at {25d / Rise(49) - 1d:0.######}.");
        Row(rerun.Result, "RISE").Quality.RevisedSessions.Should().Be(1);
        rerun.Entered.Should().BeEmpty();
    }

    [Fact]
    public async Task SavedScreen_TellsTwoSecuritiesThatShareATickerApart()
    {
        await WriteAsync("XYZ", Rise);
        var master = new FakeSecurityMaster();
        var original = master.Add("XYZ", issuer: "Original Co");
        var successor = master.Reassign("XYZ", _sessions[42], issuer: "Successor Co");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var save = await client.PostAsJsonAsync($"{Base}/discovery/saved-screens",
            new StrategyBuilderDiscoverySaveRequest("Ticker", TrendScreen() with { Symbols = ["XYZ"] }), Json);
        var screenId = (await save.Content.ReadFromJsonAsync<StrategyBuilderDiscoverySavedScreen>(Json))!.ScreenId;

        var before = await RunSavedAsync(client, screenId, _sessions[40]);
        // Far enough after the change that every bar the screen reads is the successor's.
        var after = await RunSavedAsync(client, screenId, _sessions[^1]);

        before.Result.Shortlist.Should().Equal(original.ToString("N"));
        after.Result.Shortlist.Should().Equal(successor.ToString("N"));
        after.Left.Should().ContainSingle().Which.Explanation.Single().Should().Contain("now names a different security");
        after.Entered.Should().ContainSingle().Which.Explanation.Single().Should().Contain($"the previous run screened {original:N} under it");
    }

    // ------------------------------------------------------------------ //
    //  Comparison, populations and the research hand-off                   //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task Journey_ScreenCompareFreezeAndBacktestAPopulation_StaysReproducible()
    {
        await WriteUniverseAsync();
        await WriteAsync("XYZ", Rise);
        var master = UsdMaster("RISE", "FALL", "FLAT", "SHORT", "ADJ");
        var xyz = master.Add("XYZ", issuer: "Original Co");
        master.Reassign("XYZ", _sessions[60], issuer: "Successor Co");
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, master);
        var client = app.GetTestClient();
        var screen = TrendScreen(asOf: _sessions[40]) with { Symbols = ["RISE", "FALL", "FLAT", "XYZ"] };

        // 1. Compare two shortlisted candidates side by side over their common dates.
        var compare = await client.PostAsJsonAsync($"{Base}/discovery/compare",
            new StrategyBuilderDiscoveryCompareRequest(["RISE", "FLAT"], _sessions[40], Window: 20), Json);
        var comparison = (await compare.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryCompareResponse>(Json))!;
        compare.StatusCode.Should().Be(HttpStatusCode.OK);
        comparison.Dates.Should().HaveCount(21).And.EndWith(_sessions[40]);
        comparison.Series!.Single(s => s.Symbol == "RISE").Growth![^1].Should().BeApproximately(100d * Rise(40) / Rise(20), 1e-9);
        comparison.Series!.Single(s => s.Symbol == "FLAT").Growth.Should().OnlyContain(value => value == 100d);

        // 2. Freeze the shortlist as a research population.
        var create = await client.PostAsJsonAsync($"{Base}/discovery/populations", new StrategyBuilderPopulationCreateRequest("Uptrends", screen), Json);
        create.StatusCode.Should().Be(HttpStatusCode.OK);
        var population = (await create.Content.ReadFromJsonAsync<StrategyBuilderResearchPopulation>(Json))!;
        population.Members.Select(m => m.Symbol).Should().Equal("RISE", "XYZ", "FLAT");
        population.Members.Single(m => m.Symbol == "XYZ").SecurityId.Should().Be(xyz);
        population.Screen.AsOf.Should().Be(_sessions[40]);
        population.Screen.Symbols.Should().Equal("FALL", "FLAT", "RISE", "XYZ");

        // 3. Later data changes what the screen would select; the population does not change.
        await WriteAsync("RISE", _ => 1d, first: 30, sequenceBase: 1_000_000, file: "revision");
        var rescreened = await ScreenAsync(client, screen);
        rescreened.Shortlist.Should().NotContain(population.Members[0].IdentityKey);
        var reread = await client.GetFromJsonAsync<StrategyBuilderResearchPopulation>($"{Base}/discovery/populations/{population.PopulationId}", Json);
        reread!.ContentHash.Should().Be(population.ContentHash);
        reread.Members.Select(m => m.Symbol).Should().Equal("RISE", "XYZ", "FLAT");

        // A receipt-bound economic strategy may not qualify a population selected using its future.
        var economicDefinition = StrategyDefinitionExamples.MeanReversionDip("RISE");
        economicDefinition.Series = [.. economicDefinition.Series, new()
        {
            Name = "macro",
            EconomicInput = new(new string('a', 64), "Percent", 90)
        }];
        using var refused = await client.PostAsJsonAsync($"{Base}/discovery/populations/{population.PopulationId}/scan",
            new StrategyBuilderPopulationScanRequest(
                new StrategyBuilderBacktestRequest(economicDefinition, _sessions[0], _sessions[^1])), Json);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("frozen screen date");

        // 4. Backtest the population. XYZ now names another security, so it is left out, not swapped.
        var scan = await client.PostAsJsonAsync($"{Base}/discovery/populations/{population.PopulationId}/scan",
            new StrategyBuilderPopulationScanRequest(
                new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.MeanReversionDip("RISE"), _sessions[0], _sessions[^1], InitialCash: 25_000m),
                StrategyBuilderObjective.ClosedTradePnl), Json);
        var scanned = (await scan.Content.ReadFromJsonAsync<StrategyBuilderPopulationScanResponse>(Json))!;
        scan.StatusCode.Should().Be(HttpStatusCode.OK);
        scanned.ContentHash.Should().Be(population.ContentHash);
        scanned.Excluded.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Symbol = "XYZ" });
        scanned.Excluded[0].Reason.Should().Contain("names a different security");
        scanned.Scan.Rows!.Select(row => row.Label).Should().BeEquivalentTo("RISE", "FLAT");
        scanned.Scan.Warnings.Should().Contain(warning => warning.Contains("retrospective comparison"));
    }

    [Fact]
    public async Task PopulationScan_BindsRetainedEconomicReceiptAndExcludesStaleInputs()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, UsdMaster("RISE", "FLAT"));
        var client = app.GetTestClient();
        var screen = TrendScreen(asOf: _sessions[40]) with { Symbols = ["RISE", "FLAT"] };
        using var create = await client.PostAsJsonAsync($"{Base}/discovery/populations",
            new StrategyBuilderPopulationCreateRequest("Economic population", screen), Json);
        create.StatusCode.Should().Be(HttpStatusCode.OK);
        var population = (await create.Content.ReadFromJsonAsync<StrategyBuilderResearchPopulation>(Json))!;

        // Synthetic source evidence exercises the receipt/research handoff, not live FRED.
        var raw = new FredEconomicEvidence("{}", Sha256Digest.ComputeUtf8("{}"));
        var start = _sessions[0];
        var end = _sessions[^1];
        var dataset = new FredEconomicDataset(
            new("DFF", start, end, FredEconomicAcquisitionMode.RevisionHistory, end, start),
            new DateTimeOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
            [new(start, end, 1, "Percent", "Daily", "Not Seasonally Adjusted",
                [new(start, start, end, "5", 5m)], raw, [raw])]);
        var retained = await new FileFredEconomicDatasetStore(_dataRoot).RetainAsync(
            "discovery-test-tenant", "discovery-test-company", "research-analyst", dataset,
            new FredEconomicConnectorBinding("connection-" + new string('a', 24), "runtime-" + new string('b', 24), "Test"));

        var definition = StrategyDefinitionExamples.MeanReversionDip("RISE");
        definition.Series = [.. definition.Series, new()
        {
            Name = "macro",
            EconomicInput = new(retained.ReceiptSha256, "Percent", 365)
        }];
        var request = new StrategyBuilderPopulationScanRequest(
            new StrategyBuilderBacktestRequest(definition, _sessions[41], end, InitialCash: 25_000m),
            StrategyBuilderObjective.TotalReturn);
        var route = $"{Base}/discovery/populations/{population.PopulationId}/scan";
        using var admitted = await client.PostAsJsonAsync(route, request, Json);
        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await admitted.Content.ReadFromJsonAsync<StrategyBuilderPopulationScanResponse>(Json))!;
        result.ContentHash.Should().Be(population.ContentHash);
        result.Scan.Rows.Should().NotBeNullOrEmpty().And.OnlyContain(row => row.Run.Summary != null);
        foreach (var row in result.Scan.Rows!)
        {
            var evidence = row.EconomicInputs.Should().ContainSingle().Which;
            evidence.ReceiptSha256.Should().Be(retained.ReceiptSha256);
            evidence.UnavailableDays.Should().Be(0);
            evidence.TradingDays.Should().BeGreaterThan(0);
            Sha256Digest.IsCanonical(evidence.AdmissionSha256).Should().BeTrue();
        }

        definition.Series[^1].EconomicInput = new(retained.ReceiptSha256, "Percent", 0);
        using var stale = await client.PostAsJsonAsync(route, request, Json);
        stale.StatusCode.Should().Be(HttpStatusCode.OK);
        var refused = (await stale.Content.ReadFromJsonAsync<StrategyBuilderPopulationScanResponse>(Json))!;
        refused.Scan.Rows.Should().NotBeNullOrEmpty().And.OnlyContain(row => row.Run.Summary == null && row.Run.Error != null);
        refused.Scan.Rows!.Should().OnlyContain(row => row.EconomicInputs != null
            && row.EconomicInputs.Count == 1 && row.EconomicInputs[0].UnavailableDays > 0);
    }

    [Fact]
    public async Task Populations_AndSavedScreens_NeedManagePermissionToChange_AndStayInTheirTenant()
    {
        await WriteUniverseAsync();
        await using var viewer = await CreateAppAsync(UserPermission.ViewStrategies, UsdMaster("RISE"));
        var client = viewer.GetTestClient();

        (await client.PostAsJsonAsync($"{Base}/discovery/populations", new StrategyBuilderPopulationCreateRequest("x", TrendScreen()), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"{Base}/discovery/saved-screens", new StrategyBuilderDiscoverySaveRequest("x", TrendScreen()), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"{Base}/discovery/screen", TrendScreen(), Json)).StatusCode.Should().Be(HttpStatusCode.OK, "screening is a read");

        await using var manager = await CreateAppAsync(UserPermission.ManageStrategies, UsdMaster("RISE", "FLAT"));
        var created = await manager.GetTestClient().PostAsJsonAsync($"{Base}/discovery/populations", new StrategyBuilderPopulationCreateRequest("x", TrendScreen()), Json);
        var populationId = (await created.Content.ReadFromJsonAsync<StrategyBuilderResearchPopulation>(Json))!.PopulationId;
        await using var other = await CreateAppAsync(UserPermission.ManageStrategies, UsdMaster("RISE"), tenant: "other-tenant");
        (await other.GetTestClient().GetAsync($"{Base}/discovery/populations/{populationId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ------------------------------------------------------------------ //
    //  Helpers                                                             //
    // ------------------------------------------------------------------ //

    private static StrategyBuilderDiscoveryRow Row(StrategyBuilderDiscoveryResponse result, string symbol) =>
        result.Rows!.Single(row => row.Symbol == symbol);

    private static async Task<StrategyBuilderDiscoveryResponse> ScreenAsync(HttpClient client, StrategyBuilderDiscoveryRequest request)
    {
        var response = await client.PostAsJsonAsync($"{Base}/discovery/screen", request, Json);
        var body = await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryResponse>(Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body?.Error);
        body!.Complete.Should().BeTrue();
        return body;
    }

    private static async Task<StrategyBuilderDiscoverySavedRun> RunSavedAsync(HttpClient client, string screenId, DateOnly asOf)
    {
        var response = await client.PostAsync($"{Base}/discovery/saved-screens/{screenId}/run?asOf={asOf:yyyy-MM-dd}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoverySavedRun>(Json))!;
    }

    /// <summary>Stores daily bars the way providers and imports do: market events under the symbol's folder.</summary>
    private async Task WriteAsync(
        string symbol, Func<int, double> close, int first = 0, string source = Source,
        HistoricalPriceBasis basis = HistoricalPriceBasis.Raw, long sequenceBase = 0, string file = "bars", string? feed = null)
    {
        var lines = new List<string>();
        for (var i = first; i < _sessions.Count; i++)
        {
            var price = Math.Round((decimal)close(i), 4);
            var bar = new HistoricalBar(symbol, _sessions[i], price, price, price, price, 5_000, source, sequenceBase + i + 1, PriceBasis: basis);
            if (feed is not null)
                bar = bar with { AggregateWindow = new(bar.ToTimestampUtc(), "1Day", TimeSpan.FromDays(1), "daily", false) { Feed = feed } };
            lines.Add(JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions));
        }

        var directory = Path.Combine(_dataRoot, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.AppendAllLinesAsync(Path.Combine(directory, $"{file}_{source}.jsonl"), lines);
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, FakeSecurityMaster securityMaster, string tenant = "discovery-test-tenant")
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
            new FileFredEconomicDatasetStore(_dataRoot), () => (tenant, "discovery-test-company"));
        builder.Services.AddSingleton(backtests);
        builder.Services.AddSingleton(new StrategyBuilderScanService(backtests, _dataRoot));
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryService(_dataRoot, references));
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryStore(_dataRoot));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "research-analyst";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "discovery-test-company";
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
