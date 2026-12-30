using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// File-backed research working sets. Each manifest is one JSON file, written atomically with a
/// content hash, under <c>{root}/_lifecycle/research-working-sets</c>. The leading underscore keeps
/// the manifests out of market-data retention.
/// </summary>
/// <remarks>
/// Sealing reads the stored partitions; it never writes, moves or deletes market data. The manifest
/// is published only after every partition in scope has been hashed, so an interrupted seal leaves no
/// working set behind rather than a partial one.
/// </remarks>
public sealed partial class FileResearchWorkingSetStore : IResearchWorkingSetStore
{
    /// <summary>Schema version written by this build. Other versions are refused, not reinterpreted.</summary>
    public const int SchemaVersion = 1;

    /// <summary>Directory under the lifecycle directory that holds the manifests.</summary>
    public const string DirectoryName = "research-working-sets";

    /// <summary>Most symbols one working set may name.</summary>
    public const int MaxSymbols = 500;

    /// <summary>Longest covered range, in days.</summary>
    public const int MaxRangeDays = 3660;

    /// <summary>Most partitions one working set may seal.</summary>
    public const int MaxEntries = 100_000;

    private const int MaxNameLength = 120;
    private const int MaxTextLength = 1000;
    private const int MaxListedPaths = 200;
    private const int MaxMissingDaysPerSymbol = 100;

    internal const string CompletenessBasisText =
        "Weekdays from the first to the last day of the range. Exchange holidays are not excluded, so a holiday " +
        "appears as a missing day. A covered day means a stored partition for that day exists, not that the " +
        "partition is complete within the day; a monthly partition covers every weekday of its month. A partition " +
        "named for a day before the range, or with no date in its path, is sealed because a replay could read " +
        "observations in the range from it, but its days are not counted as covered.";

    internal const string UsageRightsText =
        "Meridian does not record the data provider's licensing terms for stored data, so whether the provider " +
        "permits retaining, exporting or redistributing it is not established. Sealing keeps the data on this " +
        "host for research here; it grants no export or sharing right.";


    private readonly StorageOptions _options;
    private readonly string _root;
    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileResearchWorkingSetStore(StorageOptions options, TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.RootPath);
        _root = Path.GetFullPath(options.RootPath);
        _directory = DirectoryFor(_root);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Directory that holds the manifests for a storage root.</summary>
    public static string DirectoryFor(string storageRoot) =>
        Path.Combine(Path.GetFullPath(storageRoot), MarketDataLifecyclePaths.DirectoryName, DirectoryName);

    /// <summary>True when <paramref name="workingSetId"/> has the shape this store issues.</summary>
    public static bool IsWellFormedId(string? workingSetId) =>
        workingSetId is not null && WorkingSetIdPattern().IsMatch(workingSetId);

    public async Task<ResearchWorkingSetListing> ListAsync(CancellationToken ct = default)
    {
        var sets = new List<ResearchWorkingSetManifest>();
        var problems = new List<ResearchWorkingSetProblem>();
        ct.ThrowIfCancellationRequested();
        var manifests = LifecycleEvidencePath.Exists(_root, directory: true) &&
            LifecycleEvidencePath.Exists(Path.GetDirectoryName(_directory)!, directory: true) &&
            LifecycleEvidencePath.Exists(_directory, directory: true)
            ? Directory.EnumerateFileSystemEntries(_directory, "*.json")
            : Enumerable.Empty<string>();

        foreach (var path in manifests.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(path);
            try
            {
                if (!LifecycleEvidencePath.Exists(path, directory: false))
                    throw new InvalidDataException("The working-set manifest disappeared during the dependency scan.");
                var manifest = await ReadManifestAsync(path, ct).ConfigureAwait(false);
                if (!string.Equals($"{manifest.WorkingSetId}.json", fileName, StringComparison.Ordinal))
                    throw new InvalidDataException("The manifest's working-set id does not match its file name.");
                sets.Add(manifest);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                problems.Add(new ResearchWorkingSetProblem(fileName, ex.Message));
            }
        }

        if (problems.Count == 0)
        {
            try
            {
                await MarketDataEvidenceContinuity.VerifyAsync(_root, MarketDataEvidenceContinuity.WorkingSets,
                    sets.Count == 0 ? null : MarketDataEvidenceContinuity.ManifestDigest(sets), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                problems.Add(new ResearchWorkingSetProblem(MarketDataEvidenceContinuity.WorkingSets, ex.Message));
            }
        }

        return new ResearchWorkingSetListing(
            sets.OrderByDescending(static set => set.SealedAtUtc).ThenBy(static set => set.WorkingSetId, StringComparer.Ordinal).ToArray(),
            problems);
    }

    public async Task<ResearchWorkingSetManifest?> GetAsync(string workingSetId, CancellationToken ct = default)
    {
        if (!IsWellFormedId(workingSetId))
            return null;
        // A retired seal's earlier active manifest still has a valid individual hash. Use
        // the verified listing for all authoritative reads, including verification and replay.
        var listing = await ListAsync(ct).ConfigureAwait(false);
        if (!listing.IsComplete)
            throw new InvalidDataException($"The working-set register is incomplete. {listing.Problems[0].Problem}");
        return listing.WorkingSets.FirstOrDefault(set => set.WorkingSetId == workingSetId);
    }

    public async Task<ResearchWorkingSetManifest> SealAsync(
        ResearchWorkingSetRequest request,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var name = RequireBoundedText(request.Name, MaxNameLength, "A working set needs a name.", nameof(request));
        var purpose = string.IsNullOrWhiteSpace(request.Purpose) ? null : RequireBoundedText(request.Purpose, MaxTextLength, string.Empty, nameof(request));
        var symbols = Normalize(request.Symbols, upper: true);
        if (symbols.Length == 0)
            throw new ArgumentException("A working set must name at least one symbol; it is a bounded selection, not the whole store.", nameof(request));
        if (symbols.Length > MaxSymbols)
            throw new ArgumentException($"A working set may name at most {MaxSymbols} symbols.", nameof(request));
        if (!symbols.All(IsSafeSymbol))
            throw new ArgumentException("A symbol is too long, starts with a dot, or contains a path separator or control character.", nameof(request));
        if (request.From > request.To)
            throw new ArgumentException("The range's first day must not be after its last day.", nameof(request));
        if (request.To.DayNumber - request.From.DayNumber + 1 > MaxRangeDays)
            throw new ArgumentException($"A working set may cover at most {MaxRangeDays} days.", nameof(request));

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        if (request.To >= today)
        {
            throw new ArgumentException(
                "A working set must end before the current UTC day: partitions for today may still be written, so their content is not settled.",
                nameof(request));
        }

        var eventTypes = Normalize(request.EventTypes, upper: false);
        var layout = new ResearchWorkingSetLayout(_options.NamingConvention, _options.DatePartition);
        // A sweep must see the seal or the seal must see the sweep's final inventory.
        // Lock order: market-data evidence first, then the research-partition seal (writers take only the latter).
        await using var evidence = await MarketDataEvidenceLock.AcquireAsync(_root, ct).ConfigureAwait(false);
        await using var seal = await ResearchWorkingSetSealedPartitions.AcquireAsync(_root, true, ct).ConfigureAwait(false);
        var selection = Select(_root, layout, symbols, request.From, request.To, eventTypes);
        if (selection.Files.Count == 0)
        {
            throw new InvalidOperationException(
                "No stored market data matches these symbols, dates and event types, so there is nothing to seal.");
        }

        if (selection.Files.Count > MaxEntries)
            throw new InvalidOperationException($"The selection holds {selection.Files.Count} partitions; a working set may seal at most {MaxEntries}.");

        var entries = new List<ResearchWorkingSetEntry>(selection.Files.Count);
        foreach (var file in selection.Files)
        {
            ct.ThrowIfCancellationRequested();
            var (size, hash) = await HashAsync(file.FullPath, ct).ConfigureAwait(false);
            entries.Add(new ResearchWorkingSetEntry(
                file.RelativePath, size, hash, file.Scope.Symbol!, file.Scope.EventType,
                file.Scope.PeriodStart, file.Scope.PeriodEnd, file.Source));
        }

        var coverage = symbols
            .Select(symbol => CoverageFor(symbol, entries, request.From, request.To))
            .ToArray();
        var sources = entries
            .Select(static entry => entry.Source)
            .Where(static source => !string.IsNullOrWhiteSpace(source))
            .Select(static source => source!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var sealedAt = _time.GetUtcNow();
        var daily = entries.Where(static entry => entry.EventType is null || entry.EventType.Equals("HistoricalBar", StringComparison.OrdinalIgnoreCase));
        var downloads = await new SeriesDownloads(_root, sealedAt).SnapshotAsync(
            daily.Select(static entry => entry.Symbol), request.From, request.To, ct).ConfigureAwait(false);
        var unsigned = new ResearchWorkingSetManifest(
            SchemaVersion,
            WorkingSetId: $"ws-{Guid.NewGuid():N}",
            Name: name,
            Purpose: purpose,
            Symbols: symbols,
            From: request.From,
            To: request.To,
            EventTypes: eventTypes,
            Layout: layout,
            DatasetIdentity: ComputeDatasetIdentity(layout, entries, downloads),
            TotalBytes: entries.Sum(static entry => entry.SizeBytes),
            Entries: entries,
            Coverage: coverage,
            CompletenessBasis: CompletenessBasisText,
            UnidentifiedFilesExcluded: selection.UnidentifiedCount,
            Sources: sources,
            UsageRights: ResearchWorkingSetUsageRights.NotEstablished,
            UsageRightsExplanation: UsageRightsText,
            SealedBy: actor.Trim(),
            SealedAtUtc: sealedAt,
            RetiredBy: null,
            RetiredAtUtc: null,
            RetireReason: null,
            ContentHash: string.Empty)
        { DailyDownloads = downloads };
        var manifest = unsigned with { ContentHash = ComputeContentHash(unsigned) };

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteManifestAsync(manifest, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return manifest;
    }

    public async Task<ResearchWorkingSetVerification?> VerifyAsync(string workingSetId, CancellationToken ct = default)
    {
        var manifest = await GetAsync(workingSetId, ct).ConfigureAwait(false);
        if (manifest is null)
            return null;

        return await VerifyScopeAsync(_root, manifest, manifest.Symbols, manifest.From, manifest.To, manifest.EventTypes, _time, ct)
            .ConfigureAwait(false);
    }

    public async Task<ResearchWorkingSetManifest?> RetireAsync(
        string workingSetId,
        string reason,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var retireReason = RequireBoundedText(reason, MaxTextLength, "A reason is required.", nameof(reason));
        ct.ThrowIfCancellationRequested();
        if (!IsWellFormedId(workingSetId))
            return null;

        await using var evidence = await MarketDataEvidenceLock.AcquireAsync(_root, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await GetAsync(workingSetId, ct).ConfigureAwait(false);
            if (existing is null || !existing.IsActive)
                return existing;

            var retired = existing with
            {
                RetiredBy = actor.Trim(),
                RetiredAtUtc = _time.GetUtcNow(),
                RetireReason = retireReason,
                ContentHash = string.Empty
            };
            retired = retired with { ContentHash = ComputeContentHash(retired) };
            await WriteManifestAsync(retired, ct).ConfigureAwait(false);
            return retired;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Decides whether a replay over <paramref name="symbols"/> and the given range may read the working
    /// set. Permitted only when the working set is active, covers the request, and every partition the
    /// replay could read in that scope is sealed and unchanged.
    /// </summary>
    /// <remarks>
    /// The check covers every event type for the requested symbols and dates, not only the working
    /// set's own event types, because a replay reads whatever is stored for its symbols.
    /// </remarks>
    public static async Task<ResearchWorkingSetReplayDecision> CheckReplayAsync(
        string dataRoot,
        string workingSetId,
        IReadOnlyList<string>? symbols,
        DateOnly from,
        DateOnly to,
        TimeProvider? timeProvider = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var time = timeProvider ?? TimeProvider.System;
        if (!IsWellFormedId(workingSetId))
            return Refuse($"'{workingSetId}' is not a research working-set id.");

        var store = new FileResearchWorkingSetStore(new StorageOptions { RootPath = dataRoot }, time);
        ResearchWorkingSetManifest? manifest;
        try
        {
            manifest = await store.GetAsync(workingSetId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Refuse($"The working set's manifest cannot be read: {ex.Message}");
        }

        if (manifest is null)
            return Refuse($"No research working set {workingSetId} is retained under the data root this run reads.");
        if (!manifest.IsActive)
            return Refuse($"Working set '{manifest.Name}' was retired on {manifest.RetiredAtUtc:yyyy-MM-dd}: {manifest.RetireReason}", manifest);

        var requested = Normalize(symbols, upper: true);
        if (requested.Length == 0)
            return Refuse("A run against a working set must name its symbols, so it cannot read instruments outside the set.", manifest);
        if (!requested.All(IsSafeSymbol))
            return Refuse("A requested symbol is not a safe path segment.", manifest);

        var outside = requested.Where(symbol => !manifest.Symbols.Contains(symbol, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (outside.Length > 0)
            return Refuse($"Working set '{manifest.Name}' does not cover {string.Join(", ", outside)}.", manifest);
        if (from < manifest.From || to > manifest.To)
        {
            return Refuse(
                $"The run covers {from:yyyy-MM-dd} to {to:yyyy-MM-dd}, outside working set '{manifest.Name}' ({manifest.From:yyyy-MM-dd} to {manifest.To:yyyy-MM-dd}).",
                manifest);
        }

        var unattributed = UnattributedFilesReadBy(Path.GetFullPath(dataRoot), manifest.Layout, requested);
        if (unattributed.Count > 0)
        {
            return Refuse(
                $"{unattributed.Count} market-data file(s) the run would read have no symbol in their path (for example {unattributed[0]}), " +
                "so they could hold observations the working set did not seal.",
                manifest);
        }

        var verified = new List<ResearchWorkingSetEntry>();
        var verification = await VerifyScopeAsync(Path.GetFullPath(dataRoot), manifest, requested, from, to, eventTypes: [], time, ct, verified)
            .ConfigureAwait(false);
        if (verification.Integrity != ResearchWorkingSetIntegrity.Intact)
        {
            return new ResearchWorkingSetReplayDecision(false,
                $"The stored data no longer matches working set '{manifest.Name}': {verification.Explanation}",
                manifest, verification, []);
        }

        var gaps = requested
            .Select(symbol => CoverageFor(symbol, manifest.Entries, from, to))
            .Where(static coverage => coverage.CoveredWeekdays < coverage.ExpectedWeekdays)
            .Select(static coverage => string.Create(CultureInfo.InvariantCulture,
                $"{coverage.Symbol}: {coverage.ExpectedWeekdays - coverage.CoveredWeekdays} of {coverage.ExpectedWeekdays} weekdays have no sealed partition"))
            .ToArray();

        return new ResearchWorkingSetReplayDecision(true,
            $"Every partition this run can read is sealed in working set '{manifest.Name}' and unchanged.",
            manifest, verification, gaps)
        { VerifiedPartitions = verified.AsReadOnly() };

        static ResearchWorkingSetReplayDecision Refuse(string reason, ResearchWorkingSetManifest? manifest = null) =>
            new(false, reason, manifest, null, []);
    }

    private static async Task<ResearchWorkingSetVerification> VerifyScopeAsync(
        string root,
        ResearchWorkingSetManifest manifest,
        IReadOnlyList<string> symbols,
        DateOnly from,
        DateOnly to,
        IReadOnlyList<string> eventTypes,
        TimeProvider time,
        CancellationToken ct,
        List<ResearchWorkingSetEntry>? verified = null)
    {
        var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stored = Select(root, manifest.Layout, symbols, from, to, eventTypes).Files;
        var storedPaths = stored.Select(static file => file.RelativePath).ToHashSet(StringComparer.Ordinal);

        // Sealed partitions a replay of this scope could read: those overlapping the range, and a sealed
        // earlier partition that is still the one carrying into the range.
        var carryDates = manifest.Entries.Where(e => e.PeriodEnd < from)
            .GroupBy(e => (e.Symbol, e.EventType, e.Source))
            .ToDictionary(g => g.Key, g => g.Max(e => e.PeriodStart));
        var sealedInScope = manifest.Entries
            .Where(entry => symbolSet.Contains(entry.Symbol) &&
                            (eventTypes.Count == 0 || MatchesEventType(entry.EventType, eventTypes)) &&
                            (MarketDataPartitionScope.Overlaps(entry.PeriodStart, entry.PeriodEnd, from, to) ||
                             storedPaths.Contains(entry.RelativePath) ||
                             carryDates.TryGetValue((entry.Symbol, entry.EventType, entry.Source), out var date) &&
                                 entry.PeriodStart == date))
            .ToArray();
        var sealedPaths = sealedInScope.Select(static entry => entry.RelativePath).ToHashSet(StringComparer.Ordinal);

        var missing = new List<string>();
        var modified = new List<string>();
        foreach (var entry in sealedInScope)
        {
            ct.ThrowIfCancellationRequested();
            var fullPath = ResolveInside(root, entry.RelativePath);
            if (fullPath is null || !File.Exists(fullPath))
            {
                missing.Add(entry.RelativePath);
                continue;
            }

            try
            {
                var (size, hash) = await HashAsync(fullPath, ct).ConfigureAwait(false);
                if (size != entry.SizeBytes || !Sha256Digest.FixedEquals(hash, entry.Sha256))
                    modified.Add(entry.RelativePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                missing.Add(entry.RelativePath);
            }
        }

        var unsealed = stored
            .Where(file => !sealedPaths.Contains(file.RelativePath))
            .Select(static file => file.RelativePath)
            .ToList();

        var truncated = missing.Count > MaxListedPaths || modified.Count > MaxListedPaths || unsealed.Count > MaxListedPaths;
        var intact = missing.Count == 0 && modified.Count == 0 && unsealed.Count == 0;
        if (intact)
            verified?.AddRange(sealedInScope);
        var explanation = intact
            ? $"All {sealedInScope.Length} sealed partition(s) in scope are present with their sealed size and hash, and no unsealed partition is in scope."
            : string.Join(" ", new[]
            {
                missing.Count > 0 ? $"{missing.Count} sealed partition(s) are missing or unreadable." : null,
                modified.Count > 0 ? $"{modified.Count} sealed partition(s) differ from their sealed size or hash." : null,
                unsealed.Count > 0 ? $"{unsealed.Count} partition(s) in scope were not sealed (added later, or of an event type the working set excludes)." : null,
            }.Where(static part => part is not null));

        return new ResearchWorkingSetVerification(
            manifest.WorkingSetId,
            manifest.DatasetIdentity,
            time.GetUtcNow(),
            intact ? ResearchWorkingSetIntegrity.Intact : ResearchWorkingSetIntegrity.Changed,
            manifest.IsActive,
            sealedInScope.Length,
            missing.Take(MaxListedPaths).ToArray(),
            modified.Take(MaxListedPaths).ToArray(),
            unsealed.Take(MaxListedPaths).ToArray(),
            truncated,
            explanation);
    }

    private sealed record SelectedFile(string FullPath, string RelativePath, MarketDataPartitionScope Scope, string? Source);

    private sealed record Selection(IReadOnlyList<SelectedFile> Files, int UnidentifiedCount);

    /// <summary>
    /// Stored market-data partitions that a replay of the symbols over the range could read, outside
    /// system and record-store directories, in a stable order: partitions whose period overlaps the
    /// range, partitions of a selected symbol whose period cannot be read from the path, and the
    /// latest earlier partition per symbol and event type. Partitions whose symbol cannot be
    /// identified from their path are counted, not selected.
    /// </summary>
    /// <remarks>
    /// Paths name a partition's first day, not its last, so a partition named before the range can
    /// still hold observations inside it. Partitions are assumed not to overlap one another, so only
    /// the latest earlier one per symbol and event type can.
    /// </remarks>
    private static Selection Select(
        string root,
        ResearchWorkingSetLayout layout,
        IReadOnlyCollection<string> symbols,
        DateOnly from,
        DateOnly to,
        IReadOnlyList<string> eventTypes)
    {
        if (!Directory.Exists(root))
            return new Selection([], 0);

        var options = new StorageOptions
        {
            RootPath = root,
            NamingConvention = layout.NamingConvention,
            DatePartition = layout.DatePartition
        };
        var policy = new JsonlStoragePolicy(options);
        var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new List<SelectedFile>();
        var unidentified = 0;

        var paths = Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        })
            .Where(static path => IsMarketDataFile(path))
            .Where(path => !MarketDataDispositionAssessor.IsUnderSystemDirectory(root, path) && MarketDataRetentionScope.IsEligible(root, path))
            .Order(StringComparer.Ordinal);

        // Latest partition per symbol and event type that ends before the range: it may still hold
        // observations inside the range (an imported multi-session file is named for its first session).
        var carryIn = new Dictionary<(string Symbol, string EventType, string? Source), List<SelectedFile>>();
        foreach (var path in paths)
        {
            var scope = MarketDataPartitionScope.FromPath(options, policy, path);
            if (scope.Symbol is null)
            {
                unidentified++;
                continue;
            }

            if (!symbolSet.Contains(scope.Symbol) || (eventTypes.Count > 0 && !MatchesEventType(scope.EventType, eventTypes)))
                continue;

            var file = new SelectedFile(path, Path.GetRelativePath(root, path).Replace('\\', '/'), scope, SourceOf(policy, path));

            // An undated partition of a selected symbol could hold any day, so Overlaps includes it.
            if (MarketDataPartitionScope.Overlaps(scope.PeriodStart, scope.PeriodEnd, from, to))
            {
                files.Add(file);
                continue;
            }

            if (scope.PeriodEnd is { } end && end < from)
            {
                var key = (scope.Symbol, scope.EventType ?? string.Empty, file.Source);
                if (!carryIn.TryGetValue(key, out var current) || current[0].Scope.PeriodStart < scope.PeriodStart)
                    carryIn[key] = [file];
                else if (current[0].Scope.PeriodStart == scope.PeriodStart)
                    current.Add(file); // All rotations of the same day can carry into the next one.
            }
        }

        files.AddRange(carryIn.Values.SelectMany(static group => group));
        files.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        return new Selection(files, unidentified);
    }

    /// <summary>Every format the replayer reads (plain and compressed JSONL), plus Parquet.</summary>
    private static bool IsMarketDataFile(string path) =>
        Meridian.Storage.Replay.JsonlArchiveFiles.IsCanonicalArchivePath(path) ||
        path.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Market-data files a replay of <paramref name="symbols"/> reads whose symbol cannot be read from
    /// the path. The engine reads <c>{root}/{SYMBOL}</c> when it exists and the whole root otherwise,
    /// keeping events by their content symbol, so such a file could hold the symbol's observations.
    /// </summary>
    private static IReadOnlyList<string> UnattributedFilesReadBy(string root, ResearchWorkingSetLayout layout, IReadOnlyList<string> symbols)
    {
        if (!Directory.Exists(root))
            return [];

        var options = new StorageOptions { RootPath = root, NamingConvention = layout.NamingConvention, DatePartition = layout.DatePartition };
        var policy = new JsonlStoragePolicy(options);
        var readRoots = symbols
            .Select(symbol => Path.Combine(root, symbol.ToUpperInvariant()))
            .Select(symbolRoot => Directory.Exists(symbolRoot) ? symbolRoot : root)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var readRoot in readRoots)
        {
            foreach (var path in Directory.EnumerateFiles(readRoot, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                if (!IsMarketDataFile(path) || MarketDataDispositionAssessor.IsUnderSystemDirectory(root, path) ||
                    !MarketDataRetentionScope.IsEligible(root, path))
                {
                    continue;
                }

                if (MarketDataPartitionScope.FromPath(options, policy, path).Symbol is null)
                    found.Add(Path.GetRelativePath(root, path).Replace('\\', '/'));
            }
        }

        return found.ToArray();
    }

    /// <summary>True when a symbol is safe to use as a path segment.</summary>
    internal static bool IsSafeSymbol(string symbol) =>
        symbol.Length is > 0 and <= 64 &&
        !symbol.Any(char.IsControl) &&
        symbol.IndexOfAny(['/', '\\', ':']) < 0 &&
        !symbol.StartsWith('.');

    private static bool MatchesEventType(string? eventType, IReadOnlyList<string> eventTypes) =>
        eventType is not null && eventTypes.Any(type => string.Equals(type, eventType, StringComparison.OrdinalIgnoreCase));

    private static string? SourceOf(JsonlStoragePolicy policy, string path)
    {
        try
        {
            var source = policy.TryParsePath(path)?.Source;
            return string.IsNullOrWhiteSpace(source) || string.Equals(source, "Unknown", StringComparison.Ordinal) ? null : source.Trim();
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    internal static ResearchWorkingSetSymbolCoverage CoverageFor(
        string symbol,
        IReadOnlyList<ResearchWorkingSetEntry> entries,
        DateOnly from,
        DateOnly to)
    {
        var mine = entries.Where(entry => string.Equals(entry.Symbol, symbol, StringComparison.OrdinalIgnoreCase)).ToArray();
        var expected = 0;
        var covered = 0;
        var missing = new List<DateOnly>();
        var truncated = false;
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            expected++;
            if (mine.Any(entry => entry.PeriodStart is { } start && entry.PeriodEnd is { } end && start <= day && end >= day))
            {
                covered++;
            }
            else if (missing.Count < MaxMissingDaysPerSymbol)
            {
                missing.Add(day);
            }
            else
            {
                truncated = true;
            }
        }

        var types = mine
            .Select(static entry => entry.EventType)
            .Where(static type => type is not null)
            .Select(static type => type!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return new ResearchWorkingSetSymbolCoverage(symbol, expected, covered, missing, truncated, types);
    }

    internal static string ComputeDatasetIdentity(ResearchWorkingSetLayout layout, IEnumerable<ResearchWorkingSetEntry> entries,
        IReadOnlyList<SeriesDownloadPart>? downloads = null)
    {
        var builder = new StringBuilder("meridian-research-working-set/v1\n");
        builder.Append(layout.NamingConvention).Append('|').Append(layout.DatePartition).Append('\n');
        foreach (var entry in entries.OrderBy(static entry => entry.RelativePath, StringComparer.Ordinal))
        {
            builder.Append(entry.RelativePath).Append('|')
                .Append(entry.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(entry.Sha256).Append('\n');
        }

        if (downloads is not null)
            builder.Append("daily-downloads:v1\n");
        foreach (var part in downloads ?? [])
        {
            var json = JsonSerializer.Serialize(part, BackfillStatusStoreJsonContext.Default.SeriesDownloadPart);
            builder.Append("download:v1|").Append(Sha256Digest.ComputeUtf8(json)).Append('\n');
        }
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    private static string ComputeContentHash(ResearchWorkingSetManifest manifest)
    {
        var payload = JsonSerializer.Serialize(manifest with { ContentHash = string.Empty },
            ResearchWorkingSetJsonContext.Default.ResearchWorkingSetManifest);
        return Sha256Digest.ComputeUtf8(payload);
    }

    private static async Task<ResearchWorkingSetManifest> ReadManifestAsync(string path, CancellationToken ct)
    {
        ResearchWorkingSetManifest? manifest;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("schemaVersion", out var version) ||
                !version.TryGetInt32(out var schemaVersion))
            {
                throw new InvalidDataException("The working-set manifest has no readable schema version.");
            }

            if (schemaVersion != SchemaVersion)
            {
                throw new InvalidDataException(
                    $"The working-set manifest uses schema version {schemaVersion}; this build reads only version {SchemaVersion}.");
            }

            manifest = document.RootElement.Deserialize(ResearchWorkingSetJsonContext.Default.ResearchWorkingSetManifest);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("The working-set manifest is unreadable.", error);
        }

        if (manifest is null || manifest.Entries is null || manifest.Symbols is null || manifest.Coverage is null ||
            manifest.EventTypes is null || manifest.Sources is null || manifest.Layout is null ||
            string.IsNullOrEmpty(manifest.WorkingSetId) || string.IsNullOrEmpty(manifest.ContentHash) ||
            manifest.Entries.Any(static entry => entry is null || entry.RelativePath is null || entry.Sha256 is null || entry.Symbol is null) ||
            manifest.Symbols.Any(static symbol => symbol is null || !IsSafeSymbol(symbol)))
        {
            throw new InvalidDataException("The working-set manifest is incomplete.");
        }

        if (!Sha256Digest.FixedEquals(manifest.ContentHash, ComputeContentHash(manifest)))
            throw new InvalidDataException("The working-set manifest failed its content hash.");
        if (!Sha256Digest.FixedEquals(manifest.DatasetIdentity, ComputeDatasetIdentity(manifest.Layout, manifest.Entries, manifest.DailyDownloads)))
            throw new InvalidDataException("The working-set manifest's dataset identity does not match its entries.");

        return manifest;
    }

    private async Task WriteManifestAsync(ResearchWorkingSetManifest manifest, CancellationToken ct)
    {
        var listing = await ListAsync(ct).ConfigureAwait(false);
        if (!listing.IsComplete)
            throw new InvalidDataException("Restore incomplete working-set evidence before changing the manifest register.");

        Directory.CreateDirectory(_directory);
        var json = JsonSerializer.Serialize(manifest, ResearchWorkingSetJsonContext.Default.ResearchWorkingSetManifest);
        var updated = listing.WorkingSets.Where(set => set.WorkingSetId != manifest.WorkingSetId).Append(manifest);
        await MarketDataEvidenceContinuity.SaveAsync(_root, MarketDataEvidenceContinuity.WorkingSets,
            MarketDataEvidenceContinuity.ManifestDigest(updated), ct).ConfigureAwait(false);
        await AtomicFileWriter.WriteAsync(PathFor(manifest.WorkingSetId), json, CancellationToken.None).ConfigureAwait(false);
    }

    private string PathFor(string workingSetId) => Path.Combine(_directory, $"{workingSetId}.json");

    internal static async Task<(long Size, string Hash)> HashAsync(string path, CancellationToken ct)
    {
        // The live sink keeps the current day's file open for appending, and Windows would refuse a
        // reader that does not allow that. Position, not Length: it is what the digest covers.
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        var hash = await Sha256Digest.ComputeAsync(stream, ct).ConfigureAwait(false);
        return (stream.Position, hash);
    }

    /// <summary>The full path of a manifest-relative path, or null when it would leave the root.</summary>
    private static string? ResolveInside(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return null;
        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        var relative = Path.GetRelativePath(root, full);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : full;
    }

    private static string RequireBoundedText(string? value, int maxLength, string missingMessage, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException(missingMessage, parameterName);
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            throw new ArgumentException($"Text must be at most {maxLength} characters.", parameterName);
        return trimmed;
    }

    private static string[] Normalize(IReadOnlyList<string>? values, bool upper) =>
        values is null
            ? []
            : values
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(value => upper ? value.Trim().ToUpperInvariant() : value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal)
                .ToArray();

    [GeneratedRegex("^ws-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WorkingSetIdPattern();
}
