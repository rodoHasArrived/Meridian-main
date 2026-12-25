using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.FinancialOperations.AccountingSystem;

/// <summary>What happened to one external journal since the last committed sync.</summary>
public enum ExternalGlChangeKind
{
    Added,
    Revised,

    /// <summary>The provider reported the journal deleted.</summary>
    Deleted,

    /// <summary>
    /// A complete rescan of a date window no longer contains the journal. It was deleted or re-dated
    /// outside the window; the rescan cannot tell which, so the journal stays known until a later
    /// read finds it or the provider reports the deletion.
    /// </summary>
    MissingFromRescan
}

/// <summary>
/// The last position a sync committed for one provider and scope. <see cref="Cursor"/> is
/// provider-specific (a Xero journal number, a NetSuite last-modified time, a QuickBooks Online
/// change-data time) and is stored as text. <see cref="Sequence"/> increases by one per commit.
/// </summary>
public sealed record ExternalGlSyncWatermark(
    string ProviderId,
    string ScopeKey,
    string Cursor,
    long Sequence,
    DateTimeOffset CommittedAtUtc);

/// <summary>A known external journal: its identity, date and a hash of its content.</summary>
public sealed record ExternalGlJournalFingerprint(string ExternalJournalEntryId, DateOnly AccountingDate, string ContentHash);

/// <summary>
/// One batch read from a provider since the last watermark.
/// <paramref name="IsComplete"/> is false when the read stopped early (error, timeout, paging
/// failure); an incomplete batch is reported but never advances the watermark.
/// <paramref name="FullRescanWindow"/> is set only when the batch is a declared complete reread
/// of an accounting-date window; only then is a missing journal reported, as missing from the rescan.
/// <paramref name="IsBaseline"/> marks the first read of a scope: existing history is recorded
/// as known and never reported as late entries into closed periods.
/// </summary>
public sealed record ExternalGlSyncBatch(
    string ProviderId,
    string ScopeKey,
    string? NextCursor,
    bool IsComplete,
    IReadOnlyList<AccountingSystemJournalEntryDto> Journals,
    IReadOnlyList<string> DeletedJournalEntryIds,
    (DateOnly Start, DateOnly End)? FullRescanWindow = null,
    bool IsBaseline = false);

/// <summary>One detected change. <see cref="AffectsClosedPeriod"/> is true when either the old or new accounting date is on or before the closed-through date.</summary>
public sealed record ExternalGlJournalChange(
    string ExternalJournalEntryId,
    ExternalGlChangeKind Kind,
    DateOnly? PreviousAccountingDate,
    DateOnly? AccountingDate,
    string? PreviousContentHash,
    string? ContentHash,
    bool AffectsClosedPeriod,
    string Detail);

/// <summary>Result of <see cref="ExternalGlChangeDetector.Detect"/>.</summary>
public sealed record ExternalGlSyncResult(
    IReadOnlyList<ExternalGlJournalChange> Changes,
    IReadOnlyList<ExternalGlJournalFingerprint> KnownJournals,
    bool CanAdvanceWatermark,
    string? NextCursor,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Changes that reach into a closed period and need a governed break.</summary>
    public IReadOnlyList<ExternalGlJournalChange> PostCloseChanges =>
        Changes.Where(change => change.AffectsClosedPeriod).ToArray();
}

/// <summary>
/// Compares an incremental batch from an external GL with the journals Meridian already knows.
/// It reports added, revised and deleted journals and flags those that land in a period Meridian
/// has closed: a backdated entry or an edit after close changes figures already reviewed.
/// </summary>
public static class ExternalGlChangeDetector
{
    public static ExternalGlSyncResult Detect(
        IReadOnlyList<ExternalGlJournalFingerprint> known,
        ExternalGlSyncBatch batch,
        DateOnly? closedThrough)
    {
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.IsBaseline && known.Count > 0)
            throw new ArgumentException("A baseline read is only valid for a scope with no known journals.", nameof(batch));
        var warnings = new List<string>();
        var state = known.ToDictionary(item => item.ExternalJournalEntryId, StringComparer.OrdinalIgnoreCase);
        var changes = new List<ExternalGlJournalChange>();
        bool Closed(DateOnly? date) => closedThrough is { } through && date is { } value && value <= through;

        var latest = new Dictionary<string, AccountingSystemJournalEntryDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var journal in batch.Journals)
        {
            if (latest.ContainsKey(journal.ExternalJournalEntryId))
                warnings.Add($"Journal {journal.ExternalJournalEntryId} appears more than once in the batch; the last copy is used.");
            latest[journal.ExternalJournalEntryId] = journal;
        }

        var seen = new HashSet<string>(latest.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var journal in latest.Values.OrderBy(journal => journal.ExternalJournalEntryId, StringComparer.Ordinal))
        {
            var hash = ContentHash(journal);
            if (!state.TryGetValue(journal.ExternalJournalEntryId, out var previous))
            {
                if (batch.IsBaseline)
                {
                    state[journal.ExternalJournalEntryId] = new ExternalGlJournalFingerprint(journal.ExternalJournalEntryId, journal.AccountingDate, hash);
                    continue;
                }

                var closed = Closed(journal.AccountingDate);
                changes.Add(new ExternalGlJournalChange(journal.ExternalJournalEntryId, ExternalGlChangeKind.Added, null,
                    journal.AccountingDate, null, hash, closed,
                    closed ? $"New entry dated {journal.AccountingDate:yyyy-MM-dd} lands in a closed period (closed through {closedThrough:yyyy-MM-dd})."
                        : "New entry."));
            }
            else if (!string.Equals(previous.ContentHash, hash, StringComparison.Ordinal) || previous.AccountingDate != journal.AccountingDate)
            {
                var closed = Closed(previous.AccountingDate) || Closed(journal.AccountingDate);
                changes.Add(new ExternalGlJournalChange(journal.ExternalJournalEntryId, ExternalGlChangeKind.Revised,
                    previous.AccountingDate, journal.AccountingDate, previous.ContentHash, hash, closed,
                    closed ? "Entry was edited in, or moved into or out of, a closed period." : "Entry was edited."));
            }

            state[journal.ExternalJournalEntryId] = new ExternalGlJournalFingerprint(journal.ExternalJournalEntryId, journal.AccountingDate, hash);
        }

        var deleted = new HashSet<string>(batch.DeletedJournalEntryIds, StringComparer.OrdinalIgnoreCase);
        if (batch.FullRescanWindow is { } window)
        {
            if (!batch.IsComplete)
            {
                warnings.Add("The rescan did not complete, so missing journals are not reported.");
            }
            else
            {
                foreach (var item in state.Values
                             .Where(item => item.AccountingDate >= window.Start && item.AccountingDate <= window.End &&
                                 !seen.Contains(item.ExternalJournalEntryId) && !deleted.Contains(item.ExternalJournalEntryId))
                             .OrderBy(item => item.ExternalJournalEntryId, StringComparer.Ordinal))
                {
                    var closed = Closed(item.AccountingDate);
                    changes.Add(new ExternalGlJournalChange(item.ExternalJournalEntryId, ExternalGlChangeKind.MissingFromRescan,
                        item.AccountingDate, null, item.ContentHash, null, closed,
                        "The rescan no longer contains this entry: it was deleted or re-dated outside the window. Confirm with the provider."));
                }
            }
        }

        foreach (var id in deleted.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Contains(id))
            {
                warnings.Add($"Journal {id} is reported both deleted and present; it is kept as present.");
                continue;
            }

            if (!state.Remove(id, out var previous))
            {
                warnings.Add($"Deleted journal {id} was never known to Meridian.");
                continue;
            }

            var closed = Closed(previous.AccountingDate);
            changes.Add(new ExternalGlJournalChange(id, ExternalGlChangeKind.Deleted, previous.AccountingDate, null, previous.ContentHash, null,
                closed, closed ? "Entry was deleted from a closed period." : "Entry was deleted."));
        }

        var canAdvance = batch.IsComplete && !string.IsNullOrWhiteSpace(batch.NextCursor);
        if (!batch.IsComplete)
            warnings.Add("The batch is incomplete; the watermark stays where it was and the next run rereads from it.");

        return new ExternalGlSyncResult(changes,
            state.Values.OrderBy(item => item.ExternalJournalEntryId, StringComparer.Ordinal).ToArray(),
            canAdvance, batch.NextCursor, warnings);
    }

    /// <summary>
    /// SHA-256 over a canonical form of the journal: date, currency and every line sorted by line id,
    /// with amounts in invariant culture and trailing zeros removed, so 100 and 100.00 hash the same.
    /// Descriptions are included so a relabelled entry counts as revised.
    /// </summary>
    public static string ContentHash(AccountingSystemJournalEntryDto journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var builder = new StringBuilder();
        builder.Append(journal.AccountingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
            .Append(journal.Currency.ToUpperInvariant()).Append('|').Append(journal.Description).Append('\n');
        foreach (var line in journal.Lines.OrderBy(line => line.ExternalLineId, StringComparer.Ordinal)
                     .ThenBy(line => line.ExternalAccountId, StringComparer.Ordinal))
        {
            builder.Append(line.ExternalLineId).Append('|').Append(line.ExternalAccountId).Append('|')
                .Append(CanonicalAmount(line.Debit)).Append('|')
                .Append(CanonicalAmount(line.Credit)).Append('|')
                .Append(line.Currency.ToUpperInvariant()).Append('|').Append(line.Description).Append('\n');
        }

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    private static string CanonicalAmount(decimal value) =>
        (value / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// File-backed store of sync watermarks and known journal fingerprints, one JSON file per provider
/// and scope, replaced atomically. A commit must name the sequence it read; a stale sequence is
/// refused so two runs cannot both advance the same watermark. Every store instance in the process
/// shares one gate per directory. After the first commit an establishment marker is kept beside the
/// state, so a state file that later goes missing fails loudly instead of loading as empty. This is
/// single-host storage and does not coordinate two hosts writing the same directory.
/// </summary>
public sealed class FileExternalGlSyncStateStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _directory;
    private readonly SemaphoreSlim _gate;

    public FileExternalGlSyncStateStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _gate = Gates.GetOrAdd(_directory, static _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>
    /// The retained state, or an empty state with sequence 0 when nothing was ever committed.
    /// Throws when the scope was established but its state file is missing.
    /// </summary>
    public async Task<ExternalGlSyncState> LoadAsync(string providerId, string scopeKey, CancellationToken ct = default)
    {
        var path = PathFor(providerId, scopeKey);
        if (!File.Exists(path))
        {
            if (File.Exists(MarkerFor(path)))
                throw new InvalidOperationException($"Retained external GL sync state '{path}' is missing; restore it before continuing.");
            return new ExternalGlSyncState(null, []);
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, ExternalGlSyncJsonContext.Default.ExternalGlSyncState, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException($"External GL sync state '{path}' is empty or unreadable.");
    }

    /// <summary>
    /// Commits the result of a complete batch. Returns false and changes nothing when the result
    /// cannot advance or when <paramref name="expectedSequence"/> no longer matches the retained one.
    /// </summary>
    public async Task<bool> CommitAsync(
        string providerId,
        string scopeKey,
        long expectedSequence,
        ExternalGlSyncResult result,
        DateTimeOffset committedAtUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.CanAdvanceWatermark || result.NextCursor is null)
            return false;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(providerId, scopeKey, ct).ConfigureAwait(false);
            if ((current.Watermark?.Sequence ?? 0) != expectedSequence)
                return false;
            var next = new ExternalGlSyncState(
                new ExternalGlSyncWatermark(providerId, scopeKey, result.NextCursor, expectedSequence + 1, committedAtUtc),
                result.KnownJournals);
            Directory.CreateDirectory(_directory);
            var path = PathFor(providerId, scopeKey);
            AtomicFileWriter.Write(path, JsonSerializer.Serialize(next, ExternalGlSyncJsonContext.Default.ExternalGlSyncState), ct);
            // The marker follows the state: if it is not written the next load still finds the state.
            if (!File.Exists(MarkerFor(path)))
                AtomicFileWriter.Write(MarkerFor(path), $"{providerId}\n{scopeKey}\n", ct);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string PathFor(string providerId, string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        var name = Sha256Digest.ComputeUtf8($"{providerId}\n{scopeKey}")[..32];
        return Path.Combine(_directory, $"gl-sync-{name}.json");
    }

    private static string MarkerFor(string statePath) => Path.ChangeExtension(statePath, ".established");
}

/// <summary>Retained sync state for one provider and scope.</summary>
public sealed record ExternalGlSyncState(ExternalGlSyncWatermark? Watermark, IReadOnlyList<ExternalGlJournalFingerprint> KnownJournals);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ExternalGlSyncState))]
internal sealed partial class ExternalGlSyncJsonContext : JsonSerializerContext;
