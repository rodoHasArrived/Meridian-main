using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Meridian.Tests.TestSupport.ResearchExecutionFixture;

namespace Meridian.Tests.Ui;

/// <summary>The actual workstation endpoint group, permission filters, tenant resolver, worker and native engine.</summary>
public sealed class ResearchProjectEndpointsTests : IAsyncLifetime
{
    private const string Root = UiApiRoutes.WorkstationResearchProjects;
    private static readonly StrategyBuilderJsonContext Wire = StrategyBuilderJsonContext.Default;
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-research-http-").FullName;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));
    private CancellationToken Ct => _timeout.Token;
    private WebApplication _app = null!;
    private StrategyBuilderSavedDefinition _saved = null!;

    public async Task InitializeAsync()
    {
        await ImportAsync(_root, Ct);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IWorkstationTenantContextAccessor, HttpContextWorkstationTenantContextAccessor>();
        builder.Services.AddSingleton<Func<BacktestRequest, BacktestEngine>>(_ =>
            new BacktestEngine(NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(_root, new StorageOptions { RootPath = _root })));
        builder.Services.AddMeridianStrategyBuilder(_ => _root, sp =>
            sp.GetRequiredService<IWorkstationTenantContextAccessor>().TryGetCurrent(out var scope)
            && scope.TenantId is not null && scope.CompanyId is not null ? (scope.TenantId, scope.CompanyId) : null)
            .AddMeridianStrategyBuilderStudyRuns();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            string Header(string name) => context.Request.Headers[name].ToString();
            context.Items[LoginSessionMiddleware.CurrentUserKey] = Header("X-Actor");
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] =
                (UserPermission)Enum.ToObject(typeof(UserPermission), long.Parse(Header("X-Permissions"), CultureInfo.InvariantCulture));
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Header("X-Company");
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Header("X-Tenant");
            await next();
        });
        _app.MapWorkstationEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        });
        await _app.StartAsync(Ct);
        _saved = await SaveAsync(_app.Services.GetRequiredService<StrategyDefinitionStore>(), Owner, Ct);
        while (!_app.Services.GetRequiredService<StrategyBuilderStudyRunService>().AcceptingRuns)
            await Task.Delay(20, Ct);
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _timeout.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private HttpClient Client(UserPermission permission = UserPermission.ManageStrategies, ResearchScope? scope = null,
        string actor = Actor)
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Permissions", ((long)permission).ToString(CultureInfo.InvariantCulture));
        client.DefaultRequestHeaders.Add("X-Actor", actor);
        client.DefaultRequestHeaders.Add("X-Tenant", (scope ?? Owner).TenantId);
        client.DefaultRequestHeaders.Add("X-Company", (scope ?? Owner).CompanyId);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(expected, body);
        return JsonSerializer.Deserialize(body, type)!;
    }

    private async Task<(ResearchProject Project, ResearchExperiment Experiment)> CreateAsync(HttpClient client)
    {
        var project = await ReadAsync(await client.PostAsJsonAsync(Root, new ResearchProjectInput(Name, DefinitionIds: [_saved.DefinitionId]),
            Wire.ResearchProjectInput, Ct), Wire.ResearchProject, HttpStatusCode.Created);
        var experiment = await ReadAsync(await client.PostAsJsonAsync($"{Root}/{project.ProjectId}/experiments", Configuration(_saved),
            Wire.ResearchExperimentCreate, Ct), Wire.ResearchExperiment, HttpStatusCode.Created);
        return (project, experiment);
    }

    [Fact]
    public async Task Lifecycle_UsesTheCallerIdentityAndVersion_AndReturnsPersistedResultsToAViewer()
    {
        using var manager = Client();
        using var viewer = Client(UserPermission.ViewStrategies);
        var (project, experiment) = await CreateAsync(manager);
        project.Scope.Should().Be(Owner);
        project.Owner.Should().Be(Actor);
        experiment.CreatedBy.Should().Be(Actor);
        var path = $"{Root}/{project.ProjectId}";
        var configuration = $"{path}/experiments/{experiment.ExperimentId}";
        var update = new ResearchProjectUpdate(project.Revision, new(Name, Hypothesis: "Dips reverse.", DefinitionIds: [_saved.DefinitionId]),
            experiment.ExperimentId);
        using var editor = Client(actor: "second-analyst");
        var updated = await ReadAsync(await editor.PutAsJsonAsync(path, update, Wire.ResearchProjectUpdate, Ct), Wire.ResearchProject);
        updated.Owner.Should().Be(Actor);
        updated.UpdatedBy.Should().Be("second-analyst");
        updated.BaselineExperimentId.Should().Be(experiment.ExperimentId);
        var conflict = await ReadAsync(await manager.PutAsJsonAsync(path, update, Wire.ResearchProjectUpdate, Ct),
            Wire.ResearchError, HttpStatusCode.Conflict);
        conflict.Code.Should().Be(ResearchErrorCode.RevisionConflict);
        conflict.CurrentRevision.Should().Be(updated.Revision);
        (await ReadAsync(await viewer.GetAsync(path, Ct), Wire.ResearchProject)).Should().BeEquivalentTo(updated);
        (await ReadAsync(await viewer.GetAsync($"{path}?revision={experiment.ProjectRevision}", Ct), Wire.ResearchProject))
            .Should().BeEquivalentTo(project);
        (await viewer.GetAsync(path + "?revision=3", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await viewer.GetAsync(path + "?revision=0", Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(await viewer.GetAsync(path + "/experiments?limit=1", Ct), Wire.ResearchExperimentPage))
            .Items.Should().ContainSingle();
        (await ReadAsync(await viewer.GetAsync(configuration, Ct), Wire.ResearchExperiment)).Should().BeEquivalentTo(experiment);

        var submission = new ResearchSubmission(Submission, ResearchAttemptKind.Backtest);
        var accepted = await ReadAsync(await manager.PostAsJsonAsync(configuration + "/attempts", submission, Wire.ResearchSubmission, Ct),
            Wire.ResearchAttempt, HttpStatusCode.Accepted);
        accepted.SubmittedBy.Should().Be(Actor);
        var url = $"{configuration}/attempts/{accepted.AttemptId}";
        ResearchAttempt attempt;
        do
        {
            await Task.Delay(25, Ct);
            attempt = await ReadAsync(await viewer.GetAsync(url, Ct), Wire.ResearchAttempt);
        }
        while (attempt.Status is StrategyBuilderStudyRunStatus.Queued or StrategyBuilderStudyRunStatus.Running);
        attempt.Status.Should().Be(StrategyBuilderStudyRunStatus.Completed, attempt.Failure);
        (await ReadAsync(await viewer.GetAsync(configuration + "/attempts", Ct), Wire.ResearchAttemptPage))
            .Items.Should().ContainSingle().Which.ResultId.Should().Be(attempt.ResultId);
        var lineage = await ReadAsync(await viewer.GetAsync($"{configuration}/lineage?attemptId={accepted.AttemptId}", Ct), Wire.ResearchLineage);
        var result = await ReadAsync(await viewer.GetAsync(url + "/result", Ct), Wire.ResearchHistoricalResult);
        result.ResultId.Should().Be(lineage.ResultId);
        lineage.ExecutableArtifactId.Should().BeNull();
        (await ReadAsync(await manager.PostAsync(url + "/cancel", null, Ct), Wire.ResearchAttempt)).Should().Be(attempt);

        var archive = new ResearchProjectArchive(updated.Revision);
        (await ReadAsync(await manager.PostAsJsonAsync(path + "/archive", archive, Wire.ResearchProjectArchive, Ct), Wire.ResearchProject))
            .Archived.Should().BeTrue();
        (await ReadAsync(await viewer.GetAsync(Root, Ct), Wire.ResearchProjectPage)).Items.Should().BeEmpty();
        (await ReadAsync(await viewer.GetAsync(Root + "?includeArchived=true", Ct), Wire.ResearchProjectPage)).Items.Should().ContainSingle();
        (await ReadAsync(await manager.PostAsJsonAsync(configuration + "/attempts", submission, Wire.ResearchSubmission, Ct),
            Wire.ResearchAttempt, HttpStatusCode.Accepted)).Should().Be(attempt);
        var archived = await ReadAsync(await manager.PostAsJsonAsync(configuration + "/attempts",
            submission with { SubmissionId = Guid.NewGuid() }, Wire.ResearchSubmission, Ct), Wire.ResearchError, HttpStatusCode.Conflict);
        archived.Code.Should().Be(ResearchErrorCode.Archived);
    }

    [Fact]
    public async Task EndpointFilters_RejectMissingScopeAndPermissions_AndHideAllForeignRecords()
    {
        using var manager = Client();
        var (project, experiment) = await CreateAsync(manager);
        var path = $"{Root}/{project.ProjectId}";
        var configuration = $"{path}/experiments/{experiment.ExperimentId}";
        var accepted = await ReadAsync(await manager.PostAsJsonAsync(configuration + "/attempts",
            new ResearchSubmission(Submission, ResearchAttemptKind.Backtest), Wire.ResearchSubmission, Ct),
            Wire.ResearchAttempt, HttpStatusCode.Accepted);
        var attempt = $"{configuration}/attempts/{accepted.AttemptId}";
        using var viewer = Client(UserPermission.ViewStrategies);
        foreach (var target in new[] { Root, path + "/archive", path + "/experiments", configuration + "/attempts", attempt + "/cancel" })
            (await viewer.PostAsync(target, Json("{}"), Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PutAsync(path, Json("{}"), Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Client(UserPermission.None).GetAsync(Root, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Client(scope: Owner with { CompanyId = "" }).GetAsync(Root, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        foreach (var scope in new[] { Peer, Owner with { TenantId = "other-tenant" } })
        {
            using var other = Client(scope: scope);
            (await ReadAsync(await other.GetAsync(Root, Ct), Wire.ResearchProjectPage)).Items.Should().BeEmpty();
            foreach (var target in new[] { path, configuration, configuration + "/lineage", configuration + "/attempts", attempt, attempt + "/result" })
                (await other.GetAsync(target, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await other.PostAsync(attempt + "/cancel", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task InvalidInput_IsATypedRefusal_AndLeavesNoAttemptOrSpoofedProject()
    {
        using var client = Client();
        foreach (var body in new[]
        {
            "null", "{}", "{\"name\":\" \"}", "{\"name\":\"X\",\"owner\":\"other\"}",
            "{\"name\":\"X\",\"tenantId\":\"other\"}", "{\"name\":\"one\",\"name\":\"two\"}"
        })
            (await ReadAsync(await client.PostAsync(Root, Json(body), Ct), Wire.ResearchError, HttpStatusCode.BadRequest))
                .Code.Should().Be(ResearchErrorCode.InvalidRequest);
        foreach (var query in new[] { "limit=0", "limit=101", "offset=-1", "limit=n/a", "includeArchived=1" })
            (await ReadAsync(await client.GetAsync(Root + "?" + query, Ct), Wire.ResearchError, HttpStatusCode.BadRequest))
                .Code.Should().Be(ResearchErrorCode.InvalidRequest);
        var oversized = Json(new string(' ', StrategyBuilderStudyRunStore.MaxRequestBytes + 1));
        (await ReadAsync(await client.PostAsync(Root, oversized, Ct), Wire.ResearchError, HttpStatusCode.RequestEntityTooLarge))
            .Code.Should().Be(ResearchErrorCode.InvalidRequest);
        (await ReadAsync(await client.GetAsync(Root, Ct), Wire.ResearchProjectPage)).Items.Should().BeEmpty();
        var (project, experiment) = await CreateAsync(client);
        var attempts = $"{Root}/{project.ProjectId}/experiments/{experiment.ExperimentId}/attempts";
        var missingKind = Json($"{{\"submissionId\":\"{Submission}\"}}");
        (await ReadAsync(await client.PostAsync(attempts, missingKind, Ct), Wire.ResearchError, HttpStatusCode.BadRequest))
            .Code.Should().Be(ResearchErrorCode.InvalidRequest);
        var duplicateKind = Json($"{{\"submissionId\":\"{Submission}\",\"kind\":\"Backtest\",\"kind\":\"RecordBacktest\"}}");
        (await ReadAsync(await client.PostAsync(attempts, duplicateKind, Ct), Wire.ResearchError, HttpStatusCode.BadRequest))
            .Code.Should().Be(ResearchErrorCode.InvalidRequest);
        (await ReadAsync(await client.GetAsync(attempts, Ct), Wire.ResearchAttemptPage)).Items.Should().BeEmpty();
    }
}
