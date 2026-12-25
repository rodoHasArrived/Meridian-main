using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services;
using Scenario = Meridian.Contracts.Workstation.HoldingsScenarioTokens;
using Records = Meridian.Contracts.Workstation.HoldingsScenarioRecordTokens;

namespace Meridian.Ui.Tests.Services;

/// <summary>The desktop reads and words the scenario and the replay as the browser does. Expected texts match its form tests.</summary>
public sealed class HoldingsStudiesTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset At = new(2026, 12, 25, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ScenarioForm_ReadsNumbersMovesAndTradesWithTheirSigns_AndRoundTrips()
    {
        var parsed = HoldingsScenarioPresentation.Parse(new("-25", "+15.5", "10", "-50", "4.25", "1.5", "20", "aapl -40%, MSFT 5", "SPY270618P00500000 2; AAPL -50"));

        parsed.Problems.Should().BeEmpty();
        parsed.Request.Should().BeEquivalentTo(new HoldingsScenarioRequest(-25m, [new("AAPL", -40m), new("MSFT", 5m)], 15.5m, -50m, 10, 4.25m, 1.5m, 20m, [new("SPY270618P00500000", 2m), new("AAPL", -50m)]));
        HoldingsScenarioPresentation.Parse(HoldingsScenarioPresentation.FormFor(parsed.Request!)).Request.Should().BeEquivalentTo(parsed.Request);
        HoldingsScenarioPresentation.Parse(HoldingsScenarioForm.Default).Request!.LossLimitPercent.Should().BeNull();
        HoldingsScenarioPresentation.Describe(parsed.Request!).Should().Be("Prices -25%, AAPL -40%, MSFT +5%, volatility +15.5 points, rates -50 bp, 10 days later, 2 trades tried");
    }

    [Fact]
    public void ScenarioForm_NamesEveryInputItCannotRead_InsteadOfTakingItAsZero()
    {
        HoldingsScenarioPresentation.Parse(HoldingsScenarioForm.Default with { Price = "", Days = "-1", Rate = "1e3", Symbols = "AAPL, MSFT 1, msft 2", Trades = "XOM 5%" })
            .Should().BeEquivalentTo(new HoldingsStudyParse<HoldingsScenarioRequest>(null,
            [
                "Enter a number for the price change.",
                "Enter whole days, zero or more.",
                "Enter a number for the interest rate change.",
                "\"AAPL\" is not a price change. Write a symbol and a percentage, such as AAPL -40.",
                "MSFT has more than one price change. Keep one.",
                "\"XOM 5%\" is not a trade. Write a symbol and a quantity, such as AAPL -50."
            ]));
        HoldingsScenarioPresentation.Parse(HoldingsScenarioForm.Default with { Price = "1,000", Trades = "AAPL 0" }).Problems.Should().HaveCount(2);
    }

    [Fact]
    public void ReplayForm_SendsDatesOrALength_NeverBoth_AndRoundTrips()
    {
        var form = HoldingsPeriodReplayPresentation.WithPeriod(HoldingsPeriodReplayForm.Default, "covid") with { Volatility = "+15", StandIns = "abnb qqq; SPX SPY", Trades = "AAPL -50", BarSource = " alpha " };
        var dates = HoldingsPeriodReplayPresentation.Parse(form).Request!;
        (dates.From, dates.To, dates.StretchSessions, dates.BarSource).Should().Be((new DateOnly(2020, 2, 19), new DateOnly(2020, 3, 23), null, "alpha"));
        dates.StandIns.Should().Equal(new HoldingsReplayStandInDto("ABNB", "QQQ"), new HoldingsReplayStandInDto("SPX", "SPY"));
        HoldingsPeriodReplayPresentation.FormFor(dates).Period.Should().Be("covid");
        HoldingsPeriodReplayPresentation.Parse(HoldingsPeriodReplayPresentation.FormFor(dates)).Request.Should().BeEquivalentTo(dates);

        var search = HoldingsPeriodReplayPresentation.Parse(HoldingsPeriodReplayPresentation.WithPeriod(form, HoldingsPeriodReplayPresentation.Costliest) with { Stretch = "63", Search = "500" }).Request!;
        (search.From, search.To, search.StretchSessions, search.SearchSessions).Should().Be((null, null, 63, 500));
        HoldingsPeriodReplayPresentation.Parse(HoldingsPeriodReplayPresentation.FormFor(search)).Request.Should().BeEquivalentTo(search);
        HoldingsPeriodReplayPresentation.PeriodChoices.Skip(1).SkipLast(1).Should().OnlyContain(choice => HoldingsPeriodReplayPresentation.Parse(HoldingsPeriodReplayPresentation.WithPeriod(form, choice.Value)).Problems.Count == 0);
    }

    [Fact]
    public void ReplayForm_NamesEveryInputItCannotRead_AndAnEditedKnownPeriodIsNoLongerThatPeriod()
    {
        var form = HoldingsPeriodReplayForm.Default with { Period = HoldingsPeriodReplayPresentation.ChosenDates, To = "2020", Volatility = "", StandIns = "ABNB, SPX SPY, spx IVV" };
        HoldingsPeriodReplayPresentation.Parse(form).Problems.Should().Equal(
            "Enter the period's first date as year-month-day, such as 2020-02-19.", "Enter the period's last date as year-month-day, such as 2020-02-19.",
            "Enter a number for the option volatility change.",
            "\"ABNB\" is not a stand-in. Write the symbol and the one it moves like, such as ABNB QQQ.", "SPX has more than one stand-in. Keep one.");
        var covid = HoldingsPeriodReplayPresentation.WithPeriod(HoldingsPeriodReplayForm.Default, "covid");
        HoldingsPeriodReplayPresentation.WithDates(covid, covid.From, "2020-03-24").Period.Should().Be(HoldingsPeriodReplayPresentation.ChosenDates);
        HoldingsPeriodReplayPresentation.Parse(covid with { To = covid.From }).Problems.Should().Equal("The last date must be after the first.");
    }

    [Fact]
    public void ScenarioView_ShowsCausesLimitsGridAndHoldings_AndNeverAMissingFigureAsZero()
    {
        var view = HoldingsScenarioPresentation.Build(ScenarioResult());

        view.Coverage.Should().Contain("Starts from prices observed 2026-12-25 09:30 UTC.").And.Contain("cover 80% of gross holdings").And.Contain("They say nothing about BOND,");
        Rows(view, "Causes").Should().Equal(
            "Change in value|-1,900.00 USD, -19% of portfolio value|-900.00 USD, -9% of portfolio value|+1,000.00 USD",
            "From prices alone|-2,000.00 USD|-1,000.00 USD|+1,000.00 USD", "From option volatility alone|+100.00 USD|+100.00 USD|0.00 USD");
        Table(view, "Causes").Note.Should().Contain("prices alone would change the value by -2,500.00 USD, or -1,000.00 USD after the trades");
        Table(view, "LossLimit").Title.Should().Be("What it takes to lose 25% (2,500.00 USD)");
        Rows(view, "LossLimit").Should().Equal("If prices fall|-26.32%|Not reached by -99%", "If prices rise|Not reached by +100%|Not reached by +100%");
        Rows(view, "Conditions").Should().Equal("-20%|-1,900.00 USD|-1,800.00 USD", "0%|0.00 USD|+100.00 USD");
        Rows(view, "Holdings").Should().Equal(
            "AAA|10,000.00 USD|-2,000.00 USD|50|-1,000.00 USD|Moves with its price, -20%.",
            "AAA270618P00080000|500.00 USD|+100.00 USD|1|+100.00 USD|Option on AAA at 100, moved -20%. Volatility 30% now, 45% in the scenario.",
            "BOND|No current value|Not measured||Not measured|Left out: No price.");
        view.Tables.Should().OnlyContain(table => table.Rows.All(row => row.Cells.Length == table.Columns.Count));
        HoldingsScenarioPresentation.Build(ScenarioResult(), kept: true).Tables.SelectMany(table => table.Columns).Should().NotContain(column => column.Label.Contains("now"));

        var none = HoldingsScenarioPresentation.Build(ScenarioResult() with { Current = null, Proposed = null, Status = Scenario.StatusUnavailable });
        none.Tables.Select(table => table.Id).Should().Equal("Holdings");
        none.Coverage.Should().BeEmpty();
    }

    [Fact]
    public void ReplayView_ShowsMeasuresStretchesPathAndHoldings_AndOffersTheOtherStretches()
    {
        var replay = ReplayResult();
        var view = HoldingsPeriodReplayPresentation.Build(replay);

        view.Coverage.Should().Be("3 price moves replayed. 1 date not shown because a holding had no close. The figures cover 80% of gross holdings by value. They say nothing about NEW, which could make the loss larger or smaller. To include NEW, backfill the period or enter a stand-in: a symbol with history that you expect to move alike.");
        Rows(view, "Measures").Should().Equal(
            "Change by the end|-2,000.00 USD, -20% of portfolio value", "Lowest point against today|-4,000.00 USD, -40% of portfolio value, on 2020-03-04",
            "Largest fall from a high point|4,000.00 USD, 2020-03-02 to 2020-03-04", "Back at today's value|Not within the period");
        Rows(view, "Holdings")[0].Should().Be("AAA|10,000.00 USD|-20%|-2,000.00 USD|-4,000.00 USD|alpha, split-adjusted. Other providers: beta -19.5%, gamma Not available.");
        Rows(view, "Stretches").Should().Equal("2020-03-02 to 2020-03-05|-2,000.00 USD|AAA (-2,000.00 USD)", "2022-06-01 to 2022-06-06|-500.00 USD|AAA (-500.00 USD)");
        view.Path.Select(point => point.Now).Should().Equal(0d, -1_000d, -4_000d, -2_000d);
        HoldingsPeriodReplayPresentation.OtherStretches(replay).Should().Equal(new HoldingsReplayStretchChoice("Replay 2022-06-01 to 2022-06-06", new(2022, 6, 1), new(2022, 6, 6)));
        HoldingsPeriodReplayPresentation.SelectableSources(replay, "ALPHA").Should().Equal("alpha", "beta", "gamma");
        view.Tables.Should().OnlyContain(table => table.Rows.All(row => row.Cells.Length == table.Columns.Count));

        var kept = HoldingsPeriodReplayPresentation.Build(replay, kept: true);
        kept.Tables.SelectMany(table => table.Columns.Select(column => column.Label).Concat(table.Rows.Select(row => row.Cells[0]))).Should().NotContain(text => text.Contains("now") || text.Contains("today"));
    }

    [Fact]
    public async Task Client_KeepsListsOpensComparesAndDeletes_ForTheAccountItIsGiven()
    {
        var sent = new List<string>();
        using var api = Api(async request =>
        {
            sent.Add($"{request.Method} {request.RequestUri!.PathAndQuery} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync())}".Trim());
            return request.Method == HttpMethod.Delete ? new(HttpStatusCode.NoContent)
                : request.RequestUri.AbsolutePath.EndsWith("/since", StringComparison.Ordinal) ? Json(Since())
                : request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/records", StringComparison.Ordinal)
                    ? Json(new HoldingsReplayRecordListDto([new(Id, "Spring", "why", At, "ops", Records.SourcePaper, new(StretchSessions: 21), new(2020, 3, 2), new(2020, 3, 5), "USD", -2_000m, -4_000m, 1)], 1, 2))
                    : Json(new HoldingsReplayRecordDto(Id, "Spring", "why", At, "ops", Records.SourceBroker, ReplayResult(), "digest"));
        });
        var client = new HoldingsPeriodReplayClient(api);

        var kept = (await client.KeepAsync(new(StretchSessions: 21), "Spring", null, "a b", default)).Value!;
        (kept.RecordId, kept.Title).Should().Be((Id, "Spring, as kept"));
        kept.Detail.Should().Be("Kept 2026-12-25 09:30 UTC by ops, from holdings a broker reported. Today's prices do not change it. why");
        var list = (await client.ListAsync(null, default)).Value!;
        list.Note.Should().Be("1 kept file could not be read. 2 older ones are not listed.");
        list.Rows.Single().Should().BeEquivalentTo(new { RecordId = Id, Kept = "2026-12-25 09:30 UTC, simulated book", Assumptions = "2020-03-02 to 2020-03-05, costliest 21 days", Change = "-2,000.00 USD, 1 left out" });
        (await client.OpenAsync(Id, null, default)).Error.Should().BeEmpty();
        var since = (await client.CompareAsync(Id, "a b", default)).Value!;
        (await client.DeleteAsync(Id, null, default)).Should().BeEmpty();

        sent.Select(line => line.Split(" {")[0]).Should().Equal(
            "POST /api/portfolio/period-replay/records?fundAccountId=a%20b", "GET /api/portfolio/period-replay/records", $"GET /api/portfolio/period-replay/records/{Id}",
            $"POST /api/portfolio/period-replay/records/{Id}/since?fundAccountId=a%20b", $"DELETE /api/portfolio/period-replay/records/{Id}");
        sent[0].Should().Contain("\"name\":\"Spring\"").And.Contain("\"stretchSessions\":21");

        Rows(since.Result, "Measures").Should().Equal("Change by the end|-4,000.00 USD|-4,800.00 USD", "Lowest point against the start|-8,000.00 USD|-9,600.00 USD", "Day of the lowest point|2020-03-04|Never below the start");
        Table(since.Result, "Parts").Title.Should().Be("Why the change by the end differs by -800.00 USD");
        Rows(since.Result, "Parts").Should().Equal("What you hold changed|-2,000.00 USD", "Prices, volatility and time|+800.00 USD", "Both changing together|+400.00 USD");
        Rows(since.Result, "Holdings").Should().Equal(
            "AAA|100 → 150|-4,000.00 USD|-4,800.00 USD|-800.00 USD|-2,000.00 USD|+800.00 USD|+400.00 USD|Held", "NEW|0 → 1|Not measured|Not measured|Not measured||||Not measured both times: No price.");
        since.Result.Coverage.Should().StartWith("Kept result not reproduced. Assumptions: 2020-03-02 to 2020-03-05.");
    }

    [Theory]
    [InlineData(409, "{\"detail\":\"There is no replay to keep.\"}", "There is no replay to keep.")]
    [InlineData(422, "{\"detail\":\"It no longer matches what was kept.\"}", "It no longer matches what was kept.")]
    [InlineData(403, "{\"detail\":\"internal\"}", "You do not have permission to read these holdings.")]
    [InlineData(500, "{\"detail\":\"stack trace\"}", "The replay could not be kept. Check the workstation service and try again.")]
    [InlineData(200, "", "No complete answer came back, so the replay may have been kept. Look for it in the list before trying again.")]
    public async Task Client_KeepThatFails_SaysWhy_AndIsSentOnce(int status, string body, string expected)
    {
        var requests = 0;
        using var api = Api(_ =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
        });

        var reply = await new HoldingsPeriodReplayClient(api).KeepAsync(new(StretchSessions: 21), "x", null, null, default);

        reply.Should().Be(new HoldingsStudyReply<KeptHoldingsStudyView>(null, expected));
        requests.Should().Be(1);
    }

    [Theory]
    [InlineData(404, "")]
    [InlineData(500, "The scenario could not be deleted. Check the workstation service and try again.")]
    public async Task Client_DeletingOneThatIsAlreadyGone_IsDone(int status, string expected)
    {
        using var api = Api(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{}") }));
        (await new HoldingsScenarioClient(api).DeleteAsync(Id, null, default)).Should().Be(expected);
    }

    // ------------------------------------------------------------------ //

    private static HoldingsStudyTable Table(HoldingsStudyView view, string id) => view.Tables.Single(table => table.Id == id);

    private static string[] Rows(HoldingsStudyView view, string id) => [.. Table(view, id).Rows.Select(row => string.Join("|", row.Cells))];

    private static HoldingsScenarioDto ScenarioResult() => new(
        Scenario.StatusPartial, "Summary.", "holdings-scenario/1", At, "USD", 10_000m, new(), At, At, 0.8m,
        new(-1_900m, -0.19m, -2_000m, 100m, 0m, 0m, 0m, -2_500m), new(-900m, -0.09m, -1_000m, 100m, 0m, 0m, 0m, -1_000m), null,
        [
            new("BOND", 5m, null, null, null, null, null, null, null, null, null, null, null, "No price."),
            new("AAA270618P00080000", 1m, 500m, Scenario.KindOption, "AAA", 100m, -20m, 0.30m, 0.45m, new(2027, 6, 18), 100m, 1m, 100m, null),
            new("AAA", 100m, 10_000m, Scenario.KindShare, "AAA", 100m, -20m, null, null, null, -2_000m, 50m, -1_000m, null)
        ],
        new([-20m, 0m], [0m, 10m], [[new(-1_900m, -900m), new(-1_800m, -800m)], [new(-0.001m, 0m), new(100m, 100m)]]),
        new(25m, 2_500m, -99m, 100m, new(Scenario.BreachReached, -26.32m), new(Scenario.BreachNotReached, null), new(Scenario.BreachNotReached, null), new(Scenario.BreachNotReached, null)),
        null, ["A check."], ["Method."], ["Limit."], "abc");

    private static HoldingsPeriodReplayDto ReplayResult()
    {
        var day = new DateOnly(2020, 3, 2);
        return new(HoldingsPeriodReplayTokens.StatusPartial, "Summary.", "holdings-period-replay/1", At, "USD", 10_000m, new(StretchSessions: 21), day, day.AddDays(3), 3, 1, 0.8m,
            new(-2_000m, -0.2m, -4_000m, -0.4m, day.AddDays(2), 4_000m, day, day.AddDays(2), null), null, null,
            [new(day, 0m, null), new(day.AddDays(1), -1_000m, null), new(day.AddDays(2), -4_000m, null), new(day.AddDays(3), -2_000m, null)],
            [
                new("NEW", 1m, 100m, Scenario.KindShare, "NEW", null, null, null, [], null, null, null, null, null, null, null, [], "No bars.", HoldingsPeriodReplayTokens.LeftOutHistory),
                new("AAA", 100m, 10_000m, Scenario.KindShare, "AAA", null, "alpha", "SplitAdjusted", ["alpha", "beta", "gamma"], -0.2, -0.4, -2_000m, -4_000m, null, null, null,
                    [new("alpha", "SplitAdjusted", -0.2), new("beta", "SplitAdjusted", -0.195), new("gamma", "Raw", null)], null, null)
            ],
            new(21, day, new(2022, 6, 30), 580, [new(day, day.AddDays(3), -2_000m, null, null, "AAA", -2_000m), new(new(2022, 6, 1), new(2022, 6, 6), -500m, null, null, "AAA", -500m)], null),
            [], ["Method."], ["Limit."], "abc");
    }

    private static HoldingsReplaySinceDto Since()
    {
        var day = new DateOnly(2020, 3, 2);
        HoldingsReplayMeasureDto Measure(decimal end, decimal worst, DateOnly? on) => new(end, null, worst, null, on, 0m, null, null, null);
        var parts = new HoldingsScenarioDifferenceDto(-800m, -2_000m, 800m, 400m, 0m);
        return new(Id, "Spring", At, At, "Summary.", "m/2", "m/1", false, "It differs.", "USD", "USD", new(day, day.AddDays(3)), day, day.AddDays(3),
            Measure(-4_000m, -8_000m, day.AddDays(2)), Measure(-4_800m, -9_600m, null), parts,
            [new("AAA", Records.RowHeld, 100m, 150m, -4_000m, -4_800m, parts, null), new("NEW", Records.RowCoverage, 0m, 1m, null, null, null, "No price.")], [], ["Method."]);
    }

    private static ApiClientService Api(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) => new(new StubFactory(handle));

    private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web)) };

    private sealed class StubFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(handle));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
