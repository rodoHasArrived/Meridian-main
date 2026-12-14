using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Strategies.Services;

/// <summary>A classification request the store refuses; <see cref="Code"/> is stable for clients.</summary>
public sealed class AnalyticalClassificationException(string code, string message, IReadOnlyList<string>? problems = null)
    : InvalidOperationException(message)
{
    public string Code { get; } = code;

    public IReadOnlyList<string> Problems { get; } = problems ?? [];
}

/// <summary>The validated content of one classification revision.</summary>
public sealed record AnalyticalClassificationContent(
    string Name,
    string? Description,
    IReadOnlyList<string> Buckets,
    IReadOnlyList<AnalyticalClassificationAssignmentDto> Assignments);

/// <summary>
/// User-defined analytical classifications (portfolio sleeves, research themes, issuer groups).
/// Every change adds an immutable revision guarded by an expected revision; restoring copies an
/// earlier revision forward. A classification only groups exposure the caller can already read —
/// it carries no field that reaches accounting, valuation, risk limits or restrictions.
/// <para>
/// The file carries a schema version. A file written by a newer schema is refused rather than
/// rewritten, and stored fields this host does not recognize are kept and reported, never dropped.
/// </para>
/// </summary>
public sealed class AnalyticalClassificationStore
{
    public const int SupportedSchemaVersion = 1;
    public const int MaxBuckets = 50;
    public const int MaxAssignments = 5000;
    public const string UnclassifiedBucket = "Unclassified";
    public const string Basis =
        "Groups the cross-strategy exposure you are authorized to read, valued as in portfolio exposure "
        + "(each run's position at its own cost basis and contract multiplier). A classification never "
        + "changes instrument identity, asset class, accounting treatment, valuation, risk limits, "
        + "collateral eligibility or restrictions.";

    /// <summary>
    /// Names that read as an authoritative Meridian classification. A personal grouping with one of
    /// these names could be mistaken for the governed value, so it is refused.
    /// </summary>
    public static readonly IReadOnlyList<string> ReservedNames =
    [
        "Asset class",
        "Accounting classification",
        "Accounting treatment",
        "Instrument type",
        "Security type",
        "Issuer",
        "Collateral eligibility",
        "Restricted list",
        "Restrictions"
    ];

    private const int MaxNameLength = 80;
    private const int MaxDescriptionLength = 500;
    private const int MaxBucketLength = 40;
    private const int MaxSymbolLength = 32;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AnalyticalClassificationStore(string dataRoot, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _path = new RootedPathGuard(dataRoot).ResolvePath("portfolio-classifications", "classifications.json");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Shared classifications plus the caller's own personal ones, archived ones excluded.</summary>
    public async Task<AnalyticalClassificationCatalogDto> GetCatalogAsync(
        string actor, bool canEditShared, CancellationToken ct = default)
    {
        var state = await ReadLockedAsync(ct).ConfigureAwait(false);
        var schemes = state.Schemes
            .Where(scheme => !scheme.Archived && IsVisible(scheme, actor))
            .OrderBy(static scheme => scheme.Scope == AnalyticalClassificationScopes.Personal ? 0 : 1)
            .ThenBy(static scheme => scheme.Revisions[^1].Name, StringComparer.OrdinalIgnoreCase)
            .Select(scheme => Project(scheme, actor, canEditShared))
            .ToArray();
        return new AnalyticalClassificationCatalogDto(
            schemes, MaxBuckets, MaxAssignments, UnclassifiedBucket, ReservedNames, Basis);
    }

    /// <summary>One visible classification; an invisible one is reported as unknown.</summary>
    public async Task<AnalyticalClassificationSchemeDto> GetAsync(
        string schemeId, string actor, bool canEditShared, CancellationToken ct = default)
    {
        var state = await ReadLockedAsync(ct).ConfigureAwait(false);
        return Project(FindVisible(state, schemeId, actor), actor, canEditShared);
    }

    public Task<AnalyticalClassificationSchemeDto> CreateAsync(
        CreateAnalyticalClassificationRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = RequireScope(request.Scope);
        if (scope == AnalyticalClassificationScopes.Shared && !canEditShared)
            throw new AnalyticalClassificationException("not_permitted",
                "Shared classifications need config authority. Save it as a personal classification instead.");
        var content = Validate(request.Name, request.Description, request.Buckets, request.Assignments);
        return MutateAsync(actor, canEditShared, state =>
        {
            RequireUniqueName(state, content.Name, scope, actor, exceptSchemeId: null);
            var now = _clock();
            var id = UniqueId(state, content.Name);
            var scheme = new StoredScheme(id, scope, actor, Archived: false, [ToRevision(content, 1, actor, now, "Created", null)]);
            return (state with
            {
                Schemes = [.. state.Schemes, scheme],
                Audit = [.. state.Audit, new StoredAudit(now, actor, "Created", id, 1)]
            }, id);
        }, ct);
    }

    public Task<AnalyticalClassificationSchemeDto> UpdateAsync(
        string schemeId, UpdateAnalyticalClassificationRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var content = Validate(request.Name, request.Description, request.Buckets, request.Assignments);
        return MutateAsync(actor, canEditShared, state =>
        {
            var scheme = FindEditable(state, schemeId, actor, canEditShared);
            var current = RequireExpected(scheme, request.ExpectedRevision);
            if (SameContent(current, content))
                throw new AnalyticalClassificationException("no_change", "This matches the current revision.");
            RequireUniqueName(state, content.Name, scheme.Scope, scheme.Owner, scheme.SchemeId);
            var now = _clock();
            var revision = ToRevision(content, current.Revision + 1, actor, now, "Revised", null);
            return Replace(state, scheme with { Revisions = [.. scheme.Revisions, revision] },
                new StoredAudit(now, actor, "Revised", scheme.SchemeId, revision.Revision));
        }, ct);
    }

    public Task<AnalyticalClassificationSchemeDto> RestoreAsync(
        string schemeId, RestoreAnalyticalClassificationRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateAsync(actor, canEditShared, state =>
        {
            var scheme = FindEditable(state, schemeId, actor, canEditShared);
            var current = RequireExpected(scheme, request.ExpectedRevision);
            var source = scheme.Revisions.FirstOrDefault(revision => revision.Revision == request.FromRevision)
                ?? throw new AnalyticalClassificationException("unknown_revision", $"Revision {request.FromRevision} does not exist.");
            var content = new AnalyticalClassificationContent(source.Name, source.Description, source.Buckets, source.Assignments);
            if (SameContent(current, content))
                throw new AnalyticalClassificationException("no_change", "The current revision already matches that revision.");
            RequireUniqueName(state, content.Name, scheme.Scope, scheme.Owner, scheme.SchemeId);
            var now = _clock();
            var revision = ToRevision(content, current.Revision + 1, actor, now, "Restored", source.Revision);
            return Replace(state, scheme with { Revisions = [.. scheme.Revisions, revision] },
                new StoredAudit(now, actor, "Restored", scheme.SchemeId, revision.Revision));
        }, ct);
    }

    public Task<AnalyticalClassificationSchemeDto> ArchiveAsync(
        string schemeId, ArchiveAnalyticalClassificationRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateAsync(actor, canEditShared, state =>
        {
            var scheme = FindEditable(state, schemeId, actor, canEditShared);
            var current = RequireExpected(scheme, request.ExpectedRevision);
            return Replace(state, scheme with { Archived = true },
                new StoredAudit(_clock(), actor, "Archived", scheme.SchemeId, current.Revision));
        }, ct);
    }

    /// <summary>Audit entries, newest first.</summary>
    public async Task<IReadOnlyList<(DateTimeOffset AtUtc, string Actor, string Action, string SchemeId, int Revision)>> GetAuditAsync(
        CancellationToken ct = default)
    {
        var state = await ReadLockedAsync(ct).ConfigureAwait(false);
        return state.Audit.Reverse()
            .Select(static entry => (entry.AtUtc, entry.Actor, entry.Action, entry.SchemeId, entry.Revision))
            .ToArray();
    }

    /// <summary>
    /// Validates and canonicalizes proposed content: trims, upper-cases symbols, matches bucket
    /// spelling, orders assignments, and reports every problem at once.
    /// </summary>
    public static AnalyticalClassificationContent Validate(
        string? name,
        string? description,
        IReadOnlyList<string>? buckets,
        IReadOnlyList<AnalyticalClassificationAssignmentDto>? assignments)
    {
        var problems = new List<string>();
        var trimmedName = name?.Trim() ?? string.Empty;
        if (trimmedName.Length == 0)
            problems.Add("Name the classification.");
        else if (trimmedName.Length > MaxNameLength)
            problems.Add($"Keep the name to {MaxNameLength} characters.");
        else if (ReservedNames.Any(reserved => NameKey(reserved) == NameKey(trimmedName)))
            problems.Add($"\"{trimmedName}\" reads as an authoritative Meridian classification. Choose a name that shows it is your own grouping.");

        var trimmedDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (trimmedDescription is { Length: > MaxDescriptionLength })
            problems.Add($"Keep the description to {MaxDescriptionLength} characters.");

        var canonicalBuckets = new List<string>();
        foreach (var raw in buckets ?? [])
        {
            var bucket = raw?.Trim() ?? string.Empty;
            if (bucket.Length == 0)
                problems.Add("Bucket names cannot be blank.");
            else if (bucket.Length > MaxBucketLength)
                problems.Add($"Keep bucket \"{bucket[..MaxBucketLength]}…\" to {MaxBucketLength} characters.");
            else if (string.Equals(bucket, UnclassifiedBucket, StringComparison.OrdinalIgnoreCase))
                problems.Add($"\"{UnclassifiedBucket}\" is where unassigned symbols go; it cannot be a bucket.");
            else if (canonicalBuckets.Contains(bucket, StringComparer.OrdinalIgnoreCase))
                problems.Add($"Bucket \"{bucket}\" is listed more than once.");
            else
                canonicalBuckets.Add(bucket);
        }

        if ((buckets?.Count ?? 0) == 0)
            problems.Add("Add at least one bucket.");
        if (canonicalBuckets.Count > MaxBuckets)
            problems.Add($"Use at most {MaxBuckets} buckets.");

        var bySymbol = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var assignment in assignments ?? [])
        {
            var symbol = assignment?.Symbol?.Trim().ToUpperInvariant() ?? string.Empty;
            var bucketText = assignment?.Bucket?.Trim() ?? string.Empty;
            if (symbol.Length == 0)
            {
                problems.Add("Every assignment needs a symbol.");
                continue;
            }

            if (symbol.Length > MaxSymbolLength || !symbol.All(IsSymbolCharacter))
            {
                problems.Add($"\"{symbol}\" is not a symbol Meridian can match: use letters, digits and . - / _ : only.");
                continue;
            }

            var bucket = canonicalBuckets.FirstOrDefault(candidate =>
                string.Equals(candidate, bucketText, StringComparison.OrdinalIgnoreCase));
            if (bucket is null)
            {
                problems.Add($"{symbol} is assigned to \"{bucketText}\", which is not one of the buckets.");
                continue;
            }

            if (bySymbol.TryGetValue(symbol, out var existing) && !string.Equals(existing, bucket, StringComparison.Ordinal))
            {
                problems.Add($"{symbol} is assigned to both \"{existing}\" and \"{bucket}\"; a symbol sits in one bucket.");
                continue;
            }

            bySymbol[symbol] = bucket;
        }

        if (bySymbol.Count > MaxAssignments)
            problems.Add($"Assign at most {MaxAssignments} symbols.");

        if (problems.Count > 0)
            throw new AnalyticalClassificationException("invalid_classification",
                "The classification was not saved: " + string.Join(" ", problems), problems.Distinct().ToArray());

        return new AnalyticalClassificationContent(
            trimmedName,
            trimmedDescription,
            canonicalBuckets,
            bySymbol.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new AnalyticalClassificationAssignmentDto(pair.Key, pair.Value))
                .ToArray());
    }

    private static bool IsSymbolCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '/' or '_' or ':';

    private static string NameKey(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string RequireScope(string? scope)
    {
        var trimmed = scope?.Trim().ToLowerInvariant();
        return trimmed switch
        {
            AnalyticalClassificationScopes.Personal => AnalyticalClassificationScopes.Personal,
            AnalyticalClassificationScopes.Shared => AnalyticalClassificationScopes.Shared,
            _ => throw new AnalyticalClassificationException("invalid_scope", "Choose personal or shared.")
        };
    }

    private static bool IsVisible(StoredScheme scheme, string actor) =>
        scheme.Scope == AnalyticalClassificationScopes.Shared
        || string.Equals(scheme.Owner, actor, StringComparison.OrdinalIgnoreCase);

    private static bool CanEdit(StoredScheme scheme, string actor, bool canEditShared) =>
        scheme.Scope == AnalyticalClassificationScopes.Shared
            ? canEditShared
            : string.Equals(scheme.Owner, actor, StringComparison.OrdinalIgnoreCase);

    private static StoredScheme FindVisible(StoredState state, string? schemeId, string actor) =>
        state.Schemes.FirstOrDefault(scheme =>
            !scheme.Archived
            && string.Equals(scheme.SchemeId, schemeId?.Trim(), StringComparison.Ordinal)
            && IsVisible(scheme, actor))
        ?? throw new AnalyticalClassificationException("unknown_classification", "Choose an existing classification.");

    private static StoredScheme FindEditable(StoredState state, string? schemeId, string actor, bool canEditShared)
    {
        var scheme = FindVisible(state, schemeId, actor);
        if (!CanEdit(scheme, actor, canEditShared))
            throw new AnalyticalClassificationException("not_permitted",
                "Shared classifications need config authority to change.");
        return scheme;
    }

    private static AnalyticalClassificationRevisionDto RequireExpected(StoredScheme scheme, int expectedRevision)
    {
        var current = scheme.Revisions[^1];
        if (expectedRevision != current.Revision)
            throw new AnalyticalClassificationException("stale_revision",
                $"This classification changed to revision {current.Revision}; reload before editing.");
        return current;
    }

    private static void RequireUniqueName(StoredState state, string name, string scope, string owner, string? exceptSchemeId)
    {
        var clash = state.Schemes.Any(scheme =>
            !scheme.Archived
            && scheme.SchemeId != exceptSchemeId
            && scheme.Scope == scope
            && (scope == AnalyticalClassificationScopes.Shared || string.Equals(scheme.Owner, owner, StringComparison.OrdinalIgnoreCase))
            && string.Equals(scheme.Revisions[^1].Name, name, StringComparison.OrdinalIgnoreCase));
        if (clash)
            throw new AnalyticalClassificationException("duplicate_name", "A classification with this name already exists.");
    }

    private static bool SameContent(AnalyticalClassificationRevisionDto current, AnalyticalClassificationContent content) =>
        current.Name == content.Name
        && current.Description == content.Description
        && current.Buckets.SequenceEqual(content.Buckets, StringComparer.Ordinal)
        && current.Assignments.SequenceEqual(content.Assignments);

    private static AnalyticalClassificationRevisionDto ToRevision(
        AnalyticalClassificationContent content, int revision, string actor, DateTimeOffset at, string change, int? restoredFrom) =>
        new(revision, content.Name, content.Description, content.Buckets, content.Assignments, actor, at, change, restoredFrom);

    private static (StoredState State, string SchemeId) Replace(StoredState state, StoredScheme updated, StoredAudit audit) =>
        (state with
        {
            Schemes = state.Schemes.Select(item => item.SchemeId == updated.SchemeId ? updated : item).ToArray(),
            Audit = [.. state.Audit, audit]
        }, updated.SchemeId);

    private static AnalyticalClassificationSchemeDto Project(StoredScheme scheme, string actor, bool canEditShared) => new(
        scheme.SchemeId,
        scheme.Scope,
        scheme.Owner,
        CanEdit(scheme, actor, canEditShared),
        scheme.Revisions[^1],
        scheme.Revisions.Reverse().ToArray(),
        (scheme.Unrecognized?.Keys ?? Enumerable.Empty<string>())
            .Order(StringComparer.Ordinal)
            .Select(static field => $"Stored field \"{field}\" is not used by this version of Meridian. It is kept unchanged and has no effect.")
            .ToArray());

    private async Task<AnalyticalClassificationSchemeDto> MutateAsync(
        string actor,
        bool canEditShared,
        Func<StoredState, (StoredState State, string SchemeId)> change,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new AnalyticalClassificationException("actor_required", "An authenticated actor is required to change classifications.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (next, schemeId) = change(await ReadAsync(ct).ConfigureAwait(false));
            await AtomicFileWriter.WriteAsync(_path, JsonSerializer.Serialize(next, JsonOptions), ct).ConfigureAwait(false);
            var saved = next.Schemes.Single(scheme => scheme.SchemeId == schemeId);
            return Project(saved, actor, canEditShared);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoredState> ReadLockedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoredState> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(_path))
            return new StoredState(SupportedSchemaVersion, [], []);
        await using var stream = File.OpenRead(_path);
        var state = await JsonSerializer.DeserializeAsync<StoredState>(stream, JsonOptions, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The analytical classification file is empty.");
        if (state.SchemaVersion > SupportedSchemaVersion)
            throw new AnalyticalClassificationException("unsupported_schema",
                $"Classifications were saved by a newer Meridian (schema {state.SchemaVersion}); this host reads schema "
                + $"{SupportedSchemaVersion.ToString(CultureInfo.InvariantCulture)} and will not read or overwrite them.");
        return state with
        {
            SchemaVersion = SupportedSchemaVersion,
            Schemes = state.Schemes ?? [],
            Audit = state.Audit ?? []
        };
    }

    private static string UniqueId(StoredState state, string name)
    {
        var slug = new StringBuilder();
        foreach (var character in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character))
                slug.Append(character);
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }

        var baseId = slug.ToString().Trim('-');
        if (baseId.Length == 0)
            baseId = "classification";
        var id = baseId;
        for (var suffix = 2; state.Schemes.Any(scheme => scheme.SchemeId == id); suffix++)
            id = baseId + "-" + suffix.ToString(CultureInfo.InvariantCulture);
        return id;
    }

    private sealed record StoredState(
        int SchemaVersion,
        IReadOnlyList<StoredScheme> Schemes,
        IReadOnlyList<StoredAudit> Audit)
    {
        /// <summary>Top-level fields from another format, written back unchanged.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unrecognized { get; init; }
    }

    private sealed record StoredScheme(
        string SchemeId,
        string Scope,
        string Owner,
        bool Archived,
        IReadOnlyList<AnalyticalClassificationRevisionDto> Revisions)
    {
        /// <summary>Scheme fields from another format, kept on save and reported to readers.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unrecognized { get; init; }
    }

    private sealed record StoredAudit(
        DateTimeOffset AtUtc,
        string Actor,
        string Action,
        string SchemeId,
        int Revision);
}
