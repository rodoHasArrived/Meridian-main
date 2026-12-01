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
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Domain.Models;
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
    public async Task Catalog_ListsTheVocabulary_AndEveryExampleIsRunnable()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();

        var catalog = await client.GetFromJsonAsync<StrategyBuilderCatalog>($"{Base}/catalog", Json);
        var examples = await client.GetFromJsonAsync<StrategyBuilderExample[]>($"{Base}/examples", Json);

        catalog!.Functions.Select(function => function.Name).Should().Contain(["zscore", "ema", "half_life", "if"]);
        catalog.Fields.Should().Contain(field => field.Name == "dollar_volume");
        examples!.Select(example => example.ExampleId).Should().Equal(
            "preferred-pair-rotation", "preferred-pair-rotation-recorded-dividends", "mean-reversion-dip", "trend-allocation");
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
            new StrategyBuilderReferenceService(securityMaster)));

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
