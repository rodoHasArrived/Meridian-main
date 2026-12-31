using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Storage;
using Meridian.Storage.Operations;
using Meridian.Storage.Services;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Meridian.Tests.TestSupport.ResearchExecutionFixture;

namespace Meridian.Tests.Strategies;

/// <summary>Each test has its own disk and real Builder registrations, with no live host or gateway.</summary>
public sealed partial class ResearchProjectTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-projects-").FullName;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));
    private readonly ManualResetEventSlim _allowEngine = new(true);
    private ServiceProvider _provider = null!;
    private bool _started;
    private CancellationToken Ct => _timeout.Token;
    private ResearchProjectService Projects => _provider.GetRequiredService<ResearchProjectService>();
    private StrategyBuilderStudyRunService Worker => _provider.GetRequiredService<StrategyBuilderStudyRunService>();
    private StrategyDefinitionStore Definitions => _provider.GetRequiredService<StrategyDefinitionStore>();
    private StrategyBuilderEvidenceStore Evidence => _provider.GetRequiredService<StrategyBuilderEvidenceStore>();
    private StrategyBuilderSavedDefinition _saved = null!;
    private ResearchProject _project = null!;

    private ServiceProvider OpenStore()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IStrategyRepository>(new StrategyRunStore(new FileOperationalCaseHistoryStore(_root)));
        services.AddSingleton<Func<BacktestRequest, BacktestEngine>>(_ =>
        {
            _allowEngine.Wait(Ct);
            return new BacktestEngine(NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(_root, new StorageOptions { RootPath = _root }));
        });
        services.AddMeridianStrategyBuilder(_ => _root);
        return services.BuildServiceProvider();
    }

    public async Task InitializeAsync()
    {
        _provider = OpenStore();
        _saved = await SaveAsync(Definitions, Owner, Ct);
        _project = await Projects.CreateProjectAsync(Owner, Actor, Input(), Ct);
    }

    public async Task DisposeAsync()
    {
        _allowEngine.Set();
        if (_started)
            await Worker.StopAsync(CancellationToken.None);
        await _provider.DisposeAsync();
        _timeout.Dispose();
        _allowEngine.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private async Task StartWorkerAsync()
    {
        await Worker.StartAsync(Ct);
        _started = true;
        while (!Worker.AcceptingRuns)
            await Task.Delay(20, Ct);
    }

    private ResearchProjectInput Input(string name = Name) =>
        new(name, "Three synthetic weeks", "A Monday dip reverses.", ["Dips", "weekly"], [_saved.DefinitionId]);

    private Task<ResearchExperiment> ConfigureAsync(ResearchExperimentCreate? request = null) =>
        Projects.CreateExperimentAsync(Owner, Actor, _project.ProjectId, request ?? Configuration(_saved), Ct);

    private static async Task RefusedAsync(Func<Task> action, ResearchErrorCode code)
    {
        var failure = await Assert.ThrowsAsync<ResearchException>(action);
        failure.Error.Code.Should().Be(code, failure.Message);
    }

    [Fact]
    public async Task Reopen_PreservesTheBaselineBranchAndOriginalRevision_AfterStrategyAndProjectChanges()
    {
        var baseline = await ConfigureAsync();
        var child = await ConfigureAsync(Branch(baseline));
        var updated = await Projects.UpdateProjectAsync(Owner, "reviewer", _project.ProjectId, new(1, Input("Revised"), baseline.ExperimentId), Ct);
        var changed = await SaveAsync(Definitions, Owner, Ct, _saved, 70);
        changed.Revision.Should().NotBe(_saved.Revision);

        await using var reopened = OpenStore();
        var projects = reopened.GetRequiredService<ResearchProjectService>();
        var loaded = await projects.GetProjectAsync(Owner, _project.ProjectId, Ct);
        loaded.Should().BeEquivalentTo(updated);
        loaded.Owner.Should().Be(Actor);
        loaded.UpdatedBy.Should().Be("reviewer");
        loaded.Revision.Should().Be(2);
        loaded.BaselineExperimentId.Should().Be(baseline.ExperimentId);
        var branch = await projects.GetExperimentAsync(Owner, loaded.ProjectId, child.ExperimentId, Ct);
        branch.Should().BeEquivalentTo(child);
        branch.ParentExperimentId.Should().Be(baseline.ExperimentId);
        branch.ProjectRevision.Should().Be(1);
        (await projects.GetProjectRevisionAsync(Owner, loaded.ProjectId, branch.ProjectRevision, Ct)).Should().BeEquivalentTo(_project);
        branch.DefinitionRevision.Should().Be(_saved.Revision);
        branch.Parameters["threshold"].Should().Be(70);
        baseline.Parameters["threshold"].Should().Be(95);
        branch.Universe.Should().Equal(Symbol);
        branch.StrategyArtifactId.Should().Be(ResearchOnly(_saved, Owner).ComputeId());
        branch.Assumptions.Should().BeEquivalentTo(Historical() with { UseStoredDividends = false });
        branch.Currency.Should().Be("USD");
        branch.PriceBasis.Should().Be("AsStored");
        branch.Calendar.Should().NotBeNullOrEmpty();
        branch.EngineVersion.Should().NotBeNullOrEmpty();
        branch.Dataset.Status.Should().Be(ResearchDatasetStatus.Mutable);
        var first = await projects.ListExperimentsAsync(Owner, loaded.ProjectId, limit: 1, ct: Ct);
        first.NextOffset.Should().Be(1);
        var last = await projects.ListExperimentsAsync(Owner, loaded.ProjectId, first.NextOffset!.Value, 1, Ct);
        last.NextOffset.Should().BeNull();
        first.Items.Concat(last.Items).Select(x => x.ExperimentId).Should().BeEquivalentTo([child.ExperimentId, baseline.ExperimentId]);
        await RefusedAsync(() => ConfigureAsync(Configuration(_saved) with { ExpectedProjectRevision = 2 }), ResearchErrorCode.RevisionConflict);
    }

    [Fact]
    public async Task ConcurrentUpdatesAcrossStores_CommitExactlyOneRevision_ArchiveKeepsReadAccess()
    {
        await using var second = OpenStore();
        var other = second.GetRequiredService<ResearchProjectService>();
        var id = _project.ProjectId;
        var experiment = await ConfigureAsync();
        async Task<int> UpdateAsync(ResearchProjectService service, string actor)
        {
            try
            {
                return (await service.UpdateProjectAsync(Owner, actor, id, new(1, Input(actor)), Ct)).Revision;
            }
            catch (ResearchException ex) when (ex.Error.Code == ResearchErrorCode.RevisionConflict)
            {
                ex.Error.CurrentRevision.Should().Be(2);
                return -1;
            }
        }
        (await Task.WhenAll(UpdateAsync(Projects, "one"), UpdateAsync(other, "two"))).Should().BeEquivalentTo([2, -1]);
        await RefusedAsync(() => ConfigureAsync(), ResearchErrorCode.RevisionConflict);
        await RefusedAsync(() => other.ArchiveProjectAsync(Owner, Actor, id, new(1), Ct), ResearchErrorCode.RevisionConflict);
        var archived = await other.ArchiveProjectAsync(Owner, Actor, id, new(2), Ct);
        archived.Revision.Should().Be(3);
        archived.Archived.Should().BeTrue();
        (await Projects.ListProjectsAsync(Owner, ct: Ct)).Items.Should().BeEmpty();
        (await Projects.ListProjectsAsync(Owner, includeArchived: true, ct: Ct)).Items.Should().ContainSingle();
        (await Projects.GetExperimentAsync(Owner, id, experiment.ExperimentId, Ct)).Should().BeEquivalentTo(experiment);
        await RefusedAsync(() => Projects.UpdateProjectAsync(Owner, Actor, id, new(3, Input()), Ct), ResearchErrorCode.Archived);
        await RefusedAsync(() => ConfigureAsync(Configuration(_saved) with { ExpectedProjectRevision = 3 }), ResearchErrorCode.Archived);
        await StartWorkerAsync();
        await RefusedAsync(() => SubmitAsync(experiment), ResearchErrorCode.Archived);
    }

    [Fact]
    public async Task SameLabelsInAnotherScopeOrProject_CannotSupplyAReferenceOrBaseline()
    {
        var experiment = await ConfigureAsync();
        await RefusedAsync(() => Projects.CreateProjectAsync(Peer, Actor, Input(), Ct), ResearchErrorCode.NotFound);
        var second = await SaveAsync(Definitions, Peer, Ct);
        second.DefinitionId.Should().Be(_saved.DefinitionId);
        second.Revision.Should().Be(_saved.Revision);
        ResearchOnly(second, Peer).ComputeId().Should().NotBe(experiment.StrategyArtifactId);
        var peer = await Projects.CreateProjectAsync(Peer, Actor, Input(), Ct);
        var another = await Projects.CreateProjectAsync(Owner, Actor, Input(), Ct);
        (await Projects.ListProjectsAsync(Peer, ct: Ct)).Items.Should().ContainSingle().Which.ProjectId.Should().Be(peer.ProjectId);
        await RefusedAsync(() => Projects.GetProjectAsync(Peer, _project.ProjectId, Ct), ResearchErrorCode.NotFound);
        await RefusedAsync(() => Projects.GetExperimentAsync(Peer, peer.ProjectId, experiment.ExperimentId, Ct), ResearchErrorCode.NotFound);
        await RefusedAsync(() => Projects.CreateExperimentAsync(Owner, Actor, another.ProjectId, Branch(experiment), Ct), ResearchErrorCode.NotFound);
        await RefusedAsync(() => Projects.UpdateProjectAsync(Owner, Actor, another.ProjectId, new(1, Input(), experiment.ExperimentId), Ct), ResearchErrorCode.NotFound);
        await RefusedAsync(() => Projects.UpdateProjectAsync(Owner, Actor, _project.ProjectId, new(1, new(Name), experiment.ExperimentId), Ct), ResearchErrorCode.InvalidRequest);
        await RefusedAsync(() => Projects.GetProjectAsync(Owner, "../fund-two", Ct), ResearchErrorCode.NotFound);
        await RefusedAsync(() => Projects.ListProjectsAsync(Owner, limit: 101, ct: Ct), ResearchErrorCode.InvalidRequest);
        await RefusedAsync(() => ConfigureAsync(Configuration(_saved) with { ParameterOverrides = new Dictionary<string, double> { ["undeclared"] = 1 } }),
            ResearchErrorCode.InvalidRequest);
        await RefusedAsync(() => ConfigureAsync(Configuration(_saved) with { Assumptions = Historical() with { Definition = Definition() } }),
            ResearchErrorCode.InvalidRequest);
        await RefusedAsync(() => ConfigureAsync(new(1, _saved.DefinitionId, _saved.Revision, SourceEvidenceId: StrategyBuilderEvidenceStore.NewId(AsOf))),
            ResearchErrorCode.NotFound);
    }

    [Fact]
    public async Task OlderExecutionArtifactsAndPromotions_StayDistinctFromResearchAndMissingEvidence()
    {
        var registry = _provider.GetRequiredService<StrategyArtifactRegistry>();
        var researchId = await registry.RetainAsync(ResearchOnly(_saved, Owner), Ct);
        var executableId = await registry.RetainAsync(Executable(), Ct);
        var stores = new StrategyArtifactRegistry(_root);
        (await stores.GetAsync(researchId, Ct))!.Route.Should().Be(StrategyAuthoringRoute.ComposedResearch);
        (await stores.GetAsync(executableId, Ct))!.Route.Should().Be(StrategyAuthoringRoute.Code);
        var promotions = new JsonlPromotionRecordStore(Path.Combine(_root, "promotions"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var promotion = MissingPromotionEvidence();
        await promotions.AppendAsync(promotion, Ct);
        (await promotions.LoadAllAsync(Ct)).Should().ContainSingle().Which.EvidenceReferences.Should().BeNull();
        var deferred = DeferredActivation().WithStrategyArtifact(executableId);
        var repo = _provider.GetRequiredService<IStrategyRepository>();
        await repo.RecordRunAsync(deferred, Ct);
        (await repo.GetRunByIdAsync(deferred.RunId, Ct))!.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.ActivationDeferred);
        var partial = PartiallyFilledOrder();
        partial.FilledQuantity.Should().BeGreaterThan(0).And.BeLessThan(partial.Quantity);
        ExpiredAuthorization().ExpiresAt.Should().BeBefore(AsOf);

        var experiment = await ConfigureAsync();
        var lineage = await Projects.GetLineageAsync(Owner, _project.ProjectId, experiment.ExperimentId, ct: Ct);
        lineage.ResearchArtifactId.Should().Be(researchId);
        lineage.PublishedRunId.Should().BeNull();
        lineage.ExecutableArtifactId.Should().BeNull();
        lineage.PaperDeploymentId.Should().BeNull();
        lineage.LiveDeploymentId.Should().BeNull();
    }
}
