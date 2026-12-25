using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// The counted research routes over HTTP: a researcher sweeps a saved preferred-pair rotation, and
/// the next sweep's selection evidence allows for the variants already tried without a typed-in
/// number. The routes need the strategy-management permission, answer only for the caller's own
/// tenant, and leave the uncounted study routes writing nothing.
/// </summary>
public sealed class StrategyBuilderTrialEndpointsTests : IDisposable
{
    private const string Base = "/api/workstation/strategy/builder";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"strategy-builder-trials-{Guid.NewGuid():N}");

    public StrategyBuilderTrialEndpointsTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task CountedSweeps_AllowForEarlierVariants_AndTheCountCanBeRead()
    {
        var window = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var saved = await SaveAsync(client, definition);
        var entry = definition.Parameters["entry_z"];

        var first = await SweepAsync(client, saved.DefinitionId, definition, window, entry, entry + 1d);
        var second = await SweepAsync(client, saved.DefinitionId, definition, window, entry + 2d, entry + 3d, entry + 4d);
        var single = await client.PostAsJsonAsync(
            $"{Base}/definitions/{saved.DefinitionId}/research/trials/backtest", window with { Definition = definition }, Json);
        var summary = await client.GetFromJsonAsync<StrategyBuilderTrialSummary>($"{Base}/definitions/{saved.DefinitionId}/research/trials", Json);

        first.Selection!.CountedPriorTrials.Should().Be(0);
        second.Selection!.CountedPriorTrials.Should().Be(2);
        second.Selection.PriorTrials.Should().Be(2);
        single.StatusCode.Should().Be(HttpStatusCode.OK);
        summary!.Readable.Should().BeTrue();
        summary.DistinctTrials.Should().Be(5, "the single run repeats the first sweep's first combination");
        summary.Notes.Should().NotBeEmpty();
    }

    [Fact]
    public async Task UncountedSweep_WritesNoCount()
    {
        var window = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var saved = await SaveAsync(client, definition);

        var response = await client.PostAsJsonAsync(
            $"{Base}/sweep",
            new StrategyBuilderSweepRequest(window with { Definition = definition }, [new("entry_z", [definition.Parameters["entry_z"]])]), Json);
        var summary = await client.GetFromJsonAsync<StrategyBuilderTrialSummary>($"{Base}/definitions/{saved.DefinitionId}/research/trials", Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        summary!.DistinctTrials.Should().Be(0, "the study routes are declared to write nothing");
        Directory.Exists(Path.Combine(_dataRoot, "strategies", "builder-trials")).Should().BeFalse();
    }

    [Fact]
    public async Task UnsavedDefinition_IsNotFound_OnEveryCountedRoute()
    {
        var window = await PairWindowAsync();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        var sweep = new StrategyBuilderSweepRequest(window with { Definition = definition }, [new("entry_z", [definition.Parameters["entry_z"]])]);

        (await client.GetAsync($"{Base}/definitions/never-saved/research/trials")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync($"{Base}/definitions/never-saved/research/trials/sweep", sweep, Json)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync($"{Base}/definitions/never-saved/research/trials/backtest", window with { Definition = definition }, Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ViewOnlyCaller_CanReadTheCount_ButCannotAddToIt()
    {
        var window = await PairWindowAsync();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        StrategyBuilderSavedDefinition saved;
        await using (var manager = await CreateAppAsync(UserPermission.ManageStrategies))
            saved = await SaveAsync(manager.GetTestClient(), definition);
        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();
        var sweep = new StrategyBuilderSweepRequest(window with { Definition = definition }, [new("entry_z", [definition.Parameters["entry_z"]])]);

        (await client.GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/trials")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/trials/sweep", sweep, Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/trials/backtest", window with { Definition = definition }, Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetFromJsonAsync<StrategyBuilderTrialSummary>($"{Base}/definitions/{saved.DefinitionId}/research/trials", Json))!
            .DistinctTrials.Should().Be(0, "a refused request counts nothing");
    }

    [Fact]
    public async Task AnotherTenant_CannotReadOrAddToTheCount()
    {
        var window = await PairWindowAsync();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        StrategyBuilderSavedDefinition saved;
        await using (var owner = await CreateAppAsync(UserPermission.ManageStrategies))
        {
            saved = await SaveAsync(owner.GetTestClient(), definition);
            await SweepAsync(owner.GetTestClient(), saved.DefinitionId, definition, window, definition.Parameters["entry_z"]);
        }

        await using var other = await CreateAppAsync(UserPermission.ManageStrategies, tenant: "another-tenant");
        var client = other.GetTestClient();
        var sweep = new StrategyBuilderSweepRequest(window with { Definition = definition }, [new("entry_z", [definition.Parameters["entry_z"] + 5d])]);

        (await client.GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/trials")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync($"{Base}/definitions/{saved.DefinitionId}/research/trials/sweep", sweep, Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using var owner2 = await CreateAppAsync(UserPermission.ManageStrategies);
        (await owner2.GetTestClient().GetFromJsonAsync<StrategyBuilderTrialSummary>($"{Base}/definitions/{saved.DefinitionId}/research/trials", Json))!
            .DistinctTrials.Should().Be(1);
    }

    [Fact]
    public async Task CountedSweep_IsKept_AndCanBeListedAndReopenedByAViewer()
    {
        var window = await PairWindowAsync();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        StrategyBuilderSavedDefinition saved;
        StrategyBuilderSweepResponse first, second;
        var entry = definition.Parameters["entry_z"];
        await using (var manager = await CreateAppAsync(UserPermission.ManageStrategies))
        {
            saved = await SaveAsync(manager.GetTestClient(), definition);
            first = await SweepAsync(manager.GetTestClient(), saved.DefinitionId, definition, window, entry, entry + 1d);
            second = await SweepAsync(manager.GetTestClient(), saved.DefinitionId, definition, window, entry + 2d);
        }

        await using var app = await CreateAppAsync(UserPermission.ViewStrategies);
        var client = app.GetTestClient();
        var list = await client.GetFromJsonAsync<StrategyBuilderSweepExperimentList>($"{Base}/definitions/{saved.DefinitionId}/research/sweeps", Json);
        var reopened = await client.GetFromJsonAsync<StrategyBuilderSweepExperiment>(
            $"{Base}/definitions/{saved.DefinitionId}/research/sweeps/{first.ExperimentId}", Json);

        first.ExperimentId.Should().NotBeNullOrWhiteSpace();
        list!.DefinitionId.Should().Be(saved.DefinitionId);
        list.Unreadable.Should().Be(0);
        list.Experiments.Select(experiment => experiment.ExperimentId).Should().BeEquivalentTo([first.ExperimentId, second.ExperimentId]);
        reopened!.ExperimentId.Should().Be(first.ExperimentId);
        reopened.Objective.Should().Be(StrategyBuilderObjective.ClosedTradePnl);
        reopened.Runs.Select(run => run.Parameters["entry_z"]).Should().Equal(entry, entry + 1d);
        reopened.Runs.Select(run => run.Objective).Should().Equal(first.Runs!.Select(run => run.Objective));
        reopened.Selection!.Trials.Should().Be(first.Selection!.Trials);
        reopened.DatasetIdentity.Should().Be(StrategyBuilderSweepExperiment.UnpinnedDataset);
        reopened.Trials.CombinationsCounted.Should().Be(2);
    }

    [Fact]
    public async Task KeptSweeps_AreNotFound_ForAnUnknownSweepAnUnsavedDefinitionOrAnotherTenant()
    {
        var window = await PairWindowAsync();
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        StrategyBuilderSavedDefinition saved;
        StrategyBuilderSweepResponse sweep;
        await using (var owner = await CreateAppAsync(UserPermission.ManageStrategies))
        {
            saved = await SaveAsync(owner.GetTestClient(), definition);
            sweep = await SweepAsync(owner.GetTestClient(), saved.DefinitionId, definition, window, definition.Parameters["entry_z"]);
            (await owner.GetTestClient().GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/sweeps/20260101000000000-deadbeef"))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await owner.GetTestClient().GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/sweeps/not-an-id"))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await owner.GetTestClient().GetAsync($"{Base}/definitions/never-saved/research/sweeps")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await using var other = await CreateAppAsync(UserPermission.ManageStrategies, tenant: "another-tenant");
        (await other.GetTestClient().GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/sweeps")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.GetTestClient().GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/sweeps/{sweep.ExperimentId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task KeptSweepRoutes_AnswerNotImplemented_WhenSweepsAreNotKept()
    {
        var definition = StrategyDefinitionExamples.PreferredPairRotation();
        await using var app = await CreateAppAsync(UserPermission.ManageStrategies, keepSweeps: false);
        var client = app.GetTestClient();
        var saved = await SaveAsync(client, definition);

        (await client.GetAsync($"{Base}/definitions/{saved.DefinitionId}/research/sweeps")).StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    private static async Task<StrategyBuilderSweepResponse> SweepAsync(
        HttpClient client, string definitionId, StrategyDefinition definition, StrategyBuilderBacktestRequest window, params double[] entries)
    {
        var response = await client.PostAsJsonAsync(
            $"{Base}/definitions/{definitionId}/research/trials/sweep",
            new StrategyBuilderSweepRequest(window with { Definition = definition }, [new("entry_z", entries)], StrategyBuilderObjective.ClosedTradePnl),
            Json);
        var body = await response.Content.ReadFromJsonAsync<StrategyBuilderSweepResponse>(Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body?.Error);
        body!.Runs.Should().OnlyContain(run => run.Summary != null);
        return body;
    }

    private static async Task<StrategyBuilderSavedDefinition> SaveAsync(HttpClient client, StrategyDefinition definition)
    {
        var response = await client.PostAsJsonAsync($"{Base}/definitions", new StrategyBuilderSaveRequest(definition, null, null), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<StrategyBuilderSaveResponse>(Json))!.Saved;
    }

    /// <summary>Imports the preferred pair once and returns the window to research it over.</summary>
    private async Task<StrategyBuilderBacktestRequest> PairWindowAsync()
    {
        var sessions = new List<DateOnly>();
        for (var day = new DateOnly(2016, 1, 4); sessions.Count < 70; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                sessions.Add(day);
        }

        await ImportAsync("PCG-PA", sessions, i => i == 50 ? 21.00m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3));
        await ImportAsync("PCG-PB", sessions, _ => 23m);
        return new StrategyBuilderBacktestRequest(null, sessions[0], sessions[^1], InitialCash: 25_000m);
    }

    private async Task ImportAsync(string symbol, IReadOnlyList<DateOnly> sessions, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < sessions.Count; i++)
        {
            var price = Math.Round(close(i), 2);
            csv.Append(CultureInfo.InvariantCulture, $"{sessions[i]:yyyy-MM-dd},{price},{price + 0.10m},{price - 0.10m},{price},5000\n");
        }

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, string tenant = "builder-test-tenant", bool keepSweeps = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new StrategyDefinitionStore(_dataRoot));
        builder.Services.AddSingleton(new StrategyBuilderDividendStore(_dataRoot));
        builder.Services.AddSingleton(sp => new StrategyBuilderBacktestService(
            _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())),
            _dataRoot,
            new StrategyBuilderReferenceService(null),
            sp.GetRequiredService<StrategyBuilderDividendStore>()));
        builder.Services.AddSingleton(sp => new StrategyBuilderResearchService(sp.GetRequiredService<StrategyBuilderBacktestService>()));
        builder.Services.AddSingleton(new StrategyBuilderTrialLedger(_dataRoot));
        builder.Services.AddSingleton(sp => new StrategyBuilderTrialService(
            sp.GetRequiredService<StrategyDefinitionStore>(),
            sp.GetRequiredService<StrategyBuilderTrialLedger>(),
            sp.GetRequiredService<StrategyBuilderBacktestService>(),
            sp.GetRequiredService<StrategyBuilderResearchService>(),
            keepSweeps ? new StrategyBuilderSweepExperimentStore(_dataRoot) : null));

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
}
