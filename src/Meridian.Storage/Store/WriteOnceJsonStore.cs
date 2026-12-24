using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Store;

/// <summary>
/// Write-once retention of analysis records, one JSON file per record in one directory. A record is
/// never rewritten: of several writers racing for one id exactly one succeeds, and the file it
/// published stays as it was produced. A later analysis is a new record. A record can be removed whole,
/// where its owner allows that, but never changed.
/// </summary>
/// <param name="directory">Directory that holds only this store's records. It is created on the first save.</param>
/// <param name="type">Serialization contract of a record.</param>
/// <param name="noun">What a record is called in messages, for example <c>stress run</c>.</param>
/// <param name="complete">Whether a parsed record has everything a reader needs; one that has not counts as unreadable.</param>
public sealed class WriteOnceJsonStore<T>(string directory, JsonTypeInfo<T> type, string noun, Func<T, bool>? complete = null) where T : class
{
    /// <summary>Ids are 32 lowercase hexadecimal characters, so an id can never name another path.</summary>
    public static bool IsValidId(string? id)
        => id is { Length: 32 } && id.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Publishes a new record durably. Cancelling before publication leaves nothing behind.</summary>
    /// <exception cref="ArgumentException">The id is not valid.</exception>
    /// <exception cref="InvalidOperationException">A record with that id is already kept.</exception>
    public async Task SaveAsync(string id, T record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var path = PathFor(id) ?? throw new ArgumentException($"A {noun} id must be a 32-character hexadecimal id.", nameof(id));
        if (File.Exists(path))
            throw AlreadyKept(id);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, type);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".staging";
        try
        {
            // Reuse durable staging, but never its overwrite publication mode for a retained id.
            await AtomicFileWriter.WriteAsync(staging, bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            try
            {
                ExclusiveFilePublisher.PublishNew(staging, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                throw AlreadyKept(id);
            }

            // The complete record is now published. Finish durability even if the caller cancels.
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(directory, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }

    /// <summary>Returns the record, or null when none has that id. An unreadable file is an error, not absence.</summary>
    /// <exception cref="InvalidDataException">The file exists and could not be read as a record.</exception>
    public async Task<T?> GetAsync(string? id, CancellationToken ct = default)
    {
        if (PathFor(id) is not { } path || !File.Exists(path))
            return null;
        try
        {
            var record = await ReadAsync(path, ct).ConfigureAwait(false);
            return record ?? throw new InvalidDataException($"Retained {noun} {id} is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Retained {noun} {id} could not be read.", ex);
        }
    }

    /// <summary>
    /// Removes a record for good, whether or not it can still be read. False when none has that id, so of
    /// two callers removing the same one only the first is told it did.
    /// </summary>
    public async Task<bool> DeleteAsync(string? id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (PathFor(id) is not { } path || !File.Exists(path))
            return false;
        // Renaming is the single step that decides who removed it; File.Delete does not say.
        var removed = path + "." + Guid.NewGuid().ToString("N") + ".removed";
        try
        {
            File.Move(path, removed);
        }
        catch (FileNotFoundException)
        {
            return false;
        }

        File.Delete(removed);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(directory, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>The most recently written records first. Unreadable files are skipped and counted.</summary>
    /// <param name="maximum">Most files to read.</param>
    /// <returns>The records, how many files could not be read, and how many exist in all.</returns>
    public async Task<(IReadOnlyList<T> Records, int UnreadableCount, int Total)> ListAsync(int maximum, CancellationToken ct = default)
    {
        if (!Directory.Exists(directory))
            return ([], 0, 0);
        var files = new DirectoryInfo(directory).GetFiles("*.json");
        var records = new List<T>();
        var unreadable = 0;
        foreach (var file in files.OrderByDescending(static file => file.LastWriteTimeUtc).Take(maximum))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await ReadAsync(file.FullName, ct).ConfigureAwait(false) is { } record && complete?.Invoke(record) != false)
                    records.Add(record);
                else
                    unreadable++;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                unreadable++;
            }
        }

        return (records, unreadable, files.Length);
    }

    private async Task<T?> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, type, ct).ConfigureAwait(false);
    }

    private InvalidOperationException AlreadyKept(string id) => new($"{char.ToUpperInvariant(noun[0])}{noun[1..]} {id} is already retained and cannot be rewritten.");

    private string? PathFor(string? id) => IsValidId(id) ? Path.Combine(directory, $"{id}.json") : null;
}
