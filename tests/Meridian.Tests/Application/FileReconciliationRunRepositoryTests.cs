using FluentAssertions;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Application;

public sealed class FileReconciliationRunRepositoryTests : ReconciliationRunRepositoryContractTests, IDisposable
{
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-recon-runs-{Guid.NewGuid():N}");

    [Fact]
    public async Task SaveAsync_PersistsAcrossNewInstance()
    {
        var detail = BuildDetail("recon-1", "run-1", DateTimeOffset.UtcNow);

        var first = CreateRepository();
        await first.SaveAsync(detail);

        var reopened = CreateRepository();
        var loaded = await reopened.GetByIdAsync("recon-1");

        loaded.Should().NotBeNull();
        loaded!.Summary.RunId.Should().Be("run-1");
        loaded.Summary.ReconciliationRunId.Should().Be("recon-1");
    }

    [Fact]
    public async Task SaveAsync_MergesWritesFromSeparateInstancesSharingTheSameFile()
    {
        // Two instances pointing at the same data directory (e.g. browser workstation + WPF desktop).
        var instanceA = CreateRepository();
        var instanceB = CreateRepository();

        await instanceA.SaveAsync(BuildDetail("recon-a", "run-1", DateTimeOffset.UtcNow));
        // instanceB loaded before A's write; SaveAsync must re-read the snapshot so A's run survives.
        await instanceB.SaveAsync(BuildDetail("recon-b", "run-2", DateTimeOffset.UtcNow));

        var reopened = CreateRepository();
        (await reopened.GetByIdAsync("recon-a")).Should().NotBeNull();
        (await reopened.GetByIdAsync("recon-b")).Should().NotBeNull();
    }

    [Fact]
    public async Task GetByIdAsync_ReflectsRunSavedByAnotherInstanceAfterAnEarlierRead()
    {
        var reader = CreateRepository();
        // Prime the reader with an earlier read so a stale cache (if any) would be populated.
        (await reader.GetByIdAsync("recon-x")).Should().BeNull();

        var writer = CreateRepository();
        await writer.SaveAsync(BuildDetail("recon-x", "run-1", DateTimeOffset.UtcNow));

        // The reader must observe the run written by the other instance, not a cached empty view.
        (await reader.GetByIdAsync("recon-x")).Should().NotBeNull();
    }

    [Fact]
    public async Task ExecuteWithLatestForRunLeaseAsync_HoldsCrossInstanceMutationLeaseThroughCallback()
    {
        var createdAt = new DateTimeOffset(2026, 8, 4, 8, 0, 0, TimeSpan.Zero);
        var leaseOwner = CreateRepository();
        var competingWriter = CreateRepository();
        await leaseOwner.SaveAsync(BuildDetail("reconciliation-leased", "run-leased", createdAt));
        var callbackStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var leasedRead = leaseOwner.ExecuteWithLatestForRunLeaseAsync(
            "run-leased",
            async (latest, ct) =>
            {
                callbackStarted.TrySetResult(true);
                await releaseCallback.Task.WaitAsync(ct);
                return latest!.Summary.ReconciliationRunId;
            });
        await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var competingSave = competingWriter.SaveAsync(
            BuildDetail("reconciliation-competing", "run-leased", createdAt.AddMinutes(1)));
        try
        {
            competingSave.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseCallback.TrySetResult(true);
        }

        (await leasedRead).Should().Be("reconciliation-leased");
        await competingSave;
        (await CreateRepository().GetLatestForRunAsync("run-leased"))!
            .Summary.ReconciliationRunId.Should().Be("reconciliation-competing");
    }

    protected override IReconciliationRunRepository OpenPartition(string partition)
        => new FileReconciliationRunRepository(Path.Combine(_dataRoot, partition), NullLogger<FileReconciliationRunRepository>.Instance);

    [Fact]
    public async Task LegacyDuplicates_PreserveNewestCopyWithinTheSameScope()
    {
        var repository = CreateRepository();
        var path = Path.Combine(_dataRoot, "default", "reconciliation-runs.json");
        await File.WriteAllTextAsync(path, """
            {"runs":[
              {"summary":{"runId":"R","reconciliationRunId":"id","createdAt":"2025-01-02T00:00:00Z"},"matches":[],"breaks":[]},
              {"summary":{"runId":"R","reconciliationRunId":"id","createdAt":"2025-01-01T00:00:00Z"},"matches":[],"breaks":[]}
            ]}
            """);

        var history = await repository.GetHistoryForRunAsync("R");
        history.Should().ContainSingle().Which.CreatedAt.Should().Be(new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("""
        {"runs":[
          {"summary":{"runId":"R","reconciliationRunId":"id"},"matches":[],"breaks":[]},
          {"summary":{"runId":"OTHER","reconciliationRunId":"id"},"matches":[],"breaks":[]}
        ]}
        """)]
    [InlineData("""
        {"runs":[
          {"summary":{"runId":"R","reconciliationRunId":"id"},"matches":[],"breaks":[]},
          {"summary":{"runId":"R","reconciliationRunId":"id","bankEntityId":"00000000-0000-0000-0000-000000000001"},"matches":[],"breaks":[]}
        ]}
        """)]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"runs\":[null]}")]
    [InlineData("{\"runs\":[{\"summary\":{\"runId\":\"R\"},\"matches\":[],\"breaks\":[]}]}")]
    [InlineData("{\"runs\":[{\"summary\":{\"runId\":\"R\",\"reconciliationRunId\":\"id\",\"openBreakCount\":1,\"breakCount\":1},\"matches\":[],\"breaks\":[]}]}")]
    public async Task DamagedHistory_RefusesReadsAndWritesWithoutReplacingEvidence(string damaged)
    {
        var repository = CreateRepository();
        var at = DateTimeOffset.UnixEpoch;
        await repository.SaveAsync(BuildDetail("original", "R", at));
        var path = Path.Combine(_dataRoot, "default", "reconciliation-runs.json");
        var backup = await File.ReadAllBytesAsync(path);
        await File.WriteAllTextAsync(path, damaged);
        var badBytes = await File.ReadAllBytesAsync(path);
        var read = () => CreateRepository().GetByIdAsync("original");
        var save = () => repository.SaveAsync(BuildDetail("later", "R", at.AddDays(1)));
        await read.Should().ThrowAsync<InvalidDataException>();
        await save.Should().ThrowAsync<InvalidDataException>();
        (await File.ReadAllBytesAsync(path)).Should().Equal(badBytes);
        await File.WriteAllBytesAsync(path, backup);
        (await CreateRepository().GetHistoryForRunAsync("R")).Should().ContainSingle().Which.ReconciliationRunId.Should().Be("original");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }
}
