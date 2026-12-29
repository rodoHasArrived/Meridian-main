using System.Globalization;
using System.Text;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Offline research continuity: a strategy builder run bound to a sealed research working set reads
/// only local, sealed data (no provider, no network), records the verified dataset identity, and is
/// refused rather than silently run when the stored data has drifted from the seal. All data is
/// synthetic and lives in an isolated temporary root.
/// </summary>
public sealed class ResearchWorkingSetReplayTests : IDisposable
{
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-working-set-replay-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2021, 3, 1), 40);

    public ResearchWorkingSetReplayTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task RunAgainstASealedWorkingSet_RecordsItsIdentity_AndProducesTheSameNumbersAsTheDataRoot()
    {
        var barFile = await ImportAsync("XYZ");
        // The imported file is named for its first session, before the sealed range starts.
        var from = _sessions[5];
        var to = _sessions[^1];
        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = _dataRoot })
            .SealAsync(new ResearchWorkingSetRequest("XYZ spring", ["XYZ"], from, to), "researcher-1");
        manifest.Entries.Should().ContainSingle().Which.RelativePath.Should().Be(
            Path.GetRelativePath(_dataRoot, barFile).Replace('\\', '/'));

        var bound = await Service().RunAsync(Request(from, to) with { WorkingSetId = manifest.WorkingSetId });
        var unbound = await Service().RunAsync(Request(from, to));

        bound.Error.Should().BeNull();
        bound.WorkingSet.Should().NotBeNull();
        bound.WorkingSet!.WorkingSetId.Should().Be(manifest.WorkingSetId);
        bound.WorkingSet.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        bound.WorkingSet.PartitionsVerified.Should().Be(1);
        bound.WorkingSet.UsageRights.Should().Be(nameof(ResearchWorkingSetUsageRights.NotEstablished));
        unbound.WorkingSet.Should().BeNull();
        bound.Summary.Should().BeEquivalentTo(unbound.Summary, "binding a run to a working set changes what it may read, not its numbers");
    }

    [Fact]
    public async Task RunAgainstAWorkingSetWhoseDataChanged_IsRefused_NotRunOnTheChangedData()
    {
        var barFile = await ImportAsync("XYZ");
        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = _dataRoot })
            .SealAsync(new ResearchWorkingSetRequest("XYZ", ["XYZ"], _sessions[0], _sessions[^1]), "researcher-1");

        // The stored history is rewritten after sealing (for example, a re-import with revised closes).
        await File.AppendAllTextAsync(barFile, "\n");

        var response = await Service().RunAsync(Request(_sessions[0], _sessions[^1]) with { WorkingSetId = manifest.WorkingSetId });

        response.Summary.Should().BeNull();
        response.Error.Should().Contain("Research working set check failed").And.Contain("no longer matches");
    }

    [Fact]
    public async Task RunOutsideTheWorkingSet_IsRefused()
    {
        await ImportAsync("XYZ");
        await ImportAsync("ABC");
        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = _dataRoot })
            .SealAsync(new ResearchWorkingSetRequest("ABC only", ["ABC"], _sessions[0], _sessions[^1]), "researcher-1");

        var response = await Service().RunAsync(Request(_sessions[0], _sessions[^1]) with { WorkingSetId = manifest.WorkingSetId });

        response.Summary.Should().BeNull();
        response.Error.Should().Contain("does not cover XYZ");
    }

    [Fact]
    public async Task Warmup_VerifiesAndReadsTheSealedPartitionsBeforeTheWindow()
    {
        await ImportDailyPartitionsAsync("XYZ");
        var manifest = await SealAsync(_sessions[0], _sessions[^1]);

        var result = await RunWarmedUpAsync(manifest.WorkingSetId, warmupFrom: _sessions[0]);

        result.ResearchWorkingSet!.PartitionsVerified.Should().Be(_sessions.Count, "each warm-up day is a partition of its own");
        var warmup = result.BiasDisclosure!.Items.Single(static item => item.Code == "warm-up");
        warmup.Severity.Should().Be(BiasSeverity.Info);
        warmup.Detail.Should().Contain("25 event(s) on 25 session(s)").And.Contain($"the first on {_sessions[0]:yyyy-MM-dd}");
    }

    [Fact]
    public async Task Warmup_WhoseSealedPartitionChanged_IsRefused()
    {
        await ImportDailyPartitionsAsync("XYZ");
        var manifest = await SealAsync(_sessions[0], _sessions[^1]);
        await File.AppendAllTextAsync(DailyPartition("XYZ", 3), "\n");

        var run = () => RunWarmedUpAsync(manifest.WorkingSetId, warmupFrom: _sessions[0]);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer matches*");
    }

    [Theory]
    [InlineData(20, 5)] // the set covers part of the requested warm-up
    [InlineData(25, 0)] // the set starts with the window
    public async Task Warmup_BeforeTheSealedRange_IsCutShort_AndSaysSo(int sealedFrom, int warmupSessions)
    {
        await ImportDailyPartitionsAsync("XYZ");
        var manifest = await SealAsync(_sessions[sealedFrom], _sessions[^1]);

        var result = await RunWarmedUpAsync(manifest.WorkingSetId, warmupFrom: _sessions[0]);

        var warmup = result.BiasDisclosure!.Items.Single(static item => item.Code == "warm-up");
        warmup.Severity.Should().Be(BiasSeverity.Caution);
        warmup.Detail.Should().Contain($"The sealed working set starts on {_sessions[sealedFrom]:yyyy-MM-dd}");
        warmup.Detail.Should().Contain(warmupSessions > 0
            ? $"{warmupSessions} event(s) on {warmupSessions} session(s), the first on {_sessions[sealedFrom]:yyyy-MM-dd}"
            : "started cold");
    }

    [Fact]
    public async Task Warmup_WithAnUnsealedPartitionInsideTheSealedRange_IsRefused()
    {
        await ImportDailyPartitionsAsync("XYZ");
        var late = DailyPartition("XYZ", 3);
        var bar = await File.ReadAllTextAsync(late);
        File.Delete(late);
        var manifest = await SealAsync(_sessions[0], _sessions[^1]);
        await File.WriteAllTextAsync(late, bar);

        var run = () => RunWarmedUpAsync(manifest.WorkingSetId, warmupFrom: _sessions[0]);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*were not sealed*");
    }

    /// <summary>
    /// Splits the imported history into one dated file per session, as daily collection stores it.
    /// The importer's single file has no date the working set can read, so it is always in scope.
    /// </summary>
    private async Task ImportDailyPartitionsAsync(string symbol)
    {
        var imported = await ImportAsync(symbol);
        var bars = await File.ReadAllLinesAsync(imported);
        File.Delete(imported);
        bars.Should().HaveCount(_sessions.Count);
        for (var i = 0; i < bars.Length; i++)
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(imported)!, $"{_sessions[i]:yyyy-MM-dd}.jsonl"), bars[i] + "\n");
    }

    private string DailyPartition(string symbol, int session) =>
        Directory.EnumerateFiles(Path.Combine(_dataRoot, symbol), $"{_sessions[session]:yyyy-MM-dd}.jsonl", SearchOption.AllDirectories).Single();

    private Task<ResearchWorkingSetManifest> SealAsync(DateOnly from, DateOnly to) =>
        new FileResearchWorkingSetStore(new StorageOptions { RootPath = _dataRoot })
            .SealAsync(new ResearchWorkingSetRequest("XYZ", ["XYZ"], from, to), "researcher-1");

    /// <summary>The window opens on session 25.</summary>
    private Task<BacktestResult> RunWarmedUpAsync(string workingSetId, DateOnly warmupFrom) =>
        new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())).RunAsync(
            new BacktestRequest(_sessions[25], _sessions[^1], Symbols: ["XYZ"], DataRoot: _dataRoot, AdjustForCorporateActions: false)
            {
                ResearchWorkingSetId = workingSetId,
                WarmupFrom = warmupFrom
            },
            new ComposedStrategy(StrategyDefinitionExamples.MeanReversionDip("XYZ")));

    private StrategyBuilderBacktestRequest Request(DateOnly from, DateOnly to) =>
        new(StrategyDefinitionExamples.MeanReversionDip("XYZ"), from, to, CommissionPerShare: 0m, CommissionMinimum: 0m, SlippageBasisPoints: 0m);

    private StrategyBuilderBacktestService Service() =>
        new(_ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())), _dataRoot);

    private async Task<string> ImportAsync(string symbol)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = Math.Round(100m + 4m * (decimal)Math.Sin(i * 0.9), 2);
            csv.Append(CultureInfo.InvariantCulture,
                $"{_sessions[i]:yyyy-MM-dd},{price},{price + 0.05m},{price - 0.05m},{price},1000000\n");
        }

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        var result = await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
        return result.Path;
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
