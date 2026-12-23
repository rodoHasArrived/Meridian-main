using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Serialization;
using Meridian.Storage.Archival;

namespace Meridian.Execution.Services;

/// <summary>Retained broker reconciliation reports for one account, newest first.</summary>
/// <param name="AccountId">The account the history belongs to.</param>
/// <param name="Reports">The newest retained reports, clean ones included.</param>
/// <param name="HasMore">True when older retained reports were left out by the limit.</param>
/// <param name="UnreadableReportCount">Retained lines that could not be read; never silently dropped.</param>
public sealed record ReconciliationReportHistory(
    string AccountId,
    IReadOnlyList<ReconciliationReport> Reports,
    bool HasMore,
    int UnreadableReportCount);

/// <summary>Append-only retention of <see cref="ReconciliationReport"/> per account.</summary>
public interface IReconciliationReportStore
{
    Task AppendAsync(ReconciliationReport report, CancellationToken ct = default);

    Task<ReconciliationReportHistory> ReadAsync(string accountId, int limit, CancellationToken ct = default);
}

/// <summary>
/// JSONL store with one directory per account and one file per UTC day. The day partition bounds
/// the copy each atomic append makes. Lines are never rewritten or removed. One host process writes
/// a data root; appends within it are serialized here.
/// </summary>
public sealed class JsonlReconciliationReportStore : IReconciliationReportStore
{
    private readonly string _root;
    private readonly SemaphoreSlim _appendGate = new(1, 1);

    public JsonlReconciliationReportStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _root = Path.Combine(dataRoot, "execution", "reconciliation-reports");
    }

    /// <inheritdoc />
    public async Task AppendAsync(ReconciliationReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.AccountId);

        var day = report.ReconciledAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var path = Path.Combine(AccountDirectory(report.AccountId), day + ".jsonl");
        var json = JsonSerializer.Serialize(report, ExecutionJsonContext.Default.ReconciliationReport);

        await _appendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AtomicFileWriter.AppendLinesAsync(path, [json], ct).ConfigureAwait(false);
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<ReconciliationReportHistory> ReadAsync(string accountId, int limit, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        var directory = AccountDirectory(accountId);
        if (!Directory.Exists(directory))
            return new ReconciliationReportHistory(accountId, [], HasMore: false, UnreadableReportCount: 0);

        var reports = new List<ReconciliationReport>();
        var unreadable = 0;
        // Day names sort chronologically, so reading stops once a newer day fills the limit.
        foreach (var file in Directory.GetFiles(directory, "*.jsonl").OrderDescending(StringComparer.Ordinal))
        {
            if (reports.Count > limit)
                break;
            var dayReports = new List<ReconciliationReport>();
            await foreach (var line in File.ReadLinesAsync(file, ct).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (TryRead(line, accountId) is { } report)
                    dayReports.Add(report);
                else
                    unreadable++;
            }

            // Append order breaks a timestamp tie, so the later line stays the newer report.
            dayReports.Reverse();
            reports.AddRange(dayReports.OrderByDescending(static report => report.ReconciledAt));
        }

        return new ReconciliationReportHistory(accountId, reports.Take(limit).ToArray(), reports.Count > limit, unreadable);
    }

    private static ReconciliationReport? TryRead(string line, string accountId)
    {
        try
        {
            var report = JsonSerializer.Deserialize(line, ExecutionJsonContext.Default.ReconciliationReport);
            return string.Equals(report?.AccountId, accountId, StringComparison.OrdinalIgnoreCase) ? report : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Account ids come from brokers and from requests; hashing keeps them out of the path.
    private string AccountDirectory(string accountId) =>
        Path.Combine(_root, Sha256Digest.ComputeUtf8(accountId.ToUpperInvariant()));
}
