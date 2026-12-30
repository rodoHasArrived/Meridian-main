using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;

namespace Meridian.Tests.Ui;

/// <summary>
/// Growth, ratios and earnings yield calculated from reported facts. Expected values are worked out
/// by hand from the synthetic filings; the last stored close (2016-04-08) is 20 + 0.1 × 69 = 26.90.
/// </summary>
public sealed partial class StrategyBuilderDiscoveryReportedFactEndpointsTests
{
    private const string Fy15TenK = "0000000101-16-000001";
    private static readonly DateOnly Fy15Filed = new(2016, 2, 25);

    private static readonly StrategyBuilderDiscoveryFact RevenueGrowth = new("Revenues", "USD");
    private static readonly StrategyBuilderDiscoveryFact NetMargin = new("NetIncomeLoss", "USD", Denominator: new("Revenues", "USD"));
    private static readonly StrategyBuilderDiscoveryFact ReturnOnEquity =
        new("NetIncomeLoss", "USD", Denominator: new("StockholdersEquity", "USD", EdgarReportingPeriod.Instant));
    private static readonly StrategyBuilderDiscoveryFact DilutedEps = new("EarningsPerShareDiluted", "USD/shares");

    /// <summary>
    /// ALFA FY2015: revenue 1,000 (800 in FY2014), income 120, equity 600, diluted EPS 2.69.
    /// BETA FY2015: revenue 400 (500 in FY2014), income -30, equity 200, diluted EPS -1.345.
    /// GAMA has no issuer link.
    /// </summary>
    private async Task WriteFundamentalUniverseAsync()
    {
        foreach (var symbol in new[] { "ALFA", "BETA", "GAMA" })
        {
            await WriteBarsAsync(symbol);
            _ids[symbol] = _master.Add(symbol, issuer: $"{symbol} Inc");
        }

        await LinkAsync(_ids["ALFA"], "Alfa Inc", AlfaCik);
        await LinkAsync(_ids["BETA"], "Beta Inc", BetaCik);
        await RetainFilerAsync(AlfaCik, ["ALFA"], AlfaFacts());
        const string beta = "0000000102-16-000001";
        var filed = new DateOnly(2016, 3, 1);
        await RetainFilerAsync(BetaCik, ["BETA"],
            Annual(BetaCik, "Revenues", 500m, Fy2014Start, Fy2014End, "10-K", beta, filed),
            Annual(BetaCik, "Revenues", 400m, Fy2015Start, Fy2015End, "10-K", beta, filed),
            Annual(BetaCik, "NetIncomeLoss", -30m, Fy2015Start, Fy2015End, "10-K", beta, filed),
            Fact(BetaCik, "StockholdersEquity", 200m, null, Fy2015End, "10-K", beta, filed, "USD"),
            Annual(BetaCik, "EarningsPerShareDiluted", -1.345m, Fy2015Start, Fy2015End, "10-K", beta, filed, "USD/shares"));
    }

    private static FactSpec[] AlfaFacts(decimal revenue2014 = 800m, string form = "10-K") =>
    [
        Annual(AlfaCik, "Revenues", 800m, Fy2014Start, Fy2014End, "10-K", "0000000101-15-000001", new(2015, 2, 20)),
        Annual(AlfaCik, "Revenues", revenue2014, Fy2014Start, Fy2014End, form, Fy15TenK, Fy15Filed),
        Annual(AlfaCik, "Revenues", 1_000m, Fy2015Start, Fy2015End, form, Fy15TenK, Fy15Filed),
        Annual(AlfaCik, "NetIncomeLoss", 120m, Fy2015Start, Fy2015End, form, Fy15TenK, Fy15Filed),
        Fact(AlfaCik, "StockholdersEquity", 600m, null, Fy2015End, form, Fy15TenK, Fy15Filed, "USD"),
        Annual(AlfaCik, "EarningsPerShareDiluted", 2.69m, Fy2015Start, Fy2015End, form, Fy15TenK, Fy15Filed, "USD/shares")
    ];

    private StrategyBuilderDiscoveryRequest QualityAtAPriceScreen() => new(
        Symbols: ["ALFA", "BETA", "GAMA"],
        AsOf: _sessions[^1],
        Criteria:
        [
            new(StrategyBuilderDiscoveryMetric.ReportedGrowth, StrategyBuilderDiscoveryComparison.AtLeast, 0.25d, Fact: RevenueGrowth),
            new(StrategyBuilderDiscoveryMetric.ReportedRatio, StrategyBuilderDiscoveryComparison.AtLeast, 0.12d, Fact: NetMargin),
            new(StrategyBuilderDiscoveryMetric.ReportedRatio, StrategyBuilderDiscoveryComparison.AtLeast, 0.2d, Fact: ReturnOnEquity),
            new(StrategyBuilderDiscoveryMetric.EarningsYield, StrategyBuilderDiscoveryComparison.AtLeast, 0.09d, Fact: DilutedEps)
        ],
        Ranking: [new(StrategyBuilderDiscoveryMetric.EarningsYield, Fact: DilutedEps)]);

    private StrategyBuilderDiscoveryRequest OneTerm(StrategyBuilderDiscoveryMetric metric, StrategyBuilderDiscoveryFact fact, DateOnly? asOf = null) => new(
        Symbols: ["ALFA"],
        AsOf: asOf ?? _sessions[^1],
        Criteria: [new(metric, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Fact: fact)]);

    private async Task<StrategyBuilderDiscoveryMetricValue> AlfaValueAsync(StrategyBuilderDiscoveryRequest request)
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        return Row(await ScreenAsync(app.GetTestClient(), request), "ALFA").Metrics.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task Screen_OnGrowthMarginReturnOnEquityAndEarningsYield_ShortlistsTheExpectedIssuer_WithEveryInput()
    {
        await WriteFundamentalUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var result = await ScreenAsync(app.GetTestClient(), QualityAtAPriceScreen());

        result.Shortlist.Should().Equal(_ids["ALFA"].ToString("N"));
        var alfa = Row(result, "ALFA");
        // 1000/800 - 1, 120/1000 and 120/600 sit exactly on their thresholds; 2.69/26.90 is a tenth.
        alfa.Criteria.Select(c => c.Outcome).Should().OnlyContain(outcome => outcome == StrategyBuilderDiscoveryOutcome.Met);
        alfa.Criteria.Take(3).Select(c => c.Value).Should().Equal(0.25d, 0.12d, 0.2d);
        alfa.Criteria[3].Value.Should().BeApproximately(0.1d, 1e-12);
        alfa.Criteria.Select(c => c.Description).Should().Equal(
            "Growth on a year earlier in reported annual us-gaap:Revenues (USD) at least 0.25",
            "Reported annual us-gaap:NetIncomeLoss over us-gaap:Revenues (USD) at least 0.12",
            "Reported annual us-gaap:NetIncomeLoss over period-end us-gaap:StockholdersEquity (USD) at least 0.2",
            "Earnings yield: reported annual us-gaap:EarningsPerShareDiluted (USD/shares) over the latest as-traded close at least 0.09");
        alfa.Criteria.Should().OnlyContain(c => c.Evidence!.Contains(Fy15TenK));

        var yield = alfa.Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.EarningsYield);
        yield.Unit.Should().Be("fraction");
        yield.Inputs!.Select(i => (i.Role, i.Unit, i.Date)).Should().Equal(
            ("Earnings per share", "USD/shares", Fy2015End), ("Price", "USD", _sessions[^1]));
        yield.Inputs![1].Value.Should().BeApproximately(26.9d, 1e-9);
        yield.Inputs[1].Reported.Should().BeNull("a price has no filing");
        var growth = alfa.Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.ReportedGrowth);
        growth.Inputs!.Select(i => i.Value).Should().Equal(1_000d, 800d);
        growth.Basis.Should().Contain("in the same filing").And.NotContain("restated");

        var beta = Row(result, "BETA");
        beta.Status.Should().Be(StrategyBuilderDiscoveryStatus.Fails);
        beta.Criteria.Select(c => c.Value!.Value).Should().SatisfyRespectively(
            growthValue => growthValue.Should().Be(-0.2d),
            margin => margin.Should().Be(-0.075d),
            roe => roe.Should().Be(-0.15d),
            earningsYield => earningsYield.Should().BeApproximately(-0.05d, 1e-12, "a loss gives a negative yield, not a missing one"));

        var gama = Row(result, "GAMA");
        gama.Status.Should().Be(StrategyBuilderDiscoveryStatus.Incomplete);
        gama.Metrics.Should().OnlyContain(m => m.Value == null && m.Unavailable!.Contains("No issuer is linked"));

        result.Limitations.Should().Contain(l => l.Contains("restated prior year"))
            .And.Contain(l => l.Contains("not annualised"))
            .And.Contain(l => l.Contains("not a forecast"));
    }

    [Fact]
    public async Task Growth_ReadsARestatedPriorYearAsRestated_AndSaysWhatItWasBefore()
    {
        await WriteFundamentalUniverseAsync();
        await RetainFilerAsync(AlfaCik, ["ALFA"], AlfaFacts(revenue2014: 1_250m));

        var growth = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.ReportedGrowth, RevenueGrowth));

        growth.Value.Should().Be(-0.2d);
        growth.Basis.Should().Contain("1,000 against 1,250 USD a year earlier; restated from 800 first filed 2015-02-20");
    }

    [Fact]
    public async Task CalculatedFundamentals_AsOfThe10KFilingDay_DoNotReadThatFiling()
    {
        await WriteFundamentalUniverseAsync();

        var growth = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.ReportedGrowth, RevenueGrowth, Fy15Filed));
        var margin = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.ReportedRatio, NetMargin, Fy15Filed));
        var dayAfter = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.ReportedGrowth, RevenueGrowth, Fy15Filed.AddDays(1)));

        growth.Value.Should().BeNull("only FY2014 had been filed, with no year before it");
        growth.Unavailable.Should().StartWith("The year-earlier value cannot be read.");
        growth.Reported!.PeriodEnd.Should().Be(Fy2014End);
        margin.Value.Should().BeNull();
        margin.Unavailable.Should().Contain("Not reported before the screen date");
        dayAfter.Value.Should().Be(0.25d);
    }

    [Fact]
    public async Task Growth_FromAZeroOrNegativeBase_OrPerShareAcrossFilings_IsUnavailable()
    {
        await WriteFundamentalUniverseAsync();
        await RetainFilerAsync(AlfaCik, ["ALFA"],
            Annual(AlfaCik, "NetIncomeLoss", -50m, Fy2014Start, Fy2014End, "10-K", Fy15TenK, Fy15Filed),
            Annual(AlfaCik, "NetIncomeLoss", 120m, Fy2015Start, Fy2015End, "10-K", Fy15TenK, Fy15Filed),
            Annual(AlfaCik, "EarningsPerShareDiluted", 2m, Fy2014Start, Fy2014End, "10-K", "0000000101-15-000001", new(2015, 2, 20), "USD/shares"),
            Annual(AlfaCik, "EarningsPerShareDiluted", 2.69m, Fy2015Start, Fy2015End, "10-K", Fy15TenK, Fy15Filed, "USD/shares"));

        var fromLoss = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.ReportedGrowth, AnnualNetIncome));
        var perShare = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.ReportedGrowth, DilutedEps));

        fromLoss.Value.Should().BeNull();
        fromLoss.Unavailable.Should().Be("The year-earlier value is -50 USD; growth from a zero or negative base has no meaning.");
        perShare.Value.Should().BeNull();
        perShare.Unavailable.Should().Contain("different share bases");
    }

    [Fact]
    public async Task Ratio_WithAZeroMissingOrNewerDenominator_IsUnavailable()
    {
        await WriteFundamentalUniverseAsync();
        var denominators = new Dictionary<string, string>
        {
            ["ZeroLine"] = "a ratio to a zero or negative amount has no meaning",
            ["NeverReported"] = "us-gaap:NeverReported for the same period cannot be read. Not reported before the screen date",
            ["NewerLine"] = "us-gaap:NewerLine was reported to 2016-01-31, but us-gaap:NetIncomeLoss only to 2015-12-31"
        };
        await RetainFilerAsync(AlfaCik, ["ALFA"],
        [
            .. AlfaFacts(),
            Annual(AlfaCik, "ZeroLine", 0m, Fy2015Start, Fy2015End, "10-K", Fy15TenK, Fy15Filed),
            Annual(AlfaCik, "NewerLine", 900m, Fy2015Start, Fy2015End, "10-K", Fy15TenK, Fy15Filed),
            Annual(AlfaCik, "NewerLine", 950m, new(2015, 2, 1), new(2016, 1, 31), "10-KT", "0000000101-16-000005", new(2016, 3, 20))
        ]);

        foreach (var (concept, reason) in denominators)
        {
            var value = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.ReportedRatio, NetMargin with { Denominator = new(concept, "USD") }));
            value.Value.Should().BeNull(concept);
            value.Unavailable.Should().Contain(reason);
        }
    }

    [Theory]
    [InlineData("SplitAfterYearEnd", "StockSplit on 2016-03-14 is recorded after the fiscal year ended 2015-12-31")]
    [InlineData("AnnouncedSplit", "ReverseStockSplit on 2016-03-14")]
    [InlineData("SecondCommonClass", "The issuer also lists ALFB, another common share")]
    [InlineData("UnknownListing", "The issuer also lists ALFZ, which the Security Master does not identify")]
    [InlineData("NoListing", "lists no tickers")]
    [InlineData("OtherListingOnly", "none of which is this security")]
    [InlineData("PreferredCandidate", "The Security Master records it as Preferred Equity")]
    [InlineData("TradesInEuro", "It trades in EUR and earnings are reported in USD")]
    [InlineData("ForeignForm", "Earnings were read from 20-F, not a 10-K")]
    [InlineData("StalePrice", "its price is stale")]
    public async Task EarningsYield_WhenPriceAndEarningsMayNotDescribeTheSameShare_IsUnavailable(string condition, string reason)
    {
        await WriteBarsAsync("ALFA", condition == "StalePrice" ? 50 : null);
        var id = _master.Add("ALFA",
            classification: condition == "PreferredCandidate" ? "Preferred" : "Common",
            currency: condition == "TradesInEuro" ? "EUR" : "USD");
        await LinkAsync(id, "Alfa Inc", AlfaCik);
        IReadOnlyList<string> tickers = ["ALFA"];
        switch (condition)
        {
            case "SplitAfterYearEnd":
                _master.WithAction(id, CorporateActionEventTypes.StockSplit, new(2016, 3, 14), splitRatio: 2m);
                break;
            case "AnnouncedSplit":
                _master.WithAction(id, CorporateActionEventTypes.ReverseStockSplit, new(2016, 3, 14), splitRatio: 0.1m, state: CorporateActionLifecycleStates.Announced);
                break;
            case "SecondCommonClass":
                _master.Add("ALFB");
                tickers = ["ALFA", "ALFB"];
                break;
            case "UnknownListing":
                tickers = ["ALFA", "ALFZ"];
                break;
            case "NoListing":
                tickers = [];
                break;
            case "OtherListingOnly":
                _master.Add("ALFP", classification: "Preferred");
                tickers = ["ALFP"];
                break;
        }

        await RetainFilerAsync(AlfaCik, tickers, AlfaFacts(form: condition == "ForeignForm" ? "20-F" : "10-K"));

        var value = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.EarningsYield, DilutedEps));

        value.Value.Should().BeNull();
        value.Unavailable.Should().Contain(reason);
        value.Reported!.PeriodEnd.Should().Be(Fy2015End, "the filing read is still shown");
    }

    [Fact]
    public async Task EarningsYield_IsGivenBesideAListedPreferred_AClassShareWrittenWithADash_AndActionsThatDoNotChangeTheShare()
    {
        await WriteBarsAsync("ALFA");
        var id = _master.Add("ALFA");
        _master.AddTickerAlias("ALFA", "ALF.A");
        _master.Add("ALFP", classification: "Preferred");
        _master.WithAction(id, CorporateActionEventTypes.StockSplit, new(2015, 6, 1), splitRatio: 2m);
        _master.WithAction(id, CorporateActionEventTypes.Dividend, new(2016, 3, 14), cashPerShare: 0.1m);
        _master.WithAction(id, CorporateActionEventTypes.StockSplit, new(2016, 3, 15), splitRatio: 2m, state: CorporateActionLifecycleStates.Cancelled);
        await LinkAsync(id, "Alfa Inc", AlfaCik);
        await RetainFilerAsync(AlfaCik, ["ALF-A", "ALFP"], AlfaFacts());

        var value = await AlfaValueAsync(OneTerm(StrategyBuilderDiscoveryMetric.EarningsYield, DilutedEps));

        value.Unavailable.Should().BeNull();
        value.Value.Should().BeApproximately(0.1d, 1e-12);
    }

    public static TheoryData<StrategyBuilderDiscoveryMetric, StrategyBuilderDiscoveryFact?, string> RefusedTerms => new()
    {
        { StrategyBuilderDiscoveryMetric.ReportedGrowth, null, "needs the concept" },
        { StrategyBuilderDiscoveryMetric.ReportedGrowth, NetMargin, "remove the denominator" },
        { StrategyBuilderDiscoveryMetric.ReportedRatio, AnnualNetIncome, "needs the denominator" },
        { StrategyBuilderDiscoveryMetric.ReportedRatio, NetMargin with { Denominator = new("Revenues", "EUR") }, "nothing is converted" },
        { StrategyBuilderDiscoveryMetric.ReportedRatio, NetMargin with { Denominator = new("Revenues", "USD", EdgarReportingPeriod.Quarterly) }, "same kind of period" },
        { StrategyBuilderDiscoveryMetric.ReportedRatio, NetMargin with { Denominator = NetMargin }, "cannot have its own denominator" },
        { StrategyBuilderDiscoveryMetric.EarningsYield, AnnualNetIncome, "reads annual us-gaap earnings per share" },
        { StrategyBuilderDiscoveryMetric.EarningsYield, DilutedEps with { Unit = "USD" }, "per-share unit" },
        { StrategyBuilderDiscoveryMetric.EarningsYield, DilutedEps with { Period = EdgarReportingPeriod.Quarterly }, "reads annual us-gaap earnings per share" }
    };

    [Theory]
    [MemberData(nameof(RefusedTerms))]
    public async Task Screen_RefusesACalculatedFundamentalThatMixesUnlikeThings(StrategyBuilderDiscoveryMetric metric, StrategyBuilderDiscoveryFact? fact, string reason)
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/discovery/screen", OneTerm(metric, fact!), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryResponse>(Json))!.Error.Should().Contain(reason);
    }

    [Fact]
    public async Task EarningsYield_OnAdjustedPrices_IsRefusedByScreenAndComparison()
    {
        await WriteFundamentalUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();

        var screen = await client.PostAsJsonAsync($"{Base}/discovery/screen",
            QualityAtAPriceScreen() with { PriceBasis = StrategyBuilderDiscoveryPriceBasis.Adjusted }, Json);
        var compare = await client.PostAsJsonAsync($"{Base}/discovery/compare",
            new StrategyBuilderDiscoveryCompareRequest(["ALFA", "BETA"], _sessions[^1], 20, StrategyBuilderDiscoveryPriceBasis.Adjusted,
                Fundamentals: [new(StrategyBuilderDiscoveryMetric.EarningsYield, DilutedEps)]), Json);

        screen.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await screen.Content.ReadAsStringAsync()).Should().Contain("reads a price level");
        compare.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await compare.Content.ReadAsStringAsync()).Should().Contain("reads a price level");
    }

    [Fact]
    public void AScreenWithoutACalculatedRatio_SerialisesAsBefore_SoSavedCriteriaHashesHold()
    {
        var json = JsonSerializer.Serialize(ProfitableScreen(), StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryRequest);

        json.Should().Contain("NetIncomeLoss").And.NotContainEquivalentOf("denominator");
    }

    /// <summary>
    /// The whole journey: screen on fundamentals, compare the shortlist with a near miss, freeze it,
    /// see a restatement move the saved screen but not the population, then backtest the population.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Journey_ScreenCompareFreezeRestateAndBacktest_KeepsTheEvidenceThatSelectedEachMember(bool fixedCutoff)
    {
        await WriteFundamentalUniverseAsync();
        var screen = QualityAtAPriceScreen() with { Symbols = ["ALFA", "BETA"] };
        string screenId;
        StrategyBuilderResearchPopulation population;
        await using (var first = await CreateAppAsync(UserPermission.ManageStrategies))
        {
            var client = first.GetTestClient();

            // GAMA has no issuer link: it is compared on prices, and its fundamentals say why they are missing.
            var compare = await client.PostAsJsonAsync($"{Base}/discovery/compare",
                new StrategyBuilderDiscoveryCompareRequest(["ALFA", "BETA", "GAMA"], _sessions[^1], 20,
                    Fundamentals: [.. screen.Criteria!.Select(c => new StrategyBuilderDiscoveryFundamental(c.Metric, c.Fact))]), Json);
            compare.StatusCode.Should().Be(HttpStatusCode.OK, await compare.Content.ReadAsStringAsync());
            var compared = (await compare.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryCompareResponse>(Json))!;
            compared.Series!.Select(s => s.Fundamentals!.Count).Should().OnlyContain(count => count == 4);
            compared.Series![0].Fundamentals!.Take(3).Select(m => m.Value).Should().Equal(0.25d, 0.12d, 0.2d);
            compared.Series[1].Fundamentals!.Take(3).Select(m => m.Value).Should().Equal(-0.2d, -0.075d, -0.15d);
            compared.Series[2].Growth.Should().NotBeNull();
            compared.Series[2].Fundamentals.Should().OnlyContain(m => m.Value == null && m.Unavailable != null);
            compared.Warnings.Should().NotContain(w => w.Contains("latest periods end on different dates"));

            var save = await client.PostAsJsonAsync($"{Base}/discovery/saved-screens", new StrategyBuilderDiscoverySaveRequest("Quality at a price", screen), Json);
            screenId = (await save.Content.ReadFromJsonAsync<StrategyBuilderDiscoverySavedScreen>(Json))!.ScreenId;
            (await RunSavedAsync(client, screenId, fixedCutoff ? _sessions[^1] : _sessions[^2])).Entered.Should().ContainSingle().Which.Symbol.Should().Be("ALFA");

            var create = await client.PostAsJsonAsync($"{Base}/discovery/populations", new StrategyBuilderPopulationCreateRequest("Quality at a price", screen), Json);
            create.StatusCode.Should().Be(HttpStatusCode.OK, await create.Content.ReadAsStringAsync());
            population = (await create.Content.ReadFromJsonAsync<StrategyBuilderResearchPopulation>(Json))!;
        }

        // A 10-K/A filed 2016-04-04 restates FY2014 revenue to 900: growth falls to 11.1%, below the 25% asked for.
        await RetainFilerAsync(AlfaCik, ["ALFA"],
            [.. AlfaFacts(), Annual(AlfaCik, "Revenues", 900m, Fy2014Start, Fy2014End, "10-K/A", "0000000101-16-000009", new(2016, 4, 4))]);

        await using var restarted = await CreateAppAsync(UserPermission.ManageStrategies);
        var again = restarted.GetTestClient();
        var rerun = await RunSavedAsync(again, screenId, _sessions[^1]);
        var change = rerun.ChangedInputs.Single(c => c.Symbol == "ALFA");
        change.Before.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.ReportedGrowth).Inputs!.Select(i => i.Value).Should().Equal(1_000d, 800d);
        change.After.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.ReportedGrowth).Inputs!.Select(i => i.Value).Should().Equal(1_000d, 900d);
        rerun.Saved.Screen.Criteria.Should().BeEquivalentTo(screen.Criteria, "terms with a denominator survive a restart");
        rerun.Left.Should().ContainSingle().Which.Explanation.Should().ContainSingle().Which.Should()
            .Contain("met at 0.25 → not met at 0.1111")
            .And.Contain("restated from 800 first filed 2015-02-20")
            .And.Contain("10-K/A 0000000101-16-000009");

        var reread = (await again.GetFromJsonAsync<StrategyBuilderResearchPopulation>($"{Base}/discovery/populations/{population.PopulationId}", Json))!;
        reread.ContentHash.Should().Be(population.ContentHash);
        var member = reread.Members.Should().ContainSingle().Subject;
        member.Metrics.Single(m => m.Metric == StrategyBuilderDiscoveryMetric.ReportedGrowth).Inputs!.Select(i => i.Value).Should().Equal(1_000d, 800d);

        var scan = await again.PostAsJsonAsync($"{Base}/discovery/populations/{population.PopulationId}/scan",
            new StrategyBuilderPopulationScanRequest(
                new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.MeanReversionDip("ALFA"), _sessions[0], _sessions[^1], InitialCash: 25_000m),
                StrategyBuilderObjective.TotalReturn), Json);
        scan.StatusCode.Should().Be(HttpStatusCode.OK, await scan.Content.ReadAsStringAsync());
        var scanned = (await scan.Content.ReadFromJsonAsync<StrategyBuilderPopulationScanResponse>(Json))!;
        scanned.ContentHash.Should().Be(population.ContentHash);
        scanned.Scan.Rows.Should().ContainSingle().Which.Label.Should().Be("ALFA");
        scanned.Scan.Rows![0].Run.Error.Should().BeNull();
    }

    [Fact]
    public async Task Compare_WarnsWhenTheCandidatesFiscalPeriodsEndOnDifferentDates()
    {
        await WriteFundamentalUniverseAsync();
        await RetainFilerAsync(BetaCik, ["BETA"],
            Annual(BetaCik, "NetIncomeLoss", 90m, new(2014, 10, 1), new(2015, 9, 30), "10-K", "0000000102-15-000007", new(2015, 11, 20)));
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/discovery/compare",
            new StrategyBuilderDiscoveryCompareRequest(["ALFA", "BETA"], _sessions[^1], 20,
                Fundamentals: [new(StrategyBuilderDiscoveryMetric.ReportedFact, AnnualNetIncome)]), Json);
        var compared = (await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryCompareResponse>(Json))!;

        compared.Warnings.Should().Contain(w => w.Contains("latest periods end on different dates (ALFA 2015-12-31, BETA 2015-09-30)"));
        compared.Series!.Select(s => s.Fundamentals!.Single().Value).Should().Equal(120d, 90d);
    }
}
