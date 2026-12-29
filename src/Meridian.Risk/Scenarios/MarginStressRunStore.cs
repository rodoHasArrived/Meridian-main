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
    private const int MaxBufferedListingBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private readonly WriteOnceJsonStore<MarginStressRunRecord> _runs = new(
        Path.Combine(dataRoot, "risk", "margin-stress-runs"),
        (JsonTypeInfo<MarginStressRunRecord>)JsonOptions.GetTypeInfo(typeof(MarginStressRunRecord)),
        "stress run",
        static record => record.Run is not null && record.Owners is not null);

    // Retained runs never change, so a listing reads only runs it has not summarized yet. Opening, comparing and
    // verifying a run still read its file.
    private readonly WriteOnceProjections<Listing> _listings = new();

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

    internal sealed record Listing(DateTimeOffset ExecutedAtUtc, IReadOnlyList<MarginStressRunOwner> Owners,
        Func<MarginStressRunSummaryDto> Summary);

    internal async Task<(IReadOnlyList<Listing> Runs, int UnreadableCount)> ListSummariesAsync(CancellationToken ct)
    {
        var (items, unreadable, _) = await _runs.ListProjectedAsync(MaxReadRuns, Project, _listings, MaxBufferedListingBytes, ct).ConfigureAwait(false);
        return (items.OrderByDescending(static item => item.ExecutedAtUtc).ToArray(), unreadable);
    }

    private static Listing Project(MarginStressRunRecord record)
    {
        try
        {
            var summary = new MarginStressRunSummaryDto(
                RunId: record.Run.RunId,
                ExecutedAtUtc: record.Run.ExecutedAtUtc,
                ExecutedBy: record.Run.ExecutedBy,
                ModelVersion: record.Run.ModelVersion,
                Note: record.Run.Note,
                ScenarioNames: record.Run.Scenarios.Select(static s => s.Scenario.Name).ToArray(),
                AccountCount: record.Run.Baselines.Count,
                ModeledBreachCount: record.Run.Scenarios.Sum(static s => s.Accounts.Count(static a => a.ModeledBreach == true)),
                ProposalCount: record.Run.Proposals?.Count ?? 0,
                SourceRunId: record.Run.SourceRunId);
            return new(record.Run.ExecutedAtUtc, record.Owners, () => summary);
        }
        catch (Exception error) when (error is ArgumentNullException or NullReferenceException or OverflowException)
        {
            // As before, malformed nested data fails only if the run reaches the visible page.
            return new(record.Run.ExecutedAtUtc, record.Owners, () => throw error);
        }
    }

    internal static bool IsValidRunId(string? runId) => WriteOnceJsonStore<MarginStressRunRecord>.IsValidId(runId);
}
