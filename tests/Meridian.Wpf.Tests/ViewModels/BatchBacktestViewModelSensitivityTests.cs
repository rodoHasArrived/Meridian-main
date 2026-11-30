using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Sdk;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed partial class BatchBacktestViewModelTests
{
    [Fact]
    public void SlippageSetup_RestartRestoresDraft_ReviewRunsAndRetainsActualRequests()
    {
        WpfTestThread.Run(async () =>
        {
            using var fixture = new SensitivityFiles();
            var service = new CapturingBatchBacktestService(async (request, _, _) =>
            {
                var runs = new List<BatchBacktestRun>();
                foreach (var parameters in request.ParameterGrid)
                {
                    var actual = request.BaseRequest with
                    {
                        SlippageBasisPoints = (decimal)parameters[nameof(BacktestRequest.SlippageBasisPoints)]
                    };
                    var run = new BatchBacktestRun
                    {
                        Parameters = parameters, EffectiveRequest = actual,
                        Result = BuildResult(actual), DurationMs = 10
                    };
                    await request.RetainRunAsync!(run);
                    runs.Add(run);
                }
                return new BatchBacktestSummary { Runs = runs, TotalDuration = TimeSpan.FromMilliseconds(20) };
            });
            using (var first = new BatchBacktestViewModel(service, new BatchSensitivityStore(fixture.Store)))
            {
                first.SelectedSweepParameter = first.SweepParameters.Single(p => p.Key == nameof(BacktestRequest.SlippageBasisPoints));
                first.SweepStart = 0;
                first.SweepStop = 10;
                first.SweepStep = 10;
                first.DataRoot = fixture.Data;
                first.SetupName = "Personal slippage sweep";
                await first.SaveSetupCommand.ExecuteAsync(null);
                first.SavedSetups.Should().ContainSingle();
                service.CapturedRequest.Should().BeNull();
            }
            using var restarted = new BatchBacktestViewModel(service, new BatchSensitivityStore(fixture.Store));
            restarted.SelectedSavedSetup = restarted.SavedSetups.Single();
            await restarted.RestoreSetupCommand.ExecuteAsync(null);
            restarted.SweepStart.Should().Be(0);
            restarted.SweepStop.Should().Be(10);
            restarted.SweepStep.Should().Be(10);
            restarted.ParameterPreviewText.Should().Contain("2 runs").And.Contain("bps");
            restarted.CanStartBatch.Should().BeFalse();
            service.CapturedRequest.Should().BeNull();
            await restarted.ReviewDraftCommand.ExecuteAsync(null);
            restarted.CanStartBatch.Should().BeTrue();
            await restarted.StartBatchCommand.ExecuteAsync(null);
            restarted.Results.Select(r => r.EffectiveValueText).Should().Equal("0", "10");
            var retained = new BatchSensitivityStore(fixture.Store).LoadRuns();
            retained.Select(r => r.EffectiveValue).Order().Should().Equal(0m, 10m);
            retained.Should().OnlyContain(r => r.Base.InitialCash == 100_000m && r.Effective != null &&
                r.Effective.RealismJson.Contains("SlippageBasisPoints"));
            using var evidenceReader = new BatchBacktestViewModel(service, new BatchSensitivityStore(fixture.Store));
            evidenceReader.LoadRetainedResultsCommand.Execute(null);
            evidenceReader.Results.Should().HaveCount(2);
            evidenceReader.SelectedResult!.EvidenceSummary.Should().Contain("Personal slippage sweep");
        });
    }

    [Fact]
    public void ChangedDatasetStrategyAndParameter_RequireFreshReviewWithoutLaunching()
    {
        WpfTestThread.Run(async () =>
        {
            var store = new MemorySensitivityStore();
            var service = new CapturingBatchBacktestService((_, _, _) => throw new InvalidOperationException("must not launch"));
            using var vm = new BatchBacktestViewModel(service, store) { SetupName = "draft" };
            await vm.SaveSetupCommand.ExecuteAsync(null);
            var saved = vm.SavedSetups.Single();
            store.Dataset = "changed";
            vm.SelectedSavedSetup = saved with { StrategyIdentity = "old strategy", ParameterContract = "old contract" };
            await vm.RestoreSetupCommand.ExecuteAsync(null);
            vm.ReviewMessage.Should().Contain("strategy changed").And.Contain("dataset changed").And.Contain("parameter contract changed");
            await vm.StartBatchCommand.ExecuteAsync(null);
            service.CapturedRequest.Should().BeNull();
            await vm.ReviewDraftCommand.ExecuteAsync(null);
            vm.CanStartBatch.Should().BeTrue();
            store.Dataset = "changed again";
            await vm.StartBatchCommand.ExecuteAsync(null);
            service.CapturedRequest.Should().BeNull();
            vm.ReviewRequired.Should().BeTrue();
            vm.SelectedSavedSetup = saved with { ParameterKey = "RemovedParameter" };
            await vm.RestoreSetupCommand.ExecuteAsync(null);
            vm.ReviewMessage.Should().Contain("no longer supported");
            await vm.ReviewDraftCommand.ExecuteAsync(null);
            vm.CanStartBatch.Should().BeFalse();
        });
    }

    [Fact]
    public void InvalidAndFailedDrafts_PreserveInputsAndExistingEvidence()
    {
        WpfTestThread.Run(async () =>
        {
            var store = new MemorySensitivityStore();
            var service = new CapturingBatchBacktestService((_, _, _) => throw new IOException("execution unavailable"));
            using var vm = new BatchBacktestViewModel(service, store) { SetupName = "draft" };
            vm.SelectedSweepParameter = vm.SweepParameters.Single(p => p.Key == nameof(BacktestRequest.SlippageBasisPoints));
            vm.SweepStart = -1;
            await vm.ReviewDraftCommand.ExecuteAsync(null);
            vm.CanStartBatch.Should().BeFalse();
            vm.SweepStart.Should().Be(-1);
            vm.SweepStart = 0;
            vm.SweepStop = 10;
            vm.SweepStep = 5;
            await vm.SaveSetupCommand.ExecuteAsync(null);
            var saved = store.Setups.Single();
            store.FailWrites = true;
            vm.SetupName = "new draft";
            await vm.SaveSetupCommand.ExecuteAsync(null);
            vm.ReviewMessage.Should().Contain("not saved");
            store.Setups.Should().Equal(saved);
            await vm.ReviewDraftCommand.ExecuteAsync(null);
            vm.HasDraftInputErrors = true; // WPF conversion errors must not submit the last valid number.
            vm.CanStartBatch.Should().BeFalse();
            vm.HasDraftInputErrors = false;
            await vm.ReviewDraftCommand.ExecuteAsync(null);
            await vm.StartBatchCommand.ExecuteAsync(null);
            vm.SweepStop.Should().Be(10);
            vm.SweepStep.Should().Be(5);
            vm.StatusText.Should().Contain("execution unavailable");
            vm.AnnualMarginRate = double.NaN;
            vm.CanStartBatch.Should().BeFalse();
            vm.SweepStart = 0;
            vm.SweepStop = decimal.MaxValue;
            vm.SweepStep = decimal.MaxValue;
            vm.ParameterPreviewText.Should().Contain("2 runs");
        });
    }

    [Fact]
    public void FileStore_FingerprintsContentAndPreservesPublishedRecordsOnFailure()
    {
        using var fixture = new SensitivityFiles();
        var store = new BatchSensitivityStore(fixture.Store);
        var before = store.FingerprintDataset(fixture.Data);
        File.WriteAllText(Path.Combine(fixture.Data, "bars.jsonl"), "changed-content");
        store.FingerprintDataset(fixture.Data).Should().NotBe(before);
        var assumptions = new SensitivityBaseAssumptions(DateTime.Today, DateTime.Today, "SPY", 100m, 0.05, fixture.Data, "{}");
        var setup = new BatchSensitivitySetup(Guid.NewGuid(), "../name is data", "NoOp", "SlippageBasisPoints", "v1", 0, 10, 5, 1, assumptions, before);
        store.SaveSetup(setup);
        Action overwrite = () => store.SaveSetup(setup with { Name = "replacement" });
        overwrite.Should().Throw<IOException>();
        new BatchSensitivityStore(fixture.Store).LoadSetups().Single().Name.Should().Be(setup.Name);
        File.WriteAllText(Path.Combine(fixture.Store, "setups", "corrupt.json"), "{");
        Action corruptRead = () => store.LoadSetups();
        corruptRead.Should().Throw<System.Text.Json.JsonException>();
        File.Exists(Path.Combine(fixture.Store, "setups", $"{setup.Id:N}.json")).Should().BeTrue();
    }

    [Fact]
    public void ConversionErrorDuringReview_CannotApproveThePreviousBoundNumber()
    {
        WpfTestThread.Run(async () =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new MemorySensitivityStore { FingerprintStarted = started, FingerprintRelease = release };
            var service = new CapturingBatchBacktestService((_, _, _) => throw new InvalidOperationException("must not launch"));
            using var vm = new BatchBacktestViewModel(service, store);
            var review = vm.ReviewDraftCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.HasDraftInputErrors = true;
            release.TrySetResult();
            await review;
            vm.ReviewRequired.Should().BeTrue();
            vm.CanStartBatch.Should().BeFalse();
            service.CapturedRequest.Should().BeNull();
        });
    }

    [Fact]
    public void SmallPositiveSlippage_IsNotDisplayedAsZero()
    {
        var request = new BacktestRequest(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2), SlippageBasisPoints: 0.00001m);
        var row = BatchRunResultItem.FromRun(new BatchBacktestRun
        {
            Parameters = new() { [nameof(BacktestRequest.SlippageBasisPoints)] = 0.00001m },
            EffectiveRequest = request, Result = BuildResult(request)
        });
        decimal.Parse(row.EffectiveValueText).Should().Be(0.00001m);
    }

    private sealed class MemorySensitivityStore : IBatchSensitivityStore
    {
        public List<BatchSensitivitySetup> Setups { get; } = [];
        public List<BatchSensitivityRunEvidence> Runs { get; } = [];
        public string Dataset { get; set; } = "dataset-v1";
        public bool FailWrites { get; set; }
        public TaskCompletionSource? FingerprintStarted { get; init; }
        public TaskCompletionSource? FingerprintRelease { get; init; }
        public IReadOnlyList<BatchSensitivitySetup> LoadSetups() => Setups.ToArray();
        public IReadOnlyList<BatchSensitivityRunEvidence> LoadRuns() => Runs.ToArray();
        public string FingerprintDataset(string root)
        {
            FingerprintStarted?.TrySetResult();
            FingerprintRelease?.Task.GetAwaiter().GetResult();
            return Dataset;
        }
        public void SaveSetup(BatchSensitivitySetup setup)
        {
            if (FailWrites) throw new IOException("disk unavailable");
            Setups.Add(setup);
        }
        public void SaveRun(BatchSensitivityRunEvidence run)
        {
            if (FailWrites) throw new IOException("disk unavailable");
            Runs.Add(run);
        }
    }

    private sealed class SensitivityFiles : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-sensitivity-{Guid.NewGuid():N}");
        public string Store => Path.Combine(_root, "personal");
        public string Data => Path.Combine(_root, "data");
        public SensitivityFiles()
        {
            Directory.CreateDirectory(Data);
            File.WriteAllText(Path.Combine(Data, "bars.jsonl"), "synthetic-fixture");
        }
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
