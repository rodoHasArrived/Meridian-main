using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Core.IO;
using Meridian.Storage.Archival;
using Meridian.Storage.Lifecycle;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Everything read from one definition's research folder.</summary>
/// <param name="Theses">Recorded theses, oldest first.</param>
/// <param name="Evidence">Retained research with its definition snapshots, newest first.</param>
/// <param name="Checks">Re-runs, newest first.</param>
/// <param name="Unreadable">Files that could not be read or failed their integrity check.</param>
public sealed record StrategyBuilderResearchRecords(
    IReadOnlyList<StrategyBuilderThesisRevision> Theses,
    IReadOnlyList<StrategyBuilderEvidenceRecord> Evidence,
    IReadOnlyList<StrategyBuilderReproductionCheck> Checks,
    int Unreadable)
{
    /// <summary>True when the folder holds nothing at all.</summary>
    public bool IsEmpty => Theses.Count == 0 && Evidence.Count == 0 && Checks.Count == 0 && Unreadable == 0;
}

/// <summary>
/// Keeps a definition's theses, retained research and re-runs as one JSON file each, beside but
/// apart from the saved definition and partitioned by tenant and company in the same way.
/// </summary>
/// <remarks>
/// Files are written once, atomically, under a name that is never reused; nothing here edits or
/// deletes a record. Deleting or overwriting a saved definition leaves its research in place, so
/// what was evaluated stays readable. An evidence file whose definition snapshot no longer hashes
/// to the revision it claims is counted as unreadable instead of being trusted.
/// </remarks>
public sealed partial class StrategyBuilderEvidenceStore
{
    /// <summary>Most evidence records kept for one definition.</summary>
    public const int MaxEvidencePerDefinition = 500;

    /// <summary>Most thesis versions kept for one definition.</summary>
    public const int MaxThesesPerDefinition = 200;

    /// <summary>Most re-runs kept for one definition.</summary>
    public const int MaxChecksPerDefinition = 1_000;

    private const string ThesisPrefix = "thesis-";
    private const string EvidencePrefix = "evidence-";
    private const string CheckPrefix = "check-";

    private readonly string _root;
    private readonly RootedPathGuard _paths;
    internal string StorageRoot => _paths.RootPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="dataRoot">Data root under which research is kept.</param>
    public StrategyBuilderEvidenceStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _paths = new RootedPathGuard(dataRoot);
        _root = Path.Combine(StorageRoot, "strategies", "builder-research");
    }

    /// <summary>Reads everything retained for a definition. An unknown or unusable identifier reads as empty.</summary>
    public async Task<StrategyBuilderResearchRecords> ReadAsync(
        string tenantId, string companyId, string definitionId, CancellationToken ct = default)
    {
        var theses = new List<StrategyBuilderThesisRevision>();
        var evidence = new List<StrategyBuilderEvidenceRecord>();
        var checks = new List<StrategyBuilderReproductionCheck>();
        var unreadable = 0;
        if (!StrategyDefinitionStore.IsValidId(definitionId))
            return new StrategyBuilderResearchRecords(theses, evidence, checks, unreadable);

        var directory = DefinitionDirectory(tenantId, companyId, definitionId);
        if (!Directory.Exists(directory))
            return new StrategyBuilderResearchRecords(theses, evidence, checks, unreadable);

        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (name.StartsWith(ThesisPrefix, StringComparison.Ordinal))
            {
                if (await ReadFileAsync(file, StrategyBuilderJsonContext.Default.StrategyBuilderThesisRevision, ct).ConfigureAwait(false) is { Thesis: not null } thesis)
                    theses.Add(thesis);
                else
                    unreadable++;
            }
            else if (name.StartsWith(EvidencePrefix, StringComparison.Ordinal))
            {
                var record = await ReadFileAsync(file, StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord, ct).ConfigureAwait(false);
                if (record is not null && IsIntact(record, definitionId))
                    evidence.Add(record);
                else
                    unreadable++;
            }
            else if (name.StartsWith(CheckPrefix, StringComparison.Ordinal))
            {
                if (await ReadFileAsync(file, StrategyBuilderJsonContext.Default.StrategyBuilderReproductionCheck, ct).ConfigureAwait(false) is { EvidenceId: not null } check)
                    checks.Add(check);
                else
                    unreadable++;
            }
            else
            {
                unreadable++;
            }
        }

        return new StrategyBuilderResearchRecords(
            [.. theses.OrderBy(thesis => thesis.Sequence)],
            [.. evidence.OrderByDescending(record => record.RecordedAt).ThenByDescending(record => record.EvidenceId, StringComparer.Ordinal)],
            [.. checks.OrderByDescending(check => check.CheckedAt).ThenByDescending(check => check.CheckId, StringComparer.Ordinal)],
            unreadable);
    }

    /// <summary>Counts the evidence files kept for a definition, without reading them.</summary>
    public Task<int> CountEvidenceAsync(string tenantId, string companyId, string definitionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!StrategyDefinitionStore.IsValidId(definitionId))
            return Task.FromResult(0);

        var directory = DefinitionDirectory(tenantId, companyId, definitionId);
        return Task.FromResult(Directory.Exists(directory) ? Directory.EnumerateFiles(directory, $"{EvidencePrefix}*.json").Count() : 0);
    }

    /// <summary>Appends a thesis, numbering it after the last one recorded.</summary>
    public async Task<StrategyBuilderThesisRevision> AppendThesisAsync(
        string tenantId,
        string companyId,
        string definitionId,
        StrategyBuilderThesis thesis,
        string actor,
        string? definitionRevision,
        DateTimeOffset recordedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(thesis);
        var directory = RequireDirectory(tenantId, companyId, definitionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            var sequence = Directory.EnumerateFiles(directory, $"{ThesisPrefix}*.json")
                .Select(file => Path.GetFileNameWithoutExtension(file)[ThesisPrefix.Length..])
                .Select(text => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0)
                .DefaultIfEmpty(0)
                .Max() + 1;
            var revision = new StrategyBuilderThesisRevision(sequence, thesis, recordedAt, Actor(actor), definitionRevision);
            await WriteNewAsync(
                Path.Combine(directory, $"{ThesisPrefix}{sequence.ToString("D6", CultureInfo.InvariantCulture)}.json"),
                revision, StrategyBuilderJsonContext.Default.StrategyBuilderThesisRevision, ct).ConfigureAwait(false);
            return revision;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes an evidence record. Returns false, writing nothing, when the definition already
    /// holds <see cref="MaxEvidencePerDefinition"/> records.
    /// </summary>
    public async Task<bool> AppendEvidenceAsync(
        string tenantId, string companyId, StrategyBuilderEvidenceRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsIntact(record, record.DefinitionId))
            throw new ArgumentException("An evidence record must carry the definition it was run on, hashing to its revision.", nameof(record));

        var directory = RequireDirectory(tenantId, companyId, record.DefinitionId);
        using var publication = await MarketDataEvidenceLock.AcquireAsync(StorageRoot, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _paths.EnsurePath(directory);
            Directory.CreateDirectory(directory);
            _paths.EnsurePath(directory);
            if (Directory.EnumerateFiles(directory, $"{EvidencePrefix}*.json").Take(MaxEvidencePerDefinition).Count() >= MaxEvidencePerDefinition)
                return false;

            var path = Path.Combine(directory, $"{EvidencePrefix}{record.EvidenceId}.json");
            _paths.EnsurePath(path);
            if (EntryExists(path, directory: false))
                throw new IOException($"The research record '{Path.GetFileName(path)}' already exists and is never overwritten.");

            var json = JsonSerializer.SerializeToUtf8Bytes(record, StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord);
            await RetainMembershipAsync(path, json, ct).ConfigureAwait(false);
            // Once the membership entry is durable, finish publication even after client cancellation.
            await AtomicFileWriter.WriteAsync(path, json, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes a re-run beside the evidence it checked.</summary>
    public async Task AppendCheckAsync(
        string tenantId, string companyId, string definitionId, StrategyBuilderReproductionCheck check, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(check);
        var directory = RequireDirectory(tenantId, companyId, definitionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            await WriteNewAsync(
                Path.Combine(directory, $"{CheckPrefix}{check.CheckId}.json"),
                check, StrategyBuilderJsonContext.Default.StrategyBuilderReproductionCheck, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A historical check may be readable but incomplete. In particular, the enum's default
    /// is Reproduced. Require the outcome to be explicitly present before claiming a match.
    /// </summary>
    internal async Task<bool> VerifiesCheckAsync(ResearchScope scope, StrategyBuilderEvidenceRecord record,
        StrategyBuilderReproductionCheck check, CancellationToken ct)
    {
        if (!IsValidRecordId(check.CheckId) || check.EvidenceId != record.EvidenceId || check.CheckedAt == default
            || string.IsNullOrWhiteSpace(check.CheckedBy) || string.IsNullOrWhiteSpace(check.Detail)
            || !Enum.IsDefined(check.Outcome) || record.Backtest is not { Summary: { } original }
            || check.RecordedFillCount != original.FillCount || check.RecordedNetPnl != original.NetPnl)
            return false;
        if (check.Outcome == StrategyBuilderReproductionOutcome.Reproduced
            && (check.ObservedNetPnl != original.NetPnl || check.ObservedFillCount != original.FillCount))
            return false;
        if (check.Outcome == StrategyBuilderReproductionOutcome.Diverged
            && (check.ObservedNetPnl is null || check.ObservedFillCount is null))
            return false;
        try
        {
            var path = Path.Combine(RequireDirectory(scope.TenantId, scope.CompanyId, record.DefinitionId), $"{CheckPrefix}{check.CheckId}.json");
            _paths.EnsurePath(path);
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            return document.RootElement.TryGetProperty("outcome", out var outcome)
                && outcome.ValueKind == JsonValueKind.String && outcome.GetString() == check.Outcome.ToString()
                && document.RootElement.Deserialize(StrategyBuilderJsonContext.Default.StrategyBuilderReproductionCheck) == check;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>A new identifier that sorts by time and is not reused: a UTC stamp and a random suffix.</summary>
    public static string NewId(DateTimeOffset at) =>
        $"{at.UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>True when an identifier has the shape <see cref="NewId"/> produces.</summary>
    public static bool IsValidRecordId(string? id) =>
        id is { Length: 26 } && id[17] == '-' && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or '-');

    private static bool IsIntact(StrategyBuilderEvidenceRecord record, string definitionId) =>
        record is { Definition: not null, Assumptions: { Definition: null }, Warnings: not null }
        && record.Kind switch
        {
            StrategyBuilderEvidenceKind.Backtest => record.Backtest is { Summary: not null, DataQualityWarnings: not null },
            StrategyBuilderEvidenceKind.WalkForward => record.WalkForward is { } walk
                && (walk.Diagnostics is null || walk.Diagnostics.IsConsistent(walk, record.Definition.Rules.Count > 0, record.Assumptions)),
            StrategyBuilderEvidenceKind.CostSensitivity => record.CostSensitivity is { Levels: not null },
            StrategyBuilderEvidenceKind.Sweep => record.Sweep is not null,
            StrategyBuilderEvidenceKind.SourceAgreement => record.SourceAgreement is { Sources: not null, Comparisons: not null } study
                && study.Sources.All(static source => source is { Source: not null })
                && study.Comparisons.All(pair => pair is { First: not null, Second: not null }
                    && SourceExamplesIntact(record, study, pair))
                && (study.StoredSources is null || study.StoredSources.All(static source => source is not null)),
            _ => false
        }
        && string.Equals(record.DefinitionId, definitionId, StringComparison.Ordinal)
        && IsValidRecordId(record.EvidenceId)
        && string.Equals(record.DefinitionRevision, StrategyDefinitionStore.ComputeRevision(record.Definition), StringComparison.Ordinal)
        && string.Equals(record.EconomicFingerprint, StrategyDefinitionStore.ComputeEconomicFingerprint(record.Definition), StringComparison.Ordinal);

    // Older files can have totals alone. An example, when retained, must agree with the
    // recorded runs, definition and study window. Never fill gaps from today's storage.
    private static bool SourceExamplesIntact(StrategyBuilderEvidenceRecord record,
        StrategyBuilderSourceEvidence study, StrategyBuilderSourcePairEvidence pair)
    {
        if (pair.Impact is not { } impact || impact is
            { FirstDisputedClose: null, FirstOneSidedClose: null, FirstOneSidedEntry: null, FirstDifferentExit: null })
            return true;

        bool Ran(string name) => !string.IsNullOrWhiteSpace(name)
            && study.Sources.Any(run => run.Source == name && run.Status == StrategyBuilderProviderRunStatus.Ran);
        bool InWindow(DateOnly date) => date >= record.Assumptions.From && date <= record.Assumptions.To;
        bool KnownClose(StrategyBuilderProviderCloseObservation point) =>
            InWindow(point.Date) && !string.IsNullOrWhiteSpace(point.Alias) && !string.IsNullOrWhiteSpace(point.Symbol)
            && record.Definition?.Instruments?.Any(item => item is not null && item.Alias == point.Alias
                && item.Symbol?.Trim().ToUpperInvariant() == point.Symbol) == true;
        bool KnownEntry(string rule, DateOnly date) => InWindow(date) && !string.IsNullOrWhiteSpace(rule)
            && record.Definition?.Rules?.Any(item => item?.Name == rule) == true;

        if (pair.First == pair.Second || !Ran(pair.First) || !Ran(pair.Second)
            || study.PriceToleranceBasisPoints is < 0m or > 10_000m)
            return false;

        if (impact.FirstDisputedClose is { } disputed)
        {
            if (!KnownClose(disputed) || disputed.FirstClose is not { } left || disputed.SecondClose is not { } right
                || pair.DisputedDays <= 0 || pair.DisputedDays > pair.SharedDays || pair.LargestDifferenceBasisPoints is not { } widest)
                return false;
            try
            {
                var gap = StrategyBuilderResearchService.CloseDifferenceBasisPoints(left, right);
                if (gap <= study.PriceToleranceBasisPoints || Math.Round(gap, 2) > widest)
                    return false;
            }
            catch (OverflowException)
            {
                // Malformed input must not prevent the rest of the evidence folder from loading.
                return false;
            }
        }

        if (impact.FirstOneSidedClose is { } missing
            && (!KnownClose(missing) || missing.FirstClose.HasValue == missing.SecondClose.HasValue
                || (missing.FirstClose.HasValue ? pair.DaysOnlyInFirst : pair.DaysOnlyInSecond) <= 0
                || (impact.FirstDisputedClose is { } same && same.Date == missing.Date && same.Alias == missing.Alias)))
            return false;

        if (impact.FirstOneSidedEntry is { } entry
            && (pair.Agreement != StrategyBuilderProviderAgreement.DifferentTrades || !KnownEntry(entry.Rule, entry.Date)
                || !((entry.TakenBy == pair.First && pair.OnlyInFirst > 0) || (entry.TakenBy == pair.Second && pair.OnlyInSecond > 0))))
            return false;

        if (impact.FirstDifferentExit is not { } exit)
            return true;

        bool ValidSignal(DateOnly? date, string? reason) =>
            date is { } day ? day >= exit.EntryDate && InWindow(day) : reason is null;
        return pair.Agreement == StrategyBuilderProviderAgreement.DifferentTrades
            && pair.ExitDifferences > 0 && pair.ExitDifferences <= pair.SharedEntries
            && KnownEntry(exit.Rule, exit.EntryDate) && exit.Date.HasValue
            && !(impact.FirstOneSidedEntry is { } single && single.Date == exit.EntryDate && single.Rule == exit.Rule)
            && ValidSignal(exit.FirstExitDate, exit.FirstExitReason)
            && ValidSignal(exit.SecondExitDate, exit.SecondExitReason)
            && (exit.FirstExitDate != exit.SecondExitDate || exit.FirstExitReason != exit.SecondExitReason);
    }

    private static string Actor(string actor) => string.IsNullOrWhiteSpace(actor) ? "unknown" : actor;

    private static async Task WriteNewAsync<T>(string path, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        if (File.Exists(path))
            throw new IOException($"The research record '{Path.GetFileName(path)}' already exists and is never overwritten.");

        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(value, typeInfo), ct).ConfigureAwait(false);
    }

    private static async Task<T?> ReadFileAsync<T>(string path, JsonTypeInfo<T> typeInfo, CancellationToken ct)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), typeInfo);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or FormatException or NotSupportedException)
        {
            // A file this store cannot read is not a record it can vouch for.
            return null;
        }
    }

    private string RequireDirectory(string tenantId, string companyId, string definitionId) =>
        StrategyDefinitionStore.IsValidId(definitionId)
            ? DefinitionDirectory(tenantId, companyId, definitionId)
            : throw new ArgumentException("The definition identifier is not usable.", nameof(definitionId));

    private string DefinitionDirectory(string tenantId, string companyId, string definitionId) =>
        Path.Combine(_root, StrategyDefinitionStore.ScopeKey(tenantId, companyId), definitionId);
}
