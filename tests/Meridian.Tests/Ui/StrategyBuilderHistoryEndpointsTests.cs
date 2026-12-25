using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Operations;
using Meridian.Storage.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// A recorded Strategy Builder backtest can be added to strategy history so it is compared beside
/// other runs. The run must equal the record, exist once, name what the record lacks, survive a
/// restart of the durable store, and never be promotable.
/// </summary>
public sealed class StrategyBuilderHistoryEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder";
    private const string Tenant = "builder-test-tenant";
    private const string Company = "builder-test-company";
    private static readonly StrategyRunReadScope Scope = new(Tenant, Company);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"builder-history-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2016, 1, 4), 30);

    /// <summary>Called on the thread that starts each backtest.</summary>
    private Action<BacktestRequest>? _onBacktest;

    public StrategyBuilderHistoryEndpointsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Publish_AddsOneRunThatEqualsTheRecord_AndSaysWhatTheRecordLacks()
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var (saved, record) = await RecordAsync(client);
        var path = HistoryPath(saved, record);

        var before = await ReadAsync(await client.GetAsync(path));
        var first = await ReadAsync(await client.PostAsync(path, null));
        var second = await ReadAsync(await client.PostAsync(path, null));

        before.Status.Should().Be(StrategyBuilderPublicationStatus.Ready);
        before.Facts!.Symbols.Should().Equal("DIP");
        before.Facts.From.Should().Be(_sessions[0]);
        before.Facts.TrialCount.Should().Be(1, "the recorded backtest was counted");
        before.Facts.Reproduction.Should().Be(StrategyBuilderReproductionState.NotRunAgain);
        before.Facts.ProviderAgreement.Should().StartWith("Not established");
        before.Facts.PromotionNote.Should().Be(StrategyRunEntry.ResearchOnlyReason);
        first.Status.Should().Be(StrategyBuilderPublicationStatus.Published);
        first.AlreadyPublished.Should().BeFalse();
        first.Facts!.Reproduction.Should().Be(StrategyBuilderReproductionState.Reproduced, "it is run again before it is added");
        second.AlreadyPublished.Should().BeTrue();
        second.RunId.Should().Be(first.RunId);

        // A new store over the same journal recomputes the input hash from what was retained.
        var reopened = new StrategyRunStore(new FileOperationalCaseHistoryStore(_root));
        var runs = new List<StrategyRunEntry>();
        await foreach (var retained in reopened.GetAllRunsAsync())
            runs.Add(retained);
        var run = runs.Should().ContainSingle().Which;
        run.InputHashSha256.Should().Be(StrategyRunEntry.ComputeBoundInputHash(run));
        run.ActorId.Should().Be("strategy-operator");
        var summary = record.Backtest!.Summary;
        run.Metrics!.Metrics.NetPnl.Should().Be(summary.NetPnl).And.NotBe(0m);
        run.Metrics.Metrics.TotalReturn.Should().Be(summary.TotalReturn);
        run.Metrics.Metrics.FinalEquity.Should().Be(summary.FinalEquity);
        run.Metrics.Metrics.TotalCommissions.Should().Be(summary.TotalCommissions);
        run.ObservedFillCount.Should().Be(summary.FillCount);
        run.Metrics.Fills.Should().BeEmpty();
        run.ParameterSet![StrategyBuilderRunParameters.EvidenceId].Should().Be(record.EvidenceId);
        run.ParameterSet[StrategyBuilderRunParameters.OutcomeFingerprint].Should().Be(record.Backtest.OutcomeFingerprint);

        var reads = app.Services.GetRequiredService<StrategyRunReadService>();
        var detail = (await reads.GetRunDetailAsync(run.RunId, Scope))!;
        detail.Summary.NetPnl.Should().Be(summary.NetPnl);
        detail.Portfolio.Should().BeNull();
        detail.Ledger.Should().BeNull("an absent ledger is not an empty one");
        detail.Promotion!.State.Should().Be(StrategyRunPromotionState.None);
        detail.Promotion.Reason.Should().Be(StrategyRunEntry.ResearchOnlyReason);
        (await reads.GetEquityCurveAsync(run.RunId, Scope)).Should().BeNull();
        var fills = (await reads.GetFillsAsync(run.RunId, Scope))!;
        fills.FillRowsRetained.Should().BeFalse();
        fills.RetainedFillCount.Should().Be(summary.FillCount);
        var compared = (await reads.GetRunComparisonDtosAsync([run.RunId], Scope)).Single();
        compared.MaxDrawdown.Should().BeNull("only the percentage was kept");
        compared.MaxDrawdownPercent.Should().Be(summary.MaxDrawdownPercent);
        compared.SortinoRatio.Should().BeNull();
        compared.CalmarRatio.Should().BeNull();
        compared.TotalMarginInterest.Should().BeNull();
        compared.LosingTrades.Should().BeNull("breakeven trades make losses unknowable from the win rate");
        compared.MaxDrawdownRecoveryDays.Should().BeNull("a zero would read as an immediate recovery");
        compared.TotalShortRebates.Should().BeNull();
        detail.Execution!.LosingTrades.Should().BeNull();
        detail.Execution.TotalShortRebates.Should().BeNull();
        compared.CompatibilityWarnings.Should().Contain(warning => warning.Contains("no daily equity curve"));
        (await reads.GetRunDetailAsync(run.RunId, new StrategyRunReadScope("another-tenant", Company))).Should().BeNull();
    }

    [Fact]
    public async Task PublishedRun_OpensInComparison_AndNoPromotionPathAcceptsIt()
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var (saved, first) = await RecordAsync(client);
        var (_, second) = await RecordAsync(client, saved, costs: 25m);
        var left = (await ReadAsync(await client.PostAsync(HistoryPath(saved, first), null))).RunId!;
        var right = (await ReadAsync(await client.PostAsync(HistoryPath(saved, second), null))).RunId!;
        right.Should().NotBe(left);

        var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new { baseRunId = left, targetRunId = right });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var diff = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        diff.RootElement.GetProperty("compatibilityLevel").GetString().Should().Be(StrategyRunCompatibilityLevels.DifferentBasis, "the costs differ");
        diff.RootElement.GetProperty("assumptionChanges").EnumerateArray().Select(change => change.GetProperty("key").GetString())
            .Should().Contain("slippageBasisPoints");

        var promotion = app.Services.GetRequiredService<PromotionService>();
        var evaluation = await promotion.EvaluateAsync(left, Scope);
        evaluation.IsEligible.Should().BeFalse();
        evaluation.Reason.Should().Be(StrategyRunEntry.ResearchOnlyReason);
        evaluation.Disclosures.Should().ContainSingle().Which.Detail.Should().Contain("counted 2 distinct variants");
        var decision = await promotion.ApproveAsync(
            new PromotionApprovalRequest(left, ApprovedBy: "strategy-operator", ApprovalReason: "try"), Scope);
        decision.Success.Should().BeFalse();
        decision.NewRunId.Should().BeNull();

        var dependency = RetainedBacktestMarketDataDependencySource.ToDependency(
            (await app.Services.GetRequiredService<IStrategyRepository>().GetRunByIdAsync(left))!)!;
        dependency.Symbols.Should().Equal("DIP");
        dependency.From.Should().Be(_sessions[0]);
        dependency.To.Should().Be(_sessions[^1]);
    }

    [Fact]
    public async Task PublishedRun_CanBeReadById_AfterNewerRunsPushItOutOfTheLibrary()
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        await using var stranger = await CreateAppAsync(tenant: "another-tenant");
        using var client = app.GetTestClient();
        var (saved, record) = await RecordAsync(client);
        var published = (await ReadAsync(await client.PostAsync(HistoryPath(saved, record), null))).RunId!;
        var runs = app.Services.GetRequiredService<IStrategyRepository>();
        for (var i = 0; i < 6; i++)
        {
            var newer = StrategyRunEntry.Start("other", "Other", RunType.Backtest, $"newer-{i}", engine: "MeridianNative");
            newer = newer with
            {
                ParameterSet = new Dictionary<string, string>
                {
                    [DesignerStrategyVersion.TenantKey] = Tenant,
                    [DesignerStrategyVersion.CompanyKey] = Company
                }
            };
            await runs.RecordRunAsync(newer with { InputHashSha256 = StrategyRunEntry.ComputeBoundInputHash(newer) });
        }

        using var library = JsonDocument.Parse(await client.GetStringAsync("/api/workstation/strategy"));
        var listed = library.RootElement.GetProperty("runs").EnumerateArray().Select(run => run.GetProperty("id").GetString()).ToArray();
        listed.Should().HaveCount(6).And.NotContain(published);
        using var single = JsonDocument.Parse(await client.GetStringAsync($"/api/workstation/strategy/runs/{published}"));
        single.RootElement.GetProperty("id").GetString().Should().Be(published);
        single.RootElement.GetProperty("netPnl").GetDecimal().Should().Be(record.Backtest!.Summary.NetPnl);

        (await client.GetAsync("/api/workstation/strategy/runs/absent")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await stranger.GetTestClient().GetAsync($"/api/workstation/strategy/runs/{published}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Publish_AfterTheDefinitionOrTheDataChanged_IsRefusedAndWritesNoRun()
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var (saved, record) = await RecordAsync(client);
        var runs = app.Services.GetRequiredService<IStrategyRepository>();

        // The same definition over changed prices.
        await StoreBarsAsync(shift: 3m);
        var changedData = await client.PostAsync(HistoryPath(saved, record), null);
        changedData.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadAsync(changedData)).Error.Should().Contain("different result");
        (await ReadAsync(await client.GetAsync(HistoryPath(saved, record)))).Status.Should().Be(StrategyBuilderPublicationStatus.Blocked);

        // Restored prices clear the difference; an edited rule does not.
        await StoreBarsAsync();
        var edited = await SaveAsync(client, saved.Definition with { Parameters = new Dictionary<string, double> { ["dip_below"] = 90d } }, saved);
        edited.Revision.Should().NotBe(saved.Revision);
        var changedRules = await client.PostAsync(HistoryPath(saved, record), null);
        changedRules.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadAsync(changedRules)).Error.Should().Contain("definition has changed");
        (await runs.QueryRunsAsync(new StrategyRunRepositoryQuery())).Should().BeEmpty();

        await SaveAsync(client, saved.Definition, edited);
        (await ReadAsync(await client.PostAsync(HistoryPath(saved, record), null))).Status.Should().Be(StrategyBuilderPublicationStatus.Published);
    }

    [Theory]
    [InlineData("netPnl", "net pnl 987654.25 recorded")]
    [InlineData("sharpeRatio", "sharpe ratio 987654.25 recorded")]
    [InlineData("totalReturn", "total return 987654.25 recorded")]
    [InlineData("maxDrawdownPercent", "max drawdown percent 987654.25 recorded")]
    [InlineData("winRate", "win rate 987654.25 recorded")]
    [InlineData("datasetIdentity", "dataset identity 987654.25 recorded")]
    public async Task Publish_AfterARetainedFigureWasEdited_IsRefusedAndNamesIt(string field, string named)
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var (saved, record) = await RecordAsync(client);
        // A host upgraded from before the membership index has only the figures to go by.
        RemoveMembershipIndex();
        var original = await EditAsync(record, field);

        var refused = await client.PostAsync(HistoryPath(saved, record), null);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadAsync(refused)).Error.Should().Contain(named).And.NotContain("stored bars");
        var after = await ReadAsync(await client.GetAsync(HistoryPath(saved, record)));
        after.Status.Should().Be(StrategyBuilderPublicationStatus.Blocked);
        after.Facts!.Reproduction.Should().Be(StrategyBuilderReproductionState.Diverged);
        var runs = app.Services.GetRequiredService<IStrategyRepository>();
        (await runs.QueryRunsAsync(new StrategyRunRepositoryQuery())).Should().BeEmpty();

        await File.WriteAllTextAsync(EvidenceFile(record), original);
        var added = await ReadAsync(await client.PostAsync(HistoryPath(saved, record), null));
        added.Status.Should().Be(StrategyBuilderPublicationStatus.Published, added.Error);
        (await runs.GetRunByIdAsync(added.RunId!))!.Metrics!.Metrics.NetPnl.Should().Be(record.Backtest!.Summary.NetPnl);
    }

    [Fact]
    public async Task EditedRecord_FailsItsDigest_BeforeAndAfterItIsAdded()
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var (saved, record) = await RecordAsync(client);
        var path = HistoryPath(saved, record);

        var original = await EditAsync(record, "tradingDays");
        var blocked = await ReadAsync(await client.GetAsync(path));
        blocked.Status.Should().Be(StrategyBuilderPublicationStatus.Blocked);
        blocked.Error.Should().Contain("no longer matches the fingerprint");
        (await client.PostAsync(path, null)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        await File.WriteAllTextAsync(EvidenceFile(record), original);
        var added = await ReadAsync(await client.PostAsync(path, null));
        added.Status.Should().Be(StrategyBuilderPublicationStatus.Published, added.Error);

        await EditAsync(record, "fillCount");
        var changed = await ReadAsync(await client.GetAsync(path));
        changed.Status.Should().Be(StrategyBuilderPublicationStatus.Published);
        changed.RunId.Should().Be(added.RunId);
        changed.Facts.Should().BeNull("an edited record does not state the run's facts");
        changed.Error.Should().Contain("changed since");
    }

    [Fact]
    public async Task Publish_WhileAnotherBacktestIsStillRunning_DoesNotWaitForIt()
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var (saved, slow) = await RecordAsync(client, costs: 25m);
        var (_, quick) = await RecordAsync(client, saved);
        using var started = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        _onBacktest = request =>
        {
            if (request.SlippageBasisPoints == 25m)
            {
                started.Set();
                finish.Wait(TimeSpan.FromSeconds(60));
            }
        };

        var waiting = Task.Run(() => client.PostAsync(HistoryPath(saved, slow), null));
        try
        {
            started.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            var added = await ReadAsync(await client.PostAsync(HistoryPath(saved, quick), null).WaitAsync(TimeSpan.FromSeconds(30)));
            added.Status.Should().Be(StrategyBuilderPublicationStatus.Published, added.Error);
            waiting.IsCompleted.Should().BeFalse();
        }
        finally
        {
            finish.Set();
        }

        (await ReadAsync(await waiting)).Status.Should().Be(StrategyBuilderPublicationStatus.Published);
    }

    [Fact]
    public async Task Publish_TheSameRecordTwiceAtOnce_GivesOneRun()
    {
        await StoreBarsAsync();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var (saved, record) = await RecordAsync(client);
        using var both = new CountdownEvent(2);
        var overlapped = true;
        _onBacktest = _ =>
        {
            // The second engine of each run (rules off) arrives after both have met.
            if (!both.IsSet)
                both.Signal();
            if (!both.Wait(TimeSpan.FromSeconds(30)))
                overlapped = false;
        };

        var answers = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => Task.Run(async () => await ReadAsync(await client.PostAsync(HistoryPath(saved, record), null)))));

        overlapped.Should().BeTrue("both requests ran their backtest before either wrote a run");
        answers.Should().OnlyContain(answer => answer.Status == StrategyBuilderPublicationStatus.Published);
        answers.Select(answer => answer.RunId).Distinct().Should().ContainSingle();
        answers.Count(answer => answer.AlreadyPublished).Should().Be(1);
        (await app.Services.GetRequiredService<IStrategyRepository>().QueryRunsAsync(new StrategyRunRepositoryQuery())).Should().ContainSingle();
    }

    [Fact]
    public async Task ViewerReadsButCannotAdd_AndAnotherTenantFindsNothing()
    {
        await StoreBarsAsync();
        await using var owner = await CreateAppAsync();
        await using var viewer = await CreateAppAsync(UserPermission.ViewStrategies);
        await using var stranger = await CreateAppAsync(tenant: "another-tenant");
        var (saved, record) = await RecordAsync(owner.GetTestClient());
        var path = HistoryPath(saved, record);

        (await viewer.GetTestClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.GetTestClient().PostAsync(path, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await stranger.GetTestClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await stranger.GetTestClient().PostAsync(path, null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private string EvidenceFile(StrategyBuilderEvidenceRecord record) =>
        Directory.GetFiles(_root, $"evidence-{record.EvidenceId}.json", SearchOption.AllDirectories).Single();

    private void RemoveMembershipIndex()
    {
        foreach (var name in new[] { "membership", ".membership-required" })
            File.Delete(Directory.GetFiles(_root, name, SearchOption.AllDirectories).Single());
    }

    /// <summary>Writes a false value into the record's file and returns what the file held.</summary>
    private async Task<string> EditAsync(StrategyBuilderEvidenceRecord record, string field)
    {
        var original = await File.ReadAllTextAsync(EvidenceFile(record));
        var json = JsonNode.Parse(original)!;
        var backtest = json["backtest"]!.AsObject();
        if (field == "datasetIdentity")
            backtest[field] = "987654.25";
        else if (field is "fillCount" or "tradingDays")
            backtest["summary"]![field] = 987654;
        else
            backtest["summary"]![field] = 987654.25m;
        await File.WriteAllTextAsync(EvidenceFile(record), json.ToJsonString());
        return original;
    }

    private static string HistoryPath(StrategyBuilderSavedDefinition saved, StrategyBuilderEvidenceRecord record) =>
        $"{Base}/definitions/{saved.DefinitionId}/research/evidence/{record.EvidenceId}/strategy-run";

    private static async Task<StrategyBuilderPublication> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<StrategyBuilderPublication>(Json))!;

    private async Task<(StrategyBuilderSavedDefinition Saved, StrategyBuilderEvidenceRecord Record)> RecordAsync(
        HttpClient client, StrategyBuilderSavedDefinition? existing = null, decimal costs = 0m)
    {
        var saved = existing ?? await SaveAsync(client, BuyTheDip());
        var window = new StrategyBuilderBacktestRequest(null, _sessions[0], _sessions[^1], InitialCash: 100_000m, MaxParticipationRate: 0m,
            SlippageBasisPoints: costs, CommissionPerShare: 0m, CommissionMinimum: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);
        var response = await client.PostAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/evidence",
            new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, window), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderEvidenceResult>(Json))!;
        response.StatusCode.Should().Be(HttpStatusCode.OK, result.Error);
        return (saved, result.Evidence!);
    }

    private static async Task<StrategyBuilderSavedDefinition> SaveAsync(
        HttpClient client, StrategyDefinition definition, StrategyBuilderSavedDefinition? previous = null)
    {
        var response = await client.PostAsJsonAsync($"{Base}/definitions",
            new StrategyBuilderSaveRequest(definition, previous?.DefinitionId, previous?.Revision), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!.Saved;
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions = UserPermission.ManageStrategies, string tenant = Tenant)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var services = builder.Services;
        services.AddSingleton<Func<BacktestRequest, BacktestEngine>>(_ => request =>
        {
            _onBacktest?.Invoke(request);
            return new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions()));
        });
        services.AddMeridianStrategyBuilder(_ => _root);
        services.AddSingleton<IStrategyRepository>(new StrategyRunStore(new FileOperationalCaseHistoryStore(_root)));
        services.AddSingleton<PortfolioReadService>();
        services.AddSingleton<LedgerReadService>();
        services.AddSingleton<StrategyRunReadService>();
        services.AddSingleton<StrategyRunComparisonService>();
        services.AddSingleton<BacktestToLivePromoter>();
        services.AddSingleton<IPromotionRecordStore>(new JsonlPromotionRecordStore(
            Path.Combine(_root, "promotions"), NullLogger<JsonlPromotionRecordStore>.Instance));
        services.AddSingleton<PromotionService>();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "strategy-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            await next();
        });
        app.MapWorkstationEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    /// <summary>100 throughout, except a dip to 80 on session 10 that recovers to 99 plus <paramref name="shift"/>.</summary>
    private async Task StoreBarsAsync(decimal shift = 0m)
    {
        var folder = Path.Combine(_root, "DIP");
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = i switch { 10 => 80m, >= 12 and <= 16 => 99m + shift, _ => 100m };
            csv.Append(CultureInfo.InvariantCulture, $"{_sessions[i]:yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
        }

        var path = Path.Combine(_root, "DIP.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _root, "DIP", priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
    }

    private static StrategyDefinition BuyTheDip() => new()
    {
        Name = "Buy the dip",
        Instruments = [new() { Alias = "X", Symbol = "DIP" }],
        Parameters = new Dictionary<string, double> { ["dip_below"] = 95d },
        Rules =
        [
            new()
            {
                Name = "dip",
                Entry = "X.close < dip_below",
                Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 3" }]
            }
        ]
    };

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
