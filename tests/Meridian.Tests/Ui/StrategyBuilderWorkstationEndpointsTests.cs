using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.Tests;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Backtesting.StrategyBuilder;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// Guards the strategy builder API: an operator reads the vocabulary, validates a definition,
/// saves and reopens it within their own tenant, and backtests it over stored daily bars.
/// </summary>
public sealed class StrategyBuilderWorkstationEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"strategy-builder-{Guid.NewGuid():N}");

    public StrategyBuilderWorkstationEndpointsTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task BacktestSupport_AnswersPerSymbol_AndBoundsTheRequest()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAPL");
        master.Add("ESZ6", assetClass: "Future");
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, securityMaster: master);
        var client = app.GetTestClient();
        const string route = "/api/workstation/strategy/backtest-support";

        var report = await client.GetFromJsonAsync<BacktestInstrumentSupportReportDto>($"{route}?symbols=aapl,ESZ6", Json);
        var classesOnly = await client.GetFromJsonAsync<BacktestInstrumentSupportReportDto>(route, Json);
        var tooMany = await client.GetAsync($"{route}?symbols={string.Join(',', Enumerable.Range(0, 51).Select(i => $"S{i}"))}");

        report!.Symbols.Select(row => (row.Symbol, row.Paths.For(BacktestPaths.NativeReplay).State)).Should().Equal(
            ("AAPL", BacktestSupportState.Supported), ("ESZ6", BacktestSupportState.Unsupported));
        classesOnly!.Symbols.Should().BeEmpty();
        classesOnly.AssetClasses.Should().NotBeEmpty();
        tooMany.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await using var restricted = await CreateAppAsync(UserPermission.ViewTrades, securityMaster: master);
        (await restricted.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Catalog_ListsTheVocabulary_AndEveryExampleIsRunnable()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();

        var catalog = await client.GetFromJsonAsync<StrategyBuilderCatalog>($"{Base}/catalog", Json);
        var examples = await client.GetFromJsonAsync<StrategyBuilderExample[]>($"{Base}/examples", Json);

        catalog!.Functions.Select(function => function.Name).Should().Contain(["zscore", "ema", "half_life", "if"]);
        catalog.Fields.Should().Contain(field => field.Name == "dollar_volume");
        examples!.Select(example => example.ExampleId).Should().Equal(
            "preferred-pair-rotation", "preferred-pair-rotation-recorded-dividends", "mean-reversion-dip", "trend-allocation", "sector-momentum-rotation", "staged-breakout", "financed-income-selection");
        catalog.ReferenceFields.Should().Contain(field => field.Name == "days_to_call");
        examples.Should().OnlyContain(example => StrategyBuilderValidation.Of(example.Definition).IsRunnable);
    }

    [Fact]
    public async Task Validate_ReturnsEveryFindingWithItsPath()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.MeanReversionDip() with
        {
            Series = [new() { Name = "z", Expression = "zscore(X.close, lookback" }]
        };

        var response = await client.PostAsJsonAsync($"{Base}/validate", definition, Json);
        var validation = await response.Content.ReadFromJsonAsync<StrategyBuilderValidation>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK, "findings are a result, not a failed request");
        validation!.IsRunnable.Should().BeFalse();
        validation.Diagnostics.Should().ContainSingle(d => d.Severity == StrategyDiagnosticSeverity.Error)
            .Which.Path.Should().Be("series[0].expression");
    }

    [Theory]
    [InlineData("""{ "name": "x", "instrumnets": [] }""", "instrumnets")]
    [InlineData("""{ "name": "x", "rules": [ { "legs": [ { "side": "Sideways" } ] } ] }""", "side")]
    [InlineData("not json", "not valid")]
    [InlineData("", "not valid")]
    public async Task Validate_RefusesABodyOutsideTheContract(string body, string expectedInError)
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var response = await app.GetTestClient().PostAsync(
            $"{Base}/validate", new StringContent(body, Encoding.UTF8, "application/json"));
        var error = await response.Content.ReadFromJsonAsync<StrategyBuilderError>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error!.Error.Should().Contain(expectedInError, "a misspelt property or value must not silently fall back to a default");
    }

    [Fact]
    public async Task Responses_WriteEnumsAsNames_WhateverTheHostSerializerDoes()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var response = await app.GetTestClient().PostAsync(
            $"{Base}/validate",
            new StringContent("""{ "name": "", "instruments": [ { "alias": "X", "symbol": "XYZ" } ] }""", Encoding.UTF8, "application/json"));

        (await response.Content.ReadAsStringAsync()).Should().Contain("\"severity\":\"Error\"").And.Contain("\"path\":\"name\"");
    }

    [Fact]
    public async Task Definitions_SaveReopenUpdateAndDelete_WithRevisionChecks()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.MeanReversionDip("XYZ");

        var created = await SaveAsync(client, new StrategyBuilderSaveRequest(definition));
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = (await created.Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!.Saved;
        saved.DefinitionId.Should().Be("mean-reversion-xyz", "the identifier is derived from the name");
        saved.UpdatedBy.Should().Be("strategy-operator");

        var list = await client.GetFromJsonAsync<StrategyBuilderDefinitionSummary[]>($"{Base}/definitions", Json);
        list.Should().ContainSingle().Which.Should().BeEquivalentTo(new { saved.DefinitionId, saved.Revision, RuleCount = 1 });

        var reopened = await client.GetFromJsonAsync<StrategyBuilderSavedDefinition>($"{Base}/definitions/{saved.DefinitionId}", Json);
        reopened!.Definition.Rules[0].Exits.Select(exit => exit.Reason).Should().Equal("reverted", "time", "stop");

        var edited = definition with { Description = "edited" };
        (await SaveAsync(client, new StrategyBuilderSaveRequest(edited, saved.DefinitionId))).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "overwriting needs the revision the edit started from");
        (await SaveAsync(client, new StrategyBuilderSaveRequest(edited, saved.DefinitionId, "stale"))).StatusCode
            .Should().Be(HttpStatusCode.Conflict);
        var updated = await SaveAsync(client, new StrategyBuilderSaveRequest(edited, saved.DefinitionId, saved.Revision));
        var updatedSaved = (await updated.Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!.Saved;
        updatedSaved.Revision.Should().NotBe(saved.Revision);

        (await client.DeleteAsync($"{Base}/definitions/{saved.DefinitionId}?revision={saved.Revision}")).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "the stored revision has moved on");
        (await client.DeleteAsync($"{Base}/definitions/{saved.DefinitionId}?revision={updatedSaved.Revision}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync($"{Base}/definitions/{saved.DefinitionId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Definitions_UpgradingToAlignedV2_SavesANewRevisionThatKeepsTheVersion()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var legacy = StrategyDefinitionExamples.MeanReversionDip("XYZ");
        var saved = (await (await SaveAsync(client, new StrategyBuilderSaveRequest(legacy)))
            .Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!.Saved;

        var upgraded = legacy with { ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2 };
        var response = await SaveAsync(client, new StrategyBuilderSaveRequest(upgraded, saved.DefinitionId, saved.Revision));
        var body = (await response.Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Saved.Revision.Should().NotBe(saved.Revision, "the semantics version is part of the definition's content");
        body.Validation.IsRunnable.Should().BeFalse("the dip buyer's numeric gate must become a comparison under aligned-v2");
        body.Validation.Diagnostics.Should().Contain(item => item.Path == "rules[0].filters[0].require");
        var reopened = await client.GetFromJsonAsync<StrategyBuilderSavedDefinition>($"{Base}/definitions/{saved.DefinitionId}", Json);
        reopened!.Definition.ExpressionSemantics.Should().Be("aligned-v2");
        reopened.Revision.Should().Be(body.Saved.Revision);
    }

    [Fact]
    public async Task Definitions_ADraftWithErrorsCanBeSaved_AndAnUnusableIdIsRefused()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var draft = StrategyDefinitionExamples.MeanReversionDip() with { Rules = [], Series = [new() { Name = "z", Expression = "oops(" }] };

        var saved = await SaveAsync(client, new StrategyBuilderSaveRequest(draft, "work-in-progress"));
        var body = await saved.Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json);

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        body!.Validation.IsRunnable.Should().BeFalse();
        (await SaveAsync(client, new StrategyBuilderSaveRequest(draft, "../escape"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SaveAsync(client, new StrategyBuilderSaveRequest(draft with { Name = "!!!" }))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync($"{Base}/definitions/..%2Fescape")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Definitions_AreInvisibleToAnotherTenant()
    {
        await using var owner = await CreateAppAsync(UserPermission.ManageStrategies, tenant: "tenant-a");
        await using var other = await CreateAppAsync(UserPermission.ManageStrategies, tenant: "tenant-b");
        var saved = (await (await SaveAsync(owner.GetTestClient(), new StrategyBuilderSaveRequest(StrategyDefinitionExamples.MeanReversionDip())))
            .Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!.Saved;

        var otherClient = other.GetTestClient();
        (await otherClient.GetFromJsonAsync<StrategyBuilderDefinitionSummary[]>($"{Base}/definitions", Json)).Should().BeEmpty();
        (await otherClient.GetAsync($"{Base}/definitions/{saved.DefinitionId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await otherClient.DeleteAsync($"{Base}/definitions/{saved.DefinitionId}?revision={saved.Revision}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ViewOnlyOperator_CanReadButNotSaveDeleteOrRun()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.MeanReversionDip();

        (await client.GetAsync($"{Base}/definitions")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SaveAsync(client, new StrategyBuilderSaveRequest(definition))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"{Base}/definitions/x?revision=y")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"{Base}/run-backtest",
            new StrategyBuilderBacktestRequest(definition, new DateOnly(2016, 1, 4), new DateOnly(2016, 3, 1)), Json)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RunBacktest_OverImportedBars_ReturnsSummaryDecisionsFillsAndCoupons()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
        await ImportAsync("PCG-PA", sessions, i => i == 50 ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.PreferredPairRotation(),
            sessions[0],
            sessions[^1],
            InitialCash: 25_000m,
            CashEvents:
            [
                new("PCG-PA", new DateOnly(2016, 2, 15), 0.375m),
                new("PCG-PB", new DateOnly(2016, 2, 15), 0.34375m)
            ]);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/run-backtest", request, Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result!.Error.Should().BeNull();
        result.Summary!.TradingDays.Should().Be(70);
        result.Summary.FillCount.Should().Be(result.Fills!.Count).And.BeGreaterThan(0);
        result.Summary.CashEventIncome.Should().BeGreaterThan(0m, "both legs are held on the coupon date");
        result.Equity.Should().HaveCountGreaterThanOrEqualTo(70);
        result.SeriesNames.Should().StartWith(["spread", "z", "deviation"]);
        result.Journal!.SelectMany(row => row.Events).Select(e => e.Action).Should().ContainInOrder(
            ComposedStrategyAction.EstablishBase, ComposedStrategyAction.Enter, ComposedStrategyAction.Exit);
        result.Journal.Should().OnlyContain(row => row.Events.Count > 0, "quiet days are left out of the response");
        result.Journal.First(row => row.Events.Any(e => e.Action == ComposedStrategyAction.Enter)).Series["z"].Should().BeGreaterThan(2d);
    }

    [Fact]
    public async Task RunBacktest_ReportsTradesBaselineAttributionAndDataQuality()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
        await ImportAsync("PCG-PA", sessions, i => i == 50 ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.PreferredPairRotation(), sessions[0], sessions[^1], InitialCash: 25_000m);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/run-backtest", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var trade = result.Trades.Should().ContainSingle().Subject;
        trade.Rule.Should().Be("into_a");
        trade.Status.Should().Be(ComposedTradeStatus.Closed);
        trade.ExitReason.Should().Be("z_reverted");
        trade.Commissions.Should().BeGreaterThan(0m);
        trade.Legs.Select(leg => (leg.Instrument, leg.Side)).Should().Equal(("B", TradeLegSide.Sell), ("A", TradeLegSide.Buy));
        result.TradeStatistics!.ClosedTrades.Should().Be(1);
        result.TradeStatistics.TotalRelativePnl.Should().Be(trade.RelativePnl);

        result.Baseline.Should().NotBeNull("the definition has trade rules, so the rules-off run is reported beside it");
        result.Baseline!.FillCount.Should().BeLessThan(result.Summary!.FillCount);
        result.Attribution!.NetPnl.Should().Be(result.Summary.FinalEquity - 25_000m);
        result.Attribution.RuleContribution.Should().Be(result.Summary.NetPnl - result.Baseline.NetPnl);
        result.Attribution.ClosedTradePnl.Should().Be(trade.RelativePnl);
        result.Equity.Should().OnlyContain(point => point.BaselineEquity != null);

        result.DataQuality!.TradingDays.Should().Be(70);
        result.DataQuality.Instruments.Select(instrument => instrument.PrintedDays).Should().Equal(70, 70);
        result.DataQuality.Warnings.Should().BeEmpty("the test data is complete and priced in whole cents");
    }

    [Fact]
    public async Task Composition_IsSavedValidatedAndRunThroughTheApi()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 45);
        await ImportAsync("AAA", sessions, _ => 20m);
        await ImportAsync("BBB", sessions, _ => 25m);
        await ImportAsync("CCC", sessions, _ => 30m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.FinancedIncomeSelection(("AAA", 1.5), ("BBB", 1.5), ("CCC", 1.5));

        var saved = (await (await SaveAsync(client, new StrategyBuilderSaveRequest(definition))).Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!;
        var response = await client.PostAsJsonAsync(
            $"{Base}/run-backtest", new StrategyBuilderBacktestRequest(saved.Saved.Definition, sessions[0], sessions[^1]), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json))!;

        saved.Validation.IsRunnable.Should().BeTrue();
        saved.Validation.ExpandedSeries!.Select(series => series.Name).Should().Equal("P1__carry", "P2__carry", "P3__carry", "best_carry");
        response.StatusCode.Should().Be(HttpStatusCode.OK, result.Error);
        var decision = result.Journal!.SelectMany(day => day.Events).First(e => e.Action == ComposedStrategyAction.Select);
        decision.Members!.Select(member => (member.Instrument, member.Rank)).Should().Equal(("P1", 1), ("P2", 2));
        result.Fills!.Select(fill => fill.Symbol).Distinct().Should().BeEquivalentTo("AAA", "BBB");
    }

    [Fact]
    public async Task RunBacktest_WithoutTradeRules_HasNoBaselineToCompareAgainst()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 30);
        await ImportAsync("PCG-PA", sessions, i => 25m + i * 0.013m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var definition = new StrategyDefinition
        {
            Name = "Hold",
            Instruments = [new() { Alias = "A", Symbol = "PCG-PA" }],
            BaseAllocations = [new() { Instrument = "A", Weight = 0.9m }]
        };

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/run-backtest", new StrategyBuilderBacktestRequest(definition, sessions[0], sessions[^1]), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Baseline.Should().BeNull();
        result.Attribution.Should().BeNull();
        result.Trades.Should().BeEmpty();
        result.Equity.Should().OnlyContain(point => point.BaselineEquity == null);
    }

    [Fact]
    public async Task RunBacktest_WithoutStoredBars_ExplainsWhatIsMissing()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip("NODATA"), new DateOnly(2016, 1, 4), new DateOnly(2016, 3, 1));

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/run-backtest", request, Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result!.Summary.Should().BeNull();
        result.Error.Should().Contain("NODATA").And.Contain("--import-bars-csv");
    }

    [Theory]
    [InlineData("definition")]
    [InlineData("dates")]
    [InlineData("cash")]
    public async Task RunBacktest_RefusesAnInvalidRequestBeforeRunning(string fault)
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var good = StrategyDefinitionExamples.MeanReversionDip();
        var request = fault switch
        {
            "definition" => new StrategyBuilderBacktestRequest(good with { Rules = [good.Rules[0] with { Entry = "nope > 1" }] }, new(2016, 1, 4), new(2016, 3, 1)),
            "dates" => new StrategyBuilderBacktestRequest(good, new(2016, 3, 1), new(2016, 1, 4)),
            _ => new StrategyBuilderBacktestRequest(good, new(2016, 1, 4), new(2016, 3, 1), InitialCash: 0m)
        };

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/run-backtest", request, Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result!.Error.Should().NotBeNullOrWhiteSpace();
        result.Validation.IsRunnable.Should().Be(fault != "definition");
    }

    // ------------------------------------------------------------------ //
    //  Studies: sweep, walk-forward, cost sensitivity                      //
    // ------------------------------------------------------------------ //

    private async Task<StrategyBuilderBacktestRequest> PairRequestAsync(int days = 70, params int[] dislocations)
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), days);
        var gaps = dislocations.Length > 0 ? dislocations : [50];
        await ImportAsync("PCG-PA", sessions, i => gaps.Contains(i) ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);
        return new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.PreferredPairRotation(), sessions[0], sessions[^1], InitialCash: 25_000m);
    }

    [Fact]
    public async Task Sweep_RunsEveryCombinationAndRanksThem()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderSweepRequest(
            backtest,
            [new("entry_z", [2, 50]), new("max_hold_days", [5, 15])],
            StrategyBuilderObjective.ClosedTradePnl);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/sweep", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderSweepResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Runs!.Select(run => (run.Parameters["entry_z"], run.Parameters["max_hold_days"])).Should().Equal(
            (2d, 5d), (2d, 15d), (50d, 5d), (50d, 15d));
        result.Runs.Should().OnlyContain(run => run.Summary != null && run.Error == null && run.RuleContribution != null);
        result.Runs.Where(run => run.Parameters["entry_z"] == 50d).Should().OnlyContain(
            run => run.TradeStatistics!.ClosedTrades == 0 && run.Objective == 0d, "no z-score reaches 50, so those runs never trade");
        result.Runs.Where(run => run.Parameters["entry_z"] == 2d).Should().OnlyContain(run => run.TradeStatistics!.ClosedTrades == 1);
        result.BestRun.Should().Be(
            result.Runs.Select((run, index) => (run, index)).OrderByDescending(x => x.run.Objective).ThenBy(x => x.index).First().index);
        result.Warnings.Should().HaveCount(2);
        result.Warnings![0].Should().Contain("walk-forward");
        result.Warnings[1].Should().Contain("one half of the window");
        result.Selection!.Status.Should().Be(StrategyBuilderSelectionStatus.NotComputable,
            "the best run here is one whose rules never traded, so it added nothing over its baseline to assess");
        result.Selection.DeflatedSharpe.Should().BeNull();

        // 70 weekdays give 69 returns over the baseline: six blocks of 11, the earliest 3 left out,
        // and 20 ways to take three blocks. One closed trade cannot lead on both halves.
        result.Overfitting!.Status.Should().Be(StrategyBuilderSelectionStatus.Computed);
        result.Overfitting.Trials.Should().Be(4);
        result.Overfitting.Basis.Should().Be(StrategyBuilderReturnBasis.OverBaseline);
        result.Overfitting.Partitions.Should().Be(6);
        result.Overfitting.Splits.Should().Be(20);
        result.Overfitting.Observations.Should().Be(66);
        result.Overfitting.ObservationsLeftOut.Should().Be(3);
        result.Overfitting.ProbabilityOfOverfitting.Should().BeGreaterThanOrEqualTo(0.5);
    }

    [Fact]
    public async Task Sweep_ReportsHowFarTheSearchCouldExplainTheBestRunAndItsNeighbours()
    {
        var backtest = await PairRequestAsync(days: 200, 50, 95, 140, 185);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderSweepRequest(
            backtest,
            [new("entry_z", [1, 2, 3, 50]), new("max_hold_days", [2, 5, 15])],
            StrategyBuilderObjective.NetPnl,
            PriorTrials: 3);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/sweep", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderSweepResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var selection = result.Selection!;
        selection.Trials.Should().Be(12);
        selection.PriorTrials.Should().Be(3);
        selection.SelectedRun.Should().Be(result.BestRun);
        selection.Method.Should().NotBeEmpty();

        // Two hundred weekday sessions give 199 returns once the weekend snapshots are dropped.
        var best = result.Runs![result.BestRun!.Value];
        best.ReturnStatistics!.Observations.Should().Be(199);
        selection.Selected.Should().Be(best.ReturnStatistics);
        StatisticsBasis(best).Should().Be(StrategyBuilderReturnBasis.OverBaseline, "the definition has trade rules, so the rules-off run is taken away");
        selection.Status.Should().Be(StrategyBuilderSelectionStatus.Computed);

        // The published inputs reproduce the published probability through the textbook formula,
        // with the normal distribution integrated numerically here instead of by the service.
        var statistics = selection.Selected!;
        var z = (statistics.SharpePerPeriod - selection.ExpectedMaximumSharpe!.Value) * Math.Sqrt(statistics.Observations - 1) /
            Math.Sqrt(1 - statistics.Skewness * statistics.SharpePerPeriod + (statistics.Kurtosis - 1) / 4 * statistics.SharpePerPeriod * statistics.SharpePerPeriod);
        selection.DeflatedSharpe.Should().BeApproximately(IntegratedNormalCdf(z), 1e-6);
        selection.DeflatedSharpe.Should().BeLessThanOrEqualTo(statistics.ProbabilisticSharpe!.Value,
            "the level expected from fifteen runs is above zero, so the allowance can only lower the probability");
        selection.ExpectedMaximumSharpe.Should().BeGreaterThan(0d);

        // Taken alone the best run passes a 95% test; counted as the best of fifteen it does not,
        // and the sweep says so.
        statistics.ProbabilisticSharpe.Should().BeGreaterThan(0.95);
        selection.DeflatedSharpe.Should().BeLessThan(0.95);
        result.Warnings.Should().Contain(warning => warning.Contains("best of 15 runs") && warning.Contains("short of the customary 95%"));

        // The best run sits at the lowest value of each parameter, so it has one neighbour along each.
        var neighbours = result.Stability!.Neighbours;
        neighbours.Select(neighbour => neighbour.Parameter).Should().BeEquivalentTo(["entry_z", "max_hold_days"]);
        foreach (var neighbour in neighbours)
        {
            var other = neighbour.Parameter == "entry_z" ? "max_hold_days" : "entry_z";
            result.Runs[neighbour.Run].Parameters[other].Should().Be(best.Parameters[other]);
            result.Runs[neighbour.Run].Parameters[neighbour.Parameter].Should().Be(neighbour.Value).And.NotBe(best.Parameters[neighbour.Parameter]);
            neighbour.Objective.Should().Be(result.Runs[neighbour.Run].Objective);
        }

        result.Stability.WorstNeighbourObjective.Should().Be(neighbours.Min(neighbour => neighbour.Objective));
        result.Stability.WorstNeighbourObjective.Should().BeNegative("one step up in entry_z the same rules lose money");
        result.Warnings.Should().Contain(warning => warning.Contains("single step from the best"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1_000_001)]
    public async Task Sweep_RefusesAnImpossibleCountOfEarlierRuns(int priorTrials)
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/sweep", new StrategyBuilderSweepRequest(backtest, [new("entry_z", [2, 50])], PriorTrials: priorTrials), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderSweepResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Runs.Should().BeNull();
        result.Selection.Should().BeNull();
        result.Error.Should().Contain("Earlier runs");
    }

    private static StrategyBuilderReturnBasis StatisticsBasis(StrategyBuilderResearchRun run) => run.ReturnStatistics!.Basis;

    /// <summary>Standard normal distribution by Simpson's rule, independent of the service's own.</summary>
    private static double IntegratedNormalCdf(double x)
    {
        const int Steps = 20_000;
        var (from, to) = (Math.Min(0d, x), Math.Max(0d, x));
        var width = (to - from) / Steps;
        var sum = 0d;
        for (var i = 0; i <= Steps; i++)
        {
            var weight = i == 0 || i == Steps ? 1 : i % 2 == 1 ? 4 : 2;
            var at = from + i * width;
            sum += weight * Math.Exp(-at * at / 2) / Math.Sqrt(2 * Math.PI);
        }

        var area = sum * width / 3;
        return x >= 0 ? 0.5 + area : 0.5 - area;
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("empty")]
    [InlineData("too-many")]
    public async Task Sweep_RefusesRangesItCannotRun(string fault)
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        StrategyBuilderParameterRange[] ranges = fault switch
        {
            "unknown" => [new("no_such_parameter", [1])],
            "empty" => [new("entry_z", [])],
            _ => [new("entry_z", [.. Enumerable.Range(1, 20).Select(i => (double)i)]), new("window", [.. Enumerable.Range(20, 20).Select(i => (double)i)])]
        };

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/sweep", new StrategyBuilderSweepRequest(backtest, ranges), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderSweepResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Runs.Should().BeNull();
        result.Error.Should().Contain(fault switch { "unknown" => "entry_z", "empty" => "at least one value", _ => "200" });
    }

    [Fact]
    public async Task WalkForward_SelectsOnTrainingAndScoresOnTheNextPeriod()
    {
        var backtest = await PairRequestAsync(days: 200, 50, 95, 140, 185);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderWalkForwardRequest(
            backtest, [new("entry_z", [2, 50])], TrainingDays: 100, TestDays: 60, Objective: StrategyBuilderObjective.NetPnl);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/walk-forward", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderWalkForwardResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Windows!.Count.Should().BeGreaterThanOrEqualTo(2);
        result.Diagnostics!.Basis.Should().Be(StrategyBuilderObjective.RuleContribution,
            "the selection objective is net P&L but the strategy has trade rules");
        result.Diagnostics.PairedObjectives.Should().Be(result.Windows.Count);
        result.Diagnostics.Windows.Select(row => row.TestFrom).Should().Equal(result.Windows.Select(window => window.TestFrom));
        result.Diagnostics.Total.Should().Be(result.OutOfSampleRuleContribution);
        result.Windows.Should().OnlyContain(window =>
            window.TestFrom == window.TrainTo.AddDays(1) && window.SelectedParameters != null && window.Test!.Summary != null && window.Error == null);
        result.Windows.Zip(result.Windows.Skip(1)).Should().OnlyContain(pair => pair.Second.TestFrom == pair.First.TestTo.AddDays(1));
        result.Windows[^1].TestTo.Should().Be(backtest.To);
        result.Windows.Should().OnlyContain(window => window.Test!.Parameters["entry_z"] == window.SelectedParameters!["entry_z"]);
        result.OutOfSampleNetPnl.Should().Be(result.Windows.Sum(window => window.Test!.Summary!.NetPnl));
        result.OutOfSampleRuleContribution.Should().Be(result.Windows.Sum(window => window.Test!.RuleContribution!.Value));
        result.OutOfSampleClosedTrades.Should().Be(result.Windows.Sum(window => window.Test!.TradeStatistics!.ClosedTrades));
        result.MeanTestObjective.Should().BeApproximately(result.Windows.Average(window => window.Test!.Objective!.Value), 1e-9);
        // Each period warms up over the training length by default (backtesting-010).
        result.Warnings.Should().Contain(warning => warning.Contains("replays 100 calendar days of earlier history"));
    }

    [Theory]
    [InlineData(0, 30, 0, "at least one day")]
    [InlineData(40, 30, 10, "overlap")]
    [InlineData(400, 30, 0, "too short")]
    public async Task WalkForward_RefusesWindowsThatCannotBeWalked(int training, int test, int step, string expected)
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderWalkForwardRequest(backtest, [new("entry_z", [2])], training, test, step);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/walk-forward", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderWalkForwardResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Windows.Should().BeNull();
        result.Error.Should().Contain(expected);
    }

    [Fact]
    public async Task CostSensitivity_RerunsAtEachLevelAndLocatesTheBreakeven()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderCostSensitivityRequest(backtest with { CommissionPerShare = 0m, CommissionMinimum = 0m }, [200m, 0m, 20m]);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/cost-sensitivity", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderCostSensitivityResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Runs!.Select(run => run.SlippageBasisPoints).Should().Equal(0m, 20m, 200m);
        result.Runs.Should().OnlyContain(run => run.Run.Summary != null && run.Run.RuleContribution != null);
        result.Runs.Select(run => run.Run.Summary!.FinalEquity).Should().BeInDescendingOrder("every fill costs more at a higher level");
        var scores = result.Runs.Select(run => run.Run.Objective!.Value).ToArray();
        if (scores[0] > 0d && scores[^1] <= 0d)
            result.BreakevenSlippageBasisPoints.Should().BeInRange(0m, 200m);
        else
            result.BreakevenSlippageBasisPoints.Should().BeNull();
        result.Warnings.Should().Contain(warning => warning.Contains("half the quoted bid-ask spread"));
    }

    [Fact]
    public async Task CostSensitivity_RefusesLevelsOutsideTheSupportedRange()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/cost-sensitivity", new StrategyBuilderCostSensitivityRequest(backtest, [5m, 5_000m]), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<StrategyBuilderCostSensitivityResponse>(Json))!.Error.Should().Contain("1000");
    }

    [Fact]
    public async Task Periods_SplitsTheRunByMonthOverTheWire()
    {
        var backtest = await PairRequestAsync(days: 70, 30);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var run = await RunAsync(client, backtest);

        var response = await client.PostAsJsonAsync(
            $"{Base}/periods", new StrategyBuilderPeriodRequest(backtest, StrategyBuilderPeriodLength.Month), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderPeriodResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"period\":\"Month\"", "enums travel as names");
        // Seventy sessions from 4 January 2016 run into April.
        result.Periods!.Select(period => period.Label).Should().Equal("2016-01", "2016-02", "2016-03", "2016-04");
        result.Concentration!.Measure.Should().Be(StrategyBuilderPeriodMeasure.RuleContribution);
        result.Periods.Sum(period => period.RuleContribution!.Value).Should().Be(run.Attribution!.RuleContribution);
        result.Periods.Sum(period => period.NetPnl).Should().Be(run.Summary!.NetPnl);
        result.Periods.Sum(period => period.ClosedTrades).Should().Be(run.TradeStatistics!.ClosedTrades);
    }

    [Fact]
    public async Task Periods_RefusesAnUnknownPeriodLength()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/periods", new StrategyBuilderPeriodRequest(backtest, (StrategyBuilderPeriodLength)42), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Combination_AddsTheSleevesOverTheWire_AndNamesWhatTheyShare()
    {
        var pair = await PairRequestAsync(days: 70, 30);
        var hold = pair with
        {
            InitialCash = 75_000m,
            Definition = new StrategyDefinition
            {
                Name = "Hold the A series",
                Instruments = [new() { Alias = "A", Symbol = "PCG-PA" }],
                BaseAllocations = [new() { Instrument = "A", Weight = 0.9m }]
            }
        };
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var alone = new[] { await RunAsync(client, pair), await RunAsync(client, hold) };

        var response = await client.PostAsJsonAsync(
            $"{Base}/combination", new StrategyBuilderCombinationRequest([new("Rotation", pair), new(null, hold)]), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderCombinationResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Sleeves!.Select(sleeve => sleeve.Label).Should().Equal("Rotation", "Hold the A series");
        result.Sleeves.Select(sleeve => sleeve.Capital).Should().Equal(25_000m, 75_000m);
        result.Combined!.InitialCapital.Should().Be(100_000m);
        result.Combined.FinalEquity.Should().Be(alone.Sum(run => run.Summary!.FinalEquity));
        result.Sleeves.Sum(sleeve => sleeve.RiskShare!.Value).Should().BeApproximately(1d, 1e-9);
        result.Correlations.Should().ContainSingle();
        result.Equity.Should().HaveCount(alone[0].Equity!.Count);
        result.SharedInstruments!.Select(item => item.Symbol).Should().Equal("PCG-PA");
        result.SharedInstruments![0].Sleeves.Should().Equal("Rotation", "Hold the A series");
        result.Warnings.Should().Contain(warning => warning.Contains("PCG-PA") && warning.Contains("participation cap"));
        result.Method.Should().Contain(line => line.Contains("no authority to trade"));
    }

    [Fact]
    public async Task Combination_SaysTheSecurityMasterWasConsulted_WhenEverySleeveUsedIt()
    {
        var pair = await PairRequestAsync(days: 70, 30);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, securityMaster: SeedPreferredPair());
        var client = app.GetTestClient();
        var run = await RunAsync(client, pair);
        run.Validation.SecurityMasterAvailable.Should().BeTrue();

        var response = await client.PostAsJsonAsync(
            $"{Base}/combination", new StrategyBuilderCombinationRequest([new("One", pair), new("Two", pair)]), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderCombinationResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Validation.SecurityMasterAvailable.Should().BeTrue("the browser otherwise says no recorded dividends or splits were applied");
    }

    [Fact]
    public async Task Combination_RefusesASingleSleeve()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/combination", new StrategyBuilderCombinationRequest([new("Only", backtest)]), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderCombinationResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Error.Should().Contain("between 2 and 8");
        result.Validation.Should().NotBeNull("the browser reads a refusal by its validation");
    }

    [Fact]
    public async Task Placebo_ComparesTheRunsTradesWithRandomTimingOverTheWire()
    {
        var backtest = await CycleRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var run = await RunAsync(client, backtest);
        var closed = run.Trades!.Count(trade => trade.Status == ComposedTradeStatus.Closed);

        var response = await client.PostAsJsonAsync(
            $"{Base}/placebo", new StrategyBuilderPlaceboRequest(backtest, Draws: 200, Seed: 5), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderPlaceboResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Error.Should().BeNull();
        closed.Should().BeGreaterThanOrEqualTo(10);
        result.Result!.TradesCompared.Should().Be(closed);
        result.Result.ExcludedTrades.Should().Be(0);
        result.Result.Draws.Should().Be(200);
        result.Result.Seed.Should().Be(5);
        // Every trade decides to buy on a cycle's low and to sell two sessions later. It is held
        // from the close after each decision: 98 to 104, not the decision-day 96 to 101.
        result.Result.ActualMeanReturn.Should().BeApproximately(104d / 98d - 1d, 1e-12);
        result.Result.PValue.Should().Be((result.Result.DrawsAtOrAboveActual + 1d) / 201d);
        result.Result.Histogram.Sum(bin => bin.Count).Should().Be(200);
        result.Result.Reading.Should().Be(StrategyBuilderPlaceboReading.BeatsRandomTiming);
        result.Method.Should().Contain(line => line.Contains("no authority to trade"));
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"reading\":\"BeatsRandomTiming\"", "enums travel as their names");
    }

    [Theory]
    [InlineData(99)]
    [InlineData(5001)]
    public async Task Placebo_RefusesDrawsOutOfRange_WithoutFigures(int draws)
    {
        var backtest = await CycleRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/placebo", new StrategyBuilderPlaceboRequest(backtest, Draws: draws), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderPlaceboResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Error.Should().Be("Draws must be between 100 and 5000.");
        result.Result.Should().BeNull();
        result.Validation.Should().NotBeNull("the browser reads a refusal by its validation");
    }

    [Fact]
    public async Task Placebo_WithTooFewClosedTrades_IsRefusedWithTheCount()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var closed = (await RunAsync(client, backtest)).Trades!.Count(trade => trade.Status == ComposedTradeStatus.Closed);

        var response = await client.PostAsJsonAsync($"{Base}/placebo", new StrategyBuilderPlaceboRequest(backtest), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderPlaceboResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        closed.Should().BeLessThan(10);
        result.Error.Should().Be($"A placebo comparison needs at least 10 closed trades; this run closed {closed}.");
        result.Result.Should().BeNull();
    }

    /// <summary>
    /// One instrument on a six-session cycle (100, 96, 98, 101, 104, 102) and a rule that buys
    /// each low and decides to sell two sessions later: 16 trades over 96 sessions.
    /// </summary>
    private async Task<StrategyBuilderBacktestRequest> CycleRequestAsync()
    {
        decimal[] cycle = [100m, 96m, 98m, 101m, 104m, 102m];
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 96);
        await ImportAsync("CYCL", sessions, i => cycle[i % 6]);
        return new StrategyBuilderBacktestRequest(
            new StrategyDefinition
            {
                Name = "Buy the low",
                Instruments = [new() { Alias = "X", Symbol = "CYCL" }],
                Rules =
                [
                    new()
                    {
                        Name = "low",
                        Entry = "X.close < 97",
                        Notional = "5000",
                        Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                        Exits = [new() { Reason = "held", When = "holding_days >= 2" }]
                    }
                ]
            },
            sessions[0], sessions[^1]);
    }

    [Fact]
    public async Task Backtest_ReportsItsDataSourcesOverTheWire()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var run = await RunAsync(app.GetTestClient(), backtest);

        run.DataSources!.Select(source => source.Symbol).Should().Equal("PCG-PA", "PCG-PB");
        run.DataSources.Should().OnlyContain(source => source.Bars == 70 && source.Source.Length > 0);
    }

    [Fact]
    public async Task Studies_CarryTheirRunsDataWarningsAndFreezeImportedDividends()
    {
        // B prints no bar on one day in four, which every run reports as a data-quality finding.
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
        await ImportAsync("PCG-PA", sessions, i => i == 50 ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", [.. sessions.Where((_, i) => i % 4 != 3)], _ => 23m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        (await client.PutAsJsonAsync(
            $"{Base}/dividends/PCG-PA", new StrategyBuilderDividendImportRequest("2016-02-15,0.375"), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        var backtest = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.PreferredPairRotation(), sessions[0], sessions[^1], InitialCash: 25_000m);

        var single = await RunAsync(client, backtest);
        var sweep = (await (await client.PostAsJsonAsync(
            $"{Base}/sweep", new StrategyBuilderSweepRequest(backtest, [new("entry_z", [2, 50])]), Json))
            .Content.ReadFromJsonAsync<StrategyBuilderSweepResponse>(Json))!;
        var cost = (await (await client.PostAsJsonAsync(
            $"{Base}/cost-sensitivity", new StrategyBuilderCostSensitivityRequest(backtest, [0m, 10m]), Json))
            .Content.ReadFromJsonAsync<StrategyBuilderCostSensitivityResponse>(Json))!;

        var findings = single.DataQuality!.Warnings;
        findings.Should().NotBeEmpty();
        sweep.Runs.Should().OnlyContain(run => run.Warnings != null);
        sweep.Runs![0].Warnings.Should().BeEquivalentTo(findings);
        sweep.Warnings.Should().Contain(findings, "what qualifies the runs qualifies the study");
        sweep.Warnings!.Count(warning => warning == findings[0]).Should().Be(1, "a finding shared by every run is listed once");
        sweep.Warnings.Should().Contain(warning => warning.Contains("PCG-PA") && warning.Contains("as it stood when the study started"));
        sweep.Runs.Should().OnlyContain(run => run.Summary!.CashEventIncome == single.Summary!.CashEventIncome && run.Summary.CashEventIncome > 0m);
        cost.Warnings.Should().Contain(findings).And.Contain(warning => warning.Contains("as it stood when the study started"));
    }

    [Fact]
    public async Task ProviderSensitivity_RunsEachStoredSourceAndRefusesWhatItCannotCompare()
    {
        // The fixture's bars were all imported from one source, so there is one run and no pair.
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var single = await RunAsync(client, backtest);
        var stored = single.DataSources!.Select(row => row.Source).Distinct().Should().ContainSingle().Subject;

        var response = await client.PostAsJsonAsync($"{Base}/provider-sensitivity", new StrategyBuilderProviderSensitivityRequest(backtest), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderProviderSensitivityResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.AsStored.Should().Be(single.Summary);
        var run = result.Runs.Should().ContainSingle().Subject;
        run.Should().BeEquivalentTo(new { Source = stored, Status = StrategyBuilderProviderRunStatus.Ran });
        run.Summary.Should().Be(single.Summary, "restricting to the only stored source reads the same bars");
        result.Comparisons.Should().BeEmpty();
        result.Warnings.Should().Contain(warning => warning.Contains("nothing to compare"));

        var unknown = await client.PostAsJsonAsync(
            $"{Base}/provider-sensitivity", new StrategyBuilderProviderSensitivityRequest(backtest, Sources: ["not-a-stored-source"]), Json);
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var refused = (await unknown.Content.ReadFromJsonAsync<StrategyBuilderProviderSensitivityResponse>(Json))!;
        refused.Runs.Should().BeNull();
        refused.StoredSources.Should().Equal(stored);
        refused.AsStored.Should().Be(single.Summary);
        refused.Error.Should().Contain("NOT-A-STORED-SOURCE").And.Contain(stored);

        var restricted = await client.PostAsJsonAsync($"{Base}/run-backtest", backtest with { BarSources = ["not-a-stored-source"] }, Json);
        restricted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await restricted.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json))!.Error.Should().Contain("not substituted");
    }

    [Fact]
    public async Task DecisiveDays_ReRunsTheDisputedDay_AndRecordsNothing()
    {
        // A second source agrees with the imported one except on session 30.
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var imported = (await RunAsync(client, backtest)).DataSources!.Select(row => row.Source).Distinct().Single();
        foreach (var file in Directory.GetFiles(_dataRoot, "*.jsonl", SearchOption.AllDirectories))
        {
            var bars = (await File.ReadAllLinesAsync(file)).Where(line => line.Length > 0)
                .Select(line => JsonSerializer.Deserialize<MarketEvent>(line, MarketDataJsonContext.HighPerformanceOptions)!.Payload)
                .OfType<HistoricalBar>().ToArray();
            if (bars.Length == 0)
                continue;
            await File.WriteAllLinesAsync(Path.Combine(Path.GetDirectoryName(file)!, "second.jsonl"), bars.Select((bar, index) =>
            {
                var gap = index == 30 ? 0.5m : 0m;
                var copy = new HistoricalBar(bar.Symbol, bar.SessionDate, bar.Open, bar.High + gap, bar.Low, bar.Close + gap,
                    bar.Volume, "second", bar.SequenceNumber, PriceBasis: bar.PriceBasis);
                return JsonSerializer.Serialize(
                    MarketEvent.HistoricalBar(copy.ToTimestampUtc(), copy.Symbol, copy, "second", copy.SequenceNumber), MarketDataJsonContext.HighPerformanceOptions);
            }));
        }
        var stored = Directory.GetFiles(_dataRoot, "*", SearchOption.AllDirectories);

        var response = await client.PostAsJsonAsync(
            $"{Base}/provider-sensitivity/days", new StrategyBuilderDecisiveDaysRequest(backtest, imported, "second"), Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderDecisiveDaysResponse>(Json))!;
        var unknown = await client.PostAsJsonAsync(
            $"{Base}/provider-sensitivity/days", new StrategyBuilderDecisiveDaysRequest(backtest, imported, "not-a-stored-source"), Json);
        var refused = (await unknown.Content.ReadFromJsonAsync<StrategyBuilderDecisiveDaysResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK, result.Error);
        result.Should().BeEquivalentTo(new { OtherSource = "SECOND", DisputedDays = 1 });
        result.Days.Should().ContainSingle().Which.Prices.Select(price => price.Alias).Should().BeEquivalentTo("A", "B");
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        refused.Days.Should().BeNull();
        refused.Error.Should().Contain("not substituted");
        Directory.GetFiles(_dataRoot, "*", SearchOption.AllDirectories).Should().BeEquivalentTo(stored, "the study keeps no run, evidence or trial");
    }

    [Theory]
    [InlineData("sweep")]
    [InlineData("walk-forward")]
    [InlineData("cost-sensitivity")]
    [InlineData("provider-sensitivity")]
    [InlineData("provider-sensitivity/days")]
    [InlineData("periods")]
    [InlineData("combination")]
    [InlineData("placebo")]
    public async Task Studies_NeedPermissionToRunBacktests(string study)
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var response = await app.GetTestClient().PostAsync($"{Base}/{study}", new StringContent("{}", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RunBacktest_ReportsWhatHappenedToEachRulesSignals_AndDailySeriesOnRequest()
    {
        var backtest = await PairRequestAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();

        var plain = await RunAsync(client, backtest);
        var charted = await RunAsync(client, backtest with { IncludeDailySeries = true });

        plain.Daily.Should().BeNull("every day of every series is only sent when asked for");
        plain.SignalBreakdown!.Select(rule => rule.Rule).Should().Equal("into_a", "into_b");
        plain.SignalBreakdown.Sum(rule => rule.Entered).Should().Be(plain.Trades!.Count);
        plain.SignalBreakdown.SelectMany(rule => rule.Blocked).Should().OnlyContain(blocked => blocked.Count > 0);
        plain.SignalBreakdown.Sum(rule => rule.Blocked.Sum(blocked => blocked.Count)).Should().Be(
            plain.Journal!.Sum(row => row.Events.Count(e => e.Action == ComposedStrategyAction.Blocked)));

        var daily = charted.Daily!;
        daily.Dates.Should().HaveCount(charted.Summary!.TradingDays).And.BeInAscendingOrder();
        daily.Series.Keys.Should().BeEquivalentTo(charted.SeriesNames);
        daily.Series.Values.Should().OnlyContain(values => values.Count == daily.Dates.Count);
        daily.Closes.Keys.Should().BeEquivalentTo(["A", "B"]);
        daily.Closes["B"].Should().OnlyContain(close => close == 23m);
        daily.Closes["A"][50].Should().Be(21.00m, "the dislocation day's close is the one imported");
        var entry = charted.Journal!.First(row => row.Events.Any(e => e.Action == ComposedStrategyAction.Enter));
        daily.Series["z"][daily.Dates.ToList().IndexOf(entry.Date)].Should().Be(entry.Series["z"]);
    }

    [Fact]
    public async Task RunBacktest_ReportsSignificanceAndRegimes()
    {
        var backtest = await PairRequestAsync(days: 300, 50, 120, 190, 260); // crosses into 2017
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();

        var result = await RunAsync(client, backtest with { RegimeSeries = "z" });
        var refused = await client.PostAsJsonAsync($"{Base}/run-backtest", backtest with { RegimeSeries = "nope" }, Json);

        var closed = result.Trades!.Where(trade => trade.Status == ComposedTradeStatus.Closed).ToArray();
        closed.Should().NotBeEmpty();
        result.TradeSignificance!.ClosedTrades.Should().Be(closed.Length);
        result.TradeSignificance.Verdict.Should().StartWith($"Only {closed.Length} closed trades");
        result.Warnings.Should().Contain(result.TradeSignificance.Verdict);

        result.Regimes!.Select(regime => regime.Label).Should().Equal(
            "z above zero at entry", "z at or below zero at entry", "z missing at entry");
        result.Regimes.Sum(regime => regime.ClosedTrades).Should().Be(closed.Length);
        result.Regimes[2].ClosedTrades.Should().Be(0, "a rule cannot enter while its z-score is missing");
        result.Regimes[0].ClosedTrades.Should().Be(
            closed.Length, "every dislocation here is a fall in A's price, which lifts its yield and so the spread's z-score");

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json))!.Error.Should().Contain("'nope' is not a series");
    }

    // ------------------------------------------------------------------ //
    //  Scans                                                               //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Four instruments: QUIET-A and QUIET-B sit still, WILD dislocates once mid-window and
    /// again on the last day, and ANCHOR is flat.
    /// </summary>
    private async Task<List<DateOnly>> ImportScanUniverseAsync()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
        await ImportAsync("WILD", sessions, i => i is 50 or 69 ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("ANCHOR", sessions, _ => 23m);
        await ImportAsync("QUIET-A", sessions, i => 25m + 0.01m * (i % 2));
        await ImportAsync("QUIET-B", sessions, _ => 24m);
        return sessions;
    }

    [Fact]
    public async Task UniverseScan_BacktestsEachCandidateAndRanksThem()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderUniverseScanRequest(
            new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.PreferredPairRotation(), sessions[0], sessions[^1], InitialCash: 25_000m),
            new StrategyBuilderScanUniverse(
            [
                new(new Dictionary<string, string> { ["A"] = "quiet-a", ["B"] = "QUIET-B" }),
                new(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "ANCHOR" }, "Dislocating pair"),
                new(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "NODATA" })
            ]),
            StrategyBuilderObjective.ClosedTradePnl);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/scan/universe", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderUniverseScanResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Rows!.Select(row => row.Label).Should().BeEquivalentTo(["QUIET-A / QUIET-B", "Dislocating pair", "WILD / NODATA"]);
        result.Rows[^1].Label.Should().Be("WILD / NODATA", "a candidate that could not run sorts last");
        result.Rows[^1].Run.Error.Should().Contain("NODATA");
        var wild = result.Rows.Single(row => row.Label == "Dislocating pair");
        wild.Symbols.Should().BeEquivalentTo(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "ANCHOR" });
        wild.Run.TradeStatistics!.ClosedTrades.Should().Be(1);
        wild.Coverage.Should().Be(1d);
        var quiet = result.Rows.Single(row => row.Label == "QUIET-A / QUIET-B");
        quiet.Run.TradeStatistics!.ClosedTrades.Should().Be(0, "its spread never dislocates");
        quiet.Run.Objective.Should().Be(0d);
        result.Rows.Take(2).Select(row => row.Run.Objective).Should().BeInDescendingOrder();
        result.Warnings.Should().Contain(warning => warning.Contains("by chance")).And.Contain(warning => warning.Contains("1 of 3"));
    }

    [Fact]
    public async Task BarVersions_ReadsStoredBars_AndRefusesABadRequest()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();
        var window = $"from={sessions[0]:yyyy-MM-dd}&to={sessions[^1]:yyyy-MM-dd}";

        var unchanged = await client.GetFromJsonAsync<StrategyBuilderBarVersionsResponse>(
            $"{Base}/bar-versions?symbols=ANCHOR,WILD&{window}&receivedThrough=2026-12-25T10:00:00Z", Json);
        var noSymbols = await client.GetAsync($"{Base}/bar-versions?symbols=,&{window}");
        var badSymbol = await client.GetAsync($"{Base}/bar-versions?symbols=../etc&{window}");

        unchanged!.Error.Should().BeNull();
        unchanged.ChangedSessions.Should().Be(0);
        noSymbols.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        badSymbol.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UniverseScan_GeneratesEveryPairFromStoredSymbols()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var request = new StrategyBuilderUniverseScanRequest(
            new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.PreferredPairRotation(), sessions[0], sessions[^1], InitialCash: 25_000m),
            new StrategyBuilderScanUniverse(AllStoredSymbols: true));

        var symbols = await client.GetFromJsonAsync<IReadOnlyList<string>>(
            $"{Base}/scan/symbols?from={sessions[0]:yyyy-MM-dd}&to={sessions[^1]:yyyy-MM-dd}", Json);
        var response = await client.PostAsJsonAsync($"{Base}/scan/universe", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderUniverseScanResponse>(Json))!;

        symbols.Should().Equal("ANCHOR", "QUIET-A", "QUIET-B", "WILD");
        result.Rows.Should().HaveCount(6, "four symbols make six unordered pairs");
        result.Rows!.Select(row => row.Label).Should().Contain(["ANCHOR / WILD", "QUIET-A / QUIET-B"]).And.OnlyHaveUniqueItems();
        result.Rows.Should().OnlyContain(row => row.Run.Summary != null);
    }

    [Theory]
    [InlineData("nothing", "Nothing to scan")]
    [InlineData("missing-alias", "no symbol for B")]
    [InlineData("unknown-alias", "not an instrument")]
    public async Task UniverseScan_RefusesAUniverseItCannotUse(string fault, string expected)
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        StrategyBuilderScanUniverse universe = fault switch
        {
            "nothing" => new(),
            "missing-alias" => new([new(new Dictionary<string, string> { ["A"] = "WILD" })]),
            _ => new([new(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "ANCHOR", ["C"] = "QUIET-A" })])
        };

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/scan/universe",
            new StrategyBuilderUniverseScanRequest(
                new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.PreferredPairRotation(), sessions[0], sessions[^1]), universe),
            Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderUniverseScanResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.Rows.Should().BeNull();
        result.Error.Should().Contain(expected);
    }

    [Fact]
    public async Task SignalScan_ReportsWhichCandidatesAreSignallingOnTheLatestDay()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var request = new StrategyBuilderSignalScanRequest(
            definition,
            new StrategyBuilderScanUniverse(
            [
                new(new Dictionary<string, string> { ["A"] = "QUIET-A", ["B"] = "QUIET-B" }),
                new(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "ANCHOR" })
            ]),
            AsOf: sessions[^1].AddDays(2), // a Sunday: both candidates' latest bar is the Friday before
            LookbackDays: 120);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/scan/signals", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderSignalScanResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.AsOf.Should().Be(sessions[^1].AddDays(2));
        result.Rows!.Select(row => row.Label).Should().Equal("WILD / ANCHOR", "QUIET-A / QUIET-B");
        var wild = result.Rows[0];
        wild.LastBarDate.Should().Be(sessions[^1]);
        wild.Series!["z"].Should().NotBeNull();
        Math.Abs(wild.Series["z"]!.Value).Should().BeGreaterThan(2d, "the last day's close is far from its recent range");
        wild.Rules!.Select(rule => rule.Rule).Should().Equal(definition.Rules.Select(rule => rule.Name));
        wild.Rules.Should().ContainSingle(rule => rule.State == StrategyBuilderSignalState.Entered || rule.State == StrategyBuilderSignalState.Blocked)
            .Which.LastSignalDate.Should().Be(sessions[^1]);
        result.Rows[1].Rules.Should().OnlyContain(rule => rule.State == StrategyBuilderSignalState.Quiet && rule.LastSignalDate == null);
        result.Warnings.Should().Contain(warning => warning.Contains("not an order")).And.Contain(warning => warning.Contains("2 of 2"));
    }

    [Fact]
    public async Task PairStatistics_DescribeEachPairsSpreadAndLiquidity()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderPairStatisticsRequest(
            sessions[0], sessions[^1], Symbols: ["QUIET-A", "QUIET-B", "anchor"], Window: 40, SpreadExpression: "A.close - B.close");

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/scan/pairs", request, Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderPairStatisticsResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Rows.Should().HaveCount(3);
        var lastSession = sessions[^1];
        result.Rows.Should().OnlyContain(row => row.Error == null && row.LastDate == lastSession && row.Observations == 40 && row.BothTradedShare == 1d);
        var flat = result.Rows!.Single(row => row.A == "QUIET-B" && row.B == "ANCHOR");
        flat.Spread.Should().Be(1d);
        flat.SpreadMean.Should().Be(1d);
        flat.SpreadStdev.Should().Be(0d);
        flat.MedianDollarVolumeA.Should().Be(24d * 5000d);
        flat.MedianDollarVolumeB.Should().Be(23d * 5000d);
        var alternating = result.Rows.Single(row => row.A == "QUIET-A" && row.B == "QUIET-B");
        alternating.SpreadMean.Should().BeApproximately(1.005, 1e-9, "QUIET-A alternates between 25.00 and 25.01 over 40 days");
        alternating.SpreadStdev.Should().BeGreaterThan(0d);
    }

    [Theory]
    [InlineData("A.close -", "cannot be evaluated")]
    [InlineData("C.close", "cannot be evaluated")]
    public async Task PairStatistics_RefuseASpreadExpressionThatDoesNotCompile(string expression, string expected)
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/scan/pairs",
            new StrategyBuilderPairStatisticsRequest(new(2016, 1, 4), new(2016, 3, 1), Symbols: ["X", "Y"], SpreadExpression: expression),
            Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<StrategyBuilderPairStatisticsResponse>(Json))!.Error.Should().Contain(expected);
    }

    [Fact]
    public async Task SignalScan_OfADefinitionWithoutTradeRules_ReportsItsSeriesAndNoRules()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var definition = new StrategyDefinition
        {
            Name = "Watch",
            Instruments = [new() { Alias = "A", Symbol = "WILD" }],
            Series = [new() { Name = "level", Expression = "A.close" }]
        };

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/scan/signals",
            new StrategyBuilderSignalScanRequest(definition, new StrategyBuilderScanUniverse(Symbols: ["WILD", "ANCHOR"]), sessions[^1], 60),
            Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderSignalScanResponse>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Rows!.Select(row => row.Label).Should().Equal("ANCHOR", "WILD");
        result.Rows.Should().OnlyContain(row => row.Rules != null && row.Rules.Count == 0 && row.Error == null);
        result.Rows.Single(row => row.Label == "ANCHOR").Series!["level"].Should().Be(23d);
    }

    [Fact]
    public async Task PairStatistics_CorrelateOnlyReturnsThatCoverTheSameDays()
    {
        // GAPPY carries exactly FULL's prices but prints no bar on every fifth day. Returns that
        // span the same days are identical, so the correlation is 1; a return that bridged a
        // gap on one side only would pull it below that.
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 90);
        decimal Price(int i) => 25m + 1.5m * (decimal)Math.Sin(i * 0.7) + 0.02m * i;
        var printed = sessions.Where((_, i) => i % 5 != 2).ToList();
        await ImportAsync("FULL", sessions, Price);
        await ImportAsync("GAPPY", printed, i => Price(sessions.IndexOf(printed[i])));
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"{Base}/scan/pairs",
            new StrategyBuilderPairStatisticsRequest(sessions[0], sessions[^1], Pairs: [new("GAPPY", "FULL")], Window: 60),
            Json);
        var row = (await response.Content.ReadFromJsonAsync<StrategyBuilderPairStatisticsResponse>(Json))!.Rows!.Single();

        row.Error.Should().BeNull();
        row.BothTradedShare.Should().BeApproximately(0.8, 0.02);
        row.ReturnCorrelation.Should().BeApproximately(1d, 1e-9);
        row.SpreadStdev.Should().BeApproximately(0d, 1e-9, "on days both printed the prices are equal, so the log spread is zero");
    }

    [Fact]
    public async Task Scans_RefuseMoreCandidatesThanTheLimitBeforeBuildingThem()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        string[] symbols = [.. Enumerable.Range(0, 5_000).Select(i => $"S{i}")];

        var universe = await client.PostAsJsonAsync(
            $"{Base}/scan/universe",
            new StrategyBuilderUniverseScanRequest(
                new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.PreferredPairRotation(), new(2016, 1, 4), new(2016, 3, 1)),
                new StrategyBuilderScanUniverse(Symbols: symbols)),
            Json);
        var pairs = await client.PostAsJsonAsync(
            $"{Base}/scan/pairs", new StrategyBuilderPairStatisticsRequest(new(2016, 1, 4), new(2016, 3, 1), Symbols: symbols), Json);

        universe.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await universe.Content.ReadFromJsonAsync<StrategyBuilderUniverseScanResponse>(Json))!.Error.Should().Contain("12497500 candidates");
        pairs.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await pairs.Content.ReadFromJsonAsync<StrategyBuilderPairStatisticsResponse>(Json))!.Error.Should().Contain("12497500 pairs");
    }

    [Fact]
    public async Task SavedScan_KeepsSignalsOfCandidatesItCouldNotEvaluate_AndTellsSameLabelledCandidatesApart()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var scan = new StrategyBuilderSignalScanRequest(
            StrategyDefinitionExamples.PreferredPairRotation(),
            new StrategyBuilderScanUniverse(
            [
                new(new Dictionary<string, string> { ["A"] = "QUIET-A", ["B"] = "QUIET-B" }, "Pair"),
                new(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "ANCHOR" }, "Pair")
            ]),
            LookbackDays: 120);
        var saved = (await (await client.PostAsJsonAsync($"{Base}/saved-scans", new StrategyBuilderSaveScanRequest("Same label", scan), Json))
            .Content.ReadFromJsonAsync<StrategyBuilderSavedScan>(Json))!;

        var signalDay = await RunSavedScanAsync(client, saved.ScanId, sessions[^1]);
        // Long before any stored bar: neither candidate can be evaluated.
        var outage = await RunSavedScanAsync(client, saved.ScanId, new DateOnly(2010, 1, 4));
        var recovered = await RunSavedScanAsync(client, saved.ScanId, sessions[^1]);

        var signal = signalDay.NewSignals.Should().ContainSingle().Subject;
        signal.Label.Should().Be("Pair");
        signal.Symbols.Should().BeEquivalentTo(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "ANCHOR" });

        outage.Result.Rows.Should().OnlyContain(row => row.Rules == null && row.Error != null);
        outage.EndedSignals.Should().BeEmpty("a candidate that could not be evaluated has not stopped signalling");
        outage.NewSignals.Should().BeEmpty();
        outage.CarriedForward.Should().ContainSingle().Which.Symbols!["A"].Should().Be("WILD");
        outage.Saved.LastRun!.Signals.Should().ContainSingle();

        recovered.NewSignals.Should().BeEmpty("the signal was there before the outage");
        recovered.EndedSignals.Should().BeEmpty();
        recovered.CarriedForward.Should().BeNull();
    }

    [Theory]
    [InlineData("scan/universe")]
    [InlineData("scan/signals")]
    [InlineData("scan/pairs")]
    public async Task Scans_NeedPermissionToRunBacktests(string scan)
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var response = await app.GetTestClient().PostAsync($"{Base}/{scan}", new StringContent("{}", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SavedScan_RerunsAndReportsWhatChangedSinceItsLastRun()
    {
        var sessions = await ImportScanUniverseAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        await using var other = await CreateAppAsync(UserPermission.ManageStrategies, tenant: "another-tenant");
        var client = app.GetTestClient();
        var scan = new StrategyBuilderSignalScanRequest(
            StrategyDefinitionExamples.PreferredPairRotation(),
            new StrategyBuilderScanUniverse(
            [
                new(new Dictionary<string, string> { ["A"] = "QUIET-A", ["B"] = "QUIET-B" }),
                new(new Dictionary<string, string> { ["A"] = "WILD", ["B"] = "ANCHOR" })
            ]),
            AsOf: new DateOnly(1999, 1, 1), // not kept: each run names its own date
            LookbackDays: 120);

        var save = await client.PostAsJsonAsync($"{Base}/saved-scans", new StrategyBuilderSaveScanRequest(" Preferred pairs ", scan), Json);
        var saved = (await save.Content.ReadFromJsonAsync<StrategyBuilderSavedScan>(Json))!;
        // The day before the last: WILD is back in its range, so nothing signals.
        var quietDay = await RunSavedScanAsync(client, saved.ScanId, sessions[^2]);
        // The last day: WILD dislocates.
        var signalDay = await RunSavedScanAsync(client, saved.ScanId, sessions[^1]);
        var again = await RunSavedScanAsync(client, saved.ScanId, sessions[^1]);
        var back = await RunSavedScanAsync(client, saved.ScanId, sessions[^2]);
        var listed = await client.GetFromJsonAsync<IReadOnlyList<StrategyBuilderSavedScan>>($"{Base}/saved-scans", Json);

        save.StatusCode.Should().Be(HttpStatusCode.OK);
        saved.Name.Should().Be("Preferred pairs");
        saved.Scan.AsOf.Should().BeNull();
        saved.LastRun.Should().BeNull();

        quietDay.HadPreviousRun.Should().BeFalse();
        quietDay.NewSignals.Should().BeEmpty();
        quietDay.Saved.LastRun!.AsOf.Should().Be(sessions[^2]);

        signalDay.HadPreviousRun.Should().BeTrue();
        signalDay.NewSignals.Should().ContainSingle().Which.Label.Should().Be("WILD / ANCHOR");
        signalDay.EndedSignals.Should().BeEmpty();
        signalDay.Result.Rows![0].Label.Should().Be("WILD / ANCHOR");

        again.NewSignals.Should().BeEmpty("the signal was already there on the previous run");
        again.Saved.LastRun!.Signals.Should().ContainSingle();

        back.EndedSignals.Should().ContainSingle().Which.Label.Should().Be("WILD / ANCHOR");
        listed.Should().ContainSingle().Which.LastRun!.Signals.Should().BeEmpty();

        (await other.GetTestClient().GetFromJsonAsync<IReadOnlyList<StrategyBuilderSavedScan>>($"{Base}/saved-scans", Json)).Should().BeEmpty();
        (await other.GetTestClient().PostAsync($"{Base}/saved-scans/{saved.ScanId}/run", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"{Base}/saved-scans/{saved.ScanId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync($"{Base}/saved-scans/{saved.ScanId}/run", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<StrategyBuilderSavedScanRun> RunSavedScanAsync(HttpClient client, string scanId, DateOnly asOf)
    {
        var response = await client.PostAsync($"{Base}/saved-scans/{scanId}/run?asOf={asOf:yyyy-MM-dd}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderSavedScanRun>(Json))!;
    }

    // ------------------------------------------------------------------ //
    //  Imported dividend history                                           //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task Dividends_ImportedFromCsv_AreCreditedAndFeedTheDividendFields()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 40);
        await ImportAsync("PCG-PA", sessions, _ => 25m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = new StrategyDefinition
        {
            Name = "Hold",
            Instruments = [new() { Alias = "A", Symbol = "PCG-PA" }],
            Series = [new() { Name = "yield", Expression = "A.dividend_yield" }],
            BaseAllocations = [new() { Instrument = "A", Weight = 0.8m }]
        };

        var import = await client.PutAsJsonAsync(
            $"{Base}/dividends/pcg-pa",
            new StrategyBuilderDividendImportRequest("Date,Dividends\n2015-05-15,0.375\n2015-08-14,0.375\n2015-11-13,0.375\n\"Jan 15, 2016\",$0.375\n"),
            Json);
        var imported = (await import.Content.ReadFromJsonAsync<StrategyBuilderDividendImportResult>(Json))!;
        var listed = await client.GetFromJsonAsync<IReadOnlyList<StrategyBuilderDividendSummary>>($"{Base}/dividends", Json);
        var withDividends = await RunAsync(client, new StrategyBuilderBacktestRequest(definition, sessions[0], sessions[^1], InitialCash: 25_000m));
        var without = await RunAsync(client, new StrategyBuilderBacktestRequest(definition, sessions[0], sessions[^1], InitialCash: 25_000m, UseStoredDividends: false));

        import.StatusCode.Should().Be(HttpStatusCode.OK);
        imported.History!.Symbol.Should().Be("PCG-PA");
        imported.History.UpdatedBy.Should().Be("strategy-operator");
        imported.History.Dividends.Select(row => row.ExDate).Should().Equal(new(2015, 5, 15), new(2015, 8, 14), new(2015, 11, 13), new(2016, 1, 15));
        listed.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Symbol = "PCG-PA", Count = 4, First = new DateOnly(2015, 5, 15), Last = new DateOnly(2016, 1, 15) });

        // 800 shares bought at 25 collect the one payment that falls inside the window.
        withDividends.Summary!.CashEventIncome.Should().Be(800 * 0.375m);
        withDividends.Warnings.Should().Contain(warning => warning.Contains("imported dividend history") && warning.Contains("PCG-PA"));
        withDividends.Journal![0].Series["yield"].Should().BeApproximately(
            0.045, 1e-9, "the three payments in the year before the first day give a trailing yield on a 25 price");
        without.Journal![0].Series["yield"].Should().BeNull("nothing is on record for the instrument without the import");
        without.Summary!.CashEventIncome.Should().Be(0m);
        without.Warnings.Should().NotContain(warning => warning.Contains("imported dividend history"));

        (await client.DeleteAsync($"{Base}/dividends/PCG-PA")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync($"{Base}/dividends/PCG-PA")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"{Base}/dividends/PCG-PA")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Dividends_RefuseAFileWithBadRows_AndSaveNothing()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();

        var response = await client.PutAsJsonAsync(
            $"{Base}/dividends/PCG-PA",
            new StrategyBuilderDividendImportRequest("Date,Dividend\n2016-02-15,0.375\nnot-a-date,0.375\n2016-05-16,-1\n2016-02-15,0.375\n"),
            Json);
        var result = (await response.Content.ReadFromJsonAsync<StrategyBuilderDividendImportResult>(Json))!;

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result.History.Should().BeNull();
        result.Errors.Should().HaveCount(3);
        result.Errors.Should().Contain(error => error.StartsWith("Line 3:")).And.Contain(error => error.StartsWith("Line 4:"))
            .And.Contain(error => error.Contains("2016-02-15") && error.Contains("2 times"));
        (await client.GetAsync($"{Base}/dividends/PCG-PA")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("..%2F..%2Fsecrets")]
    [InlineData("9ABC")]
    public async Task Dividends_RefuseSymbolsThatCouldNotNameAHistory(string symbol)
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);

        var response = await app.GetTestClient().PutAsJsonAsync(
            $"{Base}/dividends/{symbol}", new StrategyBuilderDividendImportRequest("2016-02-15,0.375"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Directory.Exists(Path.Combine(_dataRoot, "strategies", "builder", "dividends")).Should().BeFalse();
    }

    [Fact]
    public async Task Dividends_CanBeReadButNotChangedWithViewPermission()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();

        (await client.GetAsync($"{Base}/dividends")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"{Base}/dividends/PCG-PA", new StrategyBuilderDividendImportRequest("2016-02-15,0.375"), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"{Base}/dividends/PCG-PA")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static async Task<StrategyBuilderBacktestResponse> RunAsync(HttpClient client, StrategyBuilderBacktestRequest request)
    {
        var response = await client.PostAsJsonAsync($"{Base}/run-backtest", request, Json);
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json))!;
    }

    private static Task<HttpResponseMessage> SaveAsync(HttpClient client, StrategyBuilderSaveRequest request) =>
        client.PostAsJsonAsync($"{Base}/definitions", request, Json);

    [Fact]
    public async Task Validate_ReportsWhatTheSecurityMasterRecordsAboutEachInstrument()
    {
        var master = SeedPreferredPair();
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies, securityMaster: master);
        var definition = StrategyDefinitionExamples.PreferredPairRotationFromReferenceData() with
        {
            Instruments = [new() { Alias = "A", Symbol = "PCG-PA" }, new() { Alias = "B", Symbol = "GHOST" }]
        };

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/validate", definition, Json);
        var validation = await response.Content.ReadFromJsonAsync<StrategyBuilderValidation>(Json);

        validation!.SecurityMasterAvailable.Should().BeTrue();
        validation.Instruments!.Select(card => (card.Alias, card.Status)).Should().Equal(
            ("A", StrategyBuilderInstrumentStatus.Resolved), ("B", StrategyBuilderInstrumentStatus.NotFound));
        var card = validation.Instruments[0];
        card.Classification.Should().Be("Preferred");
        card.ReferenceConstants["dividend_rate"].Should().Be(6d);
        card.ReferenceDates.Should().ContainKey("call");
        card.Distributions.Should().HaveCount(5);
        validation.Diagnostics.Should().Contain(d => d.Path == "instruments[1].symbol" && d.Severity == StrategyDiagnosticSeverity.Warning);
        validation.IsRunnable.Should().BeTrue("an instrument the Security Master does not know is a warning, not an error");
    }

    [Fact]
    public async Task Validate_WithoutASecurityMaster_SaysSoAndStillChecksTheDefinition()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/validate", StrategyDefinitionExamples.MeanReversionDip(), Json);
        var validation = await response.Content.ReadFromJsonAsync<StrategyBuilderValidation>(Json);

        validation!.SecurityMasterAvailable.Should().BeFalse();
        validation.IsRunnable.Should().BeTrue();
        validation.Instruments.Should().ContainSingle().Which.Status.Should().Be(StrategyBuilderInstrumentStatus.Unavailable);
        validation.Diagnostics.Should().ContainSingle(d => d.Path == "instruments" && d.Message.Contains("not configured"));
    }

    [Fact]
    public async Task RunBacktest_TakesYieldsAndDividendsFromTheSecurityMaster_WithNothingTypedIn()
    {
        var sessions = Weekdays(new DateOnly(2016, 1, 4), 70);
        await ImportAsync("PCG-PA", sessions, i => i == 50 ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, securityMaster: SeedPreferredPair());
        var definition = StrategyDefinitionExamples.PreferredPairRotationFromReferenceData();

        async Task<StrategyBuilderBacktestResponse> RunAsync(StrategyBuilderCorporateActionSource source)
        {
            var response = await app.GetTestClient().PostAsJsonAsync(
                $"{Base}/run-backtest",
                new StrategyBuilderBacktestRequest(definition, sessions[0], sessions[^1], InitialCash: 25_000m, CorporateActions: source),
                Json);
            return (await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json))!;
        }

        var fromMaster = await RunAsync(StrategyBuilderCorporateActionSource.SecurityMaster);
        var cashOnly = await RunAsync(StrategyBuilderCorporateActionSource.CashEventsOnly);

        fromMaster.Error.Should().BeNull();
        fromMaster.Validation.Instruments.Should().OnlyContain(card => card.Status == StrategyBuilderInstrumentStatus.Resolved);
        fromMaster.Journal!.SelectMany(row => row.Events).Select(e => e.Action).Should().ContainInOrder(
            ComposedStrategyAction.EstablishBase, ComposedStrategyAction.Enter);
        fromMaster.Journal.First(row => row.Events.Any(e => e.Action == ComposedStrategyAction.Enter)).Series["spread"]
            .Should().BeGreaterThan(0d, "leg A's yield, from its recorded dividends over a fallen price, is the higher one");
        fromMaster.Summary!.CashEventIncome.Should().BeGreaterThan(0m, "the dividend with a February ex-date is on record");
        fromMaster.Warnings.Should().Contain(w => w.StartsWith("Confirmed Security Master corporate actions were applied"));

        cashOnly.Summary!.CashEventIncome.Should().Be(0m, "the request supplied no cash events and stored actions were switched off");
        cashOnly.Summary.FillCount.Should().Be(fromMaster.Summary.FillCount, "the signals come from the same recorded dividends either way");
    }

    [Fact]
    public async Task RunBacktest_CanRequireEveryInstrumentToBeInTheSecurityMaster()
    {
        var master = SeedPreferredPair();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, securityMaster: master);
        var request = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip("GHOST"), new DateOnly(2016, 1, 4), new DateOnly(2016, 3, 1), RequireSecurityMaster: true);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/run-backtest", request, Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result!.Error.Should().Contain("GHOST").And.Contain("Security Master");
    }

    [Fact]
    public async Task RunBacktest_RefusesCashEventsOnAdjustedPrices()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var request = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip(), new DateOnly(2016, 1, 4), new DateOnly(2016, 3, 1),
            CashEvents: [new("SPY", new DateOnly(2016, 2, 1), 1m)],
            CorporateActions: StrategyBuilderCorporateActionSource.AdjustedPrices);

        var response = await app.GetTestClient().PostAsJsonAsync($"{Base}/run-backtest", request, Json);
        var result = await response.Content.ReadFromJsonAsync<StrategyBuilderBacktestResponse>(Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        result!.Error.Should().Contain("adjusted prices");
    }

    /// <summary>Two preferred shares with terms and a year of quarterly dividends ending inside the test window.</summary>
    private static FakeSecurityMaster SeedPreferredPair()
    {
        var master = new FakeSecurityMaster();
        var a = master.Add("PCG-PA", classification: "Preferred", issuer: "Pacific Gas and Electric");
        var b = master.Add("PCG-PB", classification: "Preferred", issuer: "Pacific Gas and Electric");
        master.WithPreferredTerms(a, 6m, callable: new DateOnly(2030, 1, 1)).WithPreferredTerms(b, 5.5m);
        foreach (var exDate in new DateOnly[] { new(2015, 2, 13), new(2015, 5, 15), new(2015, 8, 14), new(2015, 11, 13), new(2016, 2, 12) })
        {
            master.WithAction(a, CorporateActionEventTypes.Dividend, exDate, cashPerShare: 0.375m)
                .WithAction(b, CorporateActionEventTypes.Dividend, exDate, cashPerShare: 0.34375m);
        }

        return master;
    }

    private async Task<WebApplication> CreateAppAsync(
        UserPermission permissions, string tenant = "builder-test-tenant", FakeSecurityMaster? securityMaster = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new StrategyDefinitionStore(_dataRoot));
        builder.Services.AddSingleton(new BacktestInstrumentSupportService(securityMaster: securityMaster));
        builder.Services.AddSingleton(new StrategyBuilderBacktestService(
            _ => securityMaster is null
                ? new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()))
                : new BacktestEngine(
                    NullLogger<BacktestEngine>.Instance,
                    new StorageCatalogService(_dataRoot, new StorageOptions()),
                    (ISecurityTradingParametersQueryService)securityMaster,
                    securityIdentityQueryService: securityMaster,
                    assetEventSource: new SecurityMasterBacktestAssetEventSource(securityMaster, securityMaster, securityMaster)),
            _dataRoot,
            new StrategyBuilderReferenceService(securityMaster),
            new StrategyBuilderDividendStore(_dataRoot)));
        builder.Services.AddSingleton(new StrategyBuilderDividendStore(_dataRoot));
        builder.Services.AddSingleton(new StrategyBuilderBarVersionService(_dataRoot));
        builder.Services.AddSingleton(sp => new StrategyBuilderResearchService(sp.GetRequiredService<StrategyBuilderBacktestService>()));
        builder.Services.AddSingleton(new StrategyBuilderSavedScanStore(_dataRoot));
        builder.Services.AddSingleton(sp => new StrategyBuilderScanService(sp.GetRequiredService<StrategyBuilderBacktestService>(), _dataRoot));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "strategy-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "builder-test-company";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            await next();
        });
        app.MapWorkstationEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private async Task ImportAsync(string symbol, IReadOnlyList<DateOnly> sessions, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < sessions.Count; i++)
        {
            var price = Math.Round(close(i), 2);
            csv.Append(CultureInfo.InvariantCulture,
                $"{sessions[i]:yyyy-MM-dd},{price},{price + 0.10m},{price - 0.10m},{price},5000\n");
        }

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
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
