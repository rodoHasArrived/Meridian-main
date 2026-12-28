using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Backtesting.Tests;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.EntityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.EntityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Storage.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// Fundamental screening in investment discovery: a researcher screens stored instruments on
/// values their issuers reported to EDGAR, as of a date. Facts are reached through the security's
/// issuer link and CIK, admitted only from filings made before the screen date, and shown with the
/// filing they came from. Every expectation is worked out from the synthetic filings written here.
/// </summary>
public sealed partial class StrategyBuilderDiscoveryReportedFactEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder";
    private const string Source = "synthetic-feed";
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string AlfaCik = "0000000101";
    private const string BetaCik = "0000000102";
    private const string OldXyzCik = "0000000103";
    private const string NewXyzCik = "0000000104";
    private const string DeltCik = "0000000105";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly StrategyBuilderDiscoveryFact AnnualNetIncome = new("NetIncomeLoss", "USD");

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"discovery-facts-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
    private readonly InMemoryEntityMasterStore _entities = new();
    private readonly FileEdgarReferenceDataStore _edgar;
    private readonly FakeSecurityMaster _master = new();
    private readonly Dictionary<string, Guid> _ids = new(StringComparer.Ordinal);

    public StrategyBuilderDiscoveryReportedFactEndpointsTests()
    {
        Directory.CreateDirectory(_dataRoot);
        _edgar = new FileEdgarReferenceDataStore(new StorageOptions { RootPath = _dataRoot });
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    private static readonly DateOnly Fy2014Start = new(2014, 1, 1);
    private static readonly DateOnly Fy2014End = new(2014, 12, 31);
    private static readonly DateOnly Fy2015Start = new(2015, 1, 1);
    private static readonly DateOnly Fy2015End = new(2015, 12, 31);

    /// <summary>
    /// ALFA earned 50 in FY2014 (10-K filed 2015-02-20) and 120 in FY2015 (10-K filed 2016-02-25).
    /// BETA lost 30 in FY2015. GAMA has no issuer link. DELT's issuer has a CIK but nothing retained.
    /// </summary>
    private async Task WriteUniverseAsync()
    {
        foreach (var symbol in new[] { "ALFA", "BETA", "GAMA", "DELT" })
        {
            await WriteBarsAsync(symbol);
            _ids[symbol] = _master.Add(symbol, issuer: $"{symbol} Inc");
        }

        await LinkAsync(_ids["ALFA"], "Alfa Inc", AlfaCik);
        await LinkAsync(_ids["BETA"], "Beta Inc", BetaCik);
        await LinkAsync(_ids["DELT"], "Delta Inc", DeltCik);

        await RetainAsync(AlfaCik,
            Annual(AlfaCik, "NetIncomeLoss", 50m, Fy2014Start, Fy2014End, "10-K", "0000000101-15-000001", new(2015, 2, 20)),
            Annual(AlfaCik, "NetIncomeLoss", 120m, Fy2015Start, Fy2015End, "10-K", "0000000101-16-000001", new(2016, 2, 25)),
            // A quarter filed in the same 10-K is not an annual period and is never read as one.
            Annual(AlfaCik, "NetIncomeLoss", 40m, new(2015, 10, 1), Fy2015End, "10-K", "0000000101-16-000001", new(2016, 2, 25)),
            Annual(AlfaCik, "Revenues", 1_000m, Fy2015Start, Fy2015End, "10-K", "0000000101-16-000001", new(2016, 2, 25)));
        await RetainAsync(BetaCik,
            Annual(BetaCik, "NetIncomeLoss", -30m, Fy2015Start, Fy2015End, "10-K", "0000000102-16-000001", new(2016, 3, 1)),
            Annual(BetaCik, "Revenues", 400m, Fy2015Start, Fy2015End, "10-K", "0000000102-16-000001", new(2016, 3, 1)));
    }

    private StrategyBuilderDiscoveryRequest ProfitableScreen(DateOnly? asOf = null,
        StrategyBuilderDiscoveryMissingPolicy missing = StrategyBuilderDiscoveryMissingPolicy.Exclude, double threshold = 0d) =>
        new(
            Symbols: ["ALFA", "BETA", "GAMA", "DELT"],
            AsOf: asOf ?? _sessions[^1],
            Criteria: [new(StrategyBuilderDiscoveryMetric.ReportedFact, StrategyBuilderDiscoveryComparison.AtLeast, threshold, Fact: AnnualNetIncome)],
            Ranking: [new(StrategyBuilderDiscoveryMetric.ReportedFact, Fact: new("Revenues", "USD"))],
            MissingData: missing);

    [Fact]
    public async Task Screen_OnReportedFacts_ShortlistsTheExpectedIssuers_WithTheFilingBehindEachValue()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var result = await ScreenAsync(app.GetTestClient(), ProfitableScreen());

        // ALFA reported 120 for FY2015 (>= 0); BETA reported -30. GAMA and DELT have no admissible value.
        result.Shortlist.Should().Equal(_ids["ALFA"].ToString("N"));
        var alfa = Row(result, "ALFA");
        alfa.Status.Should().Be(StrategyBuilderDiscoveryStatus.Qualifies);
        var income = alfa.Metrics.Single(m => m.Fact == AnnualNetIncome with { MaxPeriodAgeDays = 456 });
        income.Value.Should().Be(120d);
        income.Unit.Should().Be("USD");
        income.Reported.Should().BeEquivalentTo(new
        {
            Cik = AlfaCik,
            Form = "10-K",
            AccessionNumber = "0000000101-16-000001",
            FiledDate = new DateOnly(2016, 2, 25),
            PeriodStart = Fy2015Start,
            PeriodEnd = Fy2015End
        });
        income.Basis.Should().Contain("10-K 0000000101-16-000001 filed 2016-02-25").And.Contain("2015-01-01 to 2015-12-31");
        alfa.Criteria[0].Evidence.Should().Be(income.Basis);
        alfa.Criteria[0].Description.Should().Be("Reported annual us-gaap:NetIncomeLoss (USD) at least 0");

        Row(result, "BETA").Status.Should().Be(StrategyBuilderDiscoveryStatus.Fails);
        Row(result, "BETA").Criteria[0].Value.Should().Be(-30d);

        var gama = Row(result, "GAMA");
        gama.Status.Should().Be(StrategyBuilderDiscoveryStatus.Incomplete);
        gama.Criteria[0].Outcome.Should().Be(StrategyBuilderDiscoveryOutcome.Unknown);
        gama.Criteria[0].Value.Should().BeNull("a missing reported value is never zero");
        gama.Criteria[0].Reason.Should().Contain("No issuer is linked");
        Row(result, "DELT").Criteria[0].Reason.Should().Contain($"No EDGAR facts are retained for CIK {DeltCik}");

        result.Limitations.Should().Contain(l => l.Contains("admitted by filing date"))
            .And.Contain(l => l.Contains("not to a share class"))
            .And.Contain(l => l.Contains("the earnings yield is the only valuation ratio calculated"))
            .And.NotContain(l => l.Contains("year earlier"), "limits of metrics the screen does not use are not listed");
    }

    [Fact]
    public async Task Screen_KeepAsUnverified_ShortlistsMissingFactsUnranked_AndNeverAsZero()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var result = await ScreenAsync(app.GetTestClient(), ProfitableScreen(missing: StrategyBuilderDiscoveryMissingPolicy.KeepAsUnverified));

        result.Rows!.Where(r => r.Shortlisted).Select(r => r.Symbol).Should().BeEquivalentTo("ALFA", "DELT", "GAMA");
        Row(result, "ALFA").Rank.Position.Should().Be(1);
        Row(result, "GAMA").Rank.Position.Should().BeNull();
        Row(result, "GAMA").Rank.Unranked.Should().Contain("Reported annual us-gaap:Revenues (USD)");
    }

    [Fact]
    public async Task Screen_AsOfAPastDate_ReadsOnlyFilingsMadeBeforeIt()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();
        var filingDay = new DateOnly(2016, 2, 25);

        // On the FY2015 10-K's filing day that filing is not yet admitted: the FY2014 value (50) is read.
        var onFilingDay = await ScreenAsync(client, ProfitableScreen(filingDay, threshold: 100d) with { Symbols = ["ALFA"], Ranking = [] });
        var before = Row(onFilingDay, "ALFA");
        before.Criteria[0].Should().BeEquivalentTo(new { Outcome = StrategyBuilderDiscoveryOutcome.NotMet, Value = 50d });
        before.Metrics[0].Reported!.PeriodEnd.Should().Be(Fy2014End);

        var dayAfter = await ScreenAsync(client, ProfitableScreen(filingDay.AddDays(1), threshold: 100d) with { Symbols = ["ALFA"], Ranking = [] });
        Row(dayAfter, "ALFA").Criteria[0].Should().BeEquivalentTo(new { Outcome = StrategyBuilderDiscoveryOutcome.Met, Value = 120d });

        // A value whose period ended too long ago is stale, not silently used.
        var strict = ProfitableScreen(filingDay) with
        {
            Symbols = ["ALFA"],
            Ranking = [],
            Criteria = [new(StrategyBuilderDiscoveryMetric.ReportedFact, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Fact: AnnualNetIncome with { MaxPeriodAgeDays = 300 })]
        };
        var stale = Row(await ScreenAsync(client, strict), "ALFA");
        stale.Criteria[0].Outcome.Should().Be(StrategyBuilderDiscoveryOutcome.Unknown);
        stale.Criteria[0].Reason.Should().Contain("ended 2014-12-31, 421 days earlier").And.Contain("stale");
    }

    [Fact]
    public async Task Screen_TellsTwoSecuritiesSharingATickerApart_ByTheirOwnIssuersFacts()
    {
        await WriteBarsAsync("XYZ");
        var original = _master.Add("XYZ", issuer: "Original Co");
        var successor = _master.Reassign("XYZ", _sessions[60], issuer: "Successor Co");
        await LinkAsync(original, "Original Co", OldXyzCik);
        await LinkAsync(successor, "Successor Co", NewXyzCik);
        await RetainAsync(OldXyzCik, Annual(OldXyzCik, "NetIncomeLoss", 10m, Fy2015Start, Fy2015End, "10-K", "0000000103-16-000001", new(2016, 1, 20)));
        await RetainAsync(NewXyzCik, Annual(NewXyzCik, "NetIncomeLoss", -5m, Fy2015Start, Fy2015End, "10-K", "0000000104-16-000001", new(2016, 1, 20)));
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();

        var early = Row(await ScreenAsync(client, ProfitableScreen(_sessions[40]) with { Symbols = ["XYZ"], Ranking = [] }), "XYZ");
        var late = Row(await ScreenAsync(client, ProfitableScreen(_sessions[^1]) with { Symbols = ["XYZ"], Ranking = [] }), "XYZ");

        early.IdentityKey.Should().Be(original.ToString("N"));
        early.Criteria[0].Value.Should().Be(10d);
        early.Metrics[0].Reported!.Cik.Should().Be(OldXyzCik);
        late.IdentityKey.Should().Be(successor.ToString("N"));
        late.Criteria[0].Value.Should().Be(-5d);
        late.Metrics[0].Reported!.Cik.Should().Be(NewXyzCik);
    }

    [Fact]
    public async Task FixedCutoff_BackdatedIssuerLinkReportsNewInputsWithoutChangingOriginalPopulation()
    {
        await WriteUniverseAsync();
        var screen = ProfitableScreen(threshold: -100d) with { Symbols = ["ALFA"] };
        string screenId;
        StrategyBuilderResearchPopulation frozen;
        await using (var app = await CreateAppAsync(UserPermission.ManageStrategies))
        {
            var client = app.GetTestClient();
            var save = await client.PostAsJsonAsync($"{Base}/discovery/saved-screens",
                new StrategyBuilderDiscoverySaveRequest("Link correction", screen), Json);
            screenId = (await save.Content.ReadFromJsonAsync<StrategyBuilderDiscoverySavedScreen>(Json))!.ScreenId;
            await RunSavedAsync(client, screenId, _sessions[^1]);
            var create = await client.PostAsJsonAsync($"{Base}/discovery/populations",
                new StrategyBuilderPopulationCreateRequest("Original link", screen), Json);
            frozen = (await create.Content.ReadFromJsonAsync<StrategyBuilderResearchPopulation>(Json))!;
        }

        var replacement = (await _entities.FindByCikAsync(BetaCik))!;
        await _entities.LinkIssuerAsync(_ids["ALFA"], replacement.EntityId, new(2016, 1, 1), "correction");
        await using var restarted = await CreateAppAsync(UserPermission.ManageStrategies);
        var again = restarted.GetTestClient();
        var result = await RunSavedAsync(again, screenId, _sessions[^1]);
        result.Entered.Should().BeEmpty();
        result.Left.Should().BeEmpty();
        var change = result.ChangedInputs.Should().ContainSingle().Which;
        change.Before.Single(m => m.Fact!.Concept == "NetIncomeLoss").Reported!.Cik.Should().Be(AlfaCik);
        change.After.Single(m => m.Fact!.Concept == "NetIncomeLoss").Reported!.Cik.Should().Be(BetaCik);
        change.After.Single(m => m.Fact!.Concept == "NetIncomeLoss").IssuerLink!.IssuerEntityId.Should().Be(replacement.EntityId);
        var original = await again.GetFromJsonAsync<StrategyBuilderResearchPopulation>(
            $"{Base}/discovery/populations/{frozen.PopulationId}", Json);
        original!.ContentHash.Should().Be(frozen.ContentHash);
        original.Members.Should().BeEquivalentTo(frozen.Members);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedScreen_AfterRestartAndRestatement_ExplainsWhichFilingMovedTheCandidate_WhileTheFrozenPopulationStays(bool fixedCutoff)
    {
        await WriteUniverseAsync();
        var screen = ProfitableScreen(threshold: 100d) with { Symbols = ["ALFA", "BETA"], AsOf = null };
        string screenId;
        StrategyBuilderResearchPopulation population;
        await using (var first = await CreateAppAsync(UserPermission.ManageStrategies))
        {
            var client = first.GetTestClient();
            var save = await client.PostAsJsonAsync($"{Base}/discovery/saved-screens", new StrategyBuilderDiscoverySaveRequest("Profitable", screen), Json);
            save.StatusCode.Should().Be(HttpStatusCode.OK);
            screenId = (await save.Content.ReadFromJsonAsync<StrategyBuilderDiscoverySavedScreen>(Json))!.ScreenId;
            var firstRun = await RunSavedAsync(client, screenId, fixedCutoff ? _sessions[^1] : new DateOnly(2016, 3, 31));
            firstRun.Entered.Should().ContainSingle().Which.Symbol.Should().Be("ALFA");

            var create = await client.PostAsJsonAsync($"{Base}/discovery/populations",
                new StrategyBuilderPopulationCreateRequest("Profitable at quarter end", screen with { AsOf = fixedCutoff ? _sessions[^1] : new DateOnly(2016, 3, 31) }), Json);
            create.StatusCode.Should().Be(HttpStatusCode.OK);
            population = (await create.Content.ReadFromJsonAsync<StrategyBuilderResearchPopulation>(Json))!;
        }

        // A 10-K/A filed 2016-04-04 restates ALFA's FY2015 income from 120 to 80, below the 100 asked for.
        await RetainAsync(AlfaCik,
            Annual(AlfaCik, "NetIncomeLoss", 50m, Fy2014Start, Fy2014End, "10-K", "0000000101-15-000001", new(2015, 2, 20)),
            Annual(AlfaCik, "NetIncomeLoss", 120m, Fy2015Start, Fy2015End, "10-K", "0000000101-16-000001", new(2016, 2, 25)),
            Annual(AlfaCik, "Revenues", 1_000m, Fy2015Start, Fy2015End, "10-K", "0000000101-16-000001", new(2016, 2, 25)),
            Annual(AlfaCik, "NetIncomeLoss", 80m, Fy2015Start, Fy2015End, "10-K/A", "0000000101-16-000009", new(2016, 4, 4)));

        await using var restarted = await CreateAppAsync(UserPermission.ManageStrategies);
        var again = restarted.GetTestClient();
        var listed = await again.GetFromJsonAsync<IReadOnlyList<StrategyBuilderDiscoverySavedScreen>>($"{Base}/discovery/saved-screens", Json);
        listed!.Single().Screen.Criteria.Should().BeEquivalentTo(screen.Criteria, "the reported-fact criterion survives a restart");

        var rerun = await RunSavedAsync(again, screenId, _sessions[^1]);

        var change = rerun.ChangedInputs.Single(c => c.Symbol == "ALFA");
        change.Before.Single(m => m.Fact!.Concept == "NetIncomeLoss").Value.Should().Be(120);
        change.After.Single(m => m.Fact!.Concept == "NetIncomeLoss").Value.Should().Be(80);
        change.After.Single(m => m.Fact!.Concept == "NetIncomeLoss").Reported!.DatasetId.Should().NotBe(change.Before.Single(m => m.Fact!.Concept == "NetIncomeLoss").Reported!.DatasetId);
        var left = rerun.Left.Should().ContainSingle().Subject;
        left.Symbol.Should().Be("ALFA");
        left.Explanation.Should().ContainSingle().Which.Should()
            .StartWith("Reported annual us-gaap:NetIncomeLoss (USD) at least 100: met at 120 → not met at 80.")
            .And.Contain("Now: Reported by CIK 0000000101 in 10-K/A 0000000101-16-000009 filed 2016-04-04")
            .And.Contain("before: Reported by CIK 0000000101 in 10-K 0000000101-16-000001 filed 2016-02-25");

        var reread = await again.GetFromJsonAsync<StrategyBuilderResearchPopulation>($"{Base}/discovery/populations/{population.PopulationId}", Json);
        reread!.ContentHash.Should().Be(population.ContentHash);
        var member = reread.Members.Should().ContainSingle().Subject;
        member.Metrics.Should().BeEquivalentTo(population.Members.Single().Metrics);
        member.Metrics.Single(m => m.Fact!.Concept == "NetIncomeLoss").IssuerLink.Should().NotBeNull();
        member.Symbol.Should().Be("ALFA");
        member.Metrics.Single(m => m.Fact!.Concept == "NetIncomeLoss").Should().BeEquivalentTo(new { Value = 120d },
            "the population keeps the value and filing that selected it");
        member.Metrics.Single(m => m.Fact!.Concept == "NetIncomeLoss").Reported!.Form.Should().Be("10-K");
    }

    [Fact]
    public async Task Screen_RefusesAReportedFactTermWithoutAFact_AndACalculatedMetricWithOne()
    {
        await WriteUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();

        var noFact = await client.PostAsJsonAsync($"{Base}/discovery/screen", ProfitableScreen() with
        {
            Criteria = [new(StrategyBuilderDiscoveryMetric.ReportedFact, StrategyBuilderDiscoveryComparison.AtLeast, 0d)]
        }, Json);
        noFact.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await noFact.Content.ReadAsStringAsync()).Should().Contain("concept, unit and period");

        var stray = await client.PostAsJsonAsync($"{Base}/discovery/screen", ProfitableScreen() with
        {
            Criteria = [new(StrategyBuilderDiscoveryMetric.TotalReturn, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Window: 20, Fact: AnnualNetIncome)]
        }, Json);
        stray.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var badUnit = await client.PostAsJsonAsync($"{Base}/discovery/screen", ProfitableScreen() with
        {
            Criteria = [new(StrategyBuilderDiscoveryMetric.ReportedFact, StrategyBuilderDiscoveryComparison.AtLeast, 0d, Fact: new("NetIncomeLoss", "USD; drop"))]
        }, Json);
        badUnit.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Screen_WhenOneIssuersResearchDatasetCannotBeRead_StillReturnsTheOtherRows_AndMarksThatRowUnreadable()
    {
        await WriteUniverseAsync();
        // BETA's retained research dataset is damaged on disk: reading it throws, as a torn or tampered file would.
        var betaDatasets = Directory.GetFiles(Path.Combine(_dataRoot, "reference-data", "edgar", "research", BetaCik), "*.json", SearchOption.AllDirectories);
        betaDatasets.Should().ContainSingle();
        await File.WriteAllTextAsync(betaDatasets[0], "{ not a research dataset");
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var result = await ScreenAsync(app.GetTestClient(), ProfitableScreen());

        result.Rows.Should().HaveCount(4);
        result.Shortlist.Should().Equal(_ids["ALFA"].ToString("N"));
        Row(result, "ALFA").Status.Should().Be(StrategyBuilderDiscoveryStatus.Qualifies);
        var beta = Row(result, "BETA");
        beta.Shortlisted.Should().BeFalse();
        beta.Status.Should().Be(StrategyBuilderDiscoveryStatus.Incomplete);
        beta.Metrics.Where(m => m.Metric == StrategyBuilderDiscoveryMetric.ReportedFact).Should().NotBeEmpty()
            .And.OnlyContain(m => m.Value == null
                && m.Unavailable!.StartsWith($"Could not read the reported facts retained for CIK {BetaCik}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Screen_WhenCancelled_ReturnsNoPartialResult()
    {
        await WriteUniverseAsync();
        var service = new StrategyBuilderDiscoveryService(_dataRoot, new StrategyBuilderReferenceService(_master), null,
            new StrategyBuilderReportedFactSource(_entities, _edgar));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => service.ScreenAsync(ProfitableScreen(), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ------------------------------------------------------------------ //
    //  Fixtures                                                            //
    // ------------------------------------------------------------------ //

    private sealed record FactSpec(EdgarXbrlFact Fact, EdgarFilingSummary Filing);

    private static FactSpec Annual(string cik, string concept, decimal value, DateOnly start, DateOnly end, string form, string accession, DateOnly filed, string unit = "USD") =>
        Fact(cik, concept, value, start, end, form, accession, filed, unit);

    private static FactSpec Fact(string cik, string concept, decimal value, DateOnly? start, DateOnly end, string form, string accession, DateOnly filed, string unit)
    {
        var location = $"https://data.sec.gov/api/xbrl/companyfacts/CIK{cik}.json";
        var fact = new EdgarXbrlFact(cik, "us-gaap", concept, unit, value, null, start, end, end.Year,
            start is null || end.DayNumber - start.Value.DayNumber > 120 ? "FY" : "Q4", form, accession, filed, null)
        {
            SourceSha256 = Digest,
            SourceLocation = location
        };
        var filing = new EdgarFilingSummary(cik, accession, form, filed, end, "doc.htm", null, null, null, null, null, true, true, [])
        {
            SourceSha256 = Digest,
            SourceLocation = $"https://www.sec.gov/Archives/edgar/data/{cik}/{accession}.txt"
        };
        return new FactSpec(fact, filing);
    }

    private Task RetainAsync(string cik, params FactSpec[] specs) => RetainFilerAsync(cik, [], specs);

    private async Task RetainFilerAsync(string cik, IReadOnlyList<string> tickers, params FactSpec[] specs)
    {
        var filer = new EdgarFilerRecord(cik, $"Filer {cik}", "operating", null, null, null, null, null, "1231", null, null, null, null, null,
            null, null, null, null, [], tickers, [], [],
            [.. specs.Select(s => s.Filing).DistinctBy(f => f.AccessionNumber)], DateTimeOffset.UtcNow)
        {
            HistoricalFilesComplete = true,
            SourceSha256 = Digest
        };
        var facts = new EdgarFactsRecord(cik, [.. specs.Select(s => s.Fact)], null, DateTimeOffset.UtcNow);
        var datasetId = await _edgar.SaveResearchDatasetAsync(filer, facts);
        await _edgar.SaveFactsAsync(facts with { ResearchDatasetId = datasetId });
    }

    private async Task LinkAsync(Guid securityId, string name, string cik)
    {
        var entity = await _entities.FindByCikAsync(cik)
            ?? await _entities.CreateEntityAsync(new CreateLegalEntityRequest(name, null, cik, "US"), "test");
        await _entities.LinkIssuerAsync(securityId, entity.EntityId, new DateOnly(2000, 1, 1), "test");
    }

    private async Task WriteBarsAsync(string symbol, int? sessions = null)
    {
        var lines = new List<string>();
        for (var i = 0; i < (sessions ?? _sessions.Count); i++)
        {
            var price = 20m + 0.1m * i;
            var bar = new HistoricalBar(symbol, _sessions[i], price, price, price, price, 5_000, Source, i + 1, PriceBasis: HistoricalPriceBasis.Raw);
            lines.Add(JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, Source, bar.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions));
        }

        var directory = Path.Combine(_dataRoot, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.AppendAllLinesAsync(Path.Combine(directory, $"bars_{Source}.jsonl"), lines);
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var references = new StrategyBuilderReferenceService(_master);
        var backtests = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(
                NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(_dataRoot, new StorageOptions()),
                (ISecurityTradingParametersQueryService)_master,
                securityIdentityQueryService: _master,
                assetEventSource: new SecurityMasterBacktestAssetEventSource(_master, _master, _master)),
            _dataRoot, references, new StrategyBuilderDividendStore(_dataRoot),
            new FileFredEconomicDatasetStore(_dataRoot), () => ("facts-test-tenant", "facts-test-company"));
        builder.Services.AddSingleton(backtests);
        builder.Services.AddSingleton(new StrategyBuilderScanService(backtests, _dataRoot));
        // A fresh EDGAR store over the same root: what a restarted host reads back from disk.
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryService(_dataRoot, references, null,
            new StrategyBuilderReportedFactSource(_entities, new FileEdgarReferenceDataStore(new StorageOptions { RootPath = _dataRoot }))));
        builder.Services.AddSingleton(new StrategyBuilderDiscoveryStore(_dataRoot));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "research-analyst";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "facts-test-company";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "facts-test-tenant";
            await next();
        });
        app.MapWorkstationEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private static StrategyBuilderDiscoveryRow Row(StrategyBuilderDiscoveryResponse result, string symbol) =>
        result.Rows!.Single(row => row.Symbol == symbol);

    private static async Task<StrategyBuilderDiscoveryResponse> ScreenAsync(HttpClient client, StrategyBuilderDiscoveryRequest request)
    {
        var response = await client.PostAsJsonAsync($"{Base}/discovery/screen", request, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoveryResponse>(Json))!;
    }

    private static async Task<StrategyBuilderDiscoverySavedRun> RunSavedAsync(HttpClient client, string screenId, DateOnly asOf)
    {
        var response = await client.PostAsync($"{Base}/discovery/saved-screens/{screenId}/run?asOf={asOf:yyyy-MM-dd}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderDiscoverySavedRun>(Json))!;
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
