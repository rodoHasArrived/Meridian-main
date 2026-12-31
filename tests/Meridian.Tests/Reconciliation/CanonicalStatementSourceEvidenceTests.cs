using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Core.IO;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.Storage.Archival;
using Meridian.Tests.Infrastructure;
using Meridian.Tests.Reconciliation.Connectors;
using NSubstitute;

namespace Meridian.Tests.Reconciliation;

public sealed class CanonicalStatementSourceEvidenceTests : IDisposable
{
    private readonly string _root = StatementConnectorTestData.CreateTempRoot("statement-source-evidence");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectImport_RetainsExactReplayBytesAcrossRemovalRestartAndConcurrentDuplicates(bool flex)
    {
        var source = flex
            ? StatementConnectorTestData.ReadFixture("ib-flex-sample.xml")
            : Encoding.UTF8.GetBytes("account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\nA1,SPY,1,10,-10,trade,2026-06-02,,USD\n");
        var path = Path.Combine(_root, flex ? "statement.xml" : "statement.csv");
        await File.WriteAllBytesAsync(path, source);
        var request = new BrokerStatementImportRequest(flex ? "ib-flex" : "samplebroker", path, new DateOnly(2026, 6, 30))
        {
            ExternalAccountId = flex ? "U1234567" : "A1"
        };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 4).Select(async _ =>
        {
            await start.Task;
            IBrokerStatementService service = flex
                ? new IbFlexBrokerStatementService(Store())
                : new CsvBrokerStatementService(Store());
            try
            { return await service.ImportAsync(request); }
            catch (StatementAlreadyImportedException) { return null; }
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(attempts);
        var imported = results.Where(result => result is not null).Should().ContainSingle().Which!;
        File.Delete(path);

        var restarted = Store();
        (await restarted.GetVerifiedImportAsync(imported.Import.ImportId, _ => false, default)).Should().BeNull();
        (await restarted.GetVerifiedImportAsync(imported.Import.ImportId, _ => true, default))!.Rows.Should().BeEquivalentTo(imported.Rows);
        var replay = await restarted.ReadSourceEvidenceAsync(imported.Import.ImportId);
        replay.Source.Should().Equal(source);
        replay.ParserInput.Should().Equal(source);
        Directory.GetFiles(Path.Combine(_root, "reconciliation", "statement-imports", "source-evidence"), "*.bin")
            .Should().ContainSingle("identical source and parser input are retained once by hash");
        (await restarted.GetImportAsync(imported.Import.ImportId))!.Rows.Should().BeEquivalentTo(imported.Rows);
        (await restarted.ListImportsAsync()).Should().ContainSingle();

        var replayPath = Path.Combine(_root, flex ? "replay.xml" : "replay.csv");
        await File.WriteAllBytesAsync(replayPath, replay.ParserInput);
        IBrokerStatementService replayService = flex
            ? new IbFlexBrokerStatementService(restarted)
            : new CsvBrokerStatementService(restarted);
        (await replayService.ValidateAsync(request with { SourcePath = replayPath })).IsValid.Should().BeTrue();
        await Assert.ThrowsAsync<StatementAlreadyImportedException>(() => replayService.ImportAsync(request with { SourcePath = replayPath }));

        var replayStore = new JsonCanonicalStatementStore(Path.Combine(_root, "independent-replay"), new AtomicFileWriterAdapter());
        IBrokerStatementService independentReplay = flex
            ? new IbFlexBrokerStatementService(replayStore)
            : new CsvBrokerStatementService(replayStore);
        var replayed = await independentReplay.ImportAsync(request with { SourcePath = replayPath });
        replayed.Rows.Should().BeEquivalentTo(imported.Rows,
            "reprocessing retained parser bytes in a fresh store must reproduce the original economics and row hashes");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedSourceRetention_DoesNotPublishImportAndRetryReusesDurablePrefix(bool cancel)
    {
        var sourcePath = Path.Combine(_root, "raw.dat");
        var parserPath = Path.Combine(_root, "canonical.csv");
        await File.WriteAllTextAsync(sourcePath, "original provider evidence");
        await File.WriteAllTextAsync(parserPath,
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\nA1,SPY,1,10,-10,trade,2026-06-02,,USD\n");
        var request = new BrokerStatementImportRequest("samplebroker", sourcePath, new DateOnly(2026, 6, 30))
        {
            ExternalAccountId = "A1",
            CanonicalSourcePath = parserPath
        };
        var writer = Substitute.For<IAtomicFileWriter>();
        var writes = 0;
        using var cancellation = new CancellationTokenSource();
        writer.WriteAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (++writes != 2)
                    return AtomicFileWriter.WriteAsync(call.ArgAt<string>(0), call.ArgAt<byte[]>(1), call.ArgAt<CancellationToken>(2));
                if (!cancel)
                    return Task.FromException(new IOException("synthetic interruption before parser input publication"));
                cancellation.Cancel();
                return Task.FromCanceled(cancellation.Token);
            });
        var interrupted = new JsonCanonicalStatementStore(_root, writer);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CsvBrokerStatementService(interrupted).ImportAsync(request, cancellation.Token));
        else
            await Assert.ThrowsAsync<IOException>(() => new CsvBrokerStatementService(interrupted).ImportAsync(request));
        (await interrupted.ListImportsAsync()).Should().BeEmpty();
        Directory.GetFiles(Path.Combine(_root, "reconciliation", "statement-imports"), "*.json").Should().BeEmpty();

        var imported = await new CsvBrokerStatementService(Store()).ImportAsync(request);
        File.Delete(sourcePath);
        File.Delete(parserPath);
        var evidence = await Store().ReadSourceEvidenceAsync(imported.Import.ImportId);
        Encoding.UTF8.GetString(evidence.Source).Should().Be("original provider evidence");
        Encoding.UTF8.GetString(evidence.ParserInput).Should().Contain("A1,SPY,1,10,-10");
        (await Store().ListImportsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrCorruptRetainedSource_FailsReadsRatherThanReportingCompleteImport(bool remove)
    {
        var path = Path.Combine(_root, "statement.csv");
        await File.WriteAllTextAsync(path,
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\nA1,SPY,1,10,-10,trade,2026-06-02,,USD\n");
        var request = new BrokerStatementImportRequest("samplebroker", path, new DateOnly(2026, 6, 30)) { ExternalAccountId = "A1" };
        var imported = await new CsvBrokerStatementService(Store()).ImportAsync(request);
        var retainedPath = Path.Combine(_root, "reconciliation", "statement-imports", "source-evidence", imported.Import.SourceFileHash.ToLowerInvariant() + ".bin");
        if (remove)
            File.Delete(retainedPath);
        else
            await File.WriteAllTextAsync(retainedPath, "truncated or substituted source");

        await AssertEvidenceUnavailable(() => Store().GetImportAsync(imported.Import.ImportId));
        await AssertEvidenceUnavailable(() => Store().ListImportsAsync());
        await AssertEvidenceUnavailable(() => Store().ReadSourceEvidenceAsync(imported.Import.ImportId));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("declared-count")]
    [InlineData("null-row")]
    public async Task ModernEnvelope_WithInvalidRowsFailsReadsUntilValidSnapshotIsRestored(string corruption)
    {
        var source = Encoding.UTF8.GetBytes(
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\nA1,SPY,1,10,-10,trade,2026-06-02,,USD\n");
        var path = Path.Combine(_root, "statement.csv");
        await File.WriteAllBytesAsync(path, source);
        var request = new BrokerStatementImportRequest("samplebroker", path, new DateOnly(2026, 6, 30)) { ExternalAccountId = "A1" };
        var imported = await new CsvBrokerStatementService(Store()).ImportAsync(request);
        var envelopePath = Directory.GetFiles(Path.Combine(_root, "reconciliation", "statement-imports"), "*.json")
            .Should().ContainSingle().Which;
        var validSnapshot = await File.ReadAllBytesAsync(envelopePath);
        var envelope = JsonNode.Parse(validSnapshot)!.AsObject();
        envelope["sourceEvidenceVersion"]!.GetValue<int>().Should().Be(1);
        switch (corruption)
        {
            case "missing":
                envelope.Remove("rows");
                break;
            case "null":
                envelope["rows"] = null;
                break;
            case "empty":
                envelope["rows"] = new JsonArray();
                break;
            case "declared-count":
                envelope["import"]!["NormalizedRowCount"] = 2;
                break;
            case "null-row":
                envelope["rows"]!.AsArray()[0] = null;
                break;
            default:
                throw new InvalidOperationException("Unknown synthetic envelope corruption.");
        }
        await File.WriteAllTextAsync(envelopePath, envelope.ToJsonString());
        File.Delete(path);

        await Assert.ThrowsAsync<InvalidDataException>(() => Store().GetImportAsync(imported.Import.ImportId));
        await Assert.ThrowsAsync<InvalidDataException>(() => Store().ListImportsAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => Store().ReadSourceEvidenceAsync(imported.Import.ImportId));
        var retainedPath = Path.Combine(_root, "reconciliation", "statement-imports", "source-evidence", imported.Import.SourceFileHash.ToLowerInvariant() + ".bin");
        (await File.ReadAllBytesAsync(retainedPath)).Should().Equal(source, "row corruption must not be confused with missing or invalid source bytes");

        await File.WriteAllBytesAsync(envelopePath, validSnapshot);

        (await Store().GetImportAsync(imported.Import.ImportId))!.Rows.Should().BeEquivalentTo(imported.Rows);
        (await Store().ListImportsAsync()).Should().ContainSingle().Which.ImportId.Should().Be(imported.Import.ImportId);
        (await Store().ReadSourceEvidenceAsync(imported.Import.ImportId)).Source.Should().Equal(source);
    }

    [Fact]
    public async Task LegacyEnvelope_WithoutEmbeddedRowsRetainsMetadataCompatibility()
    {
        var path = Path.Combine(_root, "statement.csv");
        await File.WriteAllTextAsync(path,
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\nA1,SPY,1,10,-10,trade,2026-06-02,,USD\n");
        var request = new BrokerStatementImportRequest("samplebroker", path, new DateOnly(2026, 6, 30)) { ExternalAccountId = "A1" };
        var imported = await new CsvBrokerStatementService(Store()).ImportAsync(request);
        var envelopePath = Directory.GetFiles(Path.Combine(_root, "reconciliation", "statement-imports"), "*.json")
            .Should().ContainSingle().Which;
        var envelope = JsonNode.Parse(await File.ReadAllBytesAsync(envelopePath))!.AsObject();
        envelope.Remove("sourceEvidenceVersion");
        envelope.Remove("rows");
        await File.WriteAllTextAsync(envelopePath, envelope.ToJsonString());

        var retained = (await Store().GetImportAsync(imported.Import.ImportId))!;
        retained.Import.NormalizedRowCount.Should().Be(1);
        (await Store().GetVerifiedImportAsync(imported.Import.ImportId, _ => true, default)).Should().BeNull();
        retained.Rows.Should().BeEmpty();
        (await Store().ListImportsAsync()).Should().ContainSingle().Which.ImportId.Should().Be(imported.Import.ImportId);
    }

    private static async Task AssertEvidenceUnavailable(Func<Task> read)
    {
        var failure = await Record.ExceptionAsync(read);
        Assert.True(failure is IOException or InvalidDataException, $"Expected unavailable or corrupt evidence, got {failure?.GetType().Name ?? "success"}.");
    }

    [Fact]
    public async Task SourceEvidenceDirectorySyncFailure_DoesNotPublishImportAndRetrySucceeds()
    {
        var sourcePath = Path.Combine(_root, "unsynced.csv");
        await File.WriteAllTextAsync(sourcePath,
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\nA1,QQQ,2,20,-40,trade,2026-06-03,,USD\n");
        var request = new BrokerStatementImportRequest("samplebroker", sourcePath, new DateOnly(2026, 6, 30))
        {
            ExternalAccountId = "A1"
        };

        using (DirectorySyncFaults.FailWhen(dir => dir.EndsWith("source-evidence", StringComparison.Ordinal)))
        {
            var import = () => new CsvBrokerStatementService(Store()).ImportAsync(request);
            await import.Should().ThrowAsync<DirectorySyncException>();
        }

        (await Store().ListImportsAsync()).Should().BeEmpty("an import is published only after its source evidence is durable");

        var imported = await new CsvBrokerStatementService(Store()).ImportAsync(request);
        (await Store().ListImportsAsync()).Should().ContainSingle().Which.ImportId.Should().Be(imported.Import.ImportId);
        Encoding.UTF8.GetString((await Store().ReadSourceEvidenceAsync(imported.Import.ImportId)).Source)
            .Should().Contain("A1,QQQ,2,20,-40");
    }

    [Fact]
    public async Task ScopedDiscovery_IsBoundedExactAndNeverReadsUnrelatedCanonicalImports()
    {
        var day = new DateOnly(2026, 6, 30);
        var scope = new StatementAccountingScope("synthetic-fund", Guid.NewGuid(), Guid.NewGuid(), day);
        var account = Guid.NewGuid().ToString("D");
        var bytes = Encoding.UTF8.GetBytes("synthetic statement");
        var hash = Meridian.Contracts.Integrity.Sha256Digest.Compute(bytes);
        CanonicalStatementImport Import(string id, string owner, StatementAccountingScope authority) =>
            new(id, "synthetic", day, DateTimeOffset.UtcNow, "synthetic", hash, 0, 0)
            { FundAccountId = owner, AccountingScope = authority };

        var store = Store();
        // Legacy entries are not silently backfilled, and unrelated accounts are never scanned.
        await store.SaveImportAsync(Import("legacy", account, scope), []);
        await store.TrySaveImportWithSourceAsync(Import("foreign", Guid.NewGuid().ToString("D"), scope), [], bytes, bytes);
        await store.TrySaveImportWithSourceAsync(Import("other-period", account, scope with { AccountingPeriodId = Guid.NewGuid() }), [], bytes, bytes);
        for (var i = 0; i < 4; i++)
            (await store.TrySaveImportWithSourceAsync(Import($"run-{i}", account, scope), [], bytes, bytes)).Should().BeTrue();

        var restarted = Store();
        (await restarted.DiscoverScopedImportIdsAsync(account, scope)).Should().Equal("run-0", "run-1", "run-2", "run-3");
        (await restarted.DiscoverScopedImportIdsAsync(Guid.NewGuid().ToString("D"), scope)).Should().BeEmpty();
        (await restarted.GetVerifiedImportAsync("run-0", import => import.FundAccountId == account
            && import.AccountingScope == scope, default)).Should().NotBeNull();
        (await restarted.GetVerifiedImportAsync("foreign", import => import.FundAccountId == account, default)).Should().BeNull();
        // A tampered index is not a trusted source. Restore the marker before exercising the overflow bound.
        var index = Path.Combine(_root, "reconciliation", "statement-imports", "scoped-discovery-v1");
        var marker = Directory.EnumerateFiles(index, Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8("run-0") + ".id",
            SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(marker, "foreign");
        (await restarted.DiscoverScopedImportIdsAsync(account, scope)).Should().BeNull();
        await File.WriteAllTextAsync(marker, "run-0");
        // Simulate a crash between locator publication and canonical import commit.
        File.Delete(marker);
        var orphan = Path.Combine(Path.GetDirectoryName(marker)!, Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8("orphan") + ".id");
        await File.WriteAllTextAsync(orphan, "orphan");
        (await restarted.DiscoverScopedImportIdsAsync(account, scope)).Should().Contain("orphan");
        (await restarted.GetVerifiedImportAsync("orphan", _ => true, default)).Should().BeNull();
        File.Delete(orphan);
        await File.WriteAllTextAsync(marker, "run-0");
        await store.TrySaveImportWithSourceAsync(Import("overflow", account, scope), [], bytes, bytes);
        (await restarted.DiscoverScopedImportIdsAsync(account, scope)).Should().BeNull("a fifth candidate must never be silently truncated");
    }

    private JsonCanonicalStatementStore Store() => new(_root, new AtomicFileWriterAdapter());

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
