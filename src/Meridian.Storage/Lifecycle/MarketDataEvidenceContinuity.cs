using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// Independent root-level checkpoints survive losing either the lifecycle or operations directory.
/// Keep only digests here. The domain stores remain authoritative and checks never repair missing
/// evidence. Restore register and checkpoint together if either is lost or a publication is torn.
/// </summary>
internal static class MarketDataEvidenceContinuity
{
    internal const string Holds = ".market-data-holds.v1.sha256";
    internal const string WorkingSets = ".market-data-working-sets.v1.sha256";
    internal const string StrategyRuns = ".market-data-strategy-runs.v1.sha256";
    internal const string StrategyCaseType = "strategy-run";
    internal static readonly string NoStrategyRuns = Sha256Digest.ComputeUtf8("meridian.strategy-run-history.empty.v1");

    /// <summary>
    /// Called by enforcement under the evidence writer lock, never by preview. Existing roots
    /// predate these checkpoints. Anchor readable legacy evidence on first use. An empty root
    /// has no checkpoint until a writer first publishes evidence.
    /// </summary>
    internal static async Task EnsureAsync(StorageOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(options.RootPath);
        if (!HasCheckpoint(root, Holds))
        {
            var register = await new FileMarketDataPreservationHoldStore(root).ReadAsync(ct).ConfigureAwait(false);
            if (register.Revision != 0 || register.Holds.Count != 0)
            {
                var hash = FileMarketDataPreservationHoldStore.ComputeContentHash(register.Revision, register.Holds);
                await SaveAsync(root, Holds, hash, ct).ConfigureAwait(false);
            }
        }

        if (!HasCheckpoint(root, WorkingSets))
        {
            var listing = await new FileResearchWorkingSetStore(options).ListAsync(ct).ConfigureAwait(false);
            if (!listing.IsComplete)
                throw new InvalidDataException("Working-set continuity cannot be established from incomplete manifests.");
            if (listing.WorkingSets.Count != 0)
                await SaveAsync(root, WorkingSets, ManifestDigest(listing.WorkingSets), ct).ConfigureAwait(false);
        }

        if (!HasCheckpoint(root, StrategyRuns))
            await AnchorLegacyStrategyHistoryAsync(root, ct).ConfigureAwait(false);
    }

    // The operational store verifies the chain on each scan and is compiled in Storage.Accounting.
    // The lower-level Storage assembly can read its versioned contract for this one-time checkpoint.
    private static async Task AnchorLegacyStrategyHistoryAsync(string root, CancellationToken ct)
    {
        var directory = Path.Combine(root, "operations");
        var path = Path.Combine(directory, "case-history.jsonl");
        if (!LifecycleEvidencePath.Exists(directory, directory: true) || !LifecycleEvidencePath.Exists(path, directory: false))
            return;

        long sequence = 0;
        string? previous = null;
        string? strategyHash = null;
        try
        {
            await foreach (var line in File.ReadLinesAsync(path, ct).ConfigureAwait(false))
            {
                var record = JsonSerializer.Deserialize(line, OperationsContractsJsonContext.Default.OperationalCaseHistoryRecord);
                if (record is null || record.Sequence != ++sequence ||
                    !string.Equals(record.PreviousRecordHashSha256, previous, StringComparison.OrdinalIgnoreCase) ||
                    !OperationalCaseHistoryHashing.HasValidRecordHash(record))
                {
                    throw new InvalidDataException("The historical strategy checkpoint requires a verified case history chain.");
                }

                previous = record.RecordHashSha256;
                if (record.CaseType == StrategyCaseType)
                    strategyHash = previous;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Cannot establish strategy continuity from unreadable case history.", ex);
        }

        // Avoid re-reading an unrelated operational journal on every future retention pass.
        if (sequence > 0)
            await SaveAsync(root, StrategyRuns, strategyHash ?? NoStrategyRuns, ct).ConfigureAwait(false);
    }

    // Every manifest digest includes its logical ID, dataset identity and retirement metadata.
    // Sorting by ID detects missing members even when the register still has other readable sets.
    internal static string ManifestDigest(IEnumerable<ResearchWorkingSetManifest> sets) =>
        Sha256Digest.ComputeUtf8(string.Join('\n', sets.OrderBy(static set => set.WorkingSetId, StringComparer.Ordinal)
            .Select(static set => set.ContentHash)));

    internal static async Task VerifyAsync(string root, string name, string? actual, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!HasCheckpoint(root, name))
            return;

        var path = Path.Combine(root, name);
        if (actual is null ||
            new FileInfo(path).Length != Sha256Digest.HexLength ||
            !Sha256Digest.FixedEquals(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), actual))
        {
            throw new InvalidDataException(
                $"The continuity checkpoint '{name}' is invalid or its evidence is missing, changed or rolled back. " +
                "Check the retained register and checkpoint against an independent backup before resuming retention.");
        }
    }

    // Each caller owns the cross-process evidence lock. An unreadable checkpoint is never
    // overwritten by a read or treated as evidence of first use.
    internal static async Task SaveAsync(string root, string name, string digest, CancellationToken ct)
    {
        var path = Path.Combine(root, name);
        _ = LifecycleEvidencePath.Exists(path, directory: false);
        await AtomicFileWriter.WriteAsync(path, digest, ct).ConfigureAwait(false);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(root, CancellationToken.None).ConfigureAwait(false);
    }

    private static bool HasCheckpoint(string root, string name) =>
        LifecycleEvidencePath.Exists(Path.Combine(root, name), directory: false);
}
