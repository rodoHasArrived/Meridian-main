using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Strategies.Services;

/// <summary>
/// Saved portfolio watch conditions: named, revisable checks over the authorized cross-strategy exposure
/// whose only action is to flag the portfolio for investigation.
/// <para>
/// Authority: a <c>personal</c> condition is visible to and changed by its owner only (another caller is
/// told it does not exist). A <c>shared</c> condition is readable by every trade reader and changed only
/// with config authority. No condition carries order, sizing or risk-limit authority; definitions that ask
/// for any action other than flagging are refused.
/// </para>
/// <para>
/// Lifecycle: every change adds an immutable revision guarded by an expected revision; restore copies an
/// earlier revision forward; archive hides the condition and keeps its revisions and evaluations. Each
/// retained evaluation records the revision and threshold it used.
/// </para>
/// <para>
/// Compatibility: the file carries a schema version. A file from a newer schema is refused and left
/// untouched. Stored fields this host does not recognize are kept when it saves and reported as
/// compatibility notes; a stored condition that uses a retired metric is kept and reports not-evaluable.
/// </para>
/// </summary>
public sealed class PortfolioWatchConditionStore
{
    public const int SupportedSchemaVersion = 1;
    public const string Authority =
        "Watch conditions flag the portfolio for investigation only. They do not block, size or submit orders, "
        + "do not change governed risk limits, and measure only the accounts the evaluating user can read.";

    /// <summary>Retained evaluations kept per condition and evaluator; older ones are dropped first.</summary>
    public const int RetainedEvaluationsPerEvaluator = 20;

    private const int MaxReasonLength = 500;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PortfolioWatchConditionStore(string dataRoot, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _path = new RootedPathGuard(dataRoot).ResolvePath("portfolio-watch", "conditions.json");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Shared conditions plus the caller's own personal ones, archived ones excluded unless asked.</summary>
    public async Task<PortfolioWatchConditionCatalogDto> GetCatalogAsync(string actor, bool includeArchived = false, CancellationToken ct = default)
    {
        RequireActor(actor);
        var state = await ReadLockedAsync(ct).ConfigureAwait(false);
        var conditions = Visible(state, actor)
            .Where(condition => includeArchived || !condition.IsArchived)
            .OrderBy(static condition => condition.Visibility == PortfolioWatchVisibility.Personal ? 0 : 1)
            .ThenBy(static condition => condition.Revisions[^1].Definition.Name, StringComparer.OrdinalIgnoreCase)
            .Select(condition => Project(state, condition, actor))
            .ToArray();
        return new PortfolioWatchConditionCatalogDto(
            SupportedSchemaVersion,
            PortfolioWatchConditionEvaluator.Metrics,
            conditions,
            FileNotes(state),
            Authority);
    }

    public Task<PortfolioWatchConditionDto> CreateAsync(
        CreatePortfolioWatchConditionRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var visibility = RequireVisibility(request.Visibility);
        if (visibility == PortfolioWatchVisibility.Shared && !canEditShared)
            throw new PortfolioWatchConditionException("not_permitted",
                "Shared watch conditions need config authority. Save it as a personal condition instead.");
        var definition = PortfolioWatchConditionEvaluator.Normalize(request.Definition);
        var reason = RequireReason(request.Reason);
        return MutateAsync(actor, state =>
        {
            RequireUniqueName(state, actor, visibility, definition.Name, exceptId: null);
            var now = _clock();
            var id = UniqueId(state, definition.Name);
            var condition = new StoredCondition(id, visibility, actor.Trim(), IsArchived: false,
                [new StoredRevision(1, StoredDefinition.From(definition), actor.Trim(), now, reason, null)]);
            return (state with
            {
                Conditions = [.. state.Conditions, condition],
                Audit = [.. state.Audit, new StoredAudit(now, actor.Trim(), "Created", id, 1, reason)]
            }, id);
        }, ct);
    }

    public Task<PortfolioWatchConditionDto> ReviseAsync(
        string conditionId, RevisePortfolioWatchConditionRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var definition = PortfolioWatchConditionEvaluator.Normalize(request.Definition);
        var reason = RequireReason(request.Reason);
        return MutateAsync(actor, state =>
        {
            var condition = FindEditable(state, conditionId, actor, canEditShared, request.ExpectedRevision);
            var current = condition.Revisions[^1];
            if (current.Definition.ToDto() == definition)
                throw new PortfolioWatchConditionException("no_change", "These settings match the current revision.");
            RequireUniqueName(state, actor, condition.Visibility, definition.Name, condition.ConditionId);
            return AddRevision(state, condition, StoredDefinition.From(definition), actor, reason, restoredFrom: null, "Revised");
        }, ct);
    }

    /// <summary>
    /// Copies an earlier revision forward as a new revision. Nothing is evaluated by restoring; the
    /// restored definition must still be measurable by this host.
    /// </summary>
    public Task<PortfolioWatchConditionDto> RestoreAsync(
        string conditionId, RestorePortfolioWatchConditionRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = RequireReason(request.Reason);
        return MutateAsync(actor, state =>
        {
            var condition = FindEditable(state, conditionId, actor, canEditShared, request.ExpectedRevision);
            var target = condition.Revisions.FirstOrDefault(revision => revision.Revision == request.Revision)
                ?? throw new PortfolioWatchConditionException("unknown_revision", "Choose a revision this condition has.");
            PortfolioWatchConditionDefinitionDto restored;
            try
            {
                restored = PortfolioWatchConditionEvaluator.Normalize(target.Definition.ToDto());
            }
            catch (PortfolioWatchConditionException failure)
            {
                throw new PortfolioWatchConditionException("incompatible_revision",
                    $"Revision {request.Revision.ToString(CultureInfo.InvariantCulture)} cannot be restored on this host: {failure.Message}",
                    failure.Problems);
            }

            if (condition.Revisions[^1].Definition.ToDto() == restored)
                throw new PortfolioWatchConditionException("no_change", "The current revision already has these settings.");
            RequireUniqueName(state, actor, condition.Visibility, restored.Name, condition.ConditionId);
            return AddRevision(state, condition, StoredDefinition.From(restored), actor, reason, request.Revision, "Restored");
        }, ct);
    }

    public Task<PortfolioWatchConditionDto> ArchiveAsync(
        string conditionId, ArchivePortfolioWatchConditionRequest request, string actor, bool canEditShared, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = RequireReason(request.Reason);
        return MutateAsync(actor, state =>
        {
            var condition = FindEditable(state, conditionId, actor, canEditShared, request.ExpectedRevision);
            var now = _clock();
            var archived = condition with { IsArchived = true };
            return (state with
            {
                Conditions = state.Conditions.Select(item => item.ConditionId == condition.ConditionId ? archived : item).ToArray(),
                Audit = [.. state.Audit, new StoredAudit(now, actor.Trim(), "Archived", condition.ConditionId, condition.Revisions[^1].Revision, reason)]
            }, condition.ConditionId);
        }, ct);
    }

    /// <summary>
    /// Measures every active condition the caller can see against <paramref name="snapshot"/> (which the
    /// host builds from the caller's own authorized exposure) and retains one evaluation per condition.
    /// </summary>
    public async Task<IReadOnlyList<PortfolioWatchEvaluationDto>> EvaluateAsync(
        string actor, PortfolioWatchSnapshot snapshot, CancellationToken ct = default)
    {
        RequireActor(actor);
        ArgumentNullException.ThrowIfNull(snapshot);
        var evaluator = actor.Trim();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await ReadAsync(ct).ConfigureAwait(false);
            var results = new List<PortfolioWatchEvaluationDto>();
            foreach (var condition in Visible(state, evaluator).Where(static condition => !condition.IsArchived)
                         .OrderBy(static condition => condition.Revisions[^1].Definition.Name, StringComparer.OrdinalIgnoreCase))
            {
                var revision = condition.Revisions[^1];
                var measurement = PortfolioWatchConditionEvaluator.Measure(revision.Definition.ToDto(), snapshot);
                var previous = LastEvaluation(state, condition.ConditionId, evaluator);
                var unit = PortfolioWatchConditionEvaluator.FindMetric(revision.Definition.Metric)?.Unit ?? "unknown";
                results.Add(new PortfolioWatchEvaluationDto(
                    condition.ConditionId,
                    revision.Revision,
                    measurement.State,
                    measurement.ObservedValue,
                    revision.Definition.Threshold,
                    unit,
                    measurement.Explanation,
                    previous?.State,
                    previous is not null && previous.State != measurement.State,
                    evaluator,
                    snapshot.AsOf));
            }

            if (results.Count == 0)
                return results;

            var retained = state.Evaluations.Concat(results)
                .GroupBy(static evaluation => (evaluation.ConditionId, evaluation.EvaluatedBy))
                .SelectMany(static group => group.OrderBy(static evaluation => evaluation.EvaluatedAtUtc).TakeLast(RetainedEvaluationsPerEvaluator))
                .ToArray();
            await WriteAsync(state with { Evaluations = retained }, ct).ConfigureAwait(false);
            return results;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The caller's retained evaluations of one condition, newest first.</summary>
    public async Task<IReadOnlyList<PortfolioWatchEvaluationDto>> GetEvaluationHistoryAsync(
        string conditionId, string actor, CancellationToken ct = default)
    {
        RequireActor(actor);
        var state = await ReadLockedAsync(ct).ConfigureAwait(false);
        var condition = FindVisible(state, conditionId, actor);
        return state.Evaluations
            .Where(evaluation => evaluation.ConditionId == condition.ConditionId
                && string.Equals(evaluation.EvaluatedBy, actor.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static evaluation => evaluation.EvaluatedAtUtc)
            .ToArray();
    }

    /// <summary>Audit entries, newest first, for review screens and tests.</summary>
    public async Task<IReadOnlyList<(DateTimeOffset AtUtc, string Actor, string Action, string ConditionId, int Revision, string Reason)>> GetAuditAsync(
        CancellationToken ct = default)
    {
        var state = await ReadLockedAsync(ct).ConfigureAwait(false);
        return state.Audit.Reverse()
            .Select(static entry => (entry.AtUtc, entry.Actor, entry.Action, entry.ConditionId, entry.Revision, entry.Reason))
            .ToArray();
    }

    private (StoredState State, string ConditionId) AddRevision(
        StoredState state, StoredCondition condition, StoredDefinition definition, string actor, string reason, int? restoredFrom, string action)
    {
        var now = _clock();
        var number = condition.Revisions[^1].Revision + 1;
        var updated = condition with
        {
            Revisions = [.. condition.Revisions, new StoredRevision(number, definition, actor.Trim(), now, reason, restoredFrom)]
        };
        return (state with
        {
            Conditions = state.Conditions.Select(item => item.ConditionId == condition.ConditionId ? updated : item).ToArray(),
            Audit = [.. state.Audit, new StoredAudit(now, actor.Trim(), action, condition.ConditionId, number, reason)]
        }, condition.ConditionId);
    }

    private async Task<PortfolioWatchConditionDto> MutateAsync(
        string actor, Func<StoredState, (StoredState State, string ConditionId)> change, CancellationToken ct)
    {
        RequireActor(actor);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (next, conditionId) = change(await ReadAsync(ct).ConfigureAwait(false));
            await WriteAsync(next, ct).ConfigureAwait(false);
            return Project(next, next.Conditions.Single(condition => condition.ConditionId == conditionId), actor);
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
            return new StoredState(SupportedSchemaVersion, [], [], []);
        await using var stream = File.OpenRead(_path);
        var state = await JsonSerializer.DeserializeAsync<StoredState>(stream, JsonOptions, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The portfolio watch condition file is empty.");
        if (state.SchemaVersion > SupportedSchemaVersion)
            throw new PortfolioWatchConditionException("unsupported_schema",
                $"Watch conditions were saved by a newer Meridian (schema {state.SchemaVersion.ToString(CultureInfo.InvariantCulture)}); "
                + $"this host reads schema {SupportedSchemaVersion.ToString(CultureInfo.InvariantCulture)} and will not read or overwrite them.");
        return state with
        {
            Conditions = state.Conditions ?? [],
            Evaluations = state.Evaluations ?? [],
            Audit = state.Audit ?? []
        };
    }

    private Task WriteAsync(StoredState state, CancellationToken ct) =>
        AtomicFileWriter.WriteAsync(_path, JsonSerializer.Serialize(state with { SchemaVersion = SupportedSchemaVersion }, JsonOptions), ct);

    private static IEnumerable<StoredCondition> Visible(StoredState state, string actor) =>
        state.Conditions.Where(condition => condition.Visibility == PortfolioWatchVisibility.Shared
            || string.Equals(condition.Owner, actor.Trim(), StringComparison.OrdinalIgnoreCase));

    private static StoredCondition FindVisible(StoredState state, string conditionId, string actor) =>
        Visible(state, actor).FirstOrDefault(condition => string.Equals(condition.ConditionId, conditionId?.Trim(), StringComparison.Ordinal))
        ?? throw new PortfolioWatchConditionException("unknown_condition", "Choose a watch condition you can see.");

    private static StoredCondition FindEditable(
        StoredState state, string conditionId, string actor, bool canEditShared, int expectedRevision)
    {
        var condition = FindVisible(state, conditionId, actor);
        if (condition.Visibility == PortfolioWatchVisibility.Shared && !canEditShared)
            throw new PortfolioWatchConditionException("not_permitted", "Shared watch conditions change only with config authority.");
        if (condition.IsArchived)
            throw new PortfolioWatchConditionException("archived", "This condition is archived; create a new one instead.");
        var current = condition.Revisions[^1].Revision;
        if (expectedRevision != current)
            throw new PortfolioWatchConditionException("stale_revision",
                $"This condition changed to revision {current.ToString(CultureInfo.InvariantCulture)}; reload before editing.");
        return condition;
    }

    private static void RequireUniqueName(StoredState state, string actor, string visibility, string name, string? exceptId)
    {
        var clash = state.Conditions.Any(condition => !condition.IsArchived
            && condition.ConditionId != exceptId
            && condition.Visibility == visibility
            && (visibility == PortfolioWatchVisibility.Shared || string.Equals(condition.Owner, actor.Trim(), StringComparison.OrdinalIgnoreCase))
            && string.Equals(condition.Revisions[^1].Definition.Name, name, StringComparison.OrdinalIgnoreCase));
        if (clash)
            throw new PortfolioWatchConditionException("duplicate_name", "A watch condition with this name already exists.");
    }

    private static PortfolioWatchEvaluationDto? LastEvaluation(StoredState state, string conditionId, string actor) =>
        state.Evaluations
            .Where(evaluation => evaluation.ConditionId == conditionId
                && string.Equals(evaluation.EvaluatedBy, actor.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(static evaluation => evaluation.EvaluatedAtUtc)
            .LastOrDefault();

    private static PortfolioWatchConditionDto Project(StoredState state, StoredCondition condition, string actor)
    {
        var notes = new List<string>();
        if (condition.Extra is { Count: > 0 })
            notes.Add($"Kept unrecognized condition settings: {string.Join(", ", condition.Extra.Keys.Order(StringComparer.Ordinal))}.");
        foreach (var revision in condition.Revisions)
        {
            if (revision.Definition.Extra is { Count: > 0 })
                notes.Add($"Revision {revision.Revision.ToString(CultureInfo.InvariantCulture)} has settings this host no longer uses, kept as recorded: "
                    + $"{string.Join(", ", revision.Definition.Extra.Keys.Order(StringComparer.Ordinal))}.");
        }

        notes.AddRange(PortfolioWatchConditionEvaluator.UnsupportedParts(condition.Revisions[^1].Definition.ToDto()));
        var history = condition.Revisions
            .Select(static revision => new PortfolioWatchConditionRevisionDto(
                revision.Revision, revision.Definition.ToDto(), revision.ChangedBy, revision.ChangedAtUtc, revision.Reason, revision.RestoredFromRevision))
            .ToArray();
        return new PortfolioWatchConditionDto(
            condition.ConditionId,
            condition.Visibility,
            condition.Owner,
            condition.IsArchived,
            history[^1],
            history.Reverse().ToArray(),
            LastEvaluation(state, condition.ConditionId, actor),
            notes);
    }

    private static IReadOnlyList<string> FileNotes(StoredState state) =>
        state.Extra is { Count: > 0 }
            ? [$"Kept unrecognized store settings: {string.Join(", ", state.Extra.Keys.Order(StringComparer.Ordinal))}."]
            : [];

    private static void RequireActor(string actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new PortfolioWatchConditionException("actor_required", "An authenticated user is required for watch conditions.");
    }

    private static string RequireVisibility(string? visibility) => visibility?.Trim().ToLowerInvariant() switch
    {
        PortfolioWatchVisibility.Personal => PortfolioWatchVisibility.Personal,
        PortfolioWatchVisibility.Shared => PortfolioWatchVisibility.Shared,
        _ => throw new PortfolioWatchConditionException("invalid_visibility", "Choose personal or shared.")
    };

    private static string RequireReason(string? reason)
    {
        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new PortfolioWatchConditionException("reason_required", "Say why this change is being made.");
        if (trimmed.Length > MaxReasonLength)
            throw new PortfolioWatchConditionException("reason_too_long", $"Keep the reason to {MaxReasonLength} characters.");
        return trimmed;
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
            baseId = "watch";
        if (baseId.Length > 48)
            baseId = baseId[..48].TrimEnd('-');
        var id = baseId;
        for (var suffix = 2; state.Conditions.Any(condition => condition.ConditionId == id); suffix++)
            id = baseId + "-" + suffix.ToString(CultureInfo.InvariantCulture);
        return id;
    }

    private sealed record StoredState(
        int SchemaVersion,
        IReadOnlyList<StoredCondition> Conditions,
        IReadOnlyList<PortfolioWatchEvaluationDto> Evaluations,
        IReadOnlyList<StoredAudit> Audit)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private sealed record StoredCondition(
        string ConditionId,
        string Visibility,
        string Owner,
        bool IsArchived,
        IReadOnlyList<StoredRevision> Revisions)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private sealed record StoredRevision(
        int Revision,
        StoredDefinition Definition,
        string ChangedBy,
        DateTimeOffset ChangedAtUtc,
        string Reason,
        int? RestoredFromRevision);

    /// <summary>A definition as written; fields from other schema revisions survive a save.</summary>
    private sealed record StoredDefinition(
        string Name,
        string Metric,
        string Comparator,
        decimal Threshold,
        string? Symbol,
        string? Action,
        string? Note)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; init; }

        public static StoredDefinition From(PortfolioWatchConditionDefinitionDto definition) => new(
            definition.Name, definition.Metric, definition.Comparator, definition.Threshold, definition.Symbol, definition.Action, definition.Note);

        public PortfolioWatchConditionDefinitionDto ToDto() => new(Name, Metric, Comparator, Threshold, Symbol, Action, Note);
    }

    private sealed record StoredAudit(
        DateTimeOffset AtUtc,
        string Actor,
        string Action,
        string ConditionId,
        int Revision,
        string Reason);
}
