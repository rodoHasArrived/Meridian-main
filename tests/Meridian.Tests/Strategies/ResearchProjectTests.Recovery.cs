using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Integrity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Meridian.Tests.TestSupport.ResearchExecutionFixture;
using Kind = Meridian.Backtesting.StrategyBuilder.ResearchAttemptKind;
using Status = Meridian.Backtesting.StrategyBuilder.StrategyBuilderStudyRunStatus;

namespace Meridian.Tests.Strategies;

public sealed partial class ResearchProjectTests
{
    private async Task<ResearchJob> StageAsync(ResearchExperiment experiment, bool running, Kind kind = Kind.Backtest,
        string? source = null)
    {
        var queued = await Projects.PrepareAsync(Owner, Actor, experiment.ProjectId, experiment.ExperimentId,
            new(Guid.NewGuid(), kind, source), Ct);
        await Projects.EnqueueAsync(queued, Ct);
        if (!running)
            return queued;
        var started = queued with
        {
            Attempt = queued.Attempt with { StartedAt = queued.Attempt.SubmittedAt, Status = Status.Running },
            ReservedRecordId = kind == Kind.RecordBacktest || queued.Attempt.SourceEvidenceId is not null
                ? StrategyBuilderEvidenceStore.NewId(AsOf) : null
        };
        await Projects.Store.WriteActiveAsync(started, replace: true, Ct);
        return started;
    }

    [Fact]
    public async Task OptionalMetadata_CanEvolveWithoutChangingAnExistingSubmissionFingerprint()
    {
        await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        var path = Directory.EnumerateFiles(_root, experiment.ExperimentId + ".json", SearchOption.AllDirectories).Single();
        var document = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!.AsObject();
        var payload = document["payload"]!.AsObject();
        payload.Remove("sourceOutcomeFingerprint");
        payload["optionalMetadata"] = "Preserve the stored representation";
        var hash = Sha256Digest.ComputeUtf8(payload.ToJsonString());
        document["contentHash"] = hash;
        await File.WriteAllTextAsync(path, document.ToJsonString(), Ct);

        var waiting = await StageAsync(experiment, running: false);
        waiting.ConfigurationHash.Should().Be(hash);
        await StartWorkerAsync();
        var completed = await UntilAsync(waiting.Attempt);
        (await SubmitAsync(experiment, submission: completed.SubmissionId)).Should().Be(completed);
        (await File.ReadAllTextAsync(path, Ct)).Should().Be(document.ToJsonString());

        payload["optionalMetadata"] = "Unverified change";
        await File.WriteAllTextAsync(path, document.ToJsonString(), Ct);
        await RefusedAsync(() => SubmitAsync(experiment, submission: completed.SubmissionId), ResearchErrorCode.IntegrityFailure);
        (await ResultAsync(completed)).ResultId.Should().Be(completed.ResultId);
    }

    [Fact]
    public async Task Restart_ResumesOnlyQueuedJobs_AndDoesNotInventAnEndTimeForInterruptedWork()
    {
        await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        var waiting = await StageAsync(experiment, running: false);
        var started = await StageAsync(experiment, running: true);
        var bad = await StageAsync(await ConfigureAsync(Branch(experiment)), running: false);
        await Projects.Store.IndexAttemptAsync(bad, Ct);
        var damaged = FileFor(bad.Attempt, "active");
        await File.WriteAllTextAsync(damaged, "{}", Ct);
        if (!OperatingSystem.IsWindows())
        {
            var scopeRoot = Directory.GetParent(Path.GetDirectoryName(damaged)!)!.Parent!.FullName;
            Directory.CreateSymbolicLink(Path.Combine(scopeRoot, "broken-scope"), Path.Combine(_root, Symbol));
            Directory.CreateSymbolicLink(Path.Combine(scopeRoot, Peer.Key), Path.GetDirectoryName(Path.GetDirectoryName(damaged))!);
            await RefusedAsync(() => Projects.ListProjectsAsync(Peer, ct: Ct), ResearchErrorCode.IntegrityFailure);
        }

        await StartWorkerAsync();

        var interrupted = await UntilAsync(started.Attempt, Status.Interrupted);
        interrupted.CompletedAt.Should().BeNull();
        interrupted.InterruptionNoticedAt.Should().NotBeNull();
        interrupted.ResultId.Should().BeNull();
        (await UntilAsync(waiting.Attempt)).ResultId.Should().NotBeNull();
        var page = await Projects.ListAttemptsAsync(Owner, experiment.ProjectId, experiment.ExperimentId, ct: Ct);
        page.Items.Select(item => item.AttemptId).Should().BeEquivalentTo([waiting.Attempt.AttemptId, started.Attempt.AttemptId]);
        await RefusedAsync(() => Worker.GetResearchAttemptAsync(Owner, bad.Attempt.ProjectId, bad.Attempt.ExperimentId,
            bad.Attempt.AttemptId, Ct), ResearchErrorCode.IntegrityFailure);
        (await File.ReadAllTextAsync(damaged, Ct)).Should().Be("{}");
        (await UntilAsync(await SubmitAsync(experiment, retry: interrupted.AttemptId))).RetryOfAttemptId.Should().Be(interrupted.AttemptId);
    }

    [Fact]
    public async Task Restart_FinalizesAnEmbeddedReceipt_AndRecoversACommittedEvidenceReferenceWithoutAnotherRun()
    {
        await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        var saved = await StageAsync(experiment, running: true);
        var result = await Projects.RunAsync(saved, _ => { }, Ct);
        result.Job.Attempt.Status.Should().Be(Status.Completed);
        await Projects.Store.FinishAsync(result, Ct);
        // Restore the exact state after the result rename and before the terminal receipt rename.
        File.Delete(FileFor(saved.Attempt, "attempts"));
        await Projects.Store.WriteActiveAsync(saved, replace: false, Ct);
        var partiallyRecorded = await StageAsync(experiment, running: true, Kind.RecordBacktest);
        var recorded = await Projects.RunAsync(partiallyRecorded, _ => { }, Ct);
        recorded.Job.Attempt.EvidenceId.Should().Be(partiallyRecorded.ReservedRecordId);
        var bytes = await File.ReadAllBytesAsync(FileFor(saved.Attempt, "results"), Ct);
        await _provider.DisposeAsync();
        _provider = OpenStore();

        await StartWorkerAsync();

        (await UntilAsync(saved.Attempt)).Should().Be(result.Job.Attempt);
        (await File.ReadAllBytesAsync(FileFor(saved.Attempt, "results"), Ct)).Should().Equal(bytes);
        var interrupted = await UntilAsync(partiallyRecorded.Attempt, Status.Interrupted);
        interrupted.EvidenceId.Should().Be(partiallyRecorded.ReservedRecordId);
        interrupted.ResultId.Should().BeNull();
        (await SubmitAsync(experiment, Kind.RecordBacktest, interrupted.SubmissionId)).Should().Be(interrupted);
        (await Evidence.ReadAsync(Owner.TenantId, Owner.CompanyId, _saved.DefinitionId, Ct)).Evidence.Should().ContainSingle();
        (await Projects.ListAttemptsAsync(Owner, experiment.ProjectId, experiment.ExperimentId, ct: Ct)).Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task InterruptedReproduction_WithOnlyAnOutcomeCheck_CannotAttestToTheObservedInputs()
    {
        var bars = await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        var originalJob = await StageAsync(experiment, running: true, Kind.RecordBacktest);
        var original = await Projects.RunAsync(originalJob, _ => { }, Ct);
        await Projects.Store.FinishAsync(original, Ct);
        File.Delete(bars);
        await ImportAsync(_root, Ct, volume: 2_000_000);
        var replay = await StageAsync(experiment, running: true, Kind.Reproduce, original.Job.Attempt.AttemptId);
        var interrupted = await Projects.RunAsync(replay, _ => { }, Ct);
        interrupted.Job.Attempt.Reproduction.Should().Be(ResearchReproductionStatus.Diverged);
        var check = (await Evidence.ReadAsync(Owner.TenantId, Owner.CompanyId, _saved.DefinitionId, Ct)).Checks.Single();
        check.Outcome.Should().Be(StrategyBuilderReproductionOutcome.Reproduced);

        // The evidence check is durable. The crash loses the project's richer, uncommitted comparison.
        await StartWorkerAsync();
        var recovered = await UntilAsync(replay.Attempt, Status.Interrupted);
        recovered.ReproductionCheckId.Should().Be(check.CheckId);
        recovered.Reproduction.Should().Be(ResearchReproductionStatus.Unavailable);
        recovered.ResultId.Should().BeNull();
        (await LineageAsync(recovered)).Reproduction.Should().Be(ResearchReproductionStatus.Unavailable);
    }

    [Fact]
    public async Task WalkForwardAndResearch_ShareOneQueueBudget_AndCancellationIsScoped()
    {
        await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        await StartWorkerAsync();
        _allowEngine.Reset();
        try
        {
            var running = await UntilAsync(await SubmitAsync(experiment), Status.Running);
            await using var observer = OpenStore();
            var otherHost = observer.GetRequiredService<StrategyBuilderStudyRunService>();
            (await otherHost.GetResearchAttemptAsync(Owner, running.ProjectId, running.ExperimentId, running.AttemptId, Ct))
                .Progress.Should().BeNull();
            await RefusedAsync(() => otherHost.SubmitResearchAsync(Owner, Actor, running.ProjectId, running.ExperimentId,
                new(Guid.NewGuid(), Kind.Backtest), Ct), ResearchErrorCode.WorkerUnavailable);
            var study = await Worker.SubmitAsync(Owner.TenantId, Owner.CompanyId, Actor, Guid.NewGuid(), Study(), Ct);
            study.Status.Should().Be(StrategyBuilderStudyRunSubmitStatus.Accepted);
            var queued = new List<ResearchAttempt>();
            for (var i = 0; i < StrategyBuilderStudyRunService.MaxOutstanding - 2; i++)
                queued.Add(await SubmitAsync(experiment));
            queued.Should().OnlyContain(x => x.Status == Status.Queued && x.Progress == null);
            var page = await Projects.ListAttemptsAsync(Owner, experiment.ProjectId, experiment.ExperimentId, ct: Ct);
            page.Items.Count(x => x.Status == Status.Queued).Should().Be(queued.Count);
            page.Items.Single(x => x.Status == Status.Running).AttemptId.Should().Be(running.AttemptId);
            await RefusedAsync(() => SubmitAsync(experiment), ResearchErrorCode.QueueFull);
            (await Worker.SubmitAsync(Owner.TenantId, Owner.CompanyId, Actor, Guid.NewGuid(), Study(), Ct)).Status
                .Should().Be(StrategyBuilderStudyRunSubmitStatus.QueueFull);
            var waiting = queued.First();
            (await SubmitAsync(experiment, submission: waiting.SubmissionId)).AttemptId.Should().Be(waiting.AttemptId);
            await RefusedAsync(() => Worker.CancelResearchAsync(Peer, Actor, waiting.ProjectId, waiting.ExperimentId, waiting.AttemptId, Ct),
                ResearchErrorCode.NotFound);
            foreach (var item in queued)
            {
                var stopped = await Worker.CancelResearchAsync(Owner, "reviewer", item.ProjectId, item.ExperimentId, item.AttemptId, Ct);
                stopped.Status.Should().Be(Status.Cancelled);
                stopped.CancelRequestedBy.Should().Be("reviewer");
                stopped.StartedAt.Should().BeNull();
                await RefusedAsync(() => ResultAsync(stopped), ResearchErrorCode.ResultUnavailable);
            }
            (await Worker.CancelAsync(Owner.TenantId, Owner.CompanyId, Actor, study.Run!.RunId, Ct)).Run!.Status.Should().Be(Status.Cancelled);
            var requested = await Worker.CancelResearchAsync(Owner, Actor, running.ProjectId, running.ExperimentId, running.AttemptId, Ct);
            requested.CancelRequestedBy.Should().Be(Actor);
            _allowEngine.Set();
            (await UntilAsync(running, Status.Cancelled)).CompletedAt.Should().NotBeNull();
            (await UntilAsync(await SubmitAsync(experiment, retry: waiting.AttemptId))).ResultId.Should().NotBeNull();
        }
        finally
        {
            _allowEngine.Set();
        }
    }

    [Fact]
    public async Task PageReadsOnlyThatExperiment_AndCorruptDataIsNeverReturnedOrReplaced()
    {
        await ImportAsync(_root, Ct);
        var first = await ConfigureAsync();
        var second = await ConfigureAsync(Branch(first));
        await StartWorkerAsync();
        var completed = await UntilAsync(await SubmitAsync(first));
        var other = await UntilAsync(await SubmitAsync(second));
        var later = await UntilAsync(await SubmitAsync(second));
        var result = FileFor(completed, "results");
        await File.WriteAllTextAsync(result, "{}", Ct);
        await RefusedAsync(() => ResultAsync(completed), ResearchErrorCode.IntegrityFailure);
        (await Projects.ListAttemptsAsync(Owner, first.ProjectId, first.ExperimentId, ct: Ct)).Items.Should().ContainSingle();
        var receipt = FileFor(completed, "attempts");
        await File.WriteAllTextAsync(receipt, "{}", Ct);
        await RefusedAsync(() => SubmitAsync(first, submission: completed.SubmissionId), ResearchErrorCode.IntegrityFailure);
        (await File.ReadAllTextAsync(result, Ct)).Should().Be("{}");
        var page = await Projects.ListAttemptsAsync(Owner, second.ProjectId, second.ExperimentId, limit: 1, ct: Ct);
        page.NextOffset.Should().Be(1);
        page.Items.Single().AttemptId.Should().Be(later.AttemptId);
        var last = await Projects.ListAttemptsAsync(Owner, second.ProjectId, second.ExperimentId, 1, 1, Ct);
        last.NextOffset.Should().BeNull();
        last.Items.Single().AttemptId.Should().Be(other.AttemptId);
        await RefusedAsync(() => Projects.GetResultAsync(Owner, first.ProjectId, first.ExperimentId, other.AttemptId, Ct),
            ResearchErrorCode.NotFound);
        await RefusedAsync(() => Projects.GetResultAsync(Peer, second.ProjectId, second.ExperimentId, other.AttemptId, Ct),
            ResearchErrorCode.NotFound);
    }
}
