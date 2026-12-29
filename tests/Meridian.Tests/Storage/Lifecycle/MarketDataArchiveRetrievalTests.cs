using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Retrieval of archived market data back to its original location. The failure modes under guard:
/// a retrieval that overwrites or removes data, an altered or unverifiable archive presented as the
/// original, a retrieval executed against a preview the operator did not review, a partially written
/// file left where readers would treat it as the partition, and a tampered receipt used to write
/// outside storage. All data is synthetic and lives in an isolated temporary root.
/// </summary>
public sealed class MarketDataArchiveRetrievalTests : IDisposable
{
    private const string Logical = "AAPL/Trade/2024-01-02.jsonl";
    private const string AaplPayload =
        "{\"symbol\":\"AAPL\",\"price\":185.6400,\"size\":100,\"ts\":\"2024-01-02T14:30:00Z\"}\n" +
        "{\"symbol\":\"AAPL\",\"price\":185.6500,\"size\":250,\"ts\":\"2024-01-02T14:30:01Z\"}\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"archive-retrieval-{Guid.NewGuid():N}");
    private readonly string _hot;
    private readonly string _warm;
    private readonly StorageOptions _options;

    public MarketDataArchiveRetrievalTests()
    {
        _hot = Path.Combine(_root, "hot");
        _warm = Path.Combine(_root, "warm");
        Directory.CreateDirectory(_hot);
        Directory.CreateDirectory(_warm);
        _options = new StorageOptions
        {
            RootPath = _root,
            RetentionDays = 30,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "jsonl", Compression = CompressionCodec.Gzip }
                ]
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

    private string HotPath => Path.Combine(_hot, "AAPL", "Trade", "2024-01-02.jsonl");
    private string WarmPath => Path.Combine(_warm, "AAPL", "Trade", "2024-01-02.jsonl.gz");

    [Fact]
    public async Task Preview_IsReadOnly_AndBindsToTheArchiveReceipt()
    {
        await ArchiveAsync();
        var archiveBytes = await File.ReadAllBytesAsync(WarmPath);

        var preview = await Service().PreviewAsync(Logical);

        preview.Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.Retrievable);
        preview.CanRetrieve.Should().BeTrue();
        preview.ReceiptId.Should().NotBeNullOrEmpty();
        preview.ArchiveRelativePath.Should().Be("warm/AAPL/Trade/2024-01-02.jsonl.gz");
        preview.DestinationRelativePath.Should().Be("hot/AAPL/Trade/2024-01-02.jsonl");
        preview.ExpectedSha256.Should().Be(Sha256Digest.Compute(Encoding.UTF8.GetBytes(AaplPayload)));
        preview.ActualSha256.Should().Be(preview.ExpectedSha256);
        preview.Scope!.Symbol.Should().Be("AAPL");

        File.Exists(HotPath).Should().BeFalse("a preview writes nothing");
        (await File.ReadAllBytesAsync(WarmPath)).Should().Equal(archiveBytes);
        File.Exists(MarketDataLifecyclePaths.ArchiveRetrievalReceiptsPath(_root)).Should().BeFalse();
    }

    [Fact]
    public async Task Retrieve_PlacesAVerifiedCopy_KeepsTheArchive_AndReproducesTheOriginalValues()
    {
        // Fixture C (retrieval half): archive, retrieve, compare representative financial values.
        await ArchiveAsync();
        var preview = await Service().PreviewAsync(Logical);

        var result = await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "Re-run Q1 attribution"), "ops-lead");

        result.Status.Should().Be(MarketDataArchiveRetrievalStatus.Retrieved, result.Explanation);
        result.DestinationRelativePath.Should().Be("hot/AAPL/Trade/2024-01-02.jsonl");
        File.Exists(HotPath).Should().BeTrue();
        File.Exists(WarmPath).Should().BeTrue("retrieval copies; the archive is never removed");

        // Independent comparison: read the retrieved file directly, not through the production reader.
        var restored = await File.ReadAllTextAsync(HotPath);
        restored.Should().Be(AaplPayload);
        Prices(restored).Should().Equal(185.6400m, 185.6500m);
        Prices(restored).Sum().Should().Be(371.2900m, "decimal precision survives the round trip");
        MarketDataStorageLocation.Resolve(_options, HotPath).LogicalPath.Should().Be(Logical, "logical identity is unchanged");

        (await new MarketDataArchiveIntegrityChecker(_root).CheckAsync()).Items
            .Should().ContainSingle(item => item.LogicalPath == Logical && item.Status == MarketDataArchiveIntegrityStatus.Verified && item.SourceStillPresent);

        var receipts = await new MarketDataArchiveRetrievalLog(_root).ReadAllAsync();
        receipts.Select(static r => r.Phase).Should().Equal(MarketDataArchiveRetrievalLog.IntentPhase, MarketDataArchiveRetrievalLog.OutcomePhase);
        receipts.Should().OnlyContain(r => r.RetrievalId == result.RetrievalId && r.ArchiveReceiptId == preview.ReceiptId && r.Actor == "ops-lead"
            && r.Reason == "Re-run Q1 attribution");
        receipts[1].Outcome.Should().Be(MarketDataArchiveRetrievalLog.RetrievedOutcome);
        receipts[1].MaterializedSha256.Should().Be(preview.ExpectedSha256);
        MarketDataArchiveRetrievalLog.InterruptedIds(receipts).Should().BeEmpty();

        (await Service().PreviewAsync(Logical)).Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.AlreadyAvailable);
        var again = await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "again"), "ops-lead");
        again.Status.Should().Be(MarketDataArchiveRetrievalStatus.Refused);
    }

    [Fact]
    public async Task Retrieve_RestoresAGzipOriginalAsGzip()
    {
        var source = Path.Combine(_hot, "MSFT", "Trade", "2024-01-02.jsonl.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        const string payload = "{\"symbol\":\"MSFT\",\"price\":370.8700}\n";
        await WriteGzipAsync(source, payload);
        (await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true))).Success.Should().BeTrue();
        File.Exists(source).Should().BeFalse();

        var preview = await Service().PreviewAsync("MSFT/Trade/2024-01-02.jsonl");
        var result = await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest("MSFT/Trade/2024-01-02.jsonl", preview.ReceiptId!, "audit"), "ops");

        result.Status.Should().Be(MarketDataArchiveRetrievalStatus.Retrieved, result.Explanation);
        (await ReadGzipAsync(source)).Should().Be(payload);
    }

    [Fact]
    public async Task Retrieve_WithAStalePreview_WritesNothing()
    {
        // Fixture F analogue: the archive record changed (a later migration) between preview and execution.
        await ArchiveAsync();
        var preview = await Service().PreviewAsync(Logical);
        var latest = (await new MarketDataTierTransitionLog(_root).ReadAllAsync()).Single();
        await new MarketDataTierTransitionLog(_root).AppendAsync(latest with { ReceiptId = "newer", RecordedAtUtc = latest.RecordedAtUtc.AddMinutes(1) });

        var result = await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "reason"), "ops");

        result.Status.Should().Be(MarketDataArchiveRetrievalStatus.StalePreview);
        result.Assessment.ReceiptId.Should().Be("newer");
        File.Exists(HotPath).Should().BeFalse();
        File.Exists(MarketDataLifecyclePaths.ArchiveRetrievalReceiptsPath(_root)).Should().BeFalse("a refused request retains no intent");
    }

    [Fact]
    public async Task AlteredArchive_IsNotRetrieved()
    {
        await ArchiveAsync();
        var preview = await Service().PreviewAsync(Logical);
        await WriteGzipAsync(WarmPath, AaplPayload.Replace("185.6500", "186.6500", StringComparison.Ordinal));

        var refreshed = await Service().PreviewAsync(Logical);
        refreshed.Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.ArchiveAltered);
        refreshed.CanRetrieve.Should().BeFalse();

        var result = await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "reason"), "ops");
        result.Status.Should().Be(MarketDataArchiveRetrievalStatus.Refused);
        File.Exists(HotPath).Should().BeFalse("an altered archive is never presented as the original");
    }

    [Fact]
    public async Task MissingOrUnverifiableArchive_IsNotRetrieved()
    {
        await ArchiveAsync();
        File.Delete(WarmPath);
        (await Service().PreviewAsync(Logical)).Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.ArchiveMissing);

        // An unverified copy whose original was later removed by other means.
        var source = Path.Combine(_hot, "IBM", "Trade", "2024-01-02.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(source, "{\"symbol\":\"IBM\",\"price\":161.0500}\n");
        (await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: false, VerifyChecksum: false))).Success.Should().BeTrue();
        File.Delete(source);

        var preview = await Service().PreviewAsync("IBM/Trade/2024-01-02.jsonl");
        preview.Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.ArchiveUnverifiable);
        var result = await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest("IBM/Trade/2024-01-02.jsonl", preview.ReceiptId!, "reason"), "ops");
        result.Status.Should().Be(MarketDataArchiveRetrievalStatus.Refused);
        File.Exists(source).Should().BeFalse();
    }

    [Fact]
    public async Task NoArchiveRecorded_AndUnsafeLogicalPaths()
    {
        (await Service().PreviewAsync(Logical)).Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.NoArchiveRecorded);
        await FluentActions.Invoking(() => Service().PreviewAsync("../AAPL/Trade/2024-01-02.jsonl")).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Invoking(() => Service().PreviewAsync("/etc/passwd")).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Invoking(() => Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, "r", " "), "ops"))
            .Should().ThrowAsync<ArgumentException>("a reason is required");
    }

    [Fact]
    public async Task TamperedReceipt_PointingOutsideStorageOrAtAnotherPartition_IsRefused()
    {
        await ArchiveAsync();
        var log = new MarketDataTierTransitionLog(_root);
        var receipt = (await log.ReadAllAsync()).Single();

        await log.AppendAsync(receipt with { ReceiptId = "escape", SourceRelativePath = "../outside/AAPL/Trade/2024-01-02.jsonl" });
        var escape = await Service().PreviewAsync(Logical);
        escape.Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.DestinationNotPermitted);
        (await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, "escape", "r"), "ops")).Status
            .Should().Be(MarketDataArchiveRetrievalStatus.Refused);
        Directory.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "outside")).Should().BeFalse();

        await log.AppendAsync(receipt with { ReceiptId = "other", SourceRelativePath = "hot/MSFT/Trade/2024-01-02.jsonl" });
        (await Service().PreviewAsync(Logical)).Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.DestinationNotPermitted);

        await log.AppendAsync(receipt with { ReceiptId = "system", SourceRelativePath = "_lifecycle/AAPL/Trade/2024-01-02.jsonl" });
        (await Service().PreviewAsync(Logical)).Readiness.Should().Be(MarketDataArchiveRetrievalReadiness.DestinationNotPermitted);
    }

    [Fact]
    public async Task AFileThatAppearsBeforePlacement_IsNeverOverwritten()
    {
        await ArchiveAsync();
        var preview = await Service().PreviewAsync(Logical);
        var service = Service();
        const string concurrent = "{\"symbol\":\"AAPL\",\"price\":999.0000}\n";
        service.BeforePlacement = async _ => await File.WriteAllTextAsync(HotPath, concurrent);

        var result = await service.RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "reason"), "ops");

        result.Status.Should().Be(MarketDataArchiveRetrievalStatus.Failed);
        (await File.ReadAllTextAsync(HotPath)).Should().Be(concurrent, "retrieval never overwrites");
        File.Exists(WarmPath).Should().BeTrue();
        NoStagingFiles().Should().BeTrue();
        var receipts = await new MarketDataArchiveRetrievalLog(_root).ReadAllAsync();
        receipts.Last().Outcome.Should().Be(MarketDataArchiveRetrievalLog.FailedOutcome);
    }

    [Fact]
    public async Task CancelledRetrieval_PlacesNothing_AndRecordsTheFailure()
    {
        // Fixture D analogue for retrieval: interrupted before the verified copy is placed.
        await ArchiveAsync();
        var preview = await Service().PreviewAsync(Logical);
        using var cts = new CancellationTokenSource();
        var service = Service();
        service.BeforePlacement = _ =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        await FluentActions.Invoking(() => service.RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "reason"), "ops", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        File.Exists(HotPath).Should().BeFalse("a partial retrieval is never presented as the partition");
        NoStagingFiles().Should().BeTrue();
        File.Exists(WarmPath).Should().BeTrue();
        var receipts = await new MarketDataArchiveRetrievalLog(_root).ReadAllAsync();
        receipts.Last().Outcome.Should().Be(MarketDataArchiveRetrievalLog.FailedOutcome);
        MarketDataArchiveRetrievalLog.InterruptedIds(receipts).Should().BeEmpty();

        // The archive is still retrievable afterwards.
        (await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "retry"), "ops")).Status
            .Should().Be(MarketDataArchiveRetrievalStatus.Retrieved);
    }

    [Fact]
    public async Task IntentWithoutOutcome_IsReportedAsInterrupted_AndUnsupportedSchemaIsRefused()
    {
        var log = new MarketDataArchiveRetrievalLog(_root);
        await log.AppendAsync(new MarketDataArchiveRetrievalReceipt(MarketDataArchiveRetrievalLog.SchemaVersion, "crashed",
            MarketDataArchiveRetrievalLog.IntentPhase, DateTimeOffset.UtcNow, Logical, "r1", "warm/x", "hot/x", new string('a', 64),
            null, null, "ops", "reason", null, null));
        MarketDataArchiveRetrievalLog.InterruptedIds(await log.ReadAllAsync()).Should().Equal("crashed");

        await File.AppendAllTextAsync(log.LogPath, "{\"schemaVersion\":7}\n");
        await FluentActions.Invoking(() => log.ReadAllAsync()).Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task RetrievedCopy_IsStillProtectedByARetainedDependency()
    {
        await ArchiveAsync();
        var preview = await Service().PreviewAsync(Logical);
        (await Service().RetrieveAsync(new MarketDataArchiveRetrievalRequest(Logical, preview.ReceiptId!, "reason"), "ops")).Status
            .Should().Be(MarketDataArchiveRetrievalStatus.Retrieved);
        File.SetLastWriteTimeUtc(HotPath, DateTime.UtcNow.AddDays(-400));
        File.SetLastWriteTimeUtc(WarmPath, DateTime.UtcNow.AddDays(-400));

        var dependency = new MarketDataDependency("strategy-run:q1", "RetainedBacktest", "Q1 backtest", ["AAPL"], new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2));
        var assessor = new MarketDataDispositionAssessor(_options, new FileMarketDataPreservationHoldStore(_root), [new FixedDependencySource([dependency])]);
        var disposition = await assessor.PreviewAsync(new MarketDataRetentionPolicyBasis(30, MarketDataRetentionPolicyAuthority.OperatorWhatIf, "what-if"));

        disposition.Items.Where(item => item.RelativePath.EndsWith("AAPL/Trade/2024-01-02.jsonl", StringComparison.Ordinal)
                || item.RelativePath.EndsWith("AAPL/Trade/2024-01-02.jsonl.gz", StringComparison.Ordinal))
            .Should().HaveCount(2).And.OnlyContain(item => item.Decision == MarketDataDispositionDecision.BlockedByRetainedDependency);
    }

    private MarketDataArchiveRetrievalService Service() => new(_options);

    private TierMigrationService Migration() => new(_options);

    private async Task ArchiveAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HotPath)!);
        await File.WriteAllTextAsync(HotPath, AaplPayload);
        var result = await Migration().MigrateAsync(HotPath, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        File.Exists(HotPath).Should().BeFalse();
    }

    private bool NoStagingFiles() =>
        !Directory.EnumerateFiles(_root, "*.retrieving", SearchOption.AllDirectories).Any();

    private static async Task WriteGzipAsync(string path, string content)
    {
        await using var stream = File.Create(path);
        await using var gzip = new GZipStream(stream, CompressionLevel.Fastest);
        await gzip.WriteAsync(Encoding.UTF8.GetBytes(content));
    }

    private static async Task<string> ReadGzipAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        await using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static decimal[] Prices(string jsonl) => jsonl
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("price").GetDecimal())
        .ToArray();

    private sealed class FixedDependencySource(IReadOnlyList<MarketDataDependency> dependencies) : IMarketDataDependencySource
    {
        public string Name => "fixed";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, dependencies.ToArray()));
    }
}
