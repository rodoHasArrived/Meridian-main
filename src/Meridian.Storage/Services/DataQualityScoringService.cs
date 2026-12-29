using System.Collections.Concurrent;
using System.IO.Compression;
using Meridian.Infrastructure.Contracts;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Policies;
using Microsoft.Extensions.Logging;
using ZstdSharp;

namespace Meridian.Storage.Services;

/// <summary>
/// Service that computes quality scores for stored data files and performs
/// best-of-breed selection when multiple sources provide overlapping data.
/// Quality scores are based on completeness, sequence integrity, latency,
/// and cross-source consistency.
/// </summary>
[ImplementsAdr("ADR-001", "Data quality scoring for multi-source environments")]
public sealed class DataQualityScoringService : IDataQualityScoringService
{
    private readonly StorageOptions _options;
    private readonly ISourceRegistry? _sourceRegistry;
    private readonly IMetadataTagService? _metadataService;
    private readonly ILogger<DataQualityScoringService> _logger;
    private readonly JsonlStoragePolicy _pathParser;
    private readonly ConcurrentDictionary<string, QualityAssessment> _assessments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long Length, DateTime WrittenUtc, ContentScores Scores)> _contentScores = new(StringComparer.Ordinal);

    private static readonly string[] DataExtensions = { ".jsonl", ".jsonl.gz", ".jsonl.zst", ".parquet" };

    public DataQualityScoringService(
        StorageOptions options,
        ILogger<DataQualityScoringService> logger,
        ISourceRegistry? sourceRegistry = null,
        IMetadataTagService? metadataService = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sourceRegistry = sourceRegistry;
        _metadataService = metadataService;
        _pathParser = new JsonlStoragePolicy(options, sourceRegistry);
    }

    /// <inheritdoc />
    public async Task<QualityAssessment> ScoreFileAsync(string filePath, CancellationToken ct = default)
        => await ScoreFileAsync(filePath, persistMetadata: true, ct).ConfigureAwait(false);

    private async Task<QualityAssessment> ScoreFileAsync(string filePath, bool persistMetadata, CancellationToken ct)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            return QualityAssessment.Empty(filePath);

        var parsed = _pathParser.TryParsePath(filePath);
        var symbol = parsed?.Symbol ?? "Unknown";
        var source = parsed?.Source ?? "Unknown";
        var eventType = parsed?.EventType ?? "Unknown";

        var dimensions = new Dictionary<string, double>();

        // What the file holds changes only when the file does; its age and source are scored every time.
        var content = await GetContentScoresAsync(fileInfo, ct).ConfigureAwait(false);
        dimensions["completeness"] = content.Completeness;
        dimensions["sequence_integrity"] = content.Sequence;

        // Freshness score - how recent is the data
        var freshnessScore = ComputeFreshnessScore(fileInfo);
        dimensions["freshness"] = freshnessScore;

        // Format quality - file structure, no corruption
        dimensions["format_quality"] = content.Format;

        // Source reliability - from source registry if available
        var reliabilityScore = ComputeSourceReliabilityScore(source);
        dimensions["source_reliability"] = reliabilityScore;

        // Weighted composite score
        var compositeScore = CalculateCompositeScore(dimensions);

        var assessment = new QualityAssessment(
            FilePath: filePath,
            Symbol: symbol,
            Source: source,
            EventType: eventType,
            CompositeScore: compositeScore,
            Dimensions: dimensions,
            AssessedAtUtc: DateTime.UtcNow,
            FileSize: fileInfo.Length,
            Issues: new List<QualityIssue>());

        _assessments[filePath] = assessment;

        if (persistMetadata && _metadataService is not null)
        {
            await _metadataService.SetQualityAssessmentAsync(
                filePath,
                compositeScore,
                CreateQualityInsight(assessment),
                "DataQualityScoringService",
                ct).ConfigureAwait(false);
        }

        return assessment;
    }

    /// <inheritdoc />
    public async Task<BestOfBreedResult> SelectBestSourceAsync(
        string symbol,
        string eventType,
        DateTimeOffset? date = null,
        CancellationToken ct = default)
    {
        var candidates = new List<SourceCandidate>();

        if (!Directory.Exists(_options.RootPath))
            return new BestOfBreedResult(symbol, eventType, null, candidates);

        // Find all files matching the symbol and event type
        var allFiles = Directory.EnumerateFiles(_options.RootPath, "*", SearchOption.AllDirectories)
            .Where(f => DataExtensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var file in allFiles)
        {
            ct.ThrowIfCancellationRequested();

            var parsed = _pathParser.TryParsePath(file);
            if (parsed == null)
                continue;

            if (!string.Equals(parsed.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.Equals(parsed.EventType, eventType, StringComparison.OrdinalIgnoreCase))
                continue;
            if (date.HasValue && parsed.Date.HasValue &&
                parsed.Date.Value.Date != date.Value.Date)
                continue;

            // Score each candidate
            var assessment = _assessments.TryGetValue(file, out var cached) && cached.AssessedAtUtc > DateTime.UtcNow.AddHours(-1)
                ? cached
                : await ScoreFileAsync(file, ct);

            candidates.Add(new SourceCandidate(
                FilePath: file,
                Source: parsed.Source,
                QualityScore: assessment.CompositeScore,
                FileSize: new FileInfo(file).Length,
                Assessment: assessment));
        }

        // Select best candidate by composite quality score
        var best = candidates
            .OrderByDescending(c => c.QualityScore)
            .ThenByDescending(c => c.FileSize) // Prefer larger (more complete) files
            .FirstOrDefault();

        _logger.LogInformation(
            "Best-of-breed selection for {Symbol}/{EventType}: {Source} (score={Score:F3}) from {CandidateCount} candidates",
            symbol, eventType, best?.Source ?? "none", best?.QualityScore ?? 0, candidates.Count);

        return new BestOfBreedResult(symbol, eventType, best, candidates);
    }

    /// <inheritdoc />
    public async Task<DataQualityScoringReport> GenerateReportAsync(CancellationToken ct = default)
    {
        var assessments = new List<QualityAssessment>();
        var metadataUpdates = _metadataService is null
            ? null
            : new List<QualityAssessmentMetadataUpdate>();

        if (!Directory.Exists(_options.RootPath))
            return new DataQualityScoringReport(DateTime.UtcNow, assessments, new QualityReportSummary());

        var allFiles = Directory.EnumerateFiles(_options.RootPath, "*", SearchOption.AllDirectories)
            .Where(f => DataExtensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // Forget files that retention or compression removed.
        foreach (var removed in _contentScores.Keys.Except(allFiles, StringComparer.Ordinal))
            _contentScores.TryRemove(removed, out _);

        foreach (var file in allFiles)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var assessment = await ScoreFileAsync(file, persistMetadata: false, ct).ConfigureAwait(false);
                assessments.Add(assessment);
                metadataUpdates?.Add(new QualityAssessmentMetadataUpdate(
                    FilePath: assessment.FilePath,
                    Score: assessment.CompositeScore,
                    Insight: CreateQualityInsight(assessment),
                    ScoredBy: "DataQualityScoringService"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller cancellation stops the report; it is not one file that failed to score.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to score file {File}", file);
            }
        }

        if (metadataUpdates is { Count: > 0 })
        {
            await _metadataService!.SetQualityAssessmentsAsync(metadataUpdates, ct).ConfigureAwait(false);
        }

        var summary = new QualityReportSummary
        {
            TotalFiles = assessments.Count,
            AverageScore = assessments.Count > 0 ? assessments.Average(a => a.CompositeScore) : 0,
            HighQualityFiles = assessments.Count(a => a.CompositeScore >= 0.8),
            MediumQualityFiles = assessments.Count(a => a.CompositeScore >= 0.5 && a.CompositeScore < 0.8),
            LowQualityFiles = assessments.Count(a => a.CompositeScore < 0.5),
            BySource = assessments.GroupBy(a => a.Source)
                .ToDictionary(g => g.Key, g => g.Average(a => a.CompositeScore)),
            BySymbol = assessments.GroupBy(a => a.Symbol)
                .ToDictionary(g => g.Key, g => g.Average(a => a.CompositeScore))
        };

        return new DataQualityScoringReport(DateTime.UtcNow, assessments, summary);
    }

    private static DataInsight CreateQualityInsight(QualityAssessment assessment)
    {
        return new DataInsight(
            Category: "quality",
            Description: $"Quality score: {assessment.CompositeScore:F3} ({GetQualityGrade(assessment.CompositeScore)})",
            NumericValue: assessment.CompositeScore,
            Unit: "score",
            ComputedAtUtc: assessment.AssessedAtUtc,
            Severity: assessment.CompositeScore < 0.5 ? InsightSeverity.Warning : InsightSeverity.Info);
    }

    /// <summary>Scores that depend only on what a file holds.</summary>
    private readonly record struct ContentScores(double Completeness, double Sequence, double Format)
    {
        public static ContentScores Empty => new(0.0, 1.0, 0.0);
        public static ContentScores Unreadable => new(0.0, 0.5, 0.0);
    }

    private const int ContentSampleLines = 10_000;
    private const int FormatSampleLines = 1_000;

    private async Task<ContentScores> GetContentScoresAsync(FileInfo file, CancellationToken ct)
    {
        if (_contentScores.TryGetValue(file.FullName, out var known) &&
            known.Length == file.Length && known.WrittenUtc == file.LastWriteTimeUtc)
            return known.Scores;

        ContentScores scores;
        try
        {
            scores = await ReadContentScoresAsync(file, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // An unread file has no score; do not report it as empty or malformed.
            throw;
        }
        catch (Exception ex)
        {
            // A read that failed is tried again next time.
            _logger.LogWarning(ex, "Failed to read {FilePath} for quality scoring", file.FullName);
            return ContentScores.Unreadable;
        }

        // Keep the scores only if the file did not change while it was read.
        var after = new FileInfo(file.FullName);
        if (after.Exists && after.Length == file.Length && after.LastWriteTimeUtc == file.LastWriteTimeUtc)
            _contentScores[file.FullName] = (file.Length, file.LastWriteTimeUtc, scores);
        return scores;
    }

    /// <summary>Reads the start of the file once and takes every content score from it.</summary>
    private static async Task<ContentScores> ReadContentScoresAsync(FileInfo file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (file.Length == 0)
            return ContentScores.Empty;
        if (file.Name.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase))
            return new ContentScores(1.0, 1.0, 1.0); // Not line-oriented; a written Parquet file is well-formed

        await using var stored = new FileStream(
            file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous);
        await using var decompressed = OpenDecompressed(file.Name, stored);
        using var reader = new StreamReader(decompressed ?? stored);

        long lines = 0, blankLines = 0, records = 0, malformed = 0, sequenceErrors = 0, lastSequence = -1;
        while (records < ContentSampleLines && await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var blank = string.IsNullOrWhiteSpace(line);
            if (lines < ContentSampleLines)
            {
                lines++;
                if (blank)
                    blankLines++;
            }

            if (blank)
                continue;
            records++;
            if (records <= FormatSampleLines && !IsJson(line))
                malformed++;
            if (TryReadSequence(line, out var sequence))
            {
                // Going back and leaving a gap both count once.
                if (lastSequence >= 0 && (sequence < lastSequence || sequence > lastSequence + 1))
                    sequenceErrors++;
                lastSequence = sequence;
            }
        }

        if (lines == 0)
            return ContentScores.Empty;
        var sampled = Math.Min(records, FormatSampleLines);
        return new ContentScores(
            Math.Clamp(1.0 - ((double)blankLines / lines), 0.0, 1.0),
            records == 0 ? 1.0 : Math.Clamp(1.0 - ((double)sequenceErrors / records * 10), 0.0, 1.0),
            sampled == 0 ? 0.0 : (double)(sampled - malformed) / sampled);
    }

    private static Stream? OpenDecompressed(string name, Stream stored) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".gz" => new GZipStream(stored, CompressionMode.Decompress),
        ".zst" => new DecompressionStream(stored),
        _ => null
    };

    private static bool IsJson(string line)
    {
        try
        {
            using var parsed = System.Text.Json.JsonDocument.Parse(line);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static bool TryReadSequence(string line, out long sequence)
    {
        const string Property = "\"sequence\":";
        sequence = 0;
        var start = line.IndexOf(Property, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return false;

        start += Property.Length;
        while (start < line.Length && !char.IsDigit(line[start]) && line[start] != '-')
            start++;
        var end = start;
        while (end < line.Length && (char.IsDigit(line[end]) || line[end] == '-'))
            end++;
        return long.TryParse(line.AsSpan(start, end - start), out sequence);
    }

    private static double ComputeFreshnessScore(FileInfo fileInfo)
    {
        var age = DateTime.UtcNow - fileInfo.LastWriteTimeUtc;
        if (age.TotalHours < 1)
            return 1.0;
        if (age.TotalDays < 1)
            return 0.95;
        if (age.TotalDays < 7)
            return 0.9;
        if (age.TotalDays < 30)
            return 0.8;
        if (age.TotalDays < 90)
            return 0.7;
        if (age.TotalDays < 365)
            return 0.6;
        return 0.5;
    }

    private double ComputeSourceReliabilityScore(string source)
    {
        if (_sourceRegistry == null)
            return 0.8;

        var info = _sourceRegistry.GetSourceInfo(source);
        if (info == null)
            return 0.5;

        return info.Reliability ?? 0.8;
    }

    private static double CalculateCompositeScore(Dictionary<string, double> dimensions)
    {
        // Weighted scoring
        var weights = new Dictionary<string, double>
        {
            ["completeness"] = 0.30,
            ["sequence_integrity"] = 0.25,
            ["freshness"] = 0.10,
            ["format_quality"] = 0.20,
            ["source_reliability"] = 0.15
        };

        double weightedSum = 0;
        double totalWeight = 0;

        foreach (var kvp in dimensions)
        {
            if (weights.TryGetValue(kvp.Key, out var weight))
            {
                weightedSum += kvp.Value * weight;
                totalWeight += weight;
            }
        }

        return totalWeight > 0 ? Math.Clamp(weightedSum / totalWeight, 0.0, 1.0) : 0.0;
    }

    private static string GetQualityGrade(double score) => score switch
    {
        >= 0.9 => "Excellent",
        >= 0.8 => "Good",
        >= 0.6 => "Fair",
        >= 0.4 => "Poor",
        _ => "Critical"
    };
}

/// <summary>
/// Interface for data quality scoring service.
/// </summary>
public interface IDataQualityScoringService
{
    Task<QualityAssessment> ScoreFileAsync(string filePath, CancellationToken ct = default);
    Task<BestOfBreedResult> SelectBestSourceAsync(string symbol, string eventType, DateTimeOffset? date = null, CancellationToken ct = default);
    Task<DataQualityScoringReport> GenerateReportAsync(CancellationToken ct = default);
}

// Quality scoring types
public sealed record QualityAssessment(
    string FilePath,
    string Symbol,
    string Source,
    string EventType,
    double CompositeScore,
    IReadOnlyDictionary<string, double> Dimensions,
    DateTime AssessedAtUtc,
    long FileSize,
    IReadOnlyList<QualityIssue> Issues)
{
    public static QualityAssessment Empty(string filePath) => new(
        filePath, "Unknown", "Unknown", "Unknown", 0.0,
        new Dictionary<string, double>(), DateTime.UtcNow, 0, Array.Empty<QualityIssue>());
}

public sealed record QualityIssue(
    string Category,
    string Description,
    QualityIssueSeverity Severity);

public enum QualityIssueSeverity : byte { Info, Warning, Error }

public sealed record BestOfBreedResult(
    string Symbol,
    string EventType,
    SourceCandidate? Best,
    IReadOnlyList<SourceCandidate> Candidates);

public sealed record SourceCandidate(
    string FilePath,
    string Source,
    double QualityScore,
    long FileSize,
    QualityAssessment Assessment);

public sealed record DataQualityScoringReport(
    DateTime GeneratedAtUtc,
    IReadOnlyList<QualityAssessment> Assessments,
    QualityReportSummary Summary);

/// <summary>
/// Summarizes retained file quality scores by quality band, source, and symbol.
/// </summary>
public sealed class QualityReportSummary
{
    public int TotalFiles { get; set; }
    public double AverageScore { get; set; }
    public int HighQualityFiles { get; set; }
    public int MediumQualityFiles { get; set; }
    public int LowQualityFiles { get; set; }
    public Dictionary<string, double> BySource { get; set; } = new();
    public Dictionary<string, double> BySymbol { get; set; } = new();
}
