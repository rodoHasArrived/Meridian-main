using Meridian.Storage.Archival;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// Which stored partitions active research working sets have sealed, by path relative to the
/// storage root. Moving or rewriting a sealed partition makes its working set report it missing or
/// modified and the replay gate refuse every run bound to it.
/// </summary>
/// <param name="SealedBy">Root-relative partition path to the ids of the active working sets that sealed it.</param>
/// <param name="Problems">Manifests that could not be read. While any exist, which partitions are sealed is unknown.</param>
public sealed record ResearchWorkingSetSealedPartitionSnapshot(
    IReadOnlyDictionary<string, IReadOnlyList<string>> SealedBy,
    IReadOnlyList<ResearchWorkingSetProblem> Problems)
{
    /// <summary>True when every manifest was read, so a path absent from <see cref="SealedBy"/> is not sealed.</summary>
    public bool IsComplete => Problems.Count == 0;
}

/// <summary>
/// Reads the sealed partitions of a storage root's active working sets. The result is cached and
/// re-read when the register checkpoint or manifest files change, so a caller can re-check before
/// each consequential step without re-parsing every manifest.
/// </summary>
public sealed class ResearchWorkingSetSealedPartitions
{
    private readonly FileResearchWorkingSetStore _store;
    private readonly string _root;
    private readonly string _directory;
    private readonly string _checkpoint;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _fingerprint;
    private ResearchWorkingSetSealedPartitionSnapshot? _snapshot;

    public ResearchWorkingSetSealedPartitions(StorageOptions options)
    {
        _root = Path.GetFullPath(options.RootPath);
        _store = new FileResearchWorkingSetStore(options);
        _directory = FileResearchWorkingSetStore.DirectoryFor(options.RootPath);
        _checkpoint = Path.Combine(Path.GetFullPath(options.RootPath), MarketDataEvidenceContinuity.WorkingSets);
    }

    public Task<ResearchWorkingSetSealedPartitionSnapshot> ReadAsync(CancellationToken ct = default)
        => ReadCoreAsync(refresh: false, ct);

    // A size and timestamp fingerprint is an inventory optimization, never authority for
    // replacing or retiring a file. Re-read the register under the evidence lease.
    internal Task<ResearchWorkingSetSealedPartitionSnapshot> ReadFreshAsync(CancellationToken ct)
        => ReadCoreAsync(refresh: true, ct);

    private async Task<ResearchWorkingSetSealedPartitionSnapshot> ReadCoreAsync(bool refresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var fingerprint = await FingerprintAsync(ct).ConfigureAwait(false);
            if (!refresh && _snapshot is not null && string.Equals(fingerprint, _fingerprint, StringComparison.Ordinal))
                return _snapshot;

            var listing = await _store.ListAsync(ct).ConfigureAwait(false);
            var sealedBy = new Dictionary<string, List<string>>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var set in listing.WorkingSets.Where(static set => set.IsActive))
            {
                foreach (var entry in set.Entries)
                {
                    if (!sealedBy.TryGetValue(entry.RelativePath, out var ids))
                        sealedBy[entry.RelativePath] = ids = new List<string>(1);
                    ids.Add(set.WorkingSetId);
                }
            }

            _snapshot = new ResearchWorkingSetSealedPartitionSnapshot(
                sealedBy.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<string>)pair.Value, sealedBy.Comparer),
                listing.Problems);
            // Fingerprint taken before the read: a manifest written during the read changes it, so
            // the next call reads again rather than trusting a snapshot that may have missed it.
            _fingerprint = fingerprint;
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    // One shared lease per physical write. An exclusive seal spans discovery, hashing
    // and manifest publication so a first seal cannot race an append in another process.
    internal static Task<FileStream> AcquireAsync(string root, bool sealing, CancellationToken ct)
    {
        var directory = Path.Combine(root, MarketDataLifecyclePaths.DirectoryName);
        if (!LifecycleEvidencePath.Exists(directory, directory: true))
            Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "research-partitions.lock");
        _ = LifecycleEvidencePath.Exists(path, directory: false);
        return ArchiveAppendLock.AcquireLockFileAsync(path, sealing ? FileShare.None : FileShare.ReadWrite,
            TimeSpan.FromMinutes(5), ct);
    }

    internal Task<FileStream> EnterWriteAsync(CancellationToken ct) => AcquireAsync(_root, false, ct);

    // Called under the shared lease, immediately before writing (including delayed
    // buffers and orphan-part compaction). Plain and archived forms share a seal.
    internal async ValueTask<string> WritablePathAsync(string path, CancellationToken ct, List<string>? sealedPaths = null)
    {
        var snapshot = await ReadAsync(ct).ConfigureAwait(false);
        if (!snapshot.IsComplete)
            throw new InvalidDataException("Cannot verify sealed research partitions.");
        if (snapshot.SealedBy.Count == 0)
            return path;

        var logical = JsonlArchiveFiles.LogicalPath(path);
        var suffix = Path.GetExtension(logical) + path[logical.Length..];
        var prefix = path[..^suffix.Length];
        var candidate = path;
        for (var revision = 1; ; revision++)
        {
            var relative = Path.GetRelativePath(_root, JsonlArchiveFiles.LogicalPath(candidate)).Replace('\\', '/');
            if (!snapshot.SealedBy.ContainsKey(relative) && !snapshot.SealedBy.ContainsKey(relative + ".gz"))
                return candidate;
            sealedPaths?.Add(candidate);
            candidate = FormattableString.Invariant($"{prefix}.revision-{revision:D6}{suffix}");
        }
    }

    private async Task<string> FingerprintAsync(CancellationToken ct)
    {
        // A seal followed by loss of the whole directory must invalidate a cached empty listing.
        var checkpoint = string.Empty;
        if (LifecycleEvidencePath.Exists(_checkpoint, directory: false))
        {
            checkpoint = new FileInfo(_checkpoint).Length == Meridian.Contracts.Integrity.Sha256Digest.HexLength
                ? await File.ReadAllTextAsync(_checkpoint, ct).ConfigureAwait(false)
                : "invalid";
        }

        // A cached empty listing must not hide invalid evidence that appeared since the last read.
        if (!LifecycleEvidencePath.Exists(Path.GetDirectoryName(_directory)!, directory: true) ||
            !LifecycleEvidencePath.Exists(_directory, directory: true))
            return checkpoint;
        return checkpoint + string.Join('\n', new DirectoryInfo(_directory)
            .EnumerateFileSystemInfos("*.json")
            .OrderBy(static file => file.Name, StringComparer.Ordinal)
            .Select(static entry => entry is FileInfo file && (entry.Attributes & FileAttributes.ReparsePoint) == 0
                ? $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"
                : $"{entry.Name}|invalid"));
    }
}
