using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A researcher sweeps a dip-buying rule's threshold and size against a saved definition, closes
/// the workstation, and comes back to compare that sweep with the next one. These tests hold the
/// kept sweep to what the sweep computed: every cell's parameters and figures, the stability and
/// selection assessments, the dataset it read and the trial count it ran under, reloaded byte for
/// byte. A sweep that cannot be kept still returns its result and says it was not kept.
/// </summary>
public sealed class StrategyBuilderSweepExperimentTests : IDisposable
{
    private const string Tenant = "tenant";
    private const string Company = "company";
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-sweeps-").FullName;
    private static readonly DateOnly Start = new(2021, 3, 1);
    private static readonly DateOnly End = new(2021, 3, 21);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string SweepsRoot => Path.Combine(_root, "strategies", "builder-sweeps");

    [Fact]
    public async Task Sweep_AgainstASavedDefinition_IsKeptWithEveryCellAndItsAssessments()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();
        var request = Sweep(saved.Definition, [70, 95], [0.25, 0.5]);

        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, request, ct);

        response!.Runs.Should().HaveCount(4).And.OnlyContain(run => run.Summary != null);
        response.ExperimentId.Should().NotBeNull();
        response.Warnings.Should().NotContain(StrategyBuilderTrialService.ExperimentNotKeptWarning);
        var kept = await service.GetExperimentAsync(Tenant, Company, saved.DefinitionId, response.ExperimentId!, ct);

        kept.Should().NotBeNull();
        kept!.DefinitionId.Should().Be(saved.DefinitionId);
        kept.DefinitionRevision.Should().Be(StrategyDefinitionStore.ComputeRevision(saved.Definition));
        kept.EconomicFingerprint.Should().Be(StrategyDefinitionStore.ComputeEconomicFingerprint(saved.Definition));
        kept.DatasetIdentity.Should().Be(StrategyBuilderSweepExperiment.UnpinnedDataset, "the sweep read the data root as is");
        kept.WorkingSetId.Should().BeNull();
        kept.DataSources.Should().ContainSingle().Which.Symbol.Should().Be("DIP");
        kept.DataSources.Should().Equal(response.Runs![0].DataSources, "every run read the same stored bars");
        kept.Assumptions.Definition.Should().BeNull();
        kept.Assumptions.From.Should().Be(Start);
        kept.Objective.Should().Be(StrategyBuilderObjective.RuleContribution);
        kept.Parameters.Select(range => range.Name).Should().Equal("threshold", "size");
        kept.Parameters[0].Values.Should().Equal(70, 95);
        kept.BestRun.Should().Be(response.BestRun);
        kept.Runs.Should().HaveCount(4);
        for (var i = 0; i < 4; i++)
        {
            kept.Runs[i].Parameters.Should().Equal(response.Runs![i].Parameters);
            kept.Runs[i].Objective.Should().Be(response.Runs[i].Objective);
            kept.Runs[i].Summary.Should().Be(response.Runs[i].Summary, "Sharpe, return, drawdown and trade count are kept as computed");
            kept.Runs[i].ReturnStatistics.Should().Be(response.Runs[i].ReturnStatistics);
            kept.Runs[i].TradeStatistics!.ClosedTrades.Should().Be(response.Runs[i].TradeStatistics!.ClosedTrades);
        }

        kept.Stability.Should().NotBeNull();
        kept.Stability!.Neighbours.Should().BeEquivalentTo(response.Stability!.Neighbours);
        kept.Stability.WorstRetention.Should().Be(response.Stability.WorstRetention);
        kept.Selection!.Status.Should().Be(response.Selection!.Status);
        kept.Selection.DeflatedSharpe.Should().Be(response.Selection.DeflatedSharpe);
        kept.Overfitting!.Status.Should().Be(response.Overfitting!.Status);
        kept.Overfitting.ProbabilityOfOverfitting.Should().Be(response.Overfitting.ProbabilityOfOverfitting);
        kept.Trials.Should().Be(new StrategyBuilderSweepTrialScope(saved.DefinitionId, 4, 0, 0, true, 4));
        kept.Warnings.Should().Equal(response.Warnings);
    }

    [Fact]
    public async Task Sweep_WithABenchmark_KeepsAssumptionsThatNameNone_AndRefusesAMalformedOne()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, ledger) = Open();
        var request = Sweep(saved.Definition, [70, 95], [0.25, 0.5]);

        var measured = await service.SweepAsync(Tenant, Company, saved.DefinitionId,
            request with { Backtest = request.Backtest! with { BenchmarkSymbol = "SPY" } }, ct);
        var malformed = await service.SweepAsync(Tenant, Company, saved.DefinitionId,
            request with { Backtest = request.Backtest! with { BenchmarkSymbol = "../ESCAPE" } }, ct);

        measured!.Runs.Should().HaveCount(4).And.OnlyContain(run => run.Summary != null);
        var kept = await service.GetExperimentAsync(Tenant, Company, saved.DefinitionId, measured.ExperimentId!, ct);
        kept!.Assumptions.BenchmarkSymbol.Should().BeNull("a sweep reports no benchmark, so its kept assumptions name none");
        malformed!.Error.Should().Contain("benchmark");
        malformed.Runs.Should().BeNull();
        malformed.ExperimentId.Should().BeNull();
        (await ledger.CountOtherTrialsAsync(Tenant, Company, saved.DefinitionId, new HashSet<string>(StringComparer.Ordinal), ct))
            .Should().Be(4, "only the sweep that ran counted its combinations");
    }

    [Fact]
    public async Task KeptSweep_ReloadsByteForByte()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();
        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70, 95], [0.25, 0.5]), ct);

        var file = Directory.GetFiles(SweepsRoot, "sweep-*.json", SearchOption.AllDirectories).Should().ContainSingle().Which;
        var written = await File.ReadAllBytesAsync(file, ct);
        var reloaded = await new StrategyBuilderSweepExperimentStore(_root).GetAsync(Tenant, Company, saved.DefinitionId, response!.ExperimentId!, ct);

        reloaded.Should().NotBeNull();
        StrategyBuilderSweepExperimentStore.Encode(reloaded!)
            .Should().Equal(written, "a kept sweep reads back to exactly what was written");
        StrategyBuilderSweepExperimentStore.IsSealed(reloaded!).Should().BeTrue();
        Path.GetFileName(file).Should().Be($"sweep-{response.ExperimentId}.json");
    }

    [Fact]
    public async Task KeptFile_IsAVersionedEnvelope_WhoseHashCoversTheExperimentBytesAsWritten()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();
        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70, 95], [0.5]), ct);
        var file = Directory.GetFiles(SweepsRoot, "sweep-*.json", SearchOption.AllDirectories).Single();

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(file, ct));
        var root = document.RootElement;
        var payload = Encoding.UTF8.GetBytes(root.GetProperty("experiment").GetRawText());
        var kept = await service.GetExperimentAsync(Tenant, Company, saved.DefinitionId, response!.ExperimentId!, ct);

        root.EnumerateObject().Select(member => member.Name).Should().Equal("schemaVersion", "contentHash", "experiment");
        root.GetProperty("schemaVersion").GetInt32().Should().Be(StrategyBuilderSweepExperimentStore.SchemaVersion);
        root.GetProperty("contentHash").GetString().Should().Be(Sha256Digest.Compute(payload), "the hash covers the bytes kept, not a later re-serialization");
        kept!.ContentHash.Should().Be(root.GetProperty("contentHash").GetString());
    }

    /// <summary>
    /// A sweep kept by an earlier build must stay readable after the contracts it nests change. The
    /// fixture was written by schema version 1 and is checked in as is: never regenerate it. If this
    /// test fails, a contract change broke sweeps already kept; make the change tolerant instead, or
    /// raise <see cref="StrategyBuilderSweepExperimentStore.SchemaVersion"/> with a reader for v1.
    /// </summary>
    [Fact]
    public async Task SweepKeptBySchemaVersion1_StillReads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        const string definitionId = "buy-the-weekly-dip";
        const string experimentId = "20261224090100000-7df6555b";
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "strategy-builder", "sweep-experiments", "v1", $"sweep-{experimentId}.json");
        var directory = Directory.CreateDirectory(Path.Combine(SweepsRoot, StrategyDefinitionStore.ScopeKey(Tenant, Company), definitionId));
        File.Copy(fixture, Path.Combine(directory.FullName, Path.GetFileName(fixture)));
        var store = new StrategyBuilderSweepExperimentStore(_root);

        var kept = await store.GetAsync(Tenant, Company, definitionId, experimentId, ct);
        var records = await store.ReadAsync(Tenant, Company, definitionId, ct);

        records.Unreadable.Should().Be(0);
        records.Experiments.Should().ContainSingle().Which.ExperimentId.Should().Be(experimentId);
        kept.Should().NotBeNull("a sweep kept by schema version 1 is still vouched for");
        kept!.ContentHash.Should().Be("fbccb69147aba2e03a460d3a13725adaf2e5756a4a6b8e2e497cdbf35aa6ac70");
        kept.CreatedAt.Should().Be(new DateTimeOffset(2026, 12, 24, 9, 1, 0, TimeSpan.Zero));
        kept.DefinitionRevision.Should().Be("e6cf0abd3f33e54f3497d58f694320ff9c25f4e74e7faeaade802a831ee2b350");
        kept.DatasetIdentity.Should().Be(StrategyBuilderSweepExperiment.UnpinnedDataset);
        kept.Assumptions.From.Should().Be(Start);
        kept.Parameters.Select(range => range.Name).Should().Equal("threshold", "size");
        kept.Runs.Select(run => run.Objective).Should().Equal(0, 0, 623, 1245);
        kept.Runs.Select(run => run.Summary!.TotalTrades).Should().Equal(0, 0, 3, 3);
        kept.BestRun.Should().Be(3);
        kept.Runs[3].Parameters.Should().Equal(new Dictionary<string, double> { ["threshold"] = 95, ["size"] = 0.5 });
        kept.Stability!.Neighbours.Select(neighbour => neighbour.Run).Should().Equal(2, 1);
        kept.Stability.WorstRetention.Should().Be(0);
        kept.Selection!.Status.Should().Be(StrategyBuilderSelectionStatus.NotComputable);
        kept.Selection.Trials.Should().Be(4);
        kept.Overfitting.Should().NotBeNull();
        kept.Trials.Should().Be(new StrategyBuilderSweepTrialScope(definitionId, 4, 0, 0, true, 4));
        kept.DataSources.Should().Equal(new StrategyBuilderDataSource("DIP", "ALPHA", 15));
        kept.Warnings.Should().HaveCount(2);
        kept.Summarize().BestObjective.Should().Be(1245);
    }

    [Fact]
    public async Task KeptFile_WithMembersThisBuildDoesNotKnow_StillReads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();
        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70, 95], [0.5]), ct);
        var file = Directory.GetFiles(SweepsRoot, "sweep-*.json", SearchOption.AllDirectories).Single();
        var payload = ExperimentBytes(await File.ReadAllBytesAsync(file, ct));
        // As a later build might write it: a new member on the record and on a nested summary.
        var extended = Encoding.UTF8.GetString(payload)
            .Replace("\"definitionId\":", "\"retiredField\":42,\"definitionId\":", StringComparison.Ordinal)
            .Replace("\"tradingDays\":", "\"sortinoRatio\":null,\"tradingDays\":", StringComparison.Ordinal);
        await File.WriteAllBytesAsync(file, Envelope(1, Encoding.UTF8.GetBytes(extended)), ct);

        var kept = await service.GetExperimentAsync(Tenant, Company, saved.DefinitionId, response!.ExperimentId!, ct);

        kept.Should().NotBeNull("a member this build does not know is skipped, and the bytes still match their hash");
        kept!.Runs.Should().HaveCount(2);
        kept.Runs[0].Summary!.TradingDays.Should().Be(response.Runs![0].Summary!.TradingDays);
        kept.ContentHash.Should().Be(Sha256Digest.Compute(Encoding.UTF8.GetBytes(extended)));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("hash")]
    [InlineData("duplicate")]
    [InlineData("extra")]
    [InlineData("bare")]
    public async Task KeptFile_ThatIsNotAVersion1EnvelopeOfItsOwnBytes_IsUnreadable(string defect)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();
        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70, 95], [0.5]), ct);
        var file = Directory.GetFiles(SweepsRoot, "sweep-*.json", SearchOption.AllDirectories).Single();
        var payload = ExperimentBytes(await File.ReadAllBytesAsync(file, ct));
        var hash = Sha256Digest.Compute(payload);
        var text = Encoding.UTF8.GetString(payload);
        byte[] damaged = defect switch
        {
            "version" => Envelope(StrategyBuilderSweepExperimentStore.SchemaVersion + 1, payload),
            "hash" => Envelope(1, payload, Sha256Digest.Compute("other"u8)),
            "duplicate" => Encoding.UTF8.GetBytes($"{{\"schemaVersion\":1,\"contentHash\":\"{hash}\",\"experiment\":{text},\"experiment\":{text.Replace("RuleContribution", "NetPnl", StringComparison.Ordinal)}}}"),
            "extra" => Encoding.UTF8.GetBytes($"{{\"schemaVersion\":1,\"contentHash\":\"{hash}\",\"experiment\":{text},\"note\":1}}"),
            _ => payload
        };
        await File.WriteAllBytesAsync(file, damaged, ct);

        var list = await service.ListExperimentsAsync(Tenant, Company, saved.DefinitionId, ct);

        list!.Experiments.Should().BeEmpty();
        list.Unreadable.Should().Be(1);
        (await service.GetExperimentAsync(Tenant, Company, saved.DefinitionId, response!.ExperimentId!, ct)).Should().BeNull();
    }

    [Fact]
    public async Task ListedSweeps_AreNewestFirst_AndBelongToOneDefinitionAndTenant()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var clock = new StepClock(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var (service, _) = Open(clock: clock);

        var first = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70, 95], [0.5]), ct);
        var second = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [60, 85, 90], [0.5]), ct);
        var list = await service.ListExperimentsAsync(Tenant, Company, saved.DefinitionId, ct);

        list!.DefinitionId.Should().Be(saved.DefinitionId);
        list.Unreadable.Should().Be(0);
        list.Experiments.Select(experiment => experiment.ExperimentId).Should().Equal(second!.ExperimentId, first!.ExperimentId);
        var latest = list.Experiments[0];
        latest.Combinations.Should().Be(3);
        latest.CombinationsFailed.Should().Be(0);
        latest.From.Should().Be(Start);
        latest.To.Should().Be(End);
        latest.DatasetIdentity.Should().Be(StrategyBuilderSweepExperiment.UnpinnedDataset);
        latest.BestObjective.Should().Be(second.Runs![second.BestRun!.Value].Objective);
        latest.DeflatedSharpe.Should().Be(second.Selection!.DeflatedSharpe);

        (await service.ListExperimentsAsync("other-tenant", Company, saved.DefinitionId, ct)).Should().BeNull("another tenant has neither the definition nor its sweeps");
        (await service.GetExperimentAsync("other-tenant", Company, saved.DefinitionId, first.ExperimentId!, ct)).Should().BeNull();
        (await service.ListExperimentsAsync(Tenant, Company, "never-saved", ct)).Should().BeNull();
        (await service.GetExperimentAsync(Tenant, Company, saved.DefinitionId, "../escape", ct)).Should().BeNull();
    }

    [Fact]
    public async Task SavedDefinitionWithNoSweeps_ListsEmpty()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();

        var list = await service.ListExperimentsAsync(Tenant, Company, saved.DefinitionId, ct);

        list!.Experiments.Should().BeEmpty();
        list.Unreadable.Should().Be(0);
    }

    [Fact]
    public async Task SweepThatCannotBeKept_StillReturnsItsResult_WithAWarning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, trials) = Open();
        // A file where the sweeps' folder should be: every attempt to keep a sweep fails.
        Directory.CreateDirectory(Path.GetDirectoryName(SweepsRoot)!);
        await File.WriteAllTextAsync(SweepsRoot, "in the way", ct);

        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70, 95], [0.5]), ct);

        response!.Error.Should().BeNull();
        response.Runs.Should().HaveCount(2).And.OnlyContain(run => run.Summary != null);
        response.ExperimentId.Should().BeNull();
        response.Warnings.Should().Contain(StrategyBuilderTrialService.ExperimentNotKeptWarning);
        response.Selection.Should().NotBeNull();
        (await trials.ReadAsync(Tenant, Company, saved.DefinitionId, ct)).DistinctTrials.Should().Be(2, "the variants are still counted");
    }

    [Fact]
    public async Task SweepPastTheLimit_IsNotKept_AndSaysSo()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();
        var first = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70], [0.5]), ct);
        var directory = Path.GetDirectoryName(Directory.GetFiles(SweepsRoot, "sweep-*.json", SearchOption.AllDirectories).Single())!;
        for (var i = 1; i < StrategyBuilderSweepExperimentStore.MaxExperimentsPerDefinition; i++)
            await File.WriteAllTextAsync(Path.Combine(directory, FormattableString.Invariant($"sweep-filler-{i}.json")), "{}", ct);

        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [95], [0.5]), ct);
        var list = await service.ListExperimentsAsync(Tenant, Company, saved.DefinitionId, ct);

        response!.Runs.Should().ContainSingle();
        response.ExperimentId.Should().BeNull();
        response.Warnings.Should().Contain(StrategyBuilderTrialService.ExperimentLimitWarning);
        list!.Experiments.Should().ContainSingle().Which.ExperimentId.Should().Be(first!.ExperimentId);
        list.Unreadable.Should().Be(StrategyBuilderSweepExperimentStore.MaxExperimentsPerDefinition - 1, "the filler files are not experiments");
    }

    [Fact]
    public async Task TamperedOrMisplacedFile_IsUnreadable_NotShown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open();
        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, [70, 95], [0.5]), ct);
        var file = Directory.GetFiles(SweepsRoot, "sweep-*.json", SearchOption.AllDirectories).Single();
        var json = await File.ReadAllTextAsync(file, ct);
        await File.WriteAllTextAsync(file, json.Replace("\"objective\":\"RuleContribution\"", "\"objective\":\"NetPnl\"", StringComparison.Ordinal), ct);

        var list = await service.ListExperimentsAsync(Tenant, Company, saved.DefinitionId, ct);

        list!.Experiments.Should().BeEmpty();
        list.Unreadable.Should().Be(1);
        (await service.GetExperimentAsync(Tenant, Company, saved.DefinitionId, response!.ExperimentId!, ct))
            .Should().BeNull("a record that no longer hashes to its content is not vouched for");
    }

    [Fact]
    public async Task WithoutAnExperimentStore_OrThroughTheUncountedStudy_NothingIsKept()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(), ct);
        var (service, _) = Open(keepExperiments: false);
        var request = Sweep(saved.Definition, [70, 95], [0.5]);

        var counted = await service.SweepAsync(Tenant, Company, saved.DefinitionId, request, ct);
        var uncounted = await Research().SweepAsync(request, ct);

        counted!.ExperimentId.Should().BeNull();
        counted.Warnings.Should().NotContain(StrategyBuilderTrialService.ExperimentNotKeptWarning);
        uncounted.ExperimentId.Should().BeNull();
        service.RetainsExperiments.Should().BeFalse();
        (await service.ListExperimentsAsync(Tenant, Company, saved.DefinitionId, ct)).Should().BeNull();
        Directory.Exists(SweepsRoot).Should().BeFalse();
    }

    [Fact]
    public void FromSweep_PinsTheSealedDatasetEveryScoredRunVerified_AndOtherwiseMarksItUnpinned()
    {
        var definition = Definition();
        var request = Sweep(definition, [70, 95], [0.5]) with { Backtest = Backtest(definition) with { WorkingSetId = "ws-1" } };
        var trials = new StrategyBuilderSweepTrialScope("dip", 2, 0, 0, true, 2);
        StrategyBuilderResearchRun Scored(double threshold, string? dataset) =>
            new(new Dictionary<string, double> { ["threshold"] = threshold, ["size"] = 0.5 }, 1d, Summary())
            {
                WorkingSet = dataset is null ? null : new ResearchWorkingSetEvidence("ws-1", "Weeks", dataset, Start.ToDateTime(TimeOnly.MinValue), DateTimeOffset.UnixEpoch, 1, [], "unknown"),
                DataSources = [new StrategyBuilderDataSource("DIP", "ALPHA", threshold > 80 ? 15 : 14)]
            };
        var failed = new StrategyBuilderResearchRun(new Dictionary<string, double> { ["threshold"] = 99, ["size"] = 0.5 }, Error: "no bars");
        var at = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        var pinned = StrategyBuilderSweepExperiment.FromSweep("e", "dip", at, request,
            new StrategyBuilderSweepResponse(new StrategyBuilderValidation(true, []), Runs: [Scored(70, "abc"), Scored(95, "abc"), failed]), trials);
        var mixed = StrategyBuilderSweepExperiment.FromSweep("e", "dip", at, request,
            new StrategyBuilderSweepResponse(new StrategyBuilderValidation(true, []), Runs: [Scored(70, "abc"), Scored(95, "def")]), trials);
        var unverified = StrategyBuilderSweepExperiment.FromSweep("e", "dip", at, request,
            new StrategyBuilderSweepResponse(new StrategyBuilderValidation(true, []), Runs: [Scored(70, null)]), trials);

        pinned.DatasetIdentity.Should().Be("abc", "the failed run read nothing to verify");
        pinned.WorkingSetId.Should().Be("ws-1");
        pinned.Warnings.Should().NotContain(StrategyBuilderSweepExperiment.MixedDatasetWarning);
        pinned.DataSources.Should().Equal(new StrategyBuilderDataSource("DIP", "ALPHA", 15));
        mixed.DatasetIdentity.Should().Be(StrategyBuilderSweepExperiment.UnpinnedDataset);
        mixed.Warnings.Should().Contain(StrategyBuilderSweepExperiment.MixedDatasetWarning);
        unverified.DatasetIdentity.Should().Be(StrategyBuilderSweepExperiment.UnpinnedDataset);
        unverified.Warnings.Should().Contain(StrategyBuilderSweepExperiment.MixedDatasetWarning);
    }

    private static byte[] ExperimentBytes(byte[] file)
    {
        using var document = JsonDocument.Parse(file);
        return Encoding.UTF8.GetBytes(document.RootElement.GetProperty("experiment").GetRawText());
    }

    private static byte[] Envelope(int version, byte[] payload, string? hash = null) =>
        Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{{\"schemaVersion\":{version},\"contentHash\":\"{hash ?? Sha256Digest.Compute(payload)}\",\"experiment\":{Encoding.UTF8.GetString(payload)}}}"));

    private (StrategyBuilderTrialService Service, StrategyBuilderTrialLedger Ledger) Open(bool keepExperiments = true, TimeProvider? clock = null)
    {
        var backtests = Backtests();
        var ledger = new StrategyBuilderTrialLedger(_root);
        return (new StrategyBuilderTrialService(
            new StrategyDefinitionStore(_root), ledger, backtests, new StrategyBuilderResearchService(backtests),
            keepExperiments ? new StrategyBuilderSweepExperimentStore(_root) : null, clock, NullLogger<StrategyBuilderTrialService>.Instance), ledger);
    }

    private StrategyBuilderBacktestService Backtests() => new(
        _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions())), _root);

    private StrategyBuilderResearchService Research() => new(Backtests());

    private static StrategyBuilderSweepRequest Sweep(StrategyDefinition definition, double[] thresholds, double[] sizes) =>
        new(Backtest(definition), [new("threshold", thresholds), new("size", sizes)]);

    private static StrategyBuilderBacktestRequest Backtest(StrategyDefinition? definition) =>
        new(definition, Start, End, InitialCash: 100_000m, MaxParticipationRate: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m,
            SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    private static StrategyBuilderBacktestSummary Summary() =>
        new(100_000m, 100_000m, 0m, 0m, 0m, 0d, 0m, 0, null, 0m, 0m, 0, 15);

    private static StrategyDefinition Definition() => new()
    {
        Name = "Buy the weekly dip",
        Instruments = [new() { Alias = "X", Symbol = "DIP" }],
        Parameters = new Dictionary<string, double> { ["threshold"] = 70, ["size"] = 0.5 },
        Rules =
        [
            new()
            {
                Name = "dip",
                Entry = "X.close < threshold",
                Notional = "size * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
            }
        ]
    };

    private async Task<StrategyBuilderSavedDefinition> SaveAsync(StrategyDefinition definition, CancellationToken ct)
    {
        var (status, saved) = await new StrategyDefinitionStore(_root).SaveAsync(Tenant, Company, "researcher", definition, null, null, ct);
        status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        return saved!;
    }

    private async Task StoreWeeksAsync(CancellationToken ct)
    {
        decimal[] exitPrices = [101, 102, 99];
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var week = 0; week < exitPrices.Length; week++)
        {
            for (var day = 0; day < 5; day++)
            {
                var price = day switch { 0 => 80m, 1 => 100m, _ => exitPrices[week] };
                csv.Append(CultureInfo.InvariantCulture, $"{Start.AddDays(7 * week + day):yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
            }
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, "DIP", "ALPHA", HistoricalPriceBasis.Raw);
        var directory = Directory.CreateDirectory(Path.Combine(_root, "DIP", "HistoricalBar"));
        var lines = bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, "ALPHA", bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions));
        await File.WriteAllLinesAsync(Path.Combine(directory.FullName, "bars_alpha_2021-03-01.jsonl"), lines, ct);
    }

    /// <summary>A clock that moves a minute every time it is read, so each kept sweep is later than the last.</summary>
    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            _now = _now.AddMinutes(1);
            return _now;
        }
    }
}
