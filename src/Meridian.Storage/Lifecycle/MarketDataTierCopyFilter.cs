using Meridian.Contracts.Integrity;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// Keeps a replay of a storage root from reading one partition twice when it exists in two tiers.
/// </summary>
/// <remarks>
/// <para>A verified copy that kept its source, or an archive retrieved back to its original
/// location, leaves the same partition in two tier folders, for example
/// <c>hot/AAPL/Trade/2024-01-02.jsonl</c> and <c>warm/AAPL/Trade/2024-01-02.jsonl.gz</c>. A replay
/// that scans the whole root would emit every observation twice, doubling volumes and fills.</para>
/// <para>The tier-transition receipts are the authority on which files are copies of one another.
/// Copies connected by receipts form one group; the replay keeps one member (the original location
/// where the receipts name one) and drops the rest, but only after every member's current payload
/// hashes the same. Copies that disagree fail the replay rather than guess which one is right.
/// Files no receipt connects are never merged: two providers' files with the same name are
/// different observations.</para>
/// </remarks>
internal static class MarketDataTierCopyFilter
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Returns <paramref name="files"/> (full paths under <paramref name="replayRoot"/>) without the
    /// redundant tier copies. Throws <see cref="IOException"/> when copies disagree or the receipt
    /// log cannot be read, because duplicates could then not be excluded.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ExcludeRedundantCopiesAsync(
        string replayRoot,
        IReadOnlyList<string> files,
        CancellationToken ct)
    {
        if (files.Count < 2 || !File.Exists(MarketDataLifecyclePaths.TierTransitionReceiptsPath(replayRoot)))
            return files;

        var log = new MarketDataTierTransitionLog(replayRoot);
        IReadOnlyList<MarketDataTierTransitionReceipt> receipts;
        try
        {
            receipts = await log.ReadAllAsync(ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            throw new IOException(
                "The tier transition receipt log cannot be read, so copies of one partition in two tiers cannot be told apart; " +
                $"the replay was refused rather than risk reading observations twice. {ex.Message}", ex);
        }

        // One key per stored partition: a plain file and its .gz twin are already one candidate.
        var present = new Dictionary<string, string>(PathComparer);
        foreach (var file in files)
            present[Key(file)] = file;

        var parent = new Dictionary<string, string>(PathComparer);
        var targets = new HashSet<string>(PathComparer);
        var sources = new HashSet<string>(PathComparer);
        foreach (var receipt in receipts)
        {
            if (receipt.Outcome == MarketDataTierTransitionOutcome.Failed || receipt.TargetRelativePath is null)
                continue;
            if (!TryKey(log, receipt.SourceRelativePath, out var source) || !TryKey(log, receipt.TargetRelativePath, out var target))
                continue;
            if (!present.ContainsKey(source) || !present.ContainsKey(target))
                continue;
            sources.Add(source);
            targets.Add(target);
            Union(parent, source, target);
        }

        if (parent.Count == 0)
            return files;

        var groups = parent.Keys
            .GroupBy(key => Find(parent, key), PathComparer)
            .Where(static group => group.Count() > 1);

        var excluded = new HashSet<string>(PathComparer);
        foreach (var group in groups)
        {
            var members = group.OrderBy(static key => key, StringComparer.Ordinal).ToArray();
            // The original location: named as a source and never as a target. A retrieved copy is
            // the source of the receipt that archived it, so it is kept over the archive.
            var keeper = members.FirstOrDefault(key => sources.Contains(key) && !targets.Contains(key)) ?? members[0];
            var keeperHash = await HashAsync(present[keeper], ct).ConfigureAwait(false);
            foreach (var member in members)
            {
                if (PathComparer.Equals(member, keeper))
                    continue;
                var hash = await HashAsync(present[member], ct).ConfigureAwait(false);
                if (!Sha256Digest.FixedEquals(hash, keeperHash))
                {
                    throw new IOException(
                        $"Stored copies of one partition in different tiers disagree ('{log.DisplayPath(present[keeper])}' and " +
                        $"'{log.DisplayPath(present[member])}'); the replay was refused rather than read either as the partition.");
                }

                excluded.Add(present[member]);
            }
        }

        return excluded.Count == 0 ? files : files.Where(file => !excluded.Contains(file)).ToArray();
    }

    private static string Key(string fullPath) => JsonlArchiveFiles.LogicalPath(Path.GetFullPath(fullPath));

    private static bool TryKey(MarketDataTierTransitionLog log, string displayPath, out string key)
    {
        try
        {
            key = Key(log.ResolvePath(displayPath));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            key = string.Empty;
            return false;
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);
        await using var payload = CompressedJsonlStream.Decompress(stream, path);
        return await Sha256Digest.ComputeAsync(payload, ct).ConfigureAwait(false);
    }

    private static string Find(Dictionary<string, string> parent, string key)
    {
        while (parent.TryGetValue(key, out var next) && !PathComparer.Equals(next, key))
            key = next;
        return key;
    }

    private static void Union(Dictionary<string, string> parent, string left, string right)
    {
        parent.TryAdd(left, left);
        parent.TryAdd(right, right);
        var a = Find(parent, left);
        var b = Find(parent, right);
        if (!PathComparer.Equals(a, b))
            parent[b] = a;
    }
}
