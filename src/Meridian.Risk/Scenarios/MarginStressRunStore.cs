using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Archival;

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
    private readonly string _directory = Path.Combine(dataRoot, "risk", "margin-stress-runs");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task SaveAsync(MarginStressRunRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var path = PathFor(record.Run.RunId)
            ?? throw new ArgumentException("A stress run id must be a 32-character hexadecimal id.", nameof(record));
        if (File.Exists(path))
            throw new InvalidOperationException($"Stress run {record.Run.RunId} is already retained and cannot be rewritten.");
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_directory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".staging";
        try
        {
            // Reuse durable staging, but never its overwrite publication mode for a retained ID.
            await AtomicFileWriter.WriteAsync(staging, bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            try
            {
                // File.Move(overwrite: false) checks then renames on Unix, so two racing writers
                // could both publish and the later silently replace the retained run.
                AtomicFileWriter.PublishNew(staging, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                throw new InvalidOperationException($"Stress run {record.Run.RunId} is already retained and cannot be rewritten.");
            }

            // The complete run is now published. Finish durability even if the caller cancels.
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(_directory, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }

    /// <summary>Returns the run, or null when no run has that id. An unreadable file is an error, not absence.</summary>
    public async Task<MarginStressRunRecord?> GetAsync(string runId, CancellationToken ct = default)
    {
        var path = PathFor(runId);
        if (path is null || !File.Exists(path))
            return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<MarginStressRunRecord>(stream, JsonOptions, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException($"Retained stress run {runId} is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Retained stress run {runId} could not be read.", ex);
        }
    }

    /// <summary>Most recent retained runs first. Unreadable files are skipped and counted.</summary>
    public async Task<(IReadOnlyList<MarginStressRunRecord> Runs, int UnreadableCount)> ListAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_directory))
            return ([], 0);
        var files = new DirectoryInfo(_directory).GetFiles("*.json")
            .OrderByDescending(static file => file.LastWriteTimeUtc)
            .Take(MaxReadRuns)
            .ToArray();
        var runs = new List<MarginStressRunRecord>(files.Length);
        var unreadable = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var stream = file.OpenRead();
                var record = await JsonSerializer.DeserializeAsync<MarginStressRunRecord>(stream, JsonOptions, ct).ConfigureAwait(false);
                if (record?.Run is null || record.Owners is null)
                    unreadable++;
                else
                    runs.Add(record);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                unreadable++;
            }
        }

        return (runs.OrderByDescending(static run => run.Run.ExecutedAtUtc).ToArray(), unreadable);
    }

    private string? PathFor(string? runId)
        => IsValidRunId(runId) ? Path.Combine(_directory, $"{runId}.json") : null;

    internal static bool IsValidRunId(string? runId)
        => runId is { Length: 32 } && runId.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
