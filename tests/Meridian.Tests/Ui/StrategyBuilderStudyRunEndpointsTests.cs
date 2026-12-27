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
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;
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
/// Background walk-forward studies over HTTP: start with one client and read the result with
/// another; the permission, tenant and company boundaries; and the same tenant context accessor the
/// workstation host uses, which has no request to read while the worker runs.
/// </summary>
public sealed class StrategyBuilderStudyRunEndpointsTests : IAsyncLifetime
{
    private const string Runs = "/api/workstation/strategy/builder/study-runs";
    private static readonly DateOnly Start = new(2021, 3, 1);
    private static readonly StrategyBuilderJsonContext Wire = StrategyBuilderJsonContext.Default;

    private readonly string _dataRoot = Directory.CreateTempSubdirectory("meridian-study-run-endpoints-").FullName;
    private readonly ManualResetEventSlim _hold = new(true);
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private WebApplication _app = null!;

    private CancellationToken Ct => _timeout.Token;

    public async Task InitializeAsync()
    {
        await ImportWeeksAsync();
        _app = await CreateAppAsync();
        while (!_app.Services.GetRequiredService<StrategyBuilderStudyRunService>().AcceptingRuns)
            await Task.Delay(20, Ct);
    }

    public async Task DisposeAsync()
    {
        _hold.Set();
        await _app.DisposeAsync();
        _timeout.Dispose();
        Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task StartedByOneClient_IsReadByAnother_AndViewersCannotChangeIt()
    {
        var response = await StartAsync(Client(), Study());
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var run = await ReadAsync(response, Wire.StrategyBuilderStudyRunSummary);
        run.SubmittedBy.Should().Be("strategy-operator");

        var viewer = Client(UserPermission.ViewStrategies);
        await UntilAsync(viewer, run.RunId, StrategyBuilderStudyRunStatus.Completed);
        var result = await ReadAsync(await viewer.GetAsync($"{Runs}/{run.RunId}/result", Ct), Wire.StrategyBuilderWalkForwardResponse);
        result.Windows.Should().HaveCount(2);
        var inline = await Client().PostAsync("/api/workstation/strategy/builder/walk-forward", Body(Study(), Wire.StrategyBuilderWalkForwardRequest), Ct);
        (await viewer.GetStringAsync($"{Runs}/{run.RunId}/result", Ct)).Should().Be(await inline.Content.ReadAsStringAsync(Ct));

        (await StartAsync(viewer, Study())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync($"{Runs}/{run.RunId}/cancel", null, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Client(UserPermission.None).GetAsync(Runs, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("tenant-b", "company-a")]
    [InlineData("tenant-a", "company-b")]
    public async Task AnotherTenantOrCompany_FindsNothing(string tenant, string company)
    {
        _hold.Reset();
        var run = await ReadAsync(await StartAsync(Client(), Study()), Wire.StrategyBuilderStudyRunSummary);
        var other = Client(tenant: tenant, company: company);

        (await ReadAsync(await other.GetAsync(Runs, Ct), Wire.StrategyBuilderStudyRunList)).Runs.Should().BeEmpty();
        (await other.GetAsync($"{Runs}/{run.RunId}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.GetAsync($"{Runs}/{run.RunId}/result", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.PostAsync($"{Runs}/{run.RunId}/cancel", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        _hold.Set();
        await UntilAsync(Client(), run.RunId, StrategyBuilderStudyRunStatus.Completed);
    }

    [Fact]
    public async Task ResultBeforeCompletion_IsAConflictThatNamesTheState_AndCancelStopsIt()
    {
        _hold.Reset();
        var client = Client();
        var id = Guid.NewGuid();
        var run = await ReadAsync(await StartAsync(client, Study(), id), Wire.StrategyBuilderStudyRunSummary);
        await UntilAsync(client, run.RunId, StrategyBuilderStudyRunStatus.Running);

        var early = await client.GetAsync($"{Runs}/{run.RunId}/result", Ct);
        early.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await early.Content.ReadAsStringAsync(Ct)).Should().Contain("Running");
        (await StartAsync(client, Study() with { EmbargoDays = 1 }, id)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StartAsync(client, Study(), id)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        (await client.PostAsync($"{Runs}/{run.RunId}/cancel", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        _hold.Set();
        await UntilAsync(client, run.RunId, StrategyBuilderStudyRunStatus.Cancelled);
        (await client.GetAsync($"{Runs}/{run.RunId}/result", Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadAsync(await client.GetAsync(Runs, Ct), Wire.StrategyBuilderStudyRunList)).Runs.Should().ContainSingle();
    }

    [Fact]
    public async Task InvalidStudy_IsRefusedLikeTheStudyOnThePage_AndLeavesNoRecord()
    {
        var client = Client();
        var invalid = Study() with { TrainingDays = 400 };

        var refused = await StartAsync(client, invalid);
        var inline = await client.PostAsync("/api/workstation/strategy/builder/walk-forward", Body(invalid, Wire.StrategyBuilderWalkForwardRequest), Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Be(await inline.Content.ReadAsStringAsync(Ct));
        (await ReadAsync(await client.GetAsync(Runs, Ct), Wire.StrategyBuilderStudyRunList)).Runs.Should().BeEmpty();
        (await StartAsync(client, Study(), Guid.Empty)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TamperedResult_IsAnError_NeverAnEmptyResult()
    {
        var client = Client();
        var run = await ReadAsync(await StartAsync(client, Study()), Wire.StrategyBuilderStudyRunSummary);
        await UntilAsync(client, run.RunId, StrategyBuilderStudyRunStatus.Completed);
        await File.WriteAllTextAsync(Directory.GetFiles(_dataRoot, $"{run.RunId}.result.json", SearchOption.AllDirectories).Single(), "{}", Ct);

        var response = await client.GetAsync($"{Runs}/{run.RunId}/result", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("does not match what was saved");
        (await ReadAsync(await client.GetAsync(Runs, Ct), Wire.StrategyBuilderStudyRunList)).Runs.Should().ContainSingle("the list does not open results");
    }

    [Fact]
    public async Task WorkerReadsRetainedEconomicData_AsTheSubmittingCompany_AndNeverAsTheOneBefore()
    {
        var receipt = (await _app.Services.GetRequiredService<FileFredEconomicDatasetStore>()
            .RetainAsync("tenant-a", "company-a", "researcher", Rates(), Binding, Ct)).ReceiptSha256;
        var owner = Client();
        var other = Client(tenant: "tenant-b", company: "company-b");

        var first = await ReadAsync(await StartAsync(owner, Study(receipt)), Wire.StrategyBuilderStudyRunSummary);
        var second = await ReadAsync(await StartAsync(other, Study(receipt)), Wire.StrategyBuilderStudyRunSummary);
        var third = await ReadAsync(await StartAsync(owner, Study(receipt)), Wire.StrategyBuilderStudyRunSummary);

        await UntilAsync(owner, third.RunId, StrategyBuilderStudyRunStatus.Completed);
        await UntilAsync(owner, first.RunId, StrategyBuilderStudyRunStatus.Completed);
        (await UntilAsync(other, second.RunId, StrategyBuilderStudyRunStatus.Failed)).Message.Should().Contain("not available in this scope");
    }

    private static readonly FredEconomicConnectorBinding Binding =
        new("connection-" + new string('a', 24), "runtime-" + new string('b', 24), "Production");

    private static FredEconomicDataset Rates()
    {
        var from = new DateOnly(2021, 1, 1);
        var through = new DateOnly(2021, 3, 31);
        const string raw = "{\"value\":\"5.5\"}";
        var evidence = new FredEconomicEvidence(raw, Sha256Digest.ComputeUtf8(raw));
        return new(new("DFF", from, through, FredEconomicAcquisitionMode.AllVintages, through),
            new DateTimeOffset(2021, 4, 1, 0, 0, 0, TimeSpan.Zero),
            [new(new(2021, 2, 1), through, 1, "Percent", "Monthly", "Not Seasonally Adjusted",
                [new(new(2021, 1, 31), new(2021, 2, 1), through, "5.5", 5.5m)], evidence, [evidence])]);
    }

    private static StrategyBuilderWalkForwardRequest Study(string? receipt = null) => new(
        new StrategyBuilderBacktestRequest(
            new StrategyDefinition
            {
                Name = "Buy the weekly dip",
                Instruments = [new() { Alias = "X", Symbol = "DIP" }],
                Parameters = new Dictionary<string, double> { ["threshold"] = 70 },
                Series = receipt is null ? [] : [new() { Name = "macro", EconomicInput = new(receipt, "Percent", 90) }],
                Rules =
                [
                    new()
                    {
                        Name = "dip",
                        Entry = "X.close < threshold",
                        Notional = "0.5 * portfolio_value",
                        Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                        Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
                    }
                ]
            },
            Start, new DateOnly(2021, 3, 21), CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly),
        [new("threshold", [70, 95])], TrainingDays: 7, TestDays: 7);

    private Task<HttpResponseMessage> StartAsync(HttpClient client, StrategyBuilderWalkForwardRequest study, Guid? id = null) =>
        client.PostAsync(Runs, Body(new StrategyBuilderStudyRunStart(id ?? Guid.NewGuid(), study), Wire.StrategyBuilderStudyRunStart), Ct);

    private async Task<StrategyBuilderStudyRunSummary> UntilAsync(HttpClient client, string runId, StrategyBuilderStudyRunStatus status)
    {
        while (true)
        {
            var run = (await ReadAsync(await client.GetAsync($"{Runs}/{runId}", Ct), Wire.StrategyBuilderStudyRunDetail)).Run;
            if (run.Status == status)
                return run;
            if (run.Status is not (StrategyBuilderStudyRunStatus.Queued or StrategyBuilderStudyRunStatus.Running))
                run.Status.Should().Be(status, run.Message);
            await Task.Delay(25, Ct);
        }
    }

    private static StringContent Body<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        new(JsonSerializer.Serialize(value, type), Encoding.UTF8, "application/json");

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonSerializer.Deserialize(body, type)!;
    }

    private HttpClient Client(
        UserPermission permissions = UserPermission.ManageStrategies, string tenant = "tenant-a", string company = "company-a")
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Permissions", ((long)permissions).ToString(CultureInfo.InvariantCulture));
        client.DefaultRequestHeaders.Add("X-Test-Tenant", tenant);
        client.DefaultRequestHeaders.Add("X-Test-Company", company);
        return client;
    }

    private async Task<WebApplication> CreateAppAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IWorkstationTenantContextAccessor, HttpContextWorkstationTenantContextAccessor>();
        builder.Services.AddSingleton<Func<BacktestRequest, BacktestEngine>>(_ =>
        {
            _hold.Wait();
            return new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions { RootPath = _dataRoot }));
        });
        // The registration the workstation host uses, with the same scope resolver.
        builder.Services.AddMeridianStrategyBuilder(_ => _dataRoot, sp =>
            sp.GetRequiredService<IWorkstationTenantContextAccessor>().TryGetCurrent(out var scope)
                && !string.IsNullOrWhiteSpace(scope.TenantId) && !string.IsNullOrWhiteSpace(scope.CompanyId)
                ? (scope.TenantId, scope.CompanyId) : null)
            .AddMeridianStrategyBuilderStudyRuns();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            string Header(string name) => context.Request.Headers[name].ToString();
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "strategy-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] =
                (UserPermission)Enum.ToObject(typeof(UserPermission), long.Parse(Header("X-Test-Permissions"), CultureInfo.InvariantCulture));
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Header("X-Test-Company");
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Header("X-Test-Tenant");
            await next();
        });
        app.MapWorkstationEndpoints(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        });
        await app.StartAsync(Ct);
        return app;
    }

    private async Task ImportWeeksAsync()
    {
        decimal[] exits = [101, 102, 99];
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var day = 0; day < exits.Length * 5; day++)
        {
            var price = (day % 5) switch { 0 => 80m, 1 => 100m, _ => exits[day / 5] };
            csv.Append(CultureInfo.InvariantCulture, $"{Start.AddDays(day / 5 * 7 + day % 5):yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
        }

        var path = Path.Combine(_dataRoot, "DIP.csv");
        await File.WriteAllTextAsync(path, csv.ToString(), Ct);
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, "DIP", priceBasis: HistoricalPriceBasis.Raw, ct: Ct);
        File.Delete(path);
    }
}
