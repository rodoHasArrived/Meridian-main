using System.Buffers;
using System.Collections.Concurrent;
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
        => await ListProjectedAsync(maximum, static record => record, null, ct).ConfigureAwait(false);

    /// <summary>Fully deserialize and validate each file, keeping only its detached projection.</summary>
    /// <param name="maximum">Most files to list.</param>
    /// <param name="project">Must depend only on the record, and its result must not reference the record.</param>
    /// <param name="kept">
    /// When given, a file that still has the length and modification time it was read with is answered from here.
    /// Every call still lists the directory, and unreadable files are always tried again.
    /// </param>
    public Task<(IReadOnlyList<TResult> Records, int UnreadableCount, int Total)> ListProjectedAsync<TResult>(
        int maximum, Func<T, TResult> project, WriteOnceProjections<TResult>? kept = null, CancellationToken ct = default)
        => ListProjectedAsync(maximum, project, kept, 0, ct);

    /// <summary>
    /// Fully validates the same records, optionally reading small files into a cleared pooled buffer.
    /// Larger files retain the streaming path; direct record reads never use this listing optimization.
    /// </summary>
    public async Task<(IReadOnlyList<TResult> Records, int UnreadableCount, int Total)> ListProjectedAsync<TResult>(
        int maximum, Func<T, TResult> project, WriteOnceProjections<TResult>? kept, int maximumBufferedBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBufferedBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBufferedBytes, 4 * 1024 * 1024);
        if (!Directory.Exists(directory))
            return ([], 0, 0);
        var files = new DirectoryInfo(directory).GetFiles("*.json");
        var records = new List<TResult>();
        var unreadable = 0;
        var selected = files.OrderByDescending(static file => file.LastWriteTimeUtc).Take(maximum).ToArray();
        foreach (var file in selected)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Taken before the read, so a file replaced meanwhile no longer matches and is read again next time.
                var stamp = (file.Length, file.LastWriteTimeUtc);
                if (kept is not null && kept.TryGet(file.Name, stamp, out var known))
                {
                    records.Add(known);
                }
                else if (await (maximumBufferedBytes > 0 && stamp.Length <= maximumBufferedBytes
                    ? ReadSmallListingAsync(file.FullName, maximumBufferedBytes, ct)
                    : ReadAsync(file.FullName, ct)).ConfigureAwait(false) is { } record && complete?.Invoke(record) != false)
                {
                    var item = project(record);
                    kept?.Keep(file.Name, stamp, item);
                    records.Add(item);
                }
                else
                {
                    unreadable++;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                unreadable++;
            }
        }

        kept?.Trim(selected);
        return (records, unreadable, files.Length);
    }

    /// <summary>
    /// What <paramref name="project"/> makes of the most recently written files, read one at a time so that no
    /// more than one record of this call is in memory. Skips and counts what <see cref="ListAsync"/> would.
    /// </summary>
    /// <param name="maximum">Most files to read.</param>
    /// <param name="maximumBytes">A larger file is counted as unreadable and not read.</param>
    /// <param name="slots">Shared by every caller whose files may be in memory at the same time.</param>
    /// <param name="project">Reads one file's bytes, which are reused once it returns. Null when the record is not readable.</param>
    public async Task<(IReadOnlyList<TItem> Items, int UnreadableCount, int Total)> ProjectAsync<TItem>(
        int maximum, int maximumBytes, SemaphoreSlim slots, Func<ReadOnlyMemory<byte>, TItem?> project, CancellationToken ct = default) where TItem : class
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(project);
        if (!Directory.Exists(directory))
            return ([], 0, 0);
        var files = new DirectoryInfo(directory).GetFiles("*.json");
        var items = new List<TItem>();
        var unreadable = 0;
        foreach (var file in files.OrderByDescending(static file => file.LastWriteTimeUtc).Take(maximum))
        {
            await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await ProjectFileAsync(file.FullName, maximumBytes, project, ct).ConfigureAwait(false) is { } item)
                    items.Add(item);
                else
                    unreadable++;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                unreadable++;
            }
            finally
            {
                slots.Release();
            }
        }

        return (items, unreadable, files.Length);
    }

    private static async Task<TItem?> ProjectFileAsync<TItem>(string path, int maximumBytes, Func<ReadOnlyMemory<byte>, TItem?> project, CancellationToken ct) where TItem : class
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, useAsync: true);
        if (stream.Length > maximumBytes)
            return null;
        var length = (int)stream.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            return project(buffer.AsMemory(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<T?> ReadSmallListingAsync(string path, int maximumBytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        // Metadata is sampled before the open. A replaced/larger file is still fully streamed.
        var actualLength = stream.Length;
        if (actualLength > maximumBytes)
            return await JsonSerializer.DeserializeAsync(stream, type, ct).ConfigureAwait(false);

        var length = checked((int)actualLength);
        var buffer = ArrayPool<byte>.Shared.Rent(checked(length + 1));
        try
        {
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            // Detect trailing bytes if a file grew during the read; never parse just its original prefix.
            if (await stream.ReadAsync(buffer.AsMemory(length, 1), ct).ConfigureAwait(false) != 0)
            {
                stream.Position = 0;
                return await JsonSerializer.DeserializeAsync(stream, type, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            // Stream deserialization accepts a leading UTF-8 BOM; retain that behavior for imported files.
            var offset = length >= 3 && buffer[0] == 0xef && buffer[1] == 0xbb && buffer[2] == 0xbf ? 3 : 0;
            var record = JsonSerializer.Deserialize(buffer.AsSpan(offset, length - offset), type);
            ct.ThrowIfCancellationRequested();
            return record;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private async Task<T?> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, type, ct).ConfigureAwait(false);
    }

    private InvalidOperationException AlreadyKept(string id) => new($"{char.ToUpperInvariant(noun[0])}{noun[1..]} {id} is already retained and cannot be rewritten.");

    private string? PathFor(string? id) => IsValidId(id) ? Path.Combine(directory, $"{id}.json") : null;
}

/// <summary>
/// What earlier listings of one <see cref="WriteOnceJsonStore{T}"/> made of files that have not changed since. Use one
/// instance per directory and projection. It holds no more than the files of the latest listing. An edit that preserves
/// both the length and the modification time of a file is not seen, so use it for index rows and never in place of a
/// check of the file's content.
/// </summary>
public sealed class WriteOnceProjections<TResult>
{
    private readonly ConcurrentDictionary<string, ((long Length, DateTime WrittenUtc) Stamp, TResult Item)> _items = new(StringComparer.Ordinal);

    internal int Count => _items.Count;

    internal bool TryGet(string name, (long Length, DateTime WrittenUtc) stamp, out TResult item)
    {
        var found = _items.TryGetValue(name, out var entry) && entry.Stamp == stamp;
        item = entry.Item;
        return found;
    }

    internal void Keep(string name, (long Length, DateTime WrittenUtc) stamp, TResult item) => _items[name] = (stamp, item);

    /// <summary>Forgets files that are gone or are too old to be listed.</summary>
    internal void Trim(FileInfo[] listed)
    {
        if (_items.Count <= listed.Length)
            return;
        var names = listed.Select(static file => file.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in _items.Keys)
            if (!names.Contains(name))
                _items.TryRemove(name, out _);
    }
}
