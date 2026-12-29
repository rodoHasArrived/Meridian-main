using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

/// <summary>Optional <see cref="ISecurityMasterSnapshotStore"/> capability: many snapshots in one read.</summary>
public interface ISecuritySnapshotBatchReader
{
    /// <summary>Returns the retained snapshots of <paramref name="securityIds"/>; an id without one is absent.</summary>
    Task<IReadOnlyDictionary<Guid, SecuritySnapshotRecord>> LoadManyAsync(
        IReadOnlyCollection<Guid> securityIds, CancellationToken ct = default);
}

/// <summary>Optional <see cref="ISecurityMasterEventStore"/> capability: many event tails in one read.</summary>
public interface ISecurityEventTailBatchReader
{
    /// <summary>
    /// Returns, in stream order, each security's events after the stream version given for it. A
    /// <see langword="null"/> version returns the whole stream.
    /// </summary>
    Task<ILookup<Guid, SecurityMasterEventEnvelope>> LoadTailsAsync(
        IReadOnlyDictionary<Guid, long?> afterVersions, CancellationToken ct = default);
}
