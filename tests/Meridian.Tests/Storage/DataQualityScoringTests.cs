using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Storage;
using Meridian.Storage.Services;
using Meridian.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Characterizes scoring against retained synthetic market-data files, including the existing
/// missing-sequence, malformed-input and fallback rules. These tests do not redefine those rules.
/// </summary>
public sealed class DataQualityScoringTests : TempDirectoryTestBase
{
    private const string ConsistencyParseMessage = "Schema violation at line {LineNumber} in {FilePath}";
    private const string ContinuityParseMessage = "JSON parsing error at line {LineNumber} during continuity check of {FilePath}";

    [Fact]
    public async Task ScoreAsync_MixedInput_PreservesIndependentCountsScoresAndDiagnosticLineNumbers()
    {
        // Twelve physical lines, nine nonblank lines, one duplicate and one malformed row.
        // Missing Sequence does not reset continuity: 1 -> 4 and descending 4 -> 3 -> 5
        // contain two upward, nonconsecutive transitions. Descending 4 -> 3 is not a gap.
        const string content = "{\"Sequence\":0}\n\n \t\n{\"Sequence\":1}\n{\"Sequence\":1}\n{not-json}\n"
            + "{\"Price\":100}\n{\"Sequence\":4}\n{\"Sequence\":3}\n{\"Sequence\":5}\n \n{\"Sequence\":6}\n";
        var path = CreateSource(content);
        var logger = new RecordingLogger();
        var service = CreateService(logger);

        var score = await RunScoreAsync(service, path);

        score.Dimensions.Select(dimension => dimension.Name).Should().Equal(
            "Completeness", "Accuracy", "Timeliness", "Consistency", "Integrity", "Continuity");
        score.Dimensions.Select(dimension => dimension.Weight).Should().Equal(0.20, 0.20, 0.15, 0.20, 0.15, 0.10);
        Dimension(score, "Completeness").Score.Should().Be(12d / 50_000d);
        Dimension(score, "Completeness").Issues.Should().Equal("Only 12 events, expected ~50000");
        Dimension(score, "Accuracy").Score.Should().Be(0.95);
        Dimension(score, "Timeliness").Score.Should().Be(0.6);
        Dimension(score, "Consistency").Score.Should().BeApproximately(7d / 9d, 1e-12);
        Dimension(score, "Consistency").Issues.Should().Equal("1 duplicate events", "1 schema violations");
        Dimension(score, "Integrity").Score.Should().Be(0.9);
        Dimension(score, "Continuity").Score.Should().Be(0.8);
        Dimension(score, "Continuity").Issues.Should().Equal("2 sequence gaps detected");
        // 0.2*(12/50000) + 0.2*0.95 + 0.15*0.6 + 0.2*(7/9) + 0.15*0.9 + 0.1*0.8.
        score.OverallScore.Should().Be(0.6506);
        score.Outcome!.State.Should().Be(OperationTerminalState.CompletedWithWarnings);
        VerifiedOperationOutcomeValidator.Validate(score.Outcome).Should().BeEmpty();

        logger.Entries.Where(entry => entry.Template == ConsistencyParseMessage)
            .Should().ContainSingle().Which.LineNumber.Should().Be(4);
        logger.Entries.Where(entry => entry.Template == ContinuityParseMessage)
            .Should().ContainSingle().Which.LineNumber.Should().Be(6);
        var snapshotPath = new Uri(score.Outcome.Evidence.Single(evidence => evidence.Kind == "input-file").Uri!).LocalPath;
        logger.Entries.Where(entry => entry.Level == LogLevel.Debug)
            .Should().OnlyContain(entry => entry.FilePath == snapshotPath);
    }

    [Theory]
    [InlineData("", 0, 1.0, 0.0, 0)]
    [InlineData("\n \t\n\r\n ", 4, 1.0, 0.9, 0)]
    [InlineData("{broken}\n[broken\nnot-json\n", 3, 0.0, 0.9, 3)]
    public async Task ScoreAsync_EmptyBlankOrMalformedInput_PreservesPhysicalLineCompleteness(
        string content, int physicalLines, double consistency, double integrity, int schemaViolations)
    {
        var score = await RunScoreAsync(CreateService(), CreateSource(content));

        Dimension(score, "Completeness").Score.Should().Be(physicalLines / 50_000d);
        Dimension(score, "Consistency").Score.Should().Be(consistency);
        Dimension(score, "Continuity").Score.Should().Be(1.0);
        Dimension(score, "Continuity").Issues.Should().BeEmpty();
        Dimension(score, "Integrity").Score.Should().Be(integrity);
        Dimension(score, "Consistency").Issues.Should().Equal(schemaViolations == 0
            ? Array.Empty<string>() : [$"{schemaViolations} schema violations"]);
        Dimension(score, "Completeness").Issues.Should().Equal(physicalLines == 0
            ? "No events found" : $"Only {physicalLines} events, expected ~50000");
    }

    [Theory]
    [InlineData("{\"Sequence\":\"1\"}")]
    [InlineData("{\"Sequence\":null}")]
    [InlineData("{\"Sequence\":true}")]
    [InlineData("{\"Sequence\":[]}")]
    [InlineData("{\"Sequence\":1.5}")]
    [InlineData("{\"Sequence\":1e2}")]
    [InlineData("{\"Sequence\":9223372036854775808}")]
    [InlineData("{\"Sequence\":-9223372036854775809}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    public async Task ScoreAsync_UnsupportedSequenceOrRoot_PreservesBothDimensionFallbacks(string invalidRow)
    {
        // The duplicate and gap before the unsupported value must not leak partial dimension
        // scores. These non-JsonException cases historically select the whole-dimension fallback.
        var path = CreateSource("{\"Sequence\":1}\n{\"Sequence\":1}\n{\"Sequence\":4}\n" + invalidRow + "\n{\"Sequence\":5}\n");

        var score = await RunScoreAsync(CreateService(), path);

        Dimension(score, "Completeness").Score.Should().Be(5d / 50_000d);
        Dimension(score, "Consistency").Score.Should().Be(0.5);
        Dimension(score, "Consistency").Issues.Should().Equal("Could not read file for consistency check");
        Dimension(score, "Continuity").Score.Should().Be(0.5);
        Dimension(score, "Continuity").Issues.Should().Equal("Could not read file for continuity check");
        score.Outcome!.State.Should().Be(OperationTerminalState.CompletedWithWarnings);
        VerifiedOperationOutcomeValidator.Validate(score.Outcome).Should().BeEmpty();
    }

    [Theory]
    [InlineData("{}\n{\"Sequence\":2}\n", 1.0, 0, 1.0, 0)]
    [InlineData("{\"sequence\":0}\n{\"Sequence\":2}\n", 1.0, 0, 1.0, 0)]
    [InlineData("{\"Sequence\":0}\n{\"Sequence\":2}\n", 1.0, 0, 0.9, 1)]
    [InlineData("{\"Sequence\":3}\n{\"Sequence\":2}\n{\"Sequence\":1}\n{\"Sequence\":0}\n", 1.0, 0, 1.0, 0)]
    [InlineData("{\"Sequence\":-2}\n{\"Sequence\":-1}\n{\"Sequence\":0}\n{\"Sequence\":2}\n{\"Sequence\":1}\n{\"Sequence\":2}\n", 5d / 6d, 1, 0.9, 1)]
    [InlineData("{\"Sequence\":9223372036854775806}\n{\"Sequence\":9223372036854775807}\n{\"Sequence\":-9223372036854775808}\n{\"Sequence\":0}\n{\"Sequence\":2}\n", 1.0, 0, 0.9, 1)]
    [InlineData("{\"Sequence\":9223372036854775807}\n{\"Sequence\":9223372036854775807}\n", 0.5, 1, 1.0, 0)]
    [InlineData("{\"Sequence\":0}\n{\"Sequence\":2}\n{\"Sequence\":4}\n{\"Sequence\":6}\n{\"Sequence\":8}\n{\"Sequence\":10}\n{\"Sequence\":12}\n", 1.0, 0, 0.5, 6)]
    public async Task ScoreAsync_SequenceBoundaries_PreserveMissingZeroDescendingAndExtremeSemantics(
        string content, double consistency, int duplicates, double continuity, int gaps)
    {
        var score = await RunScoreAsync(CreateService(), CreateSource(content));

        Dimension(score, "Consistency").Score.Should().BeApproximately(consistency, 1e-12);
        Dimension(score, "Continuity").Score.Should().Be(continuity);
        Dimension(score, "Consistency").Issues.Should().Equal(duplicates == 0
            ? Array.Empty<string>() : [$"{duplicates} duplicate events"]);
        Dimension(score, "Continuity").Issues.Should().Equal(gaps == 0
            ? Array.Empty<string>() : [$"{gaps} sequence gaps detected"]);
    }

    [Theory]
    [InlineData("{\"Sequence\":0,\"Sequence\":2}\n{\"Sequence\":2}\n", 0.5, 1.0, 1, 0)]
    [InlineData("{\"Sequence\":2,\"Sequence\":0}\n{\"Sequence\":2}\n", 1.0, 0.9, 0, 1)]
    public async Task ScoreAsync_DuplicateSequenceProperties_UsesLastPropertyValue(
        string content, double consistency, double continuity, int duplicates, int gaps)
    {
        // JSON's final Sequence property is authoritative for this existing parser. Reading
        // the first property instead swaps the expected duplicate and missing-sequence findings.
        var score = await RunScoreAsync(CreateService(), CreateSource(content));

        Dimension(score, "Consistency").Score.Should().Be(consistency);
        Dimension(score, "Continuity").Score.Should().Be(continuity);
        Dimension(score, "Consistency").Issues.Should().Equal(duplicates == 0
            ? Array.Empty<string>() : [$"{duplicates} duplicate events"]);
        Dimension(score, "Continuity").Issues.Should().Equal(gaps == 0
            ? Array.Empty<string>() : [$"{gaps} sequence gaps detected"]);
    }

    [Theory]
    [InlineData(ConsistencyParseMessage, true)]
    [InlineData(ContinuityParseMessage, false)]
    public async Task ScoreAsync_OneDimensionLoggerFails_OtherDimensionStillEvaluatesEveryRow(
        string failureTemplate, bool consistencyFails)
    {
        // Six physical/nonblank lines, two schema violations and two gaps (1 -> 3 -> 5).
        // Each old independent scan could fail without preventing the other dimension's scan.
        // Fail only its debug observer; warning logging and the other observer still work.
        const string content = "{\"Sequence\":1}\n{broken-one}\n{\"Sequence\":3}\n"
            + "{broken-two}\n{\"Sequence\":5}\n{\"Sequence\":6}\n";
        var logger = new RecordingLogger(failureTemplate: failureTemplate);

        var score = await RunScoreAsync(CreateService(logger), CreateSource(content));

        Dimension(score, "Completeness").Score.Should().Be(6d / 50_000d);
        Dimension(score, "Consistency").Score.Should().BeApproximately(consistencyFails ? 0.5 : 2d / 3d, 1e-12);
        Dimension(score, "Consistency").Issues.Should().Equal(consistencyFails
            ? "Could not read file for consistency check" : "2 schema violations");
        Dimension(score, "Continuity").Score.Should().Be(consistencyFails ? 0.8 : 0.5);
        Dimension(score, "Continuity").Issues.Should().Equal(consistencyFails
            ? "2 sequence gaps detected" : "Could not read file for continuity check");
        score.Outcome!.State.Should().Be(OperationTerminalState.CompletedWithWarnings);
        VerifiedOperationOutcomeValidator.Validate(score.Outcome).Should().BeEmpty();
        logger.Entries.Count(entry => entry.Template == ConsistencyParseMessage)
            .Should().Be(consistencyFails ? 1 : 2);
        logger.Entries.Count(entry => entry.Template == ContinuityParseMessage)
            .Should().Be(consistencyFails ? 2 : 1);
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Template == (consistencyFails
                ? "Consistency check failed for {FilePath}" : "Continuity check failed for {FilePath}"));
    }

    [Fact]
    public async Task ScoreAsync_ConcurrentProviderFiles_KeepScanStateAndCachedResultsIndependent()
    {
        var firstPath = CreateSource("{\"Sequence\":1}\n{\"Sequence\":1}\n{\"Sequence\":4}\n");
        var secondPath = CreateSource("{\"Sequence\":1}\n{\"Sequence\":2}\n{\"Sequence\":3}\n", provider: "provider-b");
        var service = CreateService();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var scores = await Task.WhenAll(
            service.ScoreAsync(firstPath, timeout.Token),
            service.ScoreAsync(secondPath, timeout.Token)).WaitAsync(timeout.Token);

        scores.Select(score => score.Path).Should().Equal(firstPath, secondPath);
        Dimension(scores[0], "Consistency").Score.Should().BeApproximately(2d / 3d, 1e-12);
        Dimension(scores[0], "Continuity").Score.Should().Be(0.9);
        Dimension(scores[1], "Consistency").Score.Should().Be(1.0);
        Dimension(scores[1], "Continuity").Score.Should().Be(1.0);
        scores.Select(score => score.Outcome!.OperationId).Should().OnlyHaveUniqueItems();
        scores.Select(score => score.Outcome!.InputHashSha256).Should().OnlyHaveUniqueItems();
        (await service.GetHistoricalScoresAsync(firstPath, TimeSpan.FromDays(1), timeout.Token))
            .Should().ContainSingle().Which.Should().BeSameAs(scores[0]);
        (await service.GetHistoricalScoresAsync(secondPath, TimeSpan.FromDays(1), timeout.Token))
            .Should().ContainSingle().Which.Should().BeSameAs(scores[1]);
        var restarted = new FileQualityTrendStore(new StorageOptions { RootPath = TestDataRoot });
        (await restarted.GetPointsAsync("AAPL", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, timeout.Token))
            .Should().HaveCount(2);
    }

    [Fact]
    public async Task ScoreAsync_RevisedSourceAndStoreRestart_RetainOriginalSnapshotsAndProviderSymbolIdentity()
    {
        const string original = "{\"Sequence\":0}\n{\"Sequence\":0}\n{\"Sequence\":3}\n";
        const string corrected = "{\"Sequence\":10}\n{\"Sequence\":11}\n";
        const string otherProvider = "{\"Sequence\":20}\n{\"Sequence\":22}\n";
        var service = CreateService();
        var firstPath = CreateSource(original);
        var first = await RunScoreAsync(service, firstPath);
        CreateSource(corrected).Should().Be(firstPath);
        var second = await RunScoreAsync(service, firstPath);
        var third = await RunScoreAsync(CreateService(), CreateSource(otherProvider, provider: "provider-b"));
        await RunScoreAsync(CreateService(), CreateSource(corrected, symbol: "MSFT"));

        var restarted = new FileQualityTrendStore(new StorageOptions { RootPath = TestDataRoot });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var points = await restarted.GetPointsAsync("aapl", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, timeout.Token)
            .WaitAsync(timeout.Token);

        points.Should().HaveCount(3);
        points.Should().OnlyContain(point => point.Symbol == "AAPL");
        points.Count(point => point.Provider == "provider-a").Should().Be(2);
        points.Count(point => point.Provider == "provider-b").Should().Be(1);
        Dimension(first, "Consistency").Score.Should().BeApproximately(2d / 3d, 1e-12);
        Dimension(first, "Continuity").Score.Should().Be(0.9);
        Dimension(second, "Consistency").Score.Should().Be(1.0);
        Dimension(second, "Continuity").Score.Should().Be(1.0);
        Dimension(third, "Continuity").Score.Should().Be(0.9);
        var expectedInputs = new Dictionary<string, string>
        {
            [first.Outcome!.OperationId] = original,
            [second.Outcome!.OperationId] = corrected,
            [third.Outcome!.OperationId] = otherProvider
        };
        foreach (var point in points)
        {
            var expected = expectedInputs[point.EvaluationId!];
            point.InputHashSha256.Should().Be(Sha256Digest.ComputeUtf8(expected));
            point.RulesetVersion.Should().Be("data-quality.v1");
            point.Date.Should().Be(DateOnly.FromDateTime(point.ScoredAt.UtcDateTime));
            VerifiedOperationOutcomeValidator.Validate(point.Outcome!).Should().BeEmpty();
            var input = point.Outcome!.Evidence.Single(evidence => evidence.Kind == "input-file");
            var snapshot = new Uri(input.Uri!).LocalPath;
            (await File.ReadAllTextAsync(snapshot, timeout.Token)).Should().Be(expected);
            input.ContentHashSha256.Should().Be(point.InputHashSha256);
            point.Outcome.Evidence.Single(evidence => evidence.Kind == "quality-result")
                .ContentHashSha256.Should().Be(point.ResultHashSha256);
            point.ResultHashSha256.Should().Be(QualityTrendResultHash.Compute(
                point.EvaluationId!, point.RulesetVersion!, point.InputHashSha256!, point.Symbol,
                point.Date, point.Provider, point.ScoredAt, point.OverallScore, point.DimensionScores));
        }
        first.Outcome.InputHashSha256.Should().NotBe(second.Outcome.InputHashSha256);
        (await service.GetHistoricalScoresAsync(firstPath, TimeSpan.FromDays(1), timeout.Token))
            .Should().ContainSingle().Which.Should().BeSameAs(second);
        (await restarted.GetPointsAsync("MSFT", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, timeout.Token))
            .Should().ContainSingle().Which.Symbol.Should().Be("MSFT");
    }

    [Fact]
    public async Task ScoreAsync_RealHistoryAppendFailure_DoesNotReplaceLastRetainedCacheEntry()
    {
        var path = CreateSource("{\"Sequence\":0}\n{\"Sequence\":1}\n");
        var service = CreateService();
        var retained = await RunScoreAsync(service, path);
        const string corruptedHistory = "{not-json}\n";
        var historyPath = Path.Combine(TestDataRoot, "quality", "trend-points.jsonl");
        await File.WriteAllTextAsync(historyPath, corruptedHistory);
        CreateSource("{\"Sequence\":0}\n{\"Sequence\":0}\n");

        var failed = await RunScoreAsync(service, path);

        failed.Outcome!.State.Should().Be(OperationTerminalState.Failed);
        failed.Dimensions.Should().ContainSingle().Which.Name.Should().Be("Evaluation");
        VerifiedOperationOutcomeValidator.Validate(failed.Outcome).Should().BeEmpty();
        (await service.GetHistoricalScoresAsync(path, TimeSpan.FromDays(1)))
            .Should().ContainSingle().Which.Should().BeSameAs(retained);
        (await File.ReadAllTextAsync(historyPath)).Should().Be(corruptedHistory);
        var receiptPath = Path.Combine(TestDataRoot, "quality", "outcomes", failed.Outcome.OperationId + ".json");
        var receipt = JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(receiptPath), OperationsContractsJsonContext.Default.VerifiedOperationOutcome);
        receipt.Should().BeEquivalentTo(failed.Outcome);
    }

    [Fact]
    public async Task ScoreAsync_CancelledAtMalformedRow_ReturnsBlockedReceiptWithoutPublishingPartialScore()
    {
        const string content = "{\"Sequence\":1}\n{malformed}\n{\"Sequence\":2}\n{\"Sequence\":3}\n";
        var path = CreateSource(content);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var logger = new RecordingLogger(() => cancellation.Cancel());
        var service = CreateService(logger);

        // The logger is reached only after snapshot retention, completeness, and entry into the
        // real parsing scan. This cancellation cannot pass by cancelling before ScoreAsync starts.
        var score = await service.ScoreAsync(path, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(20));

        logger.Entries.Should().Contain(entry => entry.Template == ConsistencyParseMessage);
        score.Outcome!.State.Should().Be(OperationTerminalState.Blocked);
        score.Outcome.Issues.Should().ContainSingle(issue => issue.Code == "quality-evaluation-cancelled");
        VerifiedOperationOutcomeValidator.Validate(score.Outcome).Should().BeEmpty();
        (await service.GetHistoricalScoresAsync(path, TimeSpan.FromDays(1))).Should().BeEmpty();
        var restarted = new FileQualityTrendStore(new StorageOptions { RootPath = TestDataRoot });
        using var verificationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await restarted.GetPointsAsync("AAPL", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, verificationTimeout.Token))
            .Should().BeEmpty();
        var snapshots = Directory.GetFiles(Path.Combine(TestDataRoot, "quality", "evidence"), "*.jsonl");
        snapshots.Should().ContainSingle();
        (await File.ReadAllTextAsync(snapshots[0], verificationTimeout.Token)).Should().Be(content);
        Directory.GetFiles(TestDataRoot, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
        File.Exists(Path.Combine(TestDataRoot, "quality", "outcomes", score.Outcome.OperationId + ".json"))
            .Should().BeTrue();
        // Exclusive reopening verifies that the cancelled scan released its input handle.
        using var reopened = new FileStream(snapshots[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        reopened.Length.Should().BeGreaterThan(0);
    }

    private string CreateSource(string content, string symbol = "AAPL", string provider = "provider-a")
    {
        var path = CreateTestFile(Path.Combine(provider, symbol, "Trade", "2026-12-29.jsonl"), content);
        // Far from all timeliness boundaries; the retained snapshot preserves this timestamp.
        File.SetLastWriteTimeUtc(path, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        return path;
    }

    private DataQualityService CreateService(ILogger<DataQualityService>? logger = null)
        => new(new StorageOptions { RootPath = TestDataRoot }, logger: logger);

    private static async Task<DataQualityScore> RunScoreAsync(DataQualityService service, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        return await service.ScoreAsync(path, timeout.Token).WaitAsync(timeout.Token);
    }

    private static QualityDimension Dimension(DataQualityScore score, string name)
        => score.Dimensions.Single(dimension => dimension.Name == name);

    private sealed record LogEntry(LogLevel Level, string Template, int? LineNumber, string? FilePath);

    private sealed class RecordingLogger(Action? onSchemaViolation = null, string? failureTemplate = null) : ILogger<DataQualityService>
    {
        private readonly List<LogEntry> _entries = [];
        private int _cancelled;

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_entries)
                    return _entries.ToArray();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToArray() ?? [];
            var template = fields.FirstOrDefault(field => field.Key == "{OriginalFormat}").Value as string
                ?? formatter(state, exception);
            var line = fields.FirstOrDefault(field => field.Key == "LineNumber").Value as int?;
            var path = fields.FirstOrDefault(field => field.Key == "FilePath").Value as string;
            lock (_entries)
                _entries.Add(new LogEntry(logLevel, template, line, path));
            if (template == failureTemplate)
                throw new InvalidOperationException("Synthetic dimension observer failure.");
            if (template == ConsistencyParseMessage && Interlocked.Exchange(ref _cancelled, 1) == 0)
                onSchemaViolation?.Invoke();
        }
    }
}
