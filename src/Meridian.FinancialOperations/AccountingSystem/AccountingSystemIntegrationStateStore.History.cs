using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.FinancialOperations.AccountingSystem;

internal sealed record AccountingReviewRevision<T>(string Key, int Sequence, string RevisionId, T Value);

public sealed partial class AccountingSystemIntegrationStateStore
{
    // The collection index is the sole commit point. Write new immutable documents first.
    // Interrupted appends can leave an unreferenced blob, never a partly published revision.
    private sealed record VersionIndex(int MeridianReviewSchema, IReadOnlyList<VersionRef> Revisions, string IndexHash);
    private sealed record VersionRef(string Key, int Sequence, string ContentHash, string? Previous, string RevisionId);
    private sealed record ReviewHistory(List<VersionRef> Revisions, Dictionary<string, string> Legacy)
    {
        public IEnumerable<VersionRef> Heads() => Revisions.GroupBy(row => row.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last());

        public void Append(string collection, string key, string contentHash)
        {
            var head = Revisions.LastOrDefault(row => string.Equals(row.Key, key, StringComparison.OrdinalIgnoreCase));
            if (head?.ContentHash == contentHash)
                return;
            Revisions.Add(Reference(collection, head?.Key ?? key, (head?.Sequence ?? 0) + 1, contentHash, head?.RevisionId));
        }
    }

    private static VersionRef Reference(string collection, string key, int sequence, string hash, string? previous)
        => new(key, sequence, hash, previous, Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
            new { collection, key, sequence, hash, previous })));

    private static string Digest(IReadOnlyList<VersionRef> versions)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(versions));

    private string RevisionPath(string hash)
    {
        if (!Sha256Digest.IsCanonical(hash))
            throw new JsonException("Invalid external GL revision identity.");
        return Path.Combine(_directory, "revisions", hash + ".json");
    }

    private ReviewHistory ReadIndex(string collection)
    {
        var path = PathFor(collection);
        var registered = ReadRegistrationCore();
        var history = new ReviewHistory([], new(StringComparer.Ordinal));
        if (!File.Exists(path))
        {
            if (registered.Collections.Contains(collection, StringComparer.Ordinal))
                throw new InvalidOperationException($"Retained accounting-system integration state '{collection}' is missing; restore it before continuing.");
            return history;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Expected a retained collection.");
        if (!doc.RootElement.TryGetProperty(nameof(VersionIndex.MeridianReviewSchema), out _))
        {
            // The old collection contains one latest row per key. Expose it as revision 1
            // without changing any bytes on read. Persist it on the next successful write.
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!keys.Add(property.Name) || property.Value.ValueKind == JsonValueKind.Null)
                    throw new JsonException("Invalid legacy review state.");
                var json = property.Value.GetRawText();
                var hash = Sha256Digest.ComputeUtf8(json);
                history.Legacy[hash] = json;
                history.Append(collection, property.Name, hash);
            }
            return history;
        }

        var index = doc.RootElement.Deserialize<VersionIndex>();
        if (index is not { MeridianReviewSchema: 2, Revisions.Count: > 0 } || index.IndexHash != Digest(index.Revisions))
            throw new JsonException("Invalid external GL revision index.");
        var heads = new Dictionary<string, VersionRef>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in index.Revisions)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.Key) || !Sha256Digest.IsCanonical(row.ContentHash))
                throw new JsonException("Invalid revision reference.");
            heads.TryGetValue(row.Key, out var prior);
            if (row != Reference(collection, prior?.Key ?? row.Key, (prior?.Sequence ?? 0) + 1, row.ContentHash, prior?.RevisionId))
                throw new JsonException("External GL revision sequence is broken.");
            heads[row.Key] = row;
            history.Revisions.Add(row);
        }
        return history;
    }

    private T ReadRevision<T>(ReviewHistory history, VersionRef row, JsonSerializerOptions options)
    {
        var json = history.Legacy.TryGetValue(row.ContentHash, out var legacy) ? legacy
            : File.ReadAllText(RevisionPath(row.ContentHash));
        if (Sha256Digest.ComputeUtf8(json) != row.ContentHash)
            throw new JsonException("External GL revision content changed.");
        var payload = JsonSerializer.Deserialize<T>(json, options);
        if (payload is null || payload is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            throw new JsonException("Empty external GL revision.");
        return payload;
    }

    private async Task WriteRevisionAsync<T>(string collection, string key, T value, JsonSerializerOptions options, CancellationToken ct)
    {
        var history = ReadIndex(collection);
        var payload = JsonSerializer.Serialize(value, options);
        var hash = Sha256Digest.ComputeUtf8(payload);
        history.Append(collection, key, hash);
        history.Legacy[hash] = payload;
        Directory.CreateDirectory(Path.Combine(_directory, "revisions"));
        foreach (var (id, json) in history.Legacy)
        {
            var path = RevisionPath(id);
            if (File.Exists(path))
            {
                if (Sha256Digest.ComputeUtf8(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)) != id)
                    throw new InvalidOperationException("External GL review history is damaged. Restore it before continuing.");
            }
            else
                await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
        }
        var manifest = new VersionIndex(2, history.Revisions, Digest(history.Revisions));
        await AtomicFileWriter.WriteAsync(PathFor(collection), JsonSerializer.Serialize(manifest), ct).ConfigureAwait(false);
    }

    internal IReadOnlyList<AccountingReviewRevision<T>> History<T>(string collection, Func<string, bool> includeKey,
        JsonSerializerOptions options, string? revisionId = null)
    {
        _gate.Wait();
        try
        {
            var history = ReadIndex(collection);
            return history.Revisions.Where(row => includeKey(row.Key) && (revisionId is null || row.RevisionId == revisionId))
                .Reverse().Select(row => new AccountingReviewRevision<T>(row.Key, row.Sequence, row.RevisionId,
                    ReadRevision<T>(history, row, options))).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException)
        {
            throw new InvalidOperationException("External GL revision history cannot be read. Restore the retained evidence before continuing.", ex);
        }
        finally { _gate.Release(); }
    }

    // The in-process gate orders readers and writers. This exclusive handle also prevents
    // two local processes from validating and replacing the same index concurrently.
    internal FileStream BeginReviewRun(string runId)
    {
        if (!Sha256Digest.IsCanonical(runId))
            throw new ArgumentException("Invalid review run.");
        return AcquireFile(".run-" + runId + ".lock");
    }

    private FileStream BeginLocalWrite() => AcquireFile(".review.lock");

    private FileStream AcquireFile(string file)
    {
        Directory.CreateDirectory(_directory);
        try
        {
            return new FileStream(Path.Combine(_directory, file), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("External GL review state is busy or unavailable. Refresh and retry.", ex);
        }
    }
}
