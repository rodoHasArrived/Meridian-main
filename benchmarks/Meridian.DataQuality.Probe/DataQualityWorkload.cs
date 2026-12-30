using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Storage;
using Meridian.Storage.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Synthetic market-event files and an independent scoring oracle. Each operation receives a
/// fresh real history store; fixture creation, verification and cleanup stay outside timing.
/// </summary>
internal sealed class DataQualityWorkload : IDisposable
{
    private int _operation;

    private DataQualityWorkload(string root, int rows, bool mixed)
    {
        Root = root;
        Rows = rows;
        Mixed = mixed;
        SourcePath = Path.Combine(root, "input", "BENCH", "Trade", "fixture.jsonl");
        SourceModifiedAtUtc = DateTime.UtcNow.AddDays(-2);
        ExpectedDimensions = CreateExpectedDimensions(rows, mixed);
        ExpectedOverallScore = Math.Round(ExpectedDimensions.Sum(dimension => dimension.Score * dimension.Weight), 4);
    }

    public string Root { get; }
    public int Rows { get; }
    public bool Mixed { get; }
    public string SourcePath { get; }
    public DateTime SourceModifiedAtUtc { get; }
    public long SourceBytes { get; private set; }
    public string InputHashSha256 { get; private set; } = string.Empty;
    public QualityDimension[] ExpectedDimensions { get; }
    public double ExpectedOverallScore { get; }

    public static async Task<DataQualityWorkload> CreateAsync(int rows, bool mixed, string? root)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, 2_000_000);
        root = Path.GetFullPath(root ?? Path.Combine(Path.GetTempPath(), $"meridian-quality-{Guid.NewGuid():N}"));
        if (Directory.Exists(root) || File.Exists(root))
            throw new ArgumentException("The quality probe requires a new, exclusively owned synthetic root.", nameof(root));

        Directory.CreateDirectory(root);
        var workload = new DataQualityWorkload(root, rows, mixed);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(workload.SourcePath)!);
            using (var writer = new StreamWriter(workload.SourcePath, false, new UTF8Encoding(false), 65536))
            {
                writer.NewLine = "\n";
                for (var row = 0; row < rows; row++)
                    writer.WriteLine(CreateLine(row, mixed));
            }

            File.SetLastWriteTimeUtc(workload.SourcePath, workload.SourceModifiedAtUtc);
            workload.SourceBytes = new FileInfo(workload.SourcePath).Length;
            await using var input = File.OpenRead(workload.SourcePath);
            workload.InputHashSha256 = await Sha256Digest.ComputeAsync(input);
            return workload;
        }
        catch
        {
            workload.Dispose();
            throw;
        }
    }

    public Operation PrepareOperation()
    {
        var root = Path.Combine(Root, $"operation-{++_operation:D4}");
        var options = new StorageOptions { RootPath = root };
        var store = new FileQualityTrendStore(options);
        return new Operation(root, options, new DataQualityService(options, trendStore: store));
    }

    public async Task<long> VerifyAsync(Operation operation, DataQualityScore score)
    {
        if (score.Path != SourcePath || score.OverallScore != ExpectedOverallScore ||
            score.Dimensions.Length != ExpectedDimensions.Length)
            throw new InvalidDataException($"Quality result does not match the independent fixture oracle: " +
                $"expected {ExpectedOverallScore}, received {score.OverallScore}; " +
                $"state {score.Outcome?.State}; {string.Join("; ", score.Outcome?.Issues.Select(issue => issue.Message) ?? [])}");

        for (var index = 0; index < ExpectedDimensions.Length; index++)
        {
            var expected = ExpectedDimensions[index];
            var actual = score.Dimensions[index];
            if (expected.Name != actual.Name || expected.Score != actual.Score ||
                expected.Weight != actual.Weight || !expected.Issues.SequenceEqual(actual.Issues))
                throw new InvalidDataException($"Quality dimension '{expected.Name}' changed.");
        }

        var outcome = score.Outcome ?? throw new InvalidDataException("Quality outcome is missing.");
        var expectedState = ExpectedDimensions.Any(dimension => dimension.Issues.Length > 0)
            ? OperationTerminalState.CompletedWithWarnings : OperationTerminalState.Succeeded;
        if (outcome.State != expectedState || VerifiedOperationOutcomeValidator.Validate(outcome).Count != 0 ||
            outcome.InputHashSha256 != InputHashSha256)
            throw new InvalidDataException("Quality outcome or input identity is invalid.");

        var evidence = outcome.Evidence.Single(item => item.Kind == "input-file");
        var snapshotPath = new Uri(evidence.Uri!).LocalPath;
        if (!IsWithinRoot(operation.Root, snapshotPath))
            throw new InvalidDataException("Quality input snapshot escaped the synthetic operation root.");
        await using (var snapshot = File.OpenRead(snapshotPath))
        {
            if (snapshot.Length != SourceBytes || await Sha256Digest.ComputeAsync(snapshot) != InputHashSha256 ||
                evidence.ContentHashSha256 != InputHashSha256)
                throw new InvalidDataException("Retained input bytes differ from the fixture.");
        }

        // Reopen the actual store: in-memory result equality alone cannot prove durable retention.
        var reopened = new FileQualityTrendStore(operation.Options);
        var points = await reopened.GetPointsAsync("BENCH", DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        if (points.Count != 1)
            throw new InvalidDataException("The fresh quality history did not retain exactly one evaluation.");
        var point = points[0];
        if (point.InputHashSha256 != InputHashSha256 || point.EvaluationId != outcome.OperationId ||
            point.RulesetVersion != "data-quality.v1" || point.OverallScore != ExpectedOverallScore ||
            point.DimensionScores.Count != ExpectedDimensions.Length ||
            ExpectedDimensions.Any(dimension => !point.DimensionScores.TryGetValue(dimension.Name, out var value) || value != dimension.Score) ||
            point.Outcome?.State != expectedState)
            throw new InvalidDataException("Reopened quality history differs from the independent expected result.");

        return Directory.EnumerateFiles(operation.Root, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
    }

    public async Task VerifySourceUnchangedAsync()
    {
        await using var input = File.OpenRead(SourcePath);
        if (await Sha256Digest.ComputeAsync(input) != InputHashSha256)
            throw new InvalidDataException("Scoring changed the synthetic source input.");
    }

    internal static bool IsWithinRoot(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }

    private static string CreateLine(int row, bool mixed)
    {
        if (!mixed)
            return EventLine(row + 1L);

        var block = row / 10;
        return (row % 10) switch
        {
            0 or 1 => EventLine(block * 7L + 1),
            2 => EventLine(block * 7L + 3),
            3 => "{not-json}",
            4 => "   ",
            5 => "{\"Symbol\":\"BENCH\",\"Price\":100.1250,\"Volume\":25.5}",
            6 => EventLine(block * 7L + 4),
            7 => EventLine(block * 7L + 5),
            8 => EventLine(block * 7L + 6),
            _ => EventLine(block * 7L + 7)
        };
    }

    private static string EventLine(long sequence) => string.Create(CultureInfo.InvariantCulture,
        $"{{\"Sequence\":{sequence},\"Symbol\":\"BENCH\",\"Price\":100.1250,\"Volume\":25.5,\"Timestamp\":\"2026-01-01T12:00:00Z\"}}");

    private static QualityDimension[] CreateExpectedDimensions(int rows, bool mixed)
    {
        // The ten-row construction has one duplicate, one gap, one malformed row and one blank.
        // Closed-form counts are independent of the production scanner and work for partial blocks.
        static int CountAt(int population, int oneBasedOffset) =>
            population < oneBasedOffset ? 0 : 1 + (population - oneBasedOffset) / 10;
        var duplicates = mixed ? CountAt(rows, 2) : 0;
        var violations = mixed ? CountAt(rows, 4) : 0;
        var gaps = mixed ? CountAt(rows, 3) : 0;
        var nonblank = rows - (mixed ? CountAt(rows, 5) : 0);
        var completeness = Math.Min(1.0, rows / 50000d);
        var consistency = Math.Max(0, 1.0 - duplicates / (double)nonblank - violations / (double)nonblank);
        var continuity = gaps == 0 ? 1.0 : Math.Max(0.5, 1.0 - gaps * 0.1);
        var consistencyIssues = new List<string>();
        if (duplicates > 0)
            consistencyIssues.Add($"{duplicates} duplicate events");
        if (violations > 0)
            consistencyIssues.Add($"{violations} schema violations");
        return
        [
            new("Completeness", completeness, 0.20, completeness < 0.9 ? [$"Only {rows} events, expected ~50000"] : []),
            new("Accuracy", 0.95, 0.20, []),
            new("Timeliness", 0.8, 0.15, []),
            new("Consistency", consistency, 0.20, consistencyIssues.ToArray()),
            new("Integrity", 0.9, 0.15, []),
            new("Continuity", continuity, 0.10, gaps > 0 ? [$"{gaps} sequence gaps detected"] : [])
        ];
    }

    internal sealed record Operation(string Root, StorageOptions Options, DataQualityService Service) : IDisposable
    {
        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
