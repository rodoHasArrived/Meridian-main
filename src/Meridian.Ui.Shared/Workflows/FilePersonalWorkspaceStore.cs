using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>
/// The signed-in operator's personal workspace items (saved layouts and unsaved strategy drafts), exchanged between their
/// devices by revision rather than by device clock.
/// </summary>
public interface IPersonalWorkspaceStore
{
    /// <summary>Items whose revision is above <paramref name="since"/>, tombstones included.</summary>
    Task<PersonalWorkspaceSnapshotDto> ListAsync(string operatorKey, long since, CancellationToken ct = default);

    /// <summary>
    /// A stable, non-reversible fingerprint of the operator's workspace on this installation, so a
    /// browser can tell that a different operator signed in before it exchanges anything.
    /// </summary>
    static string OperatorWorkspaceFingerprint(string installationId, string operatorKey)
    {
        return "op-" + Sha256Digest.ComputeUtf8($"meridian-operator-workspace\0{installationId}\0{operatorKey}")[..24];
    }

    /// <summary>Applies one revision-checked, idempotent change. Throws <see cref="ArgumentException"/> for an invalid request.</summary>
    Task<PersonalWorkspaceChangeResultDto> ApplyAsync(
        string operatorKey,
        string itemId,
        PersonalWorkspaceChangeRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// JSON-backed personal workspace store under <c>{dataRoot}/workstation/operators/workspace.json</c>.
///
/// <para><b>Authority.</b> The host is the single ordering authority for an operator's personal
/// workspace: it assigns a per-operator revision that strictly increases on every accepted change,
/// and clients order only by that revision, never by their own clocks. Personal workspace items are
/// presentation and analytical context, never financial records, so restoring one never repeats an
/// action.</para>
///
/// <para><b>Concurrency.</b> A change names the revision it edited. If the item has moved on and the
/// content differs, the change is refused as a <see cref="PersonalWorkspaceChangeOutcomes.Conflict"/>
/// and nothing is overwritten: the current item is returned so the client can keep both versions.
/// There is no last-write-wins.</para>
///
/// <para><b>Idempotency.</b> Each change carries a client change id. A retry after a lost
/// acknowledgment returns the recorded outcome as
/// <see cref="PersonalWorkspaceChangeOutcomes.AlreadyApplied"/> instead of applying twice; a change
/// whose content already matches the stored item converges the same way, which also covers a change
/// id that aged out of the bounded change log.</para>
///
/// <para><b>Isolation.</b> A change addressed to a different installation is refused, so a client
/// bound to one installation cannot silently write its workspace into another (for example a copied
/// research environment).</para>
///
/// <para><b>Deletions.</b> Deleting leaves a tombstone so other devices learn of it. The oldest
/// tombstones are pruned past a bound; a client whose watermark predates the pruned range receives a
/// full snapshot (<see cref="PersonalWorkspaceSnapshotDto.Since"/> = 0) and reconciles against it.</para>
/// </summary>
public sealed partial class FilePersonalWorkspaceStore
    : JsonFileSnapshotStore<PersonalWorkspaceStoreSnapshot>, IPersonalWorkspaceStore
{
    private const int SnapshotVersion = 1;
    public const int MaxLiveItemsPerOperator = 200;
    public const int MaxTombstonesPerOperator = 500;
    public const int MaxRecordedChangesPerOperator = 1000;
    public const int MaxNameLength = 80;
    public const int MaxContentLength = 16384;

    /// <summary>A strategy definition is larger than a layout, so drafts get more room each and fewer of them.</summary>
    public const int MaxStrategyDraftContentLength = 131072;
    public const int MaxLiveStrategyDraftsPerOperator = 20;

    private static readonly HashSet<string> Kinds = new(PersonalWorkspaceItemKinds.All, StringComparer.Ordinal);

    private readonly IInstallationIdentityProvider _identity;
    private readonly ILogger<FilePersonalWorkspaceStore> _logger;
    private readonly TimeProvider _timeProvider;

    public FilePersonalWorkspaceStore(
        string dataRoot,
        IInstallationIdentityProvider identity,
        ILogger<FilePersonalWorkspaceStore> logger,
        TimeProvider? timeProvider = null)
        : base(ResolveSnapshotPath(dataRoot), PersonalWorkspaceJsonContext.Default.PersonalWorkspaceStoreSnapshot)
    {
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<PersonalWorkspaceSnapshotDto> ListAsync(string operatorKey, long since, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        var installationId = (await _identity.GetAsync(ct).ConfigureAwait(false)).InstallationId;
        var effectiveSince = Math.Max(0, since);
        var fingerprint = IPersonalWorkspaceStore.OperatorWorkspaceFingerprint(installationId, operatorKey);

        return await ReadSnapshotAsync(
                snapshot =>
                {
                    var record = Find(snapshot, operatorKey);
                    if (record is null)
                    {
                        return new PersonalWorkspaceSnapshotDto(installationId, effectiveSince, 0, [], fingerprint);
                    }

                    // A watermark older than the pruned tombstones cannot learn every deletion
                    // incrementally: answer with the full set and say so with Since = 0.
                    var full = effectiveSince > 0 && effectiveSince < record.PrunedThrough;
                    var floor = full ? 0 : effectiveSince;
                    var items = record.Items
                        .Where(item => item.Revision > floor && !(full && item.Deleted))
                        .OrderBy(item => item.Revision)
                        .ToArray();
                    return new PersonalWorkspaceSnapshotDto(installationId, floor, record.Revision, items, fingerprint);
                },
                ct)
            .ConfigureAwait(false);
    }

    public async Task<PersonalWorkspaceChangeResultDto> ApplyAsync(
        string operatorKey,
        string itemId,
        PersonalWorkspaceChangeRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentNullException.ThrowIfNull(request);
        var change = Validate(itemId, request);
        var installationId = (await _identity.GetAsync(ct).ConfigureAwait(false)).InstallationId;

        if (!string.Equals(change.ExpectedInstallationId, installationId, StringComparison.Ordinal))
        {
            // Read-only answer: the client is bound to another installation.
            var watermark = await ReadSnapshotAsync(snapshot => Find(snapshot, operatorKey)?.Revision ?? 0, ct).ConfigureAwait(false);
            return new PersonalWorkspaceChangeResultDto(PersonalWorkspaceChangeOutcomes.WrongInstallation, change.ChangeId, null, watermark);
        }

        if (!string.IsNullOrEmpty(request.ExpectedOperatorFingerprint)
            && !string.Equals(
                request.ExpectedOperatorFingerprint,
                IPersonalWorkspaceStore.OperatorWorkspaceFingerprint(installationId, operatorKey),
                StringComparison.Ordinal))
        {
            // Another operator signed in while the client was sending. Their revision is not the caller's business.
            return new PersonalWorkspaceChangeResultDto(PersonalWorkspaceChangeOutcomes.WrongOperator, change.ChangeId, null, 0);
        }

        var decision = await UpdateSnapshotAsync<(PersonalWorkspaceChangeResultDto Result, bool Changed)>(
                (snapshot, _) => Task.FromResult(Decide(snapshot, operatorKey, change)),
                beforeWrite: null,
                afterWrite: null,
                shouldWrite: outcome => outcome.Changed,
                ct)
            .ConfigureAwait(false);
        return decision.Result;
    }

    private (PersonalWorkspaceStoreSnapshot Snapshot, (PersonalWorkspaceChangeResultDto Result, bool Changed) Decision) Decide(
        PersonalWorkspaceStoreSnapshot snapshot,
        string operatorKey,
        ValidatedChange change)
    {
        var record = Find(snapshot, operatorKey) ?? new PersonalWorkspaceOperatorRecord(operatorKey, 0, 0, [], []);
        var current = record.Items.FirstOrDefault(item => string.Equals(item.ItemId, change.ItemId, StringComparison.Ordinal));

        PersonalWorkspaceChangeResultDto Unchanged(string outcome, PersonalWorkspaceItemDto? item)
            => new(outcome, change.ChangeId, item, record.Revision);

        // 1. A retry of a change this host already accepted (lost acknowledgment).
        var recorded = record.RecentChanges.FirstOrDefault(entry => string.Equals(entry.ChangeId, change.ChangeId, StringComparison.Ordinal));
        if (recorded is not null)
        {
            if (!string.Equals(recorded.ItemId, change.ItemId, StringComparison.Ordinal))
            {
                throw new ArgumentException("ChangeId was already used for a different item.", nameof(PersonalWorkspaceChangeRequest.ChangeId));
            }

            // A retry is byte-for-byte the same change. The same id carrying different content is a
            // client defect (for example two tabs folding different edits into one change); answering
            // "already-applied" would make that client adopt the host's version and silently drop its
            // own edit, so it is refused and the client re-sends under a new id.
            if (recorded.ContentSha256 is not null
                && !string.Equals(recorded.ContentSha256, change.ContentSha256, StringComparison.Ordinal))
            {
                throw new ArgumentException("ChangeId was already used with different content.", nameof(PersonalWorkspaceChangeRequest.ChangeId));
            }

            return (snapshot, (Unchanged(PersonalWorkspaceChangeOutcomes.AlreadyApplied, current), false));
        }

        // 2. The stored item already holds exactly this content: converge without a new revision.
        if (current is not null
            && current.Deleted == change.Deleted
            && string.Equals(current.Kind, change.Kind, StringComparison.Ordinal)
            && string.Equals(current.ContentSha256, change.ContentSha256, StringComparison.Ordinal))
        {
            return (snapshot, (Unchanged(PersonalWorkspaceChangeOutcomes.AlreadyApplied, current), false));
        }

        // 3. Deleting something this host never held is a no-op, not an error.
        if (current is null && change.Deleted)
        {
            return (snapshot, (Unchanged(PersonalWorkspaceChangeOutcomes.AlreadyApplied, null), false));
        }

        // 4. Revision check. Creation expects no stored item; an edit expects the stored revision.
        var baseRevision = change.BaseRevision ?? 0;
        var matches = current is null ? baseRevision == 0 : baseRevision == current.Revision;
        if (!matches)
        {
            return (snapshot, (Unchanged(PersonalWorkspaceChangeOutcomes.Conflict, current), false));
        }

        if (current is not null && !string.Equals(current.Kind, change.Kind, StringComparison.Ordinal))
        {
            throw new ArgumentException("Kind cannot change for an existing item.", nameof(PersonalWorkspaceChangeRequest.Kind));
        }

        var liveCount = record.Items.Count(item => !item.Deleted);
        if (!change.Deleted && (current is null || current.Deleted) && liveCount >= MaxLiveItemsPerOperator)
        {
            throw new ArgumentException(
                $"An operator holds at most {MaxLiveItemsPerOperator} personal workspace items.",
                nameof(PersonalWorkspaceChangeRequest.Content));
        }

        if (!change.Deleted
            && string.Equals(change.Kind, PersonalWorkspaceItemKinds.StrategyDraft, StringComparison.Ordinal)
            && (current is null || current.Deleted)
            && record.Items.Count(item => !item.Deleted && string.Equals(item.Kind, change.Kind, StringComparison.Ordinal)) >= MaxLiveStrategyDraftsPerOperator)
        {
            throw new ArgumentException(
                $"An operator holds at most {MaxLiveStrategyDraftsPerOperator} strategy drafts.",
                nameof(PersonalWorkspaceChangeRequest.Content));
        }

        var revision = record.Revision + 1;
        var item = new PersonalWorkspaceItemDto(
            change.ItemId,
            change.Kind,
            revision,
            change.Deleted,
            change.Deleted ? null : change.Name,
            change.Deleted ? null : change.Content,
            change.ContentSha256,
            _timeProvider.GetUtcNow(),
            change.DeviceId);

        var items = record.Items
            .Where(existing => !string.Equals(existing.ItemId, change.ItemId, StringComparison.Ordinal))
            .Append(item)
            .ToList();
        var prunedThrough = PruneTombstones(items, record.PrunedThrough);
        var changes = record.RecentChanges
            .Append(new PersonalWorkspaceRecordedChange(change.ChangeId, change.ItemId, revision, change.ContentSha256))
            .TakeLast(MaxRecordedChangesPerOperator)
            .ToArray();

        var updated = new PersonalWorkspaceOperatorRecord(operatorKey, revision, prunedThrough, items.ToArray(), changes);
        var operators = (snapshot.Operators ?? [])
            .Where(existing => !string.Equals(existing.OperatorKey, operatorKey, StringComparison.Ordinal))
            .Append(updated)
            .ToArray();

        _logger.LogDebug(
            "Personal workspace item {ItemId} accepted at revision {Revision} (deleted: {Deleted})",
            change.ItemId,
            revision,
            change.Deleted);

        return (new PersonalWorkspaceStoreSnapshot(SnapshotVersion, operators),
            (new PersonalWorkspaceChangeResultDto(PersonalWorkspaceChangeOutcomes.Applied, change.ChangeId, item, revision), true));
    }

    private static long PruneTombstones(List<PersonalWorkspaceItemDto> items, long prunedThrough)
    {
        var tombstones = items.Where(item => item.Deleted).OrderBy(item => item.Revision).ToList();
        var excess = tombstones.Count - MaxTombstonesPerOperator;
        if (excess <= 0)
        {
            return prunedThrough;
        }

        foreach (var pruned in tombstones.Take(excess))
        {
            items.Remove(pruned);
            prunedThrough = Math.Max(prunedThrough, pruned.Revision);
        }

        return prunedThrough;
    }

    private static PersonalWorkspaceOperatorRecord? Find(PersonalWorkspaceStoreSnapshot snapshot, string operatorKey)
        => snapshot.Operators?.FirstOrDefault(item => string.Equals(item.OperatorKey, operatorKey, StringComparison.Ordinal));

    private sealed record ValidatedChange(
        string ItemId,
        string ChangeId,
        string Kind,
        long? BaseRevision,
        bool Deleted,
        string? Name,
        string? Content,
        string? DeviceId,
        string ExpectedInstallationId,
        string ContentSha256);

    private static ValidatedChange Validate(string itemId, PersonalWorkspaceChangeRequest request)
    {
        var id = Identifier(itemId, "ItemId");
        var changeId = Identifier(request.ChangeId, nameof(request.ChangeId));
        var kind = request.Kind?.Trim() ?? string.Empty;
        if (!Kinds.Contains(kind))
        {
            throw new ArgumentException($"Kind must be one of: {string.Join(", ", Kinds.Order(StringComparer.Ordinal))}.", nameof(request.Kind));
        }

        if (request.BaseRevision is < 0)
        {
            throw new ArgumentException("BaseRevision cannot be negative.", nameof(request.BaseRevision));
        }

        var expectedInstallation = request.ExpectedInstallationId?.Trim();
        if (string.IsNullOrEmpty(expectedInstallation))
        {
            throw new ArgumentException("ExpectedInstallationId is required.", nameof(request.ExpectedInstallationId));
        }

        var deviceId = string.IsNullOrWhiteSpace(request.DeviceId) ? null : Identifier(request.DeviceId, nameof(request.DeviceId));

        string? name = null;
        string? content = null;
        if (!request.Deleted)
        {
            name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength || name.Any(char.IsControl))
            {
                throw new ArgumentException($"Name is required, at most {MaxNameLength} characters, without control characters.", nameof(request.Name));
            }

            content = request.Content;
            var maxContentLength = string.Equals(kind, PersonalWorkspaceItemKinds.StrategyDraft, StringComparison.Ordinal)
                ? MaxStrategyDraftContentLength
                : MaxContentLength;
            if (string.IsNullOrEmpty(content) || content.Length > maxContentLength || content.Any(char.IsControl))
            {
                throw new ArgumentException($"Content is required, at most {maxContentLength} characters, without control characters.", nameof(request.Content));
            }
        }

        return new ValidatedChange(
            id,
            changeId,
            kind,
            request.BaseRevision,
            request.Deleted,
            name,
            content,
            deviceId,
            expectedInstallation,
            ComputeContentSha256(kind, request.Deleted, name, content));
    }

    /// <summary>Hash of what an item says (kind, deletion, name, content), used for idempotent convergence.</summary>
    public static string ComputeContentSha256(string kind, bool deleted, string? name, string? content)
    {
        var canonical = deleted ? $"{kind}\0deleted" : $"{kind}\0{name}\0{content}";
        return Sha256Digest.ComputeUtf8(canonical);
    }

    private static string Identifier(string? value, string field)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (!IdentifierPattern().IsMatch(trimmed))
        {
            throw new ArgumentException($"{field} must be 1-128 characters of letters, digits, '.', '_', ':' or '-'.", field);
        }

        return trimmed;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    protected override PersonalWorkspaceStoreSnapshot CreateEmptySnapshot() => new(SnapshotVersion, []);

    protected override PersonalWorkspaceStoreSnapshot HandleCorruptSnapshot(JsonException exception)
    {
        _logger.LogWarning(exception, "Personal workspace snapshot is not valid JSON: {Path}", SnapshotPath);
        throw new InvalidOperationException($"Personal workspace snapshot is invalid: {SnapshotPath}", exception);
    }

    protected override PersonalWorkspaceStoreSnapshot OnSnapshotLoaded(PersonalWorkspaceStoreSnapshot snapshot)
    {
        if (snapshot.Version != SnapshotVersion)
        {
            throw new InvalidOperationException(
                $"Personal workspace snapshot version {snapshot.Version} is not supported. Expected version {SnapshotVersion}: {SnapshotPath}");
        }

        return snapshot;
    }

    private static string ResolveSnapshotPath(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "workstation", "operators");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "workspace.json");
    }
}

/// <summary>A change id this host accepted, kept (bounded) so a retried change is recognised.</summary>
public sealed record PersonalWorkspaceRecordedChange(string ChangeId, string ItemId, long ResultRevision, string? ContentSha256 = null);

/// <summary>One operator's personal workspace: current revision, items and tombstones, recent change ids.</summary>
public sealed record PersonalWorkspaceOperatorRecord(
    string OperatorKey,
    long Revision,
    long PrunedThrough,
    IReadOnlyList<PersonalWorkspaceItemDto> Items,
    IReadOnlyList<PersonalWorkspaceRecordedChange> RecentChanges);

public sealed record PersonalWorkspaceStoreSnapshot(int Version, IReadOnlyList<PersonalWorkspaceOperatorRecord> Operators);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false)]
[JsonSerializable(typeof(PersonalWorkspaceStoreSnapshot))]
internal sealed partial class PersonalWorkspaceJsonContext : JsonSerializerContext;
