using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;
using Meridian.Storage.Lifecycle;

namespace Meridian.Backtesting.StrategyBuilder;

public sealed partial class StrategyBuilderEvidenceStore
{
    private const string MembershipHeader = "meridian.strategy-builder-members.v1\n";
    private const int RowSize = Sha256Digest.HexLength + 1;

    private string MembershipDirectory => _paths.ResolvePath(MarketDataLifecyclePaths.DirectoryName, "strategy-builder-research");
    private string MembershipPath => Path.Combine(MembershipDirectory, "membership");
    private string RequiredPath => Path.Combine(_root, ".membership-required");
    private string ReadersPath => Path.Combine(MembershipDirectory, "readers.lock");

    // Register the start under the same publication fence as an append. While research reads
    // market data, concurrent researchers can join and no long-running job owns the writer lock.
    internal async Task<FileStream> BeginResearchAsync(CancellationToken ct)
    {
        using var publication = await MarketDataEvidenceLock.AcquireAsync(StorageRoot, ct).ConfigureAwait(false);
        Directory.CreateDirectory(MembershipDirectory);
        _paths.EnsurePath(ReadersPath);
        return new FileStream(ReadersPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    private bool HasReaders()
    {
        if (!EntryExists(ReadersPath, directory: false))
            return false;

        try
        {
            using var probe = new FileStream(ReadersPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException ex) when (ExclusiveFileLock.IsContention(ex))
        {
            return true;
        }
    }

    // One opaque digest per immutable record binds its original scope, name and exact bytes.
    // Two tenants retaining identical bytes must remain separate dependencies.
    private string Membership(string path, byte[] json) =>
        Sha256Digest.ComputeUtf8($"{Path.GetRelativePath(_root, path).Replace('\\', '/')}\n{Sha256Digest.Compute(json)}");

    /// <summary>
    /// Whether a retained record is byte for byte what was kept when it was recorded. Null when this
    /// host has no membership index yet, so there is nothing to check it against.
    /// </summary>
    internal async Task<bool?> IsUnchangedAsync(string tenantId, string companyId, StrategyBuilderEvidenceRecord record, CancellationToken ct)
    {
        try
        {
            if (!HasIndex())
                return null;
            var path = Path.Combine(RequireDirectory(tenantId, companyId, record.DefinitionId), $"{EvidencePrefix}{record.EvidenceId}.json");
            _paths.EnsurePath(path);
            var member = Membership(path, await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
            // A concurrent append only adds rows; this record's row was durable before its file.
            await using var stream = new FileStream(MembershipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            if (await reader.ReadLineAsync(ct).ConfigureAwait(false) + "\n" != MembershipHeader)
                return false;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } row)
            {
                if (string.Equals(row, member, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            // An index or a record that has gone missing cannot vouch for anything.
            return false;
        }
    }

    // Set up the same checkpoint for older hosts on the first actual disposal attempt.
    // An empty store has no prior members to anchor. Scans and previews never write.
    internal async Task EnsureContinuityAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (HasIndex() || !EvidencePaths(ct).Any())
            return;

        using var publication = await MarketDataEvidenceLock.AcquireAsync(StorageRoot, ct).ConfigureAwait(false);
        await EnsureIndexAsync(ct).ConfigureAwait(false);
    }

    private bool HasIndex()
    {
        var exists = EntryExists(MembershipPath, directory: false);
        if (exists != EntryExists(RequiredPath, directory: false))
            throw new InvalidDataException("The retained Strategy Builder membership index or its marker is missing.");
        return exists;
    }

    // The caller holds the root publication fence. Never rebuild or bless an existing index.
    private async Task EnsureIndexAsync(CancellationToken ct)
    {
        if (HasIndex())
            return;
        var contents = new StringBuilder(MembershipHeader);
        foreach (var file in EvidencePaths(ct))
            contents.Append(Membership(file, await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false))).Append('\n');

        await AtomicFileWriter.WriteAsync(MembershipPath, contents.ToString(), ct).ConfigureAwait(false);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(MembershipDirectory, CancellationToken.None).ConfigureAwait(false);
        await AtomicFileWriter.WriteAsync(RequiredPath, MembershipHeader, CancellationToken.None).ConfigureAwait(false);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(_root, CancellationToken.None).ConfigureAwait(false);
    }

    // Publish the digest before the immutable file. Orphaned entries (including interrupted
    // commits) block future disposal. An exact retry may complete any pending publication.
    private async Task RetainMembershipAsync(string path, byte[] json, CancellationToken ct)
    {
        await EnsureIndexAsync(ct).ConfigureAwait(false);
        var index = MembershipPath;
        var row = Encoding.ASCII.GetBytes(Membership(path, json) + "\n");
        await using var stream = new FileStream(index, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var header = new byte[MembershipHeader.Length];
        var length = stream.Length;
        if (length < header.Length || (length - header.Length) % RowSize != 0)
            throw new InvalidDataException("The retained Strategy Builder membership index is incomplete.");
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (Encoding.ASCII.GetString(header) != MembershipHeader)
            throw new InvalidDataException("Unsupported Strategy Builder membership index.");

        // A later publisher may have completed while an earlier record was still missing.
        // Reuse the exact path-and-content digest wherever it occurs in the append-only index.
        var previous = new byte[RowSize];
        while (stream.Position < length)
        {
            await stream.ReadExactlyAsync(previous, ct).ConfigureAwait(false);
            if (previous[^1] != '\n')
                throw new InvalidDataException("The retained Strategy Builder membership index has an incomplete row.");
            if (previous.AsSpan().SequenceEqual(row))
            {
                stream.Flush(flushToDisk: true);
                return;
            }
        }

        ct.ThrowIfCancellationRequested();
        await stream.WriteAsync(row, CancellationToken.None).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private async Task<bool> MembershipMatchesAsync(HashSet<string> members, CancellationToken ct)
    {
        var index = MembershipPath;
        var required = EntryExists(RequiredPath, directory: false);
        if (!EntryExists(index, directory: false))
            return !required;
        if (!required)
            return false;

        // Compare both directions, so neither a missing file nor an extra or edited file
        // can establish complete coverage. Use fixed-size reads even for a corrupt index.
        await using var stream = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var header = new byte[MembershipHeader.Length];
        if (stream.Length != header.Length + (long)members.Count * RowSize)
            return false;
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (Encoding.ASCII.GetString(header) != MembershipHeader)
            return false;
        var row = new byte[RowSize];
        while (members.Count > 0)
        {
            await stream.ReadExactlyAsync(row, ct).ConfigureAwait(false);
            if (row[^1] != '\n' || !members.Remove(Encoding.ASCII.GetString(row, 0, Sha256Digest.HexLength)))
                return false;
        }
        return stream.Position == stream.Length;
    }

    private IEnumerable<string> EvidencePaths(CancellationToken ct)
    {
        if (!EntryExists(Path.GetDirectoryName(_root)!, directory: true) || !EntryExists(_root, directory: true))
            yield break;

        foreach (var scope in Directory.EnumerateDirectories(_root).Order(StringComparer.Ordinal))
        {
            _paths.EnsurePath(scope);
            foreach (var definition in Directory.EnumerateDirectories(scope).Order(StringComparer.Ordinal))
            {
                _paths.EnsurePath(definition);
                foreach (var file in Directory.EnumerateFileSystemEntries(definition, $"{EvidencePrefix}*.json").Order(StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!EntryExists(file, directory: false))
                        throw new InvalidDataException("A retained Strategy Builder record disappeared during the scan.");
                    yield return file;
                }
            }
        }
    }

    private bool EntryExists(string path, bool directory)
    {
        _paths.EnsurePath(path);
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.Directory) != directory || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("A Strategy Builder evidence path has the wrong type.");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}
