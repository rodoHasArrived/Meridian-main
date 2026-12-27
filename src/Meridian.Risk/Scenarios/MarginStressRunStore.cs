using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;

namespace Meridian.Risk.Scenarios;

/// <summary>Fund account, provider and external account a retained stress baseline was read from.</summary>
public sealed record MarginStressRunOwner(string? FundAccountId, string ProviderId, string AccountId);

/// <summary>A retained run and the evidence owners that decide who may read it.</summary>
public sealed record MarginStressRunRecord(MarginStressRunDto Run, IReadOnlyList<MarginStressRunOwner> Owners);

/// <summary>
/// Write-once retention of hypothetical margin stress runs, one file per run. A run is never
/// rewritten: a later run against changed evidence or a newer model is a new run, so earlier
/// results stay readable exactly as they were produced. Runs are analysis artifacts only and
/// hold no authoritative financial state.
/// </summary>
public sealed class MarginStressRunStore(string dataRoot)
{
    private const int MaxReadRuns = 5000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private readonly WriteOnceJsonStore<MarginStressRunRecord> _runs = new(
        Path.Combine(dataRoot, "risk", "margin-stress-runs"),
        (JsonTypeInfo<MarginStressRunRecord>)JsonOptions.GetTypeInfo(typeof(MarginStressRunRecord)),
        "stress run",
        static record => record.Run is not null && record.Owners is not null);

    public Task SaveAsync(MarginStressRunRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return _runs.SaveAsync(record.Run.RunId, record, ct);
    }

    /// <summary>Returns the run, or null when no run has that id. An unreadable file is an error, not absence.</summary>
    public Task<MarginStressRunRecord?> GetAsync(string runId, CancellationToken ct = default) => _runs.GetAsync(runId, ct);

    /// <summary>Most recent retained runs first. Unreadable files are skipped and counted.</summary>
    public async Task<(IReadOnlyList<MarginStressRunRecord> Runs, int UnreadableCount)> ListAsync(CancellationToken ct = default)
    {
        var (runs, unreadable, _) = await _runs.ListAsync(MaxReadRuns, ct).ConfigureAwait(false);
        return (runs.OrderByDescending(static run => run.Run.ExecutedAtUtc).ToArray(), unreadable);
    }

    internal static bool IsValidRunId(string? runId) => WriteOnceJsonStore<MarginStressRunRecord>.IsValidId(runId);
}
