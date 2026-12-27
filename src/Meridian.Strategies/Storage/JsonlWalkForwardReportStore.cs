using System.Text.Json;
using Meridian.Storage.Archival;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Serialization;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Storage;

/// <summary>
/// JSONL store under <c>strategies/walk-forward-reports</c>. Concurrency posture: reads and appends hold an exclusive
/// lock file, as the promotion history does, so another writer in this or another process waits.
/// </summary>
public sealed class JsonlWalkForwardReportStore : IWalkForwardReportStore
{
    private readonly string _historyPath;
    private readonly string _lockPath;
    private readonly ILogger<JsonlWalkForwardReportStore>? _logger;

    public JsonlWalkForwardReportStore(string dataRoot, ILogger<JsonlWalkForwardReportStore>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "strategies", "walk-forward-reports");
        _historyPath = Path.Combine(directory, "reports.jsonl");
        _lockPath = Path.Combine(directory, "reports.lock");
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task AppendAsync(RetainedWalkForwardReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.IsIntact())
            throw new ArgumentException("Only a sealed walk-forward report can be retained.", nameof(report));

        var json = JsonSerializer.Serialize(report, WalkForwardReportJsonContext.Default.RetainedWalkForwardReport);
        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        await AtomicFileWriter.AppendLinesAsync(_historyPath, [json], ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RetainedWalkForwardReport?> FindAsync(string reportId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        return (await LoadAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(report => string.Equals(report.ReportId, reportId, StringComparison.Ordinal));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RetainedWalkForwardReport>> ListForRunAsync(string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return (await LoadAsync(ct).ConfigureAwait(false))
            .Where(report => string.Equals(report.RunId, runId, StringComparison.Ordinal))
            .ToArray();
    }

    private async Task<List<RetainedWalkForwardReport>> LoadAsync(CancellationToken ct)
    {
        var reports = new List<RetainedWalkForwardReport>();
        if (!File.Exists(_historyPath))
            return reports;

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        var unusable = 0;
        await foreach (var line in File.ReadLinesAsync(_historyPath, ct).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (TryRead(line) is { } report)
                reports.Add(report);
            else
                unusable++;
        }

        if (unusable > 0)
            _logger?.LogWarning("Ignored {UnusableCount} walk-forward report line(s) that are unreadable or no longer match their id", unusable);
        return reports;
    }

    private static RetainedWalkForwardReport? TryRead(string line)
    {
        try
        {
            var report = JsonSerializer.Deserialize(line, WalkForwardReportJsonContext.Default.RetainedWalkForwardReport);
            return report is { ReportId: not null, RunId: not null, Windows: not null } && report.IsIntact() ? report : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
