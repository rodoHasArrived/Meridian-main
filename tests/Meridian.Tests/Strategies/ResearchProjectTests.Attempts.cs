using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Strategies.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Meridian.Tests.TestSupport.ResearchExecutionFixture;
using Kind = Meridian.Backtesting.StrategyBuilder.ResearchAttemptKind;
using Status = Meridian.Backtesting.StrategyBuilder.StrategyBuilderStudyRunStatus;

namespace Meridian.Tests.Strategies;

public sealed partial class ResearchProjectTests
{
    private Task<ResearchAttempt> SubmitAsync(ResearchExperiment configuration, Kind kind = Kind.Backtest,
        Guid? submission = null, string? source = null, string? retry = null) =>
        Worker.SubmitResearchAsync(configuration.Scope, Actor, configuration.ProjectId, configuration.ExperimentId,
            new(submission ?? Guid.NewGuid(), kind, source, retry), Ct);

    private Task<ResearchHistoricalResult> ResultAsync(ResearchAttempt attempt) =>
        Projects.GetResultAsync(Owner, attempt.ProjectId, attempt.ExperimentId, attempt.AttemptId, Ct);

    private Task<ResearchLineage> LineageAsync(ResearchAttempt attempt) =>
        Projects.GetLineageAsync(Owner, attempt.ProjectId, attempt.ExperimentId, attempt.AttemptId, Ct);

    private async Task<ResearchAttempt> UntilAsync(ResearchAttempt attempt, Status expected = Status.Completed)
    {
        while (true)
        {
            var receipt = await Worker.GetResearchAttemptAsync(Owner, attempt.ProjectId, attempt.ExperimentId, attempt.AttemptId, Ct);
            if (receipt.Status == expected)
                return receipt;
            if (receipt.Status is not (Status.Queued or Status.Running))
                receipt.Status.Should().Be(expected, receipt.Failure);
            await Task.Delay(15, Ct);
        }
    }

    private string FileFor(ResearchAttempt attempt, string directory) =>
        Directory.EnumerateFiles(_root, attempt.AttemptId + ".json", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(Path.GetDirectoryName(path)) == directory);

    [Fact]
    public async Task ConcurrentIdenticalSubmissions_RunOnce_KeepTheOriginalResultAcrossFailureAndRetry()
    {
        var bars = await DailyPartitionsAsync(_root, Ct);
        var manifest = await SealAsync(_root, Ct);
        var experiment = await ConfigureAsync(Configuration(_saved, manifest.WorkingSetId));
        experiment.Dataset.Status.Should().Be(ResearchDatasetStatus.VerifiedImmutable);
        experiment.Dataset.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        await StartWorkerAsync();
        var submissions = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubmitAsync(experiment, submission: Submission)));
        submissions.Select(x => x.AttemptId).Distinct().Should().ContainSingle();
        var success = await UntilAsync(submissions[0]);
        success.StartedAt.Should().NotBeNull();
        success.CompletedAt.Should().NotBeNull();
        success.ResultId.Should().NotBeNull().And.NotBe(success.AttemptId);
        success.EvidenceId.Should().BeNull();
        var result = await ResultAsync(success);
        result.ResultId.Should().Be(success.ResultId);
        result.Backtest.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        result.Backtest.Summary.FillCount.Should().BeGreaterThan(0);
        result.DataQuality.Should().NotBeNull();
        result.SourceMixHash.Should().NotBeNull();
        result.ReplayBarsHash.Should().HaveLength(64);
        result.ObservedPriceBases![Symbol].Should().Be(HistoricalPriceBasis.Raw);
        result.InstrumentCoverage.Should().NotBeNullOrEmpty();
        result.EngineVersion.Should().Be(experiment.EngineVersion);
        var resultPath = FileFor(success, "results");
        var originalBytes = await File.ReadAllBytesAsync(resultPath, Ct);
        (await SubmitAsync(experiment, submission: Submission)).Should().Be(success);
        await RefusedAsync(() => SubmitAsync(experiment, Kind.RecordBacktest, Submission), ResearchErrorCode.SubmissionConflict);
        await RefusedAsync(() => SubmitAsync(experiment, submission: Submission, retry: ""), ResearchErrorCode.InvalidRequest);
        await RefusedAsync(() => SubmitAsync(experiment, retry: success.AttemptId), ResearchErrorCode.InvalidRequest);
        var child = await ConfigureAsync(Branch(experiment));
        await RefusedAsync(() => SubmitAsync(child, submission: Submission), ResearchErrorCode.SubmissionConflict);
        await RefusedAsync(() => SubmitAsync(child, Kind.RecordBacktest), ResearchErrorCode.InvalidRequest);

        var matching = await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: success.AttemptId));
        matching.Reproduction.Should().Be(ResearchReproductionStatus.Reproduced);
        matching.ResultId.Should().NotBe(success.ResultId);
        var unchanged = await File.ReadAllBytesAsync(bars[1], Ct);
        await File.AppendAllTextAsync(bars[1], "\n", Ct);
        var failed = await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: success.AttemptId), Status.Failed);
        failed.Reproduction.Should().Be(ResearchReproductionStatus.Unavailable);
        failed.DatasetStatus.Should().Be(ResearchDatasetStatus.Changed);
        failed.ResultId.Should().BeNull();
        failed.Failure.Should().NotBeNullOrEmpty();
        var afterChange = await LineageAsync(success);
        afterChange.CurrentDataset.Status.Should().Be(ResearchDatasetStatus.Changed);
        afterChange.Reproduction.Should().Be(ResearchReproductionStatus.Unavailable);
        (await LineageAsync(matching)).Reproduction.Should().Be(ResearchReproductionStatus.Reproduced);
        await RefusedAsync(() => ResultAsync(failed), ResearchErrorCode.ResultUnavailable);
        await File.WriteAllBytesAsync(bars[1], unchanged, Ct);
        var retry = await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: success.AttemptId, retry: failed.AttemptId));
        retry.RetryOfAttemptId.Should().Be(failed.AttemptId);
        retry.Reproduction.Should().Be(ResearchReproductionStatus.Reproduced);
        (await SubmitAsync(experiment, Kind.Reproduce, retry.SubmissionId, success.AttemptId, failed.AttemptId)).Should().Be(retry);
        (await File.ReadAllBytesAsync(resultPath, Ct)).Should().Equal(originalBytes);
        await using var reopened = OpenStore();
        (await reopened.GetRequiredService<ResearchProjectService>().GetResultAsync(Owner, experiment.ProjectId,
            experiment.ExperimentId, success.AttemptId, Ct)).Should().BeEquivalentTo(result);
    }

    [Fact]
    public async Task DividendImportsAfterConfiguration_CannotSupplyOrReplaceTheExperimentsCashEvents()
    {
        await ImportAsync(_root, Ct);
        var store = _provider.GetRequiredService<StrategyBuilderDividendStore>();
        var before = await ConfigureAsync();
        (await store.SaveAsync(Symbol, new("Date,Dividend\n2021-03-03,1.25"), Actor, Ct)).Errors.Should().BeEmpty();
        var fixedPayments = await ConfigureAsync();
        (await store.SaveAsync(Symbol, new("Date,Dividend\n2021-03-03,3.50"), Actor, Ct)).Errors.Should().BeEmpty();
        var after = await ConfigureAsync();
        before.Assumptions.UseStoredDividends.Should().BeFalse();
        before.Assumptions.CashEvents.Should().BeNullOrEmpty();
        fixedPayments.Assumptions.UseStoredDividends.Should().BeFalse();
        fixedPayments.Assumptions.CashEvents.Should().ContainSingle().Which
            .Should().Be(new StrategyBuilderCashEvent(Symbol, From.AddDays(2), 1.25m));
        after.Assumptions.CashEvents.Should().ContainSingle().Which.CashPerShare.Should().Be(3.50m);

        await StartWorkerAsync();
        var none = await ResultAsync(await UntilAsync(await SubmitAsync(before)));
        var original = await ResultAsync(await UntilAsync(await SubmitAsync(fixedPayments)));
        var changed = await ResultAsync(await UntilAsync(await SubmitAsync(after)));
        original.Backtest.Summary.FinalEquity.Should().BeGreaterThan(none.Backtest.Summary.FinalEquity)
            .And.BeLessThan(changed.Backtest.Summary.FinalEquity);
    }

    [Fact]
    public async Task ChangedBenchmark_MustBeVerifiedOutsideTheStrategyUniverse()
    {
        await DailyPartitionsAsync(_root, Ct);
        var benchmark = await DailyPartitionsAsync(_root, Ct, Benchmark);
        var set = await SealAsync(_root, Ct, withBenchmark: true);
        var experiment = await ConfigureAsync(Configuration(_saved, set.WorkingSetId) with
        {
            Assumptions = Historical(set.WorkingSetId) with { BenchmarkSymbol = " index " }
        });
        experiment.Assumptions.BenchmarkSymbol.Should().Be(Benchmark);
        experiment.Dataset.Status.Should().Be(ResearchDatasetStatus.VerifiedImmutable);
        await StartWorkerAsync();
        var success = await UntilAsync(await SubmitAsync(experiment));
        (await ResultAsync(success)).Benchmark!.BenchmarkSymbol.Should().Be(Benchmark);
        await RefusedAsync(() => SubmitAsync(experiment, Kind.RecordBacktest), ResearchErrorCode.InvalidRequest);
        await File.AppendAllTextAsync(benchmark[3], "\n", Ct);
        var current = (await LineageAsync(success)).CurrentDataset;
        current.Status.Should().Be(ResearchDatasetStatus.Changed);
        current.ReplayPermitted.Should().BeFalse();
        (await UntilAsync(await SubmitAsync(experiment), Status.Failed)).DatasetStatus.Should().Be(ResearchDatasetStatus.Changed);
        (await ResultAsync(success)).Dataset.Status.Should().Be(ResearchDatasetStatus.VerifiedImmutable);
    }

    [Fact]
    public async Task MissingManifestAndIncompleteDailyCoverage_AreSeparateFromMutability()
    {
        var bars = await DailyPartitionsAsync(_root, Ct);
        File.Delete(bars[4]);
        var set = await SealAsync(_root, Ct);
        var experiment = await ConfigureAsync(Configuration(_saved, set.WorkingSetId));
        experiment.Dataset.Status.Should().Be(ResearchDatasetStatus.Incomplete);
        experiment.Dataset.Findings.Should().NotBeEmpty();
        var manifest = Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(path).Contains(set.WorkingSetId, StringComparison.Ordinal));
        File.Delete(manifest);
        var lineage = await Projects.GetLineageAsync(Owner, experiment.ProjectId, experiment.ExperimentId, ct: Ct);
        lineage.CurrentDataset.Status.Should().Be(ResearchDatasetStatus.Missing);
        await RefusedAsync(() => ConfigureAsync(Configuration(_saved, set.WorkingSetId)), ResearchErrorCode.NotFound);
    }

    [Fact]
    public async Task UnversionedVolumeCorrection_WithTheSameSourceAndFills_DivergesForBothStrategyAndBenchmark()
    {
        var path = await ImportAsync(_root, Ct);
        var index = await ImportAsync(_root, Ct, Benchmark);
        var experiment = await ConfigureAsync(Configuration(_saved) with
        {
            Assumptions = Historical() with { BenchmarkSymbol = Benchmark }
        });
        await StartWorkerAsync();
        var source = await UntilAsync(await SubmitAsync(experiment));
        var original = await ResultAsync(source);
        original.ReplayBarsHash.Should().HaveLength(64);
        (await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: source.AttemptId)))
            .Reproduction.Should().Be(ResearchReproductionStatus.Reproduced);

        File.Delete(index);
        index = await ImportAsync(_root, Ct, Benchmark, volume: 2_000_000);
        await VerifyCorrectionAsync();
        File.Delete(index);
        await ImportAsync(_root, Ct, Benchmark);
        File.Delete(path);
        await ImportAsync(_root, Ct, volume: 2_000_000);
        await VerifyCorrectionAsync();

        async Task VerifyCorrectionAsync()
        {
            var repeat = await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: source.AttemptId));
            var observed = await ResultAsync(repeat);
            observed.Backtest.OutcomeFingerprint.Should().Be(original.Backtest.OutcomeFingerprint);
            observed.SourceMixHash.Should().Be(original.SourceMixHash);
            observed.ReplayBarsHash.Should().NotBe(original.ReplayBarsHash);
            observed.Dataset.Status.Should().Be(ResearchDatasetStatus.Changed);
            repeat.Reproduction.Should().Be(ResearchReproductionStatus.Diverged);
        }
    }

    [Fact]
    public async Task Comparison_BindsCalendarAndEvaluatedSecurityTerms_IndependentOfProfit()
    {
        await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        await StartWorkerAsync();
        var original = await ResultAsync(await UntilAsync(await SubmitAsync(experiment)));
        var replay = await _provider.GetRequiredService<StrategyBuilderBacktestService>().RunAsync(
            experiment.Assumptions with { Definition = _saved.Definition, CaptureReplayBars = true }, Ct);
        ResearchProjectService.DescribeInputDifferences(original, replay).Should().BeEmpty();

        var coverage = replay.InputCoverage!;
        var instrument = coverage.Instruments.Single();
        var alternate = replay with
        {
            InputCoverage = coverage with { Instruments = [instrument with { Calendar = "alternative-calendar" }] }
        };
        ResearchProjectService.DescribeInputDifferences(original, alternate).Should().ContainSingle()
            .Which.Should().Contain("calendar");

        var term = new StrategyBuilderSecurityTermInput(FixtureSecurityId, 1, "X", Symbol,
            "preferredTerms.dividendRate", "dividend_rate", "0.0625", 0.0625);
        var recorded = original with { Backtest = original.Backtest with { SecurityTermInputs = [term] } };
        var unchanged = replay with { SecurityTermInputs = [term] };
        ResearchProjectService.DescribeInputDifferences(recorded, unchanged).Should().BeEmpty();
        var changed = replay with { SecurityTermInputs = [term with { StreamVersion = 2, SourceValue = "0.06250000000000000001" }] };
        ResearchProjectService.DescribeInputDifferences(recorded, changed).Should().ContainSingle()
            .Which.Should().Contain("security");
    }

    [Fact]
    public async Task ProviderChangeWithTheSamePrices_AndChangedPrices_DoNotSilentlyReproduce()
    {
        var bars = await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        (await SaveAsync(Definitions, Owner, Ct, _saved, 70)).Revision.Should().NotBe(experiment.DefinitionRevision);
        await StartWorkerAsync();
        var success = await UntilAsync(await SubmitAsync(experiment));
        var original = await ResultAsync(success);
        original.Dataset.Status.Should().Be(ResearchDatasetStatus.Mutable);
        original.Backtest.Summary.FillCount.Should().BePositive("this attempt ran the original parameter");
        File.Delete(bars);
        bars = await ImportAsync(_root, Ct, source: ChangedSource);
        var changedSource = await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: success.AttemptId));
        var observed = await ResultAsync(changedSource);
        observed.Backtest.OutcomeFingerprint.Should().Be(original.Backtest.OutcomeFingerprint);
        observed.SourceMixHash.Should().NotBe(original.SourceMixHash);
        observed.Dataset.Status.Should().Be(ResearchDatasetStatus.Changed);
        changedSource.Reproduction.Should().Be(ResearchReproductionStatus.Diverged);
        File.Delete(bars);
        await ImportAsync(_root, Ct, flat: true);
        var changedPrices = await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: success.AttemptId));
        (await ResultAsync(changedPrices)).Backtest.OutcomeFingerprint.Should().NotBe(original.Backtest.OutcomeFingerprint);
        changedPrices.Reproduction.Should().Be(ResearchReproductionStatus.Diverged);
        (await ResultAsync(success)).Should().BeEquivalentTo(original);
    }

    [Fact]
    public async Task RetainedBacktestOutlivesTheSavedDefinition_WithoutGuessingAProjectOrEngine()
    {
        await ImportAsync(_root, Ct);
        var legacy = _provider.GetRequiredService<StrategyBuilderEvidenceService>();
        var recorded = await legacy.RecordAsync(Owner.TenantId, Owner.CompanyId, Actor, _saved.DefinitionId,
            new(StrategyBuilderEvidenceKind.Backtest, _saved.Revision, Historical()), Ct);
        var record = recorded.Evidence!;
        var evidenceFile = Directory.EnumerateFiles(_root, $"evidence-{record.EvidenceId}.json", SearchOption.AllDirectories).Single();
        var original = await File.ReadAllBytesAsync(evidenceFile, Ct);
        (await Definitions.DeleteAsync(Owner.TenantId, Owner.CompanyId, _saved.DefinitionId, _saved.Revision, Ct)).Should().BeTrue();
        var project = await Projects.CreateProjectAsync(Owner, Actor, Input("Historical evidence"), Ct);
        (await Projects.ListExperimentsAsync(Owner, project.ProjectId, ct: Ct)).Items.Should().BeEmpty();
        await RefusedAsync(() => ConfigureAsync(), ResearchErrorCode.NotFound);
        var source = new ResearchExperimentCreate(1, _saved.DefinitionId, _saved.Revision, SourceEvidenceId: record.EvidenceId);
        var reference = await Projects.CreateExperimentAsync(Owner, Actor, project.ProjectId, source, Ct);
        reference.SourceOutcomeFingerprint.Should().Be(record.Backtest!.OutcomeFingerprint);
        reference.Assumptions.Should().BeEquivalentTo(record.Assumptions);
        reference.Parameters.Should().BeEquivalentTo(_saved.Definition.Parameters);
        reference.EngineVersion.Should().BeNull();
        var lineage = await Projects.GetLineageAsync(Owner, project.ProjectId, reference.ExperimentId, ct: Ct);
        lineage.AttemptId.Should().BeNull();
        lineage.ResultId.Should().BeNull();
        lineage.SourceEvidenceId.Should().Be(record.EvidenceId);
        lineage.PublishedRunId.Should().BeNull();
        lineage.Limitations.Should().NotBeEmpty();
        var peer = await SaveAsync(Definitions, Peer, Ct);
        var foreign = await Projects.CreateProjectAsync(Peer, Actor, Input(), Ct);
        await RefusedAsync(() => Projects.CreateExperimentAsync(Peer, Actor, foreign.ProjectId, source with
        {
            DefinitionRevision = peer.Revision
        }, Ct), ResearchErrorCode.NotFound);
        await StartWorkerAsync();
        (await UntilAsync(await SubmitAsync(reference, Kind.Reproduce))).Reproduction.Should().Be(ResearchReproductionStatus.Reproduced);
        (await File.ReadAllBytesAsync(evidenceFile, Ct)).Should().Equal(original);
    }

    [Fact]
    public async Task ExplicitRetentionAndPublication_UseExactLinks_AndCannotAttachTheOriginalRunToAReplay()
    {
        var path = await ImportAsync(_root, Ct);
        var experiment = await ConfigureAsync();
        await StartWorkerAsync();
        var start = await UntilAsync(await SubmitAsync(experiment, Kind.RecordBacktest, Submission));
        (await ResultAsync(start)).ReplayBarsHash.Should().HaveLength(64);
        var evidenceId = start.EvidenceId!;
        var recordFile = Directory.EnumerateFiles(_root, $"evidence-{evidenceId}.json", SearchOption.AllDirectories).Single();
        var immutable = await File.ReadAllBytesAsync(recordFile, Ct);
        (await LineageAsync(start)).PublishedRunId.Should().BeNull();

        // A lost compact receipt is recoverable from the committed result and cannot append a second record.
        File.Delete(FileFor(start, "attempts"));
        (await SubmitAsync(experiment, Kind.RecordBacktest, Submission)).Should().Be(start);
        (await Evidence.ReadAsync(Owner.TenantId, Owner.CompanyId, _saved.DefinitionId, Ct)).Evidence.Should().ContainSingle();
        var history = await _provider.GetRequiredService<StrategyBuilderRunPublisher>().PublishAsync(
            Owner.TenantId, Owner.CompanyId, Actor, _saved.DefinitionId, evidenceId, Ct);
        history.Status.Should().Be(StrategyBuilderPublicationStatus.Published, history.Error);
        var published = await LineageAsync(start);
        published.PublishedRunId.Should().Be(history.RunId);
        published.EvidenceId.Should().Be(evidenceId);
        published.Reproduction.Should().Be(ResearchReproductionStatus.Reproduced);
        published.ExecutableArtifactId.Should().BeNull();
        var entry = await _provider.GetRequiredService<IStrategyRepository>().GetRunByIdAsync(history.RunId!, Ct);
        entry!.IsResearchOnly.Should().BeTrue();
        entry.StrategyArtifactId.Should().Be(published.ResearchArtifactId);
        var configurationOnly = await Projects.GetLineageAsync(Owner, experiment.ProjectId, experiment.ExperimentId, ct: Ct);
        configurationOnly.AttemptId.Should().BeNull();
        configurationOnly.PublishedRunId.Should().BeNull();

        var imported = await ConfigureAsync(new(1, _saved.DefinitionId, _saved.Revision, SourceEvidenceId: evidenceId));
        imported.Status.Should().Be(ResearchExperimentStatus.Historical);
        imported.EngineVersion.Should().BeNull();
        imported.Calendar.Should().BeNull();
        imported.PriceBasis.Should().BeNull();
        imported.Currency.Should().BeNull();
        imported.StrategyArtifactId.Should().BeNull();
        imported.Dataset.Status.Should().Be(ResearchDatasetStatus.Unavailable);
        var source = await Projects.GetLineageAsync(Owner, imported.ProjectId, imported.ExperimentId, ct: Ct);
        source.SourceEvidenceId.Should().Be(evidenceId);
        source.SourcePublishedRunId.Should().Be(history.RunId);
        source.ResearchArtifactId.Should().Be(entry.StrategyArtifactId);
        await RefusedAsync(() => SubmitAsync(imported), ResearchErrorCode.InvalidRequest);
        (await UntilAsync(await SubmitAsync(imported, Kind.Reproduce))).Reproduction.Should().Be(ResearchReproductionStatus.Reproduced);
        File.Delete(path);
        await ImportAsync(_root, Ct, flat: true);
        var repeat = await UntilAsync(await SubmitAsync(experiment, Kind.Reproduce, source: start.AttemptId));
        repeat.Reproduction.Should().Be(ResearchReproductionStatus.Diverged);
        var lineage = await LineageAsync(repeat);
        lineage.SourceAttemptId.Should().Be(start.AttemptId);
        lineage.SourceEvidenceId.Should().Be(evidenceId);
        lineage.SourcePublishedRunId.Should().Be(history.RunId);
        lineage.EvidenceId.Should().BeNull();
        lineage.PublishedRunId.Should().BeNull();
        lineage.ReproductionCheckId.Should().NotBeNullOrEmpty();
        (await File.ReadAllBytesAsync(recordFile, Ct)).Should().Equal(immutable);
        var checkFile = Directory.EnumerateFiles(_root, $"check-{lineage.ReproductionCheckId}.json", SearchOption.AllDirectories).Single();
        var json = JsonNode.Parse(await File.ReadAllTextAsync(checkFile, Ct))!.AsObject();
        json.Remove("outcome");
        await File.WriteAllTextAsync(checkFile, json.ToJsonString(), Ct);
        (await LineageAsync(repeat)).Reproduction.Should().Be(ResearchReproductionStatus.Unavailable);
        File.Delete(checkFile);
        (await LineageAsync(repeat)).ReproductionCheckId.Should().BeNull();
        (await Projects.GetAttemptAsync(Owner, repeat.ProjectId, repeat.ExperimentId, repeat.AttemptId, Ct))
            .Reproduction.Should().Be(ResearchReproductionStatus.Diverged);
    }
}
