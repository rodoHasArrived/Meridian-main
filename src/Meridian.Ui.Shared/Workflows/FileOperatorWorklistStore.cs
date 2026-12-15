using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>Durable, per-operator saved worklists over the operator inbox.</summary>
public interface IOperatorWorklistStore
{
    /// <summary>The operator's own worklists, oldest first, each with any compatibility notices.</summary>
    Task<IReadOnlyList<OperatorWorklistDto>> ListAsync(string operatorKey, CancellationToken ct = default);

    Task<OperatorWorklistDto?> GetAsync(string operatorKey, string worklistId, CancellationToken ct = default);

    Task<OperatorWorklistDto> CreateAsync(string operatorKey, OperatorWorklistSaveRequest request, CancellationToken ct = default);

    /// <summary>Revises a worklist; refuses with <c>stale_revision</c> unless the request names the current revision.</summary>
    Task<OperatorWorklistDto> UpdateAsync(string operatorKey, string worklistId, OperatorWorklistSaveRequest request, CancellationToken ct = default);

    /// <summary>Deletes a worklist; refuses with <c>stale_revision</c> unless <paramref name="expectedRevision"/> is current.</summary>
    Task DeleteAsync(string operatorKey, string worklistId, long expectedRevision, CancellationToken ct = default);
}

/// <summary>
/// JSON-backed worklist store under Meridian's data root, keyed by tenant, company and user so one
/// operator's worklists never reach another. A worklist is a personal preference: it holds filter
/// criteria only, never account scope, permissions or work-item state.
/// <para>
/// Definitions saved by an older host keep what this host cannot read. A retired kind stays in the
/// definition and matches nothing; a field this host does not recognise is kept as extension data.
/// Both are reported as compatibility notices until the operator saves a revision.
/// </para>
/// </summary>
public sealed class FileOperatorWorklistStore
    : JsonFileSnapshotStore<OperatorWorklistSnapshot>, IOperatorWorklistStore
{
    private const int SnapshotVersion = 1;

    private readonly ILogger<FileOperatorWorklistStore> _logger;
    private readonly TimeProvider _timeProvider;

    public FileOperatorWorklistStore(
        string dataRoot,
        ILogger<FileOperatorWorklistStore> logger,
        TimeProvider? timeProvider = null)
        : base(ResolveSnapshotPath(dataRoot), OperatorWorklistJsonContext.Default.OperatorWorklistSnapshot)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<IReadOnlyList<OperatorWorklistDto>> ListAsync(string operatorKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        return ReadSnapshotAsync<IReadOnlyList<OperatorWorklistDto>>(
            snapshot => Owned(snapshot, operatorKey).Select(ToDto).ToArray(),
            ct);
    }

    public Task<OperatorWorklistDto?> GetAsync(string operatorKey, string worklistId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(worklistId);
        return ReadSnapshotAsync(
            snapshot =>
            {
                var stored = Find(snapshot, operatorKey, worklistId);
                return stored is null ? null : ToDto(stored);
            },
            ct);
    }

    public Task<OperatorWorklistDto> CreateAsync(string operatorKey, OperatorWorklistSaveRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedRevision is not null)
        {
            throw new OperatorWorklistException("revision_not_expected", "A new worklist has no revision yet; omit expectedRevision.", 400);
        }

        var (name, description) = OperatorWorklistEvaluator.NormalizeLabel(request.Name, request.Description);
        var criteria = OperatorWorklistEvaluator.Normalize(request.Criteria);
        var now = _timeProvider.GetUtcNow();

        return UpdateSnapshotAsync(
            snapshot =>
            {
                var owned = Owned(snapshot, operatorKey).ToList();
                if (owned.Count >= OperatorWorklistEvaluator.MaxWorklistsPerOperator)
                {
                    throw new OperatorWorklistException("limit_reached",
                        $"You can keep at most {OperatorWorklistEvaluator.MaxWorklistsPerOperator} worklists. Delete one first.", 409);
                }

                EnsureUniqueName(owned, name, exceptId: null);
                var stored = new StoredOperatorWorklist(
                    operatorKey,
                    $"wl-{Guid.NewGuid():N}"[..15],
                    name,
                    description,
                    ToStored(criteria),
                    Revision: 1,
                    OperatorWorklistEvaluator.SchemaVersion,
                    now,
                    now);
                return (snapshot with { Worklists = [.. snapshot.Worklists ?? [], stored] }, ToDto(stored));
            },
            ct);
    }

    public Task<OperatorWorklistDto> UpdateAsync(
        string operatorKey,
        string worklistId,
        OperatorWorklistSaveRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(worklistId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedRevision is not { } expectedRevision)
        {
            throw new OperatorWorklistException("revision_required", "Name the revision you are editing (expectedRevision).", 400);
        }

        var (name, description) = OperatorWorklistEvaluator.NormalizeLabel(request.Name, request.Description);
        var criteria = OperatorWorklistEvaluator.Normalize(request.Criteria);
        var now = _timeProvider.GetUtcNow();

        return UpdateSnapshotAsync(
            snapshot =>
            {
                var current = RequireCurrent(snapshot, operatorKey, worklistId, expectedRevision);
                EnsureUniqueName(Owned(snapshot, operatorKey), name, exceptId: current.WorklistId);

                // An explicit revision replaces the whole definition, including anything an older or
                // newer host left that this one could not apply; the notices were shown before saving.
                var revised = current with
                {
                    Name = name,
                    Description = description,
                    Criteria = ToStored(criteria),
                    Revision = current.Revision + 1,
                    SchemaVersion = OperatorWorklistEvaluator.SchemaVersion,
                    UpdatedAt = now
                };
                var worklists = (snapshot.Worklists ?? [])
                    .Select(item => ReferenceEquals(item, current) ? revised : item)
                    .ToArray();
                return (snapshot with { Worklists = worklists }, ToDto(revised));
            },
            ct);
    }

    public Task DeleteAsync(string operatorKey, string worklistId, long expectedRevision, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(worklistId);
        return UpdateSnapshotAsync(
            snapshot =>
            {
                var current = RequireCurrent(snapshot, operatorKey, worklistId, expectedRevision);
                var worklists = (snapshot.Worklists ?? []).Where(item => !ReferenceEquals(item, current)).ToArray();
                return (snapshot with { Worklists = worklists }, true);
            },
            ct);
    }

    protected override OperatorWorklistSnapshot CreateEmptySnapshot() => new(SnapshotVersion, []);

    protected override OperatorWorklistSnapshot HandleCorruptSnapshot(JsonException exception)
    {
        _logger.LogWarning(exception, "Operator worklist snapshot is not valid JSON: {Path}", SnapshotPath);
        throw new InvalidOperationException($"Operator worklist snapshot is invalid: {SnapshotPath}", exception);
    }

    protected override OperatorWorklistSnapshot OnSnapshotLoaded(OperatorWorklistSnapshot snapshot)
    {
        if (snapshot.Version != SnapshotVersion)
        {
            // Refuse rather than rewrite: a newer host's file must not be overwritten by this one.
            throw new InvalidOperationException(
                $"Operator worklist snapshot version {snapshot.Version} is not supported. Expected version {SnapshotVersion}: {SnapshotPath}");
        }

        return snapshot;
    }

    private static IEnumerable<StoredOperatorWorklist> Owned(OperatorWorklistSnapshot snapshot, string operatorKey) =>
        (snapshot.Worklists ?? []).Where(item => string.Equals(item.OperatorKey, operatorKey, StringComparison.Ordinal));

    private static StoredOperatorWorklist? Find(OperatorWorklistSnapshot snapshot, string operatorKey, string worklistId) =>
        Owned(snapshot, operatorKey).FirstOrDefault(item => string.Equals(item.WorklistId, worklistId, StringComparison.Ordinal));

    private static StoredOperatorWorklist RequireCurrent(
        OperatorWorklistSnapshot snapshot,
        string operatorKey,
        string worklistId,
        long expectedRevision)
    {
        if (OperatorWorklistEvaluator.IsBuiltInId(worklistId))
        {
            throw new OperatorWorklistException("built_in_read_only", "Built-in worklists are read-only. Save a copy to change one.", 400);
        }

        var current = Find(snapshot, operatorKey, worklistId)
            ?? throw new OperatorWorklistException("not_found", "This worklist no longer exists.", 404);
        if (current.Revision != expectedRevision)
        {
            throw new OperatorWorklistException("stale_revision",
                $"This worklist changed to revision {current.Revision} since you loaded it. Reload before saving.", 409, current.Revision);
        }

        return current;
    }

    private static void EnsureUniqueName(IEnumerable<StoredOperatorWorklist> owned, string name, string? exceptId)
    {
        if (owned.Any(item => !string.Equals(item.WorklistId, exceptId, StringComparison.Ordinal)
                && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new OperatorWorklistException("duplicate_name", "You already have a worklist with this name.", 409);
        }
    }

    private static StoredOperatorWorklistCriteria ToStored(OperatorWorklistCriteriaDto criteria) => new()
    {
        Kinds = criteria.Kinds?.ToArray() ?? [],
        MinimumTone = criteria.MinimumTone?.ToString(),
        Workspaces = criteria.Workspaces?.ToArray() ?? [],
        TextContains = criteria.TextContains,
        MaxAgeHours = criteria.MaxAgeHours,
        Sort = criteria.Sort
    };

    /// <summary>Projects a retained definition, reporting anything this host cannot apply.</summary>
    internal static OperatorWorklistDto ToDto(StoredOperatorWorklist stored)
    {
        var notices = new List<OperatorWorklistCompatibilityNoticeDto>();
        var criteria = stored.Criteria ?? new StoredOperatorWorklistCriteria();

        foreach (var kind in criteria.Kinds ?? [])
        {
            if (!Enum.TryParse<OperatorWorkItemKindDto>(kind, ignoreCase: false, out var parsed) || !Enum.IsDefined(parsed)
                || int.TryParse(kind, out _))
            {
                notices.Add(new OperatorWorklistCompatibilityNoticeDto("kinds", kind, OperatorWorklistEvaluator.OutcomeKindRetired,
                    $"Kind '{kind}' no longer exists on this host, so it matches no items."));
            }
        }

        OperatorWorkItemToneDto? tone = null;
        if (!string.IsNullOrWhiteSpace(criteria.MinimumTone))
        {
            if (Enum.TryParse<OperatorWorkItemToneDto>(criteria.MinimumTone, ignoreCase: false, out var parsedTone) && Enum.IsDefined(parsedTone))
            {
                tone = parsedTone;
            }
            else
            {
                notices.Add(new OperatorWorklistCompatibilityNoticeDto("minimumTone", criteria.MinimumTone,
                    OperatorWorklistEvaluator.OutcomeFieldNotRecognized,
                    $"Tone '{criteria.MinimumTone}' is not recognised, so no minimum tone is applied."));
            }
        }

        var sort = criteria.Sort;
        if (!string.IsNullOrWhiteSpace(sort) && !OperatorWorklistEvaluator.Options.Sorts.Contains(sort, StringComparer.Ordinal))
        {
            notices.Add(new OperatorWorklistCompatibilityNoticeDto("sort", sort, OperatorWorklistEvaluator.OutcomeFieldNotRecognized,
                $"Sort '{sort}' is not recognised, so items are shown in priority order."));
            sort = OperatorWorklistEvaluator.SortPriority;
        }

        foreach (var (field, value) in criteria.Unrecognized ?? [])
        {
            notices.Add(new OperatorWorklistCompatibilityNoticeDto(field, value.GetRawText(), OperatorWorklistEvaluator.OutcomeFieldNotRecognized,
                $"Setting '{field}' is not supported by this host. It is kept with the worklist but not applied."));
        }

        return new OperatorWorklistDto(
            stored.WorklistId,
            stored.Name,
            stored.Description,
            new OperatorWorklistCriteriaDto(
                criteria.Kinds ?? [],
                tone,
                criteria.Workspaces ?? [],
                criteria.TextContains,
                criteria.MaxAgeHours,
                sort ?? OperatorWorklistEvaluator.SortPriority),
            stored.Revision,
            stored.SchemaVersion,
            IsBuiltIn: false,
            stored.CreatedAt,
            stored.UpdatedAt,
            notices);
    }

    private static string ResolveSnapshotPath(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "workstation", "operators");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "worklists.json");
    }
}

/// <summary>One retained worklist. <see cref="SchemaVersion"/> is the criteria schema it was saved under.</summary>
public sealed record StoredOperatorWorklist(
    string OperatorKey,
    string WorklistId,
    string Name,
    string? Description,
    StoredOperatorWorklistCriteria Criteria,
    long Revision,
    int SchemaVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Retained criteria. Enum-valued settings are kept as names, and unknown fields as extension data, so
/// a definition written by another host version loads intact and is reported rather than rejected.
/// </summary>
/// <remarks>A class with settable properties: System.Text.Json cannot bind extension data through init-only members.</remarks>
public sealed class StoredOperatorWorklistCriteria
{
    public IReadOnlyList<string>? Kinds { get; set; }

    public string? MinimumTone { get; set; }

    public IReadOnlyList<string>? Workspaces { get; set; }

    public string? TextContains { get; set; }

    public int? MaxAgeHours { get; set; }

    public string? Sort { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unrecognized { get; set; }
}

public sealed record OperatorWorklistSnapshot(int Version, IReadOnlyList<StoredOperatorWorklist> Worklists);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(OperatorWorklistSnapshot))]
internal sealed partial class OperatorWorklistJsonContext : JsonSerializerContext;
