using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// An operator-placed restriction that prevents market-data retention from disposing of the
/// partitions it covers.
/// </summary>
/// <remarks>
/// A hold never expires on its own: it stays in force until an operator releases it with a reason.
/// Released holds are retained in the store as evidence rather than removed.
/// An empty <see cref="Symbols"/> list covers every symbol; a null <see cref="From"/> or
/// <see cref="To"/> leaves that side of the date range open; an empty <see cref="EventTypes"/>
/// list covers every event type.
/// </remarks>
public sealed record MarketDataPreservationHold(
    string HoldId,
    string Reason,
    IReadOnlyList<string> Symbols,
    DateOnly? From,
    DateOnly? To,
    IReadOnlyList<string> EventTypes,
    string PlacedBy,
    DateTimeOffset PlacedAtUtc,
    string? ReleasedBy = null,
    DateTimeOffset? ReleasedAtUtc = null,
    string? ReleaseReason = null)
{
    /// <summary>True until an operator releases the hold.</summary>
    [JsonIgnore]
    public bool IsActive => ReleasedAtUtc is null;

    /// <summary>
    /// True when the hold covers a partition with the given scope. A partition whose symbol or period
    /// cannot be identified is treated as covered by any active hold, because the hold's scope cannot
    /// be shown not to include it.
    /// </summary>
    public bool Covers(MarketDataPartitionScope partition)
    {
        if (!IsActive)
            return false;

        if (Symbols.Count > 0)
        {
            if (partition.Symbol is null)
                return true;
            if (!Symbols.Any(symbol => string.Equals(symbol, partition.Symbol, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (EventTypes.Count > 0 && partition.EventType is not null &&
            !EventTypes.Any(type => string.Equals(type, partition.EventType, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return MarketDataPartitionScope.Overlaps(partition.PeriodStart, partition.PeriodEnd, From, To);
    }
}

/// <summary>Request to place a preservation hold.</summary>
public sealed record MarketDataPreservationHoldRequest(
    string Reason,
    IReadOnlyList<string>? Symbols = null,
    DateOnly? From = null,
    DateOnly? To = null,
    IReadOnlyList<string>? EventTypes = null);

/// <summary>The retained hold register and the revision it was read at.</summary>
public sealed record MarketDataPreservationHoldSnapshot(long Revision, IReadOnlyList<MarketDataPreservationHold> Holds)
{
    [JsonIgnore]
    public IEnumerable<MarketDataPreservationHold> ActiveHolds => Holds.Where(static hold => hold.IsActive);
}

/// <summary>
/// Host-side register of market-data preservation holds. It is the authority the retention sweep
/// consults; holds kept only in a desktop client's local settings are not visible to the host.
/// </summary>
public interface IMarketDataPreservationHoldStore
{
    /// <summary>
    /// Reads the register. Throws <see cref="InvalidDataException"/> when the retained register is
    /// unreadable, fails its content hash, or carries an unsupported schema version.
    /// </summary>
    Task<MarketDataPreservationHoldSnapshot> ReadAsync(CancellationToken ct = default);

    /// <summary>Places a new hold and returns it.</summary>
    Task<MarketDataPreservationHold> PlaceAsync(MarketDataPreservationHoldRequest request, string actor, CancellationToken ct = default);

    /// <summary>
    /// Releases an active hold. Returns the released hold, or <c>null</c> when no hold has that id.
    /// Releasing an already-released hold returns it unchanged.
    /// </summary>
    Task<MarketDataPreservationHold?> ReleaseAsync(string holdId, string reason, string actor, CancellationToken ct = default);
}

/// <summary>
/// File-backed hold register at <c>{root}/_lifecycle/market-data-preservation-holds.json</c>,
/// written atomically with a content hash and a monotonically increasing revision.
/// </summary>
public sealed class FileMarketDataPreservationHoldStore : IMarketDataPreservationHoldStore
{
    /// <summary>Schema version written by this build. Other versions are refused, not reinterpreted.</summary>
    public const int SchemaVersion = 1;

    private const int MaxReasonLength = 1000;
    private readonly string _root;
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileMarketDataPreservationHoldStore(string storageRoot, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageRoot);
        _root = Path.GetFullPath(storageRoot);
        _path = Path.Combine(_root, MarketDataLifecyclePaths.DirectoryName, "market-data-preservation-holds.json");
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Full path of the retained register.</summary>
    public string RegisterPath => _path;

    public async Task<MarketDataPreservationHoldSnapshot> ReadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MarketDataPreservationHold> PlaceAsync(
        MarketDataPreservationHoldRequest request,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var reason = RequireReason(request.Reason, nameof(request));
        if (request.From is { } from && request.To is { } to && from > to)
            throw new ArgumentException("A hold's start date must not be after its end date.", nameof(request));

        await using var evidence = await MarketDataEvidenceLock.AcquireAsync(_root, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ReadCoreAsync(ct).ConfigureAwait(false);
            var hold = new MarketDataPreservationHold(
                HoldId: $"hold-{Guid.NewGuid():N}",
                Reason: reason,
                Symbols: Normalize(request.Symbols, upper: true),
                From: request.From,
                To: request.To,
                EventTypes: Normalize(request.EventTypes, upper: false),
                PlacedBy: actor.Trim(),
                PlacedAtUtc: _time.GetUtcNow());
            await WriteCoreAsync(current.Revision + 1, [.. current.Holds, hold], ct).ConfigureAwait(false);
            return hold;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MarketDataPreservationHold?> ReleaseAsync(
        string holdId,
        string reason,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(holdId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var releaseReason = RequireReason(reason, nameof(reason));

        await using var evidence = await MarketDataEvidenceLock.AcquireAsync(_root, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ReadCoreAsync(ct).ConfigureAwait(false);
            var index = current.Holds.ToList().FindIndex(hold => string.Equals(hold.HoldId, holdId.Trim(), StringComparison.Ordinal));
            if (index < 0)
                return null;

            var existing = current.Holds[index];
            if (!existing.IsActive)
                return existing;

            var released = existing with
            {
                ReleasedBy = actor.Trim(),
                ReleasedAtUtc = _time.GetUtcNow(),
                ReleaseReason = releaseReason
            };
            var holds = current.Holds.ToArray();
            holds[index] = released;
            await WriteCoreAsync(current.Revision + 1, holds, ct).ConfigureAwait(false);
            return released;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<MarketDataPreservationHoldSnapshot> ReadCoreAsync(CancellationToken ct)
    {
        if (!LifecycleEvidencePath.Exists(Path.GetDirectoryName(_path)!, directory: true) ||
            !LifecycleEvidencePath.Exists(_path, directory: false))
        {
            await MarketDataEvidenceContinuity.VerifyAsync(_root, MarketDataEvidenceContinuity.Holds, null, ct).ConfigureAwait(false);
            return new MarketDataPreservationHoldSnapshot(0, []);
        }

        MarketDataPreservationHoldRegister? register;
        try
        {
            var bytes = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
            register = JsonSerializer.Deserialize(bytes, MarketDataLifecycleJsonContext.Default.MarketDataPreservationHoldRegister);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The retained preservation-hold register is unreadable.", error);
        }

        if (register is null)
            throw new InvalidDataException("The retained preservation-hold register is empty.");
        if (register.SchemaVersion != SchemaVersion)
        {
            throw new InvalidDataException(
                $"The retained preservation-hold register uses schema version {register.SchemaVersion}; this build reads only version {SchemaVersion}.");
        }

        var holds = register.Holds ?? [];
        if (!Sha256Digest.FixedEquals(register.ContentHash, ComputeContentHash(register.Revision, holds)))
            throw new InvalidDataException("The retained preservation-hold register failed its content hash.");

        await MarketDataEvidenceContinuity.VerifyAsync(_root, MarketDataEvidenceContinuity.Holds, register.ContentHash, ct)
            .ConfigureAwait(false);
        return new MarketDataPreservationHoldSnapshot(register.Revision, holds);
    }

    private async Task WriteCoreAsync(long revision, MarketDataPreservationHold[] holds, CancellationToken ct)
    {
        var register = new MarketDataPreservationHoldRegister(SchemaVersion, revision, ComputeContentHash(revision, holds), holds);
        var json = JsonSerializer.Serialize(register, MarketDataLifecycleJsonContext.Default.MarketDataPreservationHoldRegister);
        // Publish the expected digest first. An interrupted replacement must leave an explicit
        // continuity problem rather than silently roll protection back to the previous revision.
        await MarketDataEvidenceContinuity.SaveAsync(_root, MarketDataEvidenceContinuity.Holds, register.ContentHash, ct)
            .ConfigureAwait(false);
        await AtomicFileWriter.WriteAsync(_path, json, CancellationToken.None).ConfigureAwait(false);
    }

    internal static string ComputeContentHash(long revision, IReadOnlyList<MarketDataPreservationHold> holds)
    {
        var payload = JsonSerializer.Serialize(holds.ToArray(), MarketDataLifecycleJsonContext.Default.MarketDataPreservationHoldArray);
        return Sha256Digest.ComputeUtf8(string.Create(CultureInfo.InvariantCulture, $"{revision}|{payload}"));
    }

    private static string RequireReason(string? reason, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A reason is required.", parameterName);
        var trimmed = reason.Trim();
        if (trimmed.Length > MaxReasonLength)
            throw new ArgumentException($"A reason must be at most {MaxReasonLength} characters.", parameterName);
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
}

internal sealed record MarketDataPreservationHoldRegister(
    int SchemaVersion,
    long Revision,
    string ContentHash,
    MarketDataPreservationHold[]? Holds);
