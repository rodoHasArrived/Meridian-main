using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Policies;
using Meridian.Core.IO;
using Meridian.Storage.Services;

namespace Meridian.Storage.Lifecycle;

/// <summary>Where the retention period being applied comes from.</summary>
public enum MarketDataRetentionPolicyAuthority : byte
{
    /// <summary>The host's configured <c>StorageOptions.RetentionDays</c>.</summary>
    HostConfiguration,

    /// <summary>A retention override saved on a host maintenance schedule.</summary>
    MaintenanceScheduleOverride,

    /// <summary>
    /// No retention period is configured; the maintenance sweep's built-in fallback applies. This is
    /// not an operator decision and not a regulatory period.
    /// </summary>
    ImplicitDefault,

    /// <summary>
    /// A period an operator typed into a preview. It describes what would happen under that period;
    /// it is not the host's policy and changes nothing the sweep does.
    /// </summary>
    OperatorWhatIf,

    /// <summary>
    /// Orphan cleanup on a maintenance schedule: files marked <c>DELETED_</c> or under a
    /// <c>_temp</c> folder and older than the schedule's orphan age. The age is a minimum quiet
    /// period, not a retention period, and the marker is not a disposition decision.
    /// </summary>
    OrphanCleanup
}

/// <summary>The retention period an assessment applies and how it is attested.</summary>
public sealed record MarketDataRetentionPolicyBasis(
    int RetentionDays,
    MarketDataRetentionPolicyAuthority Authority,
    string Explanation)
{
    /// <summary>For a capacity receipt only, the configured byte budget. No age applies (RetentionDays is zero).</summary>
    public long? MaxTotalBytes { get; init; }

    /// <summary>True when the host itself configured the period.</summary>
    public bool IsHostAttested => Authority is MarketDataRetentionPolicyAuthority.HostConfiguration
        or MarketDataRetentionPolicyAuthority.MaintenanceScheduleOverride;
}

/// <summary>Outcome of assessing one expired market-data file for disposal.</summary>
public enum MarketDataDispositionDecision : byte
{
    /// <summary>No hold or known dependent covers the file and dependency coverage is complete.</summary>
    Eligible,

    /// <summary>An active preservation hold covers the file.</summary>
    BlockedByPreservationHold,

    /// <summary>A retained record (for example a backtest run) read data the file holds.</summary>
    BlockedByRetainedDependency,

    /// <summary>At least one dependency source could not be read, or none is registered.</summary>
    BlockedByIncompleteCoverage,

    /// <summary>The hold register could not be read, so holds cannot be shown not to apply.</summary>
    BlockedByUnreadableHoldRegister,

    /// <summary>The file's symbol or observation period cannot be identified from its path.</summary>
    BlockedByUnidentifiedScope
}

/// <summary>What a dependency source reported, without its dependency list.</summary>
public sealed record MarketDataDependencyCoverageReport(
    string SourceName,
    MarketDataDependencyCoverageStatus Status,
    int DependencyCount,
    string? Detail);

/// <summary>
/// The holds and dependencies an assessment was made against. Its fingerprint changes whenever a
/// hold is placed or released or a dependency appears or disappears.
/// </summary>
public sealed record MarketDataDispositionBasis(
    DateTimeOffset CapturedAtUtc,
    long? HoldRevision,
    string? HoldRegisterProblem,
    IReadOnlyList<MarketDataPreservationHold> ActiveHolds,
    IReadOnlyList<MarketDataDependencyScan> Scans,
    string Fingerprint)
{
    /// <summary>True when every registered source read its records and at least one source is registered.</summary>
    public bool DependencyCoverageComplete =>
        Scans.Count > 0 && Scans.All(static scan => scan.Status == MarketDataDependencyCoverageStatus.Complete);

    public IReadOnlyList<MarketDataDependencyCoverageReport> Coverage => Scans
        .Select(static scan => new MarketDataDependencyCoverageReport(scan.SourceName, scan.Status, scan.Dependencies.Count, scan.Detail))
        .ToArray();
}

/// <summary>One assessed file.</summary>
public sealed record MarketDataDispositionItem(
    string RelativePath,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    MarketDataPartitionScope Scope,
    MarketDataDispositionDecision Decision,
    IReadOnlyList<string> BlockingReferences,
    string Explanation,
    string FileFingerprint);

/// <summary>
/// Read-only view of what market-data retention would do: which expired files it may dispose of,
/// which it must preserve and why, and how complete the evidence behind that answer is.
/// </summary>
public sealed record MarketDataDispositionPreview(
    DateTimeOffset GeneratedAtUtc,
    MarketDataRetentionPolicyBasis Policy,
    DateTimeOffset CutoffUtc,
    long? HoldRevision,
    string? HoldRegisterProblem,
    int ActiveHoldCount,
    IReadOnlyList<MarketDataDependencyCoverageReport> Coverage,
    bool DependencyCoverageComplete,
    string BasisFingerprint,
    int CandidateCount,
    bool Truncated,
    int EligibleCount,
    long EligibleBytes,
    int BlockedCount,
    long BlockedBytes,
    IReadOnlyList<MarketDataDispositionItem> Items,
    IReadOnlyList<string> Limitations)
{
    public RetentionCapacityAssessment? Capacity { get; init; }
}

/// <summary>Physical file lengths, including sidecars. Never an authority to dispose.</summary>
public sealed record RetentionCapacityAssessment(
    long BudgetBytes, long ObservedBytes, long ProtectedBytes, long ExcessBytes, long MinimumExcessBytes);

/// <summary>One orphan candidate and its disposition assessment.</summary>
/// <param name="OrphanReason">Why file maintenance reported it, such as <c>symbol_marked_deleted</c>.</param>
/// <param name="MeetsAgeThreshold">True when the file has not been written for the schedule's orphan age.</param>
/// <param name="Assessment">The hold, dependency and scope assessment.</param>
public sealed record MarketDataOrphanAssessment(
    string OrphanReason,
    bool MeetsAgeThreshold,
    MarketDataDispositionItem Assessment)
{
    /// <summary>True when guarded cleanup may dispose of the file, subject to revalidation.</summary>
    public bool IsEligible => MeetsAgeThreshold && Assessment.Decision == MarketDataDispositionDecision.Eligible;
}

/// <summary>Read-only view of what guarded orphan cleanup would dispose of and preserve.</summary>
public sealed record MarketDataOrphanDispositionPreview(
    DateTimeOffset GeneratedAtUtc,
    int OrphanAgeDays,
    DateTimeOffset CutoffUtc,
    long? HoldRevision,
    string? HoldRegisterProblem,
    int ActiveHoldCount,
    IReadOnlyList<MarketDataDependencyCoverageReport> Coverage,
    bool DependencyCoverageComplete,
    string BasisFingerprint,
    int OrphanCount,
    bool Truncated,
    int EligibleCount,
    long EligibleBytes,
    int PreservedCount,
    long PreservedBytes,
    IReadOnlyList<MarketDataOrphanAssessment> Items,
    IReadOnlyList<string> Limitations);

/// <summary>
/// Decides which expired market-data files retention may dispose of. It never deletes, moves or
/// changes anything; the retention sweep consults it before and again immediately before each delete.
/// </summary>
/// <remarks>
/// Unknown is never read as absent: an unreadable hold register, an unavailable dependency source,
/// no registered dependency source, or a file whose scope cannot be identified all block disposal.
/// </remarks>
public sealed class MarketDataDispositionAssessor
{
    /// <summary>Most items a preview lists.</summary>
    public const int MaxPreviewItems = 2000;

    // Parquet day files are partitions like their JSONL siblings: without them, a composite
    // JSONL + Parquet store grew past its age and byte limits (data-pipeline-014). Hourly
    // ".parquet-part" files are not listed; the Parquet sink merges them into the day file.
    private static readonly string[] MarketDataExtensions = [".jsonl", ".jsonl.gz", ".parquet"];

    private readonly StorageOptions _options;
    private readonly JsonlStoragePolicy _pathPolicy;
    private readonly IMarketDataPreservationHoldStore _holds;
    private readonly IReadOnlyList<IMarketDataDependencySource> _sources;
    private readonly TimeProvider _time;

    public MarketDataDispositionAssessor(
        StorageOptions options,
        IMarketDataPreservationHoldStore holds,
        IEnumerable<IMarketDataDependencySource> dependencySources,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _holds = holds ?? throw new ArgumentNullException(nameof(holds));
        _sources = (dependencySources ?? throw new ArgumentNullException(nameof(dependencySources))).ToArray();
        _pathPolicy = new JsonlStoragePolicy(options);
        _time = timeProvider ?? TimeProvider.System;
    }

    internal StorageOptions Options => _options;

    internal async Task EnsureContinuityAsync(CancellationToken ct)
    {
        foreach (var source in _sources.OfType<IMarketDataDependencyCheckpoint>())
            await source.EnsureContinuityAsync(ct).ConfigureAwait(false);
    }

    private bool HasBuilderHistory()
    {
        // Builder is optional. A host without it still cannot dispose of an existing
        // Builder installation's inputs. Re-check each time, including after startup.
        try
        {
            var root = Path.GetFullPath(_options.RootPath);
            return LifecycleEvidencePath.Exists(Path.Combine(root, "strategies"), true)
                && LifecycleEvidencePath.Exists(Path.Combine(root, "strategies", "builder-research"), true)
                || LifecycleEvidencePath.Exists(Path.Combine(root, MarketDataLifecyclePaths.DirectoryName), true)
                && LifecycleEvidencePath.Exists(Path.Combine(root, MarketDataLifecyclePaths.DirectoryName,
                    MarketDataDependencyCoverage.StrategyBuilderResearch), true);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Names of the registered dependency sources.</summary>
    public IReadOnlyList<string> DependencySourceNames => _sources.Select(static source => source.Name).ToArray();

    /// <summary>Reads the hold register and every dependency source.</summary>
    public async Task<MarketDataDispositionBasis> CaptureBasisAsync(CancellationToken ct = default)
    {
        long? holdRevision = null;
        string? holdProblem = null;
        IReadOnlyList<MarketDataPreservationHold> activeHolds = [];
        try
        {
            var snapshot = await _holds.ReadAsync(ct).ConfigureAwait(false);
            holdRevision = snapshot.Revision;
            activeHolds = snapshot.ActiveHolds.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            holdProblem = ex.Message;
        }

        var scans = new List<MarketDataDependencyScan>(_sources.Count);
        foreach (var source in _sources)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var scan = await source.ScanAsync(ct).ConfigureAwait(false);
                scans.Add(scan ?? MarketDataDependencyScan.Unavailable(source.Name, "The source returned no scan."));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                scans.Add(MarketDataDependencyScan.Unavailable(source.Name, $"{ex.GetType().Name}: {ex.Message}"));
            }
        }

        if (!_sources.Any(source => source.Name == MarketDataDependencyCoverage.StrategyBuilderResearch)
            && HasBuilderHistory())
            scans.Add(MarketDataDependencyScan.Unavailable(MarketDataDependencyCoverage.StrategyBuilderResearch,
                "This host cannot verify retained Strategy Builder evidence."));

        if (MarketDataEvidenceLock.HasActiveReaders(_options.RootPath))
            scans.Add(MarketDataDependencyScan.Unavailable("active-research",
                "A local research run is still reading inputs or publishing its initial reference."));

        return new MarketDataDispositionBasis(
            _time.GetUtcNow(),
            holdRevision,
            holdProblem,
            activeHolds,
            scans,
            ComputeBasisFingerprint(holdRevision, holdProblem, activeHolds, scans));
    }

    /// <summary>Assesses one file against a captured basis. Pure: touches nothing on disk but the file's metadata.</summary>
    public MarketDataDispositionItem Assess(FileInfo file, MarketDataDispositionBasis basis)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(basis);

        file.Refresh();
        var root = Path.GetFullPath(_options.RootPath);
        var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
        var scope = MarketDataPartitionScope.FromPath(_options, _pathPolicy, file.FullName);
        // A DELETED_ rename is an operator marker, not a disposition decision: a hold or dependent on
        // the original symbol must still reach the renamed partition.
        var unmarked = UnmarkedScope(root, file.FullName);
        MarketDataPartitionScope[] scopes = unmarked is null ? [scope] : [scope, unmarked];
        var size = file.Exists ? file.Length : 0;
        var lastWrite = file.Exists ? new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) : DateTimeOffset.MinValue;
        var fingerprint = SnapshotFingerprint(file);

        MarketDataDispositionItem Item(MarketDataDispositionDecision decision, IReadOnlyList<string> refs, string explanation) =>
            new(relative, size, lastWrite, scope, decision, refs, explanation, fingerprint);

        if (!IsMarketDataPath(file.FullName))
            return Item(MarketDataDispositionDecision.BlockedByUnidentifiedScope, [],
                "This path is outside the market-data retention scope.");

        if (basis.HoldRegisterProblem is not null)
        {
            return Item(MarketDataDispositionDecision.BlockedByUnreadableHoldRegister, [],
                $"The preservation-hold register could not be read ({basis.HoldRegisterProblem}), so no hold can be shown not to apply.");
        }

        var holds = basis.ActiveHolds.Where(hold => scopes.Any(hold.Covers)).Select(static hold => hold.HoldId).ToArray();
        if (holds.Length > 0)
        {
            return Item(MarketDataDispositionDecision.BlockedByPreservationHold, holds,
                $"Preserved by {holds.Length} active preservation hold(s). Holds do not expire; an operator must release them.");
        }

        var dependents = basis.Scans
            .SelectMany(static scan => scan.Dependencies)
            .Where(dependency => scopes.Any(dependency.Covers))
            .Select(static dependency => dependency.DependencyId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (!basis.DependencyCoverageComplete)
        {
            var missing = basis.Scans.Count == 0
                ? "no dependency source is registered"
                : string.Join(", ", basis.Scans.Where(static scan => scan.Status != MarketDataDependencyCoverageStatus.Complete)
                    .Select(static scan => $"{scan.SourceName} unavailable"));
            return Item(MarketDataDispositionDecision.BlockedByIncompleteCoverage, dependents,
                $"Dependency coverage is incomplete ({missing}); absence of dependents is unknown, not established.");
        }

        if (scopes.Any(static candidate => !candidate.IsIdentified))
        {
            return Item(MarketDataDispositionDecision.BlockedByUnidentifiedScope, [],
                "The file's symbol or observation period cannot be identified from its path, so dependents cannot be ruled out.");
        }

        if (dependents.Length > 0)
        {
            return Item(MarketDataDispositionDecision.BlockedByRetainedDependency, dependents,
                $"Read by {dependents.Length} retained record(s); disposing of it would break their reproducibility.");
        }

        return Item(MarketDataDispositionDecision.Eligible, [],
            "Under no active hold, and no registered source reports a dependent.");
    }

    /// <summary>
    /// Re-reads every hold and dependency source and re-assesses the file. Callers dispose of the file
    /// only when the result is still eligible and its fingerprint still matches what was assessed.
    /// </summary>
    public async Task<MarketDataDispositionItem> RevalidateAsync(FileInfo file, CancellationToken ct = default)
    {
        var basis = await CaptureBasisAsync(ct).ConfigureAwait(false);
        return Assess(file, basis);
    }

    /// <summary>
    /// Assesses one orphan candidate reported by file maintenance. Quarantine stays retained
    /// recovery evidence; anything else is assessed like any market-data file, so a path outside the
    /// market-data scope (a ledger, strategy or reporting record) is never eligible.
    /// </summary>
    public MarketDataOrphanAssessment AssessOrphan(OrphanedFile orphan, MarketDataDispositionBasis basis, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(orphan);
        var file = new FileInfo(orphan.Path);
        var item = Assess(file, basis);
        if (IsQuarantined(Path.GetFullPath(_options.RootPath), file.FullName))
        {
            item = item with
            {
                Decision = MarketDataDispositionDecision.BlockedByUnidentifiedScope,
                BlockingReferences = [],
                Explanation = "Quarantine is retained recovery evidence and is never orphan cleanup's to dispose of."
            };
        }

        // The file's current stamp decides age: a file rewritten since the scan is no longer quiet.
        var meetsAge = file.Exists && file.LastWriteTimeUtc < cutoffUtc;
        return new MarketDataOrphanAssessment(orphan.Reason, meetsAge, item);
    }

    /// <summary>
    /// Read-only view of what guarded orphan cleanup would do with the given candidates. Nothing is
    /// deleted, moved or changed.
    /// </summary>
    public async Task<MarketDataOrphanDispositionPreview> PreviewOrphansAsync(
        IReadOnlyList<OrphanedFile> orphans,
        int orphanAgeDays,
        int maxItems = 500,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(orphans);
        if (orphanAgeDays < 1)
            throw new ArgumentOutOfRangeException(nameof(orphanAgeDays), "The orphan age must be at least one day.");
        maxItems = Math.Clamp(maxItems, 1, MaxPreviewItems);

        var now = _time.GetUtcNow();
        var cutoff = now.AddDays(-orphanAgeDays).UtcDateTime;
        var basis = await CaptureBasisAsync(ct).ConfigureAwait(false);
        var assessed = new List<MarketDataOrphanAssessment>(Math.Min(orphans.Count, maxItems));
        foreach (var orphan in orphans.Take(maxItems))
        {
            ct.ThrowIfCancellationRequested();
            assessed.Add(AssessOrphan(orphan, basis, cutoff));
        }

        var eligible = assessed.Where(static entry => entry.IsEligible).ToArray();
        var preserved = assessed.Where(static entry => !entry.IsEligible).ToArray();
        var limitations = new List<string>
        {
            "Preview only: nothing was deleted, moved or changed.",
            "A DELETED_ or _temp name marks a candidate; it is not a decision to dispose of the data.",
            "Only market-data partitions can be eligible. Records in ledger, strategy, reporting and other record stores are always preserved.",
            "Dependencies are those reported by the registered sources; records held elsewhere are not seen.",
            "Cleanup reassesses every file when it runs and revalidates it immediately before deletion; this preview is not authority to delete.",
            "A deleted file cannot be recovered from Meridian; only an independent backup can restore it."
        };
        if (!basis.DependencyCoverageComplete)
            limitations.Add("Dependency coverage is incomplete, so every candidate is preserved until coverage is restored.");
        var truncated = orphans.Count > maxItems;
        if (truncated)
            limitations.Add($"Only the first {maxItems} of {orphans.Count} orphan candidates are listed.");

        return new MarketDataOrphanDispositionPreview(
            now,
            orphanAgeDays,
            new DateTimeOffset(cutoff, TimeSpan.Zero),
            basis.HoldRevision,
            basis.HoldRegisterProblem,
            basis.ActiveHolds.Count,
            basis.Coverage,
            basis.DependencyCoverageComplete,
            basis.Fingerprint,
            orphans.Count,
            truncated,
            eligible.Length,
            eligible.Sum(static entry => entry.Assessment.SizeBytes),
            preserved.Length,
            preserved.Sum(static entry => entry.Assessment.SizeBytes),
            assessed,
            limitations);
    }

    private static bool IsQuarantined(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(static segment => segment.StartsWith("_quarantine", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Lists expired market-data files and assesses each one. Nothing is deleted, moved or changed.
    /// </summary>
    public async Task<MarketDataDispositionPreview> PreviewAsync(
        MarketDataRetentionPolicyBasis policy,
        int maxItems = 500,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.RetentionDays < 1)
            throw new ArgumentOutOfRangeException(nameof(policy), "Retention must be at least one day.");
        maxItems = Math.Clamp(maxItems, 1, MaxPreviewItems);

        var now = _time.GetUtcNow();
        var cutoff = now.AddDays(-policy.RetentionDays);
        var basis = await CaptureBasisAsync(ct).ConfigureAwait(false);

        var candidates = EnumerateExpiredMarketDataFiles(cutoff.UtcDateTime).Take(maxItems + 1).ToList();
        var truncated = candidates.Count > maxItems;
        if (truncated)
            candidates.RemoveAt(candidates.Count - 1);

        var items = new List<MarketDataDispositionItem>(candidates.Count);
        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(Assess(file, basis));
        }

        var eligible = items.Where(static item => item.Decision == MarketDataDispositionDecision.Eligible).ToArray();
        var blocked = items.Where(static item => item.Decision != MarketDataDispositionDecision.Eligible).ToArray();

        var limitations = new List<string>
        {
            "This age preview excludes the separate byte budget for automatic writer cleanup.",
            "Preview only: nothing was deleted, moved or changed.",
            "Dependencies are those reported by the registered sources; records held elsewhere are not seen.",
            "A deleted file cannot be recovered from Meridian; only an independent backup can restore it."
        };
        if (!policy.IsHostAttested)
            limitations.Add($"The retention period is not host-attested ({policy.Authority}); this preview does not describe what the host enforces.");
        if (!basis.DependencyCoverageComplete)
            limitations.Add("Dependency coverage is incomplete, so every candidate is preserved until coverage is restored.");
        if (truncated)
            limitations.Add($"Only the first {maxItems} expired files are listed.");

        RetentionCapacityAssessment? capacity = null;
        if (_options.MaxTotalBytes is >= 0)
        {
            try
            {
                capacity = MeasureCapacity(_options.MaxTotalBytes.Value, basis, ct);
                if (capacity.ExcessBytes > 0)
                    limitations.Add($"The writer is {capacity.ExcessBytes:N0} bytes over budget. " +
                        $"At least {capacity.MinimumExcessBytes:N0} bytes would remain over budget after every eligible removal. " +
                        "Reserve capacity or verify an archive. Holds and retained dependencies remain in force.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                limitations.Add("The current byte budget could not be assessed. Check storage access and available space.");
            }
        }

        return new MarketDataDispositionPreview(
            now,
            policy,
            cutoff,
            basis.HoldRevision,
            basis.HoldRegisterProblem,
            basis.ActiveHolds.Count,
            basis.Coverage,
            basis.DependencyCoverageComplete,
            basis.Fingerprint,
            items.Count,
            truncated,
            eligible.Length,
            eligible.Sum(static item => item.SizeBytes),
            blocked.Length,
            blocked.Sum(static item => item.SizeBytes),
            items,
            limitations)
        { Capacity = capacity };
    }

    /// <summary>
    /// Expired <c>.jsonl</c>/<c>.jsonl.gz</c>/<c>.parquet</c> files under the root, outside system directories
    /// (a leading underscore or dot), in a stable order.
    /// </summary>
    public IEnumerable<FileInfo> EnumerateExpiredMarketDataFiles(DateTime cutoffUtc)
        => EnumerateMarketDataFiles().Where(file => file.LastWriteTimeUtc < cutoffUtc);

    private RetentionCapacityAssessment MeasureCapacity(long budget, MarketDataDispositionBasis basis, CancellationToken ct)
    {
        var guard = new RootedPathGuard(_options.RootPath);
        long observed = 0, protectedBytes = 0;
        foreach (var file in EnumerateMarketDataFiles(ignoreInaccessible: false))
        {
            ct.ThrowIfCancellationRequested();
            var item = Assess(file, basis);
            var sidecar = new FileInfo(file.FullName + ".sha256");
            guard.EnsurePath(sidecar.FullName);
            var bytes = checked(item.SizeBytes + (sidecar.Exists ? sidecar.Length : 0));
            observed = checked(observed + bytes);
            if (item.Decision != MarketDataDispositionDecision.Eligible ||
                file.FullName.Contains("critical", StringComparison.OrdinalIgnoreCase))
                protectedBytes = checked(protectedBytes + bytes);
        }
        return new(budget, observed, protectedBytes, Math.Max(0, observed - budget),
            Math.Max(0, protectedBytes - budget));
    }

    internal bool IsMarketDataPath(string path) =>
        MarketDataExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
        && MarketDataRetentionScope.IsEligible(_options, path);

    internal IEnumerable<FileInfo> EnumerateMarketDataFiles(bool ignoreInaccessible = true)
    {
        var root = Path.GetFullPath(_options.RootPath);
        if (!Directory.Exists(root))
            yield break;

        var files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = ignoreInaccessible,
            AttributesToSkip = FileAttributes.ReparsePoint
        })
            .Where(path => IsMarketDataPath(path))
            .Order(StringComparer.Ordinal);

        foreach (var path in files)
        {
            var info = new FileInfo(path);
            if (info.Exists)
                yield return info;
        }
    }

    /// <summary>Directory or file-name prefix operators use to mark a symbol's data as deleted.</summary>
    public const string DeletedMarkerPrefix = "DELETED_";

    /// <summary>
    /// The scope the path would have without its <see cref="DeletedMarkerPrefix"/> markers, or null
    /// when no segment inside the root carries one.
    /// </summary>
    private MarketDataPartitionScope? UnmarkedScope(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal))
            return null;
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var marked = false;
        for (var i = 0; i < segments.Length; i++)
        {
            while (segments[i].Length > DeletedMarkerPrefix.Length
                && segments[i].StartsWith(DeletedMarkerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                segments[i] = segments[i][DeletedMarkerPrefix.Length..];
                marked = true;
            }
        }

        return marked
            ? MarketDataPartitionScope.FromPath(_options, _pathPolicy, Path.Combine([root, .. segments]))
            : null;
    }

    /// <summary>Length and last-write stamp; changes when the file is rewritten.</summary>
    public static string FileFingerprint(FileInfo file)
    {
        file.Refresh();
        return SnapshotFingerprint(file);
    }

    private static string SnapshotFingerprint(FileInfo file)
    {
        return file.Exists
            ? Sha256Digest.ComputeUtf8($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")
            : "missing";
    }

    /// <summary>
    /// True when <paramref name="path"/> lies in a top-level system directory of the root (a leading
    /// underscore or dot), such as <c>_lifecycle</c>, <c>_wal</c> or <c>_audit</c>.
    /// </summary>
    public static bool IsUnderSystemDirectory(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var separator = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        return separator > 0 && relative[0] is '_' or '.';
    }

    private static string ComputeBasisFingerprint(
        long? holdRevision,
        string? holdProblem,
        IReadOnlyList<MarketDataPreservationHold> activeHolds,
        IReadOnlyList<MarketDataDependencyScan> scans)
    {
        var builder = new StringBuilder();
        builder.Append("holds:").Append(holdRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable")
            .Append('|').Append(holdProblem is null ? "ok" : "problem")
            .Append('|').AppendJoin(',', activeHolds.Select(static hold => hold.HoldId).Order(StringComparer.Ordinal));
        foreach (var scan in scans.OrderBy(static scan => scan.SourceName, StringComparer.Ordinal))
        {
            builder.Append("|source:").Append(scan.SourceName).Append(':').Append(scan.Status);
            foreach (var dependency in scan.Dependencies.OrderBy(static dependency => dependency.DependencyId, StringComparer.Ordinal))
            {
                builder.Append(';').Append(dependency.DependencyId)
                    .Append('[').AppendJoin(',', dependency.Symbols ?? ["*"]).Append(']')
                    .Append(dependency.From?.ToString("O") ?? "-").Append('~').Append(dependency.To?.ToString("O") ?? "-");
            }
        }

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}

/// <summary>One file in a disposition receipt.</summary>
public sealed record MarketDataDisposedFile(
    string RelativePath,
    long SizeBytes,
    string? ContentSha256,
    string Outcome,
    string? Detail);

/// <summary>
/// Evidence the retention sweep retains around each disposal run. An <c>Intent</c> receipt is written
/// before any file is deleted and lists each file with its content hash; an <c>Outcome</c> receipt
/// follows with what actually happened. An intent without an outcome marks an interrupted run.
/// </summary>
public sealed record MarketDataDispositionReceipt(
    int SchemaVersion,
    string ReceiptId,
    string ExecutionId,
    string Phase,
    DateTimeOffset RecordedAtUtc,
    MarketDataRetentionPolicyBasis Policy,
    string BasisFingerprint,
    long? HoldRevision,
    IReadOnlyList<MarketDataDependencyCoverageReport> Coverage,
    int PreservedCount,
    IReadOnlyList<MarketDataDisposedFile> Files,
    string Note);
