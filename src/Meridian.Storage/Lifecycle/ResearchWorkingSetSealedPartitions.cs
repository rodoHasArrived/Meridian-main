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
/// re-read only when a manifest file is added, removed or rewritten, so a caller can re-check before
/// each consequential step without re-parsing every manifest.
/// </summary>
public sealed class ResearchWorkingSetSealedPartitions
{
    private readonly FileResearchWorkingSetStore _store;
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _fingerprint;
    private ResearchWorkingSetSealedPartitionSnapshot? _snapshot;

    public ResearchWorkingSetSealedPartitions(StorageOptions options)
    {
        _store = new FileResearchWorkingSetStore(options);
        _directory = FileResearchWorkingSetStore.DirectoryFor(options.RootPath);
    }

    public async Task<ResearchWorkingSetSealedPartitionSnapshot> ReadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var fingerprint = Fingerprint();
            if (_snapshot is not null && string.Equals(fingerprint, _fingerprint, StringComparison.Ordinal))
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

    private string Fingerprint()
    {
        // A cached empty listing must not hide invalid evidence that appeared since the last read.
        if (!LifecycleEvidencePath.Exists(Path.GetDirectoryName(_directory)!, directory: true) ||
            !LifecycleEvidencePath.Exists(_directory, directory: true))
            return string.Empty;
        return string.Join('\n', new DirectoryInfo(_directory)
            .EnumerateFileSystemInfos("*.json")
            .OrderBy(static file => file.Name, StringComparer.Ordinal)
            .Select(static entry => entry is FileInfo file && (entry.Attributes & FileAttributes.ReparsePoint) == 0
                ? $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"
                : $"{entry.Name}|invalid"));
    }
}
