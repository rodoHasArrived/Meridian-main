using FluentAssertions;
using Meridian.Storage;
using AtomicFileWriter = Meridian.Storage.Archival.AtomicFileWriter;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Tier migration must not move a partition an active research working set sealed: the move deletes
/// the source, the working set then reads it as missing, and the replay gate refuses every run bound
/// to it. Copies keep their source and stay allowed. All data is synthetic in an isolated root.
/// </summary>
public sealed class ResearchWorkingSetTierMigrationTests : IDisposable
{
    private static readonly DateOnly Day = new(2024, 1, 2);
    private const string Payload = "{\"symbol\":\"AAPL\",\"price\":185.6400,\"size\":100}\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"ws-tier-{Guid.NewGuid():N}");
    private readonly string _warm;
    private readonly StorageOptions _options;

    public ResearchWorkingSetTierMigrationTests()
    {
        _warm = Path.Combine(_root, "warm");
        Directory.CreateDirectory(_warm);
        _options = new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers = [new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "jsonl", Compression = CompressionCodec.Gzip }]
            }
        };
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the synthetic root.
        }
    }

    private string Partition(string symbol) => Path.Combine(_root, symbol, "Trade", $"{Day:yyyy-MM-dd}.jsonl");

    [Fact]
    public async Task Move_KeepsASealedPartition_InPlace_AndTheWorkingSetStaysIntact()
    {
        var aapl = Write("AAPL");
        var msft = Write("MSFT");
        var store = new FileResearchWorkingSetStore(_options);
        var set = await store.SealAsync(new ResearchWorkingSetRequest("Q1 momentum", ["AAPL"], Day, Day), "researcher");

        var result = await new TierMigrationService(_options).MigrateAsync(_root, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        File.Exists(aapl).Should().BeTrue("a sealed partition is not moved");
        File.Exists(msft).Should().BeFalse("an unsealed partition still moves");
        var skipped = result.Skipped.Should().ContainSingle().Subject;
        skipped.SourcePath.Should().Be(aapl);
        skipped.WorkingSetIds.Should().Equal(set.WorkingSetId);
        skipped.Reason.Should().Contain(set.WorkingSetId);

        (await store.VerifyAsync(set.WorkingSetId))!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);
        (await new MarketDataTierTransitionLog(_root).ReadAllAsync())
            .Should().ContainSingle(receipt => receipt.LogicalPath == "MSFT/Trade/2024-01-02.jsonl", "a skipped partition leaves no transition receipt");
    }

    [Fact]
    public async Task Copy_OfASealedPartition_IsAllowed_BecauseTheSourceStays()
    {
        var aapl = Write("AAPL");
        var store = new FileResearchWorkingSetStore(_options);
        var set = await store.SealAsync(new ResearchWorkingSetRequest("Q1", ["AAPL"], Day, Day), "researcher");

        var result = await new TierMigrationService(_options).MigrateAsync(aapl, StorageTier.Warm, new MigrationOptions(DeleteSource: false, VerifyChecksum: true));

        result.Success.Should().BeTrue();
        result.Skipped.Should().BeEmpty();
        File.Exists(aapl).Should().BeTrue();
        File.Exists(Path.Combine(_warm, "AAPL", "Trade", "2024-01-02.jsonl.gz")).Should().BeTrue();
        (await store.VerifyAsync(set.WorkingSetId))!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);
    }

    [Fact]
    public async Task RetiringTheWorkingSet_AllowsTheMove()
    {
        var aapl = Write("AAPL");
        var store = new FileResearchWorkingSetStore(_options);
        var set = await store.SealAsync(new ResearchWorkingSetRequest("Q1", ["AAPL"], Day, Day), "researcher");
        var migration = new TierMigrationService(_options);
        (await migration.MigrateAsync(aapl, StorageTier.Warm, new MigrationOptions(DeleteSource: true))).Skipped.Should().ContainSingle();

        await store.RetireAsync(set.WorkingSetId, "Study closed", "researcher");
        var result = await migration.MigrateAsync(aapl, StorageTier.Warm, new MigrationOptions(DeleteSource: true));

        result.Skipped.Should().BeEmpty();
        File.Exists(aapl).Should().BeFalse();
    }

    [Fact]
    public async Task UnreadableManifest_MeansSealingIsUnknown_SoNothingIsMoved()
    {
        var aapl = Write("AAPL");
        var directory = FileResearchWorkingSetStore.DirectoryFor(_root);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "ws-corrupt.json"), "{ not json");

        var result = await new TierMigrationService(_options).MigrateAsync(aapl, StorageTier.Warm, new MigrationOptions(DeleteSource: true));

        result.Success.Should().BeTrue("a kept partition is not a failure");
        File.Exists(aapl).Should().BeTrue("unknown sealing is never read as unsealed");
        result.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("cannot be read");
    }

    [Fact]
    public async Task WorkingSetSealedDuringTheMove_KeepsTheSource_AndRecordsAVerifiedCopy()
    {
        // Time-of-check vs time-of-use: the migration lists the file before the working set exists,
        // and the working set is sealed after the verified copy is written but before the delete.
        var aapl = Write("AAPL");
        var store = new FileResearchWorkingSetStore(_options);
        var targetDirectory = Path.Combine(_warm, "AAPL", "Trade");
        string? sealedId = null;
        var previous = AtomicFileWriter.DirectorySyncFaultInjector.Value;
        try
        {
            AtomicFileWriter.DirectorySyncFaultInjector.Value = path =>
            {
                if (sealedId is null && string.Equals(Path.GetFullPath(path), targetDirectory, StringComparison.Ordinal))
                {
                    sealedId = "pending";
                    sealedId = Task.Run(() => store.SealAsync(new ResearchWorkingSetRequest("Late", ["AAPL"], Day, Day), "researcher"))
                        .GetAwaiter().GetResult().WorkingSetId;
                }
                return null;
            };

            var result = await new TierMigrationService(_options).MigrateAsync(aapl, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        }
        finally
        {
            AtomicFileWriter.DirectorySyncFaultInjector.Value = previous;
        }

        sealedId.Should().NotBeNull().And.NotBe("pending");
        File.Exists(aapl).Should().BeTrue("the source is kept once a working set depends on it");
        var receipt = (await new MarketDataTierTransitionLog(_root).ReadAllAsync()).Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be(MarketDataTierTransitionOutcome.CopiedVerified);
        receipt.SourceRetained.Should().BeTrue();
        receipt.Detail.Should().Contain(sealedId!);
        (await store.VerifyAsync(sealedId!))!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);
    }

    [Fact]
    public async Task InvalidEvidenceDirectoryAfterAnEmptyRead_RefusesTheMove()
    {
        var migration = new TierMigrationService(_options);
        var options = new MigrationOptions(DeleteSource: true);
        (await migration.MigrateAsync(Write("AAPL"), StorageTier.Warm, options)).Success.Should().BeTrue();
        var source = Write("MSFT");
        await File.WriteAllTextAsync(FileResearchWorkingSetStore.DirectoryFor(_root), "not a directory");

        var result = await migration.MigrateAsync(source, StorageTier.Warm, options);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("working-set evidence");
        File.Exists(source).Should().BeTrue();
    }

    [Fact]
    public async Task DirectoryWithManifestName_InvalidatesEmptySealCoverage()
    {
        var index = new ResearchWorkingSetSealedPartitions(_options);
        (await index.ReadAsync()).IsComplete.Should().BeTrue();
        Directory.CreateDirectory(Path.Combine(FileResearchWorkingSetStore.DirectoryFor(_root), "ws-invalid.json"));

        (await index.ReadAsync()).IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task SealedIndex_NoticesANewManifestWithoutBeingTold()
    {
        Write("AAPL");
        var sealedIndex = new ResearchWorkingSetSealedPartitions(_options);
        (await sealedIndex.ReadAsync()).SealedBy.Should().BeEmpty();

        var set = await new FileResearchWorkingSetStore(_options).SealAsync(new ResearchWorkingSetRequest("Late", ["AAPL"], Day, Day), "researcher");

        (await sealedIndex.ReadAsync()).SealedBy.Should().ContainKey("AAPL/Trade/2024-01-02.jsonl")
            .WhoseValue.Should().Equal(set.WorkingSetId);
    }

    private string Write(string symbol)
    {
        var path = Partition(symbol);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Payload.Replace("AAPL", symbol, StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-400));
        return path;
    }
}
