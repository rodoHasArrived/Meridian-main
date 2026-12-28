using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Retains accepted collateral deliveries in scope and in arrival order. The bounded projection
/// is a rebuildable checkpoint. A crash after append leaves a complete delivery to replay.
/// </summary>
internal sealed class CollateralObservationJournal(string root)
{
    // The scope lock serializes checkpoint verification, including writes from other hosts.
    private sealed record VerifiedCheckpoint(long Sequence, string Digest);
    private readonly ConcurrentDictionary<CollateralTenantScope, VerifiedCheckpoint> _verified = new();
    private sealed record Entry(CollateralTenantScope Scope, long Sequence, DateTimeOffset ReceivedAt,
        string RecordedBy, IReadOnlyList<CollateralInputRow> Rows);
    private sealed record Envelope(string Body, string Digest);

    internal static bool Scoped(CollateralTenantScope scope) =>
        !string.IsNullOrWhiteSpace(scope.TenantId) && !string.IsNullOrWhiteSpace(scope.CompanyId) &&
        scope.TenantId != "all" && scope.CompanyId != "all";

    internal static bool StorageFailure(Exception error) =>
        error is InvalidDataException or InvalidOperationException or JsonException or IOException
            or UnauthorizedAccessException or TimeoutException or OverflowException;

    private string DirectoryFor(CollateralTenantScope scope)
    {
        if (!Scoped(scope))
            throw new UnauthorizedAccessException();
        return Path.Combine(root, "collateral", Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(scope)));
    }

    private static Task<FileStream> LockAsync(string directory, CancellationToken ct) =>
        CrossProcessFileLock.AcquireAsync(Path.Combine(directory, "writer.lock"), TimeSpan.FromSeconds(10), ct);

    private static string DeliveryPath(string directory, long sequence) =>
        Path.Combine(directory, sequence.ToString("D20", CultureInfo.InvariantCulture) + ".batch");

    private static Task SaveAsync(string path, Entry entry, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(entry);
        return AtomicFileWriter.WriteAsync(path,
            JsonSerializer.Serialize(new Envelope(body, Sha256Digest.ComputeUtf8(body))), ct);
    }

    private static async Task<Entry> LoadAsync(string path, CollateralTenantScope scope, int limit, CancellationToken ct)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        if (envelope?.Body is null || Sha256Digest.ComputeUtf8(envelope.Body) != envelope.Digest ||
            JsonSerializer.Deserialize<Entry>(envelope.Body) is not { } entry ||
            entry.Scope != scope || entry.Sequence < 1 || entry.ReceivedAt == default || string.IsNullOrWhiteSpace(entry.RecordedBy) ||
            entry.Rows is not { Count: > 0 } || entry.Rows.Count > limit || !CollateralDeliveryValidator.TryValidate(entry.Rows, out _))
            throw new InvalidDataException("Invalid retained collateral delivery.");
        return entry;
    }

    private static VerifiedCheckpoint Identify(Entry entry) =>
        new(entry.Sequence, Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(entry)));

    private async Task<(CollateralIngestionBuffer Buffer, long Sequence)> RestoreAsync(
        string directory, CollateralTenantScope scope, CancellationToken ct)
    {
        var buffer = new CollateralIngestionBuffer();
        var path = Path.Combine(directory, "current.json");
        var checkpoint = File.Exists(path)
            ? await LoadAsync(path, scope, CollateralIngestionBuffer.MaxBufferedRows, ct).ConfigureAwait(false)
            : null;
        var sequence = checkpoint?.Sequence ?? 0;
        var verified = _verified.GetValueOrDefault(scope);
        var seen = 0L;
        var latest = 0L;
        foreach (var file in Directory.EnumerateFiles(directory, "*.batch"))
        {
            ct.ThrowIfCancellationRequested();
            if (!long.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture,
                out var number) || number <= 0 || file != DeliveryPath(directory, number))
                throw new InvalidDataException("Invalid collateral delivery index.");
            seen++;
            latest = Math.Max(number, latest);
        }
        if (seen != latest || latest < sequence || latest < (verified?.Sequence ?? 0))
            throw new InvalidDataException("Missing collateral delivery.");
        if (latest == 0)
            return (buffer, 0);

        // Cache only the verified checkpoint identity per scope, never an unbounded set of row buffers.
        // Another writer, an interrupted checkpoint or an older backup requires replay. At the old
        // high-water mark, require the same history we already observed before accepting any tail.
        var saved = checkpoint is null ? null : Identify(checkpoint);
        var start = 0L;
        if (checkpoint is not null && saved == verified)
        {
            if (buffer.IngestBatch(scope, checkpoint.Rows) != CollateralIngestOutcome.Retained ||
                buffer.BufferedCount(scope) != checkpoint.Rows.Count)
                throw new InvalidDataException("Collateral checkpoint cannot be verified.");
            start = sequence;
        }
        while (start < latest)
        {
            ct.ThrowIfCancellationRequested();
            var index = checked(start + 1);
            var delivery = await LoadAsync(DeliveryPath(directory, index), scope, 1_000, ct).ConfigureAwait(false);
            if (delivery.Sequence != index || buffer.IngestBatch(scope, delivery.Rows) != CollateralIngestOutcome.Retained)
                throw new InvalidDataException("Collateral delivery sequence cannot be verified.");
            if (index == sequence || index == verified?.Sequence || index == latest)
            {
                var projection = delivery with { Rows = buffer.SnapshotCurrent(scope) };
                var actual = Identify(projection);
                if ((index == sequence && saved != actual) || (index == verified?.Sequence && verified != actual))
                    throw new InvalidDataException("Collateral checkpoint does not match its history.");
                if (index == latest && latest > sequence)
                {
                    await SaveAsync(path, projection, ct).ConfigureAwait(false);
                    saved = actual;
                }
            }
            start = index;
        }
        _verified[scope] = saved ?? throw new InvalidDataException("Collateral checkpoint is unavailable.");
        return (buffer, latest);
    }

    private static bool Equivalent(IReadOnlyList<CollateralInputRow> before, IReadOnlyList<CollateralInputRow> after)
    {
        if (before.Count != after.Count)
            return false;
        // Named chunks can be reinserted in another order. Preserve multiplicity, including
        // economically identical positions recorded in separate source chunks.
        var counts = before.CountBy(row => row).ToDictionary();
        foreach (var row in after)
        {
            if (!counts.TryGetValue(row, out var remaining) || remaining == 0)
                return false;
            counts[row] = remaining - 1;
        }
        return true;
    }

    internal async Task<CollateralIngestOutcome> AppendAsync(CollateralTenantScope scope, IReadOnlyList<CollateralInputRow> rows,
        string actor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (rows.Count > 1_000 || !CollateralDeliveryValidator.TryValidate(rows, out _))
            throw new InvalidDataException("Invalid collateral delivery.");
        var dir = DirectoryFor(scope);
        await using var writer = await LockAsync(dir, ct).ConfigureAwait(false);
        var (buffer, last) = await RestoreAsync(dir, scope, ct).ConfigureAwait(false);
        var before = buffer.SnapshotCurrent(scope);
        var outcome = buffer.IngestBatch(scope, rows);
        var current = buffer.SnapshotCurrent(scope);
        if (outcome != CollateralIngestOutcome.Retained || Equivalent(before, current))
            return outcome;
        var delivery = new Entry(scope, checked(last + 1), DateTimeOffset.UtcNow, actor.Trim(), rows);
        var path = DeliveryPath(dir, delivery.Sequence);
        if (File.Exists(path))
            throw new InvalidDataException("Collateral delivery already exists.");
        await SaveAsync(path, delivery, ct).ConfigureAwait(false);
        var checkpoint = delivery with { Rows = current };
        await SaveAsync(Path.Combine(dir, "current.json"), checkpoint, ct).ConfigureAwait(false);
        _verified[scope] = Identify(checkpoint);
        return outcome;
    }

    internal async Task<IReadOnlyList<CollateralInputRow>> ReadAsync(CollateralTenantScope scope, CancellationToken ct)
    {
        var dir = DirectoryFor(scope);
        await using var reader = await LockAsync(dir, ct).ConfigureAwait(false);
        var (buffer, _) = await RestoreAsync(dir, scope, ct).ConfigureAwait(false);
        return buffer.SnapshotCurrent(scope);
    }
}
