using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>What the background study store refuses to read, refuses to serve and removes.</summary>
public sealed class StrategyBuilderStudyRunStoreTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("meridian-study-store-").FullName;
    private readonly StrategyBuilderStudyRunStore _store;

    public StrategyBuilderStudyRunStoreTests() => _store = new StrategyBuilderStudyRunStore(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task DamagedAndMisplacedRecords_AreCounted_AndLeftAsTheyAre()
    {
        var good = Record(0);
        var misplaced = Record(1);
        await _store.WriteAsync(good, default);
        await _store.WriteAsync(misplaced with { TenantId = "tenant-b" }, default);
        var mine = PathOf(good);
        var directory = Path.GetDirectoryName(mine)!;
        var theirs = Directory.GetFiles(_root, $"{misplaced.RunId}.json", SearchOption.AllDirectories).Single();
        // Another tenant's record copied in, a record under another name, a damaged one and a later format.
        File.Copy(theirs, Path.Combine(directory, $"{misplaced.RunId}.json"));
        File.Copy(mine, Path.Combine(directory, $"{Guid.NewGuid():N}.json"));
        var damaged = Path.Combine(directory, $"{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(damaged, "{\"version\":1");
        await _store.WriteAsync(Record(2) with { Version = 2 }, default);

        var (records, unreadable) = await _store.ListAsync("tenant", "company", default);

        records.Should().ContainSingle().Which.RunId.Should().Be(good.RunId);
        unreadable.Should().Be(4);
        (await File.ReadAllTextAsync(damaged)).Should().Be("{\"version\":1");
        (await _store.ListAllAsync(throwOnReadFailure: true, default)).Select(record => record.TenantId).Should().BeEquivalentTo("tenant", "tenant-b");
        (await _store.ReadAsync("tenant", "company", misplaced.RunId, default)).Should().Be(((StrategyBuilderStudyRunRecord?)null, true));
    }

    [Fact]
    public async Task Result_IsServedOnlyWhileItIsTheOneStored()
    {
        var record = Record(0);
        await _store.WriteAsync(record, default);
        byte[] result = [.. "{\"validation\":null}"u8];
        record = record with { ResultSha256 = await _store.WriteResultAsync(record, result, default) };

        (await _store.ReadResultAsync(record, default)).Should().Equal(result);
        await File.WriteAllTextAsync(PathOf(record).Replace(".json", ".result.json", StringComparison.Ordinal), "{\"validation\":1234}");
        (await _store.ReadResultAsync(record, default)).Should().BeNull();
        _store.DeleteResult(record);
        (await _store.ReadResultAsync(record, default)).Should().BeNull();
        var tooLarge = () => _store.WriteResultAsync(record, new byte[StrategyBuilderStudyRunStore.MaxResultBytes + 1], default);
        await tooLarge.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Prune_KeepsTheLatestFinished_AndEveryOutstandingAndUnreadableRecord()
    {
        var outstanding = Record(-100) with { Status = StrategyBuilderStudyRunStatus.Queued };
        await _store.WriteAsync(outstanding, default);
        await _store.WriteAsync(Record(-99) with { Version = 9 }, default);
        var finished = Enumerable.Range(0, StrategyBuilderStudyRunStore.MaxFinished + 3).Select(Record).ToArray();
        foreach (var record in finished)
        {
            var hash = await _store.WriteResultAsync(record, [1], default);
            await _store.WriteAsync(record with { Status = StrategyBuilderStudyRunStatus.Completed, ResultSha256 = hash }, default);
        }

        await _store.PruneAsync("tenant", "company", default);

        var (records, unreadable) = await _store.ListAsync("tenant", "company", default);
        records.Select(record => record.RunId).Should().Equal(finished.Skip(3).Select(record => record.RunId).Prepend(outstanding.RunId));
        unreadable.Should().Be(1);
        Directory.GetFiles(_root, "*.result.json", SearchOption.AllDirectories).Should().HaveCount(StrategyBuilderStudyRunStore.MaxFinished);

        File.Delete(PathOf(finished[^1]));
        _store.DeleteOrphanResults();
        Directory.GetFiles(_root, "*.result.json", SearchOption.AllDirectories).Should().HaveCount(StrategyBuilderStudyRunStore.MaxFinished - 1);
    }

    [Theory]
    [InlineData("../../definitions/abc")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("0F8FAD5BD9CB469FA16570867728950E")]
    [InlineData("")]
    public async Task IdentifiersNotInTheStoredForm_NeverBecomeAPath(string runId)
    {
        (await _store.ReadAsync("tenant", "company", runId, default)).Should().Be(((StrategyBuilderStudyRunRecord?)null, false));
        var write = () => _store.WriteAsync(Record(0) with { RunId = runId }, default);
        await write.Should().ThrowAsync<ArgumentException>();
    }

    private string PathOf(StrategyBuilderStudyRunRecord record) =>
        Directory.GetFiles(_root, $"{record.RunId}.json", SearchOption.AllDirectories).First(path => path.Contains(
            StrategyDefinitionStore.ScopeKey(record.TenantId, record.CompanyId), StringComparison.Ordinal));

    private static StrategyBuilderStudyRunRecord Record(int minute) => new(
        1, Guid.NewGuid().ToString("N"), "tenant", "company", StrategyBuilderStudyRunStatus.Failed, "researcher", Noon.AddMinutes(minute),
        new StrategyBuilderWalkForwardRequest(
            new StrategyBuilderBacktestRequest(StrategyDefinitionExamples.MeanReversionDip(), new(2024, 1, 1), new(2024, 12, 31)), null, 100, 50),
        2, 4, FinishedAt: Noon.AddMinutes(minute));
}
