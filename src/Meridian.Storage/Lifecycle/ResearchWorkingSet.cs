using System.Text.Json.Serialization;
using Meridian.Storage.Backfill;

namespace Meridian.Storage.Lifecycle;

/// <summary>Request to seal a research working set.</summary>
/// <param name="Name">Short operator-facing name.</param>
/// <param name="Symbols">Instruments the working set covers. Required: a working set is bounded.</param>
/// <param name="From">First day of the covered range.</param>
/// <param name="To">Last day of the covered range. Must be before the current UTC day.</param>
/// <param name="EventTypes">Optional event-type restriction; empty covers every stored type.</param>
/// <param name="Purpose">Optional note on what the working set is for.</param>
public sealed record ResearchWorkingSetRequest(
    string Name,
    IReadOnlyList<string>? Symbols,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<string>? EventTypes = null,
    string? Purpose = null);

/// <summary>
/// One sealed market-data partition: where it is, how large it was and what it hashed to. The period is
/// read from the path and is null when the path carries no date.
/// </summary>
public sealed record ResearchWorkingSetEntry(
    string RelativePath,
    long SizeBytes,
    string Sha256,
    string Symbol,
    string? EventType,
    DateOnly? PeriodStart,
    DateOnly? PeriodEnd,
    string? Source);

/// <summary>
/// Which weekdays of the covered range have at least one stored partition for one symbol. A covered
/// day means a partition for that day exists, not that the partition is complete within the day.
/// </summary>
public sealed record ResearchWorkingSetSymbolCoverage(
    string Symbol,
    int ExpectedWeekdays,
    int CoveredWeekdays,
    IReadOnlyList<DateOnly> MissingWeekdays,
    bool MissingTruncated,
    IReadOnlyList<string> EventTypes);

/// <summary>The storage layout the partitions were identified with, so verification reads them the same way.</summary>
public sealed record ResearchWorkingSetLayout(FileNamingConvention NamingConvention, DatePartition DatePartition);

/// <summary>Whether Meridian can say what use of the sealed data the provider permits.</summary>
public enum ResearchWorkingSetUsageRights : byte
{
    /// <summary>
    /// Meridian does not record provider licensing terms for stored data, so retention, export and
    /// redistribution rights are not established. The working set is for research on this host.
    /// </summary>
    NotEstablished
}

/// <summary>
/// An immutable, hash-identified selection of locally stored market data, sealed so research can run
/// against exactly that data without a provider or network connection. Retiring one keeps the manifest
/// as evidence; nothing else about it changes after sealing.
/// </summary>
/// <remarks>
/// <see cref="DatasetIdentity"/> binds the layout, sealed partitions (path, size, hash)
/// and any adjusted-series download evidence used to choose their rows. <see cref="ContentHash"/>
/// covers the whole manifest and detects a tampered or damaged manifest file.
/// </remarks>
public sealed record ResearchWorkingSetManifest(
    int SchemaVersion,
    string WorkingSetId,
    string Name,
    string? Purpose,
    IReadOnlyList<string> Symbols,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<string> EventTypes,
    ResearchWorkingSetLayout Layout,
    string DatasetIdentity,
    long TotalBytes,
    IReadOnlyList<ResearchWorkingSetEntry> Entries,
    IReadOnlyList<ResearchWorkingSetSymbolCoverage> Coverage,
    string CompletenessBasis,
    int UnidentifiedFilesExcluded,
    IReadOnlyList<string> Sources,
    ResearchWorkingSetUsageRights UsageRights,
    string UsageRightsExplanation,
    string SealedBy,
    DateTimeOffset SealedAtUtc,
    string? RetiredBy,
    DateTimeOffset? RetiredAtUtc,
    string? RetireReason,
    string ContentHash)
{
    /// <summary>True until an operator retires the working set.</summary>
    [JsonIgnore]
    public bool IsActive => RetiredAtUtc is null;

    /// <summary>Empty pins the absence of downloads. Only manifests made before this snapshot can omit it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SeriesDownloadPart>? DailyDownloads { get; init; }

    /// <summary>
    /// Sealed replays never consult changing download records. Older seals
    /// cannot resolve competing adjusted versions without their original evidence.
    /// </summary>
    public SeriesDownloads OpenSeriesDownloads(string dataRoot, DateTimeOffset receivedThrough) =>
        new(dataRoot, receivedThrough < SealedAtUtc ? receivedThrough : SealedAtUtc, DailyDownloads);
}

/// <summary>A working-set manifest that could not be read, reported instead of being skipped silently.</summary>
public sealed record ResearchWorkingSetProblem(string FileName, string Problem);

/// <summary>Every retained working set, and any manifest that could not be read.</summary>
public sealed record ResearchWorkingSetListing(
    IReadOnlyList<ResearchWorkingSetManifest> WorkingSets,
    IReadOnlyList<ResearchWorkingSetProblem> Problems)
{
    /// <summary>True when every manifest on disk was read.</summary>
    [JsonIgnore]
    public bool IsComplete => Problems.Count == 0;
}

/// <summary>Whether the stored data still matches what was sealed.</summary>
public enum ResearchWorkingSetIntegrity : byte
{
    /// <summary>Every sealed partition is present with its sealed size and hash, and nothing unsealed is in scope.</summary>
    Intact,

    /// <summary>A sealed partition is missing or different, or an unsealed partition now falls in scope.</summary>
    Changed
}

/// <summary>Result of re-reading the stored data a working set sealed.</summary>
public sealed record ResearchWorkingSetVerification(
    string WorkingSetId,
    string DatasetIdentity,
    DateTimeOffset VerifiedAtUtc,
    ResearchWorkingSetIntegrity Integrity,
    bool IsActive,
    int FilesChecked,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Modified,
    IReadOnlyList<string> Unsealed,
    bool ListsTruncated,
    string Explanation);

/// <summary>Whether a replay may read a working set, and the evidence behind the answer.</summary>
public sealed record ResearchWorkingSetReplayDecision(
    bool Permitted,
    string Reason,
    ResearchWorkingSetManifest? Manifest,
    ResearchWorkingSetVerification? Verification,
    IReadOnlyList<string> CoverageGaps)
{
    /// <summary>Exact verified scope of this in-process read. Never authorize files discovered later.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ResearchWorkingSetEntry> VerifiedPartitions { get; init; } = [];
}

/// <summary>
/// Host-side register of research working sets under <c>{root}/_lifecycle/research-working-sets</c>.
/// </summary>
public interface IResearchWorkingSetStore
{
    /// <summary>Reads every manifest. Unreadable manifests are reported in <see cref="ResearchWorkingSetListing.Problems"/>.</summary>
    Task<ResearchWorkingSetListing> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Reads one manifest, or returns <c>null</c> when no working set has that id. Throws
    /// <see cref="InvalidDataException"/> when the manifest is unreadable, fails its content hash or
    /// carries an unsupported schema version.
    /// </summary>
    Task<ResearchWorkingSetManifest?> GetAsync(string workingSetId, CancellationToken ct = default);

    /// <summary>Hashes the stored partitions in scope and retains a new sealed manifest.</summary>
    Task<ResearchWorkingSetManifest> SealAsync(ResearchWorkingSetRequest request, string actor, CancellationToken ct = default);

    /// <summary>Re-reads the stored data and compares it with the sealed manifest. Changes nothing.</summary>
    Task<ResearchWorkingSetVerification?> VerifyAsync(string workingSetId, CancellationToken ct = default);

    /// <summary>
    /// Retires a working set with a reason. The manifest is kept as evidence; a retired working set no
    /// longer protects its data from retention and can no longer be replayed. Returns <c>null</c> when
    /// no working set has that id; retiring an already-retired working set returns it unchanged.
    /// </summary>
    Task<ResearchWorkingSetManifest?> RetireAsync(string workingSetId, string reason, string actor, CancellationToken ct = default);
}
